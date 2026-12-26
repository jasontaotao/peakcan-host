using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services;

namespace PeakCan.Host.App.ViewModels;

/// <summary>Per-message-ID statistics for the Trace tab.</summary>
public sealed record MessageIdStat(
    string IdHex,
    uint RawId,
    bool IsExtended,
    long Count,
    double Percent,
    ushort ChannelHandle,
    string ChannelLabel);

/// <summary>
/// Backing view model for the Trace tab. Owns an
/// <see cref="ObservableCollection{TraceEntry}"/> that the WPF
/// <c>DataGrid</c> in <c>Views/TraceView.xaml</c> binds to.
/// <para>
/// <b>Dispatcher contract:</b> the WPF UI thread is the only thread that
/// may mutate an <see cref="ObservableCollection{T}"/> that's already
/// bound to a <c>ItemsControl</c>. <see cref="AppendBatchAsync"/> is
/// called from the <see cref="Services.TraceService"/> background loop,
/// so it must marshal back to the UI thread via
/// <c>Application.Current.Dispatcher</c>. The contract is:
/// </para>
/// <list type="bullet">
///   <item>In production, <c>Application.Current</c> is always non-null
///     (the WPF app owns the singleton), so the dispatcher is always
///     available and the batch is appended on the UI thread.</item>
///   <item>In test contexts, <c>Application.Current</c> is null (xunit
///     has no <c>Application</c> instance). The method then returns
///     <see cref="Task.CompletedTask"/> without throwing or modifying
///     <see cref="Entries"/>. This is documented and pinned by
///     <c>TraceViewModelTests.AppendBatch_With_Null_Dispatcher_*</c>.</item>
/// </list>
/// <para>
/// <b>Why a parameterless constructor?</b> <c>AppHostBuilder</c> registers
/// this VM as a singleton via <c>AddSingleton&lt;TraceViewModel&gt;()</c>;
/// a parameterless ctor avoids a DI circular-reference (the
/// <see cref="Services.TraceService"/> depends on the VM and the VM is
/// resolved before the service starts).
/// </para>
/// <para>
/// <b>2026-08-31 P1:</b> 视图层过滤——<see cref="Entries"/> 全量入列（非破坏性），
/// <see cref="FilterStateFlow.EntriesView"/>（<c>ListCollectionView</c>）做谓词过滤，
/// 改过滤可找回已入列帧。旧的 hex 前缀 <c>FilterText</c>/<c>FilteredCount</c> 已移除。
/// </para>
/// </summary>
public sealed partial class TraceViewModel : ObservableObject, Services.Trace.ITraceFrameSink
{
    /// <summary>
    /// 无参 ctor：建 <see cref="EntriesView"/>（同线程）并初始化状态文本，不绑定
    /// DBC（<see cref="DbcBindingFlow._dbcService"/> 为 null → 名称投影/解码回退降级）。
    /// 测试与"先建后绑"场景用；生产 DI 走 <see cref="TraceViewModel(DbcService?)"/>。
    /// </summary>
    public TraceViewModel() : this(dbc: null)
    {
    }

    /// <summary>
    /// 2026-09-06 P1-2（Bind 模式清零）：ctor 注入 <see cref="DbcService"/>，
    /// 取代旧 <c>BindDbc</c> 属性注入（消除构造后→Bind 前的半初始化窗口：
    /// 期间 DbcLoaded 事件会丢，消息名列陈旧）。参数less 重载保留给测试。
    /// </summary>
    public TraceViewModel(DbcService? dbc, IChannelLabelResolver? channelLabels = null)
    {
        _channelLabels = channelLabels ?? ChannelLabelResolver.Fallback;
        EntriesView = new System.Windows.Data.ListCollectionView(Entries);
        UpdateStatusText();
        if (dbc is not null) BindDbc(dbc);
    }

    /// <summary>
    /// Backing store of trace rows. Mutated only on the WPF UI thread via
    /// <see cref="AppendBatchAsync"/>; reads from any thread are safe
    /// because the DataGrid marshals binding reads to the UI thread.
    /// </summary>
    public BatchObservableCollection<TraceEntry> Entries { get; } = new();

    /// <summary>
    /// FIFO trim threshold. When <see cref="Entries"/>.Count exceeds this
    /// value after a batch is appended, the oldest rows are removed
    /// (from index 0) until the count is back at the cap. Default 5_000
    /// (2026-08-31 P1，原 1_000 提升，配合视图层过滤 + 工具栏可调输入框
    /// <see cref="MaxRowsText"/>，校验范围 [100, 50000])。
    /// </summary>
    [ObservableProperty]
    private int _maxRows = 5_000;

    /// <summary>Total frames received (including any display-filtered rows).</summary>
    [ObservableProperty]
    private long _totalFrameCount;

    /// <summary>
    /// When true, only error frames are shown in the trace (并入
    /// <see cref="TraceFilterSpec.ErrorsOnly"/>，经 <c>TryRebuildSpec</c> 生效)。
    /// </summary>
    [ObservableProperty]
    private bool _showErrorsOnly;

    /// <summary>
    /// Channel filter. null = show all channels (零回归). Set to a ChannelId to
    /// suppress frames from other channels in the trace (并入
    /// <see cref="TraceFilterSpec.Channel"/>，经 <c>TryRebuildSpec</c> 生效）。
    /// 视图层过滤（非破坏性），数据平面 (ChannelRouter) 不变。
    /// </summary>
    [ObservableProperty]
    private ChannelId? _channelFilter;

    /// <summary>
    /// When true, new frames are not appended to the trace.
    /// Counter updates still happen.
    /// </summary>
    [ObservableProperty]
    private bool _isPaused;

    // Per-message-ID counter. Key = (通道, raw 11/29-bit ID, format). 标准 0x100 与
    // 扩展 0x100 是两条报文，只按裸数值计数会把它们混成一行，DBC 名也就会
    // 取错（MessagesById 现在能同时容纳两种格式）。
    private readonly IChannelLabelResolver _channelLabels;
    private readonly Dictionary<(ushort ChannelHandle, uint RawId, bool IsExtended), long> _messageCounts = new();

    // v1.2.11: pending entries awaiting DBC decode. ConcurrentDictionary
    // because DbcDecodeBackgroundService worker reads (TryCompletePending)
    // from its own thread while the UI thread mutates (AppendBatchAsync
    // Register, Clear, FIFO trim). The original Dictionary had a
    // cross-thread race per the v1.2.11 code review.
    // 2026-09-05 P1-3：value 从单条 TraceEntry 改为 FIFO 队列——同
    // (id, channel) 在同一微秒的两帧不再互相覆盖（此前第二帧覆盖第一帧，
    // 第一帧 Decoded 永不填充）。
    private readonly System.Collections.Concurrent.ConcurrentDictionary<TraceEntryKey, System.Collections.Concurrent.ConcurrentQueue<TraceEntry>> _pendingDecode = new();

    // pending 出列（worker 完成）与 FIFO trim purge 必须原子互斥：
    // 否则 purge 的 TryPeek→TryDequeue 间隙内 worker 出列同一队头，
    // purge 会误删下一条 live 条目（其 Decoded 永不填充）。
    private readonly object _pendingPurgeGate = new();

    /// <summary>
    /// Read-only view of entries awaiting DBC decode. Consumed by
    /// <see cref="Services.DbcDecodeBackgroundService"/> to fill
    /// <see cref="TraceEntry.Decoded"/> without taking a write dependency
    /// on the trace VM. Key → pending 队列（同 key 多帧按 FIFO 逐个完成）。
    /// </summary>
    public IReadOnlyDictionary<TraceEntryKey, System.Collections.Concurrent.ConcurrentQueue<TraceEntry>> PendingDecode => _pendingDecode;

    /// <summary>
    /// M2.4b（spec §5-D6.7）：SecOC 徽标解析钩子——trace 渲染层经此 join
    /// host 侧旁路 verdict 表（按 (sourceHandle, seq)）。App 侧 SecOC 通道
    /// 接线在 Phase 3 落地；为 null（缺省）时所有行标"离线不验"（D6.9
    /// 身份 (a)，禁止"无标注"缺省）。测试经此注入 fake 解析器。
    /// </summary>
    public Func<CanFrame, SecOcBadge>? SecOcBadgeResolver { get; set; }

    /// <summary>
    // === Flow A methods moved to TraceViewModel/ReceptionFlow.cs (W19 Task 1) ===
    /// <summary>Clear the trace entries and reset the filter counter.</summary>
    [RelayCommand]
    private void Clear()
    {
        // 清空后这些行不会再出现在表里：标记淘汰，让解码回填跳过它们。
        foreach (var entry in Entries) entry.MarkEvicted();
        Entries.Clear();
        // 2b：选中行也在被清之列。不清的话「无选中」广播只能靠视图的
        // SelectionChanged 兜底——VM 契约依赖 WPF 行为，测试与非 UI 路径
        // 就都测不到（子 spec §6.4 的 Clear 语义要求必须发一次「无选中」）。
        SelectedEntry = null;
        // J1939TP 会话事件随清空一并丢弃（与 Entries 同生命周期；桥接层后续新事件仍会入列）。
        J1939SessionEvents.Clear();
        TotalFrameCount = 0;
        PausedSkippedCount = 0;
        _messageCounts.Clear();
        // v1.2.11: drop pending-decode entries so stale lookups don't fill
        // Decoded on rows the user has already discarded.
        _pendingDecode.Clear();
        // 统计/状态随入列清空同步刷新。
        if (StatsExpanded) RefreshStats();
        UpdateStatusText();
    }

    // === Flow B methods moved to TraceViewModel/HighlightFilterFlow.cs (W19 Task 2) ===
    // === Flow C methods moved to TraceViewModel/ExportFlow.cs (W19 Task 3) ===
}
