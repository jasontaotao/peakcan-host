using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.Core.Services;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Bench;

public class BenchCyclicSchedulerLifecycleTests
{
    [Fact]
    public void Start_Creates_One_Timer_And_Status_Is_Running()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();

        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));

        h.Timers.CreatedCyclicTimers.Should().HaveCount(1);
        h.Scheduler.Status.IsRunning.Should().BeTrue();
        h.Scheduler.Status.StopReason.Should().BeNull();
    }

    [Fact]
    public void Tick_All_Armed_Sends_One_Frame()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().HaveCount(1);
        h.Scheduler.Status.SuccessCount.Should().Be(1);
    }

    [Fact]
    public void Null_Plan_Tick_Sends_Nothing_And_Stays_Running()
    {
        using var h = new SchedulerHarness();
        h.Scheduler.Start(() => null, TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().BeEmpty();
        h.Scheduler.Status.IsRunning.Should().BeTrue();
    }

    [Fact]
    public void Stop_Records_Reason_And_Disposes_Timer()
    {
        using var h = new SchedulerHarness();
        h.Scheduler.Start(() => null, TimeSpan.FromMilliseconds(100));
        var timer = h.Timers.CreatedCyclicTimers.Single();

        h.Scheduler.Stop(BenchStopReason.Manual);
        h.Tick(); // 已释放的 timer 绝不能再回调

        h.Scheduler.Status.IsRunning.Should().BeFalse();
        h.Scheduler.Status.StopReason.Should().Be(BenchStopReason.Manual);
        timer.FireCount.Should().Be(0, "Stop 必须释放 timer");
    }

    [Fact]
    public void Channel_Going_Null_Stops_With_NoChannel()
    {
        using var h = new SchedulerHarness();
        h.Scheduler.Start(() => null, TimeSpan.FromMilliseconds(100));

        h.Sender.ActiveChannel = null;
        h.Tick();

        h.Scheduler.Status.IsRunning.Should().BeFalse();
        h.Scheduler.Status.StopReason.Should().Be(BenchStopReason.NoChannel);
    }

    [Fact]
    public void Channel_Id_Changing_Stops_With_ChannelChanged()
    {
        using var h = new SchedulerHarness();
        h.Scheduler.Start(() => null, TimeSpan.FromMilliseconds(100));

        h.Sender.ActiveChannel = new StubChannel(new ChannelId(0x52));
        h.Tick();

        h.Scheduler.Status.IsRunning.Should().BeFalse();
        h.Scheduler.Status.StopReason.Should().Be(BenchStopReason.ChannelChanged);
    }

    [Fact]
    public void Start_While_Running_Stops_First_Then_Starts_New_Timer()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        var plan = () => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3)));
        h.Scheduler.Start(plan, TimeSpan.FromMilliseconds(100));
        var first = h.Timers.CreatedCyclicTimers.Single();
        h.Tick();
        h.Scheduler.Status.LastSendTickCount64.Should().BeGreaterThan(0, "第一轮已成功发送过一拍");
        var firedBeforeRestart = first.FireCount;

        h.Scheduler.Start(plan, TimeSpan.FromMilliseconds(50));

        h.Timers.CreatedCyclicTimers.Should().HaveCount(2, "第二次 Start 先 Stop(Manual) 再起新表");
        first.Fire();
        first.FireCount.Should().Be(firedBeforeRestart, "第一次的 timer 必须被 Stop 释放");
        h.Scheduler.Status.IsRunning.Should().BeTrue();
        h.Scheduler.Status.LastSendTickCount64.Should().Be(0, "重启不得继承上一轮的 tick");
        h.Scheduler.Status.SuccessCount.Should().Be(0);
    }

    [Fact]
    public void Stale_Timer_From_Previous_Run_Does_Not_Send_Or_Count()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        var plan = () => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3)));
        h.Scheduler.Start(plan, TimeSpan.FromMilliseconds(100));
        var first = h.Timers.CreatedCyclicTimers.Single();
        // 捕获旧回调与状态：模拟「已越过 CheckChannel、Stop/重启后才落地」的在飞行 tick。
        var staleCallback = first.TickCallback;
        var staleState = first.State;
        h.Tick();
        h.Sender.Sent.Should().HaveCount(1);
        h.Scheduler.Status.SuccessCount.Should().Be(1);

        h.Scheduler.Stop(BenchStopReason.Manual);
        h.Scheduler.Start(plan, TimeSpan.FromMilliseconds(100));

        staleCallback(staleState);

        h.Sender.Sent.Should().HaveCount(1, "旧 timer 的 tick 不得再发帧");
        h.Scheduler.Status.SuccessCount.Should().Be(0, "不得污染新一轮计数");
        h.Scheduler.Status.LastSendTickCount64.Should().Be(0);
    }

    [Fact]
    public void Start_Rejects_Sub_Millisecond_Period()
    {
        using var h = new SchedulerHarness();

        var act = () => h.Scheduler.Start(() => null, TimeSpan.FromTicks(1));

        act.Should().Throw<ArgumentOutOfRangeException>();
        h.Timers.CreatedCyclicTimers.Should().BeEmpty();
        h.Scheduler.Status.IsRunning.Should().BeFalse();
    }

    [Fact]
    public void Plan_Channel_Mismatch_Records_Group_Error_And_Sends_Nothing()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        var foreign = new ChannelId(0x52);
        h.Scheduler.Start(
            () => new BenchSendPlan(foreign, new[] { h.Target(msg, null, ("A", 1)) }),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().BeEmpty("计划通道与当前通道不一致时不得发帧");
        h.Scheduler.Status.GroupErrors.Should().ContainKey("BMS_Status");
        h.Scheduler.Status.IsRunning.Should().BeTrue();
    }

    [Fact]
    public void Start_When_Timer_Factory_Throws_Leaves_Scheduler_Not_Running()
    {
        var sender = new FakeSendService { ActiveChannel = new StubChannel(new ChannelId(0x51)) };
        var scheduler = new BenchCyclicScheduler(
            new ThrowingTimerFactory(), new RecordingEncoder(), sender,
            new BenchFrameHub(), NullLogger<BenchCyclicScheduler>.Instance);

        var act = () => scheduler.Start(() => null, TimeSpan.FromMilliseconds(100));

        act.Should().Throw<InvalidOperationException>();
        scheduler.Status.IsRunning.Should().BeFalse("工厂抛异常时不得停留在运行中");
    }

    private sealed class ThrowingTimerFactory : ITimerFactory
    {
        public IPeriodicTimer CreateTimer(TimeSpan period) => throw new InvalidOperationException("factory boom");

        public ICyclicTimer CreateCyclicTimer(Action<object?> tickCallback, object? state, TimeSpan period)
            => throw new InvalidOperationException("factory boom");
    }

    [Fact]
    public void Dispose_Stops_With_AppShutdown()
    {
        var h = new SchedulerHarness();
        h.Scheduler.Start(() => null, TimeSpan.FromMilliseconds(100));

        h.Scheduler.Dispose();

        h.Scheduler.Status.IsRunning.Should().BeFalse();
        h.Scheduler.Status.StopReason.Should().Be(BenchStopReason.AppShutdown);
    }

    [Fact]
    public void Status_GroupErrors_Is_An_Isolated_Snapshot()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        // A=999 超出 [0,255] → 编码抛 DbcSignalValueOutOfRangeException → 记 GroupErrors。
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 999), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        var first = h.Scheduler.Status;
        first.GroupErrors.Should().ContainKey("BMS_Status");

        // 调用方改写快照，不得影响调度器内部状态。
        ((IDictionary<string, string>)first.GroupErrors)["BMS_Status"] = "tampered";
        h.Scheduler.Status.GroupErrors["BMS_Status"].Should().NotBe("tampered");
        h.Sender.Sent.Should().BeEmpty();
    }
}
