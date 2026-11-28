using FluentAssertions;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.Core.Tests.Uds;

public sealed class DtcRecordParserTests
{
    // 0x04 正常：echo 04 | DTC 0100AB | status 08 | rec 01 | count 02 | data(3)
    private static readonly byte[] SnapshotOk = [0x04, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x02, 0x11, 0x22, 0x33];

    [Fact]
    public void Snapshot_Parses_Header_And_Keeps_Data_Opaque()
    {
        var r = DtcRecordParser.ParseSnapshot(SnapshotOk, 0x0100AB, 0x01);

        r.Dtc.Should().Be(0x0100AB);
        r.Status.Should().Be(0x08);
        r.RecordNumber.Should().Be(0x01);
        r.NumberOfIdentifiers.Should().Be(0x02);
        r.Data.Should().Equal(new byte[] { 0x11, 0x22, 0x33 });
        r.Raw.Should().Equal(SnapshotOk);
    }

    [Fact]
    public void Snapshot_With_Zero_Identifiers_Is_Exactly_Seven_Bytes()
    {
        var r = DtcRecordParser.ParseSnapshot([0x04, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x00], 0x0100AB, 0x01);
        r.NumberOfIdentifiers.Should().Be(0);
        r.Data.Should().BeEmpty();
    }

    [Fact]
    public void Snapshot_With_Zero_Identifiers_But_Trailing_Data_Is_Rejected()
    {
        var act = () => DtcRecordParser.ParseSnapshot(
            [0x04, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x00, 0x11], 0x0100AB, 0x01);
        act.Should().Throw<UdsProtocolException>();
    }

    [Fact]
    public void Snapshot_With_NonZero_Identifiers_But_No_Data_Is_Rejected()
    {
        var act = () => DtcRecordParser.ParseSnapshot(
            [0x04, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x02], 0x0100AB, 0x01);
        act.Should().Throw<UdsProtocolException>();
    }

    [Fact]
    public void Snapshot_Rejects_Wrong_SubFunction_Echo()
    {
        var act = () => DtcRecordParser.ParseSnapshot(
            [0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x00], 0x0100AB, 0x01);
        act.Should().Throw<UdsProtocolException>();
    }

    [Fact]
    public void Snapshot_Rejects_Dtc_Echo_Mismatch()
    {
        var act = () => DtcRecordParser.ParseSnapshot(SnapshotOk, 0x0200CD, 0x01);
        act.Should().Throw<UdsProtocolException>();
    }

    [Fact]
    public void Snapshot_Shorter_Than_Seven_Byte_Header_Is_Rejected()
    {
        // 6 字节连 numberOfIdentifiers 都没有：必须在读下标 6 之前拒绝。
        var act = () => DtcRecordParser.ParseSnapshot(
            [0x04, 0x01, 0x00, 0xAB, 0x08, 0x01], 0x0100AB, 0x01);
        act.Should().Throw<UdsProtocolException>();
    }

    [Fact]
    public void Snapshot_Rejects_Record_Number_Echo_Mismatch()
    {
        var act = () => DtcRecordParser.ParseSnapshot(SnapshotOk, 0x0100AB, 0x02);
        act.Should().Throw<UdsProtocolException>();
    }

    [Fact]
    public void Extended_Parses_Six_Byte_Header_With_Data()
    {
        byte[] response = [0x06, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x42, 0x43];
        var r = DtcRecordParser.ParseExtendedData(response, 0x0100AB, 0x01);

        r.Dtc.Should().Be(0x0100AB);
        r.RecordNumber.Should().Be(0x01);
        r.Data.Should().Equal(new byte[] { 0x42, 0x43 });
        r.Raw.Should().Equal(response);
    }

    [Fact]
    public void Extended_With_Empty_Data_Is_Six_Bytes_And_Legal()
    {
        var r = DtcRecordParser.ParseExtendedData([0x06, 0x01, 0x00, 0xAB, 0x08, 0x01], 0x0100AB, 0x01);
        r.Data.Should().BeEmpty();
    }

    [Fact]
    public void Extended_Shorter_Than_Six_Bytes_Is_Rejected()
    {
        var act = () => DtcRecordParser.ParseExtendedData([0x06, 0x01, 0x00, 0xAB, 0x08], 0x0100AB, 0x01);
        act.Should().Throw<UdsProtocolException>();
    }

    [Fact]
    public void Extended_Rejects_Wrong_SubFunction_Echo_And_Echo_Mismatch()
    {
        var wrongSub = () => DtcRecordParser.ParseExtendedData(
            [0x04, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x42], 0x0100AB, 0x01);
        wrongSub.Should().Throw<UdsProtocolException>();

        var wrongRecord = () => DtcRecordParser.ParseExtendedData(
            [0x06, 0x01, 0x00, 0xAB, 0x08, 0x02, 0x42], 0x0100AB, 0x01);
        wrongRecord.Should().Throw<UdsProtocolException>();
    }

    [Fact]
    public void Extended_Rejects_Dtc_Echo_Mismatch()
    {
        // 响应里的 DTC 是 0x0200CD，请求的是 0x0100AB。
        var act = () => DtcRecordParser.ParseExtendedData(
            [0x06, 0x02, 0x00, 0xCD, 0x08, 0x01, 0x42], 0x0100AB, 0x01);
        act.Should().Throw<UdsProtocolException>();
    }

    [Theory]
    [InlineData(0x0100ABu, 0x00)]
    [InlineData(0x0100ABu, 0xFF)]
    public void Entry_Validation_Rejects_Out_Of_Range_Dtc_And_Record(uint dtc, byte record)
    {
        var act = () => DtcRecordRequest.Validate(dtc, record);
        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(0xFFFFFFu, 0x01)]
    [InlineData(0x000001u, 0xFE)]
    public void Entry_Validation_Accepts_Valid_Ranges(uint dtc, byte record)
    {
        var act = () => DtcRecordRequest.Validate(dtc, record);
        act.Should().NotThrow();
    }
}

public sealed class DtcRecordClientTests
{
    private sealed class RecordingClient : UdsClient
    {
        public List<byte[]> Requests { get; } = new();
        public byte[] Response { get; set; } = [];
        public RecordingClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }
        public override Task<byte[]> SendRequestAsync(byte serviceId, byte[]? data = null, CancellationToken ct = default)
        {
            var frame = new byte[1 + (data?.Length ?? 0)];
            frame[0] = serviceId;
            data?.CopyTo(frame, 1);
            Requests.Add(frame);
            return Task.FromResult(Response);
        }
    }

    [Fact]
    public async Task Snapshot_Request_Bytes_Are_Exact()
    {
        var client = new RecordingClient { Response = [0x04, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x00] };
        await client.ReadDtcSnapshotAsync(0x0100AB, 0x01);

        client.Requests.Should().ContainSingle()
            .Which.Should().Equal(new byte[] { 0x19, 0x04, 0x01, 0x00, 0xAB, 0x01 });
    }

    [Fact]
    public async Task Extended_Request_Bytes_Are_Exact()
    {
        var client = new RecordingClient { Response = [0x06, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x42] };
        await client.ReadDtcExtendedDataAsync(0x0100AB, 0x01);

        client.Requests.Should().ContainSingle()
            .Which.Should().Equal(new byte[] { 0x19, 0x06, 0x01, 0x00, 0xAB, 0x01 });
    }

    [Fact]
    public async Task Out_Of_Range_Dtc_Or_Record_Number_Never_Hits_The_Wire()
    {
        var client = new RecordingClient();

        await FluentActions.Awaiting(() => client.ReadDtcSnapshotAsync(0x1000000, 0x01))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => client.ReadDtcExtendedDataAsync(0x0100AB, 0x00))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => client.ReadDtcExtendedDataAsync(0x0100AB, 0xFF))
            .Should().ThrowAsync<ArgumentException>();

        client.Requests.Should().BeEmpty();
    }
}
