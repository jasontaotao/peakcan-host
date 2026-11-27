using FluentAssertions;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.Core.Tests.Uds;

/// <summary>
/// Pins the wire-level bytes emitted by ClearDiagnosticInformation (0x14):
/// SID + a 3-byte groupOfDTC, with no extra sub-function byte.
/// </summary>
public sealed class ClearDiagnosticInformationRequestTests
{
    private sealed class RecordingClient : UdsClient
    {
        public byte? LastServiceId { get; private set; }
        public byte[] LastData { get; private set; } = Array.Empty<byte>();

        public RecordingClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer())
        {
        }

        public override Task<byte[]> SendRequestAsync(byte serviceId, byte[]? data = null, CancellationToken ct = default)
        {
            LastServiceId = serviceId;
            LastData = data ?? Array.Empty<byte>();
            // 0x14 positive response carries only the SID echo; SendRequestAsync strips it.
            return Task.FromResult(Array.Empty<byte>());
        }
    }

    [Fact]
    public async Task Default_Group_Sends_14_FF_FF_FF()
    {
        var client = new RecordingClient();

        await client.ClearDiagnosticInformationAsync();

        client.LastServiceId.Should().Be(0x14);
        client.LastData.Should().Equal(0xFF, 0xFF, 0xFF);
    }

    [Fact]
    public async Task Custom_Group_Is_Encoded_Big_Endian_Without_Sub_Function()
    {
        var client = new RecordingClient();

        await client.ClearDiagnosticInformationAsync(0x00FF00);

        client.LastServiceId.Should().Be(0x14);
        client.LastData.Should().Equal(0x00, 0xFF, 0x00);
    }
}
