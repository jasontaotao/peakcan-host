using FluentAssertions;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Services.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Bench;

/// <summary>最终修复轮：拍重入闸门、运行中改周期、空计划单次发送、卡片级错误归属。</summary>
public class BenchCyclicSchedulerFinalFixTests
{
    [Fact]
    public void Overlapping_Tick_Is_Dropped_Not_Queued()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        var reentered = false;
        // 编码回调里再触发一拍 = System.Threading.Timer 极小周期下的重叠回调。
        h.Encoder.Impl = (m, v) =>
        {
            if (!reentered)
            {
                reentered = true;
                h.Tick();
            }
            return new byte[8];
        };
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(1));

        h.Tick();

        h.Sender.Sent.Should().ContainSingle("重叠拍必须被丢弃，不能在同一帧上叠发送");
        h.Scheduler.Status.SuccessCount.Should().Be(1);
    }

    [Fact]
    public void Stop_During_In_Flight_Tick_Still_Stops_And_Sends_Nothing()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        h.Scheduler.Start(
            () =>
            {
                h.Scheduler.Stop(BenchStopReason.Manual);
                return h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3)));
            },
            TimeSpan.FromMilliseconds(100));

        // 拍内停表不得因在飞闸门死锁；停表后本拍也不得继续发帧。
        h.Tick();

        h.Sender.Sent.Should().BeEmpty();
        h.Scheduler.Status.IsRunning.Should().BeFalse();
        h.Scheduler.Status.StopReason.Should().Be(BenchStopReason.Manual);
    }

    [Fact]
    public void ChangePeriod_ReArms_Timer_Without_Second_Start()
    {
        using var h = new SchedulerHarness();
        h.Scheduler.Start(() => null, TimeSpan.FromMilliseconds(100));
        var timer = h.Timers.CreatedCyclicTimers.Single();

        h.Scheduler.ChangePeriod(TimeSpan.FromMilliseconds(250));

        h.Timers.CreatedCyclicTimers.Should().ContainSingle("改周期不得重建 timer");
        timer.ChangeCount.Should().Be(1);
        timer.Period.Should().Be(TimeSpan.FromMilliseconds(250));
        timer.LastChangeDueTime.Should().Be(TimeSpan.FromMilliseconds(250));
        h.Scheduler.Status.IsRunning.Should().BeTrue();
    }

    [Fact]
    public void ChangePeriod_While_Stopped_Is_A_NoOp()
    {
        using var h = new SchedulerHarness();
        h.Scheduler.Start(() => null, TimeSpan.FromMilliseconds(100));
        var timer = h.Timers.CreatedCyclicTimers.Single();
        h.Scheduler.Stop(BenchStopReason.Manual);

        h.Scheduler.ChangePeriod(TimeSpan.FromMilliseconds(500));

        timer.ChangeCount.Should().Be(0, "停止态改周期必须 no-op，不能重新武装已释放的 timer");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(60001)]
    public void ChangePeriod_Rejects_Out_Of_Range(int ms)
    {
        using var h = new SchedulerHarness();
        h.Scheduler.Start(() => null, TimeSpan.FromMilliseconds(100));

        var act = () => h.Scheduler.ChangePeriod(TimeSpan.FromMilliseconds(ms));

        act.Should().Throw<ArgumentOutOfRangeException>();
        h.Timers.CreatedCyclicTimers.Single().ChangeCount.Should().Be(0);
    }

    [Fact]
    public async Task SendOnce_On_Plan_With_Zero_Targets_Reports_No_Sendable_Messages()
    {
        using var h = new SchedulerHarness();

        var result = await h.Scheduler.SendOnceAsync(() => h.Plan());

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().Be("没有可发送的报文");
        result.GroupErrors.Should().BeEmpty();
    }

    [Fact]
    public void Encode_Error_With_SignalName_Is_Attributed_To_The_Card_And_Group()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        h.Encoder.Impl = (m, v) => throw new DbcSignalValueOutOfRangeException(m.Name, "A", 999, 0, 255);
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        var status = h.Scheduler.Status;
        status.GroupErrors.Should().ContainKey("BMS_Status", "组头仍保留整条原因");
        status.SignalErrors.Should().ContainKey(new BenchSignalKey("BMS_Status", "A"))
            .WhoseValue.Should().Contain("outside");
    }

    [Fact]
    public void Clearing_A_Group_Error_Clears_Its_Card_Errors_Too()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        h.Encoder.Impl = (m, v) => throw new DbcSignalValueOutOfRangeException(m.Name, "A", 999, 0, 255);
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));
        h.Tick();
        h.Scheduler.Status.SignalErrors.Should().NotBeEmpty("前提：卡片错误已写入");

        h.Scheduler.ClearGroupError("BMS_Status");

        h.Scheduler.Status.GroupErrors.Should().BeEmpty();
        h.Scheduler.Status.SignalErrors.Should().BeEmpty();
    }
}
