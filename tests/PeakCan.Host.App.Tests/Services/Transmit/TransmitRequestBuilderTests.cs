using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core.Dbc;
using PeakCan.HIL.Core.J1939;
using PeakCan.Host.App.Models;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Transmit;
using PeakCan.Host.Core.J1939;

namespace PeakCan.Host.App.Tests.Services.Transmit;

/// <summary>行构建的 J1939 校验：spec §4.2 的 BAM DA 与「单帧 + PDU2 不允许周期」。</summary>
public sealed class TransmitRequestBuilderTests
{
    private static TransmitRequest Build(TransmitRow row, bool cyclic = false) => TransmitRequestBuilder.Build(
        row,
        new DbcService(NullLogger<DbcService>.Instance),
        new DbcEncodeService(),
        cyclic);

    private static TransmitRow Bam(byte? da)
    {
        var row = new TransmitRow
        {
            Kind = TransmitRowKind.J1939,
            TpMode = TpMode.Bam,
            PgnHex = "0x0200",
            SourceAddressHex = "0xF4",
            PayloadHex = "00112233445566778899",
        };
        row.DestinationAddressHex = da is { } v ? $"0x{v:X2}" : "";
        return row;
    }

    private static TransmitRow SinglePdu2()
    {
        var row = new TransmitRow
        {
            Kind = TransmitRowKind.J1939,
            TpMode = TpMode.Single,
            PgnHex = "0xFEF0",
            SourceAddressHex = "0xF4",
            PayloadHex = "0011223344556677",
        };
        row.DestinationAddressHex = "";
        return row;
    }

    [Fact]
    public void Bam_With_A_Unicast_Destination_Is_Rejected()
    {
        var request = Build(Bam(0x56));

        request.IsSuccess.Should().BeFalse("BAM 是广播；带单播 DA 会让用户以为只发给某个节点");
        request.Error.Should().Contain("BAM");
    }

    [Theory]
    [InlineData("")]
    [InlineData("0xFF")]
    public void Bam_Allows_Empty_Or_Broadcast_Destination(string da)
    {
        var row = Bam(null);
        row.DestinationAddressHex = da;

        Build(row).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public void Pdu2_Single_Frame_Is_Allowed_Once_But_Not_Cyclic()
    {
        var row = SinglePdu2();

        Build(row, cyclic: false).IsSuccess.Should().BeTrue("一次性发送 PDU2 单帧是合法的");

        var cyclic = Build(row, cyclic: true);
        cyclic.IsSuccess.Should().BeFalse("spec §4.2：单帧 + PDU2 不允许周期发送");
        cyclic.Error.Should().Contain("周期");
    }

    [Fact]
    public void Pgn_Out_Of_18_Bit_Range_Is_Rejected()
    {
        var row = SinglePdu2();
        row.PgnHex = "0x40000"; // > 0x3FFFF
        row.DestinationAddressHex = "0x56";

        var request = Build(row);

        request.IsSuccess.Should().BeFalse(
            "否则 J1939Id.Compose 会在发送/周期 tick 里抛异常，周期路径没人接就是崩溃");
    }

    [Fact]
    public void Pdu1_Pgn_With_Non_Zero_Low_Byte_Is_Rejected()
    {
        var row = SinglePdu2();
        row.PgnHex = "0xEF01"; // PDU1 的 PS 不属于 PGN，低 8 位必须为 0
        row.DestinationAddressHex = "0x56";

        Build(row).IsSuccess.Should().BeFalse();
    }

    [Fact]
    public void Pdu1_Single_Frame_May_Be_Cyclic()
    {
        var row = SinglePdu2();
        row.PgnHex = "0xEF00"; // PF=0xEF < 0xF0 → PDU1
        row.DestinationAddressHex = "0x56";

        Build(row, cyclic: true).IsSuccess.Should().BeTrue();
    }
}
