using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Bench;

namespace PeakCan.Host.App.ViewModels.Bench;

/// <summary>
/// 台架面板主体。持有卡片/组，构建不可变发送计划快照、轮询调度器状态、
/// 刷新反馈。武装是会话级（D5）：<see cref="BenchPanelStore"/> 永不写入 armed。
/// </summary>
public sealed partial class BenchPanelViewModel : ObservableObject
{
    private readonly DbcService _dbc;
    private readonly BenchPanelStore _store;
    private readonly ILogger<BenchPanelViewModel> _logger;

    // 本任务先用 3 参构造；Task 16 会追加 scheduler / hub / sendService / prompt，
    // 并同步改造本任务测试里的 NewVm 辅助（届时必须重跑本任务测试确认仍全绿）。
    public BenchPanelViewModel(DbcService dbc, BenchPanelStore store, ILogger<BenchPanelViewModel> logger)
    {
        _dbc = dbc ?? throw new ArgumentNullException(nameof(dbc));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        LoadLayout();
    }

    public ObservableCollection<BenchGroupViewModel> Groups { get; } = new();

    // 加载布局期间禁止回写：否则 ctor 里的还原会立刻再保存一次（且可能写回半成品）。
    private bool _loadingLayout;

    [ObservableProperty] private int _periodMs = 100;

    // 周期是布局的一部分：改值即落盘，否则重启后回到默认（round-trip 测试钉住这点）。
    partial void OnPeriodMsChanged(int value)
    {
        if (!_loadingLayout) SaveLayout();
    }

    private IReadOnlyDictionary<string, ValueTable>? Tables => _dbc.Current?.ValueTables;

    public void AddSignals(IReadOnlyList<(uint CanId, string SignalName)> picked, BenchCardRole role)
    {
        var doc = _dbc.Current;
        if (doc is null || picked.Count == 0) return;

        foreach (var (canId, signalName) in picked)
        {
            if (!doc.MessagesById.TryGetValue(canId, out var message))
            {
                LogMessageMissing(canId);
                continue;
            }
            var signal = message.Signals.FirstOrDefault(s => s.Name == signalName);
            if (signal is null) continue;
            if (signal.IsMultiplexor)
            {
                // muxor 由组头分支选择器控制，不建卡（spec D7）
                continue;
            }

            var group = Groups.FirstOrDefault(g => g.MessageName == message.Name);
            if (group is null)
            {
                group = CreateGroup(message);
                Groups.Add(group);
            }
            if (group.Cards.Any(c => c.SignalName == signalName)) continue;

            var card = new BenchCardViewModel(
                role, message.Name, signal.Name, signal, Tables, feedback: null);
            card.ValueOrArmChanged += (_, _) => OnCardChanged(group);
            group.Cards.Add(card);
        }
        SaveLayout();
    }

    public void MoveUp(BenchCardViewModel card)
    {
        var group = GroupOf(card);
        if (group is null) return;
        var index = group.Cards.IndexOf(card);
        if (index <= 0) return;
        group.Cards.Move(index, index - 1);
        SaveLayout();
    }

    public void MoveDown(BenchCardViewModel card)
    {
        var group = GroupOf(card);
        if (group is null) return;
        var index = group.Cards.IndexOf(card);
        if (index < 0 || index >= group.Cards.Count - 1) return;
        group.Cards.Move(index, index + 1);
        SaveLayout();
    }

    public void Remove(BenchCardViewModel card)
    {
        var group = GroupOf(card);
        if (group is null) return;
        group.Cards.Remove(card);
        if (group.Cards.Count == 0) Groups.Remove(group);
        SaveLayout();
    }

    private BenchGroupViewModel? GroupOf(BenchCardViewModel card)
        => Groups.FirstOrDefault(g => g.Cards.Contains(card));

    private BenchGroupViewModel CreateGroup(Message message)
        => new(message, BranchFor(message.Name));

    private ushort? BranchFor(string messageName)
        => _layout.MuxBranches.TryGetValue(messageName, out var b) ? b : null;

    private BenchPanelLayout _layout = BenchPanelLayout.Empty;

    private void OnCardChanged(BenchGroupViewModel group)
    {
        ArmChanged?.Invoke(this, group);
    }

    /// <summary>武装或值变化：VM 用它重新发布计划快照并清该组错误。</summary>
    public event EventHandler<BenchGroupViewModel>? ArmChanged;

    public void SaveLayout() => _store.Save(CaptureLayout());

    private BenchPanelLayout CaptureLayout() => new(
        PeriodMs: PeriodMs,
        Cards: Groups.SelectMany(g => g.Cards.Select(c =>
            new BenchPanelCard(c.Role, g.MessageName, c.SignalName, g.Message.Id))).ToArray(),
        MuxBranches: Groups.Where(g => g.HasMux).ToDictionary(g => g.MessageName, g => g.Branch ?? 0),
        StoppedGroups: Groups.Where(g => g.IsStopped).Select(g => g.MessageName).ToArray(),
        CollapsedGroups: Groups.Where(g => g.IsCollapsed).Select(g => g.MessageName).ToArray());

    private void LoadLayout()
    {
        _layout = _store.Load();
        _loadingLayout = true;
        try { PeriodMs = _layout.PeriodMs; }
        finally { _loadingLayout = false; }
        if (_dbc.Current is null) return;
        RebuildFromLayout();
    }

    /// <summary>按持久化顺序重建；DBC 还没加载时留空（加载后由 Task 17 重绑）。</summary>
    private void RebuildFromLayout()
    {
        Groups.Clear();
        var doc = _dbc.Current!;
        foreach (var saved in _layout.Cards)
        {
            var message = doc.Messages.FirstOrDefault(m => m.Name == saved.MessageName);
            var signal = message?.Signals.FirstOrDefault(s => s.Name == saved.SignalName);
            if (message is null) continue;

            var group = Groups.FirstOrDefault(g => g.MessageName == message.Name);
            if (group is null)
            {
                group = CreateGroup(message);
                Groups.Add(group);
            }
            // 信号缺失也建卡：ctor 已标失配（「DBC 中已不存在」）并保留持久化名，重载后可重绑。
            var card = new BenchCardViewModel(
                saved.Role, message.Name, saved.SignalName, signal, Tables, feedback: null);
            card.ValueOrArmChanged += (_, _) => OnCardChanged(group);
            group.Cards.Add(card);
        }
        foreach (var group in Groups)
        {
            group.IsStopped = _layout.StoppedGroups.Contains(group.MessageName);
            group.IsCollapsed = _layout.CollapsedGroups.Contains(group.MessageName);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bench panel: DBC message 0x{CanId:X} not found")]
    private partial void LogMessageMissing(uint canId);
}
