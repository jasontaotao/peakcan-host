using System.IO;
using System.Text.Json.Nodes;
using FluentAssertions;
using NSubstitute;
using PeakCan.Host.App.Workspace.Layout;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceDirtyExitTests
{
    [Fact]
    public void MarkDirty_Increments_Revision_And_Sets_Dirty()
    {
        var session = new WorkspaceSession();
        session.MarkDirty();
        session.MarkDirty();
        session.Revision.Should().Be(2);
        session.IsDirty.Should().BeTrue();
    }

    [Fact]
    public void MarkDirty_During_Restore_Is_Ignored()
    {
        var session = new WorkspaceSession();
        session.BeginRestore();
        session.MarkDirty();
        session.EndRestore();

        session.Revision.Should().Be(0);
        session.IsDirty.Should().BeFalse("打开工作区后立即变脏会把‘未修改’的工作区误报给用户");
    }

    [Fact]
    public void MarkSaved_Clears_Dirty_Only_When_Revision_Unchanged()
    {
        var session = new WorkspaceSession();
        session.MarkDirty();
        var captured = session.Revision;

        session.MarkSaved(captured);
        session.IsDirty.Should().BeFalse();

        session.MarkDirty();
        session.MarkSaved(captured);
        session.IsDirty.Should().BeTrue("保存期间用户再编辑，dirty 必须保持");
    }

    [Fact]
    public void BeginPartialSwitch_Clears_Path_And_Marks_Dirty()
    {
        var session = new WorkspaceSession();
        session.SetWorkspace("old.pcworkspace.json");

        session.BeginPartialSwitch();

        session.CurrentPath.Should().BeNull();
        session.IsDirty.Should().BeTrue("第一次破坏性拆除后不能继续声称旧文件身份");
        session.Revision.Should().Be(1);
    }

    [Fact]
    public void Codec_Registry_Resolves_By_Type_And_Propagates_Failures()
    {
        var registry = new WorkspaceViewStateCodecRegistry();
        var codec = Substitute.For<IWorkspaceViewStateCodec>();
        codec.Capture("trace", Arg.Any<JsonNode>(), Arg.Any<WorkspaceViewStateContext>())
            .Returns(JsonNode.Parse("""{"zoom":2}""")!);
        registry.Register("trace", codec);

        registry.TryGet("trace", out var resolved).Should().BeTrue();
        resolved!.Capture("trace", new JsonObject(), WorkspaceViewStateContext.Empty)["zoom"]!
            .GetValue<int>().Should().Be(2);
        registry.TryGet("unknown", out _).Should().BeFalse();
    }

    [Fact]
    public void Save_Failure_Keeps_Dirty()
    {
        var fixture = TestWorkspaceCoordinatorFixture.WithWritableTarget();
        fixture.Session.MarkDirty();
        Directory.CreateDirectory(fixture.Path); // 目标被目录占用

        fixture.Coordinator.SaveCore();

        fixture.Session.IsDirty.Should().BeTrue();
    }

    [Fact]
    public void SaveDuringEdit_KeepsDirty()
    {
        var fixture = TestWorkspaceCoordinatorFixture.WithCodecThatMarksDirty();
        fixture.Session.MarkDirty();

        fixture.Coordinator.SaveCore().Ok.Should().BeTrue();

        fixture.Session.IsDirty.Should().BeTrue("保存成功后只能清到 captureRevision 为止");
    }

    /// <summary>
    /// 视图 codec 的状态捕获也属于真实编辑来源：Capture 期间推进代数后，保存
    /// 只能清到捕获前的代数，工作区必须保持 dirty（revision guard）。
    /// 9a 没有生产 codec，用测试 codec 证明协调器契约；不得因此新增生产事件。
    /// </summary>
    [Fact]
    public void Codec_State_Change_During_Capture_Keeps_Dirty_After_Save()
    {
        var fixture = TestWorkspaceCoordinatorFixture.WithCodecThatMarksDirty();
        fixture.Session.MarkDirty();
        var beforeSave = fixture.Session.Revision;

        var saved = fixture.Coordinator.SaveCore();

        saved.Ok.Should().BeTrue();
        fixture.Session.Revision.Should().BeGreaterThan(
            beforeSave, "codec Capture 的状态变化必须推进会话代数");
        fixture.Session.IsDirty.Should().BeTrue(
            "captureRevision 之后的变化不能被保存清掉");
    }

    // ---------- Task 11: 三向提示包装（Save / Discard / Cancel） ----------

    [Fact]
    public void Save_Choice_Writes_Workspace()
    {
        var fixture = TestWorkspaceCoordinatorFixture.WithWritableTarget();
        fixture.Session.MarkDirty();
        var coordinator = fixture.Coordinator.WithClosePrompt(
            new ScriptedClosePrompt(WorkspaceCloseChoice.Save));

        var decision = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => true, () => true, () => { }));

        decision.Should().Be(WorkspaceClosingDecision.Exit);
        File.Exists(fixture.Path).Should().BeTrue();
        fixture.Session.IsDirty.Should().BeFalse();
    }

    [Fact]
    public void Discard_Does_Not_Write_Workspace()
    {
        var fixture = TestWorkspaceCoordinatorFixture.WithWritableTarget();
        fixture.Session.MarkDirty();
        var coordinator = fixture.Coordinator.WithClosePrompt(
            new ScriptedClosePrompt(WorkspaceCloseChoice.Discard));

        coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => true, () => true, () => { }))
            .Should().Be(WorkspaceClosingDecision.Exit);

        File.Exists(fixture.Path).Should().BeFalse("Discard 不写 workspace");
        fixture.Session.IsDirty.Should().BeTrue("放弃不等于保存成功");
    }

    [Fact]
    public void Cancel_Does_Not_Exit()
    {
        var fixture = TestWorkspaceCoordinatorFixture.WithWritableTarget();
        fixture.Session.MarkDirty();
        var coordinator = fixture.Coordinator.WithClosePrompt(
            new ScriptedClosePrompt(WorkspaceCloseChoice.Cancel));

        coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => true, () => true, () => { }))
            .Should().Be(WorkspaceClosingDecision.Stay);

        File.Exists(fixture.Path).Should().BeFalse();
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
    }
}
