using FluentAssertions;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.Core.Analysis.Uds;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Context;

public sealed class UdsOfflineEvidenceTests
{
    private static readonly UdsOfflinePdu Request = Pdu(UdsDirectionRole.Request, 0, 0x22, 0xF1, 0x90);
    private static readonly UdsOfflinePdu Response = Pdu(UdsDirectionRole.Response, 1, 0x62, 0xF1, 0x90);

    private static UdsOfflinePdu Pdu(UdsDirectionRole role, int index, params byte[] payload)
        => new(role, payload, index * 0.1, index * 0.1, index, index, new[] { index },
            false, true, Array.Empty<string>());

    private static UdsOfflinePdu At(UdsOfflinePdu pdu, int evidenceIndex, double timestamp)
        => pdu with
        {
            FirstEvidenceIndex = evidenceIndex,
            LastEvidenceIndex = evidenceIndex,
            FirstTimestamp = timestamp,
            LastTimestamp = timestamp,
        };

    private static UdsFrameEvidence Frame(int index, double timestamp, uint id)
        => new(index, timestamp, 1, id, false, null, UdsFrameClass.MatchedDiagnostic, null,
            "SingleFrame", 3, new byte[] { 1, 2, 3 });

    private static UdsOfflineReport Report(
        params UdsOfflineTransaction[] transactions)
        => UdsOfflineFixtures.Report() with
        {
            SourceId = UdsOfflineFixtures.FingerprintA,
            Evidence = new[] { Frame(0, 0.1, 0x7E0), Frame(1, 0.2, 0x7E8) },
            Transactions = transactions,
        };

    private static UdsOfflineTransaction Transaction(
        UdsFinalKind kind, UdsOfflinePdu request, params UdsOfflinePdu[] responses)
        => new(request, responses, kind, 0, null, false, false, false, Array.Empty<string>()) { Index = 1 };

    [Fact]
    public void Positive_Transaction_Anchors_On_The_Final_Response_Frame()
    {
        var tx = Transaction(UdsFinalKind.Positive, At(Request, 0, 0.1), At(Response, 1, 0.2));

        var coordinate = UdsOfflineEvidence.CoordinateOf(Report(tx), tx);

        coordinate.Should().Be(new UdsOfflineCoordinate(1, 200_000, 0x7E8, false));
    }

    [Fact]
    public void Negative_Transaction_Anchors_On_The_Final_Response_Frame()
    {
        var tx = Transaction(UdsFinalKind.Negative, At(Request, 0, 0.1), At(Response, 1, 0.2));

        UdsOfflineEvidence.CoordinateOf(Report(tx), tx)
            .Should().Be(new UdsOfflineCoordinate(1, 200_000, 0x7E8, false));
    }

    [Fact]
    public void Unclosed_Transaction_Anchors_On_The_Request_Frame()
    {
        var tx = Transaction(UdsFinalKind.None, At(Request, 0, 0.1));

        UdsOfflineEvidence.CoordinateOf(Report(tx), tx)
            .Should().Be(new UdsOfflineCoordinate(1, 100_000, 0x7E0, false),
                "没有结论帧时请求帧是事务锚点；它永远存在");
    }

    [Fact]
    public void Suppressed_Transaction_Anchors_On_The_Request_Frame()
    {
        var tx = Transaction(UdsFinalKind.Suppressed, At(Request, 0, 0.1));

        UdsOfflineEvidence.CoordinateOf(Report(tx), tx)
            .Should().Be(new UdsOfflineCoordinate(1, 100_000, 0x7E0, false));
    }

    [Fact]
    public void A_Missing_Anchor_Frame_Is_Not_A_Coordinate()
    {
        var tx = Transaction(UdsFinalKind.None, At(Request, 99, 0.1));

        UdsOfflineEvidence.CoordinateOf(Report(tx), tx).Should().BeNull(
            "报告里没有该证据帧时不得编造坐标");
    }

    [Fact]
    public void A_Non_Finite_Timestamp_Is_Not_A_Coordinate()
    {
        var tx = Transaction(UdsFinalKind.None, At(Request, 0, double.NaN));
        // 坐标时间戳取自锚点证据帧（定位目标是原始帧），不是 PDU 的 FirstTimestamp；
        // 单改 PDU 时间戳覆盖不到非法检查，必须把证据帧本身的时间戳改成 NaN。
        var report = Report(tx) with { Evidence = new[] { Frame(0, double.NaN, 0x7E0) } };

        UdsOfflineEvidence.CoordinateOf(report, tx).Should().BeNull();
        UdsOfflineEvidence.ToMicroseconds(-1).Should().BeNull();
        UdsOfflineEvidence.ToMicroseconds(double.PositiveInfinity).Should().BeNull();
    }

    [Fact]
    public void IsValid_Requires_Fingerprint_Index_View_And_Frame_Fields()
    {
        var ok = new EvidenceRef(
            UdsOfflineFixtures.FingerprintA, 1, 200_000, UdsOfflineEvidence.ViewInstanceId,
            FrameIdRaw: 0x7E8, FrameIsExtended: false,
            Origin: EvidenceOrigin.UdsOffline, TransactionIndex: 2);

        UdsOfflineEvidence.IsValid(ok).Should().BeTrue();
        UdsOfflineEvidence.IsValid(ok with { SourceId = "A.asc" }).Should().BeFalse();
        UdsOfflineEvidence.IsValid(ok with { TransactionIndex = null }).Should().BeFalse();
        UdsOfflineEvidence.IsValid(ok with { TransactionIndex = 0 }).Should().BeFalse();
        UdsOfflineEvidence.IsValid(ok with { ViewInstanceId = "uds.offline" }).Should().BeFalse();
        UdsOfflineEvidence.IsValid(ok with { FrameIdRaw = null }).Should().BeFalse();
        UdsOfflineEvidence.IsValid(ok with { FrameIsExtended = null }).Should().BeFalse();
        UdsOfflineEvidence.IsValid(ok with { Origin = EvidenceOrigin.Uds }).Should().BeFalse();
    }

    [Fact]
    public void FindByCoordinate_Returns_All_Transactions_Anchored_On_The_Same_Frame()
    {
        var first = Transaction(UdsFinalKind.None, At(Request, 0, 0.1)) with { Index = 1 };
        var second = Transaction(UdsFinalKind.None, At(Request, 0, 0.1)) with { Index = 2 };
        var report = Report(first, second);

        var matches = UdsOfflineEvidence.FindByCoordinate(
            report, new UdsOfflineCoordinate(1, 100_000, 0x7E0, false));

        matches.Select(t => t.Index).Should().Equal(1, 2);
    }
}
