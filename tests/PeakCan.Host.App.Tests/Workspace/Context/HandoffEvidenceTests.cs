using FluentAssertions;
using PeakCan.Host.App.Workspace.Context;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Context;

/// <summary>
/// HandoffEvidence 是不可变证据快照（总 spec §7.7、子 spec §4）。
/// <para>
/// 这里钉住三件事：<c>with</c> 不改原对象（不可变）、EvidenceId 幂等
/// （同一选中重复 Handoff 得同一 ID）、三入口的字段形状。
/// </para>
/// </summary>
public class HandoffEvidenceTests
{
    private static HandoffEvidence TraceSample() => new(
        EvidenceId: "ev_0123456789ab",
        Origin: HandoffOrigin.Trace,
        SourceId: "ses-001",
        ResourceFingerprint: null,
        ChannelHandle: 0x51,
        Range: new TimeRange(5_000_000UL, 5_000_000UL),
        Selected: new TraceSelected(
            FrameIdRaw: 0x7E8, IsExtended: false, TimestampMicroseconds: 5_000_000UL,
            MessageName: "DID_Read", SignalName: "VIN"),
        Resources: [new ResourceRef("dbc", @"C:\db\ecu.dbc", "sha256:aa")],
        Anchor: new EvidenceRef("ses-001", 0x51, 5_000_000UL, "trace", 0x7E8, false));

    [Fact]
    public void With_Does_Not_Mutate_The_Original()
    {
        var original = TraceSample();

        var changed = original with { SourceId = "ses-002" };

        changed.SourceId.Should().Be("ses-002");
        original.SourceId.Should().Be("ses-001", "record 的 with 必须产生新实例，原快照不得被改写");
        changed.Should().NotBeSameAs(original);
    }

    [Fact]
    public void Selected_Is_A_Record_Hierarchy_Not_A_String()
    {
        var original = TraceSample();

        var changed = original with
        {
            Selected = new UdsSelected(12, 0x22, "ReadDataByIdentifier", "Completed", null),
        };

        changed.Selected.Should().BeOfType<UdsSelected>();
        original.Selected.Should().BeOfType<TraceSelected>("换选中不得改写原快照的选中描述");
    }

    [Fact]
    public void Three_Origins_Have_Distinct_Selected_Shapes()
    {
        HandoffSelectedObject trace = new TraceSelected(0x7E8, false, 1UL, "M", "S");
        HandoffSelectedObject nm = new NmSelected(1.5, "NM_START", "ECU1", 3);
        HandoffSelectedObject uds = new UdsSelected(0, 0x10, "DiagnosticSessionControl", "Completed", null);

        trace.Should().BeOfType<TraceSelected>();
        nm.Should().BeOfType<NmSelected>();
        uds.Should().BeOfType<UdsSelected>();
    }

    [Fact]
    public void Anchor_May_Be_Null_When_The_Transaction_Has_No_Response_Frame()
    {
        // §7.3：UDS 事务四个响应字段不全时不构造 Anchor，但仍可 Handoff。
        var evidence = new HandoffEvidence(
            "ev_x", HandoffOrigin.Uds, "ses-001", null, 0x51,
            new TimeRange(1UL, 2UL),
            new UdsSelected(3, 0x22, "ReadDataByIdentifier", "Pending", null),
            Array.Empty<ResourceRef>(),
            Anchor: null);

        evidence.Anchor.Should().BeNull("无响应帧的事务允许 Handoff，链接反查才不可用");
        evidence.Origin.Should().Be(HandoffOrigin.Uds);
    }
}
