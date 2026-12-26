using FluentAssertions;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Tests.Services.Measurement;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.Infrastructure.Channel;
using Xunit;

// FakeParticipant 在 PeakCan.Host.App.Tests.Services.Measurement 命名空间，
// 与本类不同命名空间，所以上面的 using 是必要的（不是冗余）。

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// Task 10：壳的顶部测量状态文字与全局开始/停止命令。
/// <para>
/// 这些用例只覆盖 VM 面（<see cref="AppShellViewModel.SetActiveViewInstance"/> 与命令可用性）。
/// 窗口接线（<c>AppShell</c> 订阅 <c>IWorkspaceDockHost.ActiveViewChanged</c> 再回调 VM）
/// 在 <c>Workspace/AvalonDockHostActiveViewTests</c> 与 <c>Workspace/ViewDataSourceTests</c> 里验证。
/// </para>
/// <para>
/// 修正（M5）：原文写的是「在 <c>AppShellDockShellTests</c> 的窗口级用例里验证」——
/// 那个类里根本没有 <c>ActiveViewChanged</c> 的用例，注释指错了地方。
/// </para>
/// </summary>
public class AppShellViewModelMeasurementTests
{
    [Fact]
    public void Without_A_Coordinator_The_Commands_Are_Disabled_Not_Throwing()
    {
        var vm = AppShellViewModelTests.NewVm();   // 既有辅助：不传协调器
        vm.MeasurementStatusText.Should().NotBeNull(
            "没有协调器时状态文字必须有一个确定的文案，不得抛异常");
        vm.StartMeasurementCommand.CanExecute(null).Should().BeFalse(
            "没有协调器就没有采集控制，按钮必须置灰而不是点了报错");
    }

    [Fact]
    public void Status_Text_Says_Unknown_When_No_Active_View()
    {
        var vm = AppShellViewModelTests.NewVm();
        vm.SetActiveViewInstance(null, null);
        vm.MeasurementStatusText.Should().Contain("—",
            "取不到活动视图时显示「—」，不得默认成「实时」");
    }

    [Fact]
    public void ActiveSourceText_ShowsNotSelectedWhenNoSource()
    {
        var vm = AppShellViewModelTests.NewVm();
        vm.SetActiveViewInstance(null, null);

        vm.ActiveSourceText.Should().Be("未选择");
    }

    [Fact]
    public void ActiveSourceText_IncludesTitleKindAndDetail()
    {
        var vm = AppShellViewModelTests.NewVm();
        vm.SetActiveViewInstance(
            "uds.logAnalysis", ViewDataSource.OfflineReadOnly, "日志分析", "run.asc · 2");

        vm.ActiveSourceText.Should().Contain("日志分析");
        vm.ActiveSourceText.Should().Contain("离线只读");
        vm.ActiveSourceText.Should().Contain("run.asc");
        vm.ActiveSourceText.Should().Contain("2");
        vm.MeasurementStatusText.Should().Contain("离线只读");
    }

    [Fact]
    public void RightPanelFocus_DoesNotChangeMainSource_ButUpdatesCloseTarget()
    {
        var vm = AppShellViewModelTests.NewVm();
        vm.SetActiveViewInstance("trace", ViewDataSource.Realtime, "追踪", null);
        vm.SetActivePageView("send", "发送");

        vm.ActiveSourceText.Should().Contain("追踪");
        vm.FocusedViewInstanceId.Should().Be("send");
        vm.CloseViewMenuHeader.Should().Contain("发送");
        vm.CloseViewMenuHeader.Should().NotContain("追踪");
    }

    [Fact]
    public void Status_Text_Reflects_Replay_For_The_Replay_View()
    {
        var vm = AppShellViewModelTests.NewVm();
        vm.SetActiveViewInstance("replay", ViewDataSource.Replay, "回放", null);
        vm.ActiveDataSource.Should().Be(ViewDataSource.Replay);
        vm.ActiveSourceText.Should().Be("回放");
        vm.MeasurementStatusText.Should().Contain("回放");
    }

    [Fact]
    public void Status_Text_Lists_Active_Participants()
    {
        var p = new FakeParticipant("周期发送");
        p.SetActive(true);
        var coordinator = new GlobalMeasurementCoordinator([p], null, null);
        var vm = AppShellViewModelTests.NewVm(measurementCoordinator: coordinator);

        vm.MeasurementStatusText.Should().Contain("周期发送",
            "顶部要能看出哪些任务在跑（总 spec §6.4）");
    }

    [Fact]
    public void Status_Text_Refreshes_When_A_Participant_Becomes_Active_After_Vm_Construction()
    {
        // 宏观状态可能仍是 Running（CAN 采集一直 active），但任务列表变了。
        // 若只订阅 StateChanged，这条文案会停在旧列表上——用户新启的周期发送看不见。
        var can = new FakeParticipant("CAN 采集");
        can.SetActive(true);
        var cyclic = new FakeParticipant("周期发送");
        var coordinator = new GlobalMeasurementCoordinator([can, cyclic], null, null);
        var vm = AppShellViewModelTests.NewVm(measurementCoordinator: coordinator);

        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        cyclic.SetActive(true);

        raised.Should().Contain(nameof(AppShellViewModel.MeasurementStatusText),
            "参与者增删必须刷新顶部文案，不能只在宏观状态变化时才刷");
        vm.MeasurementStatusText.Should().Contain("周期发送");
    }

    [Fact]
    public async Task AcquisitionStop_ShowsAppStoppedHardwareConnected()
    {
        var router = new ChannelRouter();
        var p = new CanAcquisitionParticipant(router);
        var coordinator = new GlobalMeasurementCoordinator([p], null, null);
        var vm = AppShellViewModelTests.NewVm(measurementCoordinator: coordinator);

        await vm.StopMeasurementCommand.ExecuteAsync(null);

        vm.MeasurementStatusText.Should().Contain("采集已停，设备仍连接");
        vm.StatusMessage.Should().Contain("保留连接");
    }

    [Fact]
    public void Start_Is_Disabled_When_Not_Connected()
    {
        // 未连接时没有采集源，按 Start 只会得到一堆「未启动」。
        var p = new FakeParticipant("CAN 采集");
        p.SetActive(true);
        var coordinator = new GlobalMeasurementCoordinator([p], null, null);
        var vm = AppShellViewModelTests.NewVm(measurementCoordinator: coordinator);

        vm.IsConnected.Should().BeFalse("前置条件：测试构造的 VM 没有连接");
        vm.StartMeasurementCommand.CanExecute(null).Should().BeFalse(
            "没有采集源时全局 Start 必须置灰（§6.2 / §11.7）");
    }

    [Fact]
    public void Status_Text_Explains_Why_Start_Is_Disabled_When_No_Online_Source()
    {
        // 总 spec §6.2 原文：全局 Start 只在没有任何可用连接或采集配置时禁用，
        // 并显示「当前无在线采集源」。只把按钮置灰而不说原因，用户不知道为什么。
        var p = new FakeParticipant("CAN 采集");
        var coordinator = new GlobalMeasurementCoordinator([p], null, null);
        var vm = AppShellViewModelTests.NewVm(measurementCoordinator: coordinator);

        vm.IsConnected.Should().BeFalse("前置条件：测试构造的 VM 没有连接");
        vm.MeasurementStatusText.Should().Contain("当前无在线采集源",
            "Start 被禁用时必须显示原因（§6.2 原文）");
    }

    [Fact]
    public async Task Status_Text_Drops_The_No_Source_Hint_When_Connected()
    {
        // 已连接时不能再显示「当前无在线采集源」——那是事实错误。
        var p = new FakeParticipant("CAN 采集");
        var coordinator = new GlobalMeasurementCoordinator([p], null, null);
        var vm = AppShellViewModelTests.NewVmWithFactory(
            new AppShellViewModelTests.FakeChannelFactory(), measurementCoordinator: coordinator);

        vm.SelectedChannel = new PeakCan.Host.Core.ChannelInfo(0x51, "USB1");
        await vm.ConnectCommand.ExecuteAsync(null);
        vm.IsConnected.Should().BeTrue("前置条件：连接成功");

        vm.MeasurementStatusText.Should().NotContain("当前无在线采集源",
            "已连接时有采集源，不得再提示无源");
        vm.StartMeasurementCommand.CanExecute(null).Should().BeTrue(
            "已连接时全局 Start 必须可用（§6.2）");
    }
}
