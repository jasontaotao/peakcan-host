using FluentAssertions;
using PeakCan.Host.App;
using PeakCan.Host.App.Workspace.Registry;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class ViewClosePolicyTests
{
    [Fact]
    public void Hide_Policy_Has_No_Modifiers()
    {
        var policy = ViewClosePolicy.Hide();

        policy.Destination.Should().Be(CloseDestination.Hide);
        policy.Modifiers.Should().Be(CloseModifier.None);
    }

    [Fact]
    public void RemoveWithStop_Keeps_Both_Semantics()
    {
        // §5.4 的核心：Replay 既要移除又要停领域任务，单值枚举表达不了这个组合。
        var policy = ViewClosePolicy.RemoveWithStop();

        policy.Destination.Should().Be(CloseDestination.Remove);
        policy.Modifiers.Should().HaveFlag(CloseModifier.DomainStop);
        policy.Modifiers.Should().NotHaveFlag(CloseModifier.Confirm);
    }

    [Fact]
    public void RemoveWithStopAndConfirm_Has_Both_Modifiers()
    {
        var policy = ViewClosePolicy.RemoveWithStopAndConfirm();

        policy.Destination.Should().Be(CloseDestination.Remove);
        policy.Modifiers.Should().HaveFlag(CloseModifier.DomainStop);
        policy.Modifiers.Should().HaveFlag(CloseModifier.Confirm);
    }

    [Fact]
    public void Hide_And_Remove_Are_Distinct_Destinations()
    {
        ViewClosePolicy.Hide().Destination
            .Should().NotBe(ViewClosePolicy.Remove().Destination);
    }

    [Fact]
    public void Confirm_Cancellation_Is_Representable_As_No_Op()
    {
        var policy = ViewClosePolicy.RemoveWithStopAndConfirm();
        policy.Modifiers.Should().HaveFlag(CloseModifier.Confirm,
            "取消确认必须能回到'什么都没发生'，所以 Confirm 是前置修饰而不是终态");
    }

    [Fact]
    public void Hil_Closes_By_Hiding_Not_Stopping()
    {
        var policy = AppShell.ResolveClosePolicyForTest("hil", isLastLiveUds: false);

        policy.Destination.Should().Be(CloseDestination.Hide);
        policy.Modifiers.Should().Be(CloseModifier.None,
            "关闭视图不是 HIL 的停止入口；全局 Stop/视图内 Stop 才停");
    }

    [Fact]
    public void EcuEditor_Closes_With_Confirm_But_Not_DomainStop()
    {
        var policy = AppShell.ResolveClosePolicyForTest("ecu.editor", isLastLiveUds: false);

        policy.Destination.Should().Be(CloseDestination.Remove);
        policy.Modifiers.Should().HaveFlag(CloseModifier.Confirm);
        policy.Modifiers.Should().NotHaveFlag(CloseModifier.DomainStop,
            "Reset 只能发生在成功移除之后，不能在 DomainStop 阶段提前清空");
    }

    [Fact]
    public void Script_Closes_With_Stop_And_Confirm()
    {
        var policy = AppShell.ResolveClosePolicyForTest("script", isLastLiveUds: false);

        policy.Destination.Should().Be(CloseDestination.Remove);
        policy.Modifiers.Should().HaveFlag(CloseModifier.DomainStop);
        policy.Modifiers.Should().HaveFlag(CloseModifier.Confirm);
    }

    [Fact]
    public void TraceViewer_Closes_By_Removing_Without_Confirm_Or_DomainStop()
    {
        var policy = AppShell.ResolveClosePolicyForTest("traceviewer", isLastLiveUds: false);

        policy.Destination.Should().Be(CloseDestination.Remove);
        policy.Modifiers.Should().Be(CloseModifier.None,
            "没有领域任务要停，也没有未保存文档要确认；Remove 释放大图表与 VM");
    }
}
