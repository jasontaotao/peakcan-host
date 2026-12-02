using FluentAssertions;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// §5.1 / §5.2.4：最后一个 uds.* 关闭时才停 5 项。存活判定决定 policy，
/// policy 决定停不停——所以这里测的是「活着」的定义。
/// </summary>
public sealed class UdsViewCloseTests
{
    private static readonly string[] UdsViewIds =
        ["uds.session", "uds.did", "uds.routine", "uds.dtc", "uds.flash", "uds.logAnalysis"];

    private static (WorkspaceViewController Controller, InMemoryWorkspaceDockHost Host) NewController()
    {
        var registry = new WorkspaceViewRegistry();
        foreach (var id in UdsViewIds)
        {
            registry.Register(new ViewDescriptor(
                id, $"标题-{id}", "main", ViewCapability.None,
                ViewInstancePolicy.Single, DefaultPlacement.Docked,
                _ => new ViewInstance(new object(), new object())));
        }
        var host = new InMemoryWorkspaceDockHost();
        return (new WorkspaceViewController(registry, host, _ => ViewClosePolicy.Hide(), _ => { }), host);
    }

    [Fact]
    public void A_Visible_Instance_Counts_As_Alive()
    {
        var (controller, _) = NewController();
        controller.Activate("uds.session");
        controller.Activate("uds.did");

        // 问的是「除了第一个参数这个实例之外，还有没有第二个参数这个类型的存活实例」。
        controller.HasOtherLiveInstanceOfType("uds.session", "uds.did")
            .Should().BeTrue("uds.did 可见、且不是 uds.session 自己——所以「还有别的」成立");
        controller.HasOtherLiveInstanceOfType("uds.did", "uds.session")
            .Should().BeTrue("uds.session 可见，算活着");
        controller.HasOtherLiveInstanceOfType("uds.did", "uds.did")
            .Should().BeFalse("排除自己：没有第二个存活的 uds.did");
    }

    [Fact]
    public void A_Hidden_Uds_Instance_Still_Counts_As_Alive()
    {
        var (controller, _) = NewController();
        controller.Activate("uds.session");
        controller.Activate("uds.did");
        controller.SetVisible("uds.did", visible: false);

        controller.StateOf("uds.did").Should().Be(ViewInstanceState.Hidden, "前置条件：确实折叠了");
        controller.HasOtherLiveInstanceOfType("uds.session", "uds.did")
            .Should().BeTrue(
                "折叠的实例保留、可唤回，且它背后的 TesterPresent 还在跑——"
                + "把它当已死会让关 uds.session 时漏停");
    }

    [Fact]
    public void A_Removed_Instance_Does_Not_Count_As_Alive()
    {
        var (controller, _) = NewController();
        controller.Activate("uds.session");
        controller.Activate("uds.did");
        controller.TryClose("uds.did", (_, _) => true, ViewClosePolicy.Remove());

        controller.StateOf("uds.did").Should().Be(ViewInstanceState.Removed);
        controller.HasOtherLiveInstanceOfType("uds.session", "uds.did")
            .Should().BeFalse("已经移除了，没有后台任务可停");
    }

    [Fact]
    public void A_Not_Created_Instance_Does_Not_Count_As_Alive()
    {
        var (controller, _) = NewController();
        controller.Activate("uds.session");

        // uds.did 在目录里但从未激活 → NotCreated
        controller.StateOf("uds.did").Should().Be(ViewInstanceState.NotCreated);
        controller.HasOtherLiveInstanceOfType("uds.session", "uds.did")
            .Should().BeFalse("从未物化的实例没有后台任务可停");
    }

    [Fact]
    public void An_Instance_Does_Not_Count_As_Its_Own_Other()
    {
        var (controller, _) = NewController();
        controller.Activate("uds.session");

        controller.HasOtherLiveInstanceOfType("uds.session", "uds.session")
            .Should().BeFalse("排除自己，否则永远「还有别的存活实例」，永远不停");
    }
}
