using FluentAssertions;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.App.Workspace.Registry;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// §5.2.1 / §3.2：UDS 关闭的条件确认。判定本体是静态纯函数，
/// 便于脱离 WPF 实例断言「什么时候该问、问什么」。
/// </summary>
public sealed class AppShellViewModelUdsCloseTests
{
    [Fact]
    public void Closing_The_Last_Uds_View_While_Flashing_Asks_For_Confirmation()
    {
        var reason = AppShell.ClosePromptReasonForTest(
            isUdsView: true, isLastLiveUds: true, isFlashing: true, hasUnsavedTransportEdits: false);

        reason.Should().NotBeNull("刷写中关最后一个诊断视图会中止刷写，必须确认");
        reason.Should().Contain("刷写", "文案必须说清会发生什么");
    }

    [Fact]
    public void Closing_A_Uds_View_That_Is_Not_The_Last_Does_Not_Ask()
    {
        var reason = AppShell.ClosePromptReasonForTest(
            isUdsView: true, isLastLiveUds: false, isFlashing: true, hasUnsavedTransportEdits: false);

        reason.Should().BeNull(
            "关 uds.did 但 uds.session 还开着时刷写不受影响，不该打扰用户");
    }

    [Fact]
    public void Closing_The_Session_View_With_Unsaved_Transport_Edits_Asks()
    {
        var reason = AppShell.ClosePromptReasonForTest(
            isUdsView: true, isLastLiveUds: true, isFlashing: false, hasUnsavedTransportEdits: true);

        reason.Should().NotBeNull("通信参数有未应用编辑时关 uds.session，改动会丢，必须确认");
        reason.Should().Contain("通信参数");
    }

    [Fact]
    public void Closing_The_Last_Uds_View_When_Idle_Does_Not_Ask()
    {
        var reason = AppShell.ClosePromptReasonForTest(
            isUdsView: true, isLastLiveUds: true, isFlashing: false, hasUnsavedTransportEdits: false);

        reason.Should().BeNull("没有任何危险时不要打扰用户");
    }

    [Fact]
    public void Closing_A_Non_Uds_View_Never_Asks_Here()
    {
        var reason = AppShell.ClosePromptReasonForTest(
            isUdsView: false, isLastLiveUds: false, isFlashing: true, hasUnsavedTransportEdits: true);

        reason.Should().BeNull(
            "非 UDS 视图的条件确认归各自的分支（Replay/Script 走 policy 的 Confirm 修饰），"
            + "UDS 这条谓词不得越界");
    }

    [Fact]
    public void Flashing_Takes_Priority_Over_Unsaved_Edits_In_The_Message()
    {
        var reason = AppShell.ClosePromptReasonForTest(
            isUdsView: true, isLastLiveUds: true, isFlashing: true, hasUnsavedTransportEdits: true);

        reason.Should().Contain("刷写",
            "两个条件同时成立时，中止刷写是更严重的后果，文案必须先说它");
    }

    // ---- §5.2.3：policy 解析本身 ----

    [Fact]
    public void Closing_A_Uds_View_That_Is_Not_The_Last_Resolves_To_Remove_Without_Stop()
    {
        var policy = AppShell.ResolveClosePolicyForTest("uds.did", isLastLiveUds: false);

        policy.Destination.Should().Be(CloseDestination.Remove);
        policy.Modifiers.Should().NotHaveFlag(CloseModifier.DomainStop,
            "同伴还开着时不停任何东西");
        policy.Modifiers.Should().NotHaveFlag(CloseModifier.Confirm,
            "同伴还开着时也不该打扰用户");
    }

    [Fact]
    public void Closing_The_Last_Uds_View_Resolves_To_Remove_Stop_And_Confirm()
    {
        var policy = AppShell.ResolveClosePolicyForTest("uds.session", isLastLiveUds: true);

        policy.Destination.Should().Be(CloseDestination.Remove);
        policy.Modifiers.Should().HaveFlag(CloseModifier.DomainStop, "最后一个要停 5 项");
        policy.Modifiers.Should().HaveFlag(CloseModifier.Confirm,
            "spec §5.3/§9.1：最后一个恰好是 uds.flash 时（或刷写中）必须先确认。"
            + "缺 Confirm 位会让 TryClose 跳过确认委托，刷写被静默中止");
    }

    [Fact]
    public void Closing_A_Flash_View_That_Is_Not_The_Last_Never_Confirms()
    {
        var policy = AppShell.ResolveClosePolicyForTest("uds.flash", isLastLiveUds: false);

        policy.Modifiers.Should().NotHaveFlag(CloseModifier.Confirm,
            "§5.3：关 uds.flash 但别的 uds.* 还开着时，刷写继续跑，不确认");
        policy.Modifiers.Should().NotHaveFlag(CloseModifier.DomainStop);
    }

    [Fact]
    public void The_Uds_Branch_Only_Covers_Uds_Type_Ids()
    {
        // 第 6 批：Bench 关闭必须复用旧窗口的领域停止（停表 + 清武装），
        // 但不能退化成默认 Hide；旧窗口关闭没有确认，这里也不加 Confirm。
        var bench = AppShell.ResolveClosePolicyForTest("bench", isLastLiveUds: false);
        bench.Destination.Should().Be(CloseDestination.Remove);
        bench.Modifiers.Should().HaveFlag(CloseModifier.DomainStop);
        bench.Modifiers.Should().NotHaveFlag(CloseModifier.Confirm);

        AppShell.ResolveClosePolicyForTest("replay", isLastLiveUds: true)
            .Modifiers.Should().HaveFlag(CloseModifier.Confirm,
                "Replay 的 policy 由它自己的分支决定，不受 UDS 的「最后一个」判定影响");
        AppShell.ResolveClosePolicyForTest("trace", isLastLiveUds: true)
            .Destination.Should().Be(CloseDestination.Hide);
        AppShell.ResolveClosePolicyForTest(null, isLastLiveUds: true)
            .Destination.Should().Be(CloseDestination.Hide, "未知类型落到默认 Hide");
    }

    // ---- §5.2a：产品级关闭入口 ----

    [Fact]
    public void The_Active_View_Instance_Id_Is_Retained()
    {
        var vm = AppShellViewModelTests.NewVm();

        vm.SetActiveViewInstance("uds.session", ViewDataSource.Realtime);

        vm.ActiveViewInstanceId.Should().Be("uds.session",
            "VM 现在把 instanceId 丢了，只留了 dataSource——"
            + "而「关闭当前视图」必须知道关的是哪个实例");
    }

    [Fact]
    public void The_Close_Command_Is_Disabled_When_There_Is_No_Active_View()
    {
        var vm = AppShellViewModelTests.NewVm();
        vm.SetActiveViewInstance(null, null);

        vm.CloseActiveViewCommand.CanExecute(null).Should().BeFalse(
            "没有活动视图时无从关闭，按钮必须置灰而不是点了报错");
    }

    [Fact]
    public void The_Close_Command_Raises_The_Request_When_A_View_Is_Active()
    {
        var vm = AppShellViewModelTests.NewVm();
        vm.SetActiveViewInstance("uds.session", ViewDataSource.Realtime);

        var raised = 0;
        vm.CloseActiveViewRequested += () => raised++;

        vm.CloseActiveViewCommand.Execute(null);

        raised.Should().Be(1,
            "命令只发意图，真正的 TryClose 由壳执行（VM 不认识控制器）");
    }

    /// <summary>
    /// 4b 删掉 <c>UdsWindow</c> 后，<see cref="AppShell.StopUdsDomainForClose"/> 是
    /// <b>唯一</b>的关窗停止路径。原来 <c>UdsWindow.OnWindowClosed</c> 直接调这 5 项，
    /// 现在只经由 policy 的 DomainStop 位 → 控制器 → 这个静态方法。
    /// 没有这条测试时，把方法体清空 802 条用例仍全绿——停止链路是裸的。
    /// </summary>
    [Fact]
    public void Closing_The_Last_Uds_View_Stops_All_Five_Domains()
    {
        var uds = AppShellViewModelTests.NewUdsVmForTests();

        // 每项用各自的可观察证据：只断言 Session 会漏掉另外四项
        // （复审 Important-3：第一版只有 Session 一条，删掉其余四项仍全绿）。
        uds.Session.ToggleTesterPresentCommand.Execute(null);
        uds.Session.TesterPresentActive.Should().BeTrue("前置：TesterPresent 正在跑");

        var flashStopped = 0;
        uds.Flash.OnStopForWindowCloseForTest = () => flashStopped++;
        var dtcStopped = 0;
        uds.Dtc.OnStopForWindowCloseForTest = () => dtcStopped++;

        AppShell.StopUdsDomainForClose(uds);

        uds.Session.TesterPresentActive.Should().BeFalse(
            "1/5 会话：不停会让后台保活循环在无视图时继续向 ECU 发 0x3E");
        flashStopped.Should().Be(1,
            "2/5 刷写：不停会让在途刷写继续跑，原生句柄不释放");
        dtcStopped.Should().Be(1,
            "3/5 DTC：不停会让在途 DTC 读取在视图关闭后仍写回共享单例");
        uds.Params.IsPollingForTest.Should().BeFalse(
            "5/5 通信参数：不停会让 2Hz 轮询在无视图时继续空转 UI 线程");
    }

    /// <summary>
    /// 4/5 日志分析：生产 DI 一定注入它，关窗必须取消离线分析并丢弃报告（spec §11.3）。
    /// 用真实面板断言可观察效果，而不是只检查方法体里有没有那一行。
    /// </summary>
    [Fact]
    public void Closing_The_Last_Uds_View_Stops_Log_Analysis_When_Present()
    {
        var uds = AppShellViewModelTests.NewUdsVmWithLogAnalysisForTests();
        uds.LogAnalysis.Should().NotBeNull("前置：这个装配带离线面板");

        uds.LogAnalysis!.Status = "已分析";

        AppShell.StopUdsDomainForClose(uds);

        uds.LogAnalysis!.Status.Should().Be("未选择文件",
            "关最后一个 UDS 视图必须取消离线分析并丢弃报告");
    }

    [Fact]
    public void Closing_The_Last_Uds_View_Tolerates_A_Missing_Log_Analysis_Panel()
    {
        // UdsViewModel.LogAnalysis 可为 null（纯在线装配）。停止必须对 null 容忍，
        // 不能因为离线面板不存在就在关窗路径抛 NRE——那会让视图关不掉。
        var uds = AppShellViewModelTests.NewUdsVmForTests();
        uds.LogAnalysis.Should().BeNull("前置：测试装配没有离线面板");

        var act = () => AppShell.StopUdsDomainForClose(uds);

        act.Should().NotThrow();
    }

    [Fact]
    public void StopUdsDomainForClose_Rejects_Null()
    {
        var act = () => AppShell.StopUdsDomainForClose(null!);

        act.Should().Throw<ArgumentNullException>(
            "静默接受 null 会让装配错误在关窗时才以 NRE 的形式暴露");
    }
}
