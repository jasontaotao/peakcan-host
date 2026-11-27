using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Bench;

namespace PeakCan.Host.App.ViewModels.Bench;

/// <summary>添加信号被跳过的原因。UI 可据此提示（重复项聚焦已有卡，muxor 由组头选择）。</summary>
public enum AddSignalSkipReason
{
    Duplicate,
    Multiplexor,
    SignalNotFound,
    MessageNotFound,
}

/// <summary>一条被跳过的选择项。</summary>
public sealed record AddSignalSkip(uint CanId, string SignalName, AddSignalSkipReason Reason);

/// <summary>
/// <see cref="BenchPanelViewModel.AddSignals"/> 的结果。目前只有跳过清单；
/// 视图层可用它提示「已在面板中」而无需猜测。
/// </summary>
public sealed record AddSignalsResult(IReadOnlyList<AddSignalSkip> Skipped)
{
    public static AddSignalsResult Empty { get; } = new(Array.Empty<AddSignalSkip>());
}

/// <summary>
/// 台架面板主体。持有卡片/组，构建不可变发送计划快照、轮询调度器状态、
/// 刷新反馈。武装是会话级（D5）：<see cref="BenchPanelStore"/> 永不写入 armed。
/// </summary>
public sealed partial class BenchPanelViewModel : ObservableObject
{
    /// <summary>
    /// 布局的一个位置。有卡片时跟随卡片；卡片建不出来（消息不在当前 DBC）时
    /// 保留原始存档项，保证下次保存不会把它抹掉（spec §10：失配卡片灰显不删除）。
    /// </summary>
    private sealed record Slot(BenchPanelCard Saved, BenchCardViewModel? Card);

    private readonly DbcService _dbc;
    private readonly BenchPanelStore _store;
    private readonly ILogger<BenchPanelViewModel> _logger;
    private readonly List<Slot> _slots = new();

    /// <summary>槽位是否已从存档播种/重建。只做一次：否则删掉最后一张卡后又被 _layout 种回来。</summary>
    private bool _slotsSeeded;
    private bool _loadingLayout;
    private BenchPanelLayout _layout = BenchPanelLayout.Empty;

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

    [ObservableProperty] private int _periodMs = 100;

    // 周期是布局的一部分：改值即落盘，否则重启后回到默认（round-trip 测试钉住这点）。
    // 加载布局期间禁止回写：否则 ctor 里的还原会立刻再保存一次（且可能写回半成品）。
    partial void OnPeriodMsChanged(int value)
    {
        if (!_loadingLayout) SaveLayout();
    }

    private IReadOnlyDictionary<string, ValueTable>? Tables => _dbc.Current?.ValueTables;

    public AddSignalsResult AddSignals(
        IReadOnlyList<(uint CanId, string SignalName)> picked, BenchCardRole role)
    {
        var doc = _dbc.Current;
        if (doc is null || picked.Count == 0) return AddSignalsResult.Empty;

        // 无 DBC 启动时组没建、槽也没建；不先播种，这次新增就会成为唯一被保存的卡。
        EnsureSlotsSeeded();

        var skipped = new List<AddSignalSkip>();
        foreach (var (canId, signalName) in picked)
        {
            if (!doc.MessagesById.TryGetValue(canId, out var message))
            {
                LogMessageMissing(canId);
                skipped.Add(new AddSignalSkip(canId, signalName, AddSignalSkipReason.MessageNotFound));
                continue;
            }
            var signal = message.Signals.FirstOrDefault(s => s.Name == signalName);
            if (signal is null)
            {
                LogSignalMissing(canId, message.Name, signalName);
                skipped.Add(new AddSignalSkip(canId, signalName, AddSignalSkipReason.SignalNotFound));
                continue;
            }
            if (signal.IsMultiplexor)
            {
                // muxor 由组头分支选择器控制，不建卡（spec D7）
                skipped.Add(new AddSignalSkip(canId, signalName, AddSignalSkipReason.Multiplexor));
                continue;
            }

            var group = Groups.FirstOrDefault(g => g.MessageName == message.Name);
            if (group is null)
            {
                group = CreateGroup(message);
                Groups.Add(group);
            }
            if (group.Cards.Any(c => c.SignalName == signalName))
            {
                skipped.Add(new AddSignalSkip(canId, signalName, AddSignalSkipReason.Duplicate));
                continue;
            }

            var card = new BenchCardViewModel(
                role, message.Name, signal.Name, signal, Tables, feedback: null);
            card.ValueOrArmChanged += (_, _) => OnCardChanged(group);
            group.Cards.Add(card);
            _slots.Add(new Slot(
                new BenchPanelCard(role, message.Name, signal.Name, message.Id), card));
        }
        SaveLayout();
        return new AddSignalsResult(skipped);
    }

    public void MoveUp(BenchCardViewModel card)
    {
        EnsureSlotsSeeded();
        var group = GroupOf(card);
        if (group is null) return;
        var index = group.Cards.IndexOf(card);
        if (index <= 0) return;
        SwapSlots(group.Cards[index], group.Cards[index - 1]);
        group.Cards.Move(index, index - 1);
        SaveLayout();
    }

    public void MoveDown(BenchCardViewModel card)
    {
        EnsureSlotsSeeded();
        var group = GroupOf(card);
        if (group is null) return;
        var index = group.Cards.IndexOf(card);
        if (index < 0 || index >= group.Cards.Count - 1) return;
        SwapSlots(group.Cards[index], group.Cards[index + 1]);
        group.Cards.Move(index, index + 1);
        SaveLayout();
    }

    public void Remove(BenchCardViewModel card)
    {
        EnsureSlotsSeeded();
        var group = GroupOf(card);
        if (group is null) return;
        group.Cards.Remove(card);
        _slots.RemoveAll(s => ReferenceEquals(s.Card, card));
        if (group.Cards.Count == 0) Groups.Remove(group);
        SaveLayout();
    }

    private BenchGroupViewModel? GroupOf(BenchCardViewModel card)
        => Groups.FirstOrDefault(g => g.Cards.Contains(card));

    private BenchGroupViewModel CreateGroup(Message message)
        => new(message, BranchFor(message.Name));

    private ushort? BranchFor(string messageName)
        => _layout.MuxBranches.TryGetValue(messageName, out var b) ? b : null;

    /// <summary>卡片在布局槽位里的相对顺序与组内顺序保持一致（跨组交错也逐位交换）。</summary>
    private void SwapSlots(BenchCardViewModel a, BenchCardViewModel b)
    {
        var ia = _slots.FindIndex(s => ReferenceEquals(s.Card, a));
        var ib = _slots.FindIndex(s => ReferenceEquals(s.Card, b));
        if (ia < 0 || ib < 0) return;
        (_slots[ia], _slots[ib]) = (_slots[ib], _slots[ia]);
    }

    private void OnCardChanged(BenchGroupViewModel group)
    {
        ArmChanged?.Invoke(this, group);
    }

    /// <summary>武装或值变化：VM 用它重新发布计划快照并清该组错误。</summary>
    public event EventHandler<BenchGroupViewModel>? ArmChanged;

    public void SaveLayout()
    {
        var layout = CaptureLayout();
        _store.Save(layout);
        // 刷新内存布局：后加回同组时 BranchFor 读到最新分支，而不是启动时的旧值。
        _layout = layout;
    }

    /// <summary>
    /// 无 DBC 启动时组建不出来，但存档里的卡片仍必须占位：任何变更/捕获前用
    /// 存档项播种（<c>Card = null</c>），否则后续保存会把旧卡片整段丢掉。
    /// 只播种一次；重建（有 DBC）走 <see cref="RebuildFromLayout"/>，那里会重建槽位。
    /// </summary>
    private void EnsureSlotsSeeded()
    {
        if (_slotsSeeded) return;
        foreach (var saved in _layout.Cards) _slots.Add(new Slot(saved, Card: null));
        _slotsSeeded = true;
    }

    /// <summary>
    /// 以槽位为唯一顺序来源。未物化的存档项原样写回，所以「没有 DBC」和
    /// 「DBC 里缺报文」都不会被这次保存抹掉。
    /// </summary>
    private BenchPanelLayout CaptureLayout()
    {
        EnsureSlotsSeeded();

        var cards = _slots.Select(s => s.Card is { } c
            ? new BenchPanelCard(c.Role, c.MessageName, c.SignalName, s.Saved.OriginalMessageId)
            : s.Saved).ToArray();

        // 组级状态只为「有槽位承载」的组保留：没有任何卡片的死组名删掉后不得复活。
        var liveGroups = Groups.Select(g => g.MessageName).ToHashSet(StringComparer.Ordinal);
        var slotGroups = _slots.Select(s => s.Saved.MessageName).ToHashSet(StringComparer.Ordinal);
        var carried = slotGroups.Where(n => !liveGroups.Contains(n)).ToHashSet(StringComparer.Ordinal);

        var branches = new Dictionary<string, ushort>();
        foreach (var (name, branch) in _layout.MuxBranches)
        {
            if (carried.Contains(name)) branches[name] = branch;
        }
        foreach (var group in Groups.Where(g => g.HasMux))
        {
            branches[group.MessageName] = group.Branch ?? 0;
        }

        return new BenchPanelLayout(
            PeriodMs: PeriodMs,
            Cards: cards,
            MuxBranches: branches,
            StoppedGroups: MergeGroupState(
                Groups.Where(g => g.IsStopped).Select(g => g.MessageName), carried, _layout.StoppedGroups),
            CollapsedGroups: MergeGroupState(
                Groups.Where(g => g.IsCollapsed).Select(g => g.MessageName), carried, _layout.CollapsedGroups));
    }

    private static IReadOnlyList<string> MergeGroupState(
        IEnumerable<string> live, HashSet<string> carried, IReadOnlyList<string> saved)
        => live.Concat(saved.Where(carried.Contains)).Distinct().ToArray();

    private void LoadLayout()
    {
        _layout = _store.Load();
        _loadingLayout = true;
        try { PeriodMs = _layout.PeriodMs; }
        finally { _loadingLayout = false; }
        if (_dbc.Current is null) return;
        RebuildFromLayout();
    }

    /// <summary>
    /// 按持久化顺序重建；DBC 还没加载时留空（加载后由 Task 17 重绑）。
    /// 每个存档项都必须占一个槽：消息不在 DBC 也保留原项，保存时原样写回。
    /// </summary>
    private void RebuildFromLayout()
    {
        Groups.Clear();
        _slots.Clear();
        var doc = _dbc.Current!;
        foreach (var saved in _layout.Cards)
        {
            var message = doc.Messages.FirstOrDefault(m => m.Name == saved.MessageName);
            if (message is null)
            {
                _slots.Add(new Slot(saved, Card: null));
                continue;
            }

            var signal = message.Signals.FirstOrDefault(s => s.Name == saved.SignalName);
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
            _slots.Add(new Slot(saved, card));
        }

        foreach (var group in Groups)
        {
            group.IsStopped = _layout.StoppedGroups.Contains(group.MessageName);
            group.IsCollapsed = _layout.CollapsedGroups.Contains(group.MessageName);
        }
        _slotsSeeded = true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bench panel: DBC message 0x{CanId:X} not found")]
    private partial void LogMessageMissing(uint canId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bench panel: DBC message {MessageName} has no signal {SignalName} (0x{CanId:X})")]
    private partial void LogSignalMissing(uint canId, string messageName, string signalName);
}
