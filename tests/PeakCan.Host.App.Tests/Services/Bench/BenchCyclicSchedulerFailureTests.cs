using FluentAssertions;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Services.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Bench;

public class BenchCyclicSchedulerFailureTests
{
    [Fact]
    public void Encode_Failure_Sets_Group_Error_But_Keeps_Running_And_Does_Not_Count()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        h.Encoder.Impl = (m, v) => throw new DbcSignalValueOutOfRangeException("BMS_Status", "A", 999, 0, 255);
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Scheduler.Status.IsRunning.Should().BeTrue("编码失败只标红，不停表");
        h.Scheduler.Status.GroupErrors["BMS_Status"].Should().Contain("outside");
        h.Scheduler.Status.FailureCount.Should().Be(0, "编码失败不计入发送失败计数");
    }

    [Fact]
    public void One_Group_Failing_Does_Not_Block_Other_Groups()
    {
        using var h = new SchedulerHarness();
        var bad = BenchTestDbc.ThreeSignals();
        var good = BenchTestDbc.ThreeSignals() with { Id = 0x3A3u, Name = "BMS_Other" };
        h.Encoder.Impl = (m, v) => m.Name == "BMS_Status"
            ? throw new DbcSignalValueOutOfRangeException(m.Name, "A", 999, 0, 255)
            : new byte[8];
        h.Scheduler.Start(() => h.Plan(
                h.Target(bad, null, ("A", 1), ("B", 2), ("C", 3)),
                h.Target(good, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Scheduler.Status.GroupErrors.Should().ContainKey("BMS_Status");
        h.Sender.Sent.Should().ContainSingle().Which.Id.Raw.Should().Be(0x3A3u);
    }

    [Fact]
    public void Three_Consecutive_Send_Failure_Ticks_Stop_The_Scheduler()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        h.Sender.FailNext = -1;
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));

        h.Tick(); h.Tick();
        h.Scheduler.Status.IsRunning.Should().BeTrue("未满 3 拍");

        h.Tick();

        h.Scheduler.Status.IsRunning.Should().BeFalse();
        h.Scheduler.Status.StopReason.Should().Be(BenchStopReason.SendFailures);
    }

    [Fact]
    public void Success_Tick_Resets_Consecutive_Failure_Count()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));

        h.Sender.FailNext = 1; h.Tick();
        h.Sender.FailNext = 1; h.Tick();
        h.Tick();               // 成功
        h.Sender.FailNext = 1; h.Tick();
        h.Sender.FailNext = 1; h.Tick();

        h.Scheduler.Status.IsRunning.Should().BeTrue();
        h.Scheduler.Status.FailureCount.Should().Be(4);
    }

    [Fact]
    public void Ticks_With_No_Actual_Send_Do_Not_Change_Consecutive_Count()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        var armed = true;
        h.Sender.FailNext = -1;
        h.Scheduler.Start(
            () => armed
                // 全武装：每拍都实际发送且失败
                ? h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3)))
                // 只武装 A：B/C 需要回填却没有基线 → 整组跳过，本拍无实际发送
                : h.Plan(h.Target(msg, null, ("A", 1))),
            TimeSpan.FromMilliseconds(100));

        h.Tick(); h.Tick();                       // 连续 2 拍失败
        h.Scheduler.Status.IsRunning.Should().BeTrue();

        armed = false;
        h.Tick(); h.Tick(); h.Tick(); h.Tick();   // 4 拍全组跳过
        h.Scheduler.Status.IsRunning.Should().BeTrue("跳过拍既不清零也不推进失败连拍");
        h.Scheduler.Status.FailureCount.Should().Be(2, "跳过拍不产生发送，也就不计失败");

        armed = true;
        h.Tick();                                 // 第 3 个真实失败拍

        h.Scheduler.Status.IsRunning.Should().BeFalse("跳过拍不算中断连拍");
        h.Scheduler.Status.StopReason.Should().Be(BenchStopReason.SendFailures);
    }

    [Fact]
    public void One_Failing_Send_In_A_Mixed_Tick_Advances_The_Failure_Streak()
    {
        using var h = new SchedulerHarness();
        var bad = BenchTestDbc.ThreeSignals();                          // 0x3A1
        var good = BenchTestDbc.ThreeSignals() with { Id = 0x3A3u, Name = "BMS_Other" };
        h.Scheduler.Start(() => h.Plan(
                h.Target(bad, null, ("A", 1), ("B", 2), ("C", 3)),
                h.Target(good, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));

        // 每拍第一次 SendAsync（bad）失败，第二次（good）成功。
        h.Sender.FailNext = 1; h.Tick();
        h.Scheduler.Status.IsRunning.Should().BeTrue();
        h.Scheduler.Status.SuccessCount.Should().Be(1);
        h.Scheduler.Status.FailureCount.Should().Be(1);

        h.Sender.FailNext = 1; h.Tick();
        h.Sender.FailNext = 1; h.Tick();

        h.Scheduler.Status.IsRunning.Should().BeFalse("本拍只要有任一发送失败就计入失败连拍（spec §7.5）");
        h.Scheduler.Status.StopReason.Should().Be(BenchStopReason.SendFailures);
        h.Sender.Sent.Should().HaveCount(6, "失败帧也会记账；成功帧不应被同拍的失败吞掉");
    }

    /// <summary>
    /// Stop→Start 之后，旧代号的 tick 已经走到异常分支时，不得把错误写进
    /// 新一轮的组错误表（否则重启后界面立即显示上一轮的红字）。
    /// </summary>
    [Fact]
    public void Stale_Tick_Across_Stop_Start_Does_Not_Stamp_Group_Error()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        var restarted = false;
        h.Encoder.Impl = (m, v) =>
        {
            // 编码回调在 _gate 之外运行，可以在这里模拟用户「停止 → 重新启动」。
            if (!restarted)
            {
                restarted = true;
                h.Scheduler.Stop(BenchStopReason.Manual);
                h.Scheduler.Start(
                    () => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))),
                    TimeSpan.FromMilliseconds(100));
            }
            throw new DbcSignalValueOutOfRangeException(m.Name, "A", 999, 0, 255);
        };
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Scheduler.Status.GroupErrors.Should().BeEmpty("陈旧拍的错误不得写进新一轮");
        h.Scheduler.Status.IsRunning.Should().BeTrue();
        h.Scheduler.Status.SuccessCount.Should().Be(0);
        h.Scheduler.Status.FailureCount.Should().Be(0);
    }

    [Fact]
    public void Group_Error_Is_Sticky_Across_Successful_Ticks_Until_Cleared()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        h.Encoder.Impl = (m, v) => throw new DbcSignalValueOutOfRangeException(m.Name, "A", 999, 0, 255);
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));
        h.Tick();
        h.Scheduler.Status.GroupErrors.Should().ContainKey("BMS_Status");

        h.Encoder.Impl = null;
        h.Tick();

        h.Scheduler.Status.GroupErrors.Should().ContainKey("BMS_Status",
            "偶发错误不能被下一拍成功静默抹掉");

        h.Scheduler.ClearGroupError("BMS_Status");

        h.Scheduler.Status.GroupErrors.Should().NotContainKey("BMS_Status");
    }
}
