using FluentAssertions;
using PeakCan.Host.Core.Uds;
using Xunit;

namespace PeakCan.Host.Core.Tests.Uds;

public sealed class UdsRequestNamingTests
{
    [Fact]
    public void Read_Data_By_Identifier_Includes_The_Did()
    {
        var name = UdsRequestNaming.Describe(0x22, new byte[] { 0x22, 0xF1, 0x90 });

        name.Should().Contain("0xF190", "0x22 的关键参数是 DID 号，不拼进去用户不知道读的是哪个");
    }

    [Fact]
    public void Tester_Present_Is_Named()
    {
        UdsRequestNaming.Describe(0x3E, new byte[] { 0x3E, 0x00 }).Should().Be("TesterPresent");
    }

    [Fact]
    public void Unknown_Sid_Falls_Back_To_Hex_Plus_Suffix()
    {
        UdsRequestNaming.Describe(0x99, new byte[] { 0x99 }).Should().Be("99 请求");
    }

    [Fact]
    public void A_Sid_With_A_Truncated_Payload_Does_Not_Throw()
    {
        // 0x22 正常需要 3 字节（SID + 2 字节 DID）。畸形请求不得让追踪器崩。
        var name = UdsRequestNaming.Describe(0x22, new byte[] { 0x22 });

        name.Should().NotBeNullOrWhiteSpace();
        name.Should().Contain("0x", "缺 DID 时退化成占位，而不是抛异常");
    }
}
