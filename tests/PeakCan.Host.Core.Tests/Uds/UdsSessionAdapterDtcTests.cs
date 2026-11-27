using FluentAssertions;
using PeakCan.Host.Core.Uds;
using Xunit;

namespace PeakCan.Host.Core.Tests.Uds;

public sealed class UdsSessionAdapterDtcTests
{
    private static IReadOnlyList<object> InvokeParse(byte[] response)
    {
        var method = typeof(UdsSessionAdapter).GetMethod(
            "ParseDtcInfos",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var result = method.Invoke(null, new object[] { response })!;
        return ((System.Collections.IEnumerable)result).Cast<object>().ToList();
    }

    [Fact]
    public void Skips_SubFunction_And_Availability_Mask_And_Uses_Low_16_Bits()
    {
        byte[] response =
        [
            0x02, 0xFF,             // echo + mask
            0x01, 0x00, 0xAB, 0x08, // DTC 0x0100AB status 0x08
            0x02, 0x00, 0xCD, 0x04, // DTC 0x0200CD status 0x04
        ];

        var dtcs = InvokeParse(response);

        dtcs.Should().HaveCount(2);
        var first = (PeakCan.Host.Core.HIL.Contracts.DtcInfo)dtcs[0];
        first.Code.Should().Be((ushort)0x00AB, "HIL 只保留 3 字节 DTC 的低 16 位");
        first.Status.Should().Be((byte)0x08);
    }

    [Fact]
    public void Truncated_Trailing_Record_Is_Ignored()
    {
        byte[] response = [0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x00];

        var dtcs = InvokeParse(response);

        dtcs.Should().ContainSingle();
        ((PeakCan.Host.Core.HIL.Contracts.DtcInfo)dtcs[0]).Code.Should().Be((ushort)0x00AB);
    }
}
