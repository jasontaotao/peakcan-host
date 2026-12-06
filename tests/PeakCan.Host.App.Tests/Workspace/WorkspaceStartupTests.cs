using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.Core.Analysis.Uds;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Uds.Database;
using Xunit;
using static PeakCan.Host.App.Tests.Workspace.WorkspaceTestData;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceStartupTests
{
    private static WorkspaceDocument Doc(JsonArray? resources = null, JsonArray? bindings = null)
        => new(1, "ws", null,
            [new WorkspaceViewEntry("trace", "trace", WorkspaceLifecycle.Visible,
                new JsonObject(), null)],
            new WorkspaceDockTree(null, null, [], null), null,
            resources ?? new JsonArray(), bindings ?? new JsonArray(),
            null, null, new JsonArray(), new JsonObject(), null, null);

    private static UdsLogAnalysisViewModel NewUdsVm(IUdsOfflineTraceLoader loader)
        => new(
            loader,
            new UdsOfflineAnalyzer(),
            AppShellViewModelTests.NewAiConversationVm(),
            Substitute.For<IFileDialogService>(),
            Substitute.For<IUdsExportPrompt>(),
            new DidDatabase(userJsonPath: null),
            new RoutineDatabase(userJsonPath: null),
            new OdxImportViewModel(Substitute.For<IOdxImportService>()));

    private sealed class StartupUdsCountingLoader : IUdsOfflineTraceLoader
    {
        private static readonly ReplayFrame[] Frames =
        [
            new(0, 0x7E0, 0x02, [0x10, 0x01], FrameFlags.None,
                IsExtended: false, Channel: 1, IsTransmit: null),
            new(0, 0x7E8, 0x06, [0x50, 0x01, 0x00, 0x32, 0x01, 0xF4], FrameFlags.None,
                IsExtended: false, Channel: 1, IsTransmit: null),
        ];

        public int Calls { get; private set; }

        public Task<UdsOfflineTraceLoadResult> LoadAsync(
            string path, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new UdsOfflineTraceLoadResult(
                Frames, "ASC", UdsOfflineFixtures.FingerprintA));
        }
    }

    private static WorkspaceCoordinator NewCoordinator(
        out TestWorkspaceShellAdapter shell, out WorkspaceSession session, out WorkspaceRestoreGate gate)
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var store = new WorkspaceStore(new WorkspaceFileStore());
        shell = new TestWorkspaceShellAdapter();
        session = new WorkspaceSession();
        gate = new WorkspaceRestoreGate();
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), session, shell,
            new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance,
            recoveryHost: Substitute.For<IWorkspaceRecoveryHost>(),
            choicePrompt: Substitute.For<IWorkspaceResourceChoicePrompt>(),
            contentHasher: Substitute.For<IWorkspaceContentHasher>());
        return coordinator.WithRestoreGateForTest(gate);
    }

    [Fact]
    public void Startup_ParseFailure_DoesNotCloseLatch_AndDoesNotApplyDocument()
    {
        var coordinator = NewCoordinator(out var shell, out var session, out var gate);
        var bad = Doc(
            resources: new JsonArray(JsonNode.Parse(
                """{"id":"r1","kind":"dbc","path":"a.dbc","fingerprint":"md5:bad"}""")),
            bindings: new JsonArray());

        var resolution = coordinator.BeginStartup(bad, @"C:\ws\ws.pcworkspace.json");

        resolution.Outcome.Should().Be(WorkspaceStartupOutcome.Failed);
        coordinator.StartupOutcome.Should().Be(WorkspaceStartupOutcome.Failed);
        gate.IsClosed.Should().BeFalse("解析失败必须保持 NormalStartup");
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
        shell.Adopted.Should().BeEmpty("坏文档不得进入骨架恢复");
        session.CurrentPath.Should().BeNull();
    }

    [Fact]
    public void Startup_ValidResources_ClosesLatch_AndWaitsForAsyncCompletion()
    {
        var coordinator = NewCoordinator(out var shell, out _, out var gate);
        var doc = Doc(
            resources: new JsonArray(JsonNode.Parse("""{"id":"r1","kind":"asc","path":"a.asc"}""")),
            bindings: new JsonArray(JsonNode.Parse(
                """{"resourceId":"r1","viewInstance":"trace","sourceDomain":"TraceViewer","persistedSourceId":"src:11111111-1111-1111-1111-111111111111"}""")));

        var resolution = coordinator.BeginStartup(doc, @"C:\ws\ws.pcworkspace.json");

        resolution.Outcome.Should().Be(WorkspaceStartupOutcome.Applied);
        resolution.NeedsAsyncCompletion.Should().BeTrue();
        coordinator.StartupPendingForTest.Pending.Should().BeTrue("S3–S6 尚未完成");
        gate.IsClosed.Should().BeTrue("S1 解析成功即关门");
        coordinator.State.Should().Be(WorkspaceOperation.Restoring);
        shell.Adopted.Should().Contain(("trace", "trace", 1));
    }

    [Fact]
    public void Startup_NoResources_FinalizesSynchronously_AndCommitsPath()
    {
        var coordinator = NewCoordinator(out var shell, out var session, out var gate);
        string? committed = null;
        coordinator.WorkspacePathCommitted += p => committed = p;
        var doc = Doc();

        var resolution = coordinator.BeginStartup(doc, @"C:\ws\ws.pcworkspace.json");

        resolution.Outcome.Should().Be(WorkspaceStartupOutcome.Applied);
        resolution.NeedsAsyncCompletion.Should().BeFalse("9a 文档 S2 后直接 S6-C");
        gate.IsClosed.Should().BeTrue();
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
        session.CurrentPath.Should().Be(@"C:\ws\ws.pcworkspace.json");
        committed.Should().Be(@"C:\ws\ws.pcworkspace.json");
        session.IsDirty.Should().BeFalse();
    }

    [Fact]
    public async Task No_Resource_Document_Applies_Uds_Config_And_Analyzes()
    {
        // 无 resources/bindings 的文档没有 Commit 可等：S2 必须直接应用视图配置并在
        // 提交前（其实没有提交）发起分析，否则启动关闭保存会丢掉配置。
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var file = Path.Combine(dir.FullName, "offline.asc");
        await File.WriteAllTextAsync(file, "header");
        var state = new JsonObject
        {
            ["udsOffline"] = new JsonObject
            {
                ["filePath"] = file,
                ["sourceFingerprint"] = UdsOfflineFixtures.FingerprintA,
                ["channel"] = 1L,
                ["requestId"] = 0x7E0L,
                ["responseId"] = 0x7E8L,
                ["isExtended"] = false,
            },
        };
        var doc = new WorkspaceDocument(
            1, "uds", null,
            [new WorkspaceViewEntry(
                "uds.logAnalysis", "uds.logAnalysis", WorkspaceLifecycle.Visible, state, null)],
            new WorkspaceDockTree(
                DockNodeJson.Write(new DockLeaf("uds.logAnalysis")),
                "uds.logAnalysis", [], null),
            null, new JsonArray(), new JsonArray(), null, null,
            new JsonArray(), new JsonObject(), null, null);
        var loader = new StartupUdsCountingLoader();
        var vm = NewUdsVm(loader);
        var codecs = new WorkspaceViewStateCodecRegistry();
        codecs.Register(
            "uds.logAnalysis",
            new UdsLogAnalysisWorkspaceCodec(
                () => vm, NullLogger<UdsLogAnalysisWorkspaceCodec>.Instance));
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(), codecs,
            new WorkspaceSession(), new TestWorkspaceShellAdapter(),
            new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance);

        var resolution = coordinator.BeginStartup(doc, path);

        resolution.NeedsAsyncCompletion.Should().BeFalse("无资源文档 S2 即终态");
        vm.PendingRestoreAnalysis.Should().NotBeNull(
            "没有 Commit 可等，S2 必须直接应用并分析");
        await vm.PendingRestoreAnalysis!;
        loader.Calls.Should().Be(1);
        vm.Report.Should().NotBeNull();
    }

    [Fact]
    public async Task Startup_After_Partial_Open_Resets_PartialRestore_Before_Sync_Finalize()
    {
        var coordinator = NewCoordinator(out var shell, out var session, out _);
        var dir = Directory.CreateTempSubdirectory();
        var sourcePath = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var store = new WorkspaceStore(new WorkspaceFileStore());
        store.Save(ValidDocument(), sourcePath).Ok.Should().BeTrue();

        // 先制造一次部分打开：物化失败 → _partialRestore=true、会话 untitled dirty。
        shell.MaterializeHandler = _ => throw new InvalidOperationException("factory boom");
        var opened = await coordinator.OpenAsync(sourcePath, null);
        opened.Ok.Should().BeFalse("物化失败必须按部分恢复返回");
        coordinator.IsPartialRestore.Should().BeTrue();

        // 启动 teardown 必须复位 _partialRestore，否则 9a 文档会被误判 Partial，
        // 不提交路径/事件。
        shell.MaterializeHandler = _ => { };
        var resolution = coordinator.BeginStartup(Doc(), @"C:\ws\ws.pcworkspace.json");

        resolution.Outcome.Should().Be(WorkspaceStartupOutcome.Applied);
        resolution.NeedsAsyncCompletion.Should().BeFalse();
        coordinator.IsPartialRestore.Should().BeFalse("teardown 必须显式复位部分恢复标记");
        session.CurrentPath.Should().Be(@"C:\ws\ws.pcworkspace.json");
        session.IsDirty.Should().BeFalse();
    }

    // ---------- Task 15：hidden 延迟物化与 Remove→Create 生命周期 ----------

    [Fact]
    public void Hidden_UserReopen_AppliesViewportState_Through_ShellEvent()
    {
        var (coordinator, shell, codec) = NewCoordinatorWithRecordingCodec();
        var document = DocumentWithHiddenViewer("""{"saved":1}""");
        coordinator.SetCurrentDocumentForTest(document, @"C:\ws\ws.pcworkspace.json");

        shell.RaiseViewMaterialized("traceviewer");

        codec.AppliedStates.Should().ContainSingle()
            .Which["saved"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public void Remove_Recreate_Captures_Before_Dispose_And_Reapplies_Last_State()
    {
        var (coordinator, shell, codec) = NewCoordinatorWithRecordingCodec();
        var document = DocumentWithVisibleViewer("""{"saved":2}""");
        coordinator.SetCurrentDocumentForTest(document, @"C:\ws\ws.pcworkspace.json");
        shell.Views.Add(new WorkspaceLiveView("traceviewer", "traceviewer", ViewInstanceState.Visible));
        codec.CaptureResult = JsonNode.Parse("""{"last":3}""")!;
        shell.Close = id =>
        {
            shell.Views.RemoveAll(v => string.Equals(v.InstanceId, id, StringComparison.Ordinal));
            return true;
        };

        shell.CloseView("traceviewer"); // 适配器在关闭前触发 ViewRemoving
        codec.CaptureCount.Should().Be(1, "关闭必须先捕获，再允许 VM 释放");
        shell.RaiseViewMaterialized("traceviewer");

        codec.AppliedStates.Should().ContainSingle()
            .Which["last"]!.GetValue<int>().Should().Be(3);
    }

    [Fact]
    public void Startup_HiddenViewer_Is_NotMaterialized_Until_UserOpens()
    {
        // 启动不物化 hidden；用户从菜单打开时由壳的 ViewMaterialized 事件重放当前文档 state。
        var (coordinator, shell, codec) = NewCoordinatorWithRecordingCodec();
        var document = DocumentWithHiddenViewer("""{"hidden":1}""");

        coordinator.BeginStartup(document, @"C:\ws\ws.pcworkspace.json");

        shell.Materialized.Should().NotContain("traceviewer");
        codec.AppliedStates.Should().BeEmpty("启动期不得强制物化 hidden 视图");

        shell.RaiseViewMaterialized("traceviewer");

        codec.AppliedStates.Should().ContainSingle()
            .Which["hidden"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public void Remove_CaptureFailure_ReappliesOriginalDocumentState()
    {
        // Capture 失败不得静默丢状态：警告 + 回落原 state，重开仍能重放。
        var (coordinator, shell, codec) = NewCoordinatorWithRecordingCodec();
        var document = DocumentWithVisibleViewer("""{"saved":2}""");
        coordinator.SetCurrentDocumentForTest(document, @"C:\ws\ws.pcworkspace.json");
        codec.FailOnCapture = true;
        shell.Close = id =>
        {
            shell.Views.RemoveAll(v => string.Equals(v.InstanceId, id, StringComparison.Ordinal));
            return true;
        };

        shell.CloseView("traceviewer");
        shell.RaiseViewMaterialized("traceviewer");

        codec.AppliedStates.Should().ContainSingle()
            .Which["saved"]!.GetValue<int>().Should().Be(2);
    }

    [Fact]
    public void Repeated_Materialize_Event_Does_Not_Reuse_RemovedState_Cache()
    {
        // Remove 缓存是一次性的：成功应用后再次收到事件必须回落到文档 state，
        // 防止误发事件用旧缓存覆盖实时视口。
        var (coordinator, shell, codec) = NewCoordinatorWithRecordingCodec();
        var document = DocumentWithVisibleViewer("""{"saved":2}""");
        coordinator.SetCurrentDocumentForTest(document, @"C:\ws\ws.pcworkspace.json");
        codec.CaptureResult = JsonNode.Parse("""{"last":3}""")!;

        shell.CloseView("traceviewer"); // 缓存 {"last":3}
        shell.RaiseViewMaterialized("traceviewer");
        shell.RaiseViewMaterialized("traceviewer");

        codec.AppliedStates.Should().HaveCount(2);
        codec.AppliedStates[0]["last"]!.GetValue<int>().Should().Be(3);
        codec.AppliedStates[1]["saved"]!.GetValue<int>().Should().Be(
            2, "缓存已消费；后续事件必须使用当前文档 state");
    }

    /// <summary>Task 15 夹具：注册 traceviewer recording codec 的协调器。</summary>
    private static (WorkspaceCoordinator Coordinator, TestWorkspaceShellAdapter Shell,
        StartupRecordingCodec Codec) NewCoordinatorWithRecordingCodec()
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "ws.pcworkspace.json");
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var shell = new TestWorkspaceShellAdapter();
        var session = new WorkspaceSession();
        var codec = new StartupRecordingCodec();
        var codecs = new WorkspaceViewStateCodecRegistry();
        codecs.Register("traceviewer", codec);
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(), codecs,
            session, shell, new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance);
        return (coordinator, shell, codec);
    }

    private static WorkspaceDocument DocumentWithHiddenViewer(string stateJson)
        => DocumentWithViewer(WorkspaceLifecycle.Hidden, stateJson);

    private static WorkspaceDocument DocumentWithVisibleViewer(string stateJson)
        => DocumentWithViewer(WorkspaceLifecycle.Visible, stateJson);

    private static WorkspaceDocument DocumentWithViewer(
        string lifecycle, string stateJson) => new(
        1, "ws", null,
        [new WorkspaceViewEntry("traceviewer", "traceviewer", lifecycle,
            JsonNode.Parse(stateJson)!, null)],
        new WorkspaceDockTree(null, null, [], null), null,
        new JsonArray(), new JsonArray(), null, null, new JsonArray(), new JsonObject(), null, null);

    // ---------- Task 7：S3–S6 资源管线与共用 Finalize ----------

    private const string BindingKey =
        "binding:TraceViewer:" + WorkspaceStartupDocuments.PersistedSourceId;

    /// <summary>
    /// 启动续体夹具：真实文件（资源指纹与候选一致）、recording codec 与假恢复宿主。
    /// 资源选择提示默认按取消处理，避免测试触碰真实对话框或依赖 substitute 的 null 返回值。
    /// </summary>
    private sealed record StartupFixture(
        WorkspaceCoordinator Coordinator,
        IWorkspaceRecoveryHost Host,
        IWorkspaceResourceChoicePrompt Prompt,
        TestWorkspaceShellAdapter Shell,
        WorkspaceSession Session,
        WorkspaceRestoreGate Gate,
        StartupRecordingCodec Codec);

    private static StartupFixture NewStartupFixture(
        IWorkspaceResourceChoicePrompt? choicePrompt = null)
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "ws.pcworkspace.json");
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var shell = new TestWorkspaceShellAdapter();
        var session = new WorkspaceSession();
        var gate = new WorkspaceRestoreGate();
        var codec = new StartupRecordingCodec();
        var codecs = new WorkspaceViewStateCodecRegistry();
        codecs.Register("traceviewer", codec);
        var host = Substitute.For<IWorkspaceRecoveryHost>();
        var defaultPrompt = Substitute.For<IWorkspaceResourceChoicePrompt>();
        defaultPrompt.Ask(Arg.Any<WorkspaceRestorePlan>(), Arg.Any<Window?>())
            .Returns(WorkspaceResourceChoiceResult.Cancel());
        var prompt = choicePrompt ?? defaultPrompt;
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(), codecs,
            session, shell, new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance, host, prompt,
            new Sha256WorkspaceContentHasher());
        return new StartupFixture(
            coordinator.WithRestoreGateForTest(gate), host, prompt, shell, session, gate, codec);
    }

    [Fact]
    public async Task Startup_RawWorkspace_RestoresSources_AndViewports()
    {
        var fixture = NewStartupFixture();
        var (doc, path, fingerprint) = WriteStartupDocumentWithSource();
        SetupHost(fixture.Host, BindingKey, fingerprint, restored: true);
        string? committed = null;
        fixture.Coordinator.WorkspacePathCommitted += p => committed = p;

        var resolution = fixture.Coordinator.BeginStartup(doc, path);
        resolution.NeedsAsyncCompletion.Should().BeTrue();

        var completion = await fixture.Coordinator.CompleteStartupRestoreAsync(null);

        completion.Complete.Should().BeTrue(completion.Message);
        fixture.Host.Received(1).Commit(Arg.Any<WorkspaceStagedSession>());
        fixture.Codec.AppliedContexts.Should().HaveCountGreaterThanOrEqualTo(
            2, "S2 骨架登记 + Commit 后重放各应用一次");
        fixture.Codec.AppliedContexts[^1].Sources.ToRuntimeSourceId(
                WorkspaceSourceDomain.TraceViewer, "traceviewer",
                WorkspaceStartupDocuments.PersistedSourceId)
            .Should().Be("runtime-a", "S5 重放必须携带已安装的打开侧身份");
        fixture.Session.CurrentPath.Should().Be(path);
        fixture.Session.IsDirty.Should().BeFalse();
        fixture.Gate.IsClosed.Should().BeTrue();
        committed.Should().Be(path);
        fixture.Coordinator.State.Should().Be(WorkspaceOperation.Idle);
        fixture.Coordinator.StartupPendingForTest.Pending.Should().BeFalse();
    }

    [Fact]
    public async Task Startup_NonStaging_Resource_Does_Not_Force_Partial()
    {
        // Ruling P44（Finding 2）：DBC 等非 staging 资源由各自子域消费，不得计入
        // 启动 Complete 的资源判据；同一文档在 Open 下是 Ok，启动也必须一样。
        var fixture = NewStartupFixture();
        var (doc, path, fingerprint) = WriteStartupDocumentWithSource();
        // DBC 文件必须真实存在且指纹匹配，否则 Planner 会要求用户决策，
        // 这会把用例变成“取消决策 → Partial”，掩盖资源计数公式的差异。
        var dbcPath = Path.Combine(Path.GetDirectoryName(path)!, "a.dbc");
        File.WriteAllText(dbcPath, "dbc payload");
        var dbcFingerprint = await new Sha256WorkspaceContentHasher().ComputeAsync(dbcPath);
        dbcFingerprint.Should().NotBeNull();
        var resources = new JsonArray();
        foreach (var node in doc.Resources)
            resources.Add(node?.DeepClone());
        resources.Add(JsonNode.Parse($$"""
            {"id":"r-dbc","kind":"dbc","path":"a.dbc","pathKind":"relative",
             "fingerprint":"{{dbcFingerprint}}"}
            """)!.AsObject());
        var withDbc = doc with { Resources = resources };
        new WorkspaceStore(new WorkspaceFileStore()).Save(withDbc, path).Ok.Should().BeTrue();
        SetupHost(fixture.Host, BindingKey, fingerprint, restored: true);

        var resolution = fixture.Coordinator.BeginStartup(withDbc, path);
        resolution.NeedsAsyncCompletion.Should().BeTrue();

        var completion = await fixture.Coordinator.CompleteStartupRestoreAsync(null);

        completion.Complete.Should().BeTrue(
            "DBC 资源不参与 staging，不能把恢复成功的工作区判成 Partial");
        fixture.Session.CurrentPath.Should().Be(path);
        fixture.Session.IsDirty.Should().BeFalse();
        fixture.Coordinator.IsPartialRestore.Should().BeFalse();
    }

    [Fact]
    public async Task Startup_Partial_IsUntitledDirty_AndKeepsOriginal()
    {
        var fixture = NewStartupFixture();
        var (doc, path, fingerprint) = WriteStartupDocumentWithSource();
        SetupHost(fixture.Host, BindingKey, fingerprint, restored: false);

        var resolution = fixture.Coordinator.BeginStartup(doc, path);
        resolution.NeedsAsyncCompletion.Should().BeTrue();
        var completion = await fixture.Coordinator.CompleteStartupRestoreAsync(null);

        completion.Complete.Should().BeFalse();
        completion.Message.Should().Be("用户取消资源选择");
        fixture.Session.CurrentPath.Should().BeNull("Partial 必须进入 untitled");
        fixture.Session.IsDirty.Should().BeTrue();
        fixture.Coordinator.IsPartialRestore.Should().BeTrue();
        fixture.Coordinator.CurrentDocument!.SessionBindings.Count.Should().Be(
            1, "未恢复 binding 必须按 original 保留");
        fixture.Coordinator.State.Should().Be(WorkspaceOperation.Idle);
        fixture.Coordinator.StartupPendingForTest.Pending.Should().BeFalse();
    }

    [Fact]
    public async Task Startup_CommitFailure_DoesNotExposeRuntimeIds_AndStaysPartial()
    {
        var fixture = NewStartupFixture();
        var (doc, path, fingerprint) = WriteStartupDocumentWithSource();
        SetupHost(fixture.Host, BindingKey, fingerprint, restored: true);
        fixture.Host.When(h => h.Commit(Arg.Any<WorkspaceStagedSession>()))
            .Do(_ => throw new InvalidOperationException("swap failed"));

        fixture.Coordinator.BeginStartup(doc, path);
        var completion = await fixture.Coordinator.CompleteStartupRestoreAsync(null);

        completion.Complete.Should().BeFalse();
        fixture.Coordinator.IsPartialRestore.Should().BeTrue();
        fixture.Codec.AppliedContexts.Should().ContainSingle(
            "S2 骨架已应用一次；Commit 失败不得重放");
        fixture.Session.IsDirty.Should().BeTrue();
        fixture.Session.CurrentPath.Should().BeNull();
        fixture.Coordinator.State.Should().Be(WorkspaceOperation.Idle);
    }

    [Fact]
    public async Task Startup_UseAsNew_RemapsViewStateAndResolverIdentity()
    {
        var fixture = NewStartupFixture();
        var oldId = WorkspaceStartupDocuments.PersistedSourceId;
        var (doc, path, fingerprint) = WriteStartupDocumentWithSource(
            new JsonObject { ["sourceId"] = oldId });
        // 空候选让 planner 需要决策；UseAsNew 只改稳定身份，不依赖 locator。
        SetupHost(fixture.Host, BindingKey, fingerprint, restored: false);
        fixture.Host.StageAsync(
                Arg.Any<WorkspaceRecoveryInspection>(), Arg.Any<WorkspaceRestorePlan>(),
                Arg.Any<WorkspaceDecisionSet>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(BuildStaged(
                fingerprint, restored: call.Arg<WorkspaceDecisionSet>().Resources.Count > 0)));
        fixture.Prompt.Ask(Arg.Any<WorkspaceRestorePlan>(), Arg.Any<Window?>())
            .Returns(new WorkspaceResourceChoiceResult(
                [new WorkspaceResourceDecision("r1", WorkspaceDecisionKind.UseAsNew, null)],
                [], false));

        fixture.Coordinator.BeginStartup(doc, path);
        var completion = await fixture.Coordinator.CompleteStartupRestoreAsync(null);

        completion.Complete.Should().BeTrue(completion.Message);
        var context = fixture.Codec.AppliedContexts[^1];
        var newId = context.PersistedSourceIdRemap[oldId];
        newId.Should().NotBe(oldId);
        context.Sources.ToRuntimeSourceId(
                WorkspaceSourceDomain.TraceViewer, "traceviewer", newId)
            .Should().Be("runtime-a");
        context.Sources.ToPersistedSourceId(
                WorkspaceSourceDomain.TraceViewer, "traceviewer", "runtime-a")
            .Should().Be(newId);
        fixture.Codec.RemapMaps.Should().ContainSingle(map => map.ContainsKey(oldId));

        EnableSaveProjection(fixture);
        var target = Path.Combine(
            Directory.CreateTempSubdirectory().FullName, "use-as-new.pcworkspace.json");
        var saved = fixture.Coordinator.SaveAsCore(target);
        saved.Ok.Should().BeTrue(saved.Message);
        var reloaded = new WorkspaceStore(new WorkspaceFileStore()).Load(target);
        var savedState = reloaded.Document!.Views.Single().State.ToJsonString();
        savedState.Should().NotContain(oldId).And.Contain(newId);
    }

    [Fact]
    public async Task Startup_ReplayFailure_StaysPartial_AndPinsOriginalState()
    {
        var fixture = NewStartupFixture();
        var originalState = new JsonObject { ["zoom"] = 3 };
        var (doc, path, fingerprint) = WriteStartupDocumentWithSource(originalState);
        SetupHost(fixture.Host, BindingKey, fingerprint, restored: true);
        fixture.Codec.FailOnApplyNumber = 2; // S2 成功，S5 重放抛错

        fixture.Coordinator.BeginStartup(doc, path);
        var completion = await fixture.Coordinator.CompleteStartupRestoreAsync(null);

        completion.Complete.Should().BeFalse();
        completion.Message.Should().Be("工作区仅部分恢复");
        fixture.Coordinator.IsPartialRestore.Should().BeTrue();
        fixture.Session.CurrentPath.Should().BeNull();
        fixture.Session.IsDirty.Should().BeTrue();
        fixture.Codec.AppliedContexts.Should().ContainSingle(
            "S2 应用成功；S5 重放抛错不得记录为成功");

        EnableSaveProjection(fixture);
        var target = Path.Combine(
            Directory.CreateTempSubdirectory().FullName, "replay-failed.pcworkspace.json");
        var saved = fixture.Coordinator.SaveAsCore(target);
        saved.Ok.Should().BeTrue(saved.Message);
        var reloaded = new WorkspaceStore(new WorkspaceFileStore()).Load(target);
        JsonNode.DeepEquals(reloaded.Document!.Views.Single().State, originalState)
            .Should().BeTrue("重放失败必须按 pinned 原 state 保存");
    }

    // ---------- Task 8：启动期间关闭协议 ----------

    [Fact]
    public void Startup_CloseCancel_KeepsRestoring_TokenNotCancelled()
    {
        var fixture = NewStartupFixture();
        var (doc, path, _) = WriteStartupDocumentWithSource();
        fixture.Coordinator.BeginStartup(doc, path);
        var token = fixture.Coordinator.ActiveTokenForTest;
        fixture.Coordinator.SetClosePromptForTest(
            new ScriptedClosePrompt(WorkspaceCloseChoice.Cancel));

        var decision = fixture.Coordinator.HandleClosing(null, NoopHooks());

        decision.Should().Be(WorkspaceClosingDecision.Stay);
        fixture.Coordinator.State.Should().Be(WorkspaceOperation.Restoring);
        token!.IsCancelled.Should().BeFalse("Cancel 不得取消启动 token");
        fixture.Session.IsRestoring.Should().BeTrue("启动恢复作用域必须保留");
        fixture.Coordinator.StartupPendingForTest.Pending.Should().BeTrue();
    }

    [Fact]
    public async Task Startup_CloseCancel_ThenStartupCanStillCommitAndFinalize()
    {
        var fixture = NewStartupFixture();
        var (doc, path, fingerprint) = WriteStartupDocumentWithSource();
        SetupHost(fixture.Host, BindingKey, fingerprint, restored: true);
        fixture.Coordinator.BeginStartup(doc, path);
        fixture.Coordinator.SetClosePromptForTest(
            new ScriptedClosePrompt(WorkspaceCloseChoice.Cancel));
        fixture.Coordinator.HandleClosing(null, NoopHooks())
            .Should().Be(WorkspaceClosingDecision.Stay);

        var completion = await fixture.Coordinator.CompleteStartupRestoreAsync(null);

        completion.Complete.Should().BeTrue(completion.Message);
        fixture.Session.CurrentPath.Should().Be(path);
        fixture.Coordinator.State.Should().Be(WorkspaceOperation.Idle);
        fixture.Session.IsRestoring.Should().BeFalse();
    }

    [Fact]
    public void Startup_CloseSaveWithKnownPath_DoesNotInvokePathChooser()
    {
        var fixture = NewStartupFixture();
        var (doc, path, _) = WriteStartupDocumentWithSource();
        fixture.Coordinator.BeginStartup(doc, path);
        fixture.Coordinator.SetClosePromptForTest(
            new ScriptedClosePrompt(WorkspaceCloseChoice.Save));
        var hooks = NoopHooks() with
        {
            // Ruling P16：启动路径已知时不得无谓弹路径选择器；被调用即失败。
            ChooseSavePath = _ => throw new InvalidOperationException(
                "startup close must not ask for a save path when the startup path is known"),
        };

        var decision = fixture.Coordinator.HandleClosing(null, hooks);

        decision.Should().Be(WorkspaceClosingDecision.Exit);
        File.Exists(path).Should().BeTrue("Save 必须写回启动路径");
        fixture.Session.CurrentPath.Should().Be(path);
        fixture.Coordinator.State.Should().Be(WorkspaceOperation.Closing);
    }

    [Fact]
    public async Task Startup_CloseSaveFailure_StaysPartial_NoResume()
    {
        var fixture = NewStartupFixture();
        var (doc, path, _) = WriteStartupDocumentWithSource();
        fixture.Coordinator.BeginStartup(doc, path);
        var startupToken = fixture.Coordinator.ActiveTokenForTest;
        fixture.Coordinator.SetClosePromptForTest(
            new ScriptedClosePrompt(WorkspaceCloseChoice.Save));
        // 捕获失败让 SaveAs 稳定返回 CaptureFailed，不依赖真实文件系统权限。
        fixture.Shell.Capture = () => throw new IOException("capture boom");

        var decision = fixture.Coordinator.HandleClosing(null, NoopHooks());

        decision.Should().Be(WorkspaceClosingDecision.Stay);
        fixture.Coordinator.State.Should().Be(WorkspaceOperation.Idle, "保存失败必须释放 Closing");
        startupToken!.IsCancelled.Should().BeTrue("Save 确认后启动 token 已取消");
        fixture.Coordinator.ActiveTokenForTest.Should().BeNull(
            "P17：启动 token 必须按引用相等清空并释放");
        fixture.Coordinator.StartupPendingForTest.Pending.Should().BeFalse();
        fixture.Coordinator.IsPartialRestore.Should().BeTrue();
        fixture.Session.IsDirty.Should().BeTrue();
        fixture.Session.IsRestoring.Should().BeFalse("外层恢复作用域必须收尾");

        // P17：恢复作用域收尾后 MarkDirty 不得再被吞掉。
        var revision = fixture.Session.Revision;
        fixture.Coordinator.MarkLayoutDirty();
        fixture.Session.Revision.Should().BeGreaterThan(revision);

        // Complete 只能幂等查询，不得从 Idle 续跑启动。
        var completion = await fixture.Coordinator.CompleteStartupRestoreAsync(null);
        completion.Complete.Should().BeFalse();
        fixture.Coordinator.State.Should().Be(WorkspaceOperation.Idle);
    }

    [Fact]
    public async Task Startup_CloseDuringPrompt_DeferredUntilPromptReturns()
    {
        using var blocking = new BlockingChoicePrompt();
        var fixture = NewStartupFixture(blocking);
        var (doc, path, fingerprint) = WriteStartupDocumentWithSource();
        SetupHost(fixture.Host, BindingKey, fingerprint, restored: false);
        var closeAsks = 0;
        fixture.Coordinator.SetClosePromptForTest(new ScriptedClosePrompt(
            WorkspaceCloseChoice.Discard, () => Interlocked.Increment(ref closeAsks)));
        fixture.Coordinator.BeginStartup(doc, path);

        var completionTask = Task.Run(
            () => fixture.Coordinator.CompleteStartupRestoreAsync(null));
        blocking.WaitEntered(TimeSpan.FromSeconds(10)).Should().BeTrue(
            "资源选择提示必须先展示并保持打开");
        blocking.Calls.Should().Be(1);

        var deferred = fixture.Coordinator.HandleClosing(null, NoopHooks());

        deferred.Should().Be(WorkspaceClosingDecision.Stay,
            "prompt 未返回时原 Closing 必须被取消");
        fixture.Coordinator.State.Should().Be(WorkspaceOperation.AwaitingResourceChoices);
        Volatile.Read(ref closeAsks).Should().Be(0,
            "资源选择 prompt 未返回前不得出现第二个关闭提示");

        blocking.Release();
        var completion = await completionTask;

        Volatile.Read(ref closeAsks).Should().Be(1, "放行后延迟关闭协议必须恰好执行一次");
        completion.Complete.Should().BeFalse();
        fixture.Coordinator.State.Should().Be(WorkspaceOperation.Idle);
        fixture.Coordinator.StartupPendingForTest.Pending.Should().BeFalse();
        fixture.Coordinator.ActiveTokenForTest.Should().BeNull();
        fixture.Session.IsRestoring.Should().BeFalse();
        fixture.Session.CurrentPath.Should().BeNull("Discard 不得把启动路径提交为工作区身份");
    }

    [Fact]
    public async Task Startup_DeferredClose_NextCloseUsesNormalPipeline()
    {
        using var blocking = new BlockingChoicePrompt();
        var fixture = NewStartupFixture(blocking);
        var (doc, path, fingerprint) = WriteStartupDocumentWithSource();
        SetupHost(fixture.Host, BindingKey, fingerprint, restored: false);
        fixture.Coordinator.SetClosePromptForTest(
            new ScriptedClosePrompt(WorkspaceCloseChoice.Discard));
        fixture.Coordinator.BeginStartup(doc, path);

        var completionTask = Task.Run(
            () => fixture.Coordinator.CompleteStartupRestoreAsync(null));
        blocking.WaitEntered(TimeSpan.FromSeconds(10)).Should().BeTrue();
        fixture.Coordinator.HandleClosing(null, NoopHooks())
            .Should().Be(WorkspaceClosingDecision.Stay);
        blocking.Release();
        var completion = await completionTask;
        completion.Complete.Should().BeFalse();
        fixture.Coordinator.State.Should().Be(WorkspaceOperation.Idle);

        // 窗口仍开着：用户继续编辑后再次点 X，必须重新走普通三向提示，不得零提示退出。
        fixture.Coordinator.MarkLayoutDirty();
        var secondAsks = 0;
        fixture.Coordinator.SetClosePromptForTest(new ScriptedClosePrompt(
            WorkspaceCloseChoice.Cancel, () => Interlocked.Increment(ref secondAsks)));

        var decision = fixture.Coordinator.HandleClosing(null, NoopHooks());

        decision.Should().Be(WorkspaceClosingDecision.Stay,
            "延迟关闭没有真正关窗，下一次关闭不得无条件 Exit");
        Volatile.Read(ref secondAsks).Should().Be(1, "第二次关闭必须重新进入三向提示");
        fixture.Coordinator.State.Should().Be(WorkspaceOperation.Idle);
        fixture.Coordinator.ClosingTokenForTest.Should().BeNull(
            "普通关闭 Cancel 必须释放 attempt");
        fixture.Coordinator.ActiveTokenForTest.Should().BeNull();
        fixture.Session.IsDirty.Should().BeTrue("Cancel 不保存");
    }

    // ---------- Task 10：§6.1 启动状态机验收 ----------

    // Startup_HiddenViewer_AppliesOnFirstMaterialize（spec §6.1 / Ruling P20）在本阶段
    // 没有生产入口：hidden 视图不物化，壳的 ViewMaterialized 事件要到 Task 15 才存在。
    // 该用例由 Task 15 的 Startup_HiddenViewer_Is_NotMaterialized_Until_UserOpens 覆盖，
    // 这里不重复造私有反射测试。

    [Fact]
    public void Startup_Failure_DoesNotCloseLatch()
    {
        var fixture = NewStartupFixture();
        var (bad, path) = WriteCorruptStartupDocument();

        var resolution = fixture.Coordinator.BeginStartup(bad, path);

        resolution.Outcome.Should().Be(WorkspaceStartupOutcome.Failed);
        resolution.NeedsAsyncCompletion.Should().BeFalse();
        fixture.Gate.IsClosed.Should().BeFalse("S1 解析失败必须保持 NormalStartup");
        fixture.Coordinator.StartupOutcome.Should().Be(WorkspaceStartupOutcome.Failed);
        fixture.Coordinator.State.Should().Be(WorkspaceOperation.Idle);
        fixture.Shell.Adopted.Should().BeEmpty("坏文档不得进入骨架恢复");
        fixture.Session.CurrentPath.Should().BeNull();
    }

    [Fact]
    public async Task Startup_LiveSourceConflict_IsPartialGuard()
    {
        var fixture = NewStartupFixture();
        var (doc, path, fingerprint) = WriteStartupDocumentWithSource();
        SetupHost(fixture.Host, BindingKey, fingerprint, restored: true);
        // 启动前已有 live 源只可能是调用方接线错误：必须保留现场并按 Partial 上报。
        fixture.Shell.Views.Add(new WorkspaceLiveView(
            "trace", "trace", ViewInstanceState.Visible));

        var resolution = fixture.Coordinator.BeginStartup(doc, path);
        var completion = await fixture.Coordinator.CompleteStartupRestoreAsync(null);

        resolution.Outcome.Should().Be(WorkspaceStartupOutcome.Applied);
        resolution.NeedsAsyncCompletion.Should().BeTrue();
        resolution.Warnings.Should().Contain("StartupLiveSourceConflict");
        completion.Complete.Should().BeFalse();
        completion.Warnings.Should().Contain("StartupLiveSourceConflict");
        fixture.Session.IsDirty.Should().BeTrue("冲突按 untitled 部分恢复处理");

        // 不得用恢复管线覆盖现场：没有骨架重建，也没有 staging/Commit。
        fixture.Shell.Adopted.Should().BeEmpty();
        fixture.Shell.Materialized.Should().BeEmpty();
        _ = fixture.Host.DidNotReceive().InspectAsync(
            Arg.Any<WorkspaceResourceParseResult>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>());
        _ = fixture.Host.DidNotReceive().StageAsync(
            Arg.Any<WorkspaceRecoveryInspection>(), Arg.Any<WorkspaceRestorePlan>(),
            Arg.Any<WorkspaceDecisionSet>(), Arg.Any<CancellationToken>());
        fixture.Host.DidNotReceive().Commit(Arg.Any<WorkspaceStagedSession>());

        fixture.Coordinator.StartupPendingForTest.Pending.Should().BeFalse();
        fixture.Coordinator.ActiveTokenForTest.Should().BeNull("冲突早退必须清理启动 token");
        fixture.Coordinator.State.Should().Be(WorkspaceOperation.Idle);
        fixture.Session.IsRestoring.Should().BeFalse();
    }

    [Fact]
    public void Startup_SaveDuringStage_PinsPendingOriginal()
    {
        var fixture = NewStartupFixture();
        var originalState = new JsonObject
        {
            ["sourceId"] = WorkspaceStartupDocuments.PersistedSourceId,
            ["zoom"] = 3,
        };
        var (doc, path, fingerprint) = WriteStartupDocumentWithSource(originalState);
        SetupHost(fixture.Host, BindingKey, fingerprint, restored: true);
        // S2 物化时把 live 视图登记进壳（测试壳的 Materialize 不自动登记）；这样
        // BeginStartup 前 LiveViews 为空，不会命中“启动前已有 live 源”的冲突守卫。
        fixture.Shell.MaterializeHandler = id => fixture.Shell.Views.Add(
            new WorkspaceLiveView(id, id, ViewInstanceState.Visible));
        fixture.Shell.Capture = () => new WorkspaceDockTree(
            DockNodeJson.Write(new DockLeaf("traceviewer")), "traceviewer", [], null);

        fixture.Coordinator.BeginStartup(doc, path);
        fixture.Coordinator.SetClosePromptForTest(
            new ScriptedClosePrompt(WorkspaceCloseChoice.Save));

        var decision = fixture.Coordinator.HandleClosing(null, NoopHooks());

        decision.Should().Be(WorkspaceClosingDecision.Exit);
        fixture.Session.CurrentPath.Should().Be(path);
        var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(path);
        saved.Document.Should().NotBeNull(saved.Message);
        saved.Document!.SessionBindings.Count.Should().Be(
            1, "S3 期间关闭保存必须保留 pending binding 原文");
        var state = saved.Document.Views.Single(v => v.TypeId == "traceviewer").State;
        JsonNode.DeepEquals(state, originalState)
            .Should().BeTrue("recording codec 必须把 pending 原文保存进 state");
        fixture.Session.IsDirty.Should().BeFalse("保存成功后 dirty 归零");
    }

    [Fact]
    public void Startup_ClosePathChooserCancel_KeepsRestoring()
    {
        var fixture = NewStartupFixture();
        var (doc, _, _) = WriteStartupDocumentWithSource();
        // P16 让“启动路径已知”优先于路径选择器；空白启动路径是公开 BeginStartup
        // 唯一还能触达选择器的输入（它只拒绝 null/空串）。该分支是防御性回退，
        // 用公开入口钉住“选择器取消不得释放启动状态”，不触碰私有字段。
        fixture.Coordinator.BeginStartup(doc, " ");
        var token = fixture.Coordinator.ActiveTokenForTest;
        fixture.Coordinator.SetClosePromptForTest(
            new ScriptedClosePrompt(WorkspaceCloseChoice.Save));
        var chooserCalls = 0;
        var hooks = NoopHooks() with
        {
            ChooseSavePath = _ =>
            {
                chooserCalls++;
                return null;
            },
        };

        var decision = fixture.Coordinator.HandleClosing(null, hooks);

        decision.Should().Be(WorkspaceClosingDecision.Stay);
        Volatile.Read(ref chooserCalls).Should().Be(1, "空白启动路径必须询问保存路径");
        fixture.Coordinator.State.Should().Be(WorkspaceOperation.Restoring);
        token!.IsCancelled.Should().BeFalse("路径选择器取消不得取消启动 token");
        fixture.Coordinator.StartupPendingForTest.Pending.Should().BeTrue();
        fixture.Session.IsRestoring.Should().BeTrue("启动恢复作用域必须保留");
    }

    [Fact]
    public void Startup_CloseRiskCancel_KeepsRestoring()
    {
        var fixture = NewStartupFixture();
        var (doc, path, _) = WriteStartupDocumentWithSource();
        fixture.Coordinator.BeginStartup(doc, path);
        var token = fixture.Coordinator.ActiveTokenForTest;
        var prompts = 0;
        fixture.Coordinator.SetClosePromptForTest(new ScriptedClosePrompt(
            WorkspaceCloseChoice.Save, () => Interlocked.Increment(ref prompts)));
        var hooks = NoopHooks() with { ConfirmExitRisks = () => false };

        var decision = fixture.Coordinator.HandleClosing(null, hooks);

        decision.Should().Be(WorkspaceClosingDecision.Stay);
        Volatile.Read(ref prompts).Should().Be(0, "风险确认取消后不得再弹三向提示");
        fixture.Coordinator.State.Should().Be(WorkspaceOperation.Restoring);
        token!.IsCancelled.Should().BeFalse("风险取消不得取消启动 token");
        fixture.Coordinator.StartupPendingForTest.Pending.Should().BeTrue();
        fixture.Session.IsRestoring.Should().BeTrue("启动恢复作用域必须保留");
    }

    [Fact]
    public void Startup_CloseDiscard_CancelsStartup_NoWrite()
    {
        var fixture = NewStartupFixture();
        var (doc, path, _) = WriteStartupDocumentWithSource();
        var before = File.ReadAllText(path);
        fixture.Coordinator.BeginStartup(doc, path);
        var token = fixture.Coordinator.ActiveTokenForTest;
        fixture.Coordinator.SetClosePromptForTest(
            new ScriptedClosePrompt(WorkspaceCloseChoice.Discard));
        var finalWrites = 0;
        var hooks = NoopHooks() with
        {
            RunFinalWrites = () => Interlocked.Increment(ref finalWrites),
        };

        var decision = fixture.Coordinator.HandleClosing(null, hooks);

        decision.Should().Be(WorkspaceClosingDecision.Exit);
        token!.IsCancelled.Should().BeTrue("Discard 确认后启动 token 必须取消");
        fixture.Coordinator.State.Should().Be(WorkspaceOperation.Closing);
        File.ReadAllText(path).Should().Be(before, "Discard 不得写盘");
        fixture.Session.CurrentPath.Should().BeNull("Discard 不得提交启动路径");
        Volatile.Read(ref finalWrites).Should().Be(1);
        // 退出已提交：重复关闭直接放行，不再重跑提示。
        fixture.Coordinator.HandleClosing(null, NoopHooks())
            .Should().Be(WorkspaceClosingDecision.Exit);
    }

    [Fact]
    public async Task Startup_Complete_BindsPath_OnlyAfterFinalize()
    {
        var fixture = NewStartupFixture();
        var (doc, path, fingerprint) = WriteStartupDocumentWithSource();
        SetupHost(fixture.Host, BindingKey, fingerprint, restored: true);
        var committed = new List<string?>();
        fixture.Coordinator.WorkspacePathCommitted += committed.Add;

        var resolution = fixture.Coordinator.BeginStartup(doc, path);

        resolution.NeedsAsyncCompletion.Should().BeTrue();
        committed.Should().BeEmpty("S2 不得提前提交工作区身份");
        fixture.Session.CurrentPath.Should().BeNull();

        var completion = await fixture.Coordinator.CompleteStartupRestoreAsync(null);

        completion.Complete.Should().BeTrue(completion.Message);
        committed.Should().ContainSingle().Which.Should().Be(path);
        fixture.Session.CurrentPath.Should().Be(path);
    }

    [Fact]
    public async Task Startup_CompleteWithoutDecision_IsClean()
    {
        var fixture = NewStartupFixture();
        var (doc, path, fingerprint) = WriteStartupDocumentWithSource();
        SetupHost(fixture.Host, BindingKey, fingerprint, restored: true);

        fixture.Coordinator.BeginStartup(doc, path);
        var completion = await fixture.Coordinator.CompleteStartupRestoreAsync(null);

        completion.Complete.Should().BeTrue(completion.Message);
        fixture.Session.CurrentPath.Should().Be(path);
        fixture.Session.IsDirty.Should().BeFalse("没有决策写回时完整恢复必须保持干净");
        fixture.Coordinator.IsPartialRestore.Should().BeFalse();
        fixture.Coordinator.State.Should().Be(WorkspaceOperation.Idle);
    }

    [Fact]
    public async Task Startup_CompleteWithDecision_IsDirty_Relocate()
    {
        var fixture = NewStartupFixture();
        var (doc, path, fingerprint) = WriteStartupDocumentWithSource();
        var moved = Path.Combine(Path.GetDirectoryName(path)!, "moved.asc");
        File.WriteAllText(moved, "relocated payload");
        File.Delete(Path.Combine(Path.GetDirectoryName(path)!, "a.asc"));
        SetupHost(fixture.Host, BindingKey, fingerprint, restored: true);
        fixture.Prompt.Ask(Arg.Any<WorkspaceRestorePlan>(), Arg.Any<Window?>())
            .Returns(new WorkspaceResourceChoiceResult(
                [new WorkspaceResourceDecision("r1", WorkspaceDecisionKind.Relocate, moved)],
                [], false));

        fixture.Coordinator.BeginStartup(doc, path);
        var completion = await fixture.Coordinator.CompleteStartupRestoreAsync(null);

        completion.Complete.Should().BeTrue(completion.Message);
        fixture.Session.CurrentPath.Should().Be(path);
        fixture.Session.IsDirty.Should().BeTrue("Relocate 写回文档必须保持脏，等待用户保存");
    }

    [Fact]
    public async Task Startup_CompleteWithDecision_IsDirty_UseNew()
    {
        var fixture = NewStartupFixture();
        var (doc, path, fingerprint) = WriteStartupDocumentWithSource();
        var moved = Path.Combine(Path.GetDirectoryName(path)!, "new-source.asc");
        File.WriteAllText(moved, "use-new payload");
        File.Delete(Path.Combine(Path.GetDirectoryName(path)!, "a.asc"));
        SetupHost(fixture.Host, BindingKey, fingerprint, restored: true);
        fixture.Prompt.Ask(Arg.Any<WorkspaceRestorePlan>(), Arg.Any<Window?>())
            .Returns(new WorkspaceResourceChoiceResult(
                [new WorkspaceResourceDecision("r1", WorkspaceDecisionKind.UseNew, moved)],
                [], false));

        fixture.Coordinator.BeginStartup(doc, path);
        var completion = await fixture.Coordinator.CompleteStartupRestoreAsync(null);

        completion.Complete.Should().BeTrue(completion.Message);
        fixture.Session.CurrentPath.Should().Be(path);
        fixture.Session.IsDirty.Should().BeTrue("UseNew 写回文档必须保持脏，等待用户保存");
    }

    [Fact]
    public async Task Startup_CompleteWithDecision_IsDirty_UseAsNew()
    {
        var fixture = NewStartupFixture();
        var (doc, path, fingerprint) = WriteStartupDocumentWithSource();
        File.Delete(Path.Combine(Path.GetDirectoryName(path)!, "a.asc"));
        SetupHost(fixture.Host, BindingKey, fingerprint, restored: true);
        fixture.Prompt.Ask(Arg.Any<WorkspaceRestorePlan>(), Arg.Any<Window?>())
            .Returns(new WorkspaceResourceChoiceResult(
                [new WorkspaceResourceDecision("r1", WorkspaceDecisionKind.UseAsNew, null)],
                [], false));

        fixture.Coordinator.BeginStartup(doc, path);
        var completion = await fixture.Coordinator.CompleteStartupRestoreAsync(null);

        completion.Complete.Should().BeTrue(completion.Message);
        fixture.Session.CurrentPath.Should().Be(path);
        fixture.Session.IsDirty.Should().BeTrue("UseAsNew 迁移写回文档必须保持脏");
        fixture.Codec.AppliedContexts[^1].PersistedSourceIdRemap.Keys.Should()
            .Contain(WorkspaceStartupDocuments.PersistedSourceId,
                "UseAsNew 必须把旧 persisted id 迁移成新身份");
    }

    [Fact]
    public async Task Startup_CompleteWithDecision_IsDirty_Candidate()
    {
        var fixture = NewStartupFixture();
        var (doc, path, fingerprint) = WriteStartupDocumentWithSource();
        fixture.Host.InspectAsync(
                Arg.Any<WorkspaceResourceParseResult>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new WorkspaceRecoveryInspection(
                new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>(
                    StringComparer.Ordinal)
                {
                    [BindingKey] =
                    [
                        new WorkspaceLocatorCandidate("runtime-a", null, fingerprint, 0),
                        new WorkspaceLocatorCandidate("runtime-b", null, fingerprint, 1),
                    ],
                },
                new Dictionary<string, TraceSessionBundleDto>(),
                new Dictionary<string, string>())));
        fixture.Host.StageAsync(
                Arg.Any<WorkspaceRecoveryInspection>(), Arg.Any<WorkspaceRestorePlan>(),
                Arg.Any<WorkspaceDecisionSet>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(BuildStaged(fingerprint, restored: true)));
        fixture.Prompt.Ask(Arg.Any<WorkspaceRestorePlan>(), Arg.Any<Window?>())
            .Returns(new WorkspaceResourceChoiceResult(
                [],
                [new WorkspaceBindingDecision(
                    BindingKey, WorkspaceDecisionKind.UseAsNew, "runtime-b")],
                false));

        fixture.Coordinator.BeginStartup(doc, path);
        var completion = await fixture.Coordinator.CompleteStartupRestoreAsync(null);

        completion.Complete.Should().BeTrue(completion.Message);
        fixture.Session.CurrentPath.Should().Be(path);
        fixture.Session.IsDirty.Should().BeTrue("候选选择写回 binding 必须保持脏");
    }

    [Fact]
    public async Task Startup_SaveAfterRestore_DoesNotResurrectOriginal()
    {
        var fixture = NewStartupFixture();
        var (doc, path, fingerprint) = WriteStartupDocumentWithSource();
        SetupHost(fixture.Host, BindingKey, fingerprint, restored: true);
        fixture.Coordinator.BeginStartup(doc, path);
        var completion = await fixture.Coordinator.CompleteStartupRestoreAsync(null);
        completion.Complete.Should().BeTrue(completion.Message);

        // 用户移除已恢复的源：live 捕获为空。保存不得从 overlay 复活原 resource/binding。
        fixture.Host.CaptureLiveSourcesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkspaceLiveSource>>([]));
        EnableSaveProjection(fixture);

        var saved = await fixture.Coordinator.SaveCoreAsync();

        saved.Ok.Should().BeTrue(saved.Message);
        fixture.Session.IsDirty.Should().BeFalse();
        var reloaded = new WorkspaceStore(new WorkspaceFileStore()).Load(path);
        reloaded.Document.Should().NotBeNull(reloaded.Message);
        reloaded.Document!.Resources.Should().BeEmpty("已恢复后移除的源不得复活");
        reloaded.Document.SessionBindings.Should().BeEmpty("已恢复后移除的 binding 不得复活");
        reloaded.Document.Views.Should().ContainSingle(v => v.TypeId == "traceviewer");
    }

    [Fact]
    public async Task Startup_AndOpen_SameFinalizeBookkeeping()
    {
        var startup = NewStartupFixture();
        var (startupDoc, startupPath, startupFingerprint) = WriteStartupDocumentWithSource();
        SetupHost(startup.Host, BindingKey, startupFingerprint, restored: true);
        startup.Coordinator.BeginStartup(startupDoc, startupPath);
        var startupCompletion = await startup.Coordinator.CompleteStartupRestoreAsync(null);
        startupCompletion.Complete.Should().BeTrue(startupCompletion.Message);

        var open = NewStartupFixture();
        var (_, openPath, openFingerprint) = WriteStartupDocumentWithSource();
        SetupHost(open.Host, BindingKey, openFingerprint, restored: true);
        (await open.Coordinator.OpenAsync(openPath, null)).Ok.Should().BeTrue();

        // 可观察终态一致：两条路径都由 Finalize 接管文件身份并清空部分恢复标记。
        startup.Session.CurrentPath.Should().Be(startupPath);
        open.Session.CurrentPath.Should().Be(openPath);
        startup.Session.IsDirty.Should().BeFalse();
        open.Session.IsDirty.Should().BeFalse();
        startup.Coordinator.IsPartialRestore.Should().BeFalse();
        open.Coordinator.IsPartialRestore.Should().BeFalse();
        startup.Coordinator.State.Should().Be(WorkspaceOperation.Idle);
        open.Coordinator.State.Should().Be(WorkspaceOperation.Idle);

        // 可观察记账一致：移除已恢复源后保存并真实重读，两边都不得复活 resource/binding。
        foreach (var (fixture, savedPath) in new (StartupFixture Fixture, string Path)[]
                 { (startup, startupPath), (open, openPath) })
        {
            fixture.Host.CaptureLiveSourcesAsync(Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<WorkspaceLiveSource>>([]));
            EnableSaveProjection(fixture);
            var saved = await fixture.Coordinator.SaveCoreAsync();
            saved.Ok.Should().BeTrue(saved.Message);
            var reloaded = new WorkspaceStore(new WorkspaceFileStore()).Load(savedPath);
            reloaded.Document.Should().NotBeNull(reloaded.Message);
            reloaded.Document!.Resources.Should().BeEmpty();
            reloaded.Document.SessionBindings.Should().BeEmpty();
            reloaded.Document.Views.Should().ContainSingle(v => v.TypeId == "traceviewer");
        }
    }

    private static WorkspaceClosingHooks NoopHooks()
        => new(() => true, () => true, () => { });

    /// <summary>
    /// 在资源选择提示处阻塞的测试提示：让测试在 prompt 未返回时投递关闭请求，
    /// 覆盖“模态 prompt 的嵌套 dispatcher 不得重入关闭协议”的延迟分支。
    /// </summary>
    private sealed class BlockingChoicePrompt : IWorkspaceResourceChoicePrompt, IDisposable
    {
        private readonly ManualResetEventSlim _entered = new(false);
        private readonly ManualResetEventSlim _release = new(false);

        public int Calls;

        public bool WaitEntered(TimeSpan timeout) => _entered.Wait(timeout);

        public void Release() => _release.Set();

        public void Dispose()
        {
            _entered.Dispose();
            _release.Dispose();
        }

        public WorkspaceResourceChoiceResult Ask(WorkspaceRestorePlan plan, Window? owner)
        {
            Interlocked.Increment(ref Calls);
            _entered.Set();
            // 超时返回取消，避免测试失败时永久挂住线程池。
            _release.Wait(TimeSpan.FromSeconds(30));
            return WorkspaceResourceChoiceResult.Cancel();
        }
    }

    /// <summary>让产出的工作区可在保存时保留 traceviewer 条目与 live state。</summary>
    private static void EnableSaveProjection(StartupFixture fixture)
    {
        fixture.Shell.Views.Add(new WorkspaceLiveView(
            "traceviewer", "traceviewer", ViewInstanceState.Visible));
        fixture.Shell.Capture = () => new WorkspaceDockTree(
            DockNodeJson.Write(new DockLeaf("traceviewer")), "traceviewer", [], null);
    }

    /// <summary>写一个结构损坏（非法指纹）的工作区文件，供 S1 解析失败用例使用。</summary>
    private static (WorkspaceDocument Doc, string Path) WriteCorruptStartupDocument()
    {
        var document = WorkspaceStartupDocuments.OneRawBinding() with
        {
            Resources = new JsonArray(new JsonObject
            {
                ["id"] = "r1", ["kind"] = "asc", ["path"] = "a.asc",
                ["pathKind"] = "relative", ["fingerprint"] = "md5:bad",
            }),
        };
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "bad.pcworkspace.json");
        var saved = new WorkspaceStore(new WorkspaceFileStore()).Save(document, path);
        saved.Ok.Should().BeTrue(saved.Message);
        return (document, path);
    }

    /// <summary>在 workspace 同目录写一个真实 asc 并返回与内容匹配的指纹。</summary>
    private static (WorkspaceDocument Doc, string Path, string Fingerprint)
        WriteStartupDocumentWithSource(JsonNode? viewState = null)
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "ws.pcworkspace.json");
        var sourcePath = Path.Combine(directory.FullName, "a.asc");
        File.WriteAllText(sourcePath, "startup payload");
        var fingerprint = new Sha256WorkspaceContentHasher()
            .ComputeAsync(sourcePath).GetAwaiter().GetResult();
        fingerprint.Should().NotBeNull();
        var doc = StartupDocWithOneRawBinding(fingerprint!, viewState);
        var saved = new WorkspaceStore(new WorkspaceFileStore()).Save(doc, path);
        saved.Ok.Should().BeTrue(saved.Message);
        return (doc, path, fingerprint!);
    }

    private static WorkspaceDocument StartupDocWithOneRawBinding(
        string fingerprint, JsonNode? viewState = null)
    {
        var doc = WorkspaceStartupDocuments.OneRawBinding() with
        {
            Resources = new JsonArray(new JsonObject
            {
                ["id"] = "r1", ["kind"] = "asc", ["path"] = "a.asc",
                ["pathKind"] = "relative", ["fingerprint"] = fingerprint,
            }),
            SessionBindings = new JsonArray(new JsonObject
            {
                ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
                ["sourceDomain"] = "TraceViewer",
                ["persistedSourceId"] = WorkspaceStartupDocuments.PersistedSourceId,
                ["sourceFingerprint"] = fingerprint,
            }),
        };
        return viewState is null
            ? doc
            : doc with { Views = [doc.Views[0] with { State = viewState.DeepClone() }] };
    }

    /// <summary>
    /// restored=true 时 inspection 必须给出与 binding 指纹匹配的唯一候选，
    /// planner 才会进入 Resolved；restored=false 用空候选，让目标变成 Partial。
    /// </summary>
    private static void SetupHost(
        IWorkspaceRecoveryHost host, string bindingKey, string fingerprint, bool restored)
    {
        var candidates = restored
            ? new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>(
                StringComparer.Ordinal)
            {
                [bindingKey] = [new WorkspaceLocatorCandidate("runtime-a", null, fingerprint, 0)],
            }
            : new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>(
                StringComparer.Ordinal);
        host.InspectAsync(
                Arg.Any<WorkspaceResourceParseResult>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new WorkspaceRecoveryInspection(
                candidates,
                new Dictionary<string, TraceSessionBundleDto>(),
                new Dictionary<string, string>())));

        host.StageAsync(
                Arg.Any<WorkspaceRecoveryInspection>(), Arg.Any<WorkspaceRestorePlan>(),
                Arg.Any<WorkspaceDecisionSet>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(BuildStaged(fingerprint, restored)));
    }

    private static WorkspaceStagedSession BuildStaged(string fingerprint, bool restored)
    {
        var binding = new WorkspaceSessionBinding(
            "r1", "traceviewer", WorkspaceSourceDomain.TraceViewer, "TraceViewer",
            WorkspaceStartupDocuments.PersistedSourceId, null, fingerprint,
            null, null, null, null, new JsonObject());
        return new WorkspaceStagedSession(
            trace: null, replay: null, warnings: [],
            bindings: [binding],
            restoredResourceIds: restored ? ["r1"] : [],
            restoredBindingKeys: restored ? [binding.Key] : [],
            bindingRuntimeSourceIds: restored
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [binding.Key] = "runtime-a",
                }
                : new Dictionary<string, string>(StringComparer.Ordinal),
            unresolvedBindingKeys: restored ? [] : [binding.Key]);
    }

    /// <summary>记录 Apply state/context 与 remap 输入的 codec；Capture 原样返回 original state。</summary>
    private sealed class StartupRecordingCodec : IWorkspaceViewStateCodec
    {
        private int _applyCount;

        public List<JsonNode> AppliedStates { get; } = [];
        public List<WorkspaceViewStateContext> AppliedContexts { get; } = [];
        public List<IReadOnlyDictionary<string, string>> RemapMaps { get; } = [];

        /// <summary>Task 15：Capture 调用次数（Remove→Create 必须先捕获）。</summary>
        public int CaptureCount { get; private set; }

        /// <summary>Task 15：Capture 返回值覆盖；null 时原样返回 original state。</summary>
        public JsonNode? CaptureResult { get; set; }

        /// <summary>Task 15：让 Capture 抛错（验证移除钩子的失败回退）。</summary>
        public bool FailOnCapture { get; set; }

        /// <summary>让第 N 次 Apply 抛错（1 基）。-1 表示从不失败。</summary>
        public int FailOnApplyNumber { get; set; } = -1;

        public JsonNode Capture(
            string instanceId, JsonNode originalState, WorkspaceViewStateContext context)
        {
            CaptureCount++;
            if (FailOnCapture) throw new InvalidOperationException("capture failed");
            return CaptureResult?.DeepClone() ?? originalState.DeepClone();
        }

        public void Apply(string instanceId, JsonNode state, WorkspaceViewStateContext context)
        {
            _applyCount++;
            if (_applyCount == FailOnApplyNumber)
                throw new InvalidOperationException("replay apply failed");
            AppliedStates.Add(state.DeepClone());
            AppliedContexts.Add(context);
        }

        public JsonNode RemapPersistedSourceIds(
            JsonNode state, IReadOnlyDictionary<string, string> persistedSourceIdRemap)
        {
            RemapMaps.Add(new Dictionary<string, string>(
                persistedSourceIdRemap, StringComparer.Ordinal));
            var clone = state.DeepClone();
            ReplacePersistedIds(clone, persistedSourceIdRemap);
            return clone;
        }

        /// <summary>递归把 state 中等于旧 persisted id 的字符串替换成新 id。</summary>
        private static void ReplacePersistedIds(
            JsonNode node, IReadOnlyDictionary<string, string> remap)
        {
            switch (node)
            {
                case JsonObject obj:
                    foreach (var key in obj.Select(pair => pair.Key).ToList())
                    {
                        if (obj[key] is { } child)
                            ReplaceChild(obj, key, child, remap);
                    }

                    break;
                case JsonArray array:
                    for (var i = 0; i < array.Count; i++)
                    {
                        if (array[i] is not { } child) continue;
                        if (child is JsonValue value
                            && value.TryGetValue<string>(out var text)
                            && remap.TryGetValue(text, out var replacement))
                        {
                            array[i] = replacement;
                        }
                        else
                        {
                            ReplacePersistedIds(child, remap);
                        }
                    }

                    break;
            }
        }

        private static void ReplaceChild(
            JsonObject obj, string key, JsonNode child,
            IReadOnlyDictionary<string, string> remap)
        {
            if (child is JsonValue value
                && value.TryGetValue<string>(out var text)
                && remap.TryGetValue(text, out var replacement))
            {
                obj[key] = replacement;
            }
            else
            {
                ReplacePersistedIds(child, remap);
            }
        }
    }
}
