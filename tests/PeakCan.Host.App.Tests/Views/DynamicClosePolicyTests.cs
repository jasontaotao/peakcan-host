using System;
using System.Collections.Generic;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Modules;
using PeakCan.Host.App.Workspace.Registry;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

public sealed class DynamicClosePolicyTests
{
    [Fact]
    public void UdsResolver_WhenOtherUdsLive_ReturnsRemoveWithoutStop()
    {
        var binding = new ViewClosePolicyBinding("uds.flash",
            ctx => ctx.HasOtherLiveInstanceOfType("uds.did")
                ? ViewClosePolicy.Remove()
                : ViewClosePolicy.RemoveWithStopAndConfirm());
        var ctx = new ViewCloseContext("uds.flash", "uds.flash", typeId => typeId == "uds.did");
        binding.Resolve(ctx).Should().Be(ViewClosePolicy.Remove());
    }

    [Fact]
    public void UdsResolver_WhenLastLive_ReturnsRemoveWithStopAndConfirm()
    {
        var binding = new ViewClosePolicyBinding("uds.flash",
            ctx => ctx.HasOtherLiveInstanceOfType("uds.logAnalysis")
                ? ViewClosePolicy.Remove()
                : ViewClosePolicy.RemoveWithStopAndConfirm());
        var ctx = new ViewCloseContext("uds.flash", "uds.flash", _ => false);
        binding.Resolve(ctx).Should().Be(ViewClosePolicy.RemoveWithStopAndConfirm());
    }

    [Fact]
    public void ClosePolicyController_FallsBackToLegacyResolver_ForUnregisteredView()
    {
        var controller = new ClosePolicyController(
            new Dictionary<string, Func<ViewCloseContext, ViewClosePolicy>>(),
            (typeId, _) => typeId == "record" ? ViewClosePolicy.Hide() : ViewClosePolicy.Hide());
        controller.Resolve("record", _ => false).Should().Be(ViewClosePolicy.Hide());
    }

    [Fact]
    public void ClosePolicyController_UsesRegisteredResolver_WithLiveContext()
    {
        var policies = new Dictionary<string, Func<ViewCloseContext, ViewClosePolicy>>
        {
            ["uds.flash"] = ctx => ctx.HasOtherLiveInstanceOfType("uds.did")
                ? ViewClosePolicy.Remove()
                : ViewClosePolicy.RemoveWithStopAndConfirm(),
        };
        var controller = new ClosePolicyController(policies, (_, _) => ViewClosePolicy.Hide());

        controller.Resolve("uds.flash", "uds.flash", typeId => typeId == "uds.did", isLastLiveUds: false)
            .Should().Be(ViewClosePolicy.Remove());
        controller.Resolve("uds.flash", "uds.flash", _ => false, isLastLiveUds: true)
            .Should().Be(ViewClosePolicy.RemoveWithStopAndConfirm());
    }

    [Fact]
    public void ClosePolicyController_PassesIsLastLiveUds_ToLegacyFallback()
    {
        var received = new List<(string? TypeId, bool IsLastLive)>();
        var controller = new ClosePolicyController(
            new Dictionary<string, Func<ViewCloseContext, ViewClosePolicy>>(),
            (typeId, isLastLive) =>
            {
                received.Add((typeId, isLastLive));
                return ViewClosePolicy.Hide();
            });

        _ = controller.Resolve("uds.did", "uds.did", _ => false, isLastLiveUds: true);

        received.Should().ContainSingle(entry => entry.TypeId == "uds.did" && entry.IsLastLive);
    }
}
