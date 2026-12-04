using System.IO;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Composition;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.J1939;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Services.MultiFrame;
using PeakCan.Host.App.Services.Scripting;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.Tests.Services.Bench;
using PeakCan.Host.App.Tests.ViewModels.Bench;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Bench;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.App.ViewModels.Xcp;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Analysis;
using PeakCan.HIL.Core.J1939;
using PeakCan.Host.Core.HIL.Contracts;
using PeakCan.Host.Core.J1939;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Infrastructure.Channel;
using PeakCan.Host.Infrastructure.HIL.Reporting;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Measurement;

/// <summary>
/// 参与者清单守卫。
/// <para>
/// 清单漏一项 = 那个领域在全局 Stop 时被漏掉，用户以为停了其实还在跑。
/// 没有异常、没有日志。所以清单本身要有一条测试钉住。
/// </para>
/// <para>
/// 直接调 <see cref="MeasurementParticipantFactory.Build"/>，不经 DI 解析协调器——
/// 协调器的 DI 注册是 Task 12 的事。依赖从真实宿主解析：属性名/方法名写错就是编译错，
/// 与生产接线使用同一批类型，不引入替身漂移。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public class MeasurementParticipantFactoryTests
{
    [Fact]
    public void Participant_List_Covers_Every_Domain_The_Spec_Names()
    {
        using var host = new AppHostBuilder().Build();
        var coordinator = BuildCoordinator(host.Services);

        var ids = coordinator.Participants.Select(p => p.ParticipantId).ToArray();

        ids.Should().BeEquivalentTo(
        [
            "acquisition.can",
            "record",
            "xcp.acquisition",
            "replay",
            "bench.cyclic",
            "send.cyclic",
            "send.cyclic.dbc",
            "send.cyclic.j1939",
            "send.multiframe",
            "script",
            "hil.run",
            "hil.trial",
            "uds.testerpresent",
            "uds.flash",
        ], "总 spec §6.3 列出的每一个可停领域都必须有参与者（子 spec §11.4 清单）");
    }

    [Fact]
    public void Stop_Order_Follows_The_Spec_Dag()
    {
        using var host = new AppHostBuilder().Build();
        var coordinator = BuildCoordinator(host.Services);

        int OrderOf(string id) => coordinator.Participants.Single(p => p.ParticipantId == id).StopOrder;

        // 总 spec §6.3：先停写类 → 回放 → XCP 采集 → CAN 采集门 → 记录。
        OrderOf("send.cyclic").Should().BeLessThan(OrderOf("replay"));
        OrderOf("hil.run").Should().BeLessThan(OrderOf("replay"));
        OrderOf("uds.flash").Should().BeLessThan(OrderOf("replay"));
        OrderOf("replay").Should().BeLessThan(OrderOf("xcp.acquisition"));
        OrderOf("xcp.acquisition").Should().BeLessThan(OrderOf("acquisition.can"));
        OrderOf("acquisition.can").Should().BeLessThan(OrderOf("record"),
            "记录最后停，避免文件尾部异常");
    }

    [Fact]
    public void Flash_Participant_Requires_Confirmation()
    {
        using var host = new AppHostBuilder().Build();
        var coordinator = BuildCoordinator(host.Services);

        var flash = coordinator.Participants.Single(p => p.ParticipantId == "uds.flash");

        flash.StopConfirmation.Should().NotBeNullOrEmpty(
            "刷写不得被粗暴中断，必须先提示（总 spec §6.3）");
        flash.HasResidualAfterStop.Should().BeFalse();
    }

    [Fact]
    public async Task Cyclic_Send_Participant_Stop_Actually_Stops_The_Service()
    {
        // 这条存在的理由：其余测试都只断言参与者的静态属性（StopConfirmation / StopOrder），
        // 把 stop lambda 整段删掉仍然全绿。这里执行真实的 StopAsync，
        // 断言它确实把底层服务停了——删掉 lambda 里的 CyclicSend.Stop() 就会红。
        using var host = new AppHostBuilder().Build();
        var coordinator = BuildCoordinator(host.Services);
        var cyclic = host.Services.GetRequiredService<CyclicSendService>();

        var p = coordinator.Participants.Single(x => x.ParticipantId == "send.cyclic");

        // 直接驱动底层服务进入运行态（不需要真连接：Start 只起定时器）。
        cyclic.Start(
            new PeakCan.HIL.Core.CanFrame(
                new PeakCan.HIL.Core.CanId(0x123, PeakCan.HIL.Core.FrameFormat.Standard),
                new byte[] { 0x01 }, PeakCan.HIL.Core.FrameFlags.None,
                new PeakCan.HIL.Core.ChannelId(0x51),
                PeakCan.HIL.Core.Timestamp.FromMicroseconds(1)),
            TimeSpan.FromSeconds(10));
        cyclic.IsRunning.Should().BeTrue("前置条件：周期发送已在跑");

        var outcome = await p.StopAsync(CancellationToken.None);

        cyclic.IsRunning.Should().BeFalse(
            "参与者的 stop lambda 必须真的调 CyclicSend.Stop()，否则全局 Stop 停不住周期发送");
        outcome.Status.Should().Be(StopStatus.Stopped);
    }

    [Fact]
    public void TesterPresent_Participant_Carries_The_Session_Warning()
    {
        // §6.3：停 TesterPresent 必须提示 ECU 可能退出非默认会话。
        // 删掉 stopConfirmation 这条就红。
        using var host = new AppHostBuilder().Build();
        var coordinator = BuildCoordinator(host.Services);

        var tp = coordinator.Participants.Single(p => p.ParticipantId == "uds.testerpresent");

        tp.StopConfirmation.Should().Contain("会话",
            "不提示的话用户不知道停保活会让 ECU 退出非默认会话");
    }

    [Fact]
    public async Task Dbc_Cyclic_Participant_Stop_Actually_Stops_The_Service()
    {
        using var host = new AppHostBuilder().Build();
        var cyclic = host.Services.GetRequiredService<CyclicDbcSendService>();
        var message = BenchTestDbc.ThreeSignals();
        cyclic.Start(
            () => (message, new Dictionary<string, double>(StringComparer.Ordinal)),
            TimeSpan.FromSeconds(10));
        cyclic.IsRunning.Should().BeTrue("前置：DBC 周期发送已在跑");

        var coordinator = BuildCoordinator(host.Services);
        var participant = coordinator.Participants.Single(p => p.ParticipantId == "send.cyclic.dbc");

        await participant.StopAsync(CancellationToken.None);

        cyclic.IsRunning.Should().BeFalse(
            "参与者必须真的调 CyclicDbcSendService.Stop()，不能只报 Stopped");
    }

    [Fact]
    public async Task J1939_Participant_Stop_Waits_For_The_InFlight_Tick()
    {
        using var host = new AppHostBuilder().Build();
        var timers = new FakeTimerFactory();
        var j1939 = new J1939CyclicSendService(timers);
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var layer = new J1939TpLayer(
            (_, _) => ValueTask.FromResult(Result<Unit>.Ok(default)),
            new J1939TpOptions { BamIntervalMs = 0 });
        j1939.Start(new J1939SendSpec(
            layer,
            SingleFrameSend: async (_, _) =>
            {
                started.TrySetResult(true);
                await release.Task.ConfigureAwait(false);
                return Result<Unit>.Ok(default);
            },
            Pgn: 0x2600, Priority: 6, Sa: 0x56, Da: null,
            Payload: new byte[] { 1 }, Mode: TpMode.Single),
            TimeSpan.FromSeconds(1));
        timers.CreatedCyclicTimers.Single().Fire();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var coordinator = BuildCoordinator(host.Services, j1939: j1939);
        var participant = coordinator.Participants.Single(p => p.ParticipantId == "send.cyclic.j1939");

        var stop = participant.StopAsync(CancellationToken.None);
        stop.IsCompleted.Should().BeFalse(
            "J1939 在途 BAM/单帧发送未收尾，全局 Stop 不得提前报 Stopped");

        release.TrySetResult(true);
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        j1939.IsRunning.Should().BeFalse();
    }

    [Fact]
    public async Task MultiFrame_Participant_Stop_Waits_For_The_Running_Sequence()
    {
        using var host = new AppHostBuilder().Build();
        var send = new BlockingSendService();
        var multiFrame = new MultiFrameSendViewModel(new SequenceSendService(send));

        multiFrame.SendCommand.Execute(null);
        await send.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var coordinator = BuildCoordinator(host.Services, multiFrame: multiFrame);
        var participant = coordinator.Participants.Single(p => p.ParticipantId == "send.multiframe");

        var stop = participant.StopAsync(CancellationToken.None);
        stop.IsCompleted.Should().BeFalse(
            "MultiFrame 运行任务仍在 SendAsync 里，全局 Stop 不得提前返回");

        send.Release.TrySetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        multiFrame.IsRunning.Should().BeFalse();
    }

    [Fact]
    public async Task Bench_Participant_Stop_Waits_For_The_InFlight_Tick()
    {
        using var host = new AppHostBuilder().Build();
        using var bench = new BenchPanelHarness();
        bench.Vm.AddSignals(new[] { (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        bench.Vm.Groups[0].Cards.Single().IsArmed = true;
        bench.PushBaseline(new byte[8]);

        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bench.SendService.SendOverride = async _ =>
        {
            started.TrySetResult(true);
            await release.Task.ConfigureAwait(false);
            return Result<Unit>.Ok(default);
        };

        (await bench.Vm.StartAsync(owner: null)).Should().BeTrue();
        var tick = Task.Run(() => bench.Timers.CreatedCyclicTimers.Last().Fire());
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var coordinator = BuildCoordinator(host.Services, bench: bench.Vm);
        var participant = coordinator.Participants.Single(p => p.ParticipantId == "bench.cyclic");

        var stop = participant.StopAsync(CancellationToken.None);
        stop.IsCompleted.Should().BeFalse(
            "Bench 在途 tick 仍在发送，全局 Stop 不得提前返回");

        release.TrySetResult(true);
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        await tick.WaitAsync(TimeSpan.FromSeconds(5));
        bench.Scheduler.Status.IsRunning.Should().BeFalse();
        bench.Vm.IsRunning.Should().BeFalse();
    }

    /// <summary>阻塞在 SendAsync，直到测试放行；用来制造「Stop 时序列仍在跑」。</summary>
    private sealed class BlockingSendService : SendService
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public BlockingSendService()
            : base(Microsoft.Extensions.Logging.Abstractions.NullLogger<SendService>.Instance)
        {
        }

        public override async ValueTask<Result<Unit>> SendAsync(
            CanFrame frame, CancellationToken ct = default)
        {
            Started.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return Result<Unit>.Ok(default);
        }
    }

    [Fact]
    public async Task Hil_Trial_Participant_Waits_For_The_Trial_Task_And_Cancels_Its_Token()
    {
        using var host = new AppHostBuilder().Build();
        var suitePath = Path.Combine(Path.GetTempPath(), $"trial-{Guid.NewGuid():N}.suite.json");
        await File.WriteAllTextAsync(suitePath,
            """{"name":"S","cases":[],"globalCaseFixtureKeys":[],"suiteFixtureKeys":[],"config":{},"channels":[]}""");
        try
        {
            var source = new ConnectedChannelsSource();
            source.Publish([new HilViewModel.ConnectedChannel(
                0x51, BaudRate.CanFd1Mbps, true, "USB1", Substitute.For<ICanChannel>())]);
            var trialService = Substitute.For<ITrialRunService>();
            var trialTcs = new TaskCompletionSource<TrialRunResult>();
            CancellationToken? trialToken = null;
            trialService.RunAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<TrialChannelContext>>(),
                    Arg.Do<CancellationToken>(t => trialToken = t))
                .Returns(trialTcs.Task);

            var hil = new HilViewModel(
                Substitute.For<IHilRunnerService>(), NullLogger<HilViewModel>.Instance,
                Substitute.For<IFileDialogService>(), Substitute.For<IHilAnalysisService>(),
                Substitute.For<IHilReportService>(),
                connectedChannelsSource: source,
                trialRunService: trialService);
            hil.SelectedMode = HilMode.Hardware;
            hil.SuitePath = suitePath;
            hil.RefreshAvailableChannels();

            var coordinator = BuildCoordinator(host.Services, hil: hil);
            var participant = coordinator.Participants.Single(p => p.ParticipantId == "hil.trial");

            hil.TrialRunEnvironmentCommand.Execute(null);
            await WaitUntilAsync(() => hil.IsTrialing);

            var stopTask = participant.StopAsync(CancellationToken.None);
            await Task.Delay(50);

            stopTask.IsCompleted.Should().BeFalse(
                "试运行任务未收尾前，参与者不得立即返回「已停止」");
            hil.IsTrialing.Should().BeTrue();
            trialToken!.Value.IsCancellationRequested.Should().BeTrue(
                "hil.trial 必须取消试运行命令的 token，而不是 StopCommand 的 _runCts");

            trialTcs.SetResult(new TrialRunResult(true, [], IsFullHandshakeCheck: true));
            var outcome = await stopTask;

            outcome.Status.Should().Be(StopStatus.Stopped);
            hil.IsTrialing.Should().BeFalse();
        }
        finally
        {
            if (File.Exists(suitePath)) File.Delete(suitePath);
        }
    }

    [Fact]
    public async Task Recheck_Active_After_Stop_Reports_Partially_Stopped()
    {
        var stillActive = true;
        var participant = new MeasurementParticipant(
            "x", "X", stopOrder: 1,
            isActive: () => stillActive,
            stop: _ => Task.CompletedTask,
            recheckActiveAfterStop: true);

        var outcome = await participant.StopAsync(CancellationToken.None);

        outcome.Status.Should().Be(StopStatus.PartiallyStopped);
        outcome.Detail.Should().Contain("仍在收尾");

        stillActive = false;
        (await participant.StopAsync(CancellationToken.None)).Status
            .Should().Be(StopStatus.Stopped);
    }

    [Fact]
    public async Task Replay_Participant_Routes_Stop_To_Committed_New_Service()
    {
        using var host = new AppHostBuilder().Build();
        var vm = host.Services.GetRequiredService<ReplayViewModel>();
        var participant = BuildCoordinator(host.Services)
            .Participants.Single(p => p.ParticipantId == "replay");

        // 模拟工作区恢复：live 服务被 swap 成 staging 服务。
        var newService = Substitute.For<IReplayService>();
        var staging = new ReplayStaging(
            newService, new TraceSessionBundleDto(), "staged.asc");
        vm.CommitStaged(staging);
        vm.IsPlaying = true;
        participant.IsActive.Should().BeTrue();

        var outcome = await participant.StopAsync(CancellationToken.None);

        outcome.Status.Should().Be(StopStatus.Stopped);
        newService.Received(1).Pause();
        vm.IsPlaying.Should().BeFalse("参与者必须暂停 swap 后的新服务，而不是旧的 live 单例");
        vm.IsPaused.Should().BeTrue();
        participant.IsActive.Should().BeFalse();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        throw new TimeoutException("condition not met in time");
    }

    /// <summary>
    /// 按生产接线的同一套依赖构造协调器。顺序与 <see cref="MeasurementParticipantDependencies"/>
    /// 的声明顺序一致；漏解一个依赖就是编译错或 DI 异常，不会静默。
    /// </summary>
    private static GlobalMeasurementCoordinator BuildCoordinator(
        IServiceProvider sp,
        BenchPanelViewModel? bench = null,
        J1939CyclicSendService? j1939 = null,
        MultiFrameSendViewModel? multiFrame = null,
        HilViewModel? hil = null)
    {
        var deps = new MeasurementParticipantDependencies(
            sp.GetRequiredService<ChannelRouter>(),
            sp.GetRequiredService<RecordService>(),
            sp.GetRequiredService<RecordViewModel>(),
            sp.GetRequiredService<XcpAcquisitionPanelViewModel>(),
            sp.GetRequiredService<ReplayViewModel>(),
            bench ?? sp.GetRequiredService<BenchPanelViewModel>(),
            sp.GetRequiredService<CyclicSendService>(),
            sp.GetRequiredService<SendViewModel>(),
            sp.GetRequiredService<CyclicDbcSendService>(),
            sp.GetRequiredService<DbcSendViewModel>(),
            j1939 ?? sp.GetRequiredService<J1939CyclicSendService>(),
            multiFrame ?? sp.GetRequiredService<MultiFrameSendViewModel>(),
            sp.GetRequiredService<ScriptEngine>(),
            sp.GetRequiredService<ScriptViewModel>(),
            hil ?? sp.GetRequiredService<HilViewModel>(),
            sp.GetRequiredService<SessionPanelViewModel>(),
            sp.GetRequiredService<FlashPanelViewModel>());

        return new GlobalMeasurementCoordinator(MeasurementParticipantFactory.Build(deps), null, null);
    }
}
