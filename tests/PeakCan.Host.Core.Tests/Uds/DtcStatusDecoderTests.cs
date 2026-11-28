using FluentAssertions;
using PeakCan.Host.Core.Uds;
using Xunit;

namespace PeakCan.Host.Core.Tests.Uds;

public sealed class DtcStatusDecoderTests
{
    [Theory]
    [InlineData(0x01, "当前测试失败")]
    [InlineData(0x02, "本操作循环失败")]
    [InlineData(0x04, "待定故障")]
    [InlineData(0x08, "已确认故障")]
    [InlineData(0x10, "自清除后未完成测试")]
    [InlineData(0x20, "自清除后曾失败")]
    [InlineData(0x40, "本循环未完成测试")]
    [InlineData(0x80, "请求点亮故障灯")]
    public void Single_Bit_Decodes_To_Chinese_Name(byte status, string expected)
    {
        DtcStatusDecoder.ToText(status).Should().Be(expected);
    }

    [Fact]
    public void Zero_Status_Has_No_Set_Bits_And_Says_So()
    {
        DtcStatusDecoder.ToText(0x00).Should().Be("无置位");
        DtcStatusDecoder.Decode(0x00).Should().OnlyContain(b => !b.IsSet);
    }

    [Fact]
    public void All_Bits_Join_In_Bit_Order()
    {
        DtcStatusDecoder.ToText(0xFF).Should().Be(
            "当前测试失败、本操作循环失败、待定故障、已确认故障、" +
            "自清除后未完成测试、自清除后曾失败、本循环未完成测试、请求点亮故障灯");
    }

    [Fact]
    public void Decode_Always_Returns_Eight_Bits_In_Order()
    {
        var bits = DtcStatusDecoder.Decode(0x0A);   // bits 1 + 3
        bits.Should().HaveCount(8);
        bits.Select(b => b.Index).Should().Equal(0, 1, 2, 3, 4, 5, 6, 7);
        bits.Select(b => b.Mask).Should().Equal(0x01, 0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80);
        bits.Where(b => b.IsSet).Select(b => b.Index).Should().Equal(1, 3);
    }

    [Fact]
    public void Iso_Names_Match_Spec_Table()
    {
        DtcStatusDecoder.Decode(0xFF).Select(b => b.IsoName).Should().Equal(
            "testFailed", "testFailedThisOperationCycle", "pendingDTC", "confirmedDTC",
            "testNotCompletedSinceLastClear", "testFailedSinceLastClear",
            "testNotCompletedThisOperationCycle", "warningIndicatorRequested");
    }
}
