using System.IO;
using System.Security;
using System.Text.Json.Nodes;
using System.Windows;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;

namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>协调器当前所处的操作阶段（spec §4.2）。保存只在 Idle/Closing 下进行。</summary>
public enum WorkspaceOperation
{ Idle, Preparing, AwaitingResourceChoices, TearingDown, Restoring, Saving, Closing }

/// <summary>
/// 启动恢复的最终结果。<see cref="None"/> 表示尚未尝试；<see cref="Failed"/> 表示
/// 文档不可用（门闩保持 open，旧 AutoSaver 仍可运行）；<see cref="Applied"/> 表示
/// 文档已被接受（Complete/Partial 都算应用，门闩保持 closed）。
/// </summary>
public enum WorkspaceStartupOutcome
{ None, Failed, Applied }

/// <summary>
/// 启动第一阶段（S1–S2）的结果。<see cref="NeedsAsyncCompletion"/> 为 true 时
/// 骨架与暂存已建立，资源管线/重放/Finalize 由启动续体（Task 7）收尾。
/// </summary>
public sealed record WorkspaceStartupResolution(
    WorkspaceStartupOutcome Outcome,
    string? Path,
    bool NeedsAsyncCompletion,
    IReadOnlyList<string> Warnings,
    string? Message);

/// <summary>
/// 启动续体（S3–S6）的最终结果。Complete 为 false 表示部分恢复：会话已进入
/// untitled dirty，文档底座按 original 保留；Message 携带结构化失败原因。
/// </summary>
public sealed record WorkspaceStartupCompletion(
    WorkspaceStartupOutcome Outcome,
    bool Complete,
    IReadOnlyList<string> Warnings,
    string? Message);

/// <summary>壳上报的活视图条目：实例 id、类型 id 与当前生命周期状态。</summary>
public sealed record WorkspaceLiveView(
    string InstanceId, string TypeId, ViewInstanceState State);

/// <summary>最近工作区文件（MRU）写入接缝，由组合根接真实列表。</summary>
public interface IWorkspaceRecentSink
{
    void Add(string path);
}

/// <summary>工作区文件异步加载接缝（打开流程使用；Task 8 只落契约）。</summary>
public interface IWorkspaceDocumentLoader
{
    Task<WorkspaceLoadResult> LoadAsync(string path, CancellationToken ct);
}

/// <summary>
/// 一次工作区操作的取消令牌与代数。<see cref="Generation"/> 用于丢弃迟到的
/// Prepare 结果：只有代数仍是最新一次操作的结果才允许应用。
/// 令牌持有 <see cref="CancellationTokenSource"/>，由协调器在操作结束时释放。
/// </summary>
public sealed class WorkspaceOperationToken : IDisposable
{
    private readonly CancellationTokenSource _cts;

    public WorkspaceOperationToken(int generation, CancellationToken parent)
    {
        Generation = generation;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(parent);
    }

    public int Generation { get; }

    public bool IsCancelled => _cts.IsCancellationRequested;

    public CancellationToken LinkedToken => _cts.Token;

    public void Cancel()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 令牌生命周期由协调器管理；已释放后取消是幂等空操作。
        }
    }

    /// <summary>释放底层 linked CTS；调用方必须保证此后不再访问 <see cref="LinkedToken"/>。</summary>
    public void Dispose() => _cts.Dispose();
}

/// <summary>关闭/切换前用户对未保存改动的选择。</summary>
public enum WorkspaceCloseChoice
{ Save, Discard, Cancel }

/// <summary>
/// 关闭/切换前的保存询问。Task 8 只定义契约，Task 11 接真实窗口；
/// 测试用 AlwaysSavePrompt 固定返回 Save。
/// </summary>
public interface IWorkspaceClosePrompt
{
    WorkspaceCloseChoice Ask(string title, string message, Window? owner);
}

/// <summary>资源恢复决策结果：用户选择集合；取消时 <see cref="Cancelled"/> 为 true。</summary>
public sealed record WorkspaceResourceChoiceResult(
    IReadOnlyList<WorkspaceResourceDecision> Resources,
    IReadOnlyList<WorkspaceBindingDecision> Bindings,
    bool Cancelled)
{
    public static WorkspaceResourceChoiceResult Cancel() => new([], [], true);
}

/// <summary>
/// 资源恢复选择提示（缺失/变化/未解析时收集用户决策）。未配置时协调器按取消处理：
/// 绝不静默自动选择或丢弃资源（spec §5.2）。
/// </summary>
public interface IWorkspaceResourceChoicePrompt
{
    /// <summary>展示资源状态并收集决策；用户取消返回 Cancelled=true。</summary>
    WorkspaceResourceChoiceResult Ask(WorkspaceRestorePlan plan, Window? owner);
}

/// <summary>
/// 停靠壳适配器：协调器通过它捕获/应用布局并操作视图实例。
/// 第三方停靠库只能出现在实现里；真实实现由 Task 14/15 接线，
/// 测试用 TestWorkspaceShellAdapter。
/// </summary>
public interface IWorkspaceShellAdapter
{
    /// <summary>壳完成一次视图物化后触发（含用户重新打开 hidden 视图）。</summary>
    event Action<string>? ViewMaterialized;

    /// <summary>视图即将被移除、VM 仍存活时触发；必须在 Dispose 之前。</summary>
    event Action<string>? ViewRemoving;

    /// <summary>当前已实例化的视图（含 hidden/failed 占位）。</summary>
    IReadOnlyList<WorkspaceLiveView> LiveViews { get; }

    /// <summary>当前活动视图实例；无活动内容时为 null。</summary>
    string? ActiveViewInstanceId { get; }

    /// <summary>捕获真实停靠树（保存前调用，不能返回旧快照）。</summary>
    WorkspaceDockTree CaptureLayout();

    /// <summary>重建停靠树骨架；失败的浮动窗口由返回值上报。</summary>
    WorkspaceLayoutApplyResult ApplyLayout(WorkspaceDockTree layout);

    /// <summary>
    /// 保留现有附件的布局重建：只重排停靠/浮动骨架，不关闭视图、不重建
    /// View / ViewModel 实例。任何一步失败必须抛出，由协调器用操作前捕获的
    /// 布局再次调用本方法回滚。返回值是不阻断成功降级 warning（如浮动窗回退主屏）。
    /// </summary>
    IReadOnlyList<string> RebuildLayoutPreservingAttachments(WorkspaceDockTree layout);

    /// <summary>应用默认布局（新建无标题工作区时）。</summary>
    void ApplyDefaultLayout();

    /// <summary>布局里是否已有该实例的骨架锚点。</summary>
    bool IsViewPlaced(string instanceId);

    /// <summary>清空宿主实例登记（破坏性切换前的第一阶段）。</summary>
    void ResetInstances();

    /// <summary>把恢复出来的实例身份登记进控制器（不创建视图）。</summary>
    void AdoptInstance(string instanceId, string typeId, int ordinal);

    /// <summary>实际创建视图实例并挂到既有锚点。</summary>
    void Materialize(string instanceId);

    /// <summary>激活已挂载的视图。</summary>
    void Activate(string instanceId);

    /// <summary>关闭视图；失败时返回 false（内容仍保留）。</summary>
    bool CloseView(string instanceId);

    /// <summary>把未知类型的视图登记为占位。</summary>
    void RegisterUnknownView(string instanceId, string typeId);

    /// <summary>询问用户是否继续切换；false 表示取消。</summary>
    bool ConfirmSwitch(string title, string message);

    /// <summary>停止所有运行时活动，等待完成。</summary>
    Task StopAllForSwitchAsync(CancellationToken ct);

    /// <summary>执行延迟的最终写入（关闭前的最后一轮落盘）。</summary>
    void RunFinalWrites();

    /// <summary>开启/结束批量拆除模式（抑制逐个视图的提示）。</summary>
    void SetBulkTeardown(bool active);

    /// <summary>捕获布局偏好（compactTables 等）；壳不知道时为 null。</summary>
    WorkspaceLayoutPreferences? CapturePreferences();

    /// <summary>把文档里的布局偏好应用到当前选项（打开/新建/启动恢复时调用）。</summary>
    void ApplyPreferences(WorkspaceLayoutPreferences? preferences);

    /// <summary>视图是否已被用户显式关闭（区别于“恢复失败”）。</summary>
    bool IsRemoved(string instanceId);
}

/// <summary>打开工作区的结果。取消时 <see cref="Ok"/> 为 false 且身份保持原样。</summary>
public sealed record WorkspaceOpenResult(
    bool Ok, WorkspaceLoadError? Error, string? Message, IReadOnlyList<string> Warnings, string? Path);

/// <summary>
/// 布局重置结果。取消/失败时 <see cref="Ok"/> 为 false 且不改变工作区身份
/// （回滚也失败时由协调器进入未命名脏状态并明确上报）。
/// </summary>
public sealed record WorkspaceResetResult(
    bool Ok, string? Message, IReadOnlyList<string> Warnings);

/// <summary>
/// 关闭流程的既有确认与收尾钩子：退出风险确认、脚本草稿刷写、不可取消的
/// best-effort 最终写入（HIL 状态/窗口几何等由组合根注入）。
/// <see cref="ChooseSavePath"/> 在关闭保存时真未命名（<c>WorkspaceSession.CurrentPath</c>
/// 为 null：无标题工作区 / 部分切换之后）才被调用，启动关闭与普通关闭两条路径同口径；
/// 返回 null 表示用户取消。
/// </summary>
public sealed record WorkspaceClosingHooks(
    Func<bool> ConfirmExitRisks,
    Func<bool> FlushScriptDraft,
    Action RunFinalWrites,
    Func<Window?, string?>? ChooseSavePath = null);

/// <summary>关闭决策：<see cref="Exit"/> 允许窗口关闭；<see cref="Stay"/> 取消本次关闭。</summary>
public enum WorkspaceClosingDecision { Exit, Stay }

/// <summary>
/// 工作区协调器（spec §4.2/§6.3）：保存管线（捕获 live 布局与视图状态 → codec →
/// 合并底座 → 写盘）、打开/新建事务（确认 → 停止 → 拆除 → 恢复 → 提交身份）、
/// 部分恢复的保存投影与恰好一次的关闭管道（三向提示 + 收尾写入）。
/// </summary>
public sealed class WorkspaceCoordinator
{
    private readonly WorkspaceStore _store;
    private readonly WorkspaceViewStateCodecRegistry _codecs;
    private readonly WorkspaceSession _session;
    private readonly IWorkspaceShellAdapter _shell;
    private readonly IWorkspaceRecentSink _recent;
    private readonly ILogger<WorkspaceCoordinator> _logger;
    private readonly IWorkspaceDocumentLoader _loader;
    private readonly WorkspaceViewRegistry _registry;
    private WorkspaceDocument? _currentDocument;
    private WorkspaceOperationToken? _activeToken;
    private int _generation;
    private bool _partialRestore;

    // 启动状态机（S1–S6）。_startupPending 跨越 BeginStartup 的同步阶段，
    // 由启动续体（Task 7）消费并负责最终的 token/恢复作用域收尾。
    private WorkspaceRestoreGate _restoreGate;
    private WorkspaceDocument? _startupDocument;
    private string? _startupPath;
    private bool _startupPending;
    private WorkspaceStartupOutcome _startupOutcome = WorkspaceStartupOutcome.None;

    /// <summary>
    /// S2 骨架/物化是否部分失败。BeginStartup 只放 warning 字符串；续体在 Finalize
    /// 前必须与 staging 的恢复数量一起收敛进 _partialRestore（Complete 只看该字段）。
    /// </summary>
    private bool _startupSkeletonPartial;

    /// <summary>
    /// 骨架（文档布局、默认布局、空骨架）全部构建失败：当前停靠树不完整，
    /// 不得再作为保存投影。保存必须返回 CaptureFailed，直到下一次骨架成功建立。
    /// </summary>
    private bool _skeletonUnavailable;

    /// <summary>
    /// 启动期间关闭请求的用户最终选择。异步启动续体在关闭决策在途时必须停在
    /// <see cref="ContinueStartupAsync"/> 闸门，Save/Discard 确认后不得再推进。
    /// </summary>
    private enum WorkspaceStartupCloseDecision { Continue, Save, Discard }

    /// <summary>启动关闭协议在途（含三向提示打开期间）；嵌套关闭只 Stay，不重入第二个提示。</summary>
    private bool _startupClosePending;

    /// <summary>启动关闭协议的异步闸门；Continue 只由 <see cref="ResumeStartup"/> 完成。</summary>
    private TaskCompletionSource<WorkspaceStartupCloseDecision>? _startupCloseDecision;

    /// <summary>进入启动关闭协议前的状态；取消关闭时必须原样恢复。</summary>
    private WorkspaceOperation _previousStartupState;

    /// <summary>
    /// 资源选择提示返回前到达的关闭请求。提示是模态的，关闭协议必须延迟到
    /// <see cref="CompleteStartupRestoreAsync"/> 从 AskResourceChoices 返回后执行。
    /// </summary>
    private (Window? Owner, WorkspaceClosingHooks Hooks, Action<WorkspaceSaveResult>? OnSaveFailure)?
        _deferredStartupClose;

    private IWorkspaceClosePrompt _closePrompt;

    /// <summary>
    /// 本次关闭的显式 attempt；用它而不是 State 判断重入，因为
    /// Closing 内保存时 State 会暂时变成 Saving。提交后保留 Committed=true。
    /// </summary>
    private ClosingAttempt? _closingAttempt;

    /// <summary>收尾写入已完成、退出已提交；后续关闭重入直接放行且不重跑任何确认。</summary>
    private bool _exitCommitted;

    private sealed class ClosingAttempt
    {
        public required WorkspaceOperationToken Token { get; init; }
        public bool Committed { get; set; }
    }

    /// <summary>
    /// 恢复记账的最终结果：<see cref="Complete"/> 为 false 表示部分恢复（未命名脏状态）；
    /// <see cref="DecisionDirty"/> 表示本次恢复有资源决策写回文档，Complete 也必须保持脏。
    /// </summary>
    private sealed record FinalizeOutcome(
        bool Complete, bool DecisionDirty, List<string> Warnings);

    private readonly Dictionary<string, JsonNode> _pinnedViewStates = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failedViewInstances = new(StringComparer.Ordinal);

    /// <summary>
    /// Remove→Create：视图被移除前捕获的最新 state。用户重开同一 instanceId 时优先
    /// 用它应用；保存成功或切换工作区（teardown）后清空，回落到当前文档 state。
    /// </summary>
    private readonly Dictionary<string, JsonNode> _removedViewStates = new(StringComparer.Ordinal);

    /// <summary>
    /// Ruling P9：协调器自身物化（MaterializeOne）期间抑制 Shell.ViewMaterialized
    /// 回流的二次 Apply；直接 Apply 仍由 MaterializeOne 负责。计数支持嵌套。
    /// </summary>
    private int _materializingFromCoordinator;

    // 9b 资源恢复/保存投影。全部可空：文档无 resources/sessionBindings 时 9a 行为不变。
    private readonly IWorkspaceRecoveryHost? _recoveryHost;
    private readonly IWorkspaceResourceChoicePrompt? _choicePrompt;
    private readonly IWorkspaceContentHasher? _contentHasher;
    private WorkspaceRestoreOverlay _overlay = new();

    // 9c 视图状态身份上下文：resolver 由打开/恢复流程安装，保存与物化时经
    // BuildViewStateContext 传给 codec。Task 1 只接空 resolver，行为与 9a 一致。
    private IWorkspaceSourceIdentityResolver _sourceResolver =
        WorkspaceSourceIdentityResolver.Empty;
    private Dictionary<string, string> _persistedSourceIdRemap = new(StringComparer.Ordinal);
    private HashSet<string> _unresolvedPersistedSourceIds = new(StringComparer.Ordinal);

    /// <summary>SaveCoreAsync 捕获的 live 投影；只在保存事务内有效。</summary>
    private JsonArray? _capturedResources;
    private JsonArray? _capturedBindings;
    private IReadOnlyList<string> _capturedProjectionWarnings = [];
    private bool _hasCapturedProjection;

    /// <summary>
    /// 本次打开真正恢复成功的资源/binding（来自 staging 结果）。保存 overlay 只对
    /// 未恢复项保留 Original；已恢复项归 live 投影所有，用户卸载后必须消失。
    /// 生命周期直到下一次成功打开/新建/启动恢复。
    /// </summary>
    private HashSet<string> _restoredResourceIds = new(StringComparer.Ordinal);
    private HashSet<string> _restoredBindingKeys = new(StringComparer.Ordinal);

    public WorkspaceCoordinator(
        WorkspaceStore store,
        IWorkspaceDocumentLoader loader,
        WorkspaceViewRegistry registry,
        WorkspaceViewStateCodecRegistry codecs,
        WorkspaceSession session,
        IWorkspaceShellAdapter shell,
        IWorkspaceClosePrompt closePrompt,
        IWorkspaceRecentSink recent,
        ILogger<WorkspaceCoordinator> logger,
        IWorkspaceRecoveryHost? recoveryHost = null,
        IWorkspaceResourceChoicePrompt? choicePrompt = null,
        IWorkspaceContentHasher? contentHasher = null,
        WorkspaceRestoreGate? restoreGate = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _loader = loader ?? throw new ArgumentNullException(nameof(loader));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _codecs = codecs ?? throw new ArgumentNullException(nameof(codecs));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _shell = shell ?? throw new ArgumentNullException(nameof(shell));
        _closePrompt = closePrompt ?? throw new ArgumentNullException(nameof(closePrompt));
        _recent = recent ?? throw new ArgumentNullException(nameof(recent));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _recoveryHost = recoveryHost;
        _choicePrompt = choicePrompt;
        _contentHasher = contentHasher;
        // Task 9：生产组合根注入进程级单例；未注入（测试/设计器）时保持原行为。
        _restoreGate = restoreGate ?? new WorkspaceRestoreGate();

        // Task 15：壳生命周期事件。订阅集中在主构造器；With* 克隆各自新建实例、
        // 各自订阅，不再在克隆路径重复挂接。
        _shell.ViewRemoving += OnViewRemoving;
        _shell.ViewMaterialized += OnViewMaterialized;
    }

    public WorkspaceOperation State { get; private set; } = WorkspaceOperation.Idle;

    /// <summary>最近一次启动恢复的结果；App 用它决定是否跳过旧 AutoSaver（Task 9）。</summary>
    public WorkspaceStartupOutcome StartupOutcome => _startupOutcome;

    /// <summary>
    /// 工作区身份提交事件（壳层唯一身份写入口）：启动/打开完整成功带新路径，
    /// 部分恢复（含拆除后取消）用 null 清空身份；另存为成功带新路径，新建在
    /// 拆除点提交 null。壳层不得再自行回读 <see cref="WorkspaceSession.CurrentPath"/>。
    /// </summary>
    public event Action<string?>? WorkspacePathCommitted;

    public WorkspaceSession Session => _session;

    public WorkspaceDocument? CurrentDocument => _currentDocument;

    /// <summary>当前工作区是否处于“部分恢复 / 拆除后未命名”状态（保存以 live 布局为准）。</summary>
    internal bool IsPartialRestore => _partialRestore;

    /// <summary>测试探针：异步保存是否仍持有上一次捕获的 live 投影。</summary>
    internal bool HasCapturedProjectionForTest => _hasCapturedProjection;

    /// <summary>测试探针：overlay 是否仍有原始底座/ live 条目。</summary>
    internal bool HasOverlayEntriesForTest => _overlay.HasEntries;

    internal IWorkspaceRecentSink Recent => _recent;

    /// <summary>
    /// 更新最近工作区列表。MRU 只是辅助索引：保存/打开已经成功后，
    /// 它的 IO 失败只能降级为日志，绝不能把完成的操作回报为失败。
    /// </summary>
    private void RecordRecent(string path)
    {
        try
        {
            _recent.Add(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or SecurityException or ArgumentException or NotSupportedException)
        {
            _logger.LogWarning(ex, "failed to update recent workspace list: {Path}", path);
        }
    }

    /// <summary>
    /// 保存到当前路径。失败一律返回结构化结果并保持 dirty/身份不变；
    /// 只有写盘与内存底座重建都成功后才按捕获代数清脏。
    /// </summary>
    public WorkspaceSaveResult SaveCore(WorkspaceOperationToken? closingToken = null)
    {
        // Closing 期间只有关闭管线（携带其 attempt token）可以保存；菜单/命令触发的
        // 无令牌保存必须被拒绝，避免与恰好一次的收尾流程竞争（Task 15）。
        if (State is not WorkspaceOperation.Idle
            && (State != WorkspaceOperation.Closing || closingToken is null))
            return BusySave();
        if (closingToken?.IsCancelled == true)
            return new WorkspaceSaveResult(false, null, "cancelled", []);

        var previous = State;
        State = WorkspaceOperation.Saving;
        try
        {
            // 关闭走同步 SaveCore：有恢复宿主时必须先捕获 live 源，否则刚加载/卸载的
            // Trace/Replay 源会随退出丢失。没有宿主（9a/未配置）保持旧路径不变。
            if (_recoveryHost is not null)
            {
                try
                {
                    // WPF 关闭发生在 UI 线程；CaptureLiveProjectionAsync 内部全部
                    // ConfigureAwait(false)，GetResult 不会与 dispatcher 互等。
                    CaptureLiveProjectionAsync(_session.CurrentPath, CancellationToken.None)
                        .GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    ClearCapturedProjection();
                    return new WorkspaceSaveResult(false, null, "cancelled", []);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                    or InvalidOperationException or ArgumentException or NotSupportedException)
                {
                    _logger.LogWarning(ex, "workspace live projection capture failed during sync save");
                    ClearCapturedProjection();
                    return new WorkspaceSaveResult(
                        false, WorkspaceSaveError.CaptureFailed, ex.Message, []);
                }

                try
                {
                    var result = SaveCoreCore(closingToken);
                    if (!result.Ok) ClearCapturedProjection();
                    return result;
                }
                catch
                {
                    ClearCapturedProjection();
                    throw;
                }
            }

            return SaveCoreCore(closingToken);
        }
        finally
        {
            State = previous;
        }
    }

    /// <summary>
    /// 同步保存主体（9a 行为）：不发起新的 live 捕获，沿用当前 overlay 与文档底座。
    /// 调用方必须已完成 State 门禁。
    /// </summary>
    private WorkspaceSaveResult SaveCoreCore(WorkspaceOperationToken? closingToken)
    {
        var captureRevision = _session.Revision;
        var warnings = new List<string>();
        var document = BuildDocument(
            warnings, out var liveViews, out var captureError, out var captureMessage);
        warnings.AddRange(_capturedProjectionWarnings);
        if (document is null)
            return new WorkspaceSaveResult(false, captureError, captureMessage, warnings);

        var path = _session.CurrentPath;
        if (path is null)
        {
            return new WorkspaceSaveResult(false, WorkspaceSaveError.InvalidPath,
                "工作区尚未命名，必须另存为", warnings);
        }

        if (closingToken?.IsCancelled == true)
            return new WorkspaceSaveResult(false, null, "cancelled", warnings);

        var saved = _store.Save(document, path);
        warnings.AddRange(saved.Warnings);
        if (!saved.Ok)
            return new WorkspaceSaveResult(false, saved.Error, saved.Message, warnings);

        WorkspaceDocument parsed;
        try
        {
            parsed = ParseSaved(document, path);
        }
        catch (Exception ex)
        {
            // 文件已成功替换，但内存底座解析失败：显式报错，不更新身份/dirty。
            _logger.LogError(ex, "workspace document reload after save failed");
            return new WorkspaceSaveResult(
                false, WorkspaceSaveError.Serialization, ex.Message, warnings);
        }

        _session.MarkSaved(captureRevision);
        // Task 16：文档已真正写盘成功，才允许 live codec 改变恢复会话
        // （Pending→DeferredOriginal）。失败/取消路径绝不会走到这里。
        NotifyViewStatesSaved(liveViews);
        ResetCapturedProjection();
        _currentDocument = parsed;
        _partialRestore = false;
        // 保存成功后当前文档已是权威 state：Remove→Create 缓存使命结束。
        _removedViewStates.Clear();
        // 已经有 live 条目且声明了 codec 的失败视图视为已解决；未知占位继续 pin。
        _failedViewInstances.RemoveWhere(id =>
            liveViews.Any(v => v.InstanceId == id && _codecs.TryGet(v.TypeId, out _)));
        return new WorkspaceSaveResult(true, null, null, warnings);
    }

    /// <summary>
    /// 另存为。只有写盘成功后才接管新路径与 MRU；任何失败都保持旧身份与脏标记。
    /// </summary>
    public WorkspaceSaveAsResult SaveAsCore(
        string newPath, WorkspaceOperationToken? closingToken = null)
    {
        // 与 SaveCore 同口径：Closing 只允许携带关闭 attempt token 的保存。
        if (State is not WorkspaceOperation.Idle
            && (State != WorkspaceOperation.Closing || closingToken is null))
            return BusySaveAs();
        if (closingToken?.IsCancelled == true)
            return new WorkspaceSaveAsResult(false, null, "cancelled", [], null);

        var previous = State;
        State = WorkspaceOperation.Saving;
        try
        {
            // 与 SaveAsCoreAsync 同口径：有恢复宿主时必须先捕获 live 源投影，否则
            // 刚加载/卸载的 Trace/Replay 源会随这次另存丢失。关闭保存（未命名工作区
            // 点「是」→ 选路径）走的正是这条同步路径，漏捕获就等于把源丢在文件外。
            // 基准用 ResourceRebaseBasePath：此时 _session.CurrentPath 可能为 null，
            // 直接传它会让 CaptureLiveProjectionAsync 提前 return。
            if (_recoveryHost is not null)
            {
                try
                {
                    // WPF 关闭发生在 UI 线程；CaptureLiveProjectionAsync 内部全部
                    // ConfigureAwait(false)，GetResult 不会与 dispatcher 互等。
                    CaptureLiveProjectionAsync(ResourceRebaseBasePath(newPath), CancellationToken.None)
                        .GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    ClearCapturedProjection();
                    return new WorkspaceSaveAsResult(false, null, "cancelled", [], null);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                    or InvalidOperationException or ArgumentException or NotSupportedException)
                {
                    _logger.LogWarning(ex, "workspace live projection capture failed during sync save-as");
                    ClearCapturedProjection();
                    return new WorkspaceSaveAsResult(
                        false, WorkspaceSaveError.CaptureFailed, ex.Message, [], null);
                }

                try
                {
                    var result = SaveAsCoreCore(newPath, closingToken);
                    if (!result.Ok) ClearCapturedProjection();
                    return result;
                }
                catch
                {
                    ClearCapturedProjection();
                    throw;
                }
            }

            return SaveAsCoreCore(newPath, closingToken);
        }
        finally
        {
            State = previous;
        }
    }

    /// <summary>同步另存为主体；调用方必须已完成 State 门禁。</summary>
    private WorkspaceSaveAsResult SaveAsCoreCore(
        string newPath, WorkspaceOperationToken? closingToken = null)
    {
        var warnings = new List<string>();
        var document = BuildDocument(
            warnings, out var liveViews, out var captureError, out var captureMessage);
        warnings.AddRange(_capturedProjectionWarnings);
        if (document is null)
            return new WorkspaceSaveAsResult(false, captureError, captureMessage, warnings, null);

        if (closingToken?.IsCancelled == true)
            return new WorkspaceSaveAsResult(false, null, "cancelled", warnings, null);

        // 部分恢复/未命名工作区没有当前路径，但仍需用原始文档的 OriginPath 重定位
        // resources[].path（Task 8）；基准表达式与 live 投影共用。
        var oldPath = ResourceRebaseBasePath(newPath);
        var saved = _store.SaveAs(document, oldPath, newPath);
        warnings.AddRange(saved.Warnings);
        if (!saved.Ok)
            return new WorkspaceSaveAsResult(false, saved.Error, saved.Message, warnings, null);

        WorkspaceDocument parsed;
        try
        {
            parsed = ParseSaved(saved.Document!, newPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "workspace document reload after save-as failed");
            return new WorkspaceSaveAsResult(
                false, WorkspaceSaveError.Serialization, ex.Message, warnings, null);
        }

        _session.SetWorkspace(newPath);
        // 另存为同样以成功写盘为唯一提交点：通知 live codec 后 Pending 才转 Deferred。
        NotifyViewStatesSaved(liveViews);
        RecordRecent(newPath);
        // 另存为是用户命令路径里唯一会改变已提交身份的提交点（Finalize 之外）。
        // 壳只订阅 WorkspacePathCommitted，不再自行回读 Session。
        WorkspacePathCommitted?.Invoke(newPath);
        ResetCapturedProjection();
        _currentDocument = parsed;
        _partialRestore = false;
        // 另存为成功同样是文档权威：丢弃关闭前捕获的临时 state。
        _removedViewStates.Clear();
        _failedViewInstances.RemoveWhere(id =>
            liveViews.Any(v => v.InstanceId == id && _codecs.TryGet(v.TypeId, out _)));
        return new WorkspaceSaveAsResult(true, null, null, warnings, saved.Document);
    }

    /// <summary>
    /// 保存成功钩子（Task 16）：只通知 <see cref="BuildDocument"/> 已返回的 live codec。
    /// 钩子异常只记 warning，不得把已完成的写盘回报为失败，也不得阻断其他视图的钩子。
    /// </summary>
    private void NotifyViewStatesSaved(IReadOnlyList<WorkspaceLiveView> liveViews)
    {
        foreach (var liveView in liveViews)
        {
            if (!_codecs.TryGet(liveView.TypeId, out var codec)
                || codec is not IWorkspaceViewStateCodecSaveAware saveAware)
            {
                continue;
            }

            try
            {
                saveAware.OnWorkspaceSaved(liveView.InstanceId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex, "workspace saved hook failed for {Instance}", liveView.InstanceId);
            }
        }
    }

    /// <summary>
    /// 异步保存：先捕获 live 源投影（resources/sessionBindings），再走同步主体。
    /// 文档无资源/绑定时投影可能为空，overlay 会补回原始底座，不会静默丢项。
    /// </summary>
    public async Task<WorkspaceSaveResult> SaveCoreAsync(
        WorkspaceOperationToken? closingToken = null, CancellationToken ct = default)
    {
        if (State is not WorkspaceOperation.Idle
            && (State != WorkspaceOperation.Closing || closingToken is null))
            return BusySave();
        if (closingToken?.IsCancelled == true)
            return new WorkspaceSaveResult(false, null, "cancelled", []);

        var previous = State;
        State = WorkspaceOperation.Saving;
        try
        {
            try
            {
                await CaptureLiveProjectionAsync(_session.CurrentPath, ct).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                ClearCapturedProjection();
                return new WorkspaceSaveResult(false, null, "cancelled", []);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                // 捕获/投影失败必须零写盘并保持 dirty/身份不变，不能裸抛。
                // WorkspaceLiveProjection 会把非法 source path 交给 Path.GetFullPath，
                // 后者抛 ArgumentException/NotSupportedException；它们同样是捕获失败。
                _logger.LogWarning(ex, "workspace live projection capture failed");
                ClearCapturedProjection();
                return new WorkspaceSaveResult(
                    false, WorkspaceSaveError.CaptureFailed, ex.Message, []);
            }

            try
            {
                var result = SaveCoreCore(closingToken);
                if (!result.Ok) ClearCapturedProjection();
                return result;
            }
            catch
            {
                // 任何意外异常都不得把本次捕获留下的投影留给后续同步保存。
                ClearCapturedProjection();
                throw;
            }
        }
        finally
        {
            State = previous;
        }
    }

    /// <summary>
    /// SaveAs 的资源相对路径基准：原始文档位置优先，其次会话路径；两者都缺失时
    /// 以目标路径自身为基准（未命名工作区没有可重定位的旧基准）。
    /// live 投影与 <see cref="WorkspaceStore.SaveAs"/> 必须共用这一个表达式，
    /// 否则以目标目录投影出的相对路径会被 Store 再按旧目录重写一次。
    /// </summary>
    private string ResourceRebaseBasePath(string newPath)
        => _currentDocument?.OriginPath ?? _session.CurrentPath ?? newPath;

    /// <summary>异步另存为：先捕获 live 源投影，再走同步主体。</summary>
    public async Task<WorkspaceSaveAsResult> SaveAsCoreAsync(
        string newPath, CancellationToken ct = default)
    {
        if (State != WorkspaceOperation.Idle)
            return BusySaveAs();

        // 目标路径先按同步 SaveAs 的同口径校验：非法目标必须是 InvalidPath，
        // 不能因为先做投影而把分类改写成 CaptureFailed。
        if (WorkspaceStore.FullPathError(newPath) is { } pathError)
            return new WorkspaceSaveAsResult(
                false, WorkspaceSaveError.InvalidPath, pathError, [], null);

        var previous = State;
        State = WorkspaceOperation.Saving;
        try
        {
            try
            {
                // 投影与 Store 的路径重写必须使用同一个旧基准：Store 负责把旧基准
                // 下的相对路径重写为目标相对路径，这里提前按目标目录投影会造成二次重写。
                await CaptureLiveProjectionAsync(ResourceRebaseBasePath(newPath), ct)
                    .ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                ClearCapturedProjection();
                return new WorkspaceSaveAsResult(false, null, "cancelled", [], null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                _logger.LogWarning(ex, "workspace live projection capture failed");
                ClearCapturedProjection();
                return new WorkspaceSaveAsResult(
                    false, WorkspaceSaveError.CaptureFailed, ex.Message, [], null);
            }

            try
            {
                var result = SaveAsCoreCore(newPath);
                if (!result.Ok) ClearCapturedProjection();
                return result;
            }
            catch
            {
                // 捕获投影可能已按旧基准/目标基准重写；失败后不得留给后续同步保存。
                ClearCapturedProjection();
                throw;
            }
        }
        finally
        {
            State = previous;
        }
    }

    /// <summary>未命名时先询问另存路径再异步保存；选择器返回空表示用户取消。</summary>
    public async Task<WorkspaceSaveResult> SaveAsync(
        Func<string?> choosePath, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(choosePath);
        // busy 优先：非 Idle 时不得先弹保存对话框再把保存拒绝掉。
        if (State != WorkspaceOperation.Idle)
            return BusySave();

        var path = _session.CurrentPath ?? choosePath();
        if (string.IsNullOrWhiteSpace(path))
            return new WorkspaceSaveResult(false, null, "cancelled", []);

        if (_session.CurrentPath is null)
        {
            var saveAs = await SaveAsCoreAsync(path, ct).ConfigureAwait(true);
            return new WorkspaceSaveResult(
                saveAs.Ok, saveAs.Error, saveAs.Message, saveAs.Warnings);
        }

        return await SaveCoreAsync(ct: ct).ConfigureAwait(true);
    }

    public Task<WorkspaceSaveAsResult> SaveAsAsync(string newPath, CancellationToken ct = default)
        => SaveAsCoreAsync(newPath, ct);

    /// <summary>
    /// 把 live 运行时源投影成 resources[]/sessionBindings[] 并写入 overlay。
    /// 异步保存（SaveCoreAsync/SaveAsCoreAsync）与同步关闭保存（SaveCore，
    /// 有 recovery host 时）共用；无恢复宿主的 9a 文档不走投影。
    /// <paramref name="workspacePath"/> 是相对路径基准（即文档当前/旧位置）；SaveAs 时
    /// 由 <see cref="WorkspaceStore.SaveAs"/> 统一重写到目标目录，这里不得提前按目标投影。
    /// 方法只做纯内存投影，内部 await 使用 ConfigureAwait(false)，因此同步保存可在
    /// UI 线程上安全阻塞等待。
    /// </summary>
    private async Task CaptureLiveProjectionAsync(string? workspacePath, CancellationToken ct)
    {
        if (_recoveryHost is null || string.IsNullOrWhiteSpace(workspacePath)) return;

        var liveSources = await _recoveryHost.CaptureLiveSourcesAsync(ct).ConfigureAwait(false);
        // 解析当前底座；底座的错误在打开阶段已处理，这里按空底座降级并记录，
        // 绝不因为投影输入异常而把已有保存流程变成裸异常。
        WorkspaceResourceParseResult parsed;
        if (_currentDocument is null)
        {
            parsed = WorkspaceResourceParseResult.Empty;
        }
        else
        {
            try
            {
                parsed = WorkspaceResourceDocument.Parse(_currentDocument);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "workspace projection parse failed; using empty base");
                parsed = WorkspaceResourceParseResult.Empty;
            }
        }

        var projection = WorkspaceLiveProjection.Project(
            parsed, liveSources, workspacePath, _session.NewPersistedSourceId,
            () => "resource:" + Guid.NewGuid().ToString("D"));
        // 9e C2：恢复分析在途时 UDS 没有 live 源，但配置仍在视图里；已恢复的
        // UDS 资源/binding 必须留在 Original，否则本次保存会丢掉引用。
        var restoredResourceIds = _restoredResourceIds;
        var restoredBindingKeys = _restoredBindingKeys;
        if (ShouldRetainUdsOfflineOriginal(
                _currentDocument, _shell.LiveViews,
                _pinnedViewStates.Keys.ToHashSet(StringComparer.Ordinal), liveSources))
        {
            var udsResourceIds = parsed.Bindings
                .Where(b => b.Domain == WorkspaceSourceDomain.UdsOffline
                         && b.ResourceId is not null)
                .Select(b => b.ResourceId!)
                .ToHashSet(StringComparer.Ordinal);
            restoredResourceIds = restoredResourceIds
                .Where(id => !udsResourceIds.Contains(id))
                .ToHashSet(StringComparer.Ordinal);
            restoredBindingKeys = restoredBindingKeys
                .Where(key => !key.StartsWith("binding:UdsOffline:", StringComparison.Ordinal))
                .ToHashSet(StringComparer.Ordinal);
        }

        _overlay.CaptureOriginal(parsed, restoredResourceIds, restoredBindingKeys);
        foreach (var (key, node) in projection.LiveOverlay)
            _overlay.MarkLive(key, node);
        _capturedResources = projection.Resources;
        _capturedBindings = projection.Bindings;
        _capturedProjectionWarnings = projection.Warnings;
        _hasCapturedProjection = true;
    }

    /// <summary>
    /// 9e C2：恢复分析在途时 UDS 没有 live 源，但视图仍打开且带配置；
    /// 此时已 restored 的 UDS 项不得从 Original 排除，否则保存会丢掉引用。
    /// visible 条目还必须仍存在于 live 视图里——_currentDocument 会继续列出已关闭
    /// 的视图，不能据此把引用保留回来。
    /// </summary>
    internal static bool ShouldRetainUdsOfflineOriginal(
        WorkspaceDocument? document,
        IReadOnlyList<WorkspaceLiveView> liveViews,
        IReadOnlySet<string> pinnedViewInstances,
        IReadOnlyList<WorkspaceLiveSource> liveSources)
        => !liveSources.Any(s => s.Domain == WorkspaceSourceDomain.UdsOffline)
           && document?.Views.Any(v =>
                  string.Equals(v.TypeId, "uds.logAnalysis", StringComparison.Ordinal)
                  && v.State is JsonObject state
                  && state["udsOffline"] is JsonObject
                  && (string.Equals(v.Lifecycle, WorkspaceLifecycle.Hidden, StringComparison.Ordinal)
                      || liveViews.Any(l => string.Equals(l.InstanceId, v.InstanceId, StringComparison.Ordinal))
                      || pinnedViewInstances.Contains(v.InstanceId))) == true;

    /// <summary>
    /// 只丢弃本次保存捕获的投影，保留 overlay 底座。异步保存失败后必须调用：
    /// 否则下一次同步保存/关闭保存会把按目标目录投影出的相对路径写进当前文件。
    /// </summary>
    private void ClearCapturedProjection()
    {
        _capturedResources = null;
        _capturedBindings = null;
        _capturedProjectionWarnings = [];
        _hasCapturedProjection = false;
    }

    /// <summary>丢弃 live 投影与 overlay；切换工作区/成功保存后必须回到原始底座。</summary>
    private void ResetCapturedProjection()
    {
        ClearCapturedProjection();
        _overlay.Clear();
    }

    /// <summary>
    /// 未命名时先询问另存路径再保存。选择器返回空表示用户取消（不算失败）。
    /// </summary>
    public WorkspaceSaveResult Save(Func<string?> choosePath)
    {
        ArgumentNullException.ThrowIfNull(choosePath);
        if (State != WorkspaceOperation.Idle)
            return BusySave();
        if (_session.CurrentPath is not null)
            return SaveCore();
        var path = choosePath();
        if (string.IsNullOrWhiteSpace(path))
            return new WorkspaceSaveResult(false, null, "cancelled", []);
        var asResult = SaveAsCore(path);
        return asResult.Ok
            ? new WorkspaceSaveResult(true, null, null, asResult.Warnings)
            : new WorkspaceSaveResult(false, asResult.Error, asResult.Message, asResult.Warnings);
    }

    /// <summary>
    /// 恰好一次的关闭管道（spec §4.3）：入口按“已提交 → 进行中 → 非 Idle”顺序分流。
    /// 取消/失败一律经 <see cref="EndClosingAttempt"/> 释放 attempt 回 Idle；
    /// 提交后保持 Closing，窗口才能关闭。收尾写入是不可取消的 best-effort 阶段。
    /// </summary>
    public WorkspaceClosingDecision HandleClosing(
        Window? owner,
        WorkspaceClosingHooks hooks,
        Action<WorkspaceSaveResult>? onSaveFailure = null)
    {
        ArgumentNullException.ThrowIfNull(hooks);

        // 提交后的继续关闭：不重跑任何确认/保存/收尾写入。
        if (_exitCommitted) return WorkspaceClosingDecision.Exit;
        // 启动关闭协议在途（三向提示的嵌套 dispatcher 可能再次送达 Closing）：
        // 零提示静默拒绝，绝不重入第二个模态提示。
        if (_startupClosePending) return WorkspaceClosingDecision.Stay;
        // 启动恢复期间的关闭走专用协议：启动 token 与恢复作用域必须由它收尾，
        // 不能落进普通 Idle 关闭管道。
        if (_startupPending
            && State is WorkspaceOperation.Restoring or WorkspaceOperation.AwaitingResourceChoices)
        {
            // 资源选择提示是模态的：关闭请求不能在 prompt 的嵌套 dispatcher 里重入。
            // 只记录，等 AskResourceChoices 返回后由启动续体执行关闭协议。
            if (State == WorkspaceOperation.AwaitingResourceChoices)
            {
                _deferredStartupClose = (owner, hooks, onSaveFailure);
                return WorkspaceClosingDecision.Stay;
            }

            return HandleStartupClosing(owner, hooks, onSaveFailure);
        }

        // 嵌套 Close 在提交前到达（覆盖 Closing 与 Closing -> Saving 子阶段）：零提示静默拒绝。
        if (_closingAttempt is { Committed: false }) return WorkspaceClosingDecision.Stay;
        if (State != WorkspaceOperation.Idle) return WorkspaceClosingDecision.Stay;

        var attempt = new ClosingAttempt
        {
            Token = new WorkspaceOperationToken(++_generation, CancellationToken.None),
        };
        _closingAttempt = attempt;
        State = WorkspaceOperation.Closing;

        bool risksConfirmed;
        try
        {
            risksConfirmed = hooks.ConfirmExitRisks();
        }
        catch (Exception ex)
        {
            // 现有退出风险钩子异常按“取消关闭”处理，不能让异常把 attempt 悬挂在 Closing。
            _logger.LogWarning(ex, "exit risk confirmation failed; cancelling close");
            EndClosingAttempt(attempt);
            return WorkspaceClosingDecision.Stay;
        }

        if (!risksConfirmed)
        {
            EndClosingAttempt(attempt);
            return WorkspaceClosingDecision.Stay;
        }

        bool draftFlushed;
        try
        {
            draftFlushed = hooks.FlushScriptDraft();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "script draft flush failed; cancelling close");
            EndClosingAttempt(attempt);
            return WorkspaceClosingDecision.Stay;
        }

        if (!draftFlushed)
        {
            EndClosingAttempt(attempt);
            return WorkspaceClosingDecision.Stay;
        }

        if (_session.IsDirty)
        {
            WorkspaceCloseChoice choice;
            try
            {
                choice = _closePrompt.Ask(
                    "保存工作区", "工作区有未保存的布局修改。\n\n保存 / 放弃 / 取消？", owner);
            }
            catch (Exception ex)
            {
                // 三向提示本身异常拿不到用户选择，按 Cancel 处理并释放 attempt。
                _logger.LogWarning(ex, "workspace close prompt failed; treating as cancel");
                EndClosingAttempt(attempt);
                return WorkspaceClosingDecision.Stay;
            }

            if (choice == WorkspaceCloseChoice.Cancel)
            {
                EndClosingAttempt(attempt);
                return WorkspaceClosingDecision.Stay;
            }

            if (choice == WorkspaceCloseChoice.Save)
            {
                WorkspaceSaveResult saved;
                // 未命名工作区（无标题 / 部分切换后）没有 CurrentPath，SaveCore 只会
                // 返回 InvalidPath。这里必须像启动关闭路径那样先问路径，否则用户点
                // 「是」之后窗口直接关掉、什么都没存，下次打开一切照旧——正是被报告
                // 的症状。SaveCore 自身不弹对话框，它只负责写盘。
                if (_session.CurrentPath is null)
                {
                    string? chosenPath;
                    try
                    {
                        chosenPath = hooks.ChooseSavePath?.Invoke(owner);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "close save-path chooser failed; cancelling close");
                        EndClosingAttempt(attempt);
                        return WorkspaceClosingDecision.Stay;
                    }

                    if (string.IsNullOrWhiteSpace(chosenPath))
                    {
                        // 用户在另存为对话框里取消：等同于选择取消关闭。
                        EndClosingAttempt(attempt);
                        return WorkspaceClosingDecision.Stay;
                    }

                    try
                    {
                        saved = SaveAsResultAsSave(SaveAsCore(chosenPath, attempt.Token));
                    }
                    catch (Exception ex)
                    {
                        // 保存管线内部异常（布局解析、事件订阅者抛错等）不得冒泡出
                        // HandleClosing：attempt 会悬挂在 Closing，此后每次关窗都在
                        // _closingAttempt 守卫处被静默拒绝，应用进入「关不掉也存不了」
                        // 的终态。按失败处理并留在窗口内。
                        _logger.LogError(ex, "workspace close save-as threw; cancelling close");
                        saved = new WorkspaceSaveResult(
                            false, WorkspaceSaveError.IoError, ex.Message, []);
                    }
                }
                else
                {
                    try
                    {
                        saved = SaveCore(attempt.Token);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "workspace close save threw; cancelling close");
                        saved = new WorkspaceSaveResult(
                            false, WorkspaceSaveError.IoError, ex.Message, []);
                    }
                }

                if (!saved.Ok)
                {
                    // 保存失败必须让壳拿到结构化结果（状态栏错误码 + store 诊断）；
                    // 回调本身失败只能记日志，不能改变“取消关闭”的终态。
                    try
                    {
                        onSaveFailure?.Invoke(saved);
                    }
                    catch (Exception callbackEx)
                    {
                        _logger.LogWarning(
                            callbackEx, "workspace close save-failure callback failed");
                    }

                    EndClosingAttempt(attempt);
                    return WorkspaceClosingDecision.Stay;
                }
            }

            // Discard：不写 workspace，也不执行旧 SaveLayout。
        }

        // 收尾写入 best-effort：异常只记录，不取消退出、不重复执行。
        try
        {
            hooks.RunFinalWrites();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "workspace final writes failed; continuing exit");
        }

        attempt.Committed = true;
        _exitCommitted = true;
        State = WorkspaceOperation.Closing;
        return WorkspaceClosingDecision.Exit;
    }

    /// <summary>
    /// 关闭 attempt 的统一终态：取消 token、清空当前 attempt、回到 Idle。
    /// 所有可取消失败分支只能经此释放，不得各自改 State。
    /// </summary>
    private void EndClosingAttempt(ClosingAttempt attempt)
    {
        attempt.Token.Cancel();
        if (ReferenceEquals(_closingAttempt, attempt)) _closingAttempt = null;
        State = WorkspaceOperation.Idle;
    }

    /// <summary>
    /// 启动恢复期间的关闭协议：风险确认 → 草稿刷写 → 三向提示 → 保存或放弃 → 收尾写入。
    /// 与普通关闭不同：Cancel 只恢复启动状态（不释放启动 token/恢复作用域）；
    /// Save/Discard 确认后才创建 ClosingAttempt、取消启动 token 并终止启动恢复。
    /// </summary>
    private WorkspaceClosingDecision HandleStartupClosing(
        Window? owner, WorkspaceClosingHooks hooks, Action<WorkspaceSaveResult>? onSaveFailure)
    {
        // 已有启动关闭决策在途：嵌套关闭静默拒绝。
        if (_startupClosePending) return WorkspaceClosingDecision.Stay;

        _previousStartupState = State;
        _startupClosePending = true;
        var pending = _startupCloseDecision =
            new TaskCompletionSource<WorkspaceStartupCloseDecision>(
                TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            // 风险确认/草稿刷写异常与普通关闭同口径：按取消关闭处理并释放闸门。
            bool risksConfirmed;
            bool draftFlushed;
            try
            {
                risksConfirmed = hooks.ConfirmExitRisks();
                draftFlushed = risksConfirmed && hooks.FlushScriptDraft();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "startup close hooks failed; cancelling close");
                ResumeStartup();
                return WorkspaceClosingDecision.Stay;
            }

            if (!risksConfirmed || !draftFlushed)
            {
                ResumeStartup();
                return WorkspaceClosingDecision.Stay;
            }

            // 启动期间即使还没置脏也要给用户保存/放弃/取消的选择：
            // 未恢复项原文只能通过保存落盘。
            WorkspaceCloseChoice choice;
            try
            {
                choice = _closePrompt.Ask(
                    "保存工作区",
                    "工作区正在恢复，是否保存当前恢复状态？\n\n保存 / 放弃 / 取消？",
                    owner);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "startup close prompt failed; treating as cancel");
                ResumeStartup();
                return WorkspaceClosingDecision.Stay;
            }

            if (choice == WorkspaceCloseChoice.Cancel)
            {
                ResumeStartup();
                return WorkspaceClosingDecision.Stay;
            }

            // Ruling P16：优先当前身份，其次启动路径；只有两者都空（真未命名）
            // 才询问用户。启动路径已知时绝不能无谓弹路径选择器。
            string? savePath = null;
            if (choice == WorkspaceCloseChoice.Save)
            {
                savePath = _session.CurrentPath ?? _startupPath;
                if (string.IsNullOrWhiteSpace(savePath))
                {
                    try
                    {
                        savePath = hooks.ChooseSavePath?.Invoke(owner);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex, "startup close save-path chooser failed; treating as cancel");
                        ResumeStartup();
                        return WorkspaceClosingDecision.Stay;
                    }

                    if (string.IsNullOrWhiteSpace(savePath))
                    {
                        ResumeStartup();
                        return WorkspaceClosingDecision.Stay;
                    }
                }
            }

            // 确定 Save（已取得路径）/ Discard：进入 Closing、取消启动 token。
            // 从这一刻起启动续体不得再推进（闸门给出 Save/Discard）。
            var attempt = new ClosingAttempt
            {
                Token = new WorkspaceOperationToken(++_generation, CancellationToken.None),
            };
            _closingAttempt = attempt;
            State = WorkspaceOperation.Closing;
            _activeToken?.Cancel();
            _startupClosePending = false;
            pending.TrySetResult(choice == WorkspaceCloseChoice.Save
                ? WorkspaceStartupCloseDecision.Save
                : WorkspaceStartupCloseDecision.Discard);
            _startupCloseDecision = null;

            if (choice == WorkspaceCloseChoice.Save)
            {
                var saved = SaveAsResultAsSave(SaveAsCore(savePath!, attempt.Token));
                if (!saved.Ok)
                {
                    try
                    {
                        onSaveFailure?.Invoke(saved);
                    }
                    catch (Exception callbackEx)
                    {
                        _logger.LogWarning(
                            callbackEx, "workspace startup close save-failure callback failed");
                    }

                    EndClosingAttempt(attempt); // State -> Idle
                    // Ruling P17：保存失败必须释放启动恢复作用域并保持 partial/dirty，
                    // 不再恢复启动；用户可重试保存/关闭。
                    AbandonStartupAfterFailedCloseSave();
                    return WorkspaceClosingDecision.Stay;
                }
            }

            try
            {
                hooks.RunFinalWrites();
            }
            catch (Exception ex)
            {
                // 与普通关闭同口径：收尾写入 best-effort，不取消已提交的退出。
                _logger.LogWarning(ex, "workspace final writes failed");
            }

            attempt.Committed = true;
            _exitCommitted = true;
            State = WorkspaceOperation.Closing;
            return WorkspaceClosingDecision.Exit;
        }
        catch
        {
            // 只兜决策阶段（token 尚未取消）的意外异常：恢复启动状态后再抛，
            // 不留 _startupClosePending=true。Save/Discard 确认后启动 token 已取消，
            // 此阶段异常不得伪装成“可恢复”。
            if (_startupClosePending) ResumeStartup();
            throw;
        }
    }

    /// <summary>
    /// 启动关闭被取消：完成异步闸门让启动续体继续，并把 State 恢复成进入前的状态。
    /// 不取消启动 token，也不结束外层恢复作用域。
    /// </summary>
    private void ResumeStartup()
    {
        _startupClosePending = false;
        _startupCloseDecision?.TrySetResult(WorkspaceStartupCloseDecision.Continue);
        _startupCloseDecision = null;
        if (State is WorkspaceOperation.Closing) State = _previousStartupState;
    }

    /// <summary>
    /// 启动关闭保存失败后的终态（Ruling P17）：保存失败不能继续启动，必须与
    /// <see cref="BeginStartup"/> 的外层恢复作用域配对收尾；否则 IsRestoring 永真
    /// （MarkDirty 被吞），且 CompleteStartupRestoreAsync 还能从 Idle 续跑。
    /// 未恢复项按 original 保留，会话进入 untitled dirty。
    /// </summary>
    private void AbandonStartupAfterFailedCloseSave()
    {
        _session.EndRestore();
        _startupPending = false;
        var token = _activeToken;
        if (token is not null)
        {
            token.Cancel();
            if (ReferenceEquals(_activeToken, token)) _activeToken = null;
            token.Dispose();
        }

        if (_startupDocument is { } document)
        {
            _currentDocument = document;
            CaptureOverlayOriginal(document);
        }

        _session.BeginPartialSwitch();
        _partialRestore = true;
    }

    /// <summary>SaveAs 结果转成普通保存结果（关闭保存只关心 Ok/Error/Message/Warnings）。</summary>
    private static WorkspaceSaveResult SaveAsResultAsSave(WorkspaceSaveAsResult result)
        => new(result.Ok, result.Error, result.Message, result.Warnings);

    /// <summary>
    /// 打开工作区文件。取消/失败时保持旧身份与脏状态；只有完整恢复成功才提交新路径。
    /// 拆除开始后无法回滚，恢复不完整时进入“未命名脏”状态并以 live 布局保存。
    /// </summary>
    public async Task<WorkspaceOpenResult> OpenAsync(
        string path, Window? owner, CancellationToken ct = default)
    {
        if (State != WorkspaceOperation.Idle)
            return BusyOpen();

        // 9c §5.1：用户 Open 先关门，再等待已进入的 AutoSaver restore（prefs→
        // prompt→apply）释放排他租约；此后才允许 staging/teardown，避免与新
        // 工作区恢复并发。失败/取消/Busy 都不复位门闩。
        _restoreGate.Close();
        await _restoreGate.WaitForRestoresToFinishAsync(ct).ConfigureAwait(true);

        var generation = ++_generation;
        var token = new WorkspaceOperationToken(generation, ct);
        _activeToken = token;
        State = WorkspaceOperation.Preparing;
        try
        {
            WorkspaceLoadResult load;
            try
            {
                load = await _loader.LoadAsync(path, token.LinkedToken).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return CancelledOpen([]);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "workspace load failed");
                return FailedOpen(WorkspaceLoadError.IoError, $"读取工作区失败：{ex.Message}", []);
            }

            if (token.IsCancelled || generation != _generation)
                return CancelledOpen(load.Warnings);
            if (load.Document is null)
                return FailedOpen(
                    load.Error ?? WorkspaceLoadError.Corrupt, load.Message, load.Warnings);

            // ---- 9b 恢复预检：解析资源/绑定并 staging。任何取消/失败都不触碰 live 会话，
            // 也不改变旧工作区的身份与保存投影（overlay 只在拆除点之后替换）。 ----
            WorkspaceResourceParseResult? resourceParse = null;
            WorkspaceRecoveryInspection? inspection = null;
            WorkspaceRestorePlan? restorePlan = null;
            WorkspaceStagedSession? staged = null;
            var decisions = WorkspaceDecisionSet.Empty;
            var workingDocument = load.Document;
            var decisionWarnings = new List<string>();
            var migrationApplied = false;
            var locatorApplied = false;
            var bindingChoiceApplied = false;
            // UseAsNew 迁移后的 binding key 映射（OldKey → 新 Key）。staging 的
            // restored 记账使用迁移前的 key，写入协调器状态前必须重映射。
            Dictionary<string, string>? bindingKeyRemap = null;
            // UseAsNew 的 persisted id 重写表（oldId → newId），供 codec remap 使用。
            Dictionary<string, string>? persistedIdRemap = null;

            if (load.Document.Resources.Count > 0 || load.Document.SessionBindings.Count > 0)
            {
                try
                {
                    resourceParse = WorkspaceResourceDocument.Parse(load.Document);
                }
                catch (Exception ex)
                {
                    return FailedOpen(
                        WorkspaceLoadError.Corrupt, $"解析资源失败：{ex.Message}", load.Warnings);
                }

                if (resourceParse.Errors.Count > 0)
                {
                    return FailedOpen(
                        WorkspaceLoadError.Corrupt, resourceParse.Errors[0], load.Warnings);
                }

                if (_recoveryHost is null)
                {
                    return FailedOpen(WorkspaceLoadError.IoError,
                        "工作区包含资源/绑定，但恢复宿主未配置", load.Warnings);
                }

                if (_contentHasher is null)
                {
                    return FailedOpen(WorkspaceLoadError.IoError,
                        "工作区包含资源/绑定，但内容哈希器未配置", load.Warnings);
                }

                try
                {
                    inspection = await _recoveryHost.InspectAsync(
                        resourceParse, path, token.LinkedToken).ConfigureAwait(true);
                    restorePlan = await WorkspaceRestorePlanner.PlanAsync(
                        resourceParse, path, _contentHasher, inspection.CandidatesByBindingKey,
                        token.LinkedToken).ConfigureAwait(true);
                    staged = await _recoveryHost.StageAsync(
                        inspection, restorePlan, decisions, token.LinkedToken).ConfigureAwait(true);
                    // 计划里的不可恢复提示（forced unresolved / path missing）必须可见；
                    // parsed.Warnings 已由 load.Warnings 带出，这里只补计划独有的。
                    decisionWarnings.AddRange(
                        restorePlan.Warnings.Where(w => !load.Warnings.Contains(w)));
                }
                catch (OperationCanceledException)
                {
                    return CancelledOpen(load.Warnings);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "workspace staging failed");
                    return FailedOpen(
                        WorkspaceLoadError.IoError, $"恢复预检失败：{ex.Message}", load.Warnings);
                }
            }

            if (token.IsCancelled || generation != _generation)
            {
                staged?.Dispose();
                return CancelledOpen(load.Warnings);
            }

            if (!TryConfirmSwitch(
                    "切换工作区", BuildSwitchMessage(load.Document, path),
                    load.Warnings, out var confirmFailure))
            {
                staged?.Dispose();
                return confirmFailure ?? CancelledOpen(load.Warnings);
            }

            if (token.IsCancelled || generation != _generation)
            {
                staged?.Dispose();
                return CancelledOpen(load.Warnings);
            }

            // ---- 资源决策阶段：仍在 teardown 之前；取消/校验失败只丢弃 staging。 ----
            if (restorePlan is { NeedsDecisions: true })
            {
                State = WorkspaceOperation.AwaitingResourceChoices;
                try
                {
                    var choice = AskResourceChoices(restorePlan, owner);
                    if (choice.Cancelled)
                    {
                        staged?.Dispose();
                        return CancelledOpen(load.Warnings);
                    }

                    decisions = new WorkspaceDecisionSet(choice.Resources, choice.Bindings);
                    var (migration, errors) = WorkspaceDecisionPlanner.Validate(
                        restorePlan, decisions, resourceParse!.Bindings, _session.NewPersistedSourceId);
                    if (errors.Count > 0)
                    {
                        staged?.Dispose();
                        return FailedOpen(WorkspaceLoadError.Corrupt, errors[0], load.Warnings);
                    }

                    if (migration is not null
                        || decisions.Resources.Count > 0
                        || decisions.Bindings.Count > 0)
                    {
                        // Relocate/UseNew/Skip 与 UseAsNew 都会改变 staging 结果；
                        // 重新 staging 必须仍在 teardown 之前完成（spec §5.4）。
                        staged?.Dispose();
                        staged = null;
                        try
                        {
                            staged = await _recoveryHost!.StageAsync(
                                inspection!, restorePlan, decisions, token.LinkedToken)
                                .ConfigureAwait(true);
                        }
                        catch (OperationCanceledException)
                        {
                            staged?.Dispose();
                            return CancelledOpen(load.Warnings);
                        }
                        catch (Exception ex)
                        {
                            staged?.Dispose();
                            _logger.LogWarning(ex, "workspace re-staging failed");
                            return FailedOpen(WorkspaceLoadError.IoError,
                                $"应用资源决策失败：{ex.Message}", load.Warnings);
                        }
                    }

                    // UseAsNew：把迁移应用到工作文档的 sessionBindings（保留未知字段），
                    // 之后恢复与 _currentDocument 都用迁移后的文档。脏标记留到身份
                    // commit 之后：teardown 失败不得改动旧会话的 dirty/Revision。
                    if (migration is { Bindings.Count: > 0 })
                    {
                        bindingKeyRemap = migration.Bindings.ToDictionary(
                            m => m.OldKey, m => m.Updated.Key, StringComparer.Ordinal);
                        persistedIdRemap = BuildPersistedIdRemap(bindingKeyRemap);
                        var updates = migration.Bindings.ToDictionary(
                            m => m.OldKey, m => m.Updated, StringComparer.Ordinal);
                        var migrated = new JsonArray();
                        foreach (var node in workingDocument.SessionBindings)
                        {
                            var key = BindingKeyOf(node);
                            migrated.Add(key is not null && updates.TryGetValue(key, out var updated)
                                ? updated.ToJson()
                                : node?.DeepClone());
                        }

                        workingDocument = workingDocument with { SessionBindings = migrated };
                        migrationApplied = true;
                        if (workingDocument.SharedEvidence is not null)
                            decisionWarnings.Add("SharedEvidenceNotMigrated");
                    }

                    // Relocate/UseNew 只改 locator（resources[].path/pathKind/fingerprint
                    // 与引用该资源的 binding sourceFingerprint），不迁移稳定身份。
                    // 必须同样在 teardown 之前完成；任一步失败都在副本前中止，
                    // 绝不会半更新。缺失/读失败归 IoError，非法路径归 InvalidPath。
                    if (decisions.Resources.Any(d => d.Kind
                            is WorkspaceDecisionKind.Relocate or WorkspaceDecisionKind.UseNew))
                    {
                        try
                        {
                            workingDocument = await ApplyResourceLocatorUpdatesAsync(
                                workingDocument, decisions.Resources, path, token.LinkedToken)
                                .ConfigureAwait(true);
                            locatorApplied = true;
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            staged?.Dispose();
                            _logger.LogWarning(ex, "workspace resource locator update failed");
                            return FailedOpen(WorkspaceLoadError.IoError,
                                $"应用资源决策失败：{ex.Message}", load.Warnings);
                        }
                        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                        {
                            staged?.Dispose();
                            _logger.LogWarning(ex, "workspace resource locator path invalid");
                            return FailedOpen(WorkspaceLoadError.InvalidPath,
                                $"资源路径无效：{ex.Message}", load.Warnings);
                        }
                    }

                    // I1：用户在候选中选定的运行时源必须写回文档 binding 的
                    // bundleSourceId（保留稳定 id）。否则下一次保存捕获的 live 源
                    // 无法与 binding 匹配，会再次提示并可能生成重复 binding。
                    if (decisions.Bindings.Any(d => !string.IsNullOrWhiteSpace(d.RuntimeSourceId)))
                    {
                        workingDocument = ApplyBindingChoiceUpdates(
                            workingDocument, decisions.Bindings);
                        bindingChoiceApplied = true;
                    }

                    State = WorkspaceOperation.Preparing;
                }
                catch (OperationCanceledException)
                {
                    staged?.Dispose();
                    return CancelledOpen(load.Warnings);
                }
                catch (Exception ex)
                {
                    // 决策校验/迁移应用异常同样不得裸抛或泄漏 staging。
                    staged?.Dispose();
                    _logger.LogWarning(ex, "workspace resource decisions failed");
                    return FailedOpen(WorkspaceLoadError.Corrupt,
                        $"资源决策应用失败：{ex.Message}", load.Warnings);
                }
            }

            State = WorkspaceOperation.TearingDown;
            try
            {
                await _shell.StopAllForSwitchAsync(token.LinkedToken).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                if (token.IsCancelled || generation != _generation)
                {
                    staged?.Dispose();
                    return CancelledOpen(load.Warnings);
                }

                _logger.LogWarning(ex, "workspace switch stop failed");
                staged?.Dispose();
                return FailedOpen(
                    WorkspaceLoadError.IoError, $"停止当前任务失败：{ex.Message}", load.Warnings);
            }

            if (token.IsCancelled || generation != _generation)
            {
                staged?.Dispose();
                return CancelledOpen(load.Warnings);
            }

            // 从这里开始不可回滚：旧身份已随拆除放弃，旧工作区的失败/pin 元数据不再属于任何身份。
            // overlay/投影同样只能描述新文档，旧条目绝不能泄漏到后续保存。
            // UseAsNew 的视图 state 改写必须发生在 RestoreDocument 重放之前；codec
            // 失败转为结构化的部分恢复，不得让 remap 异常越过恢复记账。
            // remap 必须在清空 pinned 之前执行：启动路径 S2→S6 复用同一批 pinned
            // state；Open 随后丢弃旧工作区元数据。
            var remapFailed = false;
            if (persistedIdRemap is { Count: > 0 })
            {
                try
                {
                    workingDocument = RemapUseAsNewViews(workingDocument, persistedIdRemap);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "workspace use-as-new state remap failed");
                    decisionWarnings.Add("UseAsNewRemapFailed");
                    remapFailed = true;
                }
            }

            _failedViewInstances.Clear();
            _pinnedViewStates.Clear();
            // teardown 点：旧工作区的 Remove→Create 缓存不得跨身份残留。
            _removedViewStates.Clear();
            ResetCapturedProjection();
            ResetSourceIdentity();
            if (!remapFailed && persistedIdRemap is { Count: > 0 })
            {
                _persistedSourceIdRemap = new Dictionary<string, string>(
                    persistedIdRemap, StringComparer.Ordinal);
            }

            _session.BeginPartialSwitch();
            _currentDocument = null; // 旧文档底座不得在拆除失败后复活已移除视图
            _partialRestore = true;
            // 恢复记账暂时只保存在局部：只有 Commit 成功后才写入协调器状态
            // （swap 失败/回滚不得把回滚掉的项当成 live 而导致保存丢失）。
            var stagedRestoredResourceIds = staged?.RestoredResourceIds ?? [];
            var stagedRestoredBindingKeys = staged?.RestoredBindingKeys ?? [];
            IReadOnlyList<string> stagedWarnings = staged?.Warnings ?? [];
            // staged 在 commit 后会被置 null；身份映射必须在 dispose 之前捕获成局部变量。
            var stagedSourceIdentity = staged?.SourceIdentity
                ?? WorkspaceSourceIdentityMap.Empty;
            IReadOnlyList<string> stagedUnresolvedKeys =
                staged?.UnresolvedBindingKeys ?? [];
            // 9e C1：staging 的 runtime 记账（迁移前 key）必须在 commit 置 null 前捕获，
            // 决策后的视图状态需要用它判断 UDS 资源是否真正恢复。
            IReadOnlyDictionary<string, string> stagedBindingRuntime =
                staged?.BindingRuntimeSourceIds
                ?? new Dictionary<string, string>(StringComparer.Ordinal);
            if (!TeardownLiveViews(load.Warnings, out var teardownResult))
            {
                staged?.Dispose();
                // 拆除点旧身份已放弃（BeginPartialSwitch），但 Finalize 不会运行；
                // 必须在这里把“无标题”提交给壳，避免界面继续显示旧路径。
                WorkspacePathCommitted?.Invoke(null);
                return teardownResult!;
            }

            State = WorkspaceOperation.Restoring;
            // commit 的 warning 必须与 RestoreDocument 的输出合并：后者会替换 out 列表。
            var commitWarnings = new List<string>();
            var commitFailed = false;
            var restoredCommitted = false;
            if (staged is not null)
            {
                try
                {
                    _recoveryHost!.Commit(staged);
                    restoredCommitted = true;
                }
                catch (Exception ex)
                {
                    // commit 中 swap 后失败：新源可能已生效，只能诚实进入部分恢复；
                    // 不得 Dispose（staging 可能已 detach，由 live 会话持有）。
                    _logger.LogError(ex, "workspace commit failed");
                    commitFailed = true;
                    commitWarnings.Add("CommitFailed");
                }

                staged = null;
            }

            // I3 + review fix：只有 commit 成功才信任 staging 的恢复记账。失败/回滚
            // 后清空，让 CaptureOverlayOriginal 保留全部 Original，避免把回滚掉的项
            // 误当成 live 而在下次保存时丢失。
            if (restoredCommitted)
            {
                _restoredResourceIds = stagedRestoredResourceIds
                    .ToHashSet(StringComparer.Ordinal);
                _restoredBindingKeys = stagedRestoredBindingKeys
                    .Select(key => bindingKeyRemap?.GetValueOrDefault(key) ?? key)
                    .ToHashSet(StringComparer.Ordinal);
                // resolver 只在 Commit 成功后安装；未恢复 binding 的 persisted id
                // 进未解决集合。UseAsNew 后 staging 记账仍是旧 key，必须先走
                // bindingKeyRemap；查不到时回退原 key（防御异常/旧文档路径）。
                // staging identity 也是迁移前 binding 构造的，必须把 persisted 侧
                // 改成新 id 再安装，否则新 id 文档/视图无法被 resolver 反查，捕获也
                // 会把旧 id 写回。view remap 失败时保留旧身份以匹配未改写的 state。
                var identity = !remapFailed && persistedIdRemap is { Count: > 0 }
                    ? stagedSourceIdentity.RemapPersisted(persistedIdRemap)
                    : stagedSourceIdentity;
                _sourceResolver = identity.ToResolver();
                _unresolvedPersistedSourceIds = stagedUnresolvedKeys
                    .Select(key => WorkingBindingByKey(
                            workingDocument, bindingKeyRemap?.GetValueOrDefault(key) ?? key)
                        ?? WorkingBindingByKey(workingDocument, key))
                    .Where(binding => binding is not null)
                    .Select(binding => binding!.PersistedSourceId)
                    .ToHashSet(StringComparer.Ordinal);
                // UseAsNew 改变 binding 身份后，overlay 里若有旧 key 条目必须跟随；
                // 正常情况下 overlay 已在 teardown 点清空，这里是防御性重映射。
                if (bindingKeyRemap is not null && _overlay.HasEntries)
                    _overlay.RemapBindingKeys(bindingKeyRemap);
            }
            else
            {
                _restoredResourceIds.Clear();
                _restoredBindingKeys.Clear();
                _sourceResolver = WorkspaceSourceIdentityResolver.Empty;
                _unresolvedPersistedSourceIds.Clear();
            }

            // 9e C1：Commit 成功后写回 staging 决策结果；Commit 失败/未 staging 时
            // 也必须以空 runtime 标记未恢复，否则 RestoreDocument 会从旧配置分析，
            // 首次保存也会从空 VM 捕获并丢掉配置。
            IReadOnlyDictionary<string, string> udsRuntime = restoredCommitted
                ? stagedBindingRuntime
                : new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                workingDocument = ApplyUdsOfflineRestoreState(
                    workingDocument,
                    WorkspaceResourceDocument.Parse(workingDocument),
                    path, udsRuntime, bindingKeyRemap);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "workspace uds offline restore state failed");
                decisionWarnings.Add("UdsOfflineRestoreStateFailed");
            }

            var partial = true;
            List<string> warnings = [];
            try
            {
                partial = RestoreDocument(workingDocument, token, out warnings);
                if (commitFailed || remapFailed) partial = true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "workspace restore failed");
                if (!warnings.Contains("RestoreFailed")) warnings.Add("RestoreFailed");
                partial = true;
            }

            warnings.InsertRange(0, commitWarnings);
            warnings.InsertRange(0, stagedWarnings);
            warnings.InsertRange(0, decisionWarnings);
            warnings.InsertRange(0, load.Warnings);
            if (generation != _generation)
            {
                // 拆除后又被更新的操作取代：Finalize 不会运行，旧身份同样不得残留。
                WorkspacePathCommitted?.Invoke(null);
                return CancelledOpen(warnings);
            }

            // Finalize 以该字段作为 Complete 输入：teardown 点先置 true，恢复结果
            // （含拆除后 token 取消，无法回滚旧身份）出来后在这里收敛为最终值。
            _partialRestore = partial || token.IsCancelled;
            var finalized = FinalizeRestoredDocument(
                workingDocument,
                _restoredResourceIds.ToList(),
                _restoredBindingKeys.ToList(),
                bindingKeyRemap,
                decisionsApplied: migrationApplied || locatorApplied || bindingChoiceApplied,
                startup: false, path, warnings);
            if (!finalized.Complete)
                return new WorkspaceOpenResult(false, null,
                    "工作区仅部分恢复；已进入未命名脏状态，保存将以当前 live 布局为准",
                    finalized.Warnings, null);
            return new WorkspaceOpenResult(true, null, null, finalized.Warnings, path);
        }
        finally
        {
            token.Cancel();
            if (ReferenceEquals(_activeToken, token))
            {
                _activeToken = null;
                State = WorkspaceOperation.Idle;
            }

            token.Dispose();
        }
    }

    /// <summary>
    /// 打开与启动恢复共用的最终记账（spec §3.4）。调用方负责 Commit 与 resolver
    /// 安装，并在调用前把本次恢复是否完整收敛进 <see cref="_partialRestore"/>
    /// （teardown 点先置 true，恢复结果出来后写最终值）；本方法据它决定终态。
    /// 内部顺序固定：restored 集合落账与 restore-aware overlay → 新文档底座 →
    /// 会话身份/脏标记 → recent 与壳身份事件。
    /// </summary>
    private FinalizeOutcome FinalizeRestoredDocument(
        WorkspaceDocument document,
        IReadOnlyList<string> restoredResourceIds,
        IReadOnlyList<string> restoredBindingKeys,
        IReadOnlyDictionary<string, string>? bindingKeyRemap,
        bool decisionsApplied,
        bool startup,
        string path,
        List<string> warnings)
    {
        // startup 的 Outcome/门闩由启动状态机自己维护；recent/身份事件与用户 Open
        // 语义相同，这里不重复记账，参数保留给共享契约。
        _ = startup;

        var complete = !_partialRestore;

        // 1. 最终 restored 集合落账按 UseAsNew 重映射。调用方传入的 key 可能已是
        //    迁移后的值，重复映射是无操作；overlay 只为未恢复项保留 Original。
        _restoredResourceIds = restoredResourceIds.ToHashSet(StringComparer.Ordinal);
        _restoredBindingKeys = restoredBindingKeys
            .Select(key => bindingKeyRemap?.GetValueOrDefault(key) ?? key)
            .ToHashSet(StringComparer.Ordinal);
        CaptureOverlayOriginal(document, _restoredResourceIds, _restoredBindingKeys);

        // 2. 新文档底座。部分恢复同样保留文档：保存以 live 投影 + 未恢复项原文为准。
        _currentDocument = document;

        if (complete)
        {
            // 3. 完整恢复：文件身份接管、脏标记归零；决策写回改变过文件内容时保持脏。
            _partialRestore = false;
            _session.SetWorkspace(path);
            if (decisionsApplied) _session.MarkDirty();

            // 5. 只有完整成功才写 recent 并提交壳身份。
            RecordRecent(path);
            WorkspacePathCommitted?.Invoke(path);
        }
        else
        {
            // 4. 部分恢复：拆除后无法回滚，进入未命名脏状态并以 live 布局保存。
            _partialRestore = true;
            _session.BeginPartialSwitch();

            // 5. 壳层必须清空旧身份，绝不暴露半恢复的路径。
            WorkspacePathCommitted?.Invoke(null);
        }

        // 6. Complete: !partial；DecisionDirty 供后续启动/壳层判定决策是否已写回。
        return new FinalizeOutcome(complete, decisionsApplied, warnings);
    }

    /// <summary>
    /// 新建无标题工作区：确认 → 停止 → 拆除当前视图 → 恢复目录默认布局。
    /// 成功进入未命名干净状态；拆除/恢复失败保持未命名脏状态。不得删除任何资源文件。
    /// </summary>
    public async Task<WorkspaceOpenResult> NewAsync(
        Window? owner,
        PeakCan.Host.App.Workspace.Wpf.WorkspaceLayoutPreset? preset = null,
        CancellationToken ct = default)
    {
        if (State != WorkspaceOperation.Idle)
            return BusyOpen();

        var generation = ++_generation;
        var token = new WorkspaceOperationToken(generation, ct);
        _activeToken = token;
        State = WorkspaceOperation.Preparing;
        try
        {
            if (!TryConfirmSwitch("新建工作区", BuildNewMessage(), [], out var confirmFailure))
                return confirmFailure ?? CancelledOpen([]);
            if (token.IsCancelled || generation != _generation)
                return CancelledOpen([]);

            State = WorkspaceOperation.TearingDown;
            try
            {
                await _shell.StopAllForSwitchAsync(token.LinkedToken).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                if (token.IsCancelled || generation != _generation)
                    return CancelledOpen([]);
                _logger.LogWarning(ex, "workspace new stop failed");
                return FailedOpen(
                    WorkspaceLoadError.IoError, $"停止当前任务失败：{ex.Message}", []);
            }

            if (token.IsCancelled || generation != _generation)
                return CancelledOpen([]);

            // 拆除点清除旧工作区的失败/pin 元数据；此前的取消/失败不得改动它。
            // 新建是未命名工作区：旧 overlay/投影绝不能把已不在 live 的旧资源带进保存。
            _failedViewInstances.Clear();
            _pinnedViewStates.Clear();
            // teardown 点：旧工作区的 Remove→Create 缓存不得跨身份残留。
            _removedViewStates.Clear();
            ResetCapturedProjection();
            ResetSourceIdentity();
            _restoredResourceIds.Clear();
            _restoredBindingKeys.Clear();
            _session.BeginPartialSwitch();
            // 新建从拆除点起就是未命名：无论后续物化是否部分失败，壳身份都只能是 null。
            WorkspacePathCommitted?.Invoke(null);
            _currentDocument = null;
            _partialRestore = true;
            if (!TeardownLiveViews([], out var teardownResult))
                return teardownResult!;

            State = WorkspaceOperation.Restoring;
            // 默认文档构建也可能因目录/模型异常抛错；它发生在拆除之后，
            // 必须与恢复本身共用一个结构化 catch，不能让裸异常越过失败记账。
            WorkspaceDocument? defaultDocument = null;
            var partial = true;
            List<string> warnings = [];
            try
            {
                defaultDocument = BuildDefaultDocument(preset);
                partial = RestoreDocument(defaultDocument, token, out warnings);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "workspace new restore failed");
                if (!warnings.Contains("RestoreFailed")) warnings.Add("RestoreFailed");
                partial = true;
            }

            if (generation != _generation)
                return CancelledOpen(warnings);

            if (partial || token.IsCancelled)
            {
                _partialRestore = true;
                // 部分恢复仍以构造出的默认文档为底座，否则未物化的默认视图会在下次保存时消失。
                // 默认文档本身构建失败时为 null：没有可信底座，保存按 live 投影处理。
                _currentDocument = defaultDocument;
                return new WorkspaceOpenResult(false, null,
                    "新建工作区仅部分恢复；已进入未命名脏状态，保存将以当前 live 布局为准",
                    warnings, null);
            }

            _currentDocument = null;
            _partialRestore = false;
            _session.SetUntitled(dirty: false);
            return new WorkspaceOpenResult(true, null, null, warnings, null);
        }
        finally
        {
            token.Cancel();
            if (ReferenceEquals(_activeToken, token))
            {
                _activeToken = null;
                State = WorkspaceOperation.Idle;
            }

            token.Dispose();
        }
    }

    /// <summary>
    /// 启动第一阶段（S1–S2）：解析资源结构 → 同步关门 → 建立骨架并恢复视图。
    /// 解析失败保持 NormalStartup（门闩不关、不应用坏文档）；解析成功后任何失败
    /// 都只能进入 Partial，不得回退成 NormalStartup。无 resources/bindings 的 9a
    /// 文档在 S2 后直接同步 Finalize；含资源的文档返回 NeedsAsyncCompletion=true，
    /// 由启动续体（Task 7）完成 S3–S6。
    /// </summary>
    public WorkspaceStartupResolution BeginStartup(WorkspaceDocument document, string path)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrEmpty(path);

        // teardown 点：旧会话身份/投影不得跨启动残留；_partialRestore 必须显式复位，
        // 否则上一次部分打开留下的 true 会让 9a 文档误判为 Partial（Finalize 只看该字段）。
        ResetCapturedProjection();
        _failedViewInstances.Clear();
        _pinnedViewStates.Clear();
        // teardown 点：上一次工作区的 Remove→Create 缓存不得跨启动残留。
        _removedViewStates.Clear();
        _restoredResourceIds.Clear();
        _restoredBindingKeys.Clear();
        ResetSourceIdentity();
        _startupDocument = null;
        _startupPath = null;
        _startupPending = false;
        // 关闭协议字段不得跨启动残留：上一轮未完成的闸门/延迟请求全部作废。
        _startupClosePending = false;
        _startupCloseDecision = null;
        _deferredStartupClose = null;
        _startupOutcome = WorkspaceStartupOutcome.None;
        _startupSkeletonPartial = false;
        _partialRestore = false;

        // S1：有资源时先同步解析；失败保持 NormalStartup（门闩不关、不应用坏文档）。
        if (document.Resources.Count > 0 || document.SessionBindings.Count > 0)
        {
            WorkspaceResourceParseResult parsed;
            try
            {
                parsed = WorkspaceResourceDocument.Parse(document);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "workspace startup resource parse failed");
                _startupOutcome = WorkspaceStartupOutcome.Failed;
                return new WorkspaceStartupResolution(
                    WorkspaceStartupOutcome.Failed, null, false, [], "资源结构解析失败");
            }

            if (parsed.Errors.Count > 0)
            {
                _startupOutcome = WorkspaceStartupOutcome.Failed;
                return new WorkspaceStartupResolution(
                    WorkspaceStartupOutcome.Failed, null, false, parsed.Errors, parsed.Errors[0]);
            }
        }

        // S1 成功：同步关门；此后失败只能进 Partial，不得回 NormalStartup。
        _restoreGate.Close();
        _startupOutcome = WorkspaceStartupOutcome.Applied;
        _startupDocument = document;
        _startupPath = path;

        var token = new WorkspaceOperationToken(++_generation, CancellationToken.None);
        _activeToken = token;
        State = WorkspaceOperation.Restoring;
        _session.BeginRestore();

        // 正常启动时壳里不应已有任何 live 视图；命中说明调用方在 BeginStartup 前
        // 就物化/恢复过视图（接线错误）。此时骨架尚未重置，必须保留现场并按
        // Partial 上报，不得用恢复流程静默覆盖已有源（Ruling P20）。
        if (_shell.LiveViews.Any(v => v.State is ViewInstanceState.Visible))
        {
            _startupPending = true;
            _partialRestore = true;
            _currentDocument = document;
            return new WorkspaceStartupResolution(
                WorkspaceStartupOutcome.Applied, path, true,
                ["StartupLiveSourceConflict"], "启动前已有 live 源，按部分恢复处理");
        }

        // 无资源文档没有 Commit 可等：S2 可以直接应用并分析。有资源时 S2 发生在
        // Commit 之前，必须等 S5 再用真实结果应用。
        var hasResources = document.Resources.Count > 0 || document.SessionBindings.Count > 0;

        try
        {
            List<string> warnings = [];
            // S2 在 Commit 之前物化视图：有资源时 UDS 等需要恢复分析的 codec 必须等 S5/物化。
            var partial = RestoreDocument(
                document, token, out warnings, viewsRestoreCommitted: !hasResources);
            // 续体 Finalize 前必须知道 S2 骨架/物化是否部分失败（warning 字符串不够）。
            _startupSkeletonPartial = partial || token.IsCancelled;
            // 有资源的文档此时尚未 Commit：先把 UDS 状态标成未恢复，启动中途关闭
            // 保存不会丢掉视图配置；S5/Finalize 会用真实结果覆盖标记。
            if (hasResources)
                document = MarkUdsOfflineStatesUnresolved(document, path);
            _currentDocument = document;

            if (document.Resources.Count == 0 && document.SessionBindings.Count == 0)
            {
                // 9a 文档：S2 即 S6-C。恢复结果必须先收敛进 _partialRestore，
                // Finalize 只按该字段判定 Complete/Partial（骨架/物化失败不得吞掉）。
                _session.EndRestore();
                _startupPending = false;
                _partialRestore = partial || token.IsCancelled;
                var finalized = FinalizeRestoredDocument(
                    document, [], [], null, decisionsApplied: false,
                    startup: true, path, warnings);
                State = WorkspaceOperation.Idle;
                ReleaseStartupToken(token);
                return new WorkspaceStartupResolution(
                    WorkspaceStartupOutcome.Applied, path, false,
                    finalized.Warnings, null);
            }

            // 含资源：骨架已应用，但资源管线/重放/Finalize 必须等 Show() 之后。
            // token 与外层恢复作用域由启动续体收尾，本路径不得提前取消/释放。
            _startupPending = true;
            return new WorkspaceStartupResolution(
                WorkspaceStartupOutcome.Applied, path, true,
                warnings.Concat(partial ? ["StartupSkeletonPartial"] : []).ToList(), null);
        }
        catch (Exception ex)
        {
            _session.EndRestore();
            _logger.LogError(ex, "workspace startup skeleton restore failed");
            _startupPending = false;
            _startupOutcome = WorkspaceStartupOutcome.Applied;
            _partialRestore = true;
            _session.BeginPartialSwitch();
            // 同样不会走到 S5：VM 未被应用过，必须先把 UDS 视图标记为未恢复。
            document = MarkUdsOfflineStatesUnresolved(document, path);
            _currentDocument = document;
            State = WorkspaceOperation.Idle;
            ReleaseStartupToken(token);
            return new WorkspaceStartupResolution(
                WorkspaceStartupOutcome.Applied, null, false, ["RestoreFailed"], ex.Message);
        }
    }

    /// <summary>
    /// 结束一次不再需要的启动操作：取消、引用相等时清 <see cref="_activeToken"/>、释放。
    /// 与 <see cref="OpenAsync"/> 的 finally 同口径；NeedsAsyncCompletion 的 token
    /// 由启动续体负责同样清理。
    /// </summary>
    private void ReleaseStartupToken(WorkspaceOperationToken token)
    {
        token.Cancel();
        if (ReferenceEquals(_activeToken, token)) _activeToken = null;
        token.Dispose();
    }

    /// <summary>
    /// 启动续体（S3–S6）：资源预检 → 计划 → 决策 → staging → Commit → 安装
    /// resolver → 重放 visible 视图 → 共用 Finalize。无 pending 时是幂等查询；
    /// 取消/失败/部分恢复都必须结构化返回，不得吞异常。
    /// </summary>
    public async Task<WorkspaceStartupCompletion> CompleteStartupRestoreAsync(
        Window? owner, CancellationToken ct = default)
    {
        if (!_startupPending || _startupDocument is not { } document || _startupPath is not { } path)
            return new WorkspaceStartupCompletion(_startupOutcome, !_partialRestore, [], null);

        var token = _activeToken ?? throw new InvalidOperationException(
            "startup continuation without an active operation token");

        // BeginStartup 因“启动前已有 live 源”已置 Partial 并保留现场：这里不得
        // 进入 staging/Commit，否则会用另一套源静默覆盖启动前已存在的现场。
        // 与 FinalizeStartupPartialAsync 同口径收尾为 untitled dirty（Ruling P20）。
        if (_partialRestore)
        {
            // S2 以 viewsRestoreCommitted=false 物化、S5 不运行：先把 UDS 视图标记为
            // 未恢复，首次保存才不会从空 VM 捕获并丢掉配置。
            document = MarkUdsOfflineStatesUnresolved(document, path);
            _currentDocument = document;
            _session.EndRestore();
            _session.BeginPartialSwitch();
            _startupPending = false;
            State = WorkspaceOperation.Idle;
            CaptureOverlayOriginal(document);
            WorkspacePathCommitted?.Invoke(null);
            ReleaseStartupToken(token);
            return new WorkspaceStartupCompletion(
                _startupOutcome, false,
                ["StartupLiveSourceConflict"], "启动前已有 live 源，按部分恢复处理");
        }

        var warnings = new List<string>();
        WorkspaceStagedSession? staged = null;
        var decisionsApplied = false;
        var bindingKeyRemap = new Dictionary<string, string>(StringComparer.Ordinal);
        // UseAsNew 的 persisted id 重写表（oldId → newId），供视图 state 与 resolver 使用。
        Dictionary<string, string>? persistedIdRemap = null;

        try
        {
            var parsed = WorkspaceResourceDocument.Parse(document);
            var inspection = await _recoveryHost!.InspectAsync(parsed, path, token.LinkedToken)
                .ConfigureAwait(true);
            if (!await ContinueStartupAsync(token, ct).ConfigureAwait(true))
                return StartupCancelled(token);

            var plan = await WorkspaceRestorePlanner.PlanAsync(
                    parsed, path, _contentHasher!, inspection.CandidatesByBindingKey,
                    token.LinkedToken)
                .ConfigureAwait(true);
            warnings.AddRange(plan.Warnings);
            if (!await ContinueStartupAsync(token, ct).ConfigureAwait(true))
                return StartupCancelled(token);

            State = WorkspaceOperation.Preparing;
            staged = await _recoveryHost.StageAsync(
                    inspection, plan, WorkspaceDecisionSet.Empty, token.LinkedToken)
                .ConfigureAwait(true);
            warnings.AddRange(staged.Warnings);
            if (!await ContinueStartupAsync(token, ct).ConfigureAwait(true))
            {
                staged.Dispose();
                staged = null;
                return StartupCancelled(token);
            }

            if (plan.NeedsDecisions)
            {
                State = WorkspaceOperation.AwaitingResourceChoices;
                var choice = AskResourceChoices(plan, owner);

                // 资源选择提示是模态的，期间到达的关闭请求只记录不重入。prompt 返回后
                // 窗口仍开着：先执行延迟关闭协议。Exit 表示保存/丢弃已完成——原 WPF
                // Closing 已被 Stay 取消，由壳在下一次关闭时按 _exitCommitted 放行窗口
                // 关闭（IWorkspaceShellAdapter 没有请求关闭入口，本任务不新造接口）。
                if (_deferredStartupClose is { } deferred)
                {
                    _deferredStartupClose = null;
                    var closeDecision = HandleStartupClosing(
                        deferred.Owner, deferred.Hooks, deferred.OnSaveFailure);
                    if (closeDecision == WorkspaceClosingDecision.Exit)
                    {
                        // Ruling P18：原 WPF Closing 已被 Stay 取消，窗口保持打开；延迟分支
                        // 只完成了保存/丢弃，不能把“退出已提交”留给下一次关闭。复位退出提交
                        // 与延迟创建的 ClosingAttempt，下一次用户关闭必须重新走普通保存/确认管道。
                        var deferredAttempt = _closingAttempt;
                        _exitCommitted = false;
                        if (ReferenceEquals(_closingAttempt, deferredAttempt))
                            _closingAttempt = null;

                        staged.Dispose();
                        staged = null;
                        return StartupCancelled(token);
                    }

                    // 保存失败已由 P17 完成启动终态清理（pending/token/恢复作用域），
                    // 这里不得再续跑或重复清理。
                    if (!_startupPending)
                    {
                        staged.Dispose();
                        staged = null;
                        return new WorkspaceStartupCompletion(
                            _startupOutcome, false, ["StartupCancelled"], "启动恢复已取消");
                    }

                    if (!await ContinueStartupAsync(token, ct).ConfigureAwait(true))
                    {
                        staged.Dispose();
                        staged = null;
                        return StartupCancelled(token);
                    }
                }

                if (choice.Cancelled)
                {
                    staged.Dispose();
                    staged = null;
                    return await FinalizeStartupPartialAsync(
                        document, path, warnings, "用户取消资源选择", token).ConfigureAwait(true);
                }

                var decisions = new WorkspaceDecisionSet(choice.Resources, choice.Bindings);
                var (migration, errors) = WorkspaceDecisionPlanner.Validate(
                    plan, decisions, parsed.Bindings, _session.NewPersistedSourceId);
                if (errors.Count > 0)
                {
                    staged.Dispose();
                    staged = null;
                    return await FinalizeStartupPartialAsync(
                        document, path, warnings, errors[0], token).ConfigureAwait(true);
                }

                if (migration is not null || decisions.Resources.Count > 0
                    || decisions.Bindings.Count > 0)
                {
                    // 重 stage 前先释放旧会话；异常时不得再 Dispose 一次。
                    staged.Dispose();
                    staged = null;
                    staged = await _recoveryHost.StageAsync(
                            inspection, plan, decisions, token.LinkedToken)
                        .ConfigureAwait(true);
                    warnings.AddRange(staged.Warnings);
                    if (!await ContinueStartupAsync(token, ct).ConfigureAwait(true))
                    {
                        staged.Dispose();
                        staged = null;
                        return StartupCancelled(token);
                    }
                }

                // UseAsNew：与 OpenAsync 同一段重写，保留每条 binding 的未知字段。
                if (migration is { Bindings.Count: > 0 })
                {
                    bindingKeyRemap = migration.Bindings.ToDictionary(
                        m => m.OldKey, m => m.Updated.Key, StringComparer.Ordinal);
                    var updates = migration.Bindings.ToDictionary(
                        m => m.OldKey, m => m.Updated, StringComparer.Ordinal);
                    var migratedBindings = new JsonArray();
                    foreach (var node in document.SessionBindings)
                    {
                        var key = BindingKeyOf(node);
                        migratedBindings.Add(
                            key is not null && updates.TryGetValue(key, out var updated)
                                ? updated.ToJson()
                                : node?.DeepClone());
                    }

                    document = document with { SessionBindings = migratedBindings };
                    decisionsApplied = true;
                }

                if (decisions.Resources.Any(d => d.Kind
                        is WorkspaceDecisionKind.Relocate or WorkspaceDecisionKind.UseNew))
                {
                    document = await ApplyResourceLocatorUpdatesAsync(
                            document, decisions.Resources, path, token.LinkedToken)
                        .ConfigureAwait(true);
                    decisionsApplied = true;
                }

                if (decisions.Bindings.Any(d => !string.IsNullOrWhiteSpace(d.RuntimeSourceId)))
                {
                    document = ApplyBindingChoiceUpdates(document, decisions.Bindings);
                    decisionsApplied = true;
                }

                State = WorkspaceOperation.Preparing;
            }

            // Commit/安装 resolver/重放/Finalize 是无 await 同步区：关闭请求不可能
            // 插进中间（Task 8 的关闭协议依赖这一点）。
            if (!ContinueStartupSynchronously(token))
            {
                staged.Dispose();
                staged = null;
                return StartupCancelled(token);
            }

            // UseAsNew：S2 已物化/应用过视图 state，迁移后必须在重放前把 visible+hidden
            // 的 state 与 pinned state 一并改写，否则保存会写回旧 persisted id，下次打开
            // 判 unresolved（spec §3.4 第 9 项）。
            if (bindingKeyRemap.Count > 0)
            {
                try
                {
                    persistedIdRemap = BuildPersistedIdRemap(bindingKeyRemap);
                    if (persistedIdRemap.Count > 0)
                        document = RemapUseAsNewViews(document, persistedIdRemap);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "workspace startup use-as-new state remap failed");
                    warnings.Add("UseAsNewRemapFailed");
                    staged.Dispose();
                    staged = null;
                    return await FinalizeStartupPartialAsync(
                        document, path, warnings,
                        $"UseAsNew 状态迁移失败：{ex.Message}", token).ConfigureAwait(true);
                }
            }

            var restoredResourceIds = staged.RestoredResourceIds;
            var restoredBindingKeys = staged.RestoredBindingKeys;
            var sourceIdentity = staged.SourceIdentity;
            var unresolvedKeys = staged.UnresolvedBindingKeys;
            // 9e C1：runtime 记账（迁移前 key）必须在 commit 置 null 前捕获。
            var stagedBindingRuntime = staged.BindingRuntimeSourceIds;
            try
            {
                _recoveryHost!.Commit(staged);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "workspace startup commit failed");
                staged.Dispose();
                staged = null;
                warnings.Add("CommitFailed");
                return await FinalizeStartupPartialAsync(
                    document, path, warnings, "资源提交失败", token).ConfigureAwait(true);
            }

            staged = null;
            // staging identity 是迁移前 binding 构造的，安装 resolver 前必须把 persisted
            // 侧改成新 id，否则新 id 文档/视图无法被 resolver 反查，捕获也会写回旧 id。
            var identity = persistedIdRemap is { Count: > 0 }
                ? sourceIdentity.RemapPersisted(persistedIdRemap)
                : sourceIdentity;
            _sourceResolver = identity.ToResolver();
            if (persistedIdRemap is { Count: > 0 })
            {
                _persistedSourceIdRemap = new Dictionary<string, string>(
                    persistedIdRemap, StringComparer.Ordinal);
            }

            _restoredResourceIds = restoredResourceIds.ToHashSet(StringComparer.Ordinal);
            _restoredBindingKeys = restoredBindingKeys
                .Select(key => bindingKeyRemap.GetValueOrDefault(key) ?? key)
                .ToHashSet(StringComparer.Ordinal);
            // staging 的 unresolved 记账使用迁移前的 key；先按 remap 查，再回退原 key。
            _unresolvedPersistedSourceIds = unresolvedKeys
                .Select(key => BindingPersistedIdOf(
                        document, bindingKeyRemap.GetValueOrDefault(key) ?? key)
                    ?? BindingPersistedIdOf(document, key))
                .Where(id => id is not null).Select(id => id!)
                .ToHashSet(StringComparer.Ordinal);

            // 9e C1：Commit 成功后把 staging 决策结果写回 UDS 视图状态；
            // S5 重放/后续物化据此只恢复配置或发起一次分析。
            try
            {
                document = ApplyUdsOfflineRestoreState(
                    document, WorkspaceResourceDocument.Parse(document),
                    path, stagedBindingRuntime, bindingKeyRemap);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "workspace uds offline restore state failed");
                warnings.Add("UdsOfflineRestoreStateFailed");
            }

            // S5 重放失败同样属于部分恢复：视图已经物化但新身份未应用，必须进入
            // untitled dirty 并由 pinned 原 state 保住未应用内容（spec §3.2/§3.4）。
            var replayFailed = !ReplayVisibleViews(document, token);

            _session.EndRestore();
            // Complete 只看 _partialRestore：S2 骨架结果、S5 重放结果、staging 真正
            // 恢复的数量与明确未解析的 binding 在 Finalize 前一次性收敛
            // （不得在方法开头提前置位）。
            // Ruling P44：资源判据只统计 recovery host 实际 staging 的 kind
            // （Asc/Blf/Tmtrace）。DBC/ODX/A2L/参数集/Bench 从不进入 staging，
            // 把它们算作“未恢复”会让含这些资源的工作区永远 Partial。
            var stagingResourceCount = parsed.Resources.Count(
                resource => WorkspaceRecoveryHost.IsStagedResourceKind(resource.Kind));
            _partialRestore = _startupSkeletonPartial
                || replayFailed
                || restoredResourceIds.Count < stagingResourceCount
                || restoredBindingKeys.Count < document.SessionBindings.Count
                || unresolvedKeys.Count > 0;
            var finalized = FinalizeRestoredDocument(
                document, _restoredResourceIds.ToList(), _restoredBindingKeys.ToList(),
                bindingKeyRemap, decisionsApplied, startup: true, path, warnings);
            _startupPending = false;
            State = WorkspaceOperation.Idle;
            ReleaseStartupToken(token);
            return new WorkspaceStartupCompletion(
                _startupOutcome, finalized.Complete, finalized.Warnings,
                finalized.Complete ? null : "工作区仅部分恢复");
        }
        catch (OperationCanceledException)
        {
            staged?.Dispose();
            return StartupCancelled(token);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "workspace startup restore failed");
            staged?.Dispose();
            return await FinalizeStartupPartialAsync(
                document, path, warnings, ex.Message, token).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// 启动续体的异步取消闸门。除调用方 ct 与操作 token 外，还必须响应关闭协议：
    /// 关闭决策在途时停在这里等用户在提示里的选择；Save/Discard 确认后不得再推进，
    /// Cancel 则恢复启动并继续。
    /// </summary>
    private async Task<bool> ContinueStartupAsync(
        WorkspaceOperationToken token, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        while (_startupClosePending && _startupCloseDecision is { } pending)
        {
            var decision = await pending.Task.ConfigureAwait(true);
            if (decision != WorkspaceStartupCloseDecision.Continue) return false;
        }

        return !token.IsCancelled;
    }

    /// <summary>
    /// 无 await 的 Commit/重放/Finalize 区只能检查 token 与在途关闭决策：
    /// 关闭请求无法在这段插入，但闸门可能已经把决策置位。
    /// </summary>
    private bool ContinueStartupSynchronously(WorkspaceOperationToken token)
        => !token.IsCancelled && !_startupClosePending;

    /// <summary>取消终态：退出外层恢复作用域、复位 pending/State 并释放启动 token。</summary>
    private WorkspaceStartupCompletion StartupCancelled(WorkspaceOperationToken token)
    {
        _session.EndRestore();
        _startupPending = false;
        State = WorkspaceOperation.Idle;
        ReleaseStartupToken(token);
        return new WorkspaceStartupCompletion(
            _startupOutcome, false, ["StartupCancelled"], "启动恢复已取消");
    }

    /// <summary>
    /// 部分恢复终态：保留文档底座（未恢复项按 original 保留）并进入 untitled dirty；
    /// 壳层必须清空旧身份，绝不暴露半恢复的路径。
    /// </summary>
    private Task<WorkspaceStartupCompletion> FinalizeStartupPartialAsync(
        WorkspaceDocument document, string path, List<string> warnings, string message,
        WorkspaceOperationToken token)
    {
        document = MarkUdsOfflineStatesUnresolved(document, path);
        _session.EndRestore();
        _currentDocument = document;
        _restoredResourceIds.Clear();
        _restoredBindingKeys.Clear();
        _sourceResolver = WorkspaceSourceIdentityResolver.Empty;
        _unresolvedPersistedSourceIds.Clear();
        // 未恢复项必须按 original 保留；commit 失败时不得把回滚掉的 runtime id 写进 overlay。
        CaptureOverlayOriginal(document);
        _session.BeginPartialSwitch();
        _partialRestore = true;
        _startupPending = false;
        State = WorkspaceOperation.Idle;
        ReleaseStartupToken(token);
        WorkspacePathCommitted?.Invoke(null);
        return Task.FromResult(new WorkspaceStartupCompletion(
            WorkspaceStartupOutcome.Applied, false,
            warnings.Concat(["StartupPartialRestore"]).ToList(), message));
    }

    /// <summary>
    /// S5：Commit 成功后重新对 visible 且声明 codec 的视图应用一次 state，
    /// 让 codec 拿到刚安装的打开侧身份。hidden 视图不重放；单视图失败只 pin
    /// 原 state 并记失败实例，绝不打断启动——由调用方把失败纳入 Complete 判据。
    /// 返回 true 表示所有可见视图重放成功。
    /// </summary>
    private bool ReplayVisibleViews(WorkspaceDocument document, WorkspaceOperationToken token)
    {
        if (token.IsCancelled) return false;
        var failed = false;
        foreach (var view in document.Views.Where(v =>
                     v.Lifecycle == WorkspaceLifecycle.Visible))
        {
            if (!_codecs.TryGet(view.TypeId, out var codec) || codec is null) continue;
            try
            {
                codec.Apply(view.InstanceId, view.State.DeepClone(), BuildViewStateContext());
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex, "workspace startup replay failed for {Instance}", view.InstanceId);
                _failedViewInstances.Add(view.InstanceId);
                _pinnedViewStates[view.InstanceId] = view.State.DeepClone();
                failed = true;
            }
        }

        return !failed;
    }

    /// <summary>按 binding key 从工作文档读 persistedSourceId；条目不存在返回 null。</summary>
    private static string? BindingPersistedIdOf(WorkspaceDocument document, string bindingKey)
        => document.SessionBindings.OfType<JsonObject>()
            .FirstOrDefault(node => BindingKeyOf(node) == bindingKey) is { } obj
            && obj["persistedSourceId"] is JsonValue value
            && value.TryGetValue<string>(out var persisted)
                ? persisted
                : null;

    /// <summary>
    /// 重置当前布局：把 live 布局恢复成当前工作区文档里保存的 dockTree。
    /// 只重排骨架，不关闭视图、不执行 DomainStop；成功置 dirty，身份/路径不变。
    /// </summary>
    public WorkspaceResetResult ResetCurrentLayout(Window? owner)
    {
        if (State != WorkspaceOperation.Idle)
            return BusyReset();

        State = WorkspaceOperation.Preparing;
        try
        {
            WorkspaceDockTree before;
            try
            {
                before = _shell.CaptureLayout();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "workspace layout capture failed before reset");
                return new WorkspaceResetResult(false, $"捕获当前布局失败：{ex.Message}", []);
            }

            // 部分恢复后的原始 dockTree 含未能恢复的浮动窗口，按它重建会把失败窗口
            // 建回来；未命名工作区没有文档布局，此时目标等于 live → no-op
            // （不重新读文件，也不套用目录默认组合）。
            var target = _partialRestore
                ? before
                : _currentDocument?.DockTree ?? before;

            if (LayoutEquals(before, target))
                return new WorkspaceResetResult(true, null, []);

            if (!TryConfirmReset(
                    "重置当前布局", BuildResetCurrentMessage(), out var confirmationFailure))
            {
                return confirmationFailure!;
            }

            return ResetLayout(target, before);
        }
        finally
        {
            State = WorkspaceOperation.Idle;
        }
    }

    /// <summary>
    /// 恢复出厂布局：按视图目录的 <see cref="DefaultPlacement"/> 组合重建骨架。
    /// 不读当前文档布局，不删除任何资源；未知视图由壳保留隐藏锚点。
    /// </summary>
    public WorkspaceResetResult RestoreFactoryLayout(Window? owner)
    {
        if (State != WorkspaceOperation.Idle)
            return BusyReset();

        State = WorkspaceOperation.Preparing;
        try
        {
            WorkspaceDockTree before;
            try
            {
                before = _shell.CaptureLayout();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "workspace layout capture failed before factory reset");
                return new WorkspaceResetResult(false, $"捕获当前布局失败：{ex.Message}", []);
            }

            WorkspaceDockTree target;
            try
            {
                target = WorkspaceDockLayoutBuilder.BuildWorkspaceTree(_registry);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "workspace factory layout build failed");
                return new WorkspaceResetResult(false, $"构建出厂布局失败：{ex.Message}", []);
            }

            if (LayoutEquals(before, target))
                return new WorkspaceResetResult(true, null, []);

            if (!TryConfirmReset(
                    "恢复出厂布局", BuildRestoreFactoryMessage(), out var confirmationFailure))
            {
                return confirmationFailure!;
            }

            return ResetLayout(target, before);
        }
        finally
        {
            State = WorkspaceOperation.Idle;
        }
    }

    /// <summary>
    /// 执行布局-only 重建与失败回滚。失败先尝试恢复操作前捕获的布局；只有回滚
    /// 也失败才按部分恢复进入未命名脏状态。任何异常都转成结构化结果，不裸抛。
    /// </summary>
    private WorkspaceResetResult ResetLayout(WorkspaceDockTree target, WorkspaceDockTree before)
    {
        State = WorkspaceOperation.Restoring;
        IReadOnlyList<string> resetWarnings;
        try
        {
            resetWarnings = _shell.RebuildLayoutPreservingAttachments(target);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "workspace layout reset failed; rolling back");
            var warnings = new List<string> { "LayoutResetFailed" };
            try
            {
                _ = _shell.RebuildLayoutPreservingAttachments(before);
            }
            catch (Exception rollback)
            {
                _logger.LogError(rollback, "workspace layout rollback failed");
                warnings.Add("LayoutResetRollbackFailed");
                // 布局已不可信：按部分恢复语义放弃旧身份，后续保存以 live 布局为准。
                _session.BeginPartialSwitch();
                // Ruling P19：拆除/回滚双失败不会进入 Finalize；必须在这里把
                // “无标题”提交给壳，位置与 Open 的拆除失败边界一致。
                WorkspacePathCommitted?.Invoke(null);
                return new WorkspaceResetResult(
                    false, $"重置布局失败且回滚失败：{ex.Message}；{rollback.Message}", warnings);
            }

            return new WorkspaceResetResult(false, $"重置布局失败：{ex.Message}", warnings);
        }

        // 只改布局：身份/路径不变，但当前布局已偏离最后一次保存。
        _session.MarkDirty();
        return new WorkspaceResetResult(true, null, resetWarnings);
    }

    /// <summary>
    /// 重置确认：只确认“放弃当前布局编辑”。壳异常转成结构化失败（确认失败 ≠ 取消）。
    /// </summary>
    private bool TryConfirmReset(
        string title, string message, out WorkspaceResetResult? failure)
    {
        failure = null;
        try
        {
            if (_shell.ConfirmSwitch(title, message))
                return true;
            failure = new WorkspaceResetResult(false, "已取消", []);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "workspace reset confirmation failed");
            failure = new WorkspaceResetResult(false, $"确认重置失败：{ex.Message}", []);
            return false;
        }
    }

    /// <summary>
    /// 布局等价：比较 root、活动实例、浮动组几何与组内布局；Raw 是合并底座，
    /// 不参与比较。用于 no-op 判定，避免“重置”把未编辑的布局标脏。
    /// </summary>
    private static bool LayoutEquals(WorkspaceDockTree left, WorkspaceDockTree right)
    {
        if (!string.Equals(
                left.ActiveViewInstanceId, right.ActiveViewInstanceId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!JsonNode.DeepEquals(left.Root, right.Root))
            return false;
        if (left.FloatingWindows.Count != right.FloatingWindows.Count)
            return false;

        for (var i = 0; i < left.FloatingWindows.Count; i++)
        {
            var a = left.FloatingWindows[i];
            var b = right.FloatingWindows[i];
            if (!a.Left.Equals(b.Left) || !a.Top.Equals(b.Top)
                || !a.Width.Equals(b.Width) || !a.Height.Equals(b.Height))
            {
                return false;
            }

            if (!JsonNode.DeepEquals(a.Layout, b.Layout))
                return false;
        }

        return true;
    }

    /// <summary>
    /// 批量拆除所有 visible/hidden 活视图；任何壳异常（含批量模式开关）都转为结构化
    /// 失败结果，不向打开流程裸抛。成功时 <paramref name="result"/> 为 null。
    /// </summary>
    private bool TeardownLiveViews(
        IReadOnlyList<string> warnings, out WorkspaceOpenResult? result)
    {
        result = null;
        var ok = false;
        try
        {
            _shell.SetBulkTeardown(true);
            foreach (var live in _shell.LiveViews
                         .Where(v => v.State is ViewInstanceState.Visible or ViewInstanceState.Hidden)
                         .ToList())
            {
                bool closed;
                try
                {
                    closed = _shell.CloseView(live.InstanceId);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "workspace view teardown failed for {Instance}", live.InstanceId);
                    result = new WorkspaceOpenResult(
                        false, null, $"视图拆除失败：{ex.Message}", warnings, null);
                    return false;
                }

                if (!closed)
                {
                    result = new WorkspaceOpenResult(
                        false, null, "视图拆除失败（内容仍保留）", warnings, null);
                    return false;
                }
            }

            ok = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "workspace teardown failed");
            result = new WorkspaceOpenResult(
                false, null, $"视图拆除失败：{ex.Message}", warnings, null);
            ok = false;
        }
        finally
        {
            // 退出批量模式失败本身也是降级状态：已发生则升级为结构化失败；
            // 若已有更早的失败，保留原始异常消息，不覆盖。
            try
            {
                _shell.SetBulkTeardown(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "workspace bulk teardown reset failed");
                if (ok)
                {
                    result = new WorkspaceOpenResult(
                        false, null, $"退出批量拆除失败：{ex.Message}", warnings, null);
                    ok = false;
                }
            }
        }

        return ok;
    }

    /// <summary>
    /// 按文档重建骨架并物化视图。调用方必须先完成删除式拆除；任何失败或取消都转为
    /// warning/partial，并把未处理的 visible 视图按失败保留，避免保存时被当成已移除。
    /// </summary>
    private bool RestoreDocument(
        WorkspaceDocument document, WorkspaceOperationToken token, out List<string> warnings,
        bool viewsRestoreCommitted = true)
    {
        warnings = [];
        var partial = false;
        var processed = new HashSet<string>(StringComparer.Ordinal);

        // 恢复期间壳产生的布局事件不得把刚打开的工作区误标为未保存。
        _session.BeginRestore();
        try
        {
            try
            {
                // 实例登记必须先于任何 Materialize：多实例 trace#2 只靠目录查不到，
                // 必须先 AdoptInstance 建立 instance -> type 映射（2c 契约）。
                _shell.ResetInstances();
                foreach (var view in document.Views)
                    _shell.AdoptInstance(view.InstanceId, view.TypeId, OrdinalOf(view.InstanceId));

                foreach (var view in document.Views)
                {
                    if (!_registry.TryGet(view.TypeId, out _))
                        _shell.RegisterUnknownView(view.InstanceId, view.TypeId);
                }

                WorkspaceLayoutApplyResult? applied = null;
                try
                {
                    applied = _shell.ApplyLayout(document.DockTree);
                    _skeletonUnavailable = false;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "workspace skeleton build failed; applying default layout");
                    warnings.Add("SkeletonBuildFailed");
                    partial = true;
                    try
                    {
                        _shell.ApplyDefaultLayout();
                        _skeletonUnavailable = false;
                    }
                    catch (Exception fallback)
                    {
                        _logger.LogError(fallback, "default layout fallback failed");
                        warnings.Add("SkeletonFallbackFailed");

                        // 骨架不变量（spec §5.2）：要么完整恢复，要么原子替换为明确的
                        // 空/默认骨架；禁止留下不可保存的半棵树。默认骨架也失败时，
                        // 再尝试一次显式空骨架；它仍失败则中止恢复，并禁止把当前
                        // 半棵树当保存投影（BuildDocument 返回 CaptureFailed）。
                        try
                        {
                            applied = _shell.ApplyLayout(EmptyDockTree());
                            _skeletonUnavailable = false;
                            warnings.Add("SkeletonEmptyFallback");
                        }
                        catch (Exception emptyFallback)
                        {
                            _logger.LogError(
                                emptyFallback, "empty skeleton fallback failed; aborting restore");
                            warnings.Add("SkeletonUnavailable");
                            _skeletonUnavailable = true;
                            PinUnprocessedViews(document, processed, warnings);
                            ApplyPreferencesSafely(document, warnings);
                            return true;
                        }
                    }
                }

                // 偏好应用与骨架来源无关：文档骨架、默认骨架、空骨架成功后各一次。
                ApplyPreferencesSafely(document, warnings);

                if (applied is not null)
                {
                    // 夹取回主屏等降级不阻断恢复，但必须进入可见 warning。
                    warnings.AddRange(applied.Warnings);
                    foreach (var failedWindow in applied.FailedWindows)
                    {
                        partial = true;
                        warnings.Add("FloatingWindowRestoreFailed");
                        var failedIds = FlattenIds(failedWindow.Layout).ToList();
                        // 同一 code 可能对应多个失败窗口；日志必须带视图 id 才能定位。
                        _logger.LogWarning(
                            "workspace floating window restore failed for {Ids}",
                            string.Join(',', failedIds));
                        foreach (var id in failedIds)
                            _failedViewInstances.Add(id);
                    }
                }

                foreach (var view in document.Views
                             .Where(v => v.Lifecycle == WorkspaceLifecycle.Visible))
                {
                    if (token.IsCancelled) break;
                    if (MaterializeOne(view, token, warnings, ref partial, viewsRestoreCommitted))
                        processed.Add(view.InstanceId);
                }

                if (applied is not null)
                {
                    var candidates = BuildActivationCandidates(document);
                    foreach (var id in candidates)
                    {
                        if (token.IsCancelled) break;
                        try
                        {
                            _shell.Activate(id);
                            break;
                        }
                        catch (Exception ex)
                        {
                            warnings.Add("ActivateFailed");
                            _logger.LogWarning(ex, "workspace activation failed for {Instance}", id);
                        }
                    }
                }

                if (token.IsCancelled)
                    partial = true;
                PinUnprocessedViews(document, processed, warnings);
                return partial;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "workspace restore aborted");
                warnings.Add("RestoreFailed");
                PinUnprocessedViews(document, processed, warnings);
                return true;
            }
        }
        finally
        {
            _session.EndRestore();

            // 恢复降级必须可诊断：结果里的 warning 目前只在状态栏显示数量，
            // 原文只有写进日志才能被排查（离屏回退、浮动窗降级、骨架回退等）。
            foreach (var warning in warnings)
                _logger.LogWarning("workspace restore warning: {Warning}", warning);
        }
    }

    /// <summary>
    /// 把尚未处理的 visible 视图按“恢复失败”保留并 pin 原始 state：
    /// 它们没有 live 实例也不在布局里，若不标记就会被保存投影当成用户已关闭而删除。
    /// </summary>
    private void PinUnprocessedViews(
        WorkspaceDocument document, HashSet<string> processed, List<string> warnings)
    {
        var skipped = document.Views
            .Where(v => v.Lifecycle == WorkspaceLifecycle.Visible
                        && !processed.Contains(v.InstanceId))
            .ToList();
        if (skipped.Count == 0) return;

        warnings.Add("ViewRestoreSkipped");
        foreach (var view in skipped)
        {
            _failedViewInstances.Add(view.InstanceId);
            _pinnedViewStates[view.InstanceId] = view.State.DeepClone();
            _logger.LogWarning("workspace view restore skipped for {Instance}", view.InstanceId);
        }
    }

    /// <summary>
    /// 视图移除前捕获当前 state（必须在 VM Dispose 之前，由壳保证时序）。
    /// capture 失败时 warning + 保留原 state，不得静默丢弃用户最后的视口。
    /// </summary>
    internal void OnViewRemoving(string instanceId)
    {
        var view = _currentDocument?.Views.FirstOrDefault(v =>
            string.Equals(v.InstanceId, instanceId, StringComparison.Ordinal));
        if (view is null) return;
        if (!_codecs.TryGet(view.TypeId, out var codec) || codec is null) return;

        var originalState = view.State;
        try
        {
            _removedViewStates[instanceId] =
                codec.Capture(instanceId, originalState, BuildViewStateContext());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex, "workspace view capture on remove failed for {Instance}", instanceId);
            _removedViewStates[instanceId] = originalState.DeepClone();
        }
    }

    /// <summary>
    /// 壳物化视图后按当前文档重放 state（hidden 视图延迟到用户真正打开时）。
    /// 协调器自身物化的回流由 <see cref="_materializingFromCoordinator"/> 抑制；
    /// Apply 失败按恢复失败记账并 pin 最后一次 state，不打断壳操作。
    /// </summary>
    internal void OnViewMaterialized(string instanceId)
    {
        // Ruling P9：MaterializeOne 已直接 Apply，事件回流不得再 Apply 一次。
        if (_materializingFromCoordinator > 0) return;

        var view = _currentDocument?.Views.FirstOrDefault(v =>
            string.Equals(v.InstanceId, instanceId, StringComparison.Ordinal));
        if (view is null || _failedViewInstances.Contains(instanceId)) return;
        if (!_codecs.TryGet(view.TypeId, out var codec) || codec is null) return;

        var state = _removedViewStates.TryGetValue(instanceId, out var cached)
            ? cached
            : view.State;
        try
        {
            codec.Apply(instanceId, state.DeepClone(), BuildViewStateContext());
            // 缓存是一次性的：已成功应用到 live 实例后，后续任何误发事件都必须
            // 回落到当前文档 state，不得再用旧缓存覆盖实时视口。
            _removedViewStates.Remove(instanceId);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex, "workspace view apply on materialize failed for {Instance}", instanceId);
            _failedViewInstances.Add(instanceId);
            _pinnedViewStates[instanceId] = state.DeepClone();
        }
    }

    /// <summary>
    /// 物化单个视图并应用其状态；失败一律转为 partial + pinned 原始 state。
    /// 返回 false 表示 token 已取消、本次没有尝试物化——调用方不得把它记为已处理，
    /// 否则 <see cref="PinUnprocessedViews"/> 不会接管，保存时会被当成用户关闭而删除。
    /// </summary>
    private bool MaterializeOne(
        WorkspaceViewEntry view, WorkspaceOperationToken token,
        List<string> warnings, ref bool partial, bool viewsRestoreCommitted = true)
    {
        if (token.IsCancelled) return false;
        JsonNode? appliedState = null;
        try
        {
            // Ruling P9：协调器自身的物化由本方法直接 Apply；期间壳触发的
            // ViewMaterialized 必须抑制，否则同一 state 会被应用两次。
            _materializingFromCoordinator++;
            try
            {
                _shell.Materialize(view.InstanceId);
            }
            finally
            {
                _materializingFromCoordinator--;
            }

            if (_codecs.TryGet(view.TypeId, out var codec) && codec is not null)
            {
                // Remove→Create 后重开：优先重放关闭前捕获的最新 state。
                appliedState = _removedViewStates.TryGetValue(view.InstanceId, out var cached)
                    ? cached
                    : view.State;
                codec.Apply(
                    view.InstanceId, appliedState.DeepClone(),
                    BuildViewStateContext(viewsRestoreCommitted));
            }
        }
        catch (Exception ex)
        {
            partial = true;
            warnings.Add("ViewRestoreFailed");
            _failedViewInstances.Add(view.InstanceId);
            _pinnedViewStates[view.InstanceId] = (appliedState ?? view.State).DeepClone();
            _logger.LogWarning(ex, "workspace view restore failed for {Instance}", view.InstanceId);
        }

        return true;
    }

    /// <summary>
    /// 激活候选顺序：文档活动页（visible）→ 壳当前活动页 → 第一个 visible 条目 → 其余
    /// visible 条目。去重且保持顺序；恢复失败的实例必须跳过——否则激活会立刻再次
    /// 调用工厂（Failed → 重试），在恢复阶段造成一次无意义的立即重试。
    /// </summary>
    private IReadOnlyList<string> BuildActivationCandidates(WorkspaceDocument document)
    {
        var candidates = new List<string>();

        void Add(string? id)
        {
            if (id is null || candidates.Contains(id)) return;
            if (_failedViewInstances.Contains(id)) return;
            candidates.Add(id);
        }

        if (document.DockTree.ActiveViewInstanceId is { } activeId
            && document.Views.Any(v => v.InstanceId == activeId
                                       && v.Lifecycle == WorkspaceLifecycle.Visible))
        {
            Add(activeId);
        }

        Add(_shell.ActiveViewInstanceId);
        foreach (var view in document.Views
                     .Where(v => v.Lifecycle == WorkspaceLifecycle.Visible))
            Add(view.InstanceId);
        return candidates;
    }

    /// <summary>新增工作区的默认文档：目录中 docked 条目 visible，floating/hidden 条目 hidden；预设按显式集合可见。</summary>
    private WorkspaceDocument BuildDefaultDocument(
        PeakCan.Host.App.Workspace.Wpf.WorkspaceLayoutPreset? preset = null)
    {
        var model = preset is { } selected
            ? WorkspaceDockLayoutBuilder.Build(_registry, selected)
            : WorkspaceDockLayoutBuilder.Build(_registry);
        var visibleIds = new HashSet<string>(
            WorkspaceDockLayoutBuilder.FlattenIds(model.Root), StringComparer.Ordinal);
        var views = new List<WorkspaceViewEntry>();
        foreach (var descriptor in _registry.MenuItems())
        {
            var visible = preset is null
                ? descriptor.DefaultPlacement == DefaultPlacement.Docked
                : visibleIds.Contains(descriptor.ViewTypeId);
            views.Add(new WorkspaceViewEntry(
                descriptor.ViewTypeId,
                descriptor.ViewTypeId,
                visible
                    ? WorkspaceLifecycle.Visible
                    : WorkspaceLifecycle.Hidden,
                new JsonObject(),
                null));
        }

        return new WorkspaceDocument(
            1, "", null, views, WorkspaceDockTreeFactory.FromDockModel(model), null,
            new JsonArray(), new JsonArray(), null, null, new JsonArray(), new JsonObject(), null, null);
    }

    /// <summary>应用偏好失败只 warning，不让壳实现缺陷阻断整次恢复。</summary>
    private void ApplyPreferencesSafely(WorkspaceDocument document, List<string> warnings)
    {
        try
        {
            _shell.ApplyPreferences(document.LayoutPreferences);
        }
        catch (Exception ex)
        {
            warnings.Add("PreferencesApplyFailed");
            _logger.LogWarning(ex, "workspace layout preferences apply failed");
        }
    }

    /// <summary>
    /// 风险确认的壳异常也必须转成结构化结果（确认失败 ≠ 用户取消）。
    /// 返回 false 时 <paramref name="failure"/> 非 null 表示壳异常。
    /// </summary>
    private bool TryConfirmSwitch(
        string title, string message, IReadOnlyList<string> warnings,
        out WorkspaceOpenResult? failure)
    {
        failure = null;
        try
        {
            return _shell.ConfirmSwitch(title, message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "workspace switch confirmation failed");
            failure = new WorkspaceOpenResult(
                false, WorkspaceLoadError.IoError, $"确认切换失败：{ex.Message}", warnings, null);
            return false;
        }
    }

    /// <summary>
    /// 实例序号只从显式 <c>#N</c> 约定解析（trace#2 → 2）；尾部不是正整数时为 1，
    /// 不得用前缀猜类型。
    /// </summary>
    private static int OrdinalOf(string instanceId)
    {
        var hash = instanceId.LastIndexOf('#');
        return hash >= 0 && int.TryParse(instanceId[(hash + 1)..], out var n) && n > 0 ? n : 1;
    }

    private static string BuildSwitchMessage(WorkspaceDocument document, string path)
        => $"打开工作区“{document.Name}”（{path}）将关闭当前布局；未保存的修改会丢失，是否继续？";

    private static string BuildNewMessage()
        => "新建工作区将关闭当前布局；未保存的修改会丢失，是否继续？";

    // 重置不停止任何领域任务，确认文案只提布局编辑，不得声称会停止任务。
    private static string BuildResetCurrentMessage()
        => "重置当前布局将放弃当前的布局调整，是否继续？";

    private static string BuildRestoreFactoryMessage()
        => "恢复出厂布局将放弃当前的布局调整，是否继续？";

    private static WorkspaceOpenResult CancelledOpen(IReadOnlyList<string> warnings)
        => new(false, null, "已取消", warnings, null);

    private static WorkspaceOpenResult FailedOpen(
        WorkspaceLoadError error, string? message, IReadOnlyList<string> warnings)
        => new(false, error, message, warnings, null);

    private static WorkspaceOpenResult BusyOpen()
        => new(false, null, "工作区正在执行其它操作，打开/新建被拒绝", [], null);

    // ---------- 测试接缝（InternalsVisibleTo 可见；不改变生产语义） ----------

    /// <summary>测试探针：当前启动/打开操作的 token（关闭协议断言用）。</summary>
    internal WorkspaceOperationToken? ActiveTokenForTest => _activeToken;

    /// <summary>
    /// 测试探针：异步启动续体尚未处理的输入（含 pending 标记）。
    /// 生产侧读取点在 Task 7 的 CompleteStartupRestoreAsync。
    /// </summary>
    internal (WorkspaceDocument? Document, string? Path, bool Pending) StartupPendingForTest
        => (_startupDocument, _startupPath, _startupPending);

    /// <summary>测试接缝：替换进程级恢复门闩（组合根接线在 Task 9/17）。</summary>
    internal WorkspaceCoordinator WithRestoreGateForTest(WorkspaceRestoreGate gate)
    {
        _restoreGate = gate ?? throw new ArgumentNullException(nameof(gate));
        return this;
    }

    internal WorkspaceCoordinator WithLoader(IWorkspaceDocumentLoader loader)
        => new(_store, loader, _registry, _codecs, _session, _shell,
            _closePrompt, _recent, _logger, _recoveryHost, _choicePrompt, _contentHasher,
            _restoreGate);

    internal WorkspaceCoordinator WithCodecs(WorkspaceViewStateCodecRegistry codecs)
        => new(_store, _loader, _registry, codecs, _session, _shell,
            _closePrompt, _recent, _logger, _recoveryHost, _choicePrompt, _contentHasher,
            _restoreGate);

    internal WorkspaceCoordinator WithClosePrompt(IWorkspaceClosePrompt prompt)
        => new(_store, _loader, _registry, _codecs, _session, _shell,
            prompt, _recent, _logger, _recoveryHost, _choicePrompt, _contentHasher,
            _restoreGate);

    /// <summary>测试接缝：给基础夹具补资源恢复依赖（宿主/选择提示/哈希器）。</summary>
    internal WorkspaceCoordinator WithRecoveryForTest(
        IWorkspaceRecoveryHost? recoveryHost,
        IWorkspaceResourceChoicePrompt? choicePrompt,
        IWorkspaceContentHasher? contentHasher)
        => new(_store, _loader, _registry, _codecs, _session, _shell,
            _closePrompt, _recent, _logger, recoveryHost, choicePrompt, contentHasher,
            _restoreGate);

    /// <summary>测试接缝：壳已持有协调器后替换三向关闭提示（不可换协调器实例）。</summary>
    internal void SetClosePromptForTest(IWorkspaceClosePrompt prompt)
        => _closePrompt = prompt ?? throw new ArgumentNullException(nameof(prompt));

    internal void CancelActiveOperationForTest() => _activeToken?.Cancel();

    /// <summary>当前关闭 attempt 的 token；无进行中的关闭时为 null。</summary>
    internal WorkspaceOperationToken? ClosingTokenForTest => _closingAttempt?.Token;

    /// <summary>模拟关闭 attempt 在保存子阶段被取消（覆盖 Closing 内的取消窗口）。</summary>
    internal void CancelClosingForTest() => _closingAttempt?.Token.Cancel();

    internal void SetCurrentDocumentForTest(WorkspaceDocument document, string path)
    {
        _currentDocument = document;
        _session.SetWorkspace(path);
    }

    internal void SetStateForTest(WorkspaceOperation state) => State = state;

    /// <summary>
    /// 布局变化入口。恢复/资源决策期间的布局事件不得把工作区误标为未保存。
    /// </summary>
    public void MarkLayoutDirty()
    {
        if (State is WorkspaceOperation.Preparing
            or WorkspaceOperation.AwaitingResourceChoices
            or WorkspaceOperation.TearingDown
            or WorkspaceOperation.Restoring)
        {
            return;
        }

        _session.MarkDirty();
    }

    /// <summary>
    /// 捕获 live 布局与视图状态，并合并进当前文档底座。捕获/codec 失败返回 null，
    /// 由调用方按 <see cref="WorkspaceSaveError.CaptureFailed"/> 结构化上报。
    /// </summary>
    private WorkspaceDocument? BuildDocument(
        List<string> warnings,
        out IReadOnlyList<WorkspaceLiveView> liveViews,
        out WorkspaceSaveError? error,
        out string? message)
    {
        // 骨架全部回退失败后，当前树是半成品：捕获它会写出不可恢复的布局。
        // 保存必须结构化失败，直到下一次骨架成功建立（打开/新建/重置）。
        if (_skeletonUnavailable)
        {
            liveViews = [];
            error = WorkspaceSaveError.CaptureFailed;
            message = "布局骨架不可用，无法保存当前工作区";
            return null;
        }

        WorkspaceDockTree live;
        try
        {
            live = _shell.CaptureLayout();
            liveViews = _shell.LiveViews;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "workspace capture failed");
            liveViews = [];
            error = WorkspaceSaveError.CaptureFailed;
            message = ex.Message;
            return null;
        }

        List<WorkspaceViewEntry> entries;
        try
        {
            entries = BuildViewEntries(live, liveViews);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "workspace view-state capture failed");
            error = WorkspaceSaveError.CaptureFailed;
            message = ex.Message;
            return null;
        }

        var baseDocument = _currentDocument ?? NewEmptyDocument();
        var document = WorkspaceDocumentMerger.Merge(
            baseDocument, live, entries, ReadPreferences(), warnings);
        if (_hasCapturedProjection)
        {
            document = document with
            {
                Resources = (JsonArray)_capturedResources!.DeepClone(),
                SessionBindings = (JsonArray)_capturedBindings!.DeepClone(),
            };
        }

        error = null;
        message = null;
        document = ApplyOverlay(document);
        if (document.Resources.Count > 0 || document.SessionBindings.Count > 0)
        {
            var viewIds = document.Views
                .Select(v => v.InstanceId)
                .ToHashSet(StringComparer.Ordinal);
            document = PruneReservedReferences(document, viewIds);
        }

        return document;
    }

    /// <summary>
    /// 修剪保留区对已不存在视图的引用：binding 指向的 viewInstance 或 resource 的
    /// ownerViews 若已被用户关闭/删除，写盘后加载器会判 Corrupt。binding 整体删除；
    /// resource 只移除失效的 ownerView（资源本身仍保留，满足“不删资源文件/条目”）。
    /// </summary>
    private static WorkspaceDocument PruneReservedReferences(
        WorkspaceDocument document, IReadOnlyCollection<string> viewIds)
    {
        var bindings = new JsonArray();
        foreach (var node in document.SessionBindings)
        {
            if (node is JsonObject obj
                && obj["viewInstance"] is JsonValue view
                && view.TryGetValue<string>(out var instanceId)
                && !viewIds.Contains(instanceId))
            {
                continue;
            }

            bindings.Add(node?.DeepClone());
        }

        var resources = new JsonArray();
        foreach (var node in document.Resources)
        {
            if (node is not JsonObject obj)
            {
                resources.Add(node?.DeepClone());
                continue;
            }

            var clone = (JsonObject)obj.DeepClone();
            if (clone["ownerViews"] is JsonArray owners)
            {
                var filtered = new JsonArray();
                foreach (var owner in owners)
                {
                    if (owner is JsonValue value
                        && value.TryGetValue<string>(out var ownerId)
                        && viewIds.Contains(ownerId))
                    {
                        filtered.Add(ownerId);
                    }
                }

                clone["ownerViews"] = filtered;
            }

            resources.Add(clone);
        }

        return document with { Resources = resources, SessionBindings = bindings };
    }

    /// <summary>
    /// 9e：把 staging 的最终结果写回 uds.logAnalysis 视图状态。
    /// resolved → 用 staging 实际指纹与资源最终路径；unresolved → 打标记，由 codec 只恢复配置不分析。
    /// </summary>
    internal static WorkspaceDocument ApplyUdsOfflineRestoreState(
        WorkspaceDocument document,
        WorkspaceResourceParseResult parsed,
        string workspacePath,
        IReadOnlyDictionary<string, string> bindingRuntimeSourceIds,
        IReadOnlyDictionary<string, string>? bindingKeyRemap)
    {
        var udsBindings = parsed.Bindings
            .Where(b => b.Domain == WorkspaceSourceDomain.UdsOffline)
            .ToList();
        if (udsBindings.Count == 0) return document;

        var dir = Path.GetDirectoryName(Path.GetFullPath(workspacePath)) ?? ".";
        var binding = udsBindings[0];
        var resolved = TryGetRuntimeSourceId(
            bindingRuntimeSourceIds, bindingKeyRemap, binding.Key, out var runtimeId);

        var views = document.Views.Select(view =>
        {
            if (!string.Equals(view.TypeId, "uds.logAnalysis", StringComparison.Ordinal))
                return view;
            if (view.State is not JsonObject original
                || original["udsOffline"] is not JsonObject)
                return view;

            var state = (JsonObject)original.DeepClone();
            var config = (JsonObject)state["udsOffline"]!;
            if (resolved)
            {
                var resource = binding.ResourceId is { } rid
                    ? parsed.Resources.FirstOrDefault(
                        r => string.Equals(r.Id, rid, StringComparison.Ordinal))
                    : null;
                if (resource is not null)
                {
                    config["filePath"] = resource.PathKind == "absolute"
                        ? resource.Path
                        : Path.GetFullPath(Path.Combine(dir, resource.Path));
                }
                config["sourceFingerprint"] = runtimeId;
                config.Remove("unresolved");
            }
            else
            {
                config["unresolved"] = true;
            }
            state["udsOffline"] = config;
            return view with { State = state };
        }).ToList();

        return document with { Views = views };
    }

    /// <summary>
    /// 9e：S2 物化发生在 Commit 之前，启动也可能不走到 S5；先把 UDS 状态标成未恢复，
    /// 这样启动中途关闭保存不会丢掉视图配置；S5/Finalize 会用真实结果覆盖标记。
    /// 失败只降级为日志，配置按原样保留。
    /// </summary>
    private WorkspaceDocument MarkUdsOfflineStatesUnresolved(
        WorkspaceDocument document, string path)
    {
        try
        {
            return ApplyUdsOfflineRestoreState(
                document, WorkspaceResourceDocument.Parse(document), path,
                new Dictionary<string, string>(StringComparer.Ordinal), bindingKeyRemap: null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "uds offline startup state marking failed");
            return document;
        }
    }

    /// <summary>
    /// staging 的 runtime 记账使用迁移前 binding key，而视图文档可能已按 UseAsNew
    /// 换成新 key；两个方向都查，查不到才算未恢复（绝不凭空发明身份）。
    /// </summary>
    private static bool TryGetRuntimeSourceId(
        IReadOnlyDictionary<string, string> runtimeSourceIds,
        IReadOnlyDictionary<string, string>? bindingKeyRemap,
        string bindingKey, out string? runtimeSourceId)
    {
        if (runtimeSourceIds.TryGetValue(bindingKey, out runtimeSourceId)) return true;
        if (bindingKeyRemap is not null)
        {
            // remap 是 oldKey → newKey；runtime 表按 oldKey 记账。
            foreach (var (oldKey, newKey) in bindingKeyRemap)
            {
                if (string.Equals(newKey, bindingKey, StringComparison.Ordinal)
                    && runtimeSourceIds.TryGetValue(oldKey, out runtimeSourceId))
                {
                    return true;
                }
            }
        }

        runtimeSourceId = null;
        return false;
    }

    /// <summary>
    /// 保存投影的最后一步：以原始底座为准，用 live 项覆盖；未恢复项保持原文，
    /// 绝不把默认值/缺失值当成用户删除（spec §6）。
    /// </summary>
    private WorkspaceDocument ApplyOverlay(WorkspaceDocument document)
    {
        if (!_overlay.HasEntries) return document;
        return document with
        {
            Resources = _overlay.ApplyResourcesCore(document.Resources),
            SessionBindings = _overlay.ApplyBindingsCore(document.SessionBindings),
        };
    }

    /// <summary>
    /// Open 成功后捕获原始底座；Live 项由保存投影在 Save 时生成。解析失败只记录：
    /// _currentDocument 仍是权威底座，同步保存不会因此丢项。显式传入 restored 集合时
    /// 按该集合过滤（Finalize 的最终记账）；未传时沿用协调器当前记账。
    /// </summary>
    private void CaptureOverlayOriginal(
        WorkspaceDocument document,
        IReadOnlySet<string>? restoredResourceIds = null,
        IReadOnlySet<string>? restoredBindingKeys = null)
    {
        if (document.Resources.Count == 0 && document.SessionBindings.Count == 0) return;
        try
        {
            var parsed = WorkspaceResourceDocument.Parse(document);
            if (parsed.Errors.Count == 0)
                _overlay.CaptureOriginal(
                    parsed,
                    restoredResourceIds ?? _restoredResourceIds,
                    restoredBindingKeys ?? _restoredBindingKeys);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "workspace resource overlay capture failed");
        }
    }

    /// <summary>
    /// 询问资源决策。未配置提示时按取消处理：不得静默自动选择或丢弃资源；
    /// 提示异常同样按取消（拿不到用户选择就绝不能继续破坏性切换）。
    /// </summary>
    private WorkspaceResourceChoiceResult AskResourceChoices(
        WorkspaceRestorePlan plan, Window? owner)
    {
        if (_choicePrompt is null) return WorkspaceResourceChoiceResult.Cancel();
        try
        {
            return _choicePrompt.Ask(plan, owner);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "workspace resource choice prompt failed; treating as cancel");
            return WorkspaceResourceChoiceResult.Cancel();
        }
    }

    /// <summary>
    /// 把 Relocate/UseNew 决策写回工作文档的 locator：解析新路径并计算指纹，
    /// 更新引用的 resources[] 条目（path/pathKind/fingerprint）和对应 binding 的
    /// sourceFingerprint。身份字段（资源 id、persistedSourceId、bundleSourceId）与
    /// 未知字段一律保留。全部计算成功后才在深拷贝上一次性替换；任何失败都在
    /// 触碰文档之前抛出，由调用方转成结构化失败（绝不半更新）。
    /// </summary>
    private async Task<WorkspaceDocument> ApplyResourceLocatorUpdatesAsync(
        WorkspaceDocument document,
        IReadOnlyList<WorkspaceResourceDecision> decisions,
        string workspacePath,
        CancellationToken ct)
    {
        var updates = decisions
            .Where(d => d.Kind is WorkspaceDecisionKind.Relocate or WorkspaceDecisionKind.UseNew)
            .ToList();
        if (updates.Count == 0) return document;

        var hasher = _contentHasher
            ?? throw new InvalidOperationException("内容哈希器未配置，无法更新资源 locator");
        var dir = Path.GetDirectoryName(Path.GetFullPath(workspacePath)) ?? ".";

        // 第一遍只做解析与哈希，不碰文档副本：所有决策都成功才进入第二遍。
        var locators = new Dictionary<string, (string Path, string PathKind, string Fingerprint)>(
            StringComparer.Ordinal);
        foreach (var decision in updates)
        {
            ct.ThrowIfCancellationRequested();
            var newPath = decision.NewPath;
            if (string.IsNullOrWhiteSpace(newPath))
                throw new InvalidOperationException($"resource '{decision.ResourceId}' requires NewPath");

            var absolute = Path.IsPathFullyQualified(newPath)
                ? Path.GetFullPath(newPath)
                : Path.GetFullPath(Path.Combine(dir, newPath));
            var fingerprint = await hasher.ComputeAsync(absolute, ct).ConfigureAwait(true);
            if (fingerprint is null)
                throw new FileNotFoundException($"资源文件不存在：{absolute}", absolute);

            // 与保存投影共用同一规范化口径：同卷存 relative，跨卷存 absolute。
            var (stored, pathKind) = WorkspaceResourcePaths.Normalize(absolute, dir);
            locators[decision.ResourceId] = (stored, pathKind, fingerprint);
        }

        var resources = new JsonArray();
        var appliedResources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in document.Resources)
        {
            if (node is JsonObject resource
                && resource["id"] is JsonValue idValue
                && idValue.TryGetValue<string>(out var id)
                && locators.TryGetValue(id, out var locator))
            {
                var updated = (JsonObject)resource.DeepClone();
                updated["path"] = locator.Path;
                updated["pathKind"] = locator.PathKind;
                updated["fingerprint"] = locator.Fingerprint;
                resources.Add(updated);
                appliedResources.Add(id);
            }
            else
            {
                resources.Add(node?.DeepClone());
            }
        }

        if (appliedResources.Count != locators.Count)
            throw new InvalidOperationException("资源决策引用了工作文档中不存在的资源");

        var bindings = new JsonArray();
        foreach (var node in document.SessionBindings)
        {
            if (node is JsonObject binding
                && binding["resourceId"] is JsonValue resourceValue
                && resourceValue.TryGetValue<string>(out var resourceId)
                && locators.TryGetValue(resourceId, out var locator))
            {
                var updated = (JsonObject)binding.DeepClone();
                updated["sourceFingerprint"] = locator.Fingerprint;
                bindings.Add(updated);
            }
            else
            {
                bindings.Add(node?.DeepClone());
            }
        }

        return document with { Resources = resources, SessionBindings = bindings };
    }

    /// <summary>
    /// 把用户候选选择写回 sessionBindings[].bundleSourceId（稳定身份字段保持原值）。
    /// 选择只在内存中生效；成功打开后置脏，下一次保存落盘。
    /// </summary>
    private static WorkspaceDocument ApplyBindingChoiceUpdates(
        WorkspaceDocument document, IReadOnlyList<WorkspaceBindingDecision> decisions)
    {
        var chosen = decisions
            .Where(d => !string.IsNullOrWhiteSpace(d.RuntimeSourceId))
            .ToDictionary(d => d.BindingKey, d => d.RuntimeSourceId!, StringComparer.Ordinal);
        if (chosen.Count == 0) return document;

        var bindings = new JsonArray();
        foreach (var node in document.SessionBindings)
        {
            var key = BindingKeyOf(node);
            if (key is not null && chosen.TryGetValue(key, out var bundleSourceId)
                && node is JsonObject obj)
            {
                var updated = (JsonObject)obj.DeepClone();
                updated["bundleSourceId"] = bundleSourceId;
                bindings.Add(updated);
            }
            else
            {
                bindings.Add(node?.DeepClone());
            }
        }

        return document with { SessionBindings = bindings };
    }

    /// <summary>sessionBindings 条目的稳定 key（与 <see cref="WorkspaceSessionBinding.Key"/> 同口径）。</summary>
    private static string? BindingKeyOf(JsonNode? node)
    {
        if (node is not JsonObject obj) return null;
        var domain = obj["sourceDomain"] is JsonValue d && d.TryGetValue<string>(out var ds) ? ds : null;
        var id = obj["persistedSourceId"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        return domain is null || id is null ? null : $"binding:{domain}:{id}";
    }

    /// <summary>
    /// 由 UseAsNew 的 binding key 映射推导 persisted id 重写表。key 形如
    /// <c>binding:{domain}:{persistedId}</c>，persistedId 自身含冒号，因此只跳过
    /// 前两段；old/new 相同的项不进入 remap。同一 oldId 映射到不同 newId 属于
    /// 校验失败（宁可在构造点失败，不在视图状态里静默挑一个）。
    /// </summary>
    private static Dictionary<string, string> BuildPersistedIdRemap(
        IReadOnlyDictionary<string, string> bindingKeyRemap)
    {
        var remap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (oldKey, newKey) in bindingKeyRemap)
        {
            var oldId = PersistedSourceIdOfBindingKey(oldKey);
            var newId = PersistedSourceIdOfBindingKey(newKey);
            if (oldId is null || newId is null
                || string.Equals(oldId, newId, StringComparison.Ordinal))
            {
                continue;
            }

            if (remap.TryGetValue(oldId, out var existing)
                && !string.Equals(existing, newId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"workspace use-as-new remap is ambiguous for persisted source '{oldId}'");
            }

            remap[oldId] = newId;
        }

        return remap;
    }

    /// <summary>从 binding key 取出 persisted id；非 binding key 返回 null。</summary>
    private static string? PersistedSourceIdOfBindingKey(string bindingKey)
    {
        const string prefix = "binding:";
        if (!bindingKey.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var separator = bindingKey.IndexOf(':', prefix.Length);
        return separator < 0 || separator == bindingKey.Length - 1
            ? null
            : bindingKey[(separator + 1)..];
    }

    /// <summary>
    /// 在 Commit 成功后的工作文档里按 binding key 找 binding。文档已通过
    /// WorkspaceResourceDocument.Parse 校验；Parse 对无效输入返回 Errors（不抛），
    /// 因此这里不吞异常，让真正的编程错误暴露。
    /// </summary>
    private static WorkspaceSessionBinding? WorkingBindingByKey(
        WorkspaceDocument document, string bindingKey)
        => WorkspaceResourceDocument.Parse(document).Bindings
            .FirstOrDefault(binding => binding.Key == bindingKey);

    /// <summary>
    /// UseAsNew 迁移后对所有声明 codec 的视图 state（含 hidden）执行一次 remap，
    /// 并把 pinned state 一并改写。调用点必须仍在 RestoreDocument 之前、且已过
    /// 最后一个可取消闸门；codec 异常由调用方转为结构化部分恢复。
    /// </summary>
    private WorkspaceDocument RemapUseAsNewViews(
        WorkspaceDocument document, IReadOnlyDictionary<string, string> persistedIdRemap)
    {
        var views = new List<WorkspaceViewEntry>(document.Views.Count);
        foreach (var view in document.Views)
        {
            views.Add(_codecs.TryGet(view.TypeId, out var codec) && codec is not null
                ? view with
                {
                    State = codec.RemapPersistedSourceIds(view.State, persistedIdRemap),
                }
                : view);
        }

        foreach (var id in _pinnedViewStates.Keys.ToList())
        {
            var typeId = _shell.LiveViews
                .FirstOrDefault(v => v.InstanceId == id)?.TypeId;
            if (typeId is not null
                && _codecs.TryGet(typeId, out var pinnedCodec)
                && pinnedCodec is not null)
            {
                _pinnedViewStates[id] = pinnedCodec.RemapPersistedSourceIds(
                    _pinnedViewStates[id], persistedIdRemap);
            }
        }

        return document with { Views = views };
    }

    /// <summary>teardown 点清空上一工作区的身份上下文（resolver/remap/unresolved）。</summary>
    private void ResetSourceIdentity()
    {
        _sourceResolver = WorkspaceSourceIdentityResolver.Empty;
        _persistedSourceIdRemap.Clear();
        _unresolvedPersistedSourceIds.Clear();
    }

    /// <summary>
    /// 构造本次 codec 调用的身份上下文。Task 1 只接空 resolver；打开/staging
    /// 成功后由后续任务安装真实映射，未安装时行为与 9a 保持一致。
    /// <paramref name="restoreCommitted"/> 为 false 时表示资源 staging 尚未 Commit
    /// （启动 S2 物化），视图 codec 不得启动恢复分析（9e C1）。
    /// </summary>
    private WorkspaceViewStateContext BuildViewStateContext(bool restoreCommitted = true)
        => new(_sourceResolver, _persistedSourceIdRemap, _unresolvedPersistedSourceIds)
        {
            IsRestoreCommitted = restoreCommitted,
        };

    /// <summary>
    /// 生成写盘的视图条目：同时覆盖 live、hidden、恢复失败占位与被用户关闭的视图。
    /// </summary>
    private List<WorkspaceViewEntry> BuildViewEntries(
        WorkspaceDockTree live, IReadOnlyList<WorkspaceLiveView> liveViews)
    {
        var baseViews = _currentDocument?.Views ?? [];
        var baseById = baseViews.ToDictionary(v => v.InstanceId, StringComparer.Ordinal);
        var liveById = liveViews.ToDictionary(v => v.InstanceId, StringComparer.Ordinal);
        var layoutIds = FlattenIds(live);

        var orderedIds = baseViews.Select(v => v.InstanceId)
            .Concat(liveViews.Select(v => v.InstanceId))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // 捕获的停靠树可能包含“尚未物化”的空骨架锚点（默认目录骨架、恢复后未
        // 打开过的视图）。它们没有 live 状态，但确实占着可见位置；若不补条目，
        // 保存出的文档会出现“树里引用、views 里缺失”的悬空引用而无法重载。
        // 这些条目按 layout 可见、state 取原始/空，type 优先 live/原始/实例 id。
        foreach (var id in layoutIds)
        {
            if (!orderedIds.Contains(id, StringComparer.Ordinal))
                orderedIds.Add(id);
        }

        var entries = new List<WorkspaceViewEntry>(orderedIds.Count);
        foreach (var id in orderedIds)
        {
            baseById.TryGetValue(id, out var original);
            liveById.TryGetValue(id, out var liveView);

            // 原 visible、现在既不在 live 也不在布局：显式关闭（Removed）或用户删除 → 丢弃；
            // 只有恢复失败且未被用户关闭的视图必须保留条目（降为 hidden）。
            if (liveView is null && original is { Lifecycle: WorkspaceLifecycle.Visible }
                && !layoutIds.Contains(id))
            {
                if (_shell.IsRemoved(id) || !_failedViewInstances.Contains(id))
                {
                    _failedViewInstances.Remove(id);
                    _pinnedViewStates.Remove(id);
                    continue;
                }
            }

            var typeId = liveView?.TypeId ?? original?.TypeId ?? id;
            var lifecycle = layoutIds.Contains(id)
                ? WorkspaceLifecycle.Visible
                : WorkspaceLifecycle.Hidden;

            JsonNode state;
            // 已标记失败的视图优先保留 pinned/原始 state（codec.Apply 失败时 live 仍在，
            // 但不能用未应用状态的 live 捕获覆盖原始 state）；其余活视图才走 codec。
            var failed = _failedViewInstances.Contains(id);
            if (!failed && liveView is not null
                && _codecs.TryGet(typeId, out var codec) && codec is not null)
            {
                // 原始 state 恒非 null；类型不匹配/条目缺失时归一化为空对象，
                // codec 以它为底合并，未知字段才能保留。
                var originalState = original is not null && original.TypeId == typeId
                    ? original.State
                    : new JsonObject();
                state = codec.Capture(id, originalState, BuildViewStateContext());
            }
            else if (_pinnedViewStates.TryGetValue(id, out var pinned))
            {
                state = pinned.DeepClone();
            }
            else if (original is not null && original.TypeId == typeId)
            {
                state = original.State.DeepClone();
            }
            else
            {
                state = new JsonObject();
            }

            var raw = original is not null && original.TypeId == typeId
                ? original.Raw
                : null;

            entries.Add(new WorkspaceViewEntry(typeId, id, lifecycle, state, raw));
        }

        return entries;
    }

    /// <summary>写盘后用与磁盘一致的写出结果重建内存底座，避免 RawEnvelope 漂移。</summary>
    private static WorkspaceDocument ParseSaved(WorkspaceDocument document, string path)
        => WorkspaceDocumentJson.Parse(WorkspaceDocumentJson.Write(document), path);

    private WorkspaceLayoutPreferences? ReadPreferences() => _shell.CapturePreferences();

    private static WorkspaceDocument NewEmptyDocument() => new(
        1, "", null, [], new WorkspaceDockTree(null, null, [], null), null,
        new JsonArray(), new JsonArray(), null, null, new JsonArray(), new JsonObject(), null, null);

    /// <summary>显式空骨架：默认骨架也构建失败时的最后可用终态（无 root/浮动窗口）。</summary>
    private static WorkspaceDockTree EmptyDockTree() => new(null, null, [], null);

    private static IReadOnlyList<string> FlattenIds(JsonObject? node)
    {
        if (node is null) return [];
        var ids = new List<string>();
        switch (DockNodeJson.Parse(node))
        {
            case DockLeaf leaf:
                ids.Add(leaf.ViewInstanceId);
                break;
            case DockTabs tabs:
                ids.AddRange(tabs.ViewInstanceIds);
                break;
            case DockSplit split:
                ids.AddRange(FlattenIds(DockNodeJson.Write(split.First)));
                ids.AddRange(FlattenIds(DockNodeJson.Write(split.Second)));
                break;
        }

        return ids;
    }

    private static IReadOnlyList<string> FlattenIds(WorkspaceDockTree layout)
    {
        var ids = new List<string>();

        void Walk(JsonObject? node)
        {
            if (node is null) return;
            switch (DockNodeJson.Parse(node))
            {
                case DockLeaf leaf:
                    ids.Add(leaf.ViewInstanceId);
                    break;
                case DockTabs tabs:
                    ids.AddRange(tabs.ViewInstanceIds);
                    break;
                case DockSplit split:
                    Walk(DockNodeJson.Write(split.First));
                    Walk(DockNodeJson.Write(split.Second));
                    break;
            }
        }

        Walk(layout.Root);
        foreach (var window in layout.FloatingWindows)
            Walk(window.Layout);
        return ids;
    }

    private static WorkspaceSaveResult BusySave()
        => new(false, null, "工作区正在执行其它操作，保存被拒绝", []);

    private static WorkspaceResetResult BusyReset()
        => new(false, "工作区正在执行其它操作，重置被拒绝", []);

    private static WorkspaceSaveAsResult BusySaveAs()
        => new(false, null, "工作区正在执行其它操作，保存被拒绝", [], null);
}
