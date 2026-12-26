using System.IO;
using FluentAssertions;
using PeakCan.Host.App.Tests.ViewModels.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class AppShellViewMenuTests
{
    [Fact]
    public void OpenView_Activates_Floating_View_By_Id()
    {
        var vm = AppShellViewModelTests.NewVm();
        var activated = new List<string>();
        vm.ViewActivated += activated.Add;

        vm.OpenViewCommand.Execute("hil");

        activated.Should().Equal("hil");
    }

    [Fact]
    public void OpenView_Selects_Main_Tab_View()
    {
        var vm = AppShellViewModelTests.NewVm();

        vm.OpenViewCommand.Execute("dbc");

        vm.SelectedMainTabIndex.Should().Be(vm.FindMainTabIndexByViewTypeId("dbc"),
            "主标签视图应复用原来 ShowDbc 的导航语义");
    }

    [Fact]
    public void OpenView_Hidden_Main_Tab_Reports_Status()
    {
        var vm = AppShellViewModelTests.NewVm();
        vm.ShowTraceTab = false;

        vm.OpenViewCommand.Execute("trace");

        vm.StatusMessage.Should().Contain("已隐藏");
        vm.StatusMessage.Should().Contain("工具")
            .And.Contain("主标签", "恢复入口已移到工具菜单，提示必须指向真实位置");
        vm.ShowTraceTab.Should().BeFalse("隐藏是用户意图，菜单不得强行恢复");
    }

    [Fact]
    public void OpenView_Script_Activates_Even_When_Already_Selected()
    {
        var vm = AppShellViewModelTests.NewVm();
        var scriptIndex = vm.FindMainTabIndexByViewTypeId("script");
        vm.SelectedMainTabIndex = scriptIndex;
        var activated = new List<string>();
        vm.ViewActivated += activated.Add;

        vm.OpenViewCommand.Execute("script");

        activated.Should().Contain("script",
            "脚本是浮动视图，索引已是脚本时也必须显式发意图把它置前");
    }

    [Fact]
    public void OpenView_Record_Toggles_Instead_Of_Activating()
    {
        var vm = AppShellViewModelTests.NewVm();
        var toggles = 0;
        vm.ToggleRecordingPanelRequested += () => toggles++;

        vm.OpenViewCommand.Execute("record");

        toggles.Should().Be(1, "录制菜单项是开/关切换，不是裸激活");
    }

    [Fact]
    public void OpenView_Bench_Without_Vm_Reports_Status()
    {
        var vm = AppShellViewModelTests.NewVm();
        var activated = new List<string>();
        vm.ViewActivated += activated.Add;

        vm.OpenViewCommand.Execute("bench");

        vm.StatusMessage.Should().Contain("台架面板不可用");
        activated.Should().BeEmpty();
    }

    [Fact]
    public void OpenView_Bench_With_Vm_Activates()
    {
        using var bench = new BenchPanelHarness();
        var vm = AppShellViewModelTests.NewVm(benchVm: bench.Vm);
        var activated = new List<string>();
        vm.ViewActivated += activated.Add;

        vm.OpenViewCommand.Execute("bench");

        activated.Should().Equal("bench");
    }

    [Fact]
    public void OpenView_Ecu_Editor_Seeds_From_Hil_Path_And_Activates()
    {
        var vm = AppShellViewModelTests.NewVm();
        var domains = AppShellViewModelTests.DomainsOf(vm);
        var path = Path.Combine(Path.GetTempPath(), $"ecu-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, "{}");
        try
        {
            domains.Hil.EcuScriptPath = path;
            var activated = new List<string>();
            vm.ViewActivated += activated.Add;

            vm.OpenViewCommand.Execute("ecu.editor");

            activated.Should().Equal("ecu.editor");
            domains.EcuEditor.FilePath.Should().Be(path, "菜单打开必须先把 HIL 当前脚本种进编辑器");
            domains.EcuEditor.EditorText.Should().NotBeEmpty();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void OpenView_Right_Panel_View_Syncs_Selected_Tab()
    {
        var vm = AppShellViewModelTests.NewVm();

        vm.OpenViewCommand.Execute("send");

        vm.SelectedRightTabIndex.Should().Be(vm.FindRightTabIndexByViewTypeId("send"));
    }

    [Fact]
    public void OpenView_Unknown_Id_Reports_Status()
    {
        var vm = AppShellViewModelTests.NewVm();
        vm.KnownViewTypeIds = new HashSet<string>(StringComparer.Ordinal) { "trace" };

        vm.OpenViewCommand.Execute("does-not-exist");

        vm.StatusMessage.Should().Contain("未知视图");
    }

    [Fact]
    public void OpenView_Empty_Id_Reports_Status()
    {
        var vm = AppShellViewModelTests.NewVm();

        vm.OpenViewCommand.Execute(null);

        vm.StatusMessage.Should().Contain("未知视图");
    }
}
