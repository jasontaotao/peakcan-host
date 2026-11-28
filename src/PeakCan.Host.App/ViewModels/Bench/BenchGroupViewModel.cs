using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;

namespace PeakCan.Host.App.ViewModels.Bench;

/// <summary>组头：一个 DBC 报文一张卡组。分支选择器是报文级唯一 muxor 入口。</summary>
public sealed partial class BenchGroupViewModel : ObservableObject
{
    private Message _message;

    public BenchGroupViewModel(Message message, ushort? branch)
    {
        _message = message;
        // 分支缺省取 DBC 里最小的 mux 值；持久化值由面板传入（重载后仍按布局恢复）。
        Branch = branch ?? FirstBranchOf(message);
        BranchOptions = BranchOptionsOf(message);

        // ArmedCount 是派生值：卡片增删与逐卡武装都要通知绑定方（否则组头计数停在旧值）。
        Cards.CollectionChanged += OnCardsChanged;
    }

    /// <summary>
    /// 当前报文。DBC 重载时原地替换（组对象、卡片、武装状态都不重建）；
    /// 派生属性全部走消息通知，绑定方无需重建组。
    /// </summary>
    public Message Message
    {
        get => _message;
        set
        {
            if (ReferenceEquals(_message, value)) return;
            _message = value;
            OnPropertyChanged(nameof(Message));
            OnPropertyChanged(nameof(MessageName));
            OnPropertyChanged(nameof(MessageId));
            OnPropertyChanged(nameof(DisplayId));
            OnPropertyChanged(nameof(Dlc));
            OnPropertyChanged(nameof(HasMux));
            OnPropertyChanged(nameof(MuxorName));

            // 分支选项由报文定义派生：换报文即重算，避免组头选择器指向已不存在的分支。
            var options = BranchOptionsOf(value);
            if (!options.SequenceEqual(BranchOptions))
            {
                BranchOptions = options;
                OnPropertyChanged(nameof(BranchOptions));
            }
        }
    }

    public string MessageName => Message.Name;
    public uint MessageId => Message.Id;

    /// <summary>
    /// 组头展示用 ID：掩掉扩展帧的 bit31（与 <c>StartAsync</c> 的清单同口径，
    /// spec §5.2 只展示 29 位标识）。
    /// </summary>
    public string DisplayId => $"0x{Message.Id & 0x1FFFFFFF:X}";

    public byte Dlc => Message.Dlc;
    public bool HasMux => Message.IsMultiplexed;

    /// <summary>组头分支选择器要说明自己控制的是哪个信号（spec §5.2 `分支 Group = [0 ▼]`）。</summary>
    public string? MuxorName
        => Message.IsMultiplexed
           && Message.MultiplexorSignalIndex is { } index
           && index < Message.Signals.Count
            ? Message.Signals[index].Name
            : null;
    public IReadOnlyList<ushort> BranchOptions { get; private set; } = Array.Empty<ushort>();

    public ObservableCollection<BenchCardViewModel> Cards { get; } = new();

    [ObservableProperty] private ushort? _branch;
    [ObservableProperty] private bool _isStopped;
    [ObservableProperty] private bool _isCollapsed;
    [ObservableProperty] private string _statusText = "未启动";
    [ObservableProperty] private string? _error;

    /// <summary>
    /// spec §6 L164：报文级不可发送原因（含未声明范围/Factor=0 信号且基线值非 0）。
    /// 由 <c>BenchPanelViewModel.BuildPlan</c> 在计划快照重建时计算一次，
    /// 组头直接展示；这类组被排除出计划，因此不会每拍重试。
    /// </summary>
    [ObservableProperty] private string? _blockedReason;

    /// <summary>
    /// 最近一次重载里该组信号定义（Factor/Offset/Min/Max/StartBit/Length/Order/ValueType）
    /// 变过，或 mux 分支失效被迫回退。启动确认清单据此加一行「信号定义已变更」。
    /// 只描述「上一次重载相对当时定义」的差异：下一次重载按新旧定义重新计算。
    /// </summary>
    [ObservableProperty] private bool _definitionChanged;

    /// <summary>
    /// **可发送**的武装控制卡数。必须排除失配与不可发送（[0|0] / Factor=0 /
    /// 范围写反）的卡：它们不进入计划，若仍计入，组头会在实际没发的情况下
    /// 显示「周期中」（spec §5.2 胶囊优先级：无武装卡 优先于 周期中）。
    /// </summary>
    public int ArmedCount => Cards.Count(c => c.IsInPlan);

    /// <summary>
    /// 组内是否有控制卡。纯监视组没有可发送的东西：组头不渲染「停发/恢复」，
    /// 状态胶囊显示「仅监视」而不是「无武装卡」（后者对纯监视组是废话）。
    /// </summary>
    public bool HasCtrlCards => Cards.Any(c => c.Role == BenchCardRole.Ctrl);

    /// <summary>
    /// DBC 重载重绑：换报文并重算分支选项。旧分支在新报文里不存在时退回第一个分支，
    /// 同时标 <see cref="DefinitionChanged"/>（分支变了，同样要提醒用户重新确认）。
    /// 调用方负责在重载批处理期间抑制落盘。
    /// </summary>
    internal void RebindMessage(Message message)
    {
        // 换报文（setter 里已重算 BranchOptions）。
        Message = message;

        if (message.IsMultiplexed && BranchOptions.Count > 0
            && (Branch is null || !BranchOptions.Contains(Branch.Value)))
        {
            Branch = BranchOptions[0];
            DefinitionChanged = true;
        }
    }

    private void OnCardsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (BenchCardViewModel card in e.OldItems) card.PropertyChanged -= OnCardPropertyChanged;
        }
        if (e.NewItems is not null)
        {
            foreach (BenchCardViewModel card in e.NewItems) card.PropertyChanged += OnCardPropertyChanged;
        }
        OnPropertyChanged(nameof(ArmedCount));
        // 卡片的增删会改变「组里有没有控制卡」（组头停发按钮的显示条件）。
        OnPropertyChanged(nameof(HasCtrlCards));
    }

    private void OnCardPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // ArmedCount 现在同时取决于武装、可发送性与失配态：三者任一变化都要重算。
        if (e.PropertyName is nameof(BenchCardViewModel.IsArmed)
            or nameof(BenchCardViewModel.IsSendable)
            or nameof(BenchCardViewModel.IsMismatched))
        {
            OnPropertyChanged(nameof(ArmedCount));
        }
    }

    private static ushort? FirstBranchOf(Message message)
        => message.Signals.Where(s => s.IsMultiplexed && s.MultiplexValue is not null)
            .Select(s => s.MultiplexValue!.Value).Distinct().OrderBy(v => v).Cast<ushort?>().FirstOrDefault();

    private static IReadOnlyList<ushort> BranchOptionsOf(Message message)
        => message.Signals
            .Where(s => s.IsMultiplexed && s.MultiplexValue is not null)
            .Select(s => s.MultiplexValue!.Value)
            .Distinct().OrderBy(v => v).ToArray();
}
