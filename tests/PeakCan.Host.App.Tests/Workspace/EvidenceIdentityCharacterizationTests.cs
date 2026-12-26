using FluentAssertions;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.Core.Evidence;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class EvidenceIdentityCharacterizationTests
{
    [Theory]
    [InlineData(EvidenceOrigin.Trace, EvidenceKind.Frame)]
    [InlineData(EvidenceOrigin.Signal, EvidenceKind.Signal)]
    [InlineData(EvidenceOrigin.Uds, EvidenceKind.UdsTransaction)]
    [InlineData(EvidenceOrigin.UdsOffline, EvidenceKind.UdsOfflineTransaction)]
    public void EvidenceKind_Default_DerivesFromOrigin(EvidenceOrigin origin, EvidenceKind expected)
    {
        new EvidenceRef("s", 0x51, 1, "v", Origin: origin).Kind.Should().Be(expected);
    }

    [Fact]
    public void HandoffId_ChangesWhenSourceRevisionChanges()
    {
        var selected = new TraceSelected(0x100, IsExtended: false, TimestampMicroseconds: 1_000,
            MessageName: "M", SignalName: "S");
        var a = HandoffCoordinator.BuildId(HandoffOrigin.Trace, "replay", 0x51, selected, sourceRevision: 1);
        var b = HandoffCoordinator.BuildId(HandoffOrigin.Trace, "replay", 0x51, selected, sourceRevision: 2);

        a.Should().NotBe(b);
    }

    [Fact]
    public void EvidenceRef_ExistingConstructor_RemainsSourceCompatible()
    {
        var evidence = new EvidenceRef("replay", 0x51, 1_000, "replay",
            FrameIdRaw: 0x100, FrameIsExtended: false, Origin: EvidenceOrigin.Trace);
        evidence.SourceId.Should().Be("replay");
        evidence.ChannelHandle.Should().Be(0x51);
        evidence.Origin.Should().Be(EvidenceOrigin.Trace);
    }

    [Fact]
    public void HandoffBuildId_IsStableForSameSelection()
    {
        var selected = new TraceSelected(0x100, IsExtended: false, TimestampMicroseconds: 1_000,
            MessageName: "M", SignalName: "S");
        var first = HandoffCoordinator.BuildId(HandoffOrigin.Trace, "replay", 0x51, selected);
        var second = HandoffCoordinator.BuildId(HandoffOrigin.Trace, "replay", 0x51, selected);
        first.Should().Be(second);
        first.Should().StartWith("ev_");
    }
}
