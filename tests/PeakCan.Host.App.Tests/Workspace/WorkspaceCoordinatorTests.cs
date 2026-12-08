using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;
using static PeakCan.Host.App.Tests.Workspace.WorkspaceTestData;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceCoordinatorTests
{
    private static (WorkspaceCoordinator Coordinator, TestWorkspaceShellAdapter Shell,
        WorkspaceSession Session, string Path) NewCoordinator(
        WorkspaceDocument? initial = null,
        WorkspaceViewStateCodecRegistry? codecs = null,
        WorkspaceViewRegistry? registry = null,
        IWorkspaceRecentSink? recent = null)
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var store = new WorkspaceStore(new WorkspaceFileStore());
        if (initial is not null)
        {
            var save = store.Save(initial, path);
            save.Ok.Should().BeTrue(save.Message);
        }

        var shell = new TestWorkspaceShellAdapter();
        var session = new WorkspaceSession();
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), registry ?? new WorkspaceViewRegistry(),
            codecs ?? new WorkspaceViewStateCodecRegistry(), session, shell,
            new AlwaysSavePrompt(), recent ?? new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance);
        return (coordinator, shell, session, path);
    }

    /// <summary>MRU 写失败的替身：SaveAs/Open 已成功，索引更新失败只能降级为日志。</summary>
    private sealed class ThrowingRecent : IWorkspaceRecentSink
    {
        public void Add(string path) => throw new IOException("mru write failed");
    }

    /// <summary>同 <see cref="DocumentWithState"/>，但给 traceviewer 一个可辨识的原始 state。</summary>
    private static WorkspaceDocument DocumentWithViewerState(string viewerStateJson)
    {
        var document = DocumentWithState("""{"zoom":7}""");
        return document with
        {
            Views =
            [
                document.Views[0],
                document.Views[1] with { State = JsonNode.Parse(viewerStateJson)! },
            ],
        };
    }

    [Fact]
    public void SaveCore_CaptureFailure_Zero_Writes_KeepsDirtyRevisionAndPath()
    {
        var (coordinator, shell, session, path) = NewCoordinator();
        var original = new byte[] { 0x7B, 0x7D };
        File.WriteAllBytes(path, original);
        session.SetWorkspace(path);
        session.MarkDirty();
        var revision = session.Revision;
        shell.Capture = () => throw new NotSupportedException("LayoutDocumentPane");

        var result = coordinator.SaveCore();

        result.Ok.Should().BeFalse();
        result.Error.Should().Be(WorkspaceSaveError.CaptureFailed);
        File.ReadAllBytes(path).Should().Equal(original);
        session.IsDirty.Should().BeTrue();
        session.Revision.Should().Be(revision);
        session.CurrentPath.Should().Be(path);
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
    }

    [Fact]
    public void SaveCore_CodecFailure_Zero_Writes_KeepsDirtyRevisionAndPath()
    {
        var codecs = new WorkspaceViewStateCodecRegistry();
        var codec = Substitute.For<IWorkspaceViewStateCodec>();
        codec.Capture("trace", Arg.Any<JsonNode>(), Arg.Any<WorkspaceViewStateContext>())
            .Returns(_ => throw new InvalidOperationException("codec boom"));
        codecs.Register("trace", codec);
        var (coordinator, shell, session, path) = NewCoordinator(codecs: codecs);
        session.SetWorkspace(path);
        session.MarkDirty();
        var revision = session.Revision;
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.Capture = () => new WorkspaceDockTree(
            DockNodeJson.Write(new DockLeaf("trace")), "trace", [], null);

        var result = coordinator.SaveCore();

        result.Error.Should().Be(WorkspaceSaveError.CaptureFailed);
        File.Exists(path).Should().BeFalse("捕获失败必须零写盘");
        session.IsDirty.Should().BeTrue();
        session.Revision.Should().Be(revision);
    }

    [Fact]
    public void Codec_Capture_Receives_OriginalState_And_Context()
    {
        JsonNode? seenOriginal = null;
        WorkspaceViewStateContext? seenContext = null;
        var codecs = new WorkspaceViewStateCodecRegistry();
        var codec = Substitute.For<IWorkspaceViewStateCodec>();
        codec.Capture("trace", Arg.Any<JsonNode>(), Arg.Any<WorkspaceViewStateContext>())
            .Returns(ci =>
            {
                seenOriginal = ci.Arg<JsonNode>();
                seenContext = ci.Arg<WorkspaceViewStateContext>();
                return JsonNode.Parse("""{"live":1}""")!;
            });
        codecs.Register("trace", codec);
        var (coordinator, shell, session, path) = NewCoordinator(codecs: codecs);
        session.SetWorkspace(path);
        var document = DocumentWithState("""{"saved":1}""");
        coordinator.SetCurrentDocumentForTest(document, path);
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.Capture = () => new WorkspaceDockTree(
            DockNodeJson.Write(new DockLeaf("trace")), "trace", [], null);

        var result = coordinator.SaveCore();

        result.Ok.Should().BeTrue(result.Message);
        seenOriginal!["saved"]!.GetValue<int>().Should().Be(1, "原始 state 必须传给 codec");
        seenContext.Should().NotBeNull();
        seenContext!.Sources.Should().NotBeNull();
    }

    [Fact]
    public void Save_Failure_Keeps_Dirty()
    {
        var (coordinator, _, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        session.MarkDirty();
        Directory.CreateDirectory(path); // 目标被目录占用，写盘必失败

        var result = coordinator.SaveCore();

        result.Ok.Should().BeFalse();
        session.IsDirty.Should().BeTrue();
    }

    [Fact]
    public void SaveDuringEdit_KeepsDirty()
    {
        var codecs = new WorkspaceViewStateCodecRegistry();
        var codec = Substitute.For<IWorkspaceViewStateCodec>();
        codec.Capture("trace", Arg.Any<JsonNode>(), Arg.Any<WorkspaceViewStateContext>())
            .Returns(_ =>
            {
                // 模拟保存期间用户继续编辑：捕获之后 revision 又增长。
                return JsonNode.Parse("""{"zoom":3}""")!;
            });
        codecs.Register("trace", codec);
        var (coordinator, shell, session, path) = NewCoordinator(codecs: codecs);
        session.SetWorkspace(path);
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.Capture = () => new WorkspaceDockTree(
            DockNodeJson.Write(new DockLeaf("trace")), "trace", [], null);
        session.MarkDirty();
        codec.When(c => c.Capture(
                "trace", Arg.Any<JsonNode>(), Arg.Any<WorkspaceViewStateContext>()))
            .Do(_ => session.MarkDirty());

        var result = coordinator.SaveCore();

        result.Ok.Should().BeTrue();
        session.IsDirty.Should().BeTrue("保存成功只能清到 captureRevision 为止");
    }

    [Fact]
    public void SaveAs_Failure_Leaves_CurrentPath_And_Mru_Unchanged()
    {
        var (coordinator, _, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        var bad = Path.Combine(Path.GetDirectoryName(path)!, "dir");
        Directory.CreateDirectory(bad);

        var result = coordinator.SaveAsCore(bad);

        result.Ok.Should().BeFalse();
        session.CurrentPath.Should().Be(path);
        ((RecordingRecent)coordinator.Recent).Paths.Should().BeEmpty();
    }

    [Fact]
    public void SaveWorkspaceAs_Success_Updates_CurrentPath_And_Mru()
    {
        var (coordinator, _, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        var newPath = path + ".new";

        var result = coordinator.SaveAsCore(newPath);

        result.Ok.Should().BeTrue(result.Message);
        session.CurrentPath.Should().Be(newPath);
        ((RecordingRecent)coordinator.Recent).Paths.Should().ContainSingle().Which.Should().Be(newPath);
    }

    [Fact]
    public void SaveAs_Success_Commits_Identity_Through_Event()
    {
        // 9c Task 9：壳不再回读 Session；另存为必须经唯一身份事件刷新。
        var (coordinator, _, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        string? committed = null;
        coordinator.WorkspacePathCommitted += p => committed = p;
        var newPath = path + ".new";

        var result = coordinator.SaveAsCore(newPath);

        result.Ok.Should().BeTrue(result.Message);
        committed.Should().Be(newPath, "另存为成功必须提交新身份");
    }

    [Fact]
    public void SaveAs_MruFailure_Does_Not_Fail_Completed_Operation()
    {
        var (coordinator, _, session, path) = NewCoordinator(recent: new ThrowingRecent());
        session.SetWorkspace(path);
        var newPath = path + ".new";

        var result = coordinator.SaveAsCore(newPath);

        result.Ok.Should().BeTrue("MRU 只是辅助索引，写失败不得把已成功的另存为回报为失败");
        session.CurrentPath.Should().Be(newPath, "工作区身份已提交，不因 MRU 失败回滚");
    }

    [Fact]
    public void SaveWithoutPath_Delegates_To_SaveAs_And_Returns_Idle()
    {
        var (coordinator, _, session, path) = NewCoordinator();
        var newPath = path + ".new";
        var asked = 0;

        var result = coordinator.Save(() => { asked++; return newPath; });

        result.Ok.Should().BeTrue();
        asked.Should().Be(1);
        session.CurrentPath.Should().Be(newPath);
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
    }

    [Fact]
    public void SaveWithoutPath_SaveAsFailure_Returns_Idle_And_KeepsIdentity()
    {
        var (coordinator, _, session, path) = NewCoordinator();
        var bad = Path.Combine(Path.GetDirectoryName(path)!, "dir2");
        Directory.CreateDirectory(bad);

        var result = coordinator.Save(() => bad);

        result.Ok.Should().BeFalse();
        session.CurrentPath.Should().BeNull();
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
    }

    // ---------- Task 9: Open/New、teardown/restore 与部分恢复 ----------

    [Fact]
    public async Task Risk_Cancel_Leaves_Identity_Layout_Dirty_Unchanged()
    {
        var (coordinator, shell, session, path) = NewCoordinator();
        var docPath = WriteValidWorkspaceFile();
        session.SetWorkspace(path);
        session.MarkDirty();
        var revision = session.Revision;
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.Confirm = (_, _) => false;

        var result = await coordinator.OpenAsync(docPath, owner: null);

        result.Ok.Should().BeFalse();
        session.CurrentPath.Should().Be(path);
        session.IsDirty.Should().BeTrue();
        session.Revision.Should().Be(revision);
        shell.Materialized.Should().BeEmpty();
        shell.Events.Should().NotContain("close:trace");
    }

    [Fact]
    public async Task StopFailure_Does_Not_Teardown()
    {
        var (coordinator, shell, _, _) = NewCoordinator();
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.StopAll = _ => throw new IOException("stop failed");

        var result = await coordinator.OpenAsync(WriteValidWorkspaceFile(), null);

        result.Ok.Should().BeFalse();
        shell.Events.Should().NotContain("close:trace");
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
    }

    [Fact]
    public async Task Late_Prepare_Result_Discarded()
    {
        var gate = new TaskCompletionSource<WorkspaceLoadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (coordinator, shell, _, _) = NewCoordinator();
        var gated = new GatedLoader(gate);
        var c = coordinator.WithLoader(gated);

        var first = c.OpenAsync("slow.pcworkspace.json", null);
        c.CancelActiveOperationForTest();
        gate.SetResult(new WorkspaceLoadResult(ValidDocument(), null, null, []));

        var result = await first;

        result.Ok.Should().BeFalse();
        shell.Materialized.Should().BeEmpty("已取消的 Prepare 结果不得应用");
        c.State.Should().Be(WorkspaceOperation.Idle);
    }

    [Fact]
    public async Task Late_Prepare_From_Old_Generation_Discarded()
    {
        var firstGate = new TaskCompletionSource<WorkspaceLoadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondGate = new TaskCompletionSource<WorkspaceLoadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (coordinator, shell, session, _) = NewCoordinator();
        var c = coordinator.WithLoader(new SequencedGatedLoader(firstGate, secondGate));

        var first = c.OpenAsync("slow.pcworkspace.json", null);
        // 协调器已回 Idle（不取消 token，确保丢弃原因只能是 generation），首个 Prepare 仍挂在 loader 上。
        c.SetStateForTest(WorkspaceOperation.Idle);
        var second = c.OpenAsync("fast.pcworkspace.json", null);
        secondGate.SetResult(new WorkspaceLoadResult(ValidDocument(), null, null, []));
        var secondResult = await second;

        firstGate.SetResult(new WorkspaceLoadResult(ValidDocument(), null, null, []));
        var firstResult = await first;

        secondResult.Ok.Should().BeTrue(secondResult.Message);
        firstResult.Ok.Should().BeFalse("旧 generation 的 Prepare 结果必须被丢弃");
        shell.Materialized.Should().Equal("trace");
        session.CurrentPath.Should().Be("fast.pcworkspace.json");
        c.State.Should().Be(WorkspaceOperation.Idle);
    }

    [Fact]
    public Task Teardown_SecondView_Failure_Enters_Untitled_Dirty_Clean()
        => TeardownFailureEntersUntitledDirty(startDirty: false);

    [Fact]
    public Task Teardown_SecondView_Failure_Enters_Untitled_Dirty_DirtyStart()
        => TeardownFailureEntersUntitledDirty(startDirty: true);

    private static async Task TeardownFailureEntersUntitledDirty(bool startDirty)
    {
        var (coordinator, shell, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        if (startDirty) session.MarkDirty();
        shell.Views.AddRange([
            new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible),
            new WorkspaceLiveView("dbc", "dbc", ViewInstanceState.Visible),
        ]);
        var closed = 0;
        shell.Close = _ => ++closed < 2;

        var result = await coordinator.OpenAsync(WriteValidWorkspaceFile(), null);

        result.Ok.Should().BeFalse();
        session.CurrentPath.Should().BeNull("第一次破坏性拆除后不得保留旧身份");
        session.IsDirty.Should().BeTrue();
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
        File.Exists(path).Should().BeFalse("旧文件从未被写坏");
    }

    [Fact]
    public async Task Restore_Factory_Failure_Falls_Back_To_Placeholder_And_Untitled_Dirty()
    {
        var (coordinator, shell, session, _) = NewCoordinator();
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.MaterializeHandler = id => { if (id == "trace") throw new InvalidOperationException("factory boom"); };

        var result = await coordinator.OpenAsync(WriteValidWorkspaceFile(), null);

        result.Ok.Should().BeFalse();
        result.Warnings.Should().Contain("ViewRestoreFailed");
        session.CurrentPath.Should().BeNull();
        session.IsDirty.Should().BeTrue();
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
        shell.Materialized.Should().ContainSingle().Which.Should().Be("trace");
        shell.Activated.Should().NotContain("trace",
            "失败实例必须从激活候选中剔除，否则恢复期间会立刻重试一次工厂");
    }

    [Fact]
    public void Save_TooLarge_Returns_Structured_Error_And_Keeps_Dirty_Identity_Original()
    {
        var (coordinator, shell, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        var first = coordinator.SaveCore();
        first.Ok.Should().BeTrue(first.Message);
        var original = File.ReadAllBytes(path);
        session.MarkDirty();
        var revision = session.Revision;

        var codecs = new WorkspaceViewStateCodecRegistry();
        codecs.Register("trace", new HugeStateCodec());
        var hugeCoordinator = coordinator.WithCodecs(codecs);
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.Capture = () => new WorkspaceDockTree(
            DockNodeJson.Write(new DockLeaf("trace")), "trace", [], null);

        var result = hugeCoordinator.SaveCore();

        result.Ok.Should().BeFalse();
        result.Error.Should().Be(WorkspaceSaveError.TooLarge,
            "超过加载上限的文档不得“保存成功、下次启动打不开”");
        File.ReadAllBytes(path).Should().Equal(original, "失败保存不得改写原文件");
        session.IsDirty.Should().BeTrue();
        session.Revision.Should().Be(revision);
        session.CurrentPath.Should().Be(path, "失败不得改变工作区身份");
    }

    [Fact]
    public async Task Skeleton_Default_Fallback_Failure_Uses_Explicit_Empty_Skeleton()
    {
        var (coordinator, shell, session, _) = NewCoordinator();
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        var applyCalls = 0;
        shell.Apply = _ =>
        {
            applyCalls++;
            if (applyCalls == 1)
                throw new InvalidOperationException("document skeleton boom");
            return new WorkspaceLayoutApplyResult([]);
        };
        shell.ApplyDefaultHandler = () => throw new InvalidOperationException("default skeleton boom");

        var result = await coordinator.OpenAsync(WriteValidWorkspaceFile(), null);

        result.Ok.Should().BeFalse();
        result.Warnings.Should().Contain("SkeletonEmptyFallback",
            "默认骨架失败后必须原子替换为显式空骨架，而不是留下半棵树");
        applyCalls.Should().Be(2, "文档骨架 → 默认骨架 → 显式空骨架，共三次尝试中的后两次 Apply");
        shell.Materialized.Should().Contain("trace", "空骨架仍必须可继续物化可见视图");
        session.CurrentPath.Should().BeNull();
        session.IsDirty.Should().BeTrue();
    }

    [Fact]
    public async Task Skeleton_All_Fallbacks_Fail_Aborts_Restore_And_Blocks_Capture()
    {
        var (coordinator, shell, session, path) = NewCoordinator(initial: ValidDocument());
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.Apply = _ => throw new InvalidOperationException("skeleton boom");
        shell.ApplyDefaultHandler = () => throw new InvalidOperationException("default skeleton boom");
        var original = File.ReadAllBytes(path);

        var result = await coordinator.OpenAsync(WriteValidWorkspaceFile(), null);

        result.Ok.Should().BeFalse();
        result.Warnings.Should().Contain("SkeletonUnavailable");
        shell.Materialized.Should().BeEmpty("骨架不可用时不得继续把视图挂进半棵树");
        session.CurrentPath.Should().BeNull();
        session.IsDirty.Should().BeTrue();

        var saved = coordinator.SaveCore();
        saved.Ok.Should().BeFalse();
        saved.Error.Should().Be(WorkspaceSaveError.CaptureFailed,
            "当前树不是可信保存投影，捕获必须结构化拒绝");
        saved.Message.Should().Contain("布局骨架不可用");
        File.ReadAllBytes(path).Should().Equal(original);
    }

    [Fact]
    public void ResetCurrentLayout_Propagates_Rebuild_Warnings()
    {
        var (coordinator, shell, _, path) = NewCoordinator();
        coordinator.SetCurrentDocumentForTest(ValidDocument(), path);
        shell.RebuildWarnings.Add("FloatingWindowRestoredToPrimary:traceviewer");

        var result = coordinator.ResetCurrentLayout(null);

        result.Ok.Should().BeTrue(result.Message);
        result.Warnings.Should().Contain("FloatingWindowRestoredToPrimary:traceviewer",
            "重建期间的主屏回退 warning 必须进入重置结果，不得静默");
    }

    private sealed class HugeStateCodec : IWorkspaceViewStateCodec
    {
        public JsonNode Capture(
            string instanceId, JsonNode originalState, WorkspaceViewStateContext context)
            => new JsonObject
            {
                ["blob"] = new string('x', (int)WorkspaceFileStore.MaxWorkspaceFileBytes + 1024),
            };

        public void Apply(string instanceId, JsonNode state, WorkspaceViewStateContext context)
        {
        }

        public JsonNode RemapPersistedSourceIds(
            JsonNode state, IReadOnlyDictionary<string, string> persistedSourceIdRemap)
            => state.DeepClone();
    }

    [Fact]
    public async Task Activate_Failure_Falls_Back_Without_Blocking_Commit()
    {
        var (coordinator, shell, session, _) = NewCoordinator();
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.ActivateHandler = id => { if (id == "trace") throw new InvalidOperationException("activate boom"); };

        var result = await coordinator.OpenAsync(WriteValidWorkspaceFile(), null);

        result.Ok.Should().BeTrue("激活失败只 warning，不阻止身份提交");
        result.Warnings.Should().Contain("ActivateFailed");
        session.CurrentPath.Should().NotBeNull();
        session.IsDirty.Should().BeFalse();
    }

    [Fact]
    public async Task Successful_Open_Then_Save_And_Close_Allowed()
    {
        var (coordinator, shell, session, _) = NewCoordinator();
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));

        var opened = await coordinator.OpenAsync(WriteValidWorkspaceFile(), null);
        var saved = coordinator.SaveCore();

        opened.Ok.Should().BeTrue();
        coordinator.IsPartialRestore.Should().BeFalse();
        saved.Ok.Should().BeTrue();
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
    }

    [Fact]
    public async Task Open_MruFailure_Does_Not_Fail_Completed_Operation()
    {
        var (coordinator, _, session, _) = NewCoordinator(recent: new ThrowingRecent());
        var docPath = WriteValidWorkspaceFile();

        var result = await coordinator.OpenAsync(docPath, null);

        result.Ok.Should().BeTrue("MRU 只是辅助索引，写失败不得把已成功打开的工作区回报为失败");
        result.Path.Should().Be(docPath);
        session.CurrentPath.Should().Be(docPath, "工作区身份已提交，不因 MRU 失败回滚");
    }

    [Fact]
    public async Task Restore_Adopts_Instances_Before_Materialize_With_Explicit_Ordinal()
    {
        var (coordinator, shell, _, _) = NewCoordinator();
        var document = ValidDocument() with
        {
            Views = [new WorkspaceViewEntry(
                "trace", "trace#2", WorkspaceLifecycle.Visible, new JsonObject(), null)],
            DockTree = new WorkspaceDockTree(
                DockNodeJson.Write(new DockLeaf("trace#2")), "trace#2", [], null),
        };
        var source = WriteDocument(document);
        shell.Views.Add(new WorkspaceLiveView("trace#2", "trace", ViewInstanceState.Visible));

        var result = await coordinator.OpenAsync(source, null);

        result.Ok.Should().BeTrue(result.Message);
        shell.Adopted.Should().ContainSingle()
            .Which.Should().Be(("trace#2", "trace", 2), "序号只从显式 #N 约定解析");
        shell.Events.IndexOf("reset-instances")
            .Should().BeLessThan(shell.Events.IndexOf("materialize:trace#2"),
                "实例登记必须先于任何 Materialize");
    }

    [Fact]
    public async Task Skeleton_Build_Failure_Enters_Untitled_Dirty_Idle()
    {
        var (coordinator, shell, session, _) = NewCoordinator();
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.Apply = _ => throw new InvalidOperationException("skeleton boom");

        var result = await coordinator.OpenAsync(WriteValidWorkspaceFile(), null);

        result.Ok.Should().BeFalse();
        session.CurrentPath.Should().BeNull();
        session.IsDirty.Should().BeTrue();
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
        shell.Events.Should().Contain("apply-default");
    }

    [Fact]
    public async Task Skeleton_Failure_Then_Save_Keeps_Original_View_State_And_Refs()
    {
        var (coordinator, shell, _, _) = NewCoordinator();
        var document = DocumentWithState("""{"zoom":7}""");
        var source = WriteDocument(document);
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.Apply = _ => throw new InvalidOperationException("skeleton boom");
        shell.Capture = () => new WorkspaceDockTree(
            DockNodeJson.Write(new DockLeaf("trace")), "trace", [], null);

        var opened = await coordinator.OpenAsync(source, null);
        coordinator.IsPartialRestore.Should().BeTrue("部分恢复标记必须保留到下一次成功保存");
        var target = Path.Combine(Path.GetDirectoryName(source)!, "saved.pcworkspace.json");
        var saved = coordinator.SaveAsCore(target);

        opened.Ok.Should().BeFalse();
        saved.Ok.Should().BeTrue(saved.Message);
        coordinator.IsPartialRestore.Should().BeFalse("成功保存后部分恢复标记清除");
        var reloaded = new WorkspaceStore(new WorkspaceFileStore()).Load(target).Document!;
        reloaded.Views.Single(v => v.InstanceId == "trace").State["zoom"]!.GetValue<int>()
            .Should().Be(7, "失败/占位视图必须保留原始 state，不能被占位捕获成空对象");
        reloaded.DockTree.Root.Should().NotBeNull("保存投影使用 live 布局，不是原始停靠树");
    }

    [Fact]
    public async Task Skeleton_Failure_Edit_Then_Save_Uses_Live_Layout()
    {
        var (coordinator, shell, _, _) = NewCoordinator();
        var document = DocumentWithState("""{"zoom":7}""");
        var source = WriteDocument(document);
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.Views.Add(new WorkspaceLiveView("dbc", "dbc", ViewInstanceState.Visible));
        shell.Apply = _ => throw new InvalidOperationException("skeleton boom");
        // 用户编辑后的 live 布局：dbc 在左、trace 在右（与原始 root 不同）。
        shell.Capture = () => new WorkspaceDockTree(
            DockNodeJson.Write(new DockSplit(DockOrientation.Horizontal, 0.4,
                new DockLeaf("dbc"), new DockLeaf("trace"))),
            "trace", [], null);

        await coordinator.OpenAsync(source, null);
        var target = Path.Combine(Path.GetDirectoryName(source)!, "saved-edit.pcworkspace.json");
        coordinator.SaveAsCore(target).Ok.Should().BeTrue();
        var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(target).Document!;

        var root = DockNodeJson.Parse(saved.DockTree.Root!);
        root.As<DockSplit>().First.As<DockLeaf>().ViewInstanceId.Should().Be("dbc",
            "编辑后保存必须使用 live 布局，不是原始停靠树");
    }

    [Fact]
    public async Task PartialRestore_Edit_Then_Save_Uses_Live_State()
    {
        var (coordinator, shell, _, _) = NewCoordinator();
        var document = DocumentWithState("""{"zoom":7}""");
        var source = WriteDocument(document);
        var codecs = new WorkspaceViewStateCodecRegistry();
        var codec = Substitute.For<IWorkspaceViewStateCodec>();
        codec.Capture("trace", Arg.Any<JsonNode>(), Arg.Any<WorkspaceViewStateContext>())
            .Returns(JsonNode.Parse("""{"zoom":9}""")!);
        codecs.Register("trace", codec);
        coordinator = coordinator.WithCodecs(codecs);
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.Apply = _ => new WorkspaceLayoutApplyResult([document.DockTree.FloatingWindows[0]]);
        shell.Capture = () => new WorkspaceDockTree(
            DockNodeJson.Write(new DockLeaf("trace")), "trace", [], null);

        await coordinator.OpenAsync(source, null);
        var target = Path.Combine(Path.GetDirectoryName(source)!, "saved-state.pcworkspace.json");
        coordinator.SaveAsCore(target).Ok.Should().BeTrue();
        var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(target).Document!;

        saved.Views.Single(v => v.InstanceId == "trace").State["zoom"]!.GetValue<int>()
            .Should().Be(9, "编辑后的 live state 必须覆盖原始 state");
    }

    [Fact]
    public async Task Failed_View_Closed_Then_Save_Does_Not_Reappear()
    {
        var (coordinator, shell, _, _) = NewCoordinator();
        var document = DocumentWithState("""{"zoom":7}""");
        var source = WriteDocument(document);
        shell.Apply = _ => new WorkspaceLayoutApplyResult([document.DockTree.FloatingWindows[0]]);
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.Capture = () => new WorkspaceDockTree(
            DockNodeJson.Write(new DockLeaf("trace")), "trace", [], null);

        await coordinator.OpenAsync(source, null);
        shell.Removed.Add("traceviewer"); // 用户显式关闭失败视图
        var target = Path.Combine(Path.GetDirectoryName(source)!, "closed.pcworkspace.json");
        coordinator.SaveAsCore(target).Ok.Should().BeTrue();
        var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(target).Document!;

        saved.Views.Should().NotContain(v => v.InstanceId == "traceviewer",
            "失败视图一旦被用户关闭，保存不得把它写回 hidden 复活");
    }

    [Fact]
    public async Task PartialRestore_Repeated_Save_Does_Not_Resurrect_Original()
    {
        var (coordinator, shell, _, _) = NewCoordinator();
        var document = DocumentWithState("""{"zoom":7}""");
        var source = WriteDocument(document);
        shell.Apply = _ => new WorkspaceLayoutApplyResult([
            document.DockTree.FloatingWindows[0],
        ]);
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.Capture = () => new WorkspaceDockTree(
            DockNodeJson.Write(new DockLeaf("trace")), "trace", [], null);

        var opened = await coordinator.OpenAsync(source, null);
        var target = Path.Combine(Path.GetDirectoryName(source)!, "repeated.pcworkspace.json");
        coordinator.SaveAsCore(target).Ok.Should().BeTrue();
        coordinator.SaveCore().Ok.Should().BeTrue();
        var second = new WorkspaceStore(new WorkspaceFileStore()).Load(target).Document!;

        opened.Warnings.Should().Contain("FloatingWindowRestoreFailed");
        second.DockTree.FloatingWindows.Should().BeEmpty(
            "失败的浮动窗口不得在第二次保存时从原始底座复活");
    }

    [Fact]
    public async Task Cancelled_Open_Preserves_Failed_View_Metadata()
    {
        var (coordinator, shell, session, _) = NewCoordinator();
        var document = DocumentWithViewerState("""{"scroll":12}""");
        var source = WriteDocument(document);
        shell.Apply = _ => new WorkspaceLayoutApplyResult([document.DockTree.FloatingWindows[0]]);
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.Capture = () => new WorkspaceDockTree(
            DockNodeJson.Write(new DockLeaf("trace")), "trace", [], null);

        var first = await coordinator.OpenAsync(source, null);
        first.Ok.Should().BeFalse("浮动窗口恢复失败必须进入部分恢复");
        coordinator.IsPartialRestore.Should().BeTrue();

        shell.Confirm = (_, _) => false;
        var cancelled = await coordinator.OpenAsync(WriteValidWorkspaceFile(), null);

        cancelled.Ok.Should().BeFalse();
        session.CurrentPath.Should().BeNull("取消不得给部分工作区安上身份");
        session.IsDirty.Should().BeTrue();
        coordinator.IsPartialRestore.Should().BeTrue("取消不得清掉部分恢复状态");

        var target = Path.Combine(Path.GetDirectoryName(source)!, "after-cancel.pcworkspace.json");
        coordinator.SaveAsCore(target).Ok.Should().BeTrue();
        var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(target).Document!;

        var viewer = saved.Views.Single(v => v.InstanceId == "traceviewer");
        viewer.Lifecycle.Should().Be(WorkspaceLifecycle.Hidden,
            "取消的打开不得丢掉失败视图的保留资格");
        viewer.State["scroll"]!.GetValue<int>().Should().Be(12,
            "取消的打开不得丢掉失败视图的原始 state");
    }

    [Fact]
    public async Task Partial_New_SaveAs_Keeps_Default_Document_Base()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "trace", "追踪", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.None, ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => throw new InvalidOperationException("test adapter does not use the factory")));
        var (coordinator, shell, session, path) = NewCoordinator(registry: registry);
        shell.Apply = _ => throw new InvalidOperationException("skeleton boom");
        shell.MaterializeHandler = _ => throw new InvalidOperationException("factory boom");

        var result = await coordinator.NewAsync(null);

        result.Ok.Should().BeFalse();
        coordinator.IsPartialRestore.Should().BeTrue();
        coordinator.CurrentDocument.Should().NotBeNull("部分新建仍须保留默认文档底座");
        session.CurrentPath.Should().BeNull();
        session.IsDirty.Should().BeTrue();

        var target = Path.Combine(Path.GetDirectoryName(path)!, "new-partial.pcworkspace.json");
        coordinator.SaveAsCore(target).Ok.Should().BeTrue();
        var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(target).Document!;

        saved.Views.Should().ContainSingle(v => v.InstanceId == "trace",
            "未能物化的默认视图必须由默认文档底座保留");
        saved.Views.Single(v => v.InstanceId == "trace").Lifecycle
            .Should().Be(WorkspaceLifecycle.Hidden);
    }

    [Fact]
    public async Task Cancelled_Restore_Pins_Unprocessed_Views_On_Save()
    {
        var (coordinator, shell, _, _) = NewCoordinator();
        var document = DocumentWithViewerState("""{"scroll":12}""");
        var source = WriteDocument(document);
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        var materialized = 0;
        shell.MaterializeHandler = _ =>
        {
            if (++materialized == 1)
                coordinator.CancelActiveOperationForTest();
        };

        var opened = await coordinator.OpenAsync(source, null);

        opened.Ok.Should().BeFalse();
        opened.Warnings.Should().Contain("ViewRestoreSkipped");
        coordinator.IsPartialRestore.Should().BeTrue();

        var target = Path.Combine(Path.GetDirectoryName(source)!, "cancelled-restore.pcworkspace.json");
        coordinator.SaveAsCore(target).Ok.Should().BeTrue();
        var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(target).Document!;

        var viewer = saved.Views.Single(v => v.InstanceId == "traceviewer");
        viewer.Lifecycle.Should().Be(WorkspaceLifecycle.Hidden,
            "取消后未处理的视图必须按失败视图保留");
        viewer.State["scroll"]!.GetValue<int>().Should().Be(12,
            "取消后未处理的视图必须 pin 原始 state");
    }

    [Fact]
    public async Task Registration_Failure_Pins_All_Visible_Views_On_Save()
    {
        var (coordinator, shell, _, _) = NewCoordinator();
        var document = DocumentWithViewerState("""{"scroll":12}""");
        var source = WriteDocument(document);
        shell.ResetInstancesHandler = () => throw new InvalidOperationException("reset boom");

        var opened = await coordinator.OpenAsync(source, null);

        opened.Ok.Should().BeFalse();
        opened.Warnings.Should().Contain("RestoreFailed");
        opened.Warnings.Should().Contain("ViewRestoreSkipped");

        var target = Path.Combine(Path.GetDirectoryName(source)!, "registration-failed.pcworkspace.json");
        coordinator.SaveAsCore(target).Ok.Should().BeTrue();
        var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(target).Document!;

        saved.Views.Should().Contain(v => v.InstanceId == "traceviewer"
                                          && v.Lifecycle == WorkspaceLifecycle.Hidden,
            "注册失败后所有未处理视图都必须按失败视图保留");
        saved.Views.Single(v => v.InstanceId == "traceviewer").State["scroll"]!
            .GetValue<int>().Should().Be(12);
    }

    [Fact]
    public async Task ConfirmSwitch_Exception_Returns_Structured_Failure()
    {
        var (coordinator, shell, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        session.MarkDirty();
        var revision = session.Revision;
        shell.Confirm = (_, _) => throw new InvalidOperationException("confirm boom");

        var result = await coordinator.OpenAsync(WriteValidWorkspaceFile(), null);

        result.Ok.Should().BeFalse();
        result.Error.Should().Be(WorkspaceLoadError.IoError);
        result.Message.Should().Contain("confirm boom");
        session.CurrentPath.Should().Be(path);
        session.Revision.Should().Be(revision);
        shell.Events.Should().NotContain("close:trace");
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
    }

    [Fact]
    public async Task CloseView_Exception_Returns_Untitled_Dirty_Structured_Failure()
    {
        var (coordinator, shell, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.Close = _ => throw new InvalidOperationException("close boom");

        var result = await coordinator.OpenAsync(WriteValidWorkspaceFile(), null);

        result.Ok.Should().BeFalse();
        result.Message.Should().Contain("close boom");
        session.CurrentPath.Should().BeNull();
        session.IsDirty.Should().BeTrue();
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
    }

    [Fact]
    public async Task BulkTeardown_Exception_Returns_Untitled_Dirty_Structured_Failure()
    {
        var (coordinator, shell, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        shell.BulkTeardownHandler = _ => throw new InvalidOperationException("bulk boom");

        var result = await coordinator.OpenAsync(WriteValidWorkspaceFile(), null);

        result.Ok.Should().BeFalse();
        result.Message.Should().Contain("bulk boom");
        session.CurrentPath.Should().BeNull();
        session.IsDirty.Should().BeTrue();
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
    }

    [Fact]
    public async Task BulkTeardown_Reset_Exception_Returns_Untitled_Dirty_Failure()
    {
        var (coordinator, shell, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        shell.BulkTeardownHandler = active =>
        {
            if (!active) throw new InvalidOperationException("bulk reset boom");
        };

        var result = await coordinator.OpenAsync(WriteValidWorkspaceFile(), null);

        result.Ok.Should().BeFalse();
        result.Message.Should().Contain("bulk reset boom");
        session.CurrentPath.Should().BeNull();
        session.IsDirty.Should().BeTrue();
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
    }

    [Fact]
    public async Task NewAsync_Success_Enters_Untitled_Clean()
    {
        var (coordinator, shell, session, _) = NewCoordinator();
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));

        var result = await coordinator.NewAsync(null);

        result.Ok.Should().BeTrue(result.Message);
        session.CurrentPath.Should().BeNull();
        session.IsDirty.Should().BeFalse();
        shell.Events.Should().Contain("close:trace");
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
    }

    [Fact]
    public async Task NewAsync_Commits_Untitled_Identity_Through_Event()
    {
        // 9c Task 9：新建没有 Finalize；壳身份必须在拆除点的提交事件里清空。
        var (coordinator, _, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        var commits = new List<string?>();
        coordinator.WorkspacePathCommitted += commits.Add;

        var result = await coordinator.NewAsync(null);

        result.Ok.Should().BeTrue(result.Message);
        commits.Should().ContainSingle().Which.Should().BeNull("新建从拆除点起就是未命名");
    }

    [Fact]
    public async Task Open_TeardownFailure_Commits_No_Path_So_Shell_Clears_Identity()
    {
        // 9c Task 9：拆除点已完成 BeginPartialSwitch，但 Finalize 不会运行；
        // 若不发事件，壳会继续显示已被放弃的旧路径。
        var (coordinator, shell, session, path) = NewCoordinator(initial: ValidDocument());
        session.SetWorkspace(path);
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.Close = _ => false;
        string? committed = "sentinel";
        coordinator.WorkspacePathCommitted += p => committed = p;

        var result = await coordinator.OpenAsync(path, null);

        result.Ok.Should().BeFalse();
        committed.Should().BeNull("拆除失败后旧身份已被放弃");
        session.CurrentPath.Should().BeNull();
    }

    [Fact]
    public async Task NewAsync_Teardown_Failure_Enters_Untitled_Dirty_Without_Restore()
    {
        var (coordinator, shell, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.Close = _ => false;

        var result = await coordinator.NewAsync(null);

        result.Ok.Should().BeFalse();
        session.CurrentPath.Should().BeNull();
        session.IsDirty.Should().BeTrue();
        shell.Materialized.Should().BeEmpty();
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
    }

    [Fact]
    public void BeginStartup_Success_Commits_Identity_Without_Confirm()
    {
        var (coordinator, shell, session, _) = NewCoordinator();

        coordinator.BeginStartup(ValidDocument(), "startup.pcworkspace.json");

        session.CurrentPath.Should().Be("startup.pcworkspace.json");
        session.IsDirty.Should().BeFalse();
        shell.Events.Should().NotContain("confirm-switch");
        shell.Events.Should().NotContain("stop-all");
        shell.Events.Should().NotContain("bulk:True");
        shell.Materialized.Should().Contain("trace");
        shell.Adopted.Should().ContainSingle().Which.Should().Be(("trace", "trace", 1));
        coordinator.CurrentDocument.Should().NotBeNull();
    }

    [Fact]
    public void BeginStartup_Partial_Restore_Enters_Untitled_Dirty()
    {
        var (coordinator, shell, session, _) = NewCoordinator();
        shell.MaterializeHandler = _ => throw new InvalidOperationException("factory boom");

        coordinator.BeginStartup(ValidDocument(), "startup.pcworkspace.json");

        session.CurrentPath.Should().BeNull();
        session.IsDirty.Should().BeTrue();
        coordinator.CurrentDocument.Should().NotBeNull("部分恢复仍保留文档底座供后续保存");
    }

    // ---------- Task 6：恢复作用域可嵌套 ----------

    [Fact]
    public void Session_Nested_Restore_Scope_Stays_Active_Until_Outer_Ends()
    {
        var session = new WorkspaceSession();

        session.BeginRestore();
        session.BeginRestore();
        session.EndRestore();

        session.IsRestoring.Should().BeTrue("内层 EndRestore 不得提前结束外层恢复作用域");
        session.MarkDirty();
        session.IsDirty.Should().BeFalse("恢复作用域内的布局/源事件不得置脏");

        session.EndRestore();

        session.IsRestoring.Should().BeFalse();
        session.MarkDirty();
        session.IsDirty.Should().BeTrue();
    }

    [Fact]
    public void Session_EndRestore_Without_Matching_Begin_Is_NoOp()
    {
        var session = new WorkspaceSession();

        session.EndRestore();

        session.IsRestoring.Should().BeFalse();
        session.BeginRestore();
        session.IsRestoring.Should().BeTrue();
    }

    // ---------- Task 10: 重置当前布局 / 恢复出厂布局 ----------

    [Fact]
    public void ResetCurrentLayout_Applies_Saved_Document_Layout()
    {
        var (coordinator, shell, session, path) = NewCoordinator();
        var document = DocumentWithState("""{"zoom":7}""");
        coordinator.SetCurrentDocumentForTest(document, path);
        session.SetWorkspace(path);
        _ = shell.Capture(); // test adapter returns EmptyLayout by default
        shell.RebuildHandler = layout => { shell.Applied = layout; return new([]); };

        var result = coordinator.ResetCurrentLayout(owner: null);

        result.Ok.Should().BeTrue();
        shell.Applied!.Root.Should().BeEquivalentTo(document.DockTree.Root,
            "重置当前布局使用文档里保存的 dockTree，不是目录默认组合");
        session.IsDirty.Should().BeTrue();
        session.CurrentPath.Should().Be(path);
    }

    [Fact]
    public void ResetCurrentLayout_NoOp_When_Already_Equal()
    {
        var (coordinator, shell, session, path) = NewCoordinator();
        var document = DocumentWithState("""{"zoom":7}""");
        coordinator.SetCurrentDocumentForTest(document, path);
        session.SetWorkspace(path);
        shell.Capture = () => document.DockTree;

        var result = coordinator.ResetCurrentLayout(owner: null);

        result.Ok.Should().BeTrue();
        shell.Rebuilt.Should().BeEmpty();
        session.IsDirty.Should().BeFalse("布局没变就不该置 dirty");
    }

    [Fact]
    public void RestoreFactoryLayout_Uses_Catalog_Defaults_And_Keeps_Reserved()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "trace", "追踪", "main", ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => throw new NotSupportedException()));
        var (coordinator, shell, session, path) = NewCoordinator(registry: registry);
        var document = DocumentWithState("""{"zoom":7}""");
        coordinator.SetCurrentDocumentForTest(document, path);
        session.SetWorkspace(path);
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.Capture = () => document.DockTree;
        shell.RebuildHandler = layout => { shell.Applied = layout; return new([]); };

        var result = coordinator.RestoreFactoryLayout(owner: null);

        result.Ok.Should().BeTrue();
        shell.Applied!.Root.Should().NotBeNull();
        coordinator.SaveCore(); // 下一次保存必须保留 9b 保留区与视图 state
        var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(path).Document!;
        saved.Resources.Should().BeEquivalentTo(document.Resources);
        saved.FollowOptions.Should().BeEquivalentTo(document.FollowOptions);
        saved.Views.Single(v => v.InstanceId == "trace").State["zoom"]!.GetValue<int>().Should().Be(7);
    }

    [Fact]
    public void Reset_Preserves_Reserved_Sections_And_ViewState()
    {
        var (coordinator, shell, session, path) = NewCoordinator();
        var document = DocumentWithState("""{"zoom":7}""");
        coordinator.SetCurrentDocumentForTest(document, path);
        session.SetWorkspace(path);
        shell.Views.AddRange([
            new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible),
            new WorkspaceLiveView("traceviewer", "traceviewer", ViewInstanceState.Visible),
        ]);
        shell.Capture = () => document.DockTree;
        shell.RebuildHandler = layout => { shell.Applied = layout; return new([]); };

        coordinator.ResetCurrentLayout(owner: null).Ok.Should().BeTrue();
        coordinator.SaveCore().Ok.Should().BeTrue();
        var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(path).Document!;

        saved.Resources.Should().BeEquivalentTo(document.Resources);
        saved.SessionBindings.Should().BeEquivalentTo(document.SessionBindings);
        saved.SharedEvidence.Should().BeEquivalentTo(document.SharedEvidence);
        saved.TimeCursor.Should().BeEquivalentTo(document.TimeCursor);
        saved.LinkGroups.Should().BeEquivalentTo(document.LinkGroups);
        saved.FollowOptions.Should().BeEquivalentTo(document.FollowOptions);
        saved.Views.Single(v => v.InstanceId == "trace").State["zoom"]!.GetValue<int>().Should().Be(7);
    }

    [Fact]
    public void Reset_Failure_Rolls_Back_Previous_Layout_And_Keeps_Identity()
    {
        var (coordinator, shell, session, path) = NewCoordinator();
        coordinator.SetCurrentDocumentForTest(DocumentWithState("""{"zoom":7}"""), path);
        session.SetWorkspace(path);
        var calls = new List<WorkspaceDockTree>();
        shell.RebuildHandler = layout =>
        {
            calls.Add(layout);
            if (calls.Count == 1) throw new InvalidOperationException("apply boom");
            return new([]);
        };

        var result = coordinator.ResetCurrentLayout(owner: null);

        result.Ok.Should().BeFalse();
        calls.Should().HaveCount(2, "失败后必须用操作前的 capture 回滚");
        session.CurrentPath.Should().Be(path, "回滚成功时身份不变");
    }

    [Fact]
    public void Reset_Rollback_Failure_Enters_Untitled_Dirty()
    {
        var (coordinator, shell, session, path) = NewCoordinator();
        coordinator.SetCurrentDocumentForTest(DocumentWithState("""{"zoom":7}"""), path);
        session.SetWorkspace(path);
        shell.RebuildHandler = _ => throw new InvalidOperationException("apply boom");
        var commits = new List<string?>();
        coordinator.WorkspacePathCommitted += commits.Add;

        var result = coordinator.ResetCurrentLayout(owner: null);

        result.Ok.Should().BeFalse();
        session.CurrentPath.Should().BeNull();
        session.IsDirty.Should().BeTrue();
        // Ruling P19：双失败已按部分恢复放弃旧身份，Finalize 不会运行；
        // 必须提交 null，否则壳继续显示已被放弃的路径。
        commits.Should().ContainSingle().Which.Should().BeNull(
            "重置与回滚双失败后壳身份必须清空");
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
    }

    // ---------- Task 11: Closing 管道（恰好一次、三向提示、收尾写入） ----------

    [Fact]
    public void Clean_Exit_Still_Runs_Final_Writes()
    {
        var (coordinator, shell, _, _) = NewCoordinator();
        var log = new List<string>();
        var hooks = new WorkspaceClosingHooks(
            () => { log.Add("risks"); return true; },
            () => { log.Add("draft"); return true; },
            () => { log.Add("final"); });

        var decision = coordinator.HandleClosing(null, hooks);

        decision.Should().Be(WorkspaceClosingDecision.Exit);
        log.Should().Equal("risks", "draft", "final");
        coordinator.State.Should().Be(WorkspaceOperation.Closing,
            "提交后保持 Closing，WPF 才能真正关闭窗口");
    }

    [Fact]
    public void Exit_After_Workspace_Save_Has_No_Cancel_Branch()
    {
        var (coordinator, shell, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        session.MarkDirty();
        var log = new List<string>();
        var prompt = new ScriptedClosePrompt(WorkspaceCloseChoice.Save, () => log.Add("workspace-prompt"));
        coordinator = coordinator.WithClosePrompt(prompt);
        shell.Capture = () =>
        {
            log.Add("capture");
            return new WorkspaceDockTree(null, null, [], null);
        };

        var decision = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => { log.Add("risks"); return true; },
            () => { log.Add("draft"); return true; },
            () => log.Add("final")));

        decision.Should().Be(WorkspaceClosingDecision.Exit);
        log.Should().Equal("risks", "draft", "workspace-prompt", "capture", "final");
    }

    [Fact]
    public void Closing_Acquired_Before_Prompts_And_Released_On_Cancel()
    {
        var (coordinator, _, _, _) = NewCoordinator();
        var stateAtPrompt = WorkspaceOperation.Idle;

        var decision = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => { stateAtPrompt = coordinator.State; return false; },
            () => true, () => { }));

        decision.Should().Be(WorkspaceClosingDecision.Stay);
        stateAtPrompt.Should().Be(WorkspaceOperation.Closing);
        coordinator.State.Should().Be(WorkspaceOperation.Idle, "取消必须释放 attempt");
    }

    [Fact]
    public void Nested_Close_Before_Commit_Is_Rejected_Without_Prompts()
    {
        var (coordinator, _, _, _) = NewCoordinator();
        var prompts = 0;
        var nestedDecision = WorkspaceClosingDecision.Exit;

        var outer = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () =>
            {
                prompts++;
                nestedDecision = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
                    () => { prompts++; return true; },
                    () => { prompts++; return true; },
                    () => prompts++));
                return true;
            },
            () => true, () => { }));

        outer.Should().Be(WorkspaceClosingDecision.Exit);
        nestedDecision.Should().Be(WorkspaceClosingDecision.Stay);
        prompts.Should().Be(1, "嵌套 Close 在提交前必须零提示直接拒绝");
    }

    [Fact]
    public void Nested_Close_During_ClosingSave_Is_Rejected_Without_Prompts()
    {
        var (coordinator, shell, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        session.MarkDirty();
        coordinator = coordinator.WithClosePrompt(new ScriptedClosePrompt(WorkspaceCloseChoice.Save));
        shell.Capture = () =>
        {
            var nested = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
                () => throw new InvalidOperationException("nested must not prompt"),
                () => throw new InvalidOperationException("nested must not prompt"),
                () => throw new InvalidOperationException("nested must not prompt")));
            nested.Should().Be(WorkspaceClosingDecision.Stay);
            return new WorkspaceDockTree(null, null, [], null);
        };

        var decision = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => true, () => true, () => { }));

        decision.Should().Be(WorkspaceClosingDecision.Exit,
            "Saving 子阶段结束后仍能正常退出");
    }

    [Fact]
    public void Nested_Dispatcher_Close_After_Save_Still_Exits()
    {
        var (coordinator, _, _, _) = NewCoordinator();
        var prompts = 0;
        coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => { prompts++; return true; }, () => true, () => { })).Should()
            .Be(WorkspaceClosingDecision.Exit);

        var second = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => { prompts++; return true; }, () => { prompts++; return true; }, () => prompts++));

        second.Should().Be(WorkspaceClosingDecision.Exit);
        prompts.Should().Be(1, "提交后的继续关闭不得重跑确认/收尾");
    }

    [Fact]
    public void Cancel_After_Nested_Close_Leaves_No_Dangling_Attempt()
    {
        var (coordinator, _, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        session.MarkDirty();
        coordinator = coordinator.WithClosePrompt(new ScriptedClosePrompt(WorkspaceCloseChoice.Cancel));

        var nested = WorkspaceClosingDecision.Exit;
        var cancelled = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () =>
            {
                nested = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
                    () => throw new InvalidOperationException("nested must not prompt"),
                    () => throw new InvalidOperationException("nested must not prompt"),
                    () => throw new InvalidOperationException("nested must not prompt")));
                return false; // 外层风险确认取消
            },
            () => true, () => { }));

        nested.Should().Be(WorkspaceClosingDecision.Stay, "嵌套 Close 在提交前必须被静默拒绝");
        cancelled.Should().Be(WorkspaceClosingDecision.Stay);
        coordinator.State.Should().Be(WorkspaceOperation.Idle);

        coordinator = coordinator.WithClosePrompt(new ScriptedClosePrompt(WorkspaceCloseChoice.Discard));
        var retried = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => true, () => true, () => { }));

        retried.Should().Be(WorkspaceClosingDecision.Exit, "取消后再次关闭能重新走确认，不被旧 attempt 卡住");
    }

    [Fact]
    public void FinalWrite_Failure_Still_Exits_Without_Repeating_FinalWrites()
    {
        var (coordinator, _, _, _) = NewCoordinator();
        var finalWrites = 0;

        var first = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => true, () => true,
            () => { finalWrites++; throw new InvalidOperationException("hil write boom"); }));
        var second = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => throw new InvalidOperationException("must not rerun"),
            () => throw new InvalidOperationException("must not rerun"),
            () => finalWrites++));

        first.Should().Be(WorkspaceClosingDecision.Exit);
        second.Should().Be(WorkspaceClosingDecision.Exit);
        finalWrites.Should().Be(1, "收尾异常被捕获记录后继续退出，且不得重跑收尾");
    }

    [Fact]
    public void Prompts_Order_Is_ExitRisks_Then_ScriptDraft_Then_WorkspaceSave()
    {
        var (coordinator, _, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        session.MarkDirty();
        var log = new List<string>();
        coordinator = coordinator.WithClosePrompt(
            new ScriptedClosePrompt(WorkspaceCloseChoice.Discard, () => log.Add("workspace")));

        coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => { log.Add("risks"); return true; },
            () => { log.Add("draft"); return true; },
            () => log.Add("final")));

        log.Should().Equal("risks", "draft", "workspace", "final");
    }

    [Fact]
    public void Closing_NonIdle_Is_Rejected_Before_Other_Prompts()
    {
        var (coordinator, _, _, _) = NewCoordinator();
        coordinator.SetStateForTest(WorkspaceOperation.Preparing);
        var prompts = 0;

        var decision = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => { prompts++; return true; }, () => { prompts++; return true; }, () => prompts++));

        decision.Should().Be(WorkspaceClosingDecision.Stay);
        prompts.Should().Be(0);
    }

    [Fact]
    public void Save_Then_Close_Allowed()
    {
        var (coordinator, shell, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        session.MarkDirty();
        shell.Capture = () => new WorkspaceDockTree(null, null, [], null);

        coordinator.SaveCore().Ok.Should().BeTrue();
        coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => true, () => true, () => { }))
            .Should().Be(WorkspaceClosingDecision.Exit, "Saving 完成后必须回 Idle，关闭才能继续");
    }

    [Fact]
    public void Closing_Cancel_Returns_Idle()
    {
        var (coordinator, _, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        session.MarkDirty();
        coordinator = coordinator.WithClosePrompt(new ScriptedClosePrompt(WorkspaceCloseChoice.Cancel));

        var decision = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => true, () => true, () => { }));

        decision.Should().Be(WorkspaceClosingDecision.Stay);
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
        File.Exists(path).Should().BeFalse("取消不得写 workspace");
    }

    [Fact]
    public void SaveCore_During_Closing_Succeeds_And_Continues_Exit()
    {
        var (coordinator, shell, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        session.MarkDirty();
        shell.Capture = () => new WorkspaceDockTree(null, null, [], null);
        coordinator = coordinator.WithClosePrompt(new ScriptedClosePrompt(WorkspaceCloseChoice.Save));

        var decision = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => true, () => true, () => { }));

        decision.Should().Be(WorkspaceClosingDecision.Exit);
        File.Exists(path).Should().BeTrue("Closing 子阶段保存必须真正写盘");
        session.IsDirty.Should().BeFalse();
    }

    [Fact]
    public void SaveCore_During_Closing_Failure_Returns_Idle()
    {
        var (coordinator, _, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        session.MarkDirty();
        Directory.CreateDirectory(path);
        coordinator = coordinator.WithClosePrompt(new ScriptedClosePrompt(WorkspaceCloseChoice.Save));

        var decision = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => true, () => true, () => { }));

        decision.Should().Be(WorkspaceClosingDecision.Stay);
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
        session.IsDirty.Should().BeTrue();
    }

    // ---------- Task 11 review round 1: 钩子异常不得悬挂 attempt ----------

    [Fact]
    public void Throwing_ExitRisk_Hook_Cancels_Close_And_Can_Retry()
    {
        var (coordinator, _, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        session.MarkDirty();

        var first = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => throw new InvalidOperationException("risk boom"),
            () => true, () => { }));

        first.Should().Be(WorkspaceClosingDecision.Stay);
        coordinator.State.Should().Be(WorkspaceOperation.Idle, "异常也必须释放 attempt");
        session.IsDirty.Should().BeTrue();
        File.Exists(path).Should().BeFalse("取消不得写 workspace");

        var retried = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => true, () => true, () => { }));

        retried.Should().Be(WorkspaceClosingDecision.Exit, "异常取消后不得留下悬挂 attempt");
    }

    [Fact]
    public void Throwing_ScriptDraft_Hook_Cancels_Close_And_Can_Retry()
    {
        var (coordinator, _, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        session.MarkDirty();

        var first = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => true,
            () => throw new InvalidOperationException("draft boom"),
            () => { }));

        first.Should().Be(WorkspaceClosingDecision.Stay);
        coordinator.State.Should().Be(WorkspaceOperation.Idle, "异常也必须释放 attempt");
        session.IsDirty.Should().BeTrue();
        File.Exists(path).Should().BeFalse("取消不得写 workspace");

        var retried = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => true, () => true, () => { }));

        retried.Should().Be(WorkspaceClosingDecision.Exit, "异常取消后不得留下悬挂 attempt");
    }

    [Fact]
    public void Throwing_ClosePrompt_Cancels_Close_And_Can_Retry()
    {
        var (coordinator, _, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        session.MarkDirty();
        coordinator = coordinator.WithClosePrompt(new ThrowOnceClosePrompt(WorkspaceCloseChoice.Discard));

        var first = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => true, () => true, () => { }));

        first.Should().Be(WorkspaceClosingDecision.Stay);
        coordinator.State.Should().Be(WorkspaceOperation.Idle, "prompt 异常按取消处理并释放 attempt");
        session.IsDirty.Should().BeTrue();
        File.Exists(path).Should().BeFalse("取消不得写 workspace");

        var retried = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => true, () => true, () => { }));

        retried.Should().Be(WorkspaceClosingDecision.Exit, "prompt 异常后不得留下悬挂 attempt");
        File.Exists(path).Should().BeFalse("重试选择 Discard，仍不得写 workspace");
    }

    // ---------- Task 11 review round 1: Closing 保存子阶段的取消窗口 ----------

    [Fact]
    public void Cancelled_Closing_Save_Leaves_CurrentDocument_And_Session_Untouched()
    {
        var (coordinator, shell, session, path) = NewCoordinator();
        coordinator = coordinator.WithClosePrompt(new ScriptedClosePrompt(WorkspaceCloseChoice.Save));
        var document = DocumentWithState("""{"zoom":7}""");
        coordinator.SetCurrentDocumentForTest(document, path);
        session.MarkDirty();
        var revision = session.Revision;
        var before = coordinator.CurrentDocument;

        // Capture 在 BuildDocument 内、_store.Save 之前执行；此时取消 attempt token，
        // 只有 SaveCore 的写盘前 token 检查能阻止文件写入与身份清脏。
        shell.Capture = () =>
        {
            coordinator.CancelClosingForTest();
            return new WorkspaceDockTree(null, null, [], null);
        };

        var decision = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => true, () => true, () => { }));

        decision.Should().Be(WorkspaceClosingDecision.Stay, "Closing 保存子阶段取消必须取消关闭");
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
        coordinator.ClosingTokenForTest.Should().BeNull("取消后不得留下悬挂 attempt");
        session.IsDirty.Should().BeTrue("取消的保存不得清脏");
        session.Revision.Should().Be(revision, "取消的保存不得推进会话代数");
        session.CurrentPath.Should().Be(path, "取消的保存不得改变身份");
        coordinator.CurrentDocument.Should().BeSameAs(before, "取消的保存不得替换内存底座");
        File.Exists(path).Should().BeFalse("取消的保存不得写盘");
    }

    // ---------- Task 15: 非 Idle 命令拒绝与 New 的资源文件保护 ----------

    [Theory]
    [InlineData(WorkspaceOperation.Preparing)]
    [InlineData(WorkspaceOperation.AwaitingResourceChoices)]
    [InlineData(WorkspaceOperation.TearingDown)]
    [InlineData(WorkspaceOperation.Restoring)]
    [InlineData(WorkspaceOperation.Saving)]
    [InlineData(WorkspaceOperation.Closing)]
    public async Task NonIdle_Rejects_New_Open_Save_SaveAs_Closing(WorkspaceOperation state)
    {
        var (coordinator, _, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        coordinator.SetStateForTest(state);

        coordinator.SaveCore().Ok.Should().BeFalse();
        coordinator.SaveAsCore(path + ".x").Ok.Should().BeFalse();
        (await coordinator.OpenAsync("anything", null)).Ok.Should().BeFalse();
        (await coordinator.NewAsync(null)).Ok.Should().BeFalse();
        coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => throw new InvalidOperationException("must not prompt"),
            () => throw new InvalidOperationException("must not prompt"),
            () => throw new InvalidOperationException("must not prompt")))
            .Should().Be(WorkspaceClosingDecision.Stay);
    }

    [Fact]
    public async Task New_Does_Not_Delete_Resource_Files()
    {
        var (coordinator, shell, session, path) = NewCoordinator();
        var resource = Path.Combine(Path.GetDirectoryName(path)!, "a.dbc");
        File.WriteAllText(resource, "dbc");
        session.SetWorkspace(path);
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));

        var result = await coordinator.NewAsync(null);

        result.Ok.Should().BeTrue();
        File.Exists(resource).Should().BeTrue("新建工作区不删除任何资源文件");
        session.CurrentPath.Should().BeNull();
    }

    // ---------- Task 7: 资源恢复决策、staging 与保存 overlay ----------

    [Fact]
    public void AwaitingResourceChoices_Does_Not_Mark_Dirty_Or_Advance_Revision()
    {
        var (coordinator, _, session, _) = NewCoordinator();
        coordinator.SetStateForTest(WorkspaceOperation.AwaitingResourceChoices);
        var revision = session.Revision;

        coordinator.MarkLayoutDirty();

        session.Revision.Should().Be(revision);
        session.IsDirty.Should().BeFalse();
    }

    [Fact]
    public async Task Open_With_Resources_Requires_RecoveryHost()
    {
        var document = DocumentWithState("""{"zoom":1}""") with
        {
            Resources = new JsonArray(new JsonObject { ["id"] = "r1", ["kind"] = "asc", ["path"] = "a.asc" }),
        };
        var (coordinator, _, _, path) = NewCoordinator(document);

        var result = await coordinator.OpenAsync(path, null);

        result.Ok.Should().BeFalse();
        result.Error.Should().Be(WorkspaceLoadError.IoError);
        result.Message.Should().Contain("恢复宿主未配置");
    }

    [Fact]
    public async Task Open_With_Resources_Requires_ContentHasher()
    {
        var document = DocumentWithState("""{"zoom":1}""") with
        {
            Resources = new JsonArray(new JsonObject { ["id"] = "r1", ["kind"] = "asc", ["path"] = "a.asc" }),
        };
        var (coordinator, _, _, path) = NewCoordinator(document);
        var withHost = coordinator.WithRecoveryForTest(new FailingHost(), null, null);

        var result = await withHost.OpenAsync(path, null);

        result.Ok.Should().BeFalse();
        result.Message.Should().Contain("内容哈希器未配置");
    }

    [Fact]
    public async Task ResourceChoice_Cancel_Leaves_Old_Identity_And_Does_Not_Teardown()
    {
        var document = DocumentWithState("""{"zoom":1}""") with
        {
            Resources = new JsonArray(new JsonObject
            {
                ["id"] = "r1", ["kind"] = "asc", ["path"] = "a.asc", ["pathKind"] = "relative",
            }),
            SessionBindings = new JsonArray(new JsonObject
            {
                ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
                ["sourceDomain"] = "TraceViewer",
                ["persistedSourceId"] = "src:11111111-1111-1111-1111-111111111111",
            }),
        };
        var source = WriteDocument(document);
        var (coordinator, shell, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        var withDeps = coordinator.WithRecoveryForTest(
            new FailingHost(), new CancellingChoicePrompt(), new Sha256WorkspaceContentHasher());

        var result = await withDeps.OpenAsync(source, null);

        result.Ok.Should().BeFalse();
        result.Message.Should().Be("已取消");
        session.CurrentPath.Should().Be(path, "取消决策不得触碰旧身份");
        shell.Events.Should().NotContain("close:trace", "决策阶段仍在 teardown 之前");
        withDeps.State.Should().Be(WorkspaceOperation.Idle);
    }

    [Fact]
    public async Task Commit_Post_Swap_State_Failure_Enters_PartialRestore()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var document = DocumentWithState("""{"zoom":1}""") with
        {
            Resources = new JsonArray(new JsonObject
            {
                ["id"] = "r1", ["kind"] = "asc", ["path"] = "a.asc", ["pathKind"] = "relative",
            }),
            SessionBindings = new JsonArray(new JsonObject
            {
                ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
                ["sourceDomain"] = "TraceViewer",
                ["persistedSourceId"] = "src:11111111-1111-1111-1111-111111111111",
            }),
        };
        store.Save(document, path);
        var before = File.ReadAllBytes(path);

        var shell = new TestWorkspaceShellAdapter();
        shell.Views.AddRange([
            new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible),
            new WorkspaceLiveView("traceviewer", "traceviewer", ViewInstanceState.Visible),
        ]);
        var session = new WorkspaceSession();
        var host = new FailingHost { FailOnCommit = true };
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), session, shell, new AlwaysSavePrompt(),
            new RecordingRecent(), NullLogger<WorkspaceCoordinator>.Instance,
            host, new SkipAllChoicePrompt(), new Sha256WorkspaceContentHasher());

        var result = await coordinator.OpenAsync(path, null);

        result.Ok.Should().BeFalse();
        result.Message.Should().Contain("部分恢复");
        result.Warnings.Should().Contain("CommitFailed");
        session.IsDirty.Should().BeTrue();
        session.CurrentPath.Should().BeNull();
        coordinator.CurrentDocument.Should().NotBeNull();
        coordinator.IsPartialRestore.Should().BeTrue();
        File.ReadAllBytes(path).Should().Equal(before, "打开失败不得改写原工作区文件");
        host.CommitCalls.Should().Be(1);
        var stagesAfterOpen = host.StageCalls;
        stagesAfterOpen.Should().Be(2, "初始 staging + 决策后重新 staging；commit 之后不得再加载");

        // 部分恢复仍保留原始未恢复项，且后续保存不得再触发 staging/加载。
        var target = Path.Combine(dir.FullName, "partial.pcworkspace.json");
        coordinator.SaveAsCore(target).Ok.Should().BeTrue();
        host.StageCalls.Should().Be(stagesAfterOpen, "commit 之后保存不得再触发 staging/加载");
        var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(target).Document!;
        saved.Resources.Should().ContainSingle()
            .Which["id"]!.GetValue<string>().Should().Be("r1");
        saved.SessionBindings.Should().ContainSingle()
            .Which["persistedSourceId"]!.GetValue<string>()
            .Should().Be("src:11111111-1111-1111-1111-111111111111");
    }

    [Fact]
    public void Ordinary_Save_Does_Not_Modify_Resource_Files()
    {
        var (coordinator, _, session, path) = NewCoordinator();
        var resource = Path.Combine(Path.GetDirectoryName(path)!, "a.dbc");
        File.WriteAllText(resource, "payload");
        var before = File.ReadAllBytes(resource);
        var document = DocumentWithState("""{"zoom":1}""") with
        {
            Resources = new JsonArray(new JsonObject
            {
                ["id"] = "r1", ["kind"] = "dbc", ["path"] = "a.dbc", ["pathKind"] = "relative",
            }),
        };
        coordinator.SetCurrentDocumentForTest(document, path);
        session.SetWorkspace(path);

        var result = coordinator.SaveCore();

        result.Ok.Should().BeTrue(result.Message);
        File.ReadAllBytes(resource).Should().Equal(before);
    }

    [Fact]
    public async Task Open_With_Resources_Then_Save_And_Reload_Preserves_Resources_And_Bindings()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var document = DocumentWithState("""{"zoom":1}""") with
        {
            Resources = new JsonArray(new JsonObject
            {
                ["id"] = "r1", ["kind"] = "asc", ["path"] = "a.asc", ["pathKind"] = "relative",
                ["role"] = "primary",
            }),
            SessionBindings = new JsonArray(new JsonObject
            {
                ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
                ["sourceDomain"] = "TraceViewer",
                ["persistedSourceId"] = "src:11111111-1111-1111-1111-111111111111",
                ["displayName"] = "Logging",
            }),
        };
        store.Save(document, path);

        var shell = new TestWorkspaceShellAdapter();
        var session = new WorkspaceSession();
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), session, shell, new AlwaysSavePrompt(),
            new RecordingRecent(), NullLogger<WorkspaceCoordinator>.Instance,
            new FailingHost(), new SkipAllChoicePrompt(), new Sha256WorkspaceContentHasher());
        // binding 指向 traceviewer；视图必须继续是 live，否则保存投影会按“用户关闭”丢弃，
        // 写出的 sessionBindings 将引用不存在的视图而无法二次加载。
        shell.Views.AddRange([
            new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible),
            new WorkspaceLiveView("traceviewer", "traceviewer", ViewInstanceState.Visible),
        ]);

        var opened = await coordinator.OpenAsync(path, null);
        opened.Ok.Should().BeTrue(opened.Message);
        var saved = await coordinator.SaveCoreAsync();
        saved.Ok.Should().BeTrue(saved.Message);

        var reloaded = new WorkspaceStore(new WorkspaceFileStore()).Load(path).Document!;
        reloaded.Resources.Should().ContainSingle()
            .Which["id"]!.GetValue<string>().Should().Be("r1");
        reloaded.Resources[0]!["path"]!.GetValue<string>().Should().Be("a.asc");
        reloaded.Resources[0]!["role"]!.GetValue<string>().Should().Be("primary");
        reloaded.SessionBindings.Should().ContainSingle()
            .Which["persistedSourceId"]!.GetValue<string>()
            .Should().Be("src:11111111-1111-1111-1111-111111111111");
        reloaded.SessionBindings[0]!["displayName"]!.GetValue<string>().Should().Be("Logging");
    }

    [Fact]
    public async Task UseAsNew_Migration_Rewrites_Binding_Once_And_Saves_Without_Duplicates()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var document = DocumentWithState("""{"zoom":1}""") with
        {
            Resources = new JsonArray(new JsonObject
            {
                ["id"] = "r1", ["kind"] = "asc", ["path"] = "a.asc", ["pathKind"] = "relative",
            }),
            SessionBindings = new JsonArray(new JsonObject
            {
                ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
                ["sourceDomain"] = "TraceViewer",
                ["persistedSourceId"] = "src:11111111-1111-1111-1111-111111111111",
                ["customField"] = "keep-me",
            }),
        };
        store.Save(document, path);

        var shell = new TestWorkspaceShellAdapter();
        var session = new WorkspaceSession();
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), session, shell, new AlwaysSavePrompt(),
            new RecordingRecent(), NullLogger<WorkspaceCoordinator>.Instance,
            new FailingHost(), new UseAsNewChoicePrompt("r1"), new Sha256WorkspaceContentHasher());
        shell.Views.AddRange([
            new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible),
            new WorkspaceLiveView("traceviewer", "traceviewer", ViewInstanceState.Visible),
        ]);

        var opened = await coordinator.OpenAsync(path, null);
        opened.Ok.Should().BeTrue(opened.Message);

        var migratedId = coordinator.CurrentDocument!.SessionBindings.Single()!
            ["persistedSourceId"]!.GetValue<string>();
        migratedId.Should().StartWith("src:")
            .And.NotBe("src:11111111-1111-1111-1111-111111111111");
        session.IsDirty.Should().BeTrue(
            "UseAsNew 迁移必须保持脏，等待下一次保存落盘");
        session.Revision.Should().Be(2,
            "BeginPartialSwitch 一次 + 身份 commit 后的迁移脏标记一次（不得在 teardown 前重复）");

        coordinator.SaveCore().Ok.Should().BeTrue();
        var reloaded = new WorkspaceStore(new WorkspaceFileStore()).Load(path).Document!;
        reloaded.SessionBindings.Should().ContainSingle(
            "UseAsNew 迁移后保存不得同时写出旧/新两个 binding");
        reloaded.SessionBindings[0]!["persistedSourceId"]!.GetValue<string>().Should().Be(migratedId);
        reloaded.SessionBindings[0]!["customField"]!.GetValue<string>()
            .Should().Be("keep-me", "迁移必须保留未知字段");
    }

    [Fact]
    public async Task Open_With_Healthy_Resource_Skips_Choices_And_Commits()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var resourcePath = Path.Combine(dir.FullName, "a.dbc");
        File.WriteAllText(resourcePath, "payload");
        var fingerprint = await new Sha256WorkspaceContentHasher().ComputeAsync(resourcePath);
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var document = ValidDocument() with
        {
            Resources = new JsonArray(new JsonObject
            {
                ["id"] = "r1", ["kind"] = "dbc", ["path"] = "a.dbc",
                ["pathKind"] = "relative", ["fingerprint"] = fingerprint,
            }),
        };
        store.Save(document, path);

        var shell = new TestWorkspaceShellAdapter();
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        var host = new FailingHost();
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), new WorkspaceSession(), shell,
            new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance,
            host, new ThrowIfAskedChoicePrompt(), new Sha256WorkspaceContentHasher());

        var result = await coordinator.OpenAsync(path, null);

        result.Ok.Should().BeTrue(result.Message);
        host.CommitCalls.Should().Be(1, "无需决策时必须在 teardown 后提交 staging");
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
    }

    [Fact]
    public void Save_Prunes_Bindings_And_OwnerViews_For_Removed_View()
    {
        var (coordinator, shell, session, path) = NewCoordinator();
        var document = DocumentWithState("""{"zoom":1}""") with
        {
            Resources = new JsonArray(new JsonObject
            {
                ["id"] = "r1", ["kind"] = "asc", ["path"] = "a.asc", ["pathKind"] = "relative",
                ["ownerViews"] = new JsonArray("traceviewer"),
            }),
            SessionBindings = new JsonArray(new JsonObject
            {
                ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
                ["sourceDomain"] = "TraceViewer",
                ["persistedSourceId"] = "src:11111111-1111-1111-1111-111111111111",
            }),
        };
        coordinator.SetCurrentDocumentForTest(document, path);
        session.SetWorkspace(path);
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.Removed.Add("traceviewer"); // 用户显式关闭了绑定视图
        shell.Capture = () => new WorkspaceDockTree(
            DockNodeJson.Write(new DockLeaf("trace")), "trace", [], null);

        var result = coordinator.SaveCore();

        result.Ok.Should().BeTrue(result.Message);
        var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(path);
        saved.Error.Should().BeNull("保存的文档必须能被自己的加载器接受，不得写出悬空引用");
        saved.Document.Should().NotBeNull();
        saved.Document!.SessionBindings.Should().BeEmpty(
            "指向已关闭视图的 binding 必须删除");
        var resource = saved.Document.Resources.Single()!;
        resource["id"]!.GetValue<string>().Should().Be("r1");
        ((JsonArray)resource["ownerViews"]!).Should().BeEmpty(
            "失效 ownerView 必须过滤，但资源本身保留");
    }

    [Fact]
    public async Task UseAsNew_Teardown_Failure_Leaves_Session_Untouched()
    {
        var document = DocumentWithState("""{"zoom":1}""") with
        {
            Resources = new JsonArray(new JsonObject
            {
                ["id"] = "r1", ["kind"] = "asc", ["path"] = "a.asc", ["pathKind"] = "relative",
            }),
            SessionBindings = new JsonArray(new JsonObject
            {
                ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
                ["sourceDomain"] = "TraceViewer",
                ["persistedSourceId"] = "src:11111111-1111-1111-1111-111111111111",
            }),
        };
        var source = WriteDocument(document);
        var (coordinator, shell, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        shell.StopAll = _ => throw new IOException("stop failed");
        var withDeps = coordinator.WithRecoveryForTest(
            new FailingHost(), new UseAsNewChoicePrompt("r1"), new Sha256WorkspaceContentHasher());

        var result = await withDeps.OpenAsync(source, null);

        result.Ok.Should().BeFalse();
        result.Message.Should().Contain("stop failed");
        session.CurrentPath.Should().Be(path);
        session.IsDirty.Should().BeFalse("teardown 前失败不得因迁移决策置脏");
        session.Revision.Should().Be(0);
    }

    [Fact]
    public async Task UseAsNew_Then_SaveAsync_Reuses_Migrated_Id_And_Reopen_Does_Not_Reprompt()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var ascPath = Path.Combine(dir.FullName, "trace.asc");
        File.WriteAllText(ascPath, "payload");
        var hasher = new Sha256WorkspaceContentHasher();
        var fingerprint = await hasher.ComputeAsync(ascPath);
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var document = DocumentWithState("""{"zoom":1}""") with
        {
            Resources = new JsonArray(new JsonObject
            {
                ["id"] = "r1", ["kind"] = "asc", ["path"] = "trace.asc", ["pathKind"] = "relative",
            }),
            SessionBindings = new JsonArray(new JsonObject
            {
                ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
                ["sourceDomain"] = "TraceViewer",
                ["persistedSourceId"] = "src:11111111-1111-1111-1111-111111111111",
            }),
        };
        store.Save(document, path);

        var shell = new TestWorkspaceShellAdapter();
        shell.Views.AddRange([
            new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible),
            new WorkspaceLiveView("traceviewer", "traceviewer", ViewInstanceState.Visible),
        ]);
        var session = new WorkspaceSession();
        var host = new FailingHost
        {
            LiveSources =
            [
                new WorkspaceLiveSource(WorkspaceSourceDomain.TraceViewer, "traceviewer",
                    "runtime-1", "bundle-live", fingerprint, 0, "Trace", null, ascPath),
            ],
        };
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), session, shell, new AlwaysSavePrompt(),
            new RecordingRecent(), NullLogger<WorkspaceCoordinator>.Instance,
            host, new UseAsNewChoicePrompt("r1"), hasher);

        var opened = await coordinator.OpenAsync(path, null);
        opened.Ok.Should().BeTrue(opened.Message);
        var migratedId = coordinator.CurrentDocument!.SessionBindings.Single()!
            ["persistedSourceId"]!.GetValue<string>();

        var saved = await coordinator.SaveCoreAsync();
        saved.Ok.Should().BeTrue(saved.Message);

        var reloaded = new WorkspaceStore(new WorkspaceFileStore()).Load(path).Document!;
        reloaded.SessionBindings.Should().ContainSingle(
            "异步投影必须复用迁移后的身份，不得为同一源再分配一个 binding");
        var binding = reloaded.SessionBindings[0]!;
        binding["persistedSourceId"]!.GetValue<string>().Should().Be(migratedId);
        binding["bundleSourceId"]!.GetValue<string>().Should().Be("bundle-live");
        binding["sourceFingerprint"]!.GetValue<string>().Should().Be(fingerprint);

        // 重新打开：资源健康 + locator 命中，不需要任何决策提示。
        host.InspectionFactory = _ => new WorkspaceRecoveryInspection(
            new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>
            {
                [$"binding:TraceViewer:{migratedId}"] =
                    [new WorkspaceLocatorCandidate("runtime-1", "bundle-live", fingerprint, 0)],
            },
            new Dictionary<string, TraceSessionBundleDto>(),
            new Dictionary<string, string>());
        var reopen = coordinator.WithRecoveryForTest(
            host, new ThrowIfAskedChoicePrompt(), hasher);

        var reopened = await reopen.OpenAsync(path, null);

        reopened.Ok.Should().BeTrue(reopened.Message);
    }

    [Fact]
    public async Task PartialRestore_SaveAsAsync_Projects_Live_Sources_Relative_To_Target()
    {
        // 深度不对称：旧工作区在 ...\proj\ws.json，live 源在兄弟目录 ...\logs\trace.asc，
        // 目标在共同根 ...\saved.pcworkspace.json。投影与 Store 重写必须共用同一旧基准，
        // 否则目标相对路径会被按旧目录二次重写（旧测试的同深度目录会掩盖该错误）。
        var root = Directory.CreateTempSubdirectory();
        var projDir = Directory.CreateDirectory(Path.Combine(root.FullName, "proj")).FullName;
        var source = Path.Combine(projDir, "ws.pcworkspace.json");
        new WorkspaceStore(new WorkspaceFileStore()).Save(ValidDocument(), source).Ok
            .Should().BeTrue();

        var logsDir = Directory.CreateDirectory(Path.Combine(root.FullName, "logs")).FullName;
        var ascPath = Path.Combine(logsDir, "trace.asc");
        File.WriteAllText(ascPath, "payload");
        var hasher = new Sha256WorkspaceContentHasher();
        var fingerprint = await hasher.ComputeAsync(ascPath);

        var target = Path.Combine(root.FullName, "saved.pcworkspace.json");

        var shell = new TestWorkspaceShellAdapter();
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.Apply = _ => throw new InvalidOperationException("skeleton boom");
        var host = new FailingHost
        {
            LiveSources =
            [
                new WorkspaceLiveSource(WorkspaceSourceDomain.TraceViewer, "trace",
                    "runtime-1", "bundle-1", fingerprint, 0, "Trace", null, ascPath),
            ],
        };
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var session = new WorkspaceSession();
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), session, shell, new AlwaysSavePrompt(),
            new RecordingRecent(), NullLogger<WorkspaceCoordinator>.Instance,
            host, null, hasher);

        var opened = await coordinator.OpenAsync(source, null);
        opened.Ok.Should().BeFalse("骨架失败进入部分恢复");
        session.CurrentPath.Should().BeNull();

        var saved = await coordinator.SaveAsCoreAsync(target);

        saved.Ok.Should().BeTrue(saved.Message);
        var reloaded = store.Load(target).Document!;
        var resource = reloaded.Resources.Single()!;
        var storedPath = resource["path"]!.GetValue<string>();
        resource["pathKind"]!.GetValue<string>().Should().Be("relative");
        storedPath.Should().Be(Path.Combine("logs", "trace.asc"),
            "目标相对路径只能由 Store 按旧基准重写一次");
        Path.GetFullPath(Path.Combine(root.FullName, storedPath)).Should().Be(
            Path.GetFullPath(ascPath), "保存后的相对路径必须解析回真实 live 源");
        resource["fingerprint"]!.GetValue<string>().Should().Be(fingerprint);
        reloaded.SessionBindings.Single()!["bundleSourceId"]!.GetValue<string>().Should().Be("bundle-1");
        session.CurrentPath.Should().Be(target);
    }

    [Fact]
    public async Task SaveCoreAsync_CaptureFailure_Zero_Writes_Keeps_Dirty_And_Identity()
    {
        var (coordinator, _, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        session.MarkDirty();
        var revision = session.Revision;
        var host = new FailingHost { CaptureError = new InvalidOperationException("hash boom") };
        var withDeps = coordinator.WithRecoveryForTest(
            host, null, new Sha256WorkspaceContentHasher());

        var result = await withDeps.SaveCoreAsync();

        result.Ok.Should().BeFalse();
        result.Error.Should().Be(WorkspaceSaveError.CaptureFailed);
        result.Message.Should().Contain("hash boom");
        File.Exists(path).Should().BeFalse("捕获失败必须零写盘");
        session.IsDirty.Should().BeTrue();
        session.Revision.Should().Be(revision);
        session.CurrentPath.Should().Be(path);
        withDeps.State.Should().Be(WorkspaceOperation.Idle);
    }

    [Fact]
    public async Task SaveAsync_Busy_Does_Not_Ask_For_Path()
    {
        var (coordinator, _, _, _) = NewCoordinator();
        coordinator.SetStateForTest(WorkspaceOperation.Saving);
        var asked = 0;

        var result = await coordinator.SaveAsync(() =>
        {
            asked++;
            return "x.pcworkspace.json";
        });

        result.Ok.Should().BeFalse();
        asked.Should().Be(0, "非 Idle 时不得先弹保存对话框再拒绝保存");
    }

    [Fact]
    public async Task SaveCoreAsync_Invalid_Live_Source_Path_Maps_To_CaptureFailed()
    {
        var (coordinator, _, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        session.MarkDirty();
        var host = new FailingHost
        {
            // Path.GetFullPath 对含 NUL 的路径抛 ArgumentException；它和 IOException
            // 一样属于捕获失败，必须走结构化结果而不是从异步保存裸抛。
            LiveSources =
            [
                new WorkspaceLiveSource(WorkspaceSourceDomain.TraceViewer, "trace",
                    "runtime-1", null, null, 0, "Trace", null, "bad\0path"),
            ],
        };
        var withDeps = coordinator.WithRecoveryForTest(
            host, null, new Sha256WorkspaceContentHasher());

        var result = await withDeps.SaveCoreAsync();

        result.Ok.Should().BeFalse();
        result.Error.Should().Be(WorkspaceSaveError.CaptureFailed);
        result.Message.Should().Contain("path");
        withDeps.HasCapturedProjectionForTest.Should().BeFalse(
            "捕获失败不得留下部分投影");
        File.Exists(path).Should().BeFalse("捕获失败必须零写盘");
        session.IsDirty.Should().BeTrue();
    }

    [Fact]
    public async Task SaveAsAsync_Failed_Write_Clears_Captured_Projection_And_Keeps_Overlay()
    {
        var (coordinator, _, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        var document = DocumentWithState("""{"zoom":1}""") with
        {
            Resources = new JsonArray(new JsonObject
            {
                ["id"] = "r1", ["kind"] = "asc", ["path"] = "a.asc",
                ["pathKind"] = "relative",
            }),
        };
        var source = Path.Combine(Path.GetDirectoryName(path)!, "a.asc");
        var host = new FailingHost
        {
            LiveSources =
            [
                new WorkspaceLiveSource(WorkspaceSourceDomain.TraceViewer, "trace",
                    "runtime-1", "bundle-1", null, 0, "Trace", null, source),
            ],
        };
        var withDeps = coordinator.WithRecoveryForTest(
            host, null, new Sha256WorkspaceContentHasher());
        // WithRecoveryForTest 生成新协调器：底座必须设到被测实例上。
        withDeps.SetCurrentDocumentForTest(document, path);
        session.MarkDirty();
        // 目标本身是目录：投影成功、写盘失败，覆盖“捕获后失败”的分支。
        var target = Directory.CreateTempSubdirectory().FullName;

        var result = await withDeps.SaveAsAsync(target);

        result.Ok.Should().BeFalse();
        withDeps.HasCapturedProjectionForTest.Should().BeFalse(
            "失败后不得把本次投影留给后续同步/关闭保存");
        withDeps.HasOverlayEntriesForTest.Should().BeTrue(
            "清理投影不得连 overlay 底座一起丢掉");
        session.CurrentPath.Should().Be(path);
        session.IsDirty.Should().BeTrue();
    }

    [Fact]
    public async Task UseAsNew_With_SharedEvidence_Warns_And_Preserves_Raw()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var sharedEvidence = JsonNode.Parse("""{"producer":"live","payload":[1,2]}""")!;
        var document = DocumentWithState("""{"zoom":1}""") with
        {
            Resources = new JsonArray(new JsonObject
            {
                ["id"] = "r1", ["kind"] = "asc", ["path"] = "a.asc",
                ["pathKind"] = "relative",
            }),
            SessionBindings = new JsonArray(new JsonObject
            {
                ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
                ["sourceDomain"] = "TraceViewer",
                ["persistedSourceId"] = "src:11111111-1111-1111-1111-111111111111",
            }),
            SharedEvidence = sharedEvidence,
        };
        var store = new WorkspaceStore(new WorkspaceFileStore());
        store.Save(document, path).Ok.Should().BeTrue();

        var shell = new TestWorkspaceShellAdapter();
        shell.Views.AddRange([
            new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible),
            new WorkspaceLiveView("traceviewer", "traceviewer", ViewInstanceState.Visible),
        ]);
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), new WorkspaceSession(), shell,
            new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance,
            new FailingHost(), new UseAsNewChoicePrompt("r1"),
            new Sha256WorkspaceContentHasher());

        var opened = await coordinator.OpenAsync(path, null);

        opened.Ok.Should().BeTrue(opened.Message);
        opened.Warnings.Should().Contain("SharedEvidenceNotMigrated",
            "UseAsNew 改变了绑定身份，共享证据引用必须显式提示未迁移");
        JsonNode.DeepEquals(coordinator.CurrentDocument!.SharedEvidence, sharedEvidence)
            .Should().BeTrue("9b 只透传共享证据，绝不改写原文");

        coordinator.SaveCore().Ok.Should().BeTrue();
        var reloaded = store.Load(path).Document!;
        JsonNode.DeepEquals(reloaded.SharedEvidence, sharedEvidence).Should().BeTrue(
            "保存往返后共享证据必须逐字段保持原值");
    }

    [Fact]
    public async Task SaveCore_Captures_Live_Sources_Synchronously()
    {
        // 关闭走同步 SaveCore；有恢复宿主时必须先捕获 live 源，否则刚加载的
        // Trace/Replay 源随退出丢失（I4）。
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var asc = Path.Combine(dir.FullName, "live.asc");
        File.WriteAllText(asc, "payload");
        var hasher = new Sha256WorkspaceContentHasher();
        var fingerprint = await hasher.ComputeAsync(asc);
        var store = new WorkspaceStore(new WorkspaceFileStore());
        store.Save(ValidDocument(), path).Ok.Should().BeTrue();

        var shell = new TestWorkspaceShellAdapter();
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        var host = new FailingHost
        {
            LiveSources =
            [
                new WorkspaceLiveSource(
                    WorkspaceSourceDomain.TraceViewer, "trace", "runtime-1",
                    "bundle-live", fingerprint, 0, "live", null, asc),
            ],
        };
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), new WorkspaceSession(), shell,
            new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance, host, null, hasher);

        (await coordinator.OpenAsync(path, null)).Ok.Should().BeTrue();
        var saved = coordinator.SaveCore();

        saved.Ok.Should().BeTrue(saved.Message);
        var reloaded = store.Load(path).Document!;
        var resource = reloaded.Resources.Should().ContainSingle().Subject;
        Path.GetFullPath(Path.Combine(
                Path.GetDirectoryName(path)!, resource["path"]!.GetValue<string>()))
            .Should().Be(Path.GetFullPath(asc));
        var binding = reloaded.SessionBindings.Should().ContainSingle().Subject;
        binding["bundleSourceId"]!.GetValue<string>().Should().Be("bundle-live");
        binding["sourceFingerprint"]!.GetValue<string>().Should().Be(fingerprint);
    }

    [Fact]
    public async Task Binding_Choice_Persists_Chosen_BundleId_And_Keeps_Persisted_Source_Id()
    {
        // I1：用户从两个候选中选第二个后，选择必须写回文档 binding；否则下一次
        // 保存无法命中既有稳定身份，会生成新 persisted id 并在再次打开时重问。
        const string persisted = "src:11111111-1111-1111-1111-111111111111";
        const string staleFp = "sha256:" + "0000000000000000000000000000000000000000000000000000000000000000";
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var asc = Path.Combine(dir.FullName, "trace.asc");
        File.WriteAllText(asc, "payload");
        var hasher = new Sha256WorkspaceContentHasher();
        var fingerprint = await hasher.ComputeAsync(asc);
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var document = DocumentWithState("""{"zoom":1}""") with
        {
            Resources = new JsonArray(new JsonObject
            {
                ["id"] = "r1", ["kind"] = "asc", ["path"] = "trace.asc",
                ["pathKind"] = "relative", ["fingerprint"] = fingerprint,
            }),
            SessionBindings = new JsonArray(new JsonObject
            {
                ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
                ["sourceDomain"] = "TraceViewer",
                ["persistedSourceId"] = persisted,
                ["sourceFingerprint"] = staleFp,
            }),
        };
        store.Save(document, path).Ok.Should().BeTrue();

        var shell = new TestWorkspaceShellAdapter();
        shell.Views.AddRange([
            new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible),
            new WorkspaceLiveView("traceviewer", "traceviewer", ViewInstanceState.Visible),
        ]);
        var host = new FailingHost
        {
            InspectionFactory = _ => new WorkspaceRecoveryInspection(
                new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>
                {
                    [$"binding:TraceViewer:{persisted}"] =
                    [
                        new WorkspaceLocatorCandidate("run-a", "bundle-a", staleFp, 0),
                        new WorkspaceLocatorCandidate("run-b", "bundle-b", staleFp, 1),
                    ],
                },
                new Dictionary<string, TraceSessionBundleDto>(),
                new Dictionary<string, string>()),
            LiveSources =
            [
                new WorkspaceLiveSource(
                    WorkspaceSourceDomain.TraceViewer, "traceviewer", "runtime-chosen",
                    "bundle-b", fingerprint, 0, "chosen", null, asc),
            ],
        };
        var prompt = new ScriptedBindingChoicePrompt("bundle-b");
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), new WorkspaceSession(), shell,
            new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance, host, prompt, hasher);

        var opened = await coordinator.OpenAsync(path, null);

        opened.Ok.Should().BeTrue(opened.Message);
        prompt.Asked.Should().BeTrue("两个同指纹候选必须让用户选择");
        coordinator.Session.IsDirty.Should().BeTrue(
            "候选选择改变了文档 binding，必须置脏等待保存落盘");

        var saved = await coordinator.SaveCoreAsync();
        saved.Ok.Should().BeTrue(saved.Message);

        var reloaded = store.Load(path).Document!;
        var binding = reloaded.SessionBindings.Should().ContainSingle(
            "选择写回后 live 源必须复用既有 binding，而不是再分配一个").Subject;
        binding["bundleSourceId"]!.GetValue<string>().Should().Be("bundle-b");
        binding["persistedSourceId"]!.GetValue<string>().Should().Be(
            persisted, "选择只改 bundle id，稳定身份不得迁移");
        binding["sourceFingerprint"]!.GetValue<string>().Should().Be(fingerprint);

        // 重新打开：binding 的 bundle id/指纹都能命中候选，不再询问。
        host.InspectionFactory = parsed => new WorkspaceRecoveryInspection(
            parsed.Bindings.ToDictionary(
                b => b.Key,
                b => (IReadOnlyList<WorkspaceLocatorCandidate>)
                [
                    new WorkspaceLocatorCandidate(
                        b.BundleSourceId!, b.BundleSourceId, b.SourceFingerprint, 0),
                ],
                StringComparer.Ordinal),
            new Dictionary<string, TraceSessionBundleDto>(),
            new Dictionary<string, string>());
        var reopen = coordinator.WithRecoveryForTest(
            host, new ThrowIfAskedChoicePrompt(), hasher);

        (await reopen.OpenAsync(path, null)).Ok.Should().BeTrue();
    }

    [Fact]
    public async Task UseAsNew_Then_Async_Save_Reuses_Migrated_Id_With_Stale_Fingerprint()
    {
        // I2：UseAsNew 迁移必须清空旧 locator（bundle id/指纹），否则 locator-less
        // 单候选回退失效，异步保存会给同一源再分配一个 persisted id。
        const string persisted = "src:11111111-1111-1111-1111-111111111111";
        const string staleFp = "sha256:" + "1111111111111111111111111111111111111111111111111111111111111111";
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var asc = Path.Combine(dir.FullName, "trace.asc");
        File.WriteAllText(asc, "payload");
        var hasher = new Sha256WorkspaceContentHasher();
        var fingerprint = await hasher.ComputeAsync(asc);
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var document = DocumentWithState("""{"zoom":1}""") with
        {
            Resources = new JsonArray(new JsonObject
            {
                ["id"] = "r1", ["kind"] = "asc", ["path"] = "trace.asc",
                ["pathKind"] = "relative", ["fingerprint"] = staleFp,
            }),
            SessionBindings = new JsonArray(new JsonObject
            {
                ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
                ["sourceDomain"] = "TraceViewer",
                ["persistedSourceId"] = persisted,
                ["bundleSourceId"] = "bundle-old",
                ["sourceFingerprint"] = staleFp,
                ["customField"] = "keep-me",
            }),
        };
        store.Save(document, path).Ok.Should().BeTrue();

        var shell = new TestWorkspaceShellAdapter();
        shell.Views.AddRange([
            new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible),
            new WorkspaceLiveView("traceviewer", "traceviewer", ViewInstanceState.Visible),
        ]);
        var host = new FailingHost
        {
            LiveSources =
            [
                new WorkspaceLiveSource(
                    WorkspaceSourceDomain.TraceViewer, "traceviewer", "runtime-live",
                    "bundle-live", fingerprint, 0, "live", null, asc),
            ],
        };
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), new WorkspaceSession(), shell,
            new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance, host,
            new UseAsNewChoicePrompt("r1"), hasher);

        var opened = await coordinator.OpenAsync(path, null);
        opened.Ok.Should().BeTrue(opened.Message);
        var migratedId = coordinator.CurrentDocument!.SessionBindings.Single()!
            ["persistedSourceId"]!.GetValue<string>();
        migratedId.Should().NotBe(persisted);

        var saved = await coordinator.SaveCoreAsync();
        saved.Ok.Should().BeTrue(saved.Message);

        var reloaded = store.Load(path).Document!;
        var binding = reloaded.SessionBindings.Should().ContainSingle(
            "UseAsNew 后异步投影必须复用迁移 id，不得生成重复 binding").Subject;
        binding["persistedSourceId"]!.GetValue<string>().Should().Be(migratedId);
        binding["bundleSourceId"]!.GetValue<string>().Should().Be("bundle-live");
        binding["sourceFingerprint"]!.GetValue<string>().Should().Be(fingerprint);
        binding["customField"]!.GetValue<string>().Should().Be("keep-me");

        // 重新打开：健康资源 + locator 命中，无需任何决策。
        host.InspectionFactory = parsed => new WorkspaceRecoveryInspection(
            parsed.Bindings.ToDictionary(
                b => b.Key,
                b => (IReadOnlyList<WorkspaceLocatorCandidate>)
                [
                    new WorkspaceLocatorCandidate(
                        b.BundleSourceId!, b.BundleSourceId, b.SourceFingerprint, 0),
                ],
                StringComparer.Ordinal),
            new Dictionary<string, TraceSessionBundleDto>(),
            new Dictionary<string, string>());
        var reopen = coordinator.WithRecoveryForTest(
            host, new ThrowIfAskedChoicePrompt(), hasher);

        (await reopen.OpenAsync(path, null)).Ok.Should().BeTrue();
    }

    [Fact]
    public async Task Removed_Restored_Source_Does_Not_Resurrect_On_Save()
    {
        // I3：成功恢复过的源在用户卸载后必须消失；overlay 不能把它的 Original
        // 再补回保存结果。
        const string persisted = "src:11111111-1111-1111-1111-111111111111";
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var asc = Path.Combine(dir.FullName, "trace.asc");
        File.WriteAllText(asc, "payload");
        var hasher = new Sha256WorkspaceContentHasher();
        var fingerprint = await hasher.ComputeAsync(asc);
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var document = DocumentWithState("""{"zoom":1}""") with
        {
            Resources = new JsonArray(new JsonObject
            {
                ["id"] = "r1", ["kind"] = "asc", ["path"] = "trace.asc",
                ["pathKind"] = "relative", ["fingerprint"] = fingerprint,
            }),
            SessionBindings = new JsonArray(new JsonObject
            {
                ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
                ["sourceDomain"] = "TraceViewer",
                ["persistedSourceId"] = persisted,
                ["sourceFingerprint"] = fingerprint,
            }),
        };
        store.Save(document, path).Ok.Should().BeTrue();

        var shell = new TestWorkspaceShellAdapter();
        shell.Views.AddRange([
            new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible),
            new WorkspaceLiveView("traceviewer", "traceviewer", ViewInstanceState.Visible),
        ]);
        var host = new FailingHost
        {
            InspectionFactory = _ => new WorkspaceRecoveryInspection(
                new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>
                {
                    [$"binding:TraceViewer:{persisted}"] =
                        [new WorkspaceLocatorCandidate("runtime-1", null, fingerprint, 0)],
                },
                new Dictionary<string, TraceSessionBundleDto>(),
                new Dictionary<string, string>()),
            LiveSources = [],
            RestoredResourceIds = ["r1"],
            RestoredBindingKeys = [$"binding:TraceViewer:{persisted}"],
        };
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), new WorkspaceSession(), shell,
            new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance, host,
            new ThrowIfAskedChoicePrompt(), hasher);

        (await coordinator.OpenAsync(path, null)).Ok.Should().BeTrue();
        // 用户卸载了该源：capture 不再返回任何 live source。
        var saved = await coordinator.SaveCoreAsync();

        saved.Ok.Should().BeTrue(saved.Message);
        var reloaded = store.Load(path).Document!;
        reloaded.Resources.Should().BeEmpty("已恢复源被移除后不得被 overlay 复活");
        reloaded.SessionBindings.Should().BeEmpty("对应 binding 必须一并消失");
    }

    [Fact]
    public async Task Partial_Restore_Keeps_Failed_Original_But_Drops_Removed_Restored_Item()
    {
        // I3 部分恢复：成功恢复项卸载后消失，失败/未恢复项仍按 Original 保留。
        const string persistedOk = "src:11111111-1111-1111-1111-111111111111";
        const string persistedFailed = "src:22222222-2222-2222-2222-222222222222";
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var asc = Path.Combine(dir.FullName, "trace.asc");
        File.WriteAllText(asc, "payload");
        var hasher = new Sha256WorkspaceContentHasher();
        var fingerprint = await hasher.ComputeAsync(asc);
        const string staleFp = "sha256:" + "3333333333333333333333333333333333333333333333333333333333333333";
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var document = DocumentWithState("""{"zoom":1}""") with
        {
            Resources = new JsonArray(
                new JsonObject
                {
                    ["id"] = "r1", ["kind"] = "asc", ["path"] = "trace.asc",
                    ["pathKind"] = "relative", ["fingerprint"] = fingerprint,
                },
                new JsonObject
                {
                    ["id"] = "r2", ["kind"] = "asc", ["path"] = "missing.asc",
                    ["pathKind"] = "relative", ["fingerprint"] = staleFp,
                }),
            SessionBindings = new JsonArray(
                new JsonObject
                {
                    ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
                    ["sourceDomain"] = "TraceViewer",
                    ["persistedSourceId"] = persistedOk,
                    ["sourceFingerprint"] = fingerprint,
                },
                new JsonObject
                {
                    ["resourceId"] = "r2", ["viewInstance"] = "traceviewer",
                    ["sourceDomain"] = "TraceViewer",
                    ["persistedSourceId"] = persistedFailed,
                    ["sourceFingerprint"] = staleFp,
                }),
        };
        store.Save(document, path).Ok.Should().BeTrue();

        var shell = new TestWorkspaceShellAdapter();
        shell.Views.AddRange([
            new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible),
            new WorkspaceLiveView("traceviewer", "traceviewer", ViewInstanceState.Visible),
        ]);
        var host = new FailingHost
        {
            InspectionFactory = _ => new WorkspaceRecoveryInspection(
                new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>
                {
                    [$"binding:TraceViewer:{persistedOk}"] =
                        [new WorkspaceLocatorCandidate("runtime-1", null, fingerprint, 0)],
                },
                new Dictionary<string, TraceSessionBundleDto>(),
                new Dictionary<string, string>()),
            LiveSources = [],
            RestoredResourceIds = ["r1"],
            RestoredBindingKeys = [$"binding:TraceViewer:{persistedOk}"],
        };
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), new WorkspaceSession(), shell,
            new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance, host,
            new SkipAllChoicePrompt(), hasher);

        var opened = await coordinator.OpenAsync(path, null);
        opened.Ok.Should().BeTrue(opened.Message);
        var saved = await coordinator.SaveCoreAsync();
        saved.Ok.Should().BeTrue(saved.Message);

        var reloaded = store.Load(path).Document!;
        reloaded.Resources.Should().ContainSingle()
            .Which["id"]!.GetValue<string>().Should().Be(
                "r2", "失败/未恢复项必须按 Original 保留");
        reloaded.SessionBindings.Should().ContainSingle()
            .Which["persistedSourceId"]!.GetValue<string>().Should().Be(persistedFailed);
    }

    [Fact]
    public async Task UseAsNew_Removed_Restored_Source_Does_Not_Leave_Dangling_Binding()
    {
        // Important 2：迁移改变 binding key 后，staging 的 restored 记账必须跟随
        // 新 key；否则 overlay 会补回一条指向已跳过资源的悬空 binding。
        const string persisted = "src:11111111-1111-1111-1111-111111111111";
        const string staleFp = "sha256:" + "4444444444444444444444444444444444444444444444444444444444444444";
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var asc = Path.Combine(dir.FullName, "trace.asc");
        File.WriteAllText(asc, "payload");
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var document = DocumentWithState("""{"zoom":1}""") with
        {
            Resources = new JsonArray(new JsonObject
            {
                ["id"] = "r1", ["kind"] = "asc", ["path"] = "trace.asc",
                ["pathKind"] = "relative", ["fingerprint"] = staleFp,
            }),
            SessionBindings = new JsonArray(new JsonObject
            {
                ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
                ["sourceDomain"] = "TraceViewer",
                ["persistedSourceId"] = persisted,
                ["sourceFingerprint"] = staleFp,
            }),
        };
        store.Save(document, path).Ok.Should().BeTrue();

        var shell = new TestWorkspaceShellAdapter();
        shell.Views.AddRange([
            new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible),
            new WorkspaceLiveView("traceviewer", "traceviewer", ViewInstanceState.Visible),
        ]);
        var host = new FailingHost
        {
            LiveSources = [],
            RestoredResourceIds = ["r1"],
            RestoredBindingKeys = [$"binding:TraceViewer:{persisted}"],
        };
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), new WorkspaceSession(), shell,
            new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance, host,
            new UseAsNewChoicePrompt("r1"), new Sha256WorkspaceContentHasher());

        var opened = await coordinator.OpenAsync(path, null);
        opened.Ok.Should().BeTrue(opened.Message);
        var migratedId = coordinator.CurrentDocument!.SessionBindings.Single()!
            ["persistedSourceId"]!.GetValue<string>();
        migratedId.Should().NotBe(persisted, "UseAsNew 必须迁移 binding 身份");

        var saved = await coordinator.SaveCoreAsync();
        saved.Ok.Should().BeTrue(saved.Message);

        var reloaded = store.Load(path);
        reloaded.Error.Should().BeNull("保存结果不得含指向不存在资源的 binding");
        reloaded.Document!.Resources.Should().BeEmpty(
            "已恢复资源被移除后不得被 overlay 复活");
        reloaded.Document.SessionBindings.Should().BeEmpty(
            "迁移后的 binding 必须随已移除资源一起消失，不能留下悬空引用");
    }

    [Fact]
    public async Task Commit_Failure_Clears_Restored_Bookkeeping_And_Preserves_Originals()
    {
        // Important 3：Commit 抛错时 staging 的 restored 记账必须作废；否则部分恢复
        // 的 overlay 会跳过这些项，下次保存把它们丢掉。
        const string persisted = "src:11111111-1111-1111-1111-111111111111";
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var asc = Path.Combine(dir.FullName, "trace.asc");
        File.WriteAllText(asc, "payload");
        var hasher = new Sha256WorkspaceContentHasher();
        var fingerprint = await hasher.ComputeAsync(asc);
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var document = DocumentWithState("""{"zoom":1}""") with
        {
            Resources = new JsonArray(new JsonObject
            {
                ["id"] = "r1", ["kind"] = "asc", ["path"] = "trace.asc",
                ["pathKind"] = "relative", ["fingerprint"] = fingerprint,
            }),
            SessionBindings = new JsonArray(new JsonObject
            {
                ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
                ["sourceDomain"] = "TraceViewer",
                ["persistedSourceId"] = persisted,
                ["sourceFingerprint"] = fingerprint,
            }),
        };
        store.Save(document, path).Ok.Should().BeTrue();

        var shell = new TestWorkspaceShellAdapter();
        shell.Views.AddRange([
            new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible),
            new WorkspaceLiveView("traceviewer", "traceviewer", ViewInstanceState.Visible),
        ]);
        var host = new FailingHost
        {
            FailOnCommit = true,
            InspectionFactory = _ => new WorkspaceRecoveryInspection(
                new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>
                {
                    [$"binding:TraceViewer:{persisted}"] =
                        [new WorkspaceLocatorCandidate("runtime-1", null, fingerprint, 0)],
                },
                new Dictionary<string, TraceSessionBundleDto>(),
                new Dictionary<string, string>()),
            LiveSources = [],
            RestoredResourceIds = ["r1"],
            RestoredBindingKeys = [$"binding:TraceViewer:{persisted}"],
        };
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), new WorkspaceSession(), shell,
            new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance, host,
            new ThrowIfAskedChoicePrompt(), hasher);

        var opened = await coordinator.OpenAsync(path, null);

        opened.Ok.Should().BeFalse();
        opened.Warnings.Should().Contain("CommitFailed");
        coordinator.IsPartialRestore.Should().BeTrue();

        var target = Path.Combine(dir.FullName, "partial-saved.pcworkspace.json");
        var saved = await coordinator.SaveAsAsync(target);
        saved.Ok.Should().BeTrue(saved.Message);

        var reloaded = store.Load(target);
        reloaded.Error.Should().BeNull("部分恢复保存必须仍是合法文档");
        reloaded.Document!.Resources.Should().ContainSingle()
            .Which["id"]!.GetValue<string>().Should().Be(
                "r1", "Commit 回滚后资源必须保留 Original");
        reloaded.Document.SessionBindings.Should().ContainSingle()
            .Which["persistedSourceId"]!.GetValue<string>().Should().Be(persisted);
    }

    // ---------- Task 4：打开侧身份安装 / UseAsNew remap / 生命周期 ----------

    private sealed class RecoveryFixture(
        WorkspaceCoordinator coordinator,
        IWorkspaceRecoveryHost host,
        TestRecordingCodec codec,
        TestWorkspaceShellAdapter shell,
        WorkspaceSession session,
        WorkspaceStore store,
        string workspacePath)
    {
        public WorkspaceCoordinator Coordinator { get; } = coordinator;
        public IWorkspaceRecoveryHost Host { get; } = host;
        public TestRecordingCodec Codec { get; } = codec;
        public TestWorkspaceShellAdapter Shell { get; } = shell;
        public WorkspaceSession Session { get; } = session;
        public WorkspaceStore Store { get; } = store;
        public string WorkspacePath { get; } = workspacePath;
        public string WorkspaceDirectory => Path.GetDirectoryName(WorkspacePath)!;
    }

    /// <summary>
    /// Task 4 局部夹具：真实协调器 + 假恢复宿主 + recording codec。
    /// host 默认返回空 inspection；各用例按需覆盖 StageAsync。
    /// </summary>
    private static RecoveryFixture NewCoordinatorWithRecovery(
        WorkspaceViewRegistry? registry = null,
        IWorkspaceResourceChoicePrompt? prompt = null)
    {
        var dir = Directory.CreateTempSubdirectory();
        var workspacePath = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var shell = new TestWorkspaceShellAdapter();
        var session = new WorkspaceSession();
        var codec = new TestRecordingCodec();
        var codecs = new WorkspaceViewStateCodecRegistry();
        codecs.Register("traceviewer", codec);
        var host = Substitute.For<IWorkspaceRecoveryHost>();
        host.InspectAsync(
                Arg.Any<WorkspaceResourceParseResult>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new WorkspaceRecoveryInspection(
                new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>(),
                new Dictionary<string, TraceSessionBundleDto>(),
                new Dictionary<string, string>())));
        host.CaptureLiveSourcesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkspaceLiveSource>>([]));
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), registry ?? new WorkspaceViewRegistry(), codecs,
            session, shell, new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance, host,
            prompt ?? new SkipAllChoicePrompt(), new Sha256WorkspaceContentHasher());
        return new RecoveryFixture(
            coordinator, host, codec, shell, session, store, workspacePath);
    }

    private static WorkspaceStagedSession StagedWithBinding(
        WorkspaceSourceDomain domain, string persisted, string runtime, string view,
        string resourceId = "r1", bool unresolved = false)
    {
        var binding = new WorkspaceSessionBinding(
            resourceId, view, domain, domain.ToString(), persisted,
            null, null, null, null, null, null, new JsonObject());
        return new WorkspaceStagedSession(
            trace: null, replay: null, warnings: [],
            bindings: [binding],
            restoredResourceIds: unresolved ? [] : [resourceId],
            restoredBindingKeys: unresolved ? [] : [binding.Key],
            bindingRuntimeSourceIds: unresolved
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [binding.Key] = runtime,
                },
            unresolvedBindingKeys: unresolved ? [binding.Key] : []);
    }

    /// <summary>记录 Apply/Capture/Remap 的 codec；不改写 state。</summary>
    private sealed class TestRecordingCodec : IWorkspaceViewStateCodec
    {
        public List<JsonNode> AppliedStates { get; } = [];
        public List<WorkspaceViewStateContext> AppliedContexts { get; } = [];
        public List<JsonNode> CapturedOriginals { get; } = [];
        public List<WorkspaceViewStateContext> CapturedContexts { get; } = [];
        public List<JsonNode> RemappedStates { get; } = [];
        public List<IReadOnlyDictionary<string, string>> RemapMaps { get; } = [];

        /// <summary>可按用例注入 state 改写结果；null 表示原样返回深拷贝。</summary>
        public Func<JsonNode, JsonNode>? RemapTransform { get; set; }

        public JsonNode Capture(
            string instanceId, JsonNode originalState, WorkspaceViewStateContext context)
        {
            CapturedOriginals.Add(originalState.DeepClone());
            CapturedContexts.Add(context);
            return originalState.DeepClone();
        }

        public void Apply(string instanceId, JsonNode state, WorkspaceViewStateContext context)
        {
            AppliedStates.Add(state.DeepClone());
            AppliedContexts.Add(context);
        }

        public JsonNode RemapPersistedSourceIds(
            JsonNode state, IReadOnlyDictionary<string, string> persistedSourceIdRemap)
        {
            RemappedStates.Add(state.DeepClone());
            RemapMaps.Add(new Dictionary<string, string>(
                persistedSourceIdRemap, StringComparer.Ordinal));
            return RemapTransform?.Invoke(state.DeepClone()) ?? state.DeepClone();
        }
    }

    private sealed class ScriptedResourceChoicePrompt(
        string resourceId, WorkspaceDecisionKind kind, string? newPath)
        : IWorkspaceResourceChoicePrompt
    {
        public WorkspaceResourceChoiceResult Ask(WorkspaceRestorePlan plan, Window? owner)
            => new([new WorkspaceResourceDecision(resourceId, kind, newPath)], [], false);
    }

    /// <summary>只有 traceviewer 一个视图、无资源/绑定的文档。</summary>
    private static WorkspaceDocument SingleViewerDocument(
        string lifecycle, string stateJson)
        => WorkspaceStartupDocuments.OneRawBinding() with
        {
            Resources = new JsonArray(),
            SessionBindings = new JsonArray(),
            Views =
            [
                new WorkspaceViewEntry(
                    "traceviewer", "traceviewer", lifecycle,
                    JsonNode.Parse(stateJson)!, null),
            ],
        };

    private static WorkspaceDockTree TraceViewerLayout()
        => new(DockNodeJson.Write(new DockLeaf("traceviewer")), "traceviewer", [], null);

    [Fact]
    public async Task Open_Installs_Resolver_For_Apply_And_Caps_Capture_Without_Runtime_Guid()
    {
        var fixture = NewCoordinatorWithRecovery();
        const string persisted = WorkspaceStartupDocuments.PersistedSourceId;
        var document = WorkspaceStartupDocuments.OneRawBinding();
        var source = WriteDocument(document);
        fixture.Shell.Views.Add(new WorkspaceLiveView(
            "traceviewer", "traceviewer", ViewInstanceState.Visible));
        fixture.Host.StageAsync(
                Arg.Any<WorkspaceRecoveryInspection>(),
                Arg.Any<WorkspaceRestorePlan>(), Arg.Any<WorkspaceDecisionSet>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => StagedWithBinding(
                WorkspaceSourceDomain.TraceViewer, persisted, "runtime-fixed", "traceviewer"));

        var opened = await fixture.Coordinator.OpenAsync(source, null);

        opened.Ok.Should().BeTrue(opened.Message);
        fixture.Codec.AppliedContexts.Should().ContainSingle(
            "真实 Open 的 RestoreDocument 会调用 codec.Apply");
        fixture.Codec.AppliedContexts[0].Sources.ToRuntimeSourceId(
            WorkspaceSourceDomain.TraceViewer, "traceviewer", persisted)
            .Should().Be("runtime-fixed");

        var saved = fixture.Coordinator.SaveCore();
        saved.Ok.Should().BeTrue(saved.Message);
        fixture.Codec.CapturedContexts.Should().NotBeEmpty();
        fixture.Codec.CapturedContexts[^1].Sources.ToPersistedSourceId(
            WorkspaceSourceDomain.TraceViewer, "traceviewer", "runtime-fixed")
            .Should().Be(persisted, "Capture 只能经 resolver 写稳定身份");
        File.ReadAllText(source).Should().NotContain("runtime-",
            "运行时 GUID 永不得写进工作区文件");
    }

    [Fact]
    public async Task CandidateChoice_RemapsToChosenSource()
    {
        const string persisted = WorkspaceStartupDocuments.PersistedSourceId;
        const string fingerprint =
            "sha256:1111111111111111111111111111111111111111111111111111111111111111";
        var fixture = NewCoordinatorWithRecovery(
            prompt: new ScriptedBindingChoicePrompt("bundle-b"));
        var document = WorkspaceStartupDocuments.OneRawBinding() with
        {
            SessionBindings = new JsonArray(new JsonObject
            {
                ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
                ["sourceDomain"] = "TraceViewer",
                ["persistedSourceId"] = persisted,
                ["sourceFingerprint"] = fingerprint,
            }),
        };
        var source = WriteDocument(document);
        fixture.Host.InspectAsync(
                Arg.Any<WorkspaceResourceParseResult>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new WorkspaceRecoveryInspection(
                new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>
                {
                    [$"binding:TraceViewer:{persisted}"] =
                    [
                        new WorkspaceLocatorCandidate("runtime-a", "bundle-a", fingerprint, 0),
                        new WorkspaceLocatorCandidate("runtime-b", "bundle-b", fingerprint, 1),
                    ],
                },
                new Dictionary<string, TraceSessionBundleDto>(),
                new Dictionary<string, string>())));
        fixture.Host.StageAsync(
                Arg.Any<WorkspaceRecoveryInspection>(),
                Arg.Any<WorkspaceRestorePlan>(), Arg.Any<WorkspaceDecisionSet>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => StagedWithBinding(
                WorkspaceSourceDomain.TraceViewer, persisted, "runtime-b", "traceviewer"));

        var opened = await fixture.Coordinator.OpenAsync(source, null);

        opened.Ok.Should().BeTrue(opened.Message);
        fixture.Coordinator.CurrentDocument!.SessionBindings.Single()!
            ["bundleSourceId"]!.GetValue<string>().Should().Be(
                "bundle-b", "候选选择必须写回文档 binding");
        fixture.Codec.AppliedContexts.Single().Sources.ToRuntimeSourceId(
            WorkspaceSourceDomain.TraceViewer, "traceviewer", persisted)
            .Should().Be("runtime-b", "resolver 必须指向用户选定的源，而不是首选项");
    }

    [Theory]
    [InlineData(WorkspaceDecisionKind.Relocate)]
    [InlineData(WorkspaceDecisionKind.UseNew)]
    public async Task Relocate_UseNew_DoNotChangePersistedId(WorkspaceDecisionKind kind)
    {
        const string persisted = WorkspaceStartupDocuments.PersistedSourceId;
        var movedDir = Directory.CreateTempSubdirectory();
        var newPath = Path.Combine(movedDir.FullName, "moved.asc");
        File.WriteAllText(newPath, "payload");
        var fixture = NewCoordinatorWithRecovery(
            prompt: new ScriptedResourceChoicePrompt("r1", kind, newPath));
        var source = WriteDocument(WorkspaceStartupDocuments.OneRawBinding());
        fixture.Host.StageAsync(
                Arg.Any<WorkspaceRecoveryInspection>(),
                Arg.Any<WorkspaceRestorePlan>(), Arg.Any<WorkspaceDecisionSet>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => StagedWithBinding(
                WorkspaceSourceDomain.TraceViewer, persisted, "runtime-moved", "traceviewer"));

        var opened = await fixture.Coordinator.OpenAsync(source, null);

        opened.Ok.Should().BeTrue(opened.Message);
        var bindings = fixture.Coordinator.CurrentDocument!.SessionBindings;
        bindings.Single()!["persistedSourceId"]!.GetValue<string>().Should().Be(
            persisted, "Relocate/UseNew 只改 locator，不得迁移稳定身份");
        var resource = fixture.Coordinator.CurrentDocument.Resources.Single()!;
        resource["path"]!.GetValue<string>().Should().NotBe("a.asc");
        fixture.Codec.AppliedContexts.Single().Sources.ToRuntimeSourceId(
            WorkspaceSourceDomain.TraceViewer, "traceviewer", persisted)
            .Should().Be("runtime-moved");
    }

    [Fact]
    public async Task UseAsNew_RemapsHiddenPinnedViewState()
    {
        var fixture = NewCoordinatorWithRecovery(
            prompt: new UseAsNewChoicePrompt("r1"));
        const string oldPersisted = WorkspaceStartupDocuments.PersistedSourceId;
        fixture.Shell.Views.Add(new WorkspaceLiveView(
            "traceviewer", "traceviewer", ViewInstanceState.Visible));

        // 第一次部分打开：可见视图物化失败 → pin 原始 state。
        var pinnedSource = WriteDocument(
            SingleViewerDocument(WorkspaceLifecycle.Visible, """{"origin":"pinned"}"""));
        fixture.Shell.MaterializeHandler = _ =>
            throw new InvalidOperationException("materialize boom");
        var first = await fixture.Coordinator.OpenAsync(pinnedSource, null);
        first.Ok.Should().BeFalse("物化失败必须进入部分恢复并 pin");
        fixture.Shell.MaterializeHandler = _ => { };

        // 第二次打开：hidden 视图 + UseAsNew 迁移；hidden 与 pinned 都必须 remap。
        var hiddenDocument = WorkspaceStartupDocuments.OneRawBinding() with
        {
            DockTree = new WorkspaceDockTree(null, null, [], null),
            Views =
            [
                new WorkspaceViewEntry(
                    "traceviewer", "traceviewer", WorkspaceLifecycle.Hidden,
                    JsonNode.Parse("""{"origin":"hidden"}""")!, null),
            ],
        };
        var hiddenSource = WriteDocument(hiddenDocument);
        fixture.Host.StageAsync(
                Arg.Any<WorkspaceRecoveryInspection>(),
                Arg.Any<WorkspaceRestorePlan>(), Arg.Any<WorkspaceDecisionSet>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => StagedWithBinding(
                WorkspaceSourceDomain.TraceViewer, oldPersisted, "runtime-new",
                "traceviewer"));

        var second = await fixture.Coordinator.OpenAsync(hiddenSource, null);

        second.Ok.Should().BeTrue(second.Message);
        var migrated = fixture.Coordinator.CurrentDocument!.SessionBindings.Single()!
            ["persistedSourceId"]!.GetValue<string>();
        migrated.Should().NotBe(oldPersisted);
        var remappedOrigins = fixture.Codec.RemappedStates
            .Select(state => state["origin"]!.GetValue<string>())
            .ToList();
        remappedOrigins.Should().HaveCount(2,
            "hidden 文档 state 与上一工作区 pinned state 都必须经 codec remap");
        remappedOrigins.Should().Contain("hidden");
        remappedOrigins.Should().Contain("pinned");
        fixture.Codec.RemapMaps.Should().OnlyContain(map =>
            map[oldPersisted] == migrated);
    }

    [Fact]
    public async Task UseAsNew_RemapsViewportState()
    {
        const string oldPersisted = WorkspaceStartupDocuments.PersistedSourceId;
        var fixture = NewCoordinatorWithRecovery(
            prompt: new UseAsNewChoicePrompt("r1"));
        fixture.Shell.Views.Add(new WorkspaceLiveView(
            "traceviewer", "traceviewer", ViewInstanceState.Visible));
        var document = WorkspaceStartupDocuments.OneRawBinding() with
        {
            Views =
            [
                new WorkspaceViewEntry(
                    "traceviewer", "traceviewer", WorkspaceLifecycle.Visible,
                    JsonNode.Parse("""{"origin":"visible"}""")!, null),
            ],
        };
        var source = WriteDocument(document);
        fixture.Codec.RemapTransform = state =>
        {
            var clone = (JsonObject)state.DeepClone();
            clone["remapped"] = true;
            return clone;
        };
        fixture.Host.StageAsync(
                Arg.Any<WorkspaceRecoveryInspection>(),
                Arg.Any<WorkspaceRestorePlan>(), Arg.Any<WorkspaceDecisionSet>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => StagedWithBinding(
                WorkspaceSourceDomain.TraceViewer, oldPersisted, "runtime-new",
                "traceviewer"));

        var opened = await fixture.Coordinator.OpenAsync(source, null);

        opened.Ok.Should().BeTrue(opened.Message);
        var migrated = fixture.Coordinator.CurrentDocument!.SessionBindings.Single()!
            ["persistedSourceId"]!.GetValue<string>();
        migrated.Should().NotBe(oldPersisted);
        fixture.Codec.RemappedStates.Should().ContainSingle()
            .Which["origin"]!.GetValue<string>().Should().Be("visible");
        fixture.Codec.AppliedStates.Should().ContainSingle().Which["remapped"]!
            .GetValue<bool>().Should().BeTrue(
                "visible 视图的 Apply 必须看到 remap 后的 state");
        var context = fixture.Codec.AppliedContexts.Single();
        context.Sources.ToRuntimeSourceId(
            WorkspaceSourceDomain.TraceViewer, "traceviewer", migrated)
            .Should().Be("runtime-new",
                "resolver 的 persisted 侧必须换成迁移后的新 id");
        context.Sources.ToPersistedSourceId(
            WorkspaceSourceDomain.TraceViewer, "traceviewer", "runtime-new")
            .Should().Be(migrated,
                "捕获必须写回新 id，不得把旧身份又写进文档");
        context.Sources.ToRuntimeSourceId(
            WorkspaceSourceDomain.TraceViewer, "traceviewer", oldPersisted)
            .Should().BeNull("UseAsNew 后旧身份不得继续解析");
    }

    [Fact]
    public async Task SaveAs_KeepsIdentity_ChangesOnlyPaths()
    {
        const string persisted = WorkspaceStartupDocuments.PersistedSourceId;
        var fixture = NewCoordinatorWithRecovery();
        var ascPath = Path.Combine(fixture.WorkspaceDirectory, "a.asc");
        File.WriteAllText(ascPath, "payload");
        var fingerprint = await new Sha256WorkspaceContentHasher().ComputeAsync(ascPath);
        var document = WorkspaceStartupDocuments.OneRawBinding() with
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
                ["persistedSourceId"] = persisted,
                ["sourceFingerprint"] = fingerprint,
            }),
        };
        fixture.Store.Save(document, fixture.WorkspacePath).Ok.Should().BeTrue();
        fixture.Shell.Views.Add(new WorkspaceLiveView(
            "traceviewer", "traceviewer", ViewInstanceState.Visible));
        fixture.Shell.Capture = TraceViewerLayout;
        fixture.Host.InspectAsync(
                Arg.Any<WorkspaceResourceParseResult>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new WorkspaceRecoveryInspection(
                new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>
                {
                    [$"binding:TraceViewer:{persisted}"] =
                        [new WorkspaceLocatorCandidate("runtime-a", null, fingerprint, 0)],
                },
                new Dictionary<string, TraceSessionBundleDto>(),
                new Dictionary<string, string>())));
        fixture.Host.StageAsync(
                Arg.Any<WorkspaceRecoveryInspection>(),
                Arg.Any<WorkspaceRestorePlan>(), Arg.Any<WorkspaceDecisionSet>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => StagedWithBinding(
                WorkspaceSourceDomain.TraceViewer, persisted, "runtime-a", "traceviewer"));
        // 同步 SaveAsCore 与 SaveAsCoreAsync 同口径：有恢复宿主时必须先捕获 live 源
        // 投影。真实 host 会返回当前已加载的源（WorkspaceRecoveryHost.cs:553）；
        // Substitute 默认给空列表，会让投影把 resources/bindings 清空——那不是生产
        // 行为，只是夹具失真。
        fixture.Host.CaptureLiveSourcesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkspaceLiveSource>>(
            [
                new WorkspaceLiveSource(
                    WorkspaceSourceDomain.TraceViewer, "traceviewer", "runtime-a",
                    null, fingerprint, 0, "a.asc", null, ascPath, "r1"),
            ]));

        var opened = await fixture.Coordinator.OpenAsync(fixture.WorkspacePath, null);
        opened.Ok.Should().BeTrue(opened.Message);

        var target = Path.Combine(
            Directory.CreateTempSubdirectory().FullName, "ws-as.pcworkspace.json");
        var saved = fixture.Coordinator.SaveAsCore(target);

        saved.Ok.Should().BeTrue(saved.Message);
        fixture.Codec.CapturedContexts.Should().NotBeEmpty();
        fixture.Codec.CapturedContexts[^1].Sources.ToRuntimeSourceId(
            WorkspaceSourceDomain.TraceViewer, "traceviewer", persisted)
            .Should().Be("runtime-a", "SaveAs 只重定位资源路径，不得清除打开侧身份");
        var reloaded = new WorkspaceStore(new WorkspaceFileStore()).Load(target).Document!;
        reloaded.Resources.Single()!["path"]!.GetValue<string>().Should().NotBe(
            "a.asc", "SaveAs 必须按新位置重写资源路径");
        reloaded.SessionBindings.Single()!["persistedSourceId"]!.GetValue<string>()
            .Should().Be(persisted);
    }

    /// <summary>
    /// 同步 <see cref="WorkspaceCoordinator.SaveAsCore"/> 必须先捕获 live 源投影。
    /// <para>
    /// 关闭保存（未命名工作区点「是」→ 选路径）走的正是这条同步路径。同步 SaveAs
    /// 曾经不捕获投影，而异步版会——于是未命名工作区里刚打开的 trace 源在退出时
    /// 根本没进文件，下次打开「源没了」。
    /// </para>
    /// <para>
    /// 这条用例让原文档<b>不含任何</b>资源/绑定，只有 host 报告一个 live 源：不捕获
    /// 就必然写不出 resources[]，能真正区分修复前后。若沿用「原文档已有该资源」的
    /// 夹具，即使不捕获也会从底座抄一份，测试假绿。
    /// </para>
    /// </summary>
    [Fact]
    public async Task SaveAsCore_Projects_Live_Sources_Missing_From_Original()
    {
        var fixture = NewCoordinatorWithRecovery();
        var ascPath = Path.Combine(fixture.WorkspaceDirectory, "fresh.asc");
        File.WriteAllText(ascPath, "payload");
        var fingerprint = await new Sha256WorkspaceContentHasher().ComputeAsync(ascPath);

        // 无标题工作区：没有可抄的底座，资源只能来自 live 投影。
        var document = WorkspaceStartupDocuments.OneRawBinding() with
        {
            Resources = new JsonArray(),
            SessionBindings = new JsonArray(),
        };
        fixture.Store.Save(document, fixture.WorkspacePath).Ok.Should().BeTrue();
        fixture.Shell.Views.Add(new WorkspaceLiveView(
            "traceviewer", "traceviewer", ViewInstanceState.Visible));
        fixture.Shell.Capture = TraceViewerLayout;
        fixture.Host.CaptureLiveSourcesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkspaceLiveSource>>(
            [
                new WorkspaceLiveSource(
                    WorkspaceSourceDomain.TraceViewer, "traceviewer", "runtime-new",
                    null, fingerprint, 0, "fresh.asc", null, ascPath),
            ]));

        var opened = await fixture.Coordinator.OpenAsync(fixture.WorkspacePath, null);
        opened.Ok.Should().BeTrue(opened.Message);

        var target = Path.Combine(
            Directory.CreateTempSubdirectory().FullName, "ws-as-live.pcworkspace.json");
        var saved = fixture.Coordinator.SaveAsCore(target);

        saved.Ok.Should().BeTrue(saved.Message);
        var reloaded = new WorkspaceStore(new WorkspaceFileStore()).Load(target).Document!;
        reloaded.Resources.Should().ContainSingle(
            "同步 SaveAs 必须捕获 live 源；不捕获则关闭保存会把刚打开的源丢在文件外");
        reloaded.SessionBindings.Should().ContainSingle(
            "binding 必须与资源一起写出，否则重开时源无处挂载");
    }

    [Fact]
    public async Task Capture_UnresolvedSource_KeepsOriginal_WritesNoRuntimeGuid()
    {
        const string persisted = WorkspaceStartupDocuments.PersistedSourceId;
        var fixture = NewCoordinatorWithRecovery();
        fixture.Shell.Views.Add(new WorkspaceLiveView(
            "traceviewer", "traceviewer", ViewInstanceState.Visible));
        fixture.Shell.Capture = TraceViewerLayout;
        var document = WorkspaceStartupDocuments.OneRawBinding() with
        {
            Views =
            [
                new WorkspaceViewEntry(
                    "traceviewer", "traceviewer", WorkspaceLifecycle.Visible,
                    JsonNode.Parse($$"""{"sourceId":"{{persisted}}"}""")!, null),
            ],
        };
        var source = WriteDocument(document);
        fixture.Host.StageAsync(
                Arg.Any<WorkspaceRecoveryInspection>(),
                Arg.Any<WorkspaceRestorePlan>(), Arg.Any<WorkspaceDecisionSet>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => StagedWithBinding(
                WorkspaceSourceDomain.TraceViewer, persisted, "runtime-unused",
                "traceviewer", unresolved: true));

        var opened = await fixture.Coordinator.OpenAsync(source, null);
        opened.Ok.Should().BeTrue(opened.Message);
        var saved = fixture.Coordinator.SaveCore();
        saved.Ok.Should().BeTrue(saved.Message);

        var context = fixture.Codec.CapturedContexts[^1];
        context.UnresolvedPersistedSourceIds.Should().Contain(persisted);
        context.Sources.ToRuntimeSourceId(
            WorkspaceSourceDomain.TraceViewer, "traceviewer", persisted)
            .Should().BeNull("未恢复的源不得出现在 resolver 中");
        var json = File.ReadAllText(source);
        json.Should().Contain(persisted);
        json.Should().NotContain("runtime-",
            "未解析源必须保留原文，不得把运行时 GUID 写成持久身份");
    }

    [Fact]
    public async Task Apply_UnresolvedSource_SkipsAndKeepsOriginal()
    {
        const string persisted = WorkspaceStartupDocuments.PersistedSourceId;
        var originalState = JsonNode.Parse($$"""{"sourceId":"{{persisted}}"}""")!;
        var fixture = NewCoordinatorWithRecovery();
        fixture.Shell.Views.Add(new WorkspaceLiveView(
            "traceviewer", "traceviewer", ViewInstanceState.Visible));
        var source = WriteDocument(WorkspaceStartupDocuments.OneRawBinding() with
        {
            Views =
            [
                new WorkspaceViewEntry(
                    "traceviewer", "traceviewer", WorkspaceLifecycle.Visible,
                    originalState.DeepClone(), null),
            ],
        });
        fixture.Host.StageAsync(
                Arg.Any<WorkspaceRecoveryInspection>(),
                Arg.Any<WorkspaceRestorePlan>(), Arg.Any<WorkspaceDecisionSet>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => StagedWithBinding(
                WorkspaceSourceDomain.TraceViewer, persisted, "runtime-unused",
                "traceviewer", unresolved: true));

        var opened = await fixture.Coordinator.OpenAsync(source, null);

        opened.Ok.Should().BeTrue(opened.Message);
        var context = fixture.Codec.AppliedContexts.Single();
        context.Sources.ToRuntimeSourceId(
            WorkspaceSourceDomain.TraceViewer, "traceviewer", persisted)
            .Should().BeNull("空 resolver 必须跳过未解析源");
        context.UnresolvedPersistedSourceIds.Should().Contain(persisted);
        JsonNode.DeepEquals(fixture.Codec.AppliedStates.Single(), originalState)
            .Should().BeTrue("未解析源必须保留原文，不得清空");
        JsonNode.DeepEquals(
                fixture.Coordinator.CurrentDocument!.Views.Single().State, originalState)
            .Should().BeTrue();
    }

    [Fact]
    public async Task Open_Teardown_Clears_Previous_Resolver()
    {
        const string persisted = WorkspaceStartupDocuments.PersistedSourceId;
        var fixture = NewCoordinatorWithRecovery();
        fixture.Shell.Views.Add(new WorkspaceLiveView(
            "traceviewer", "traceviewer", ViewInstanceState.Visible));
        var firstSource = WriteDocument(WorkspaceStartupDocuments.OneRawBinding());
        fixture.Host.StageAsync(
                Arg.Any<WorkspaceRecoveryInspection>(),
                Arg.Any<WorkspaceRestorePlan>(), Arg.Any<WorkspaceDecisionSet>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => StagedWithBinding(
                WorkspaceSourceDomain.TraceViewer, persisted, "runtime-old", "traceviewer"));

        var first = await fixture.Coordinator.OpenAsync(firstSource, null);
        first.Ok.Should().BeTrue(first.Message);
        fixture.Codec.AppliedContexts[^1].Sources.ToRuntimeSourceId(
            WorkspaceSourceDomain.TraceViewer, "traceviewer", persisted)
            .Should().Be("runtime-old");

        var secondSource = WriteDocument(
            SingleViewerDocument(WorkspaceLifecycle.Visible, """{"zoom":2}"""));
        var second = await fixture.Coordinator.OpenAsync(secondSource, null);

        second.Ok.Should().BeTrue(second.Message);
        fixture.Codec.AppliedContexts[^1].Sources.ToRuntimeSourceId(
            WorkspaceSourceDomain.TraceViewer, "traceviewer", persisted)
            .Should().BeNull("Open 拆除点必须清空上一工作区的 resolver");
    }

    [Fact]
    public async Task New_Clears_Previous_Resolver()
    {
        const string persisted = WorkspaceStartupDocuments.PersistedSourceId;
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "traceviewer", "追踪查看器", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.None, ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => throw new InvalidOperationException("test adapter does not use the factory")));
        var fixture = NewCoordinatorWithRecovery(registry: registry);
        fixture.Shell.Views.Add(new WorkspaceLiveView(
            "traceviewer", "traceviewer", ViewInstanceState.Visible));
        var source = WriteDocument(WorkspaceStartupDocuments.OneRawBinding());
        fixture.Host.StageAsync(
                Arg.Any<WorkspaceRecoveryInspection>(),
                Arg.Any<WorkspaceRestorePlan>(), Arg.Any<WorkspaceDecisionSet>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => StagedWithBinding(
                WorkspaceSourceDomain.TraceViewer, persisted, "runtime-old", "traceviewer"));
        (await fixture.Coordinator.OpenAsync(source, null)).Ok.Should().BeTrue();

        var created = await fixture.Coordinator.NewAsync(null);

        created.Ok.Should().BeTrue(created.Message);
        fixture.Codec.AppliedContexts[^1].Sources.ToRuntimeSourceId(
            WorkspaceSourceDomain.TraceViewer, "traceviewer", persisted)
            .Should().BeNull("New 拆除点必须清空上一工作区的 resolver");
    }

    [Fact]
    public async Task BeginStartup_Clears_Previous_Resolver()
    {
        const string persisted = WorkspaceStartupDocuments.PersistedSourceId;
        var fixture = NewCoordinatorWithRecovery();
        fixture.Shell.Views.Add(new WorkspaceLiveView(
            "traceviewer", "traceviewer", ViewInstanceState.Visible));
        var source = WriteDocument(WorkspaceStartupDocuments.OneRawBinding());
        fixture.Host.StageAsync(
                Arg.Any<WorkspaceRecoveryInspection>(),
                Arg.Any<WorkspaceRestorePlan>(), Arg.Any<WorkspaceDecisionSet>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => StagedWithBinding(
                WorkspaceSourceDomain.TraceViewer, persisted, "runtime-old", "traceviewer"));
        (await fixture.Coordinator.OpenAsync(source, null)).Ok.Should().BeTrue();

        // Task 10：启动（新进程）前壳里不得残留上一轮 live 视图，否则会命中
        // BeginStartup 的 LiveSourceConflict 守卫而跳过骨架恢复。
        fixture.Shell.Views.Clear();
        fixture.Coordinator.BeginStartup(
            SingleViewerDocument(WorkspaceLifecycle.Visible, """{"zoom":3}"""),
            fixture.WorkspacePath);

        fixture.Codec.AppliedContexts[^1].Sources.ToRuntimeSourceId(
            WorkspaceSourceDomain.TraceViewer, "traceviewer", persisted)
            .Should().BeNull("BeginStartup 必须先清空上一工作区的 resolver");
    }

    // ---------- Task 5：共享 Finalize 记账 ----------

    /// <summary>1 个 raw 资源 + 1 个 TraceViewer binding，且视图带可辨识原始 state。</summary>
    private static WorkspaceDocument DocumentWithResourcesAndState()
    {
        var document = WorkspaceStartupDocuments.OneRawBinding();
        return document with
        {
            Views =
            [
                document.Views[0] with
                {
                    State = JsonNode.Parse(
                        $$"""{"sourceId":"{{WorkspaceStartupDocuments.PersistedSourceId}}"}""")!,
                },
            ],
        };
    }

    /// <summary>
    /// Task 5 局部夹具：traceviewer recording codec（Capture 返回 originalState）。
    /// <see cref="RaiseApplied"/> 由壳的 MaterializeHandler 调用，记录物化即应用。
    /// </summary>
    private sealed class RecordingCodecRegistry
    {
        public WorkspaceViewStateCodecRegistry Registry { get; } = new();

        public List<string> Applied { get; } = [];

        public RecordingCodecRegistry()
            => Registry.Register("traceviewer", new Codec());

        public void RaiseApplied(string instanceId) => Applied.Add(instanceId);

        private sealed class Codec : IWorkspaceViewStateCodec
        {
            public JsonNode Capture(
                string instanceId, JsonNode originalState, WorkspaceViewStateContext context)
                => originalState.DeepClone();

            public void Apply(
                string instanceId, JsonNode state, WorkspaceViewStateContext context)
            {
            }

            public JsonNode RemapPersistedSourceIds(
                JsonNode state, IReadOnlyDictionary<string, string> persistedSourceIdRemap)
                => state.DeepClone();
        }
    }

    [Fact]
    public async Task Open_Uses_Shared_Finalize_Bookkeeping()
    {
        var fixture = NewCoordinatorWithRecovery();
        var source = WriteDocument(DocumentWithResourcesAndState());
        var codecs = new RecordingCodecRegistry();
        var coordinator = fixture.Coordinator.WithCodecs(codecs.Registry);
        string? committedPath = null;
        coordinator.WorkspacePathCommitted += p => committedPath = p;
        fixture.Shell.MaterializeHandler = id => codecs.RaiseApplied(id);
        fixture.Host.StageAsync(
                Arg.Any<WorkspaceRecoveryInspection>(),
                Arg.Any<WorkspaceRestorePlan>(), Arg.Any<WorkspaceDecisionSet>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => StagedWithBinding(
                WorkspaceSourceDomain.TraceViewer,
                WorkspaceStartupDocuments.PersistedSourceId,
                "runtime-finalize", "traceviewer"));

        var result = await coordinator.OpenAsync(source, null);

        result.Ok.Should().BeTrue(result.Message);
        committedPath.Should().Be(source, "壳身份只由 Finalize 统一提交");
        fixture.Session.CurrentPath.Should().Be(source);
        fixture.Session.IsDirty.Should().BeFalse("无资源决策写回时完整成功必须 clean");
        codecs.Applied.Should().Contain("traceviewer");
    }

    [Fact]
    public async Task Open_Partial_Finalize_Commits_No_Path()
    {
        var fixture = NewCoordinatorWithRecovery();
        var source = WriteDocument(DocumentWithResourcesAndState());
        var coordinator = fixture.Coordinator.WithCodecs(new RecordingCodecRegistry().Registry);
        string? committedPath = "sentinel";
        var commits = 0;
        coordinator.WorkspacePathCommitted += p =>
        {
            commits++;
            committedPath = p;
        };
        fixture.Shell.MaterializeHandler =
            _ => throw new InvalidOperationException("materialize boom");
        fixture.Host.StageAsync(
                Arg.Any<WorkspaceRecoveryInspection>(),
                Arg.Any<WorkspaceRestorePlan>(), Arg.Any<WorkspaceDecisionSet>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => StagedWithBinding(
                WorkspaceSourceDomain.TraceViewer,
                WorkspaceStartupDocuments.PersistedSourceId,
                "runtime-finalize", "traceviewer"));

        var result = await coordinator.OpenAsync(source, null);

        result.Ok.Should().BeFalse();
        result.Message.Should().Contain("部分恢复");
        commits.Should().Be(1);
        committedPath.Should().BeNull("部分恢复只能提交无标题身份");
        fixture.Session.CurrentPath.Should().BeNull();
        fixture.Session.IsDirty.Should().BeTrue();
        coordinator.IsPartialRestore.Should().BeTrue();
    }

    private sealed class ScriptedBindingChoicePrompt(string runtimeSourceId)
        : IWorkspaceResourceChoicePrompt
    {
        public bool Asked { get; private set; }

        public WorkspaceResourceChoiceResult Ask(WorkspaceRestorePlan plan, Window? owner)
        {
            Asked = true;
            var choice = plan.Bindings.Single(
                b => b.Outcome == WorkspaceLocatorOutcome.Choice);
            return new WorkspaceResourceChoiceResult([], [
                new WorkspaceBindingDecision(
                    choice.Binding.Key, WorkspaceDecisionKind.UseNew, runtimeSourceId),
            ], false);
        }
    }

    private sealed class FailingHost : IWorkspaceRecoveryHost
    {
        public bool FailOnCommit { get; set; }

        public int CommitCalls { get; private set; }

        public int StageCalls { get; private set; }

        public Func<WorkspaceResourceParseResult, WorkspaceRecoveryInspection>? InspectionFactory
        { get; set; }

        public IReadOnlyList<WorkspaceLiveSource> LiveSources { get; set; } = [];

        public IReadOnlyList<string> RestoredResourceIds { get; set; } = [];

        public IReadOnlyList<string> RestoredBindingKeys { get; set; } = [];

        public Exception? CaptureError { get; set; }

        public Task<WorkspaceRecoveryInspection> InspectAsync(
            WorkspaceResourceParseResult parsed, string workspacePath, CancellationToken ct)
            => Task.FromResult(InspectionFactory?.Invoke(parsed)
                ?? new WorkspaceRecoveryInspection(
                    new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>(),
                    new Dictionary<string, TraceSessionBundleDto>(),
                    new Dictionary<string, string>()));

        public Task<WorkspaceStagedSession> StageAsync(
            WorkspaceRecoveryInspection inspection, WorkspaceRestorePlan plan,
            WorkspaceDecisionSet decisions, CancellationToken ct)
        {
            StageCalls++;
            return Task.FromResult(new WorkspaceStagedSession(
                null, null, [], null, RestoredResourceIds, RestoredBindingKeys));
        }

        public void Commit(WorkspaceStagedSession staged)
        {
            CommitCalls++;
            if (FailOnCommit) throw new InvalidOperationException("post-swap boom");
        }

        public void Discard(WorkspaceStagedSession staged) { }

        public Task<IReadOnlyList<WorkspaceLiveSource>> CaptureLiveSourcesAsync(CancellationToken ct)
        {
            if (CaptureError is not null) throw CaptureError;
            return Task.FromResult(LiveSources);
        }
    }

    private sealed class ThrowIfAskedChoicePrompt : IWorkspaceResourceChoicePrompt
    {
        public WorkspaceResourceChoiceResult Ask(WorkspaceRestorePlan plan, Window? owner)
            => throw new InvalidOperationException("choice prompt must not be asked");
    }

    private sealed class SkipAllChoicePrompt : IWorkspaceResourceChoicePrompt
    {
        public WorkspaceResourceChoiceResult Ask(WorkspaceRestorePlan plan, Window? owner)
            => new([], [], false);
    }

    private sealed class CancellingChoicePrompt : IWorkspaceResourceChoicePrompt
    {
        public WorkspaceResourceChoiceResult Ask(WorkspaceRestorePlan plan, Window? owner)
            => WorkspaceResourceChoiceResult.Cancel();
    }

    private sealed class UseAsNewChoicePrompt(string resourceId) : IWorkspaceResourceChoicePrompt
    {
        public WorkspaceResourceChoiceResult Ask(WorkspaceRestorePlan plan, Window? owner)
            => new([new WorkspaceResourceDecision(resourceId, WorkspaceDecisionKind.UseAsNew, null)], [], false);
    }
}

/// <summary>测试用三向提示：固定返回指定选择，并可记录询问时机。</summary>
internal sealed class ScriptedClosePrompt(
    WorkspaceCloseChoice choice, Action? onAsk = null) : IWorkspaceClosePrompt
{
    public WorkspaceCloseChoice Ask(string title, string message, Window? owner)
    {
        onAsk?.Invoke();
        return choice;
    }
}

/// <summary>首次询问抛异常、之后固定返回选择；用于验证提示异常后仍能重新关闭。</summary>
internal sealed class ThrowOnceClosePrompt(WorkspaceCloseChoice then) : IWorkspaceClosePrompt
{
    private int _calls;

    public WorkspaceCloseChoice Ask(string title, string message, Window? owner)
        => ++_calls == 1
            ? throw new InvalidOperationException("prompt boom")
            : then;
}
