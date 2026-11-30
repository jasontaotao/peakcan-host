using FluentAssertions;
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
}
