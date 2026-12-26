using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.Core;
using PeakCan.Host.Infrastructure.Channel;
using Xunit;

namespace PeakCan.Host.App.Tests.Services;

public sealed class SendServiceStrictTests
{
#pragma warning disable CS0067
    private sealed class FakeChannel : ICanChannel
    {
        public ChannelId Id { get; }
        public bool IsConnected { get; } = true;
        public Result<Unit> NextResult { get; set; } = Result<Unit>.Ok(default);
        public List<CanFrame> Written { get; } = new();
        public event Action<CanFrame>? FrameReceived;
        public event Action<ReadLoopError>? ReadLoopError;
        public FakeChannel(ushort handle) => Id = new ChannelId(handle);
        public Task<Result<Unit>> ConnectAsync(BaudRate baud, bool fd, CancellationToken ct = default)
            => Task.FromResult(Result<Unit>.Ok(default));
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask<Result<Unit>> WriteAsync(CanFrame frame, CancellationToken ct = default)
        {
            Written.Add(frame);
            return ValueTask.FromResult(NextResult);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
#pragma warning restore CS0067

    private static readonly CanFrame TestFrame = new(
        new CanId(0x100, FrameFormat.Standard),
        new byte[] { 0x01 }, FrameFlags.None, default, default);

    [Fact]
    public async Task TryWriteStrict_NoChannelSnapshot_IsNotConnected()
    {
        var svc = new SendService(NullLogger<SendService>.Instance);

        var result = await svc.TryWriteStrictAsync(TestFrame, new ChannelId(0x51));

        result.IsSuccess.Should().BeFalse();
        result.FailureKind.Should().Be(SendFailureKind.NotConnected);
    }

    [Fact]
    public async Task TryWriteStrict_TargetNotInSnapshot_IsChannelUnavailable()
    {
        var svc = new SendService(NullLogger<SendService>.Instance);
        var ch = new FakeChannel(0x51);
        svc.SetChannels(new Dictionary<ChannelId, ICanChannel> { [ch.Id] = ch });

        var result = await svc.TryWriteStrictAsync(TestFrame, new ChannelId(0x52));

        result.IsSuccess.Should().BeFalse();
        result.FailureKind.Should().Be(SendFailureKind.ChannelUnavailable);
        ch.Written.Should().BeEmpty();
    }

    [Fact]
    public async Task TryWriteStrict_WriteGateClosed_IsStopRejected()
    {
        var gate = new WriteGate();
        gate.Close();
        var svc = new SendService(NullLogger<SendService>.Instance, gate);
        var ch = new FakeChannel(0x51);
        svc.SetChannels(new Dictionary<ChannelId, ICanChannel> { [ch.Id] = ch });

        var result = await svc.TryWriteStrictAsync(TestFrame, ch.Id);

        result.IsSuccess.Should().BeFalse();
        result.FailureKind.Should().Be(SendFailureKind.StopRejected);
        ch.Written.Should().BeEmpty();
    }

    [Fact]
    public async Task TryWriteStrict_ChannelFailure_IsWriteFailed()
    {
        var svc = new SendService(NullLogger<SendService>.Instance);
        var ch = new FakeChannel(0x51) { NextResult = Result<Unit>.Fail(ErrorCode.IoError, "bus error") };
        svc.SetChannels(new Dictionary<ChannelId, ICanChannel> { [ch.Id] = ch });

        var result = await svc.TryWriteStrictAsync(TestFrame, ch.Id);

        result.IsSuccess.Should().BeFalse();
        result.FailureKind.Should().Be(SendFailureKind.WriteFailed);
        result.Result.Error!.Code.Should().Be(ErrorCode.IoError);
        ch.Written.Should().ContainSingle();
    }

    [Fact]
    public async Task Legacy_SendStillReturnsInvalidState_WhenTargetNotConnected()
    {
        var svc = new SendService(NullLogger<SendService>.Instance);

        var result = await svc.SendAsyncStrict(TestFrame, new ChannelId(0x51));

        result.IsSuccess.Should().BeFalse();
        result.Error!.Code.Should().Be(ErrorCode.InvalidState);
    }
}
