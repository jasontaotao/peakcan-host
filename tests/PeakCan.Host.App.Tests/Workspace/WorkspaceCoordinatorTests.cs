using System.IO;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Registry;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceCoordinatorTests
{
    private static (WorkspaceCoordinator Coordinator, TestWorkspaceShellAdapter Shell,
        WorkspaceSession Session, string Path) NewCoordinator(
        WorkspaceDocument? initial = null,
        WorkspaceViewStateCodecRegistry? codecs = null,
        WorkspaceViewRegistry? registry = null)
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
            new AlwaysSavePrompt(), new RecordingRecent(), NullLogger<WorkspaceCoordinator>.Instance);
        return (coordinator, shell, session, path);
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
        codec.Capture("trace").Returns(_ => throw new InvalidOperationException("codec boom"));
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
        codec.Capture("trace").Returns(_ =>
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
        codec.When(c => c.Capture("trace")).Do(_ => session.MarkDirty());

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
}
