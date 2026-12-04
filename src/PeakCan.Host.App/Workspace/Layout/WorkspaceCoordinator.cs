using System.Text.Json.Nodes;
using System.Windows;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;

namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>协调器当前所处的操作阶段（spec §4.2）。保存只在 Idle/Closing 下进行。</summary>
public enum WorkspaceOperation
{ Idle, Preparing, TearingDown, Restoring, Saving, Closing }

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
/// </summary>
public sealed class WorkspaceOperationToken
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

/// <summary>
/// 停靠壳适配器：协调器通过它捕获/应用布局并操作视图实例。
/// 第三方停靠库只能出现在实现里；真实实现由 Task 14/15 接线，
/// 测试用 TestWorkspaceShellAdapter。
/// </summary>
public interface IWorkspaceShellAdapter
{
    /// <summary>当前已实例化的视图（含 hidden/failed 占位）。</summary>
    IReadOnlyList<WorkspaceLiveView> LiveViews { get; }

    /// <summary>当前活动视图实例；无活动内容时为 null。</summary>
    string? ActiveViewInstanceId { get; }

    /// <summary>捕获真实停靠树（保存前调用，不能返回旧快照）。</summary>
    WorkspaceDockTree CaptureLayout();

    /// <summary>重建停靠树骨架；失败的浮动窗口由返回值上报。</summary>
    WorkspaceLayoutApplyResult ApplyLayout(WorkspaceDockTree layout);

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

    /// <summary>视图是否已被用户显式关闭（区别于“恢复失败”）。</summary>
    bool IsRemoved(string instanceId);
}

/// <summary>
/// 工作区协调器（spec §4.2/§6.3）。Task 8 只实现保存管线：
/// 捕获 live 布局与视图状态 → codec → 合并底座 → 写盘 → 按 captureRevision 清脏。
/// Open/New/关闭流程由 Task 9-11 在同一类上扩展，方法体不在本任务实现。
/// </summary>
public sealed class WorkspaceCoordinator
{
    private readonly WorkspaceStore _store;
    private readonly WorkspaceViewStateCodecRegistry _codecs;
    private readonly WorkspaceSession _session;
    private readonly IWorkspaceShellAdapter _shell;
    private readonly IWorkspaceRecentSink _recent;
    private readonly ILogger<WorkspaceCoordinator> _logger;
    private WorkspaceDocument? _currentDocument;

    // Task 9-11 的打开/关闭流程会读取 loader/registry/closePrompt 与操作代数；
    // Task 8 只建立骨架，尚无读取方。保留声明避免后续任务改变初始化语义，
    // 此处局部抑制“未使用字段”告警（CS0414 已赋值未读取 / CS0169 从未使用）。
#pragma warning disable CS0169, CS0414
    private readonly IWorkspaceDocumentLoader _loader;
    private readonly WorkspaceViewRegistry _registry;
    private readonly IWorkspaceClosePrompt _closePrompt;
    private WorkspaceOperationToken? _activeToken;
    private int _generation;
    private bool _partialRestore;
#pragma warning restore CS0169, CS0414

    private readonly Dictionary<string, JsonNode> _pinnedViewStates = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failedViewInstances = new(StringComparer.Ordinal);

    public WorkspaceCoordinator(
        WorkspaceStore store,
        IWorkspaceDocumentLoader loader,
        WorkspaceViewRegistry registry,
        WorkspaceViewStateCodecRegistry codecs,
        WorkspaceSession session,
        IWorkspaceShellAdapter shell,
        IWorkspaceClosePrompt closePrompt,
        IWorkspaceRecentSink recent,
        ILogger<WorkspaceCoordinator> logger)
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
    }

    public WorkspaceOperation State { get; private set; } = WorkspaceOperation.Idle;

    public WorkspaceSession Session => _session;

    public WorkspaceDocument? CurrentDocument => _currentDocument;

    internal IWorkspaceRecentSink Recent => _recent;

    /// <summary>
    /// 保存到当前路径。失败一律返回结构化结果并保持 dirty/身份不变；
    /// 只有写盘与内存底座重建都成功后才按捕获代数清脏。
    /// </summary>
    public WorkspaceSaveResult SaveCore(WorkspaceOperationToken? closingToken = null)
    {
        if (State is not (WorkspaceOperation.Idle or WorkspaceOperation.Closing))
            return BusySave();
        if (closingToken?.IsCancelled == true)
            return new WorkspaceSaveResult(false, null, "cancelled", []);

        var previous = State;
        State = WorkspaceOperation.Saving;
        try
        {
            var captureRevision = _session.Revision;
            var warnings = new List<string>();
            var document = BuildDocument(
                warnings, out var liveViews, out var captureError, out var captureMessage);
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
            _currentDocument = parsed;
            _partialRestore = false;
            // 已经有 live 条目且声明了 codec 的失败视图视为已解决；未知占位继续 pin。
            _failedViewInstances.RemoveWhere(id =>
                liveViews.Any(v => v.InstanceId == id && _codecs.TryGet(v.TypeId, out _)));
            return new WorkspaceSaveResult(true, null, null, warnings);
        }
        finally
        {
            State = previous;
        }
    }

    /// <summary>
    /// 另存为。只有写盘成功后才接管新路径与 MRU；任何失败都保持旧身份与脏标记。
    /// </summary>
    public WorkspaceSaveAsResult SaveAsCore(
        string newPath, WorkspaceOperationToken? closingToken = null)
    {
        if (State is not (WorkspaceOperation.Idle or WorkspaceOperation.Closing))
            return BusySaveAs();
        if (closingToken?.IsCancelled == true)
            return new WorkspaceSaveAsResult(false, null, "cancelled", [], null);

        var previous = State;
        State = WorkspaceOperation.Saving;
        try
        {
            var warnings = new List<string>();
            var document = BuildDocument(
                warnings, out var liveViews, out var captureError, out var captureMessage);
            if (document is null)
                return new WorkspaceSaveAsResult(false, captureError, captureMessage, warnings, null);

            if (closingToken?.IsCancelled == true)
                return new WorkspaceSaveAsResult(false, null, "cancelled", warnings, null);

            var saved = _store.SaveAs(document, _session.CurrentPath ?? newPath, newPath);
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
            _recent.Add(newPath);
            _currentDocument = parsed;
            _partialRestore = false;
            _failedViewInstances.RemoveWhere(id =>
                liveViews.Any(v => v.InstanceId == id && _codecs.TryGet(v.TypeId, out _)));
            return new WorkspaceSaveAsResult(true, null, null, warnings, saved.Document);
        }
        finally
        {
            State = previous;
        }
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
    /// 布局变化入口。恢复期间的布局事件不得把刚打开的工作区误标为未保存。
    /// </summary>
    public void MarkLayoutDirty()
    {
        if (State is WorkspaceOperation.Preparing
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
        error = null;
        message = null;
        return document;
    }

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

            var typeId = liveView?.TypeId ?? original!.TypeId;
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
                state = codec.Capture(id);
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

    private static WorkspaceSaveAsResult BusySaveAs()
        => new(false, null, "工作区正在执行其它操作，保存被拒绝", [], null);
}
