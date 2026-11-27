using FluentAssertions;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.Core.Tests.Uds;

/// <summary>
/// Transport-seam tests for the TransferData (0x36) block-sequence-counter echo check.
/// <para>
/// Unlike <see cref="TransferDataSequenceTests"/>, these tests do NOT override
/// <see cref="UdsClient.SendRequestAsync"/>: they drive the real
/// SendRequestAsync + OnMessageReceived path through the internal test seam,
/// so a regression that moved or dropped the check inside the transport layer
/// would be caught here, not just by the extracted-check stub.
/// </para>
/// </summary>
public sealed class TransferDataSequenceTransportTests
{
    private static UdsClient NewClient() =>
        new(new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }), new UdsTimer());

    [Fact]
    public async Task Matching_Block_Counter_Passes_Over_Transport()
    {
        using var client = NewClient();

        var task = client.TransferDataAsync(0x05, [0xAA]);
        await Task.Yield(); // 让 SendRequestAsync 先发布待完成 TCS，再注入响应
        client.PublicOnMessageReceivedForTesting([0x76, 0x05]);

        Func<Task> act = () => task;
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Mismatched_Block_Counter_Throws_Over_Transport()
    {
        using var client = NewClient();

        var task = client.TransferDataAsync(0x05, [0xAA]);
        await Task.Yield();
        client.PublicOnMessageReceivedForTesting([0x76, 0x06]);

        Func<Task> act = () => task;
        var ex = await act.Should().ThrowAsync<UdsTransferDataSequenceException>();
        ex.Which.Expected.Should().Be(0x05);
        ex.Which.Actual.Should().Be(0x06);
        ex.Which.Raw.Should().Equal(0x06);
    }

    [Fact]
    public async Task Extra_Trailing_Bytes_Are_Allowed_Over_Transport()
    {
        using var client = NewClient();

        var task = client.TransferDataAsync(0x05, [0xAA]);
        await Task.Yield();
        client.PublicOnMessageReceivedForTesting([0x76, 0x05, 0xCA, 0xFE]);

        Func<Task> act = () => task;
        await act.Should().NotThrowAsync();
    }

    // An empty-payload (1-byte 0x76) response cannot be injected through this seam:
    // OnMessageReceived requires data.Length >= 2 before completing the TCS, so a bare
    // [0x76] is dropped and never reaches TransferDataAsync. The empty-payload case is
    // covered by TransferDataSequenceTests.Empty_Response_Throws_With_Null_Actual.
}
