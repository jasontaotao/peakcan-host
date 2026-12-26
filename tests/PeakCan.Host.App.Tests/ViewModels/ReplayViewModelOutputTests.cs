using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Services;
using PeakCan.Host.Infrastructure.Channel;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class ReplayViewModelOutputTests
{
    private static readonly int[] ExpectedCounts = { 2, 1 };
#pragma warning disable CS0067
    private sealed class FakeChannel : ICanChannel
    {
        public ChannelId Id { get; }
        public bool IsConnected { get; } = true;
        public System.Collections.Concurrent.ConcurrentQueue<CanFrame> Written { get; } = new();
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
            Written.Enqueue(frame);
            Started.TrySetResult();
            if (Blocker is not null)
                return new ValueTask<Result<Unit>>(Blocker.Task);
            return ValueTask.FromResult(Result<Unit>.Ok(default));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
#pragma warning restore CS0067

    private static ReplayFrame Frame(ushort channel, uint id, double timestamp)
        => new(timestamp, id, 1, new byte[] { 0x01 }, FrameFlags.None, false, channel);

    private static async Task OpenVmAsync(
        ReplayViewModel vm, IReplayService svc, IFileDialogService dialog)
    {
        dialog.ShowOpenDialog(Arg.Any<string>()).Returns("/tmp/output.asc");
        svc.LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        svc.TotalDuration.Returns(5.0);
        await vm.OpenCommand.ExecuteAsync(null);
    }

    private static (
        ReplayViewModel Vm,
        IReplayService Svc,
        IFileDialogService Dialog,
        ReplayOutputSession Session,
        SendService Send,
        ConnectedChannelsSource Channels) NewVm(params ReplayFrame[] frames)
    {
        var svc = Substitute.For<IReplayService>();
        svc.Frames.Returns(frames);
        svc.CanIdFilter.Returns((IReadOnlySet<uint>?)null);
        svc.StartTimestamp.Returns((double?)null);
        svc.EndTimestamp.Returns((double?)null);
        svc.ActiveLoopRegion.Returns(((double Start, double End)?)null);
        var dialog = Substitute.For<IFileDialogService>();
        var hasher = Substitute.For<IAscContentHasher>();
        var locator = Substitute.For<IAscLocator>();
        var library = new TraceSessionLibrary(
            Path.Combine(Path.GetTempPath(), $"tmtrace-out-{Guid.NewGuid():N}.tmtrace"),
            NullLogger<TraceSessionLibrary>.Instance);
        var recent = new RecentSessionsService(
            NullLogger<RecentSessionsService>.Instance,
            Path.Combine(Path.GetTempPath(), $"recent-out-{Guid.NewGuid():N}.json"));
        var send = new SendService(NullLogger<SendService>.Instance);
        var channels = new ConnectedChannelsSource();
        var session = new ReplayOutputSession(send, channels);
        var vm = new ReplayViewModel(
            svc, dialog, hasher, locator, library, recent, null, null, session);
        return (vm, svc, dialog, session, send, channels);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10).ConfigureAwait(false);
        condition().Should().BeTrue("condition should become true before timeout");
    }

    [Fact]
    public async Task OutputSetup_ShowsMappingAndExpectedCount_AndBlocksMissingMapping()
    {
        var (vm, svc, dialog, session, send, channels) = NewVm(
            Frame(0x51, 0x100, 0.1),
            Frame(0x51, 0x100, 0.2),
            Frame(0x52, 0x101, 0.3));
        var chA = new FakeChannel(0x61);
        var chB = new FakeChannel(0x62);
        send.SetChannels(new Dictionary<ChannelId, ICanChannel> { [chA.Id] = chA, [chB.Id] = chB });
        channels.Publish(new[]
        {
            new HilViewModel.ConnectedChannel(0x61, BaudRate.Can1Mbps, false, "CAN-A"),
            new HilViewModel.ConnectedChannel(0x62, BaudRate.Can1Mbps, false, "CAN-B"),
        });
        await OpenVmAsync(vm, svc, dialog);

        vm.OpenOutputSetupCommand.Execute(null);

        vm.OutputMappingRows.Should().HaveCount(2);
        vm.OutputMappingRows.Select(r => r.FrameCount).Should().BeEquivalentTo(ExpectedCounts);
        vm.OutputExpectedFrameCount.Should().Be(3);
        vm.CanConfirmBusOutput.Should().BeFalse("未映射时不得启动输出");
        vm.OutputValidationMessage.Should().Contain("未映射");

        foreach (var row in vm.OutputMappingRows)
            row.Target = vm.OutputTargets.First(t => t.Channel == new ChannelId(0x61));

        vm.CanConfirmBusOutput.Should().BeTrue();
        vm.ConfirmBusOutputCommand.Execute(null);

        session.IsAuthorized.Should().BeTrue();
        vm.OutputModeText.Should().Be("输出到总线");

        vm.CancelBusOutputCommand.Execute(null);
        session.IsAuthorized.Should().BeFalse();
        vm.OutputModeText.Should().Be("仅预览");
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Output_TargetNotConnectedAtDispatch_PausesAndExplains()
    {
        var (vm, svc, dialog, session, send, channels) = NewVm(Frame(0x51, 0x100, 0.1));
        var target = new FakeChannel(0x61);
        send.SetChannels(new Dictionary<ChannelId, ICanChannel> { [target.Id] = target });
        channels.Publish(new[]
        {
            new HilViewModel.ConnectedChannel(0x61, BaudRate.Can1Mbps, false, "CAN-A"),
        });
        await OpenVmAsync(vm, svc, dialog);
        vm.OpenOutputSetupCommand.Execute(null);
        vm.OutputMappingRows.Single().Target = vm.OutputTargets.Single();
        vm.ConfirmBusOutputCommand.Execute(null);
        session.IsAuthorized.Should().BeTrue();

        send.SetChannels(null);
        session.OnFrameEmitted(Frame(0x51, 0x100, 0.1));
        await WaitUntilAsync(() => vm.ErrorMessage is not null);

        vm.ErrorMessage.Should().Contain("总线输出已暂停");
        vm.ErrorMessage.Should().Contain("目标通道");
        vm.OutputModeText.Should().Be("仅预览");
        svc.Received(1).Pause();
    }

    [Fact]
    public async Task Output_RestoreDoesNotResumeOutput()
    {
        var (vm, svc, dialog, session, send, channels) = NewVm(Frame(0x51, 0x100, 0.1));
        var target = new FakeChannel(0x61);
        send.SetChannels(new Dictionary<ChannelId, ICanChannel> { [target.Id] = target });
        channels.Publish(new[]
        {
            new HilViewModel.ConnectedChannel(0x61, BaudRate.Can1Mbps, false, "CAN-A"),
        });
        await OpenVmAsync(vm, svc, dialog);
        vm.OpenOutputSetupCommand.Execute(null);
        vm.OutputMappingRows.Single().Target = vm.OutputTargets.Single();
        vm.ConfirmBusOutputCommand.Execute(null);
        session.IsAuthorized.Should().BeTrue();

        var replacement = Substitute.For<IReplayService>();
        replacement.TotalDuration.Returns(1.0);
        var staging = new ReplayStaging(
            replacement,
            new TraceSessionBundleDto { Sources = new List<BundleSourceDto>() },
            "/tmp/replacement.asc");
        vm.CommitStaged(staging);

        session.IsAuthorized.Should().BeFalse("恢复工作区/切服务后不得恢复输出授权");
        vm.OutputModeText.Should().Be("仅预览");
    }

    private sealed class DeferredSynchronizationContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _pending = new();

        public int PendingCount
        {
            get { lock (_pending) return _pending.Count; }
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_pending) _pending.Enqueue((d, state));
        }

        public void Drain()
        {
            while (true)
            {
                (SendOrPostCallback Callback, object? State) item;
                lock (_pending)
                {
                    if (_pending.Count == 0) break;
                    item = _pending.Dequeue();
                }
                item.Callback(item.State);
            }
        }
    }

    [Fact]
    public async Task StaleOutputFailure_AfterServiceSwap_DoesNotPauseNewService()
    {
        var oldContext = SynchronizationContext.Current;
        var context = new DeferredSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            // 只让 ReplayViewModel ctor 捕获 deferred context；测试自身 await 必须回到默认上下文，
            // 否则续延会排进尚未泵送的 deferred 队列形成死锁。
            var (vm, svc, dialog, session, send, channels) = NewVm(Frame(0x51, 0x100, 0.1));
            SynchronizationContext.SetSynchronizationContext(oldContext);
            var target = new FakeChannel(0x61);
            send.SetChannels(new Dictionary<ChannelId, ICanChannel> { [target.Id] = target });
            channels.Publish(new[]
            {
                new HilViewModel.ConnectedChannel(0x61, BaudRate.Can1Mbps, false, "CAN-A"),
            });
            await OpenVmAsync(vm, svc, dialog);
            vm.OpenOutputSetupCommand.Execute(null);
            vm.OutputMappingRows.Single().Target = vm.OutputTargets.Single();
            vm.ConfirmBusOutputCommand.Execute(null);
            session.IsAuthorized.Should().BeTrue();
            context.Drain();

            // 旧会话在派发期失败：失败回调经 UI SynchronizationContext 排队，
            // 但排队期间工作区恢复把 live 服务换成了新实例。
            send.SetChannels(null);
            session.OnFrameEmitted(Frame(0x51, 0x100, 0.1));
            await WaitUntilAsync(() => context.PendingCount >= 2);

            var replacement = Substitute.For<IReplayService>();
            replacement.TotalDuration.Returns(1.0);
            vm.CommitStaged(new ReplayStaging(
                replacement,
                new TraceSessionBundleDto { Sources = new List<BundleSourceDto>() },
                "/tmp/replacement.asc"));
            context.Drain();

            replacement.DidNotReceive().Pause();
            vm.IsPaused.Should().BeFalse("旧会话的失败回调不得暂停已切换的新服务");
            vm.ErrorMessage.Should().BeNull();
            vm.OutputModeText.Should().Be("仅预览");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(oldContext);
        }
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("pause")]
    [InlineData("workspace")]
    public async Task StopOrPause_DiscardsQueuedFramesBeforeNextAuthorization(string action)
    {
        var first = Frame(0x51, 0x100, 0.1);
        var queued = Frame(0x51, 0x101, 0.2);
        var (vm, svc, dialog, session, send, channels) = NewVm(first, queued);
        using var output = session;
        using var model = vm;
        var blocker = new TaskCompletionSource<Result<Unit>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var target = new FakeChannel(0x61) { Blocker = blocker };
        send.SetChannels(new Dictionary<ChannelId, ICanChannel> { [target.Id] = target });
        channels.Publish([new HilViewModel.ConnectedChannel(0x61, BaudRate.Can1Mbps, false, "CAN-A")]);
        await OpenVmAsync(vm, svc, dialog);
        vm.OpenOutputSetupCommand.Execute(null);
        vm.OutputMappingRows.Single().Target = vm.OutputTargets.Single();
        vm.ConfirmBusOutputCommand.Execute(null);
        svc.State.Returns(ReplayState.Playing);
        vm.PlayCommand.Execute(null);
        try
        {
            svc.FrameEmitted += Raise.Event<Action<ReplayFrame>>(first);
            await target.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            svc.FrameEmitted += Raise.Event<Action<ReplayFrame>>(queued);
            if (action == "stop") vm.StopCommand.Execute(null);
            else if (action == "pause") vm.PauseCommand.Execute(null);
            else vm.PauseForWorkspaceStop();

            vm.IsPlaying.Should().BeFalse();
            vm.IsPaused.Should().Be(action != "stop");
            session.IsAuthorized.Should().BeFalse();
            vm.IsOutputDraining.Should().BeTrue();
            vm.PlayCommand.CanExecute(null).Should().BeFalse();
            vm.CanConfirmBusOutput.Should().BeFalse();
            vm.OutputModeText.Should().Be("仅预览");
            svc.FrameEmitted += Raise.Event<Action<ReplayFrame>>(queued);
        }
        finally
        {
            blocker.TrySetResult(Result<Unit>.Ok(default));
        }

        await WaitUntilAsync(() => !vm.IsOutputDraining);
        vm.PlayCommand.CanExecute(null).Should().BeTrue();
        // 新批次的末帧作为串行工作线程的屏障，确保旧帧没有在停止后补发。
        session.TryAuthorize(new Dictionary<ushort, ChannelId> { [0x51] = target.Id }, out _).Should().BeTrue();
        session.OnFrameEmitted(Frame(0x51, 0x102, 0.3));
        await WaitUntilAsync(() => target.Written.Any(f => f.Id.Raw == 0x102));
        target.Written.Select(f => f.Id.Raw).Should().Equal(0x100u, 0x102u);
    }

    [Fact]
    public async Task EndOfFile_FinishesLastQueuedFrame_ThenReturnsToPreview()
    {
        var send = new SendService(NullLogger<SendService>.Instance);
        var blocker = new TaskCompletionSource<Result<Unit>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var target = new FakeChannel(0x61) { Blocker = blocker };
        send.SetChannels(new Dictionary<ChannelId, ICanChannel> { [target.Id] = target });
        using var session = new ReplayOutputSession(send);
        session.TryAuthorize(new Dictionary<ushort, ChannelId> { [0x51] = target.Id }, out _).Should().BeTrue();
        session.OnFrameEmitted(Frame(0x51, 0x100, 0.1));
        await target.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        session.OnFrameEmitted(Frame(0x51, 0x101, 0.2));
        session.CompletePlayback();
        session.IsDraining.Should().BeTrue();
        session.OnFrameEmitted(Frame(0x51, 0x102, 0.3));
        blocker.SetResult(Result<Unit>.Ok(default));
        await WaitUntilAsync(() => !session.IsDraining);
        session.IsAuthorized.Should().BeFalse();
        target.Written.Select(f => f.Id.Raw).Should().Equal(0x100u, 0x101u);
    }

    [Fact]
    public async Task InFlightOutputFailure_AfterCommitStaged_DoesNotPauseNewService()
    {
        var (vm, svc, dialog, session, send, channels) = NewVm(Frame(0x51, 0x100, 0.1));
        var target = new FakeChannel(0x61)
        {
            Blocker = new TaskCompletionSource<Result<Unit>>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        send.SetChannels(new Dictionary<ChannelId, ICanChannel> { [target.Id] = target });
        channels.Publish(new[]
        {
            new HilViewModel.ConnectedChannel(0x61, BaudRate.Can1Mbps, false, "CAN-A"),
        });
        await OpenVmAsync(vm, svc, dialog);
        vm.OpenOutputSetupCommand.Execute(null);
        vm.OutputMappingRows.Single().Target = vm.OutputTargets.Single();
        vm.ConfirmBusOutputCommand.Execute(null);
        session.IsAuthorized.Should().BeTrue();

        session.OnFrameEmitted(Frame(0x51, 0x100, 0.1));
        await target.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var replacement = Substitute.For<IReplayService>();
        replacement.TotalDuration.Returns(1.0);
        vm.CommitStaged(new ReplayStaging(
            replacement,
            new TraceSessionBundleDto { Sources = new List<BundleSourceDto>() },
            "/tmp/replacement.asc"));
        target.Blocker!.TrySetResult(Result<Unit>.Fail(ErrorCode.IoError, "late bus error"));
        await Task.Delay(100);

        replacement.DidNotReceive().Pause();
        vm.IsPaused.Should().BeFalse("在途旧写入迟到失败不得暂停已切换的新服务");
        vm.ErrorMessage.Should().BeNull();
        vm.OutputModeText.Should().Be("仅预览");
    }
}
