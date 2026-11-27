using FluentAssertions;
using PeakCan.Host.Core.Uds.FlashPipeline;

namespace PeakCan.Host.Core.Tests.Uds.FlashPipeline;

public class ManualKeyHexTests
{
    [Theory]
    [InlineData("AABB", true)]
    [InlineData("aa bb", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("ABC", false)]
    [InlineData("ZZ", false)]
    public void TryDecode_Rules(string input, bool expected)
        => ManualKeyHex.TryDecode(input, out _, out _).Should().Be(expected);

    [Fact]
    public void TryDecode_ErrorDoesNotEchoTheKey()
    {
        ManualKeyHex.TryDecode("SECRET12", out _, out var error).Should().BeFalse();
        error.Should().NotContain("SECRET12");
    }
}
