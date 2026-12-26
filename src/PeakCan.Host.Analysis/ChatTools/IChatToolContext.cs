using PeakCan.HIL.Core;
using PeakCan.Host.Analysis.ViewModels;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.Analysis.ChatTools;

/// <summary>监视列表按信号键变更的结果。</summary>
public enum WatchMutationOutcome
{
    /// <summary>已执行变更。</summary>
    Applied,
    /// <summary>监视列表里没有匹配的行。</summary>
    NotFound,
    /// <summary>键在监视列表里命中多行（同数值 ID 的标准/扩展报文同名信号）——
    /// 不做任何变更，由调用方提示候选报文名。</summary>
    Ambiguous,
}

/// <summary>监视列表变更结果。<see cref="CandidateMessageNames"/> 仅在
/// <see cref="WatchMutationOutcome.Ambiguous"/> 时有值。</summary>
public sealed record WatchMutationResult(
    WatchMutationOutcome Outcome,
    IReadOnlyList<string> CandidateMessageNames)
{
    public static WatchMutationResult Applied { get; } =
        new(WatchMutationOutcome.Applied, Array.Empty<string>());

    public static WatchMutationResult NotFound { get; } =
        new(WatchMutationOutcome.NotFound, Array.Empty<string>());

    public static WatchMutationResult Ambiguous(IReadOnlyList<string> candidates) =>
        new(WatchMutationOutcome.Ambiguous, candidates);
}

/// <summary>
/// Bridge between a chat tool and the <c>TraceViewerViewModel</c>
/// state the tools need to read/mutate (watch list, anchors, DBC, seek).
/// </summary>
/// <remarks>
/// Defined in Analysis (not Core) because <see cref="WatchedSignalRow"/>
/// is an Analysis-layer type. The VM implements this interface; tools inject it
/// and are unit-testable with a fake context (no WPF required).
/// <para>
/// <b>Threading:</b> In production, tools are invoked on the WPF UI thread
/// (see <c>ChatFlow.RunChatLoopAsync</c> — <c>ConfigureAwait(true)</c>).
/// <see cref="AddWatchedSignals"/>, <see cref="RefreshAtAnchor"/>,
/// <see cref="RefreshAtAnchorBlue"/>, and <see cref="Seek"/> mutate
/// UI-affined state directly. The VM implementation also supports
/// thread-pool callers via <c>Dispatcher.InvokeAsync</c> for future
/// off-UI-thread invocation.
/// </para>
/// </remarks>
public interface IChatToolContext
{
    /// <summary>Current green-anchor timestamp in seconds. <c>NaN</c> = no green anchor set.</summary>
    double AnchorTimestampSeconds { get; }

    /// <summary>Current blue-anchor timestamp in seconds. <c>NaN</c> = no blue anchor set.</summary>
    double BlueAnchorTimestampSeconds { get; }

    /// <summary>Currently loaded DBC document, or null if none loaded.</summary>
    DbcDocument? CurrentDbc { get; }

    /// <summary>Read-only view of the current watch list.</summary>
    IReadOnlyList<WatchedSignalRow> WatchedSignals { get; }

    /// <summary>Add rows to the watch list and synchronously recompute anchor
    /// values for the new rows using the current anchor timestamps. VM
    /// implementation marshals to the UI thread.</summary>
    void AddWatchedSignals(IEnumerable<WatchedSignalRow> rows);

    /// <summary>v12: Remove a single signal from the watch list by its
    /// SignalKey. <paramref name="messageName"/> disambiguates the
    /// standard/extended messages that share a numeric CAN ID — when it is
    /// omitted and the key hits more than one row, nothing is removed and
    /// <see cref="WatchMutationOutcome.Ambiguous"/> is returned. VM marshals
    /// to UI thread and re-runs RefreshAtAnchor for remaining rows.</summary>
    WatchMutationResult RemoveWatchedSignal(
        string signalKey, string? messageName = null, ChannelId? channel = null);

    /// <summary>Recompute every watch row's green-anchor value at
    /// <paramref name="timestampSeconds"/>. Idempotent (passing the current
    /// anchor ts just re-decodes new rows). VM marshals to UI thread.</summary>
    void RefreshAtAnchor(double timestampSeconds);

    /// <summary>Sister of <see cref="RefreshAtAnchor"/> for the blue anchor.</summary>
    void RefreshAtAnchorBlue(double timestampSeconds);

    /// <summary>Seek the master trace source to <paramref name="timestampSeconds"/>.
    /// Returns false if no master source is loaded.</summary>
    bool Seek(double timestampSeconds);

    // === v12 Step 0: Context queries ===

    /// <summary>Snapshot of trace session metadata (duration, sources,
    /// DBC status, current timestamp). Null-safe when no trace loaded.</summary>
    TraceInfo GetTraceInfo();

    /// <summary>Snapshot of the loaded DBC (message/signal counts, node
    /// list). Returns zero counts when no DBC is loaded.</summary>
    DbcInfo GetDbcInfo();

    // === v12 Step 0: Group management ===

    /// <summary>Creates a signal group, optionally pre-populated with
    /// signal keys. Returns the new group's ID.</summary>
    string CreateGroup(string name, IReadOnlyList<string>? signalKeys);

    /// <summary>Adds signal keys to an existing group. Returns the count
    /// actually added (skips keys already present).</summary>
    int AddToGroup(string groupId, IReadOnlyList<string> signalKeys);

    /// <summary>Removes signal keys from a group. Returns the count
    /// actually removed.</summary>
    int RemoveFromGroup(string groupId, IReadOnlyList<string> signalKeys);

    /// <summary>Attaches analysis notes to a group.</summary>
    void SetGroupNotes(string groupId, string notes);

    /// <summary>Sets a display alias for a watched signal. Pass null to
    /// clear. Same standard/extended disambiguation contract as
    /// <see cref="RemoveWatchedSignal"/>: an ambiguous key touches nothing.</summary>
    WatchMutationResult SetSignalAlias(
        string signalKey, string? alias, string? messageName = null, ChannelId? channel = null);

    /// <summary>Read-only view of all signal groups.</summary>
    IReadOnlyList<WatchedSignalGroup> SignalGroups { get; }

    /// <summary>v12 Step 3: defensive copy of frames for a source.
    /// Returns empty if sourceId is unknown. Used by analysis tools
    /// (get_signal_overview, anomaly_scan, search_signal_trace,
    /// analyze_timing_sequence) to decode signal values.</summary>
    IReadOnlyList<ReplayFrame> GetFrames(string sourceId);

    /// <summary>
    /// 是否运行在 headless（MCP）宿主。headless 会话没有 TraceViewer 窗口，
    /// 锚点、J1939 虚拟帧等窗口级能力不可用；工具据此返回 headless 可执行的措辞，
    /// 而不是让 agent 去操作不存在的窗口。
    /// </summary>
    bool IsHeadless { get; }

    /// <summary>
    /// 当前是否有 J1939 重组数据（4e-3 子 spec §8.2）。
    /// <para>
    /// 虚拟帧由 TraceViewer 窗口的 master source 重组，纯窗口级；独立打开的
    /// AI 视图没有它们。工具层据此给出「无重组数据」的明确答复，而不是
    /// 静默零命中让 AI 把「没有数据」说成「总线上没有」。
    /// </para>
    /// </summary>
    bool HasJ1939Reassembly { get; }

    /// <summary>
    /// 已加载 trace source 的 id 列表。NM 工具用它落实 spec §8.1：
    /// 多源且未显式给 <c>source_id</c> 时必须报错，不能静默取 master。
    /// 未加载任何源时返回空列表。
    /// </summary>
    IReadOnlyList<string> LoadedSourceIds { get; }

    /// <summary>
    /// 取 NM 分析快照。实现方负责：解析 source/channel、在调用线程取帧/DBC 快照、
    /// 合并 sidecar、查缓存，缓存未命中时在后台线程跑 <c>NmAnalyzer</c>。
    /// 多通道 trace 且未指定 channel 时抛 <see cref="InvalidOperationException"/>（提示可用 channel），
    /// 不返回空选择让调用方误以为「没有 NM」；source 不存在（未加载或 source_id 未知）也抛异常。
    /// </summary>
    Task<NmToolSnapshot> GetNmSnapshotAsync(NmToolQuery query, CancellationToken ct);
}
