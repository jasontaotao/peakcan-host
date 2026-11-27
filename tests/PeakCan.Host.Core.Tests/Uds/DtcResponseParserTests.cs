using FluentAssertions;
using PeakCan.Host.Core.Uds;
using Xunit;

namespace PeakCan.Host.Core.Tests.Uds;

public sealed class DtcResponseParserTests
{
    [Fact]
    public void Parses_Header_And_Records_From_Offset_Two()
    {
        byte[] response = [0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08, 0x02, 0x00, 0xCD, 0x04];

        var result = DtcResponseParser.ParseReportDtcByStatusMask(response);

        result.AvailabilityMask.Should().Be(0xFF);
        result.Records.Should().HaveCount(2);
        result.Records[0].Should().Be(new DtcRecord(0x0100AB, 0x08));
        result.Records[1].Should().Be(new DtcRecord(0x0200CD, 0x04));
    }

    [Theory]
    [InlineData(new byte[] { })]
    [InlineData(new byte[] { 0x02 })]
    [InlineData(new byte[] { 0x03, 0xFF })]
    public void Rejects_Empty_Short_Or_Wrong_Echo(byte[] response)
    {
        var act = () => DtcResponseParser.ParseReportDtcByStatusMask(response);

        act.Should().Throw<UdsProtocolException>();
    }

    [Fact]
    public void Rejects_Truncated_Trailing_Record()
    {
        byte[] response = [0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x00];

        var act = () => DtcResponseParser.ParseReportDtcByStatusMask(response);

        act.Should().Throw<UdsProtocolException>();
    }

    [Fact]
    public void Empty_Record_List_Is_Valid()
    {
        byte[] response = [0x02, 0xFF];

        var result = DtcResponseParser.ParseReportDtcByStatusMask(response);

        result.Records.Should().BeEmpty();
    }
}
