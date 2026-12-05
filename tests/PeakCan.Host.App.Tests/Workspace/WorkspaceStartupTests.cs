using System.IO;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.App.Workspace.Registry;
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
}
