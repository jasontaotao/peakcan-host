using FluentAssertions;
using PeakCan.Host.App.Workspace.Registry;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

public sealed class ClosePolicyCharacterizationTests
{
    [Theory]
    [InlineData("uds.flash", false, CloseDestination.Remove, CloseModifier.None)]
    [InlineData("uds.flash", true, CloseDestination.Remove, CloseModifier.DomainStop | CloseModifier.Confirm)]
    [InlineData("uds.logAnalysis", true, CloseDestination.Remove, CloseModifier.DomainStop | CloseModifier.Confirm)]
    public void Uds_Policy_DependsOnLastLive(
        string typeId, bool isLastLiveUds, CloseDestination destination, CloseModifier modifiers)
    {
        var policy = AppShell.ResolveClosePolicyForTest(typeId, isLastLiveUds);
        policy.Destination.Should().Be(destination);
        policy.Modifiers.Should().Be(modifiers);
    }

    [Fact]
    public void Record_Close_HidesAndKeepsRecording()
    {
        AppShell.ResolveClosePolicyForTest("record", isLastLiveUds: false)
            .Should().Be(ViewClosePolicy.Hide());
    }
}
