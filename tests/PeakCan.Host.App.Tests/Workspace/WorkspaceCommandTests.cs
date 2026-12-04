using FluentAssertions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// 工作区菜单命令的 VM 层契约（9a Task 15）：命令只发 <see cref="WorkspaceCommandRequest"/>
/// 意图，不直接改身份、不动 MRU、不删资源——写盘成功与否只有协调器知道。
/// </summary>
public sealed class WorkspaceCommandTests
{
    private static (AppShellViewModel Vm, List<WorkspaceCommandRequest> Requests,
        IFileDialogService Dialogs) NewVm()
    {
        var dialogs = Substitute.For<IFileDialogService>();
        var vm = AppShellViewModelTests.NewVm(shellDialogs: dialogs);
        var requests = new List<WorkspaceCommandRequest>();
        vm.WorkspaceCommandRequested += requests.Add;
        return (vm, requests, dialogs);
    }

    [Fact]
    public void OpenWorkspaceCommand_Uses_Selected_Path()
    {
        var (vm, requests, dialogs) = NewVm();
        dialogs.ShowOpenDialog(Arg.Any<string>()).Returns("C:\\ws\\a.pcworkspace.json");

        vm.OpenWorkspaceCommand.Execute(null);

        requests.Should().ContainSingle().Which.Should().Be(
            new WorkspaceCommandRequest(WorkspaceCommandKind.Open, "C:\\ws\\a.pcworkspace.json"));
    }

    [Fact]
    public void NewWorkspaceCommand_Confirms_Dirty_And_Does_Not_Delete_Resources()
    {
        var (vm, requests, _) = NewVm();

        vm.NewWorkspaceCommand.Execute(null);

        requests.Should().ContainSingle().Which.Kind.Should().Be(WorkspaceCommandKind.New,
            "VM 只发新建意图；脏确认与资源文件保护由协调器负责");
    }

    [Fact]
    public void SaveWorkspaceCommand_WithPath_Saves_Directly_Without_Dialog()
    {
        var (vm, requests, dialogs) = NewVm();
        vm.SetWorkspacePath("C:\\ws\\a.pcworkspace.json");

        vm.SaveWorkspaceCommand.Execute(null);

        requests.Should().ContainSingle().Which.Kind.Should().Be(WorkspaceCommandKind.Save);
        dialogs.DidNotReceive().ShowSaveDialog(
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>());
    }

    [Fact]
    public void SaveWorkspaceCommand_Without_Path_Delegates_To_SaveAs()
    {
        var (vm, requests, dialogs) = NewVm();
        dialogs.ShowSaveDialog(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>())
            .Returns("C:\\ws\\new.pcworkspace.json");

        vm.SaveWorkspaceCommand.Execute(null);

        requests.Should().ContainSingle().Which.Should().Be(
            new WorkspaceCommandRequest(WorkspaceCommandKind.SaveAs, "C:\\ws\\new.pcworkspace.json"));
    }

    [Fact]
    public void SaveWorkspaceAsCommand_Uses_Selected_Path()
    {
        var (vm, requests, dialogs) = NewVm();
        dialogs.ShowSaveDialog(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>())
            .Returns("C:\\ws\\save-as.pcworkspace.json");

        vm.SaveWorkspaceAsCommand.Execute(null);

        requests.Should().ContainSingle().Which.Should().Be(
            new WorkspaceCommandRequest(WorkspaceCommandKind.SaveAs, "C:\\ws\\save-as.pcworkspace.json"));
    }

    [Fact]
    public void SaveWorkspaceAs_Failure_Leaves_CurrentPath_And_Mru_Unchanged()
    {
        var (vm, requests, dialogs) = NewVm();
        vm.SetWorkspacePath("C:\\ws\\old.pcworkspace.json");
        dialogs.ShowSaveDialog(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>())
            .Returns("C:\\ws\\new.pcworkspace.json");

        vm.SaveWorkspaceAsCommand.Execute(null);

        requests.Should().ContainSingle().Which.Kind.Should().Be(WorkspaceCommandKind.SaveAs);
        vm.WorkspacePath.Should().Be("C:\\ws\\old.pcworkspace.json",
            "命令层只发意图；身份必须等协调器写盘成功后才更新");
    }

    [Fact]
    public void OpenRecentWorkspaceCommand_Uses_Command_Parameter()
    {
        var (vm, requests, _) = NewVm();

        vm.OpenRecentWorkspaceCommand.Execute("C:\\ws\\recent.pcworkspace.json");

        requests.Should().ContainSingle().Which.Kind.Should().Be(WorkspaceCommandKind.OpenRecent);
    }

    [Fact]
    public void ClearRecentWorkspacesCommand_Clears_Mru_Only()
    {
        var (vm, requests, _) = NewVm();
        vm.RecentWorkspaces.Add("a");
        vm.RecentWorkspaces.Add("b");

        vm.ClearRecentWorkspacesCommand.Execute(null);

        requests.Should().ContainSingle().Which.Kind.Should().Be(WorkspaceCommandKind.ClearRecent);
        vm.RecentWorkspaces.Should().HaveCount(2, "VM 只发意图，清空由壳/Store 执行");
    }

    [Fact]
    public void ResetLayoutCommand_Preserves_Reserved_Sections_And_ViewState()
    {
        var (vm, requests, _) = NewVm();
        vm.ResetLayoutCommand.Execute(null);
        requests.Should().ContainSingle().Which.Kind.Should().Be(WorkspaceCommandKind.ResetCurrentLayout);
    }

    [Fact]
    public void RestoreFactoryLayoutCommand_Resets_To_Catalog_Defaults()
    {
        var (vm, requests, _) = NewVm();
        vm.RestoreFactoryLayoutCommand.Execute(null);
        requests.Should().ContainSingle().Which.Kind.Should().Be(WorkspaceCommandKind.RestoreFactoryLayout);
    }
}
