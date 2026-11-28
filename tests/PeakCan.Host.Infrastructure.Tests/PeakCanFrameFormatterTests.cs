using FluentAssertions;
using Peak.Can.Basic.BackwardCompatibility;
using PeakCan.HIL.Core;
using PeakCan.Host.Infrastructure.Channel;
using Xunit;

namespace PeakCan.Host.Infrastructure.Tests;

/// <summary>
/// Unit tests for the pure helpers in <see cref="PeakCanFrameFormatter"/>.
/// These run without PEAK hardware because the helpers are intentionally
/// side-effect-free.
/// </summary>
public class PeakCanFrameFormatterTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(8, 8)]
    [InlineData(9, 12)]
    [InlineData(10, 16)]
    [InlineData(11, 20)]
    [InlineData(12, 24)]
    [InlineData(13, 32)]
    [InlineData(14, 48)]
    [InlineData(15, 64)]
    [InlineData(0xFF, 64)]   // out-of-range saturates at 64
    public void DlcToBytes_Follows_Can_Fd_Sizing(byte dlc, byte expected)
    {
        PeakCanFrameFormatter.DlcToBytes(dlc).Should().Be(expected);
    }

    [Fact]
    public void ToFixedBytes8_Pads_Short_Source_With_Zeros()
    {
        var src = new byte[] { 0x11, 0x22, 0x33 };
        PeakCanFrameFormatter.ToFixedBytes8(src).Should().Equal(0x11, 0x22, 0x33, 0, 0, 0, 0, 0);
    }

    [Fact]
    public void ToFixedBytes8_Truncates_Overlong_Source()
    {
        var src = new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99 };
        PeakCanFrameFormatter.ToFixedBytes8(src).Should().Equal(0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88);
    }

    [Fact]
    public void ToFixedBytes64_Pads_Short_Source_With_Zeros()
    {
        var src = new byte[] { 0xAA, 0xBB };
        var dst = PeakCanFrameFormatter.ToFixedBytes64(src);
        dst.Length.Should().Be(64);
        dst[0].Should().Be(0xAA);
        dst[1].Should().Be(0xBB);
        dst[2].Should().Be(0);
        dst[63].Should().Be(0);
    }

    [Fact]
    public void ToFixedBytes8_Empty_Source_Is_All_Zero()
    {
        PeakCanFrameFormatter.ToFixedBytes8(ReadOnlyMemory<byte>.Empty)
            .Should().Equal(Enumerable.Repeat<byte>(0, 8).ToArray());
    }

    [Fact]
    public void ToFixedBytes64_Empty_Source_Is_All_Zero()
    {
        var dst = PeakCanFrameFormatter.ToFixedBytes64(ReadOnlyMemory<byte>.Empty);
        dst.Length.Should().Be(64);
        dst.Should().AllBeEquivalentTo<byte>(0);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(8, 8)]
    [InlineData(9, 9)]    // 9..12 → code 9（线上 12 字节）
    [InlineData(10, 9)]
    [InlineData(12, 9)]
    [InlineData(13, 10)]  // 13..16 → code 10（线上 16 字节）
    [InlineData(16, 10)]
    [InlineData(17, 11)]
    [InlineData(20, 11)]
    [InlineData(21, 12)]
    [InlineData(24, 12)]
    [InlineData(25, 13)]
    [InlineData(32, 13)]
    [InlineData(33, 14)]
    [InlineData(48, 14)]
    [InlineData(49, 15)]
    [InlineData(64, 15)]
    [InlineData(65, 15)]  // 阶梯外的第一个值：饱和到 15
    [InlineData(0xFF, 15)] // 畸形输入饱和到 15（ToFixedBytes64 已截断）
    public void BytesToDlc_Rounds_Up_To_Legal_Fd_Code(byte byteCount, byte expected)
    {
        PeakCanFrameFormatter.BytesToDlc(byteCount).Should().Be(expected);
    }

    [Fact]
    public void BytesToDlc_Is_Inverse_Of_DlcToBytes_On_Legal_Sizes()
    {
        foreach (var bytes in new byte[] { 0, 1, 8, 12, 16, 20, 24, 32, 48, 64 })
        {
            var code = PeakCanFrameFormatter.BytesToDlc(bytes);
            PeakCanFrameFormatter.DlcToBytes(code).Should().Be(bytes);
        }
    }

    private static CanFrame FdFrame(byte payloadBytes, bool extended = false,
        FrameFlags flags = FrameFlags.Fd, byte fill = 0)
    {
        var raw = extended ? 0x18FF50E5u : 0x3A1u;
        var id = new CanId(raw, extended ? FrameFormat.Extended : FrameFormat.Standard);
        var data = Enumerable.Repeat(fill, payloadBytes).ToArray();
        return new CanFrame(id, data, flags, ChannelId.None, default);
    }

    [Theory]
    [InlineData(8, 8)]
    [InlineData(12, 9)]   // 回归：旧实现按 min(12,15)=12 发 24 字节
    [InlineData(16, 10)]
    [InlineData(64, 15)]
    public void BuildFdMessage_Uses_Legal_Dlc_Code(byte payloadBytes, byte expectedDlc)
    {
        var msg = PeakCanFrameFormatter.BuildFdMessage(FdFrame(payloadBytes));

        msg.DLC.Should().Be(expectedDlc);
        msg.DATA.Length.Should().Be(64, "TPCANMsgFD.DATA 是定长 64 字节缓冲");
    }

    [Fact]
    public void BuildFdMessage_Preserves_Extended_Id_And_Sets_Fd_Flag()
    {
        var msg = PeakCanFrameFormatter.BuildFdMessage(FdFrame(12, extended: true));

        msg.ID.Should().Be(0x18FF50E5u);
        (msg.MSGTYPE & TPCANMessageType.PCAN_MESSAGE_EXTENDED).Should().NotBe(0);
        (msg.MSGTYPE & TPCANMessageType.PCAN_MESSAGE_FD).Should().NotBe(0);
    }

    [Fact]
    public void BuildFdMessage_Maps_Brs_And_Esi_Flags()
    {
        var msg = PeakCanFrameFormatter.BuildFdMessage(
            FdFrame(16, flags: FrameFlags.Fd | FrameFlags.BitRateSwitch | FrameFlags.ErrorStateIndicator));

        (msg.MSGTYPE & TPCANMessageType.PCAN_MESSAGE_BRS).Should().NotBe(0);
        (msg.MSGTYPE & TPCANMessageType.PCAN_MESSAGE_ESI).Should().NotBe(0);
    }

    [Fact]
    public void BuildFdMessage_Pads_Payload_With_Zeros()
    {
        // 非零 payload：12 个 0xAA 必须原样拷进前 12 字节，
        // 后面 52 字节补零 —— 只断言"全零缓冲区"会漏掉拷贝逻辑。
        var msg = PeakCanFrameFormatter.BuildFdMessage(FdFrame(12, fill: 0xAA));

        msg.DATA.Take(12).Should().Equal(Enumerable.Repeat((byte)0xAA, 12));
        msg.DATA.Skip(12).Should().Equal(new byte[52]);
    }

    [Fact]
    public void BuildFdMessage_Plain_Standard_Fd_Frame_Has_No_Brs_Esi_Or_Extended_Bits()
    {
        var msg = PeakCanFrameFormatter.BuildFdMessage(FdFrame(8));

        msg.MSGTYPE.Should().HaveFlag(TPCANMessageType.PCAN_MESSAGE_FD);
        msg.MSGTYPE.Should().HaveFlag(TPCANMessageType.PCAN_MESSAGE_STANDARD);
        msg.MSGTYPE.Should().NotHaveFlag(TPCANMessageType.PCAN_MESSAGE_BRS);
        msg.MSGTYPE.Should().NotHaveFlag(TPCANMessageType.PCAN_MESSAGE_ESI);
        msg.MSGTYPE.Should().NotHaveFlag(TPCANMessageType.PCAN_MESSAGE_EXTENDED);
    }
}
