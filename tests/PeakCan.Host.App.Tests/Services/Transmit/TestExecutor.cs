using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.HIL.Core.J1939;
using PeakCan.Host.App.Models;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Transmit;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.Core;
using PeakCan.Host.Core.J1939;

namespace PeakCan.Host.App.Tests.Services.Transmit;

/// <summary>记录发送调用的 SendService 替身，同时可控地报告通道可用性。</summary>
internal class RecordingSend : SendService
{
    public List<(CanFrame Frame, ChannelId? Channel)> Sent { get; } = new();
    public RecordingSend() : base(NullLogger<SendService>.Instance) { }
    public bool ChannelAvailable { get; set; } = true;

    public override bool IsChannelAvailable(ChannelId channelId) => ChannelAvailable;

    public override ValueTask<Result<Unit>> SendAsync(CanFrame frame, CancellationToken ct = default)
    {
        Sent.Add((frame, null));
        return ValueTask.FromResult(Result<Unit>.Ok(default));
    }

    public override ValueTask<Result<Unit>> SendAsync(CanFrame frame, ChannelId id, CancellationToken ct = default)
    {
        Sent.Add((frame, id));
        return ValueTask.FromResult(Result<Unit>.Ok(default));
    }

    public override ValueTask<Result<Unit>> SendAsyncStrict(CanFrame frame, ChannelId id, CancellationToken ct = default)
    {
        Sent.Add((frame, id));
        return ValueTask.FromResult(Result<Unit>.Ok(default));
    }

    public override ValueTask<CanWriteOutcome> WriteAndWaitForConfirmationAsync(
        CanFrame frame, ChannelId channelId, CancellationToken ct = default)
    {
        Sent.Add((frame, channelId));
        return ValueTask.FromResult(CanWriteOutcome.Queued());
    }
}

internal sealed class FaultAfterSubmitSend : RecordingSend
{
    public override ValueTask<CanWriteOutcome> WriteAndWaitForConfirmationAsync(
        CanFrame frame, ChannelId channelId, CancellationToken ct = default)
        => ValueTask.FromResult(CanWriteOutcome.Failed(
            ErrorCode.IoError, "ACK 错误：控制器进入错误被动"));
}

internal sealed class ConfirmedSend : RecordingSend
{
    public override ValueTask<CanWriteOutcome> WriteAndWaitForConfirmationAsync(
        CanFrame frame, ChannelId channelId, CancellationToken ct = default)
    {
        Sent.Add((frame, channelId));
        return ValueTask.FromResult(CanWriteOutcome.Confirmed());
    }
}

internal static class TestExecutor
{
    public static TransmitExecutor Create(SendService send, FakeTimerFactory? timers = null) => new(
        send,
        new DbcEncodeService(),
        new DbcService(NullLogger<DbcService>.Instance),
        new J1939TpLayer(
            (_, _) => ValueTask.FromResult(Result<Unit>.Ok(default)),
            new J1939TpOptions(), null, TimeProvider.System),
        timers ?? new FakeTimerFactory(),
        NullLogger<TransmitExecutor>.Instance);

    public static TransmitRow J1939Row(uint pgn, byte sa, byte da, TpMode mode) => new()
    {
        Kind = TransmitRowKind.J1939,
        PgnHex = $"0x{pgn:X}",
        SourceAddressHex = $"0x{sa:X2}",
        DestinationAddressHex = $"0x{da:X2}",
        TpMode = mode,
        PayloadHex = "00112233445566778899",
    };
}
