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

    // ---------- 未命名工作区关闭保存：必须先问路径 ----------
    //
    // 症状（用户报告）：未命名工作区关窗 → 三向提示点「是」→ 窗口关了，
    // 什么都没写盘，下次打开一切照旧。
    // 根因：普通关闭路径直接调 SaveCore，而 SaveCore 在 CurrentPath 为 null 时
    // 只返回 InvalidPath、不弹另存为对话框（那是启动关闭路径独有的兜底）。

    [Fact]
    public void Save_Choice_On_Untitled_Asks_For_Path_And_Writes()
    {
        var fixture = TestWorkspaceCoordinatorFixture.WithUntitledSession();
        fixture.Session.CurrentPath.Should().BeNull("夹具前提：未命名会话");
        var coordinator = fixture.Coordinator.WithClosePrompt(
            new ScriptedClosePrompt(WorkspaceCloseChoice.Save));

        var asked = 0;
        var decision = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => true, () => true, () => { },
            ChooseSavePath: _ => { asked++; return fixture.Path; }));

        decision.Should().Be(WorkspaceClosingDecision.Exit);
        asked.Should().Be(1, "未命名工作区点「是」必须先问另存路径，否则 SaveCore 只会失败");
        File.Exists(fixture.Path).Should().BeTrue("用户点「是」就必须真的写盘");
        fixture.Session.CurrentPath.Should().Be(fixture.Path, "另存成功后会话身份接管新路径");
        fixture.Session.IsDirty.Should().BeFalse();
    }

    [Fact]
    public void Save_Choice_On_Untitled_Cancelled_Path_Keeps_Window_Open()
    {
        var fixture = TestWorkspaceCoordinatorFixture.WithUntitledSession();
        var coordinator = fixture.Coordinator.WithClosePrompt(
            new ScriptedClosePrompt(WorkspaceCloseChoice.Save));

        var asked = 0;
        var decision = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => true, () => true, () => { },
            ChooseSavePath: _ => { asked++; return null; }));

        decision.Should().Be(WorkspaceClosingDecision.Stay,
            "在另存为对话框里取消 = 取消关闭，不能悄悄退出");
        asked.Should().Be(1, "必须真的弹过路径选择器——不弹就直接 Stay 是假通过");
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
        fixture.Session.IsDirty.Should().BeTrue();
        File.Exists(fixture.Path).Should().BeFalse();
    }

    [Fact]
    public void Save_Choice_On_Untitled_Does_Not_Ask_Path_When_Already_Named()
    {
        var fixture = TestWorkspaceCoordinatorFixture.WithWritableTarget();
        fixture.Session.MarkDirty();
        var coordinator = fixture.Coordinator.WithClosePrompt(
            new ScriptedClosePrompt(WorkspaceCloseChoice.Save));

        var asked = 0;
        coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => true, () => true, () => { },
            ChooseSavePath: _ => { asked++; return null; }))
            .Should().Be(WorkspaceClosingDecision.Exit);

        asked.Should().Be(0, "已有身份时不得无谓弹另存为对话框");
        File.Exists(fixture.Path).Should().BeTrue();
    }

    [Fact]
    public void Save_Choice_On_Untitled_SaveAs_Failure_Keeps_Window_Open()
    {
        var fixture = TestWorkspaceCoordinatorFixture.WithUntitledSession();
        // 目标被目录占用 → 写盘必失败。
        Directory.CreateDirectory(fixture.Path);
        var coordinator = fixture.Coordinator.WithClosePrompt(
            new ScriptedClosePrompt(WorkspaceCloseChoice.Save));

        WorkspaceSaveResult? reported = null;
        var asked = 0;
        var decision = coordinator.HandleClosing(
            null,
            new WorkspaceClosingHooks(
                () => true, () => true, () => { },
                ChooseSavePath: _ => { asked++; return fixture.Path; }),
            onSaveFailure: failure => reported = failure);

        decision.Should().Be(WorkspaceClosingDecision.Stay, "保存失败不能关闭窗口");
        asked.Should().Be(1, "必须先问路径再尝试写盘");
        reported.Should().NotBeNull("失败必须上报给壳，否则用户看到「点了没反应」");
        reported!.Ok.Should().BeFalse();
        // 失败必须来自真实写盘尝试，不能是 SaveCore 的未命名兜底
        // （那个兜底连磁盘都不碰，正是「点了没反应」的根因）。
        (reported.Message ?? "").Should().NotContain("尚未命名",
            "失败必须来自真实写盘尝试，而不是「未命名所以不写」的兜底");
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
        fixture.Session.IsDirty.Should().BeTrue();
    }

    [Fact]
    public void Save_Choice_On_Untitled_Throwing_Chooser_Cancels_Close()
    {
        var fixture = TestWorkspaceCoordinatorFixture.WithUntitledSession();
        var coordinator = fixture.Coordinator.WithClosePrompt(
            new ScriptedClosePrompt(WorkspaceCloseChoice.Save));

        var asked = 0;
        var decision = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => true, () => true, () => { },
            ChooseSavePath: _ => { asked++; throw new IOException("dialog boom"); }));

        decision.Should().Be(WorkspaceClosingDecision.Stay);
        asked.Should().Be(1, "异常路径也必须真的走到了路径选择器");
        coordinator.State.Should().Be(WorkspaceOperation.Idle, "异常也不得悬挂 attempt");
        File.Exists(fixture.Path).Should().BeFalse();
    }
}
