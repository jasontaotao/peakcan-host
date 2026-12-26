using FluentAssertions;
using NSubstitute;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Workspace.Modules;
using PeakCan.Host.App.Workspace.Registry;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

public sealed class UdsCloseTests
{
    [Fact]
    public void UdsClose_OtherUdsLiveIncludingLogAnalysis_RemovesWithoutStop()
    {
        var ctx = new ViewCloseContext("uds.flash", "uds.flash",
            typeId => typeId == "uds.logAnalysis");
        var policy = UdsFeatureModule.ResolveClosePolicy(ctx);
        policy.Destination.Should().Be(CloseDestination.Remove);
        policy.Modifiers.Should().Be(CloseModifier.None);
    }

    [Fact]
    public void UdsClose_LastUdsLive_ConfirmsAndStops()
    {
        var ctx = new ViewCloseContext("uds.flash", "uds.flash", _ => false);
        UdsFeatureModule.ResolveClosePolicy(ctx)
            .Should().Be(ViewClosePolicy.RemoveWithStopAndConfirm());
    }

    [Fact]
    public void RecordActivation_TogglesPanelNotMaterialize()
    {
        var presenter = Substitute.For<IViewPresenter>();
        var toggled = false;
        var handler = new RecordFeatureModule.ActivationHandler(() => toggled = true);
        handler.TryHandle("record", presenter).Should().BeTrue();
        toggled.Should().BeTrue();
        presenter.DidNotReceive().TryPresent("record");
    }

    [Fact]
    public void RecordClose_HidesAndKeepsRecording()
    {
        AppShell.ResolveClosePolicyForTest("record", isLastLiveUds: false)
            .Should().Be(ViewClosePolicy.Hide());
    }
}
