using FluentAssertions;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.Core.Tests.Uds;

public sealed class TransferDataSequenceTests
{
    private sealed class StubResponseClient : UdsClient
    {
        public byte[] Response { get; set; } = Array.Empty<byte>();

        public StubResponseClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer())
        {
        }

        public override Task<byte[]> SendRequestAsync(byte serviceId, byte[]? data = null, CancellationToken ct = default)
            => Task.FromResult(Response);
    }

    [Fact]
    public async Task Matching_Block_Counter_Passes()
    {
        var client = new StubResponseClient { Response = [0x05] };

        var act = async () => await client.TransferDataAsync(0x05, [0xAA, 0xBB]);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Extra_Trailing_Bytes_Are_Allowed()
    {
        var client = new StubResponseClient { Response = [0x05, 0xCA, 0xFE] };

        var act = async () => await client.TransferDataAsync(0x05, [0xAA]);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Mismatched_Block_Counter_Throws_With_Context()
    {
        var client = new StubResponseClient { Response = [0x06] };

        var act = async () => await client.TransferDataAsync(0x05, [0xAA]);

        var ex = await act.Should().ThrowAsync<UdsTransferDataSequenceException>();
        ex.Which.Expected.Should().Be(0x05);
        ex.Which.Actual.Should().Be(0x06);
        ex.Which.Raw.Should().Equal(0x06);
    }

    [Fact]
    public async Task Empty_Response_Throws_With_Null_Actual()
    {
        var client = new StubResponseClient { Response = Array.Empty<byte>() };

        var act = async () => await client.TransferDataAsync(0x05, [0xAA]);

        var ex = await act.Should().ThrowAsync<UdsTransferDataSequenceException>();
        ex.Which.Expected.Should().Be(0x05);
        ex.Which.Actual.Should().BeNull();
        ex.Which.Raw.Should().BeEmpty();
    }
}
