using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.Core;
using PeakCan.Host.Infrastructure.Channel;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Measurement;

public sealed class WriteGateScopeTests
{
#pragma warning disable CS0067
    private sealed class FakeChannel : ICanChannel
    {
        public ChannelId Id { get; } = new(0x51);
        public bool IsConnected { get; } = true;
        public List<CanFrame> Written { get; } = new();
        public TaskCompletionSource? Blocker { get; set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event Action<CanFrame>? FrameReceived;
        public event Action<ReadLoopError>? ReadLoopError;
        public Task<Result<Unit>> ConnectAsync(BaudRate baud, bool fd, CancellationToken ct = default)
            => Task.FromResult(Result<Unit>.Ok(default));
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public async ValueTask<Result<Unit>> WriteAsync(CanFrame frame, CancellationToken ct = default)
        {
            Written.Add(frame);
            Started.TrySetResult();
            if (Blocker is not null) await Blocker.Task.ConfigureAwait(false);
            return Result<Unit>.Ok(default);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
#pragma warning restore CS0067

    private static readonly CanFrame TestFrame = new(
        new CanId(0x100, FrameFormat.Standard),
        new byte[] { 0x01 }, FrameFlags.None, default, default);

    [Fact]
    public async Task CleanupWrite_Succeeds_WhileConcurrentOrdinaryWriteIsRejected()
    {
        var gate = new WriteGate();
        gate.Close();
        var ch = new FakeChannel();
        var svc = new SendService(NullLogger<SendService>.Instance, gate);
        svc.SetChannels(new Dictionary<ChannelId, ICanChannel> { [ch.Id] = ch });

        Result<Unit>? cleanupResult = null;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupTask = Task.Run(async () =>
        {
            using var lease = gate.Suspend();
            parked.TrySetResult();
            await release.Task.ConfigureAwait(false);
            cleanupResult = await svc.SendAsync(TestFrame, ch.Id).ConfigureAwait(false);
        });

        await parked.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var ordinary = await svc.SendAsync(TestFrame, ch.Id);
        ordinary.IsSuccess.Should().BeFalse("普通并发发送不得因别的 cleanup lease 获得豁免");
        ordinary.Error!.Code.Should().Be(ErrorCode.InvalidState);

        release.TrySetResult();
        await cleanupTask.WaitAsync(TimeSpan.FromSeconds(5));
        cleanupResult.Should().NotBeNull();
        cleanupResult!.Value.IsSuccess.Should().BeTrue();
        ch.Written.Should().ContainSingle();
    }

    [Fact]
    public async Task WriteStartedBeforeClose_CompletesAndIsDrained()
    {
        var gate = new WriteGate();
        var ch = new FakeChannel
        {
            Blocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var svc = new SendService(NullLogger<SendService>.Instance, gate);
        svc.SetChannels(new Dictionary<ChannelId, ICanChannel> { [ch.Id] = ch });

        var sendTask = svc.SendAsync(TestFrame, ch.Id).AsTask();
        await ch.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        gate.Close();
        var drainTask = gate.WaitForInFlightAsync();
        drainTask.IsCompleted.Should().BeFalse("在途发送未完成前 drain 不得返回");
        gate.InFlightWriteCount.Should().Be(1);

        ch.Blocker!.TrySetResult();
        await drainTask.WaitAsync(TimeSpan.FromSeconds(2));
        var result = await sendTask;
        result.IsSuccess.Should().BeTrue();
        gate.InFlightWriteCount.Should().Be(0);
    }

    [Fact]
    public void CleanupAfterLeaseDispose_IsRejected()
    {
        var gate = new WriteGate();
        gate.Close();
        using (gate.Suspend())
        {
            gate.AllowsWrite.Should().BeTrue();
        }
        gate.AllowsWrite.Should().BeFalse();
    }

    [Fact]
    public async Task ParkedCleanup_DoesNotExemptOrdinarySend()
    {
        var gate = new WriteGate();
        gate.Close();
        var ch = new FakeChannel();
        var svc = new SendService(NullLogger<SendService>.Instance, gate);
        svc.SetChannels(new Dictionary<ChannelId, ICanChannel> { [ch.Id] = ch });

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupTask = Task.Run(async () =>
        {
            using var lease = gate.Suspend();
            parked.TrySetResult();
            await release.Task.ConfigureAwait(false);
        });

        await parked.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var ordinary = await svc.SendAsync(TestFrame, ch.Id);
        ordinary.IsSuccess.Should().BeFalse();
        ordinary.Error!.Code.Should().Be(ErrorCode.InvalidState);

        release.TrySetResult();
        await cleanupTask.WaitAsync(TimeSpan.FromSeconds(2));
    }
}
