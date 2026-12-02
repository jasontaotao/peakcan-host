using FluentAssertions;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>§3.3：UDS 复合入口——一次打开会话 + DID + DTC 三个视图。</summary>
public sealed class AppShellViewModelUdsTests
{
    private static readonly string[] CompositeEntryOrder = ["uds.session", "uds.did", "uds.dtc"];

    [Fact]
    public void The_Uds_Entry_Opens_Session_Did_And_Dtc_In_That_Order()
    {
        var vm = AppShellViewModelTests.NewVm();
        var activated = new List<string>();
        vm.ViewActivatedForTest += activated.Add;

        vm.ShowUdsCommand.Execute(null);

        // 注意：Equal(params string[]) 重载会把理由串当成第 4 个期望元素，
        // 必须显式走 IEnumerable 重载（计划原稿在此处写错了）。
        activated.Should().Equal(CompositeEntryOrder,
            "顺序即「最后激活的成为可见标签」——用户打开诊断应当看到 DTC，"
            + "与会话控制面并列（spec §3.3 判定：会话是控制面、DID 与 DTC 是最高频读取面）");
    }

    [Fact]
    public void The_Uds_Entry_Does_Not_Open_Routine_Flash_Or_Log_Analysis()
    {
        var vm = AppShellViewModelTests.NewVm();
        var activated = new List<string>();
        vm.ViewActivatedForTest += activated.Add;

        vm.ShowUdsCommand.Execute(null);

        activated.Should().NotContain("uds.flash",
            "刷写是低频高危操作，不该在「打开诊断」时自动出现");
        activated.Should().NotContain("uds.routine");
        activated.Should().NotContain("uds.logAnalysis",
            "日志分析是离线功能，与在线诊断无关");
    }

    /// <summary>
    /// §3.3 末句：「其余三个（例程 / 刷写 / 日志分析）由视图菜单单独打开」。
    /// <para>
    /// 复合入口只开 session/did/dtc，这三个视图必须各有**独立**入口——否则用户
    /// 把 <c>uds.flash</c> 关掉后就再也打不开它（复合入口不会开它）。
    /// 4b 首版漏了这三条命令，守卫测试把它们全映射到 <c>ShowUdsCommand</c>，
    /// 只验证「命令名存在」不验证「执行后能到达」，于是缺口被测试掩盖。
    /// </para>
    /// </summary>
    [Theory]
    [InlineData("uds.routine", "ShowUdsRoutineCommand")]
    [InlineData("uds.flash", "ShowUdsFlashCommand")]
    [InlineData("uds.logAnalysis", "ShowUdsLogAnalysisCommand")]
    public void Each_Of_The_Three_Secondary_Uds_Views_Has_Its_Own_Menu_Command(
        string viewTypeId, string commandName)
    {
        var vm = AppShellViewModelTests.NewVm();
        var activated = new List<string>();
        vm.ViewActivatedForTest += activated.Add;

        var command = vm.GetType().GetProperty(commandName)
            ?.GetValue(vm) as System.Windows.Input.ICommand;
        command.Should().NotBeNull($"§3.3 要求 {viewTypeId} 有独立菜单命令 {commandName}");

        command!.Execute(null);

        activated.Should().Equal([viewTypeId],
            $"独立入口只开它自己那一个视图——用户关掉 {viewTypeId} 后靠它唤回");
    }
}
