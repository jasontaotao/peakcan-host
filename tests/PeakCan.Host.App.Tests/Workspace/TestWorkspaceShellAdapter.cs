using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// 工作区壳测试替身：记录所有调用，具体行为委托给可替换的委托，
/// 供协调器测试按场景注入捕获/应用/关闭结果。
/// </summary>
internal sealed class TestWorkspaceShellAdapter : IWorkspaceShellAdapter
{
    public List<WorkspaceLiveView> Views { get; } = [];
    public Func<WorkspaceDockTree> Capture { get; set; } = () => EmptyLayout;
    public Func<WorkspaceDockTree, WorkspaceLayoutApplyResult> Apply { get; set; } = _ => new([]);
    public Func<string, bool> Close { get; set; } = _ => true;
    public Func<string, string, bool> Confirm { get; set; } = (_, _) => true;
    public Func<CancellationToken, Task> StopAll { get; set; } = _ => Task.CompletedTask;
    public Action FinalWrites { get; set; } = () => { };
    public Action<string> MaterializeHandler { get; set; } = _ => { };
    public Action<string> ActivateHandler { get; set; } = _ => { };
    public Action? ResetInstancesHandler { get; set; }
    public Action<bool>? BulkTeardownHandler { get; set; }
    public Func<WorkspaceLayoutPreferences?> Preferences { get; set; } = () => null;
    public Action<WorkspaceLayoutPreferences?> ApplyPreferencesHandler { get; set; } = _ => { };
    public Action? ApplyDefaultHandler { get; set; }
    public Func<WorkspaceDockTree, WorkspaceLayoutApplyResult> RebuildHandler { get; set; } = _ => new([]);
    public List<string> RebuildWarnings { get; } = [];
    public List<string> Materialized { get; } = [];
    public List<string> Activated { get; } = [];
    public List<string> RegisteredUnknown { get; } = [];
    public List<(string InstanceId, string TypeId, int Ordinal)> Adopted { get; } = [];
    public HashSet<string> Placed { get; } = new(StringComparer.Ordinal);
    public List<string> Events { get; } = [];
    public List<WorkspaceDockTree> Rebuilt { get; } = [];
    public WorkspaceDockTree? Applied { get; set; }
    public bool BulkTeardown { get; private set; }
    public string? ActiveViewInstanceId { get; set; }

    public IReadOnlyList<WorkspaceLiveView> LiveViews => Views;

    public event Action<string>? ViewMaterialized;
    public event Action<string>? ViewRemoving;

    /// <summary>模拟壳的物化完成事件（生产壳在 Materialize 成功后触发）。</summary>
    public void RaiseViewMaterialized(string id) => ViewMaterialized?.Invoke(id);

    /// <summary>模拟壳在 VM Dispose 之前的移除事件。</summary>
    public void RaiseViewRemoving(string id) => ViewRemoving?.Invoke(id);

    public WorkspaceDockTree CaptureLayout()
    {
        Events.Add("capture");
        return Capture();
    }

    public WorkspaceLayoutApplyResult ApplyLayout(WorkspaceDockTree layout)
    {
        Events.Add("apply");
        return Apply(layout);
    }

    public void ApplyDefaultLayout()
    {
        Events.Add("apply-default");
        ApplyDefaultHandler?.Invoke();
    }

    public bool IsViewPlaced(string id)
    {
        Events.Add("is-placed:" + id);
        return Placed.Contains(id);
    }

    public void ResetInstances()
    {
        ResetInstancesHandler?.Invoke();
        Adopted.Clear();
        Events.Add("reset-instances");
    }

    public void AdoptInstance(string id, string typeId, int ordinal)
    {
        Adopted.Add((id, typeId, ordinal));
        Events.Add("adopt:" + id);
    }

    public void Materialize(string id)
    {
        Materialized.Add(id);
        Events.Add("materialize:" + id);
        MaterializeHandler(id);
        ViewMaterialized?.Invoke(id);
    }

    public void Activate(string id)
    {
        Activated.Add(id);
        Events.Add("activate:" + id);
        ActivateHandler(id);
    }

    public bool CloseView(string id)
    {
        Events.Add("close:" + id);
        // 生产壳在 VM Dispose 之前触发；测试替身保持同一时序。
        ViewRemoving?.Invoke(id);
        return Close(id);
    }

    public void RegisterUnknownView(string id, string typeId) => RegisteredUnknown.Add(id);

    public bool ConfirmSwitch(string title, string message)
    {
        Events.Add("confirm-switch");
        return Confirm(title, message);
    }

    public Task StopAllForSwitchAsync(CancellationToken ct)
    {
        Events.Add("stop-all");
        return StopAll(ct);
    }

    public void RunFinalWrites()
    {
        Events.Add("final-writes");
        FinalWrites();
    }

    public void SetBulkTeardown(bool active)
    {
        BulkTeardownHandler?.Invoke(active);
        BulkTeardown = active;
        Events.Add("bulk:" + active);
    }

    public WorkspaceLayoutPreferences? CapturePreferences() => Preferences();

    public void ApplyPreferences(WorkspaceLayoutPreferences? preferences) => ApplyPreferencesHandler(preferences);

    public HashSet<string> Removed { get; } = new(StringComparer.Ordinal);

    public bool IsRemoved(string instanceId) => Removed.Contains(instanceId);

    public IReadOnlyList<string> RebuildLayoutPreservingAttachments(WorkspaceDockTree layout)
    {
        Rebuilt.Add(layout);
        RebuildHandler(layout);
        return RebuildWarnings;
    }

    public static WorkspaceDockTree EmptyLayout => new(null, null, [], null);
}

/// <summary>
/// 协调器测试夹具：临时目标路径 + 会话 + 壳。供 Task 8/9 共用，
/// 避免各测试文件重复拼装九参构造。
/// </summary>
internal sealed class TestWorkspaceCoordinatorFixture
{
    private TestWorkspaceCoordinatorFixture(
        WorkspaceCoordinator coordinator,
        WorkspaceSession session,
        TestWorkspaceShellAdapter shell,
        string path,
        WorkspaceViewStateCodecRegistry codecs)
    {
        Coordinator = coordinator;
        Session = session;
        Shell = shell;
        Path = path;
        Codecs = codecs;
    }

    public WorkspaceCoordinator Coordinator { get; }
    public WorkspaceSession Session { get; }
    public TestWorkspaceShellAdapter Shell { get; }
    public string Path { get; }
    public WorkspaceViewStateCodecRegistry Codecs { get; }

    /// <summary>
    /// 建临时目录并把会话绑定到其下的目标文件；不创建文件本身，
    /// 以便“目标被目录占用”等失败场景可以直接建同名目录。
    /// </summary>
    public static TestWorkspaceCoordinatorFixture WithWritableTarget()
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = System.IO.Path.Combine(directory.FullName, "ws.pcworkspace.json");
        var session = new WorkspaceSession();
        session.SetWorkspace(path);
        var shell = new TestWorkspaceShellAdapter();
        var codecs = new WorkspaceViewStateCodecRegistry();
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var coordinator = new WorkspaceCoordinator(
            store,
            new ImmediateLoader(store),
            new WorkspaceViewRegistry(),
            codecs,
            session,
            shell,
            new AlwaysSavePrompt(),
            new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance);
        return new TestWorkspaceCoordinatorFixture(coordinator, session, shell, path, codecs);
    }

    /// <summary>
    /// 未命名会话（无标题 / 部分切换之后）：<see cref="WorkspaceSession.CurrentPath"/> 为 null
    /// 且已脏。关闭保存必须先问路径，否则 <c>SaveCore</c> 只会返回 InvalidPath。
    /// <see cref="Path"/> 是「用户之后会选的另存为目标」，此时文件还不存在。
    /// </summary>
    public static TestWorkspaceCoordinatorFixture WithUntitledSession()
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = System.IO.Path.Combine(directory.FullName, "untitled.pcworkspace.json");
        var session = new WorkspaceSession();
        session.BeginPartialSwitch();   // CurrentPath = null, IsDirty = true
        var shell = new TestWorkspaceShellAdapter();
        var codecs = new WorkspaceViewStateCodecRegistry();
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var coordinator = new WorkspaceCoordinator(
            store,
            new ImmediateLoader(store),
            new WorkspaceViewRegistry(),
            codecs,
            session,
            shell,
            new AlwaysSavePrompt(),
            new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance);
        return new TestWorkspaceCoordinatorFixture(coordinator, session, shell, path, codecs);
    }

    /// <summary>trace 视图配一个 Capture 时推进会话代数的 codec：模拟保存期间用户继续编辑。</summary>
    public static TestWorkspaceCoordinatorFixture WithCodecThatMarksDirty()
    {
        var fixture = WithWritableTarget();
        fixture.Codecs.Register("trace", new MarkDirtyOnCaptureCodec(fixture.Session));
        fixture.Shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        fixture.Shell.Capture = () => new WorkspaceDockTree(
            DockNodeJson.Write(new DockLeaf("trace")), "trace", [], null);
        return fixture;
    }

    private sealed class MarkDirtyOnCaptureCodec(WorkspaceSession session) : IWorkspaceViewStateCodec
    {
        public JsonNode Capture(
            string instanceId, JsonNode originalState, WorkspaceViewStateContext context)
        {
            session.MarkDirty();
            return new JsonObject();
        }

        public void Apply(string instanceId, JsonNode state, WorkspaceViewStateContext context)
        {
        }

        public JsonNode RemapPersistedSourceIds(
            JsonNode state, IReadOnlyDictionary<string, string> persistedSourceIdRemap)
            => state.DeepClone();
    }
}

/// <summary>立即在调用线程完成加载的 loader（同步 store.Load 的适配）。</summary>
internal sealed class ImmediateLoader(WorkspaceStore store) : IWorkspaceDocumentLoader
{
    public Task<WorkspaceLoadResult> LoadAsync(string path, CancellationToken ct)
        => Task.FromResult(store.Load(path));
}

/// <summary>由测试控制完成时机的 loader，用于覆盖迟到结果/取消场景。</summary>
internal sealed class GatedLoader(TaskCompletionSource<WorkspaceLoadResult> gate) : IWorkspaceDocumentLoader
{
    public Task<WorkspaceLoadResult> LoadAsync(string path, CancellationToken ct) => gate.Task;
}

/// <summary>按调用顺序返回不同 gate 的 loader，用于覆盖旧 generation 的迟到结果。</summary>
internal sealed class SequencedGatedLoader : IWorkspaceDocumentLoader
{
    private readonly TaskCompletionSource<WorkspaceLoadResult>[] _gates;
    private int _index;

    public SequencedGatedLoader(params TaskCompletionSource<WorkspaceLoadResult>[] gates)
        => _gates = gates;

    public Task<WorkspaceLoadResult> LoadAsync(string path, CancellationToken ct)
    {
        var index = Math.Min(Interlocked.Increment(ref _index) - 1, _gates.Length - 1);
        return _gates[index].Task;
    }
}

/// <summary>关闭询问永远选择保存。</summary>
internal sealed class AlwaysSavePrompt : IWorkspaceClosePrompt
{
    public WorkspaceCloseChoice Ask(string title, string message, Window? owner)
        => WorkspaceCloseChoice.Save;
}

/// <summary>记录 MRU 写入顺序。</summary>
internal sealed class RecordingRecent : IWorkspaceRecentSink
{
    public List<string> Paths { get; } = [];

    public void Add(string path) => Paths.Add(path);
}

/// <summary>Task 8/9 共用的工作区文档夹具。</summary>
internal static class WorkspaceTestData
{
    /// <summary>单视图 trace、根叶子、state {"zoom":7}、空保留区。</summary>
    public static WorkspaceDocument ValidDocument()
    {
        var state = JsonNode.Parse("""{"zoom":7}""")!;
        return new WorkspaceDocument(
            1, "valid", null,
            [new WorkspaceViewEntry("trace", "trace", WorkspaceLifecycle.Visible, state, null)],
            new WorkspaceDockTree(DockNodeJson.Write(new DockLeaf("trace")), "trace", [], null),
            null,
            new JsonArray(), new JsonArray(), null, null, new JsonArray(), new JsonObject(), null, null);
    }

    /// <summary>把 <see cref="ValidDocument"/> 写到临时目录并返回路径。</summary>
    public static string WriteValidWorkspaceFile() => WriteDocument(ValidDocument());

    /// <summary>同 ValidDocument，但 trace 的 state 用传入 JSON；另含 traceviewer 与单视图浮动组。</summary>
    public static WorkspaceDocument DocumentWithState(string stateJson)
    {
        var state = JsonNode.Parse(stateJson)!;
        return new WorkspaceDocument(
            1, "state", null,
            [
                new WorkspaceViewEntry("trace", "trace", WorkspaceLifecycle.Visible, state, null),
                new WorkspaceViewEntry("traceviewer", "traceviewer", WorkspaceLifecycle.Visible, new JsonObject(), null),
            ],
            new WorkspaceDockTree(
                DockNodeJson.Write(new DockLeaf("trace")),
                "trace",
                [
                    new WorkspaceFloatingWindow(
                        100, 100, 320, 200,
                        DockNodeJson.Write(new DockLeaf("traceviewer")), null),
                ],
                null),
            null,
            new JsonArray(), new JsonArray(), null, null, new JsonArray(), new JsonObject(), null, null);
    }

    /// <summary>用 WorkspaceStore 写临时文件并断言成功，返回路径。</summary>
    public static string WriteDocument(WorkspaceDocument document)
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = System.IO.Path.Combine(directory.FullName, "ws.pcworkspace.json");
        var result = new WorkspaceStore(new WorkspaceFileStore()).Save(document, path);
        result.Ok.Should().BeTrue(result.Message);
        return path;
    }

    /// <summary>协调器首次保存时的空文档（空 views/dockTree/保留区）。</summary>
    public static WorkspaceDocument NewEmptyDocument() => new(
        1, "", null, [], new WorkspaceDockTree(null, null, [], null), null,
        new JsonArray(), new JsonArray(), null, null, new JsonArray(), new JsonObject(), null, null);
}

/// <summary>
/// 9c 打开/启动资源恢复测试共用的文档夹具。
/// persistedSourceId 必须是 <c>src:</c> + 小写 UUID（WorkspaceFingerprint 口径），
/// 不能使用 "src:a" 这类简写。
/// </summary>
internal static class WorkspaceStartupDocuments
{
    public const string PersistedSourceId = "src:11111111-1111-1111-1111-111111111111";

    /// <summary>一个 visible traceviewer + raw asc 资源 + TraceViewer binding。</summary>
    public static WorkspaceDocument OneRawBinding() => new(
        1, "ws", null,
        [new WorkspaceViewEntry("traceviewer", "traceviewer",
            WorkspaceLifecycle.Visible, new JsonObject(), null)],
        new WorkspaceDockTree(
            DockNodeJson.Write(new DockLeaf("traceviewer")), "traceviewer", [], null), null,
        [JsonNode.Parse(
            """{"id":"r1","kind":"asc","path":"a.asc","pathKind":"relative"}""")!.AsObject()],
        [JsonNode.Parse(
            $$"""{"resourceId":"r1","viewInstance":"traceviewer","sourceDomain":"TraceViewer","persistedSourceId":"{{PersistedSourceId}}"}""")!.AsObject()],
        null, null, new JsonArray(), new JsonObject(), null, null);
}
