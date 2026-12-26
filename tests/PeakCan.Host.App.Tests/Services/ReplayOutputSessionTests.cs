using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Infrastructure.Channel;
using Xunit;

namespace PeakCan.Host.App.Tests.Services;

public sealed class ReplayOutputSessionTests
{
#pragma warning disable CS0067
    private sealed class FakeChannel : ICanChannel
    {
        public ChannelId Id { get; }
        public bool IsConnected { get; } = true;
        public List<CanFrame> Written { get; } = new();
        public Result<Unit> NextResult { get; set; } = Result<Unit>.Ok(default);
        public TaskCompletionSource<Result<Unit>>? Blocker { get; set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event Action<CanFrame>? FrameReceived;
        public event Action<ReadLoopError>? ReadLoopError;
        public FakeChannel(ushort handle) => Id = new ChannelId(handle);
        public Task<Result<Unit>> ConnectAsync(BaudRate baud, bool fd, CancellationToken ct = default)
            => Task.FromResult(Result<Unit>.Ok(default));
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask<Result<Unit>> WriteAsync(CanFrame frame, CancellationToken ct = default)
        {
            Written.Add(frame);
            Started.TrySetResult();
            if (Blocker is not null)
                return new ValueTask<Result<Unit>>(Blocker.Task);
            return ValueTask.FromResult(NextResult);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
#pragma warning restore CS0067

    private static ReplayFrame Frame(ushort channel, double timestamp = 0.0)
        => new(timestamp, 0x100, 1, new byte[] { 0x01 }, FrameFlags.None, false, channel);

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        condition().Should().BeTrue("condition should become true before timeout");
    }

    [Fact]
    public async Task PreviewSession_NeverCallsSendService()
    {
        var send = new SendService(NullLogger<SendService>.Instance);
        var ch = new FakeChannel(0x51);
        send.SetChannels(new Dictionary<ChannelId, ICanChannel> { [ch.Id] = ch });
        using var session = new ReplayOutputSession(send);

        session.OnFrameEmitted(Frame(0x51));
        session.OnFrameEmitted(Frame(0x51));
        await Task.Delay(50);

        session.IsAuthorized.Should().BeFalse();
        ch.Written.Should().BeEmpty();
    }

    [Fact]
    public async Task TryAuthorize_TargetNotConnected_Fails()
    {
        var send = new SendService(NullLogger<SendService>.Instance);
        using var session = new ReplayOutputSession(send);

        var ok = session.TryAuthorize(
            new Dictionary<ushort, ChannelId> { [0x51] = new(0x52) }, out var error);

        ok.Should().BeFalse();
        error.Should().Contain("目标通道未连接");
    }

    [Fact]
    public async Task Output_UsesExactTargetWithoutFallback()
    {
        var send = new SendService(NullLogger<SendService>.Instance);
        var source = new FakeChannel(0x51);
        var target = new FakeChannel(0x52);
        send.SetChannels(new Dictionary<ChannelId, ICanChannel>
        {
            [source.Id] = source,
            [target.Id] = target,
        });
        send.ActiveChannel = source;
        using var session = new ReplayOutputSession(send);
        session.TryAuthorize(
            new Dictionary<ushort, ChannelId> { [0x51] = target.Id }, out _).Should().BeTrue();

        session.OnFrameEmitted(Frame(0x51));
        await WaitUntilAsync(() => target.Written.Count == 1);

        source.Written.Should().BeEmpty();
        target.Written.Should().ContainSingle().Which.Channel.Should().Be(target.Id);
    }

    [Fact]
    public async Task Output_QueueFull_ReportsOnceAndDropsWaitingFrames()
    {
        var send = new SendService(NullLogger<SendService>.Instance);
        var blocker = new TaskCompletionSource<Result<Unit>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var target = new FakeChannel(0x52) { Blocker = blocker };
        send.SetChannels(new Dictionary<ChannelId, ICanChannel> { [target.Id] = target });
        using var session = new ReplayOutputSession(send);
        var failures = new List<ReplayOutputFailure>();
        session.FailureOccurred += failures.Add;
        session.TryAuthorize(new Dictionary<ushort, ChannelId> { [0x51] = target.Id }, out _).Should().BeTrue();
        try
        {
            session.OnFrameEmitted(Frame(0x51));
            await target.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            for (var i = 0; i < ReplayOutputSession.QueueLimit; i++)
                session.OnFrameEmitted(Frame(0x51));
            session.IsAuthorized.Should().BeTrue();
            session.OnFrameEmitted(Frame(0x51));
            session.OnFrameEmitted(Frame(0x51));
            session.IsAuthorized.Should().BeFalse();
            failures.Should().ContainSingle().Which.Kind.Should().Be(ReplayOutputFailureKind.QueueFull);
        }
        finally
        {
            blocker.TrySetResult(Result<Unit>.Ok(default));
        }
        await WaitUntilAsync(() => !session.IsDraining);
        target.Written.Should().ContainSingle();
    }

    [Fact]
    public async Task Output_RevokedWithParkedSend_SendsNoFurtherFrame()
    {
        var send = new SendService(NullLogger<SendService>.Instance);
        var target = new FakeChannel(0x52)
        {
            Blocker = new TaskCompletionSource<Result<Unit>>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        send.SetChannels(new Dictionary<ChannelId, ICanChannel> { [target.Id] = target });
        using var session = new ReplayOutputSession(send);
        session.TryAuthorize(
            new Dictionary<ushort, ChannelId> { [0x51] = target.Id }, out _).Should().BeTrue();

        session.OnFrameEmitted(Frame(0x51, 0.1));
        session.OnFrameEmitted(Frame(0x51, 0.2));
        session.OnFrameEmitted(Frame(0x51, 0.3));
        await target.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        session.Revoke(ReplayOutputFailureKind.AuthorizationRevoked, "测试撤销");
        target.Blocker!.TrySetResult(Result<Unit>.Ok(default));
        await Task.Delay(80);

        target.Written.Should().ContainSingle("撤销后即使当前发送被阻塞完成，也不能再派发下一帧");
    }

    [Fact]
    public async Task Output_DisconnectRevokesAndReportsRevoked()
    {
        var send = new SendService(NullLogger<SendService>.Instance);
        var target = new FakeChannel(0x52);
        send.SetChannels(new Dictionary<ChannelId, ICanChannel> { [target.Id] = target });
        var channels = new ConnectedChannelsSource();
        channels.Publish(new[]
        {
            new HilViewModel.ConnectedChannel(0x52, BaudRate.Can1Mbps, false, "CAN2"),
        });
        using var session = new ReplayOutputSession(send, channels);
        ReplayOutputFailure? failure = null;
        session.FailureOccurred += f => failure = f;
        session.TryAuthorize(
            new Dictionary<ushort, ChannelId> { [0x51] = target.Id }, out _).Should().BeTrue();

        channels.Publish(Array.Empty<HilViewModel.ConnectedChannel>());

        session.IsAuthorized.Should().BeFalse();
        failure.Should().NotBeNull();
        failure!.Kind.Should().Be(ReplayOutputFailureKind.AuthorizationRevoked);
        failure.Message.Should().Contain("连接已变化");
    }

    [Fact]
    public async Task Output_WriteFailure_ReportsWriteFailedAndStops()
    {
        var send = new SendService(NullLogger<SendService>.Instance);
        var target = new FakeChannel(0x52)
        {
            NextResult = Result<Unit>.Fail(ErrorCode.IoError, "bus error"),
        };
        send.SetChannels(new Dictionary<ChannelId, ICanChannel> { [target.Id] = target });
        using var session = new ReplayOutputSession(send);
        ReplayOutputFailure? failure = null;
        session.FailureOccurred += f => failure = f;
        session.TryAuthorize(
            new Dictionary<ushort, ChannelId> { [0x51] = target.Id }, out _).Should().BeTrue();

        session.OnFrameEmitted(Frame(0x51, 0.1));
        session.OnFrameEmitted(Frame(0x51, 0.2));
        await WaitUntilAsync(() => failure is not null);
        await Task.Delay(30);

        failure!.Kind.Should().Be(ReplayOutputFailureKind.WriteFailed);
        failure.Message.Should().Contain("bus error");
        target.Written.Should().ContainSingle();
    }

    [Fact]
    public async Task InFlightFailure_AfterRevoke_DoesNotNotifyOrRevokeAgain()
    {
        var send = new SendService(NullLogger<SendService>.Instance);
        var target = new FakeChannel(0x52)
        {
            Blocker = new TaskCompletionSource<Result<Unit>>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        send.SetChannels(new Dictionary<ChannelId, ICanChannel> { [target.Id] = target });
        using var session = new ReplayOutputSession(send);
        ReplayOutputFailure? failure = null;
        session.FailureOccurred += f => failure = f;
        session.TryAuthorize(
            new Dictionary<ushort, ChannelId> { [0x51] = target.Id }, out _).Should().BeTrue();

        session.OnFrameEmitted(Frame(0x51, 0.1));
        await target.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        session.Revoke(ReplayOutputFailureKind.AuthorizationRevoked, "切回仅预览", notifyFailure: false);
        target.Blocker!.TrySetResult(Result<Unit>.Fail(ErrorCode.IoError, "late failure"));
        await Task.Delay(80);

        failure.Should().BeNull("已撤销的旧写入迟到失败不得再通知上层");
        session.IsAuthorized.Should().BeFalse();
        target.Written.Should().ContainSingle();
    }

    [Fact]
    public async Task InFlightFailure_AfterReauthorize_DoesNotClearNewAuthorization()
    {
        var send = new SendService(NullLogger<SendService>.Instance);
        var target = new FakeChannel(0x52)
        {
            Blocker = new TaskCompletionSource<Result<Unit>>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        send.SetChannels(new Dictionary<ChannelId, ICanChannel> { [target.Id] = target });
        using var session = new ReplayOutputSession(send);
        ReplayOutputFailure? failure = null;
        session.FailureOccurred += f => failure = f;
        var mapping = new Dictionary<ushort, ChannelId> { [0x51] = target.Id };
        session.TryAuthorize(mapping, out _).Should().BeTrue();

        session.OnFrameEmitted(Frame(0x51, 0.1));
        await target.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        session.Revoke(ReplayOutputFailureKind.AuthorizationRevoked, "重新确认映射", notifyFailure: false);
        session.TryAuthorize(mapping, out _).Should().BeTrue();
        target.Blocker!.TrySetResult(Result<Unit>.Fail(ErrorCode.IoError, "late failure"));
        await Task.Delay(80);

        failure.Should().BeNull("旧写入失败不得清掉新授权");
        session.IsAuthorized.Should().BeTrue();
    }
}
