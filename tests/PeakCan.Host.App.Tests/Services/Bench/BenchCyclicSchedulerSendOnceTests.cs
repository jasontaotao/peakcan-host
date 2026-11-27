using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Bench;

public class BenchCyclicSchedulerSendOnceTests
{
    [Fact]
    public async Task SendOnce_Sends_One_Tick_And_Reports_Success()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();

        var result = await h.Scheduler.SendOnceAsync(
            () => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))));

        result.IsSuccess.Should().BeTrue();
        result.GroupErrors.Should().BeEmpty();
        h.Sender.Sent.Should().HaveCount(1);
    }

    [Fact]
    public async Task SendOnce_While_Running_Returns_Failure_Without_Sending()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));

        var result = await h.Scheduler.SendOnceAsync(
            () => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))));

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().Be("周期发送中");
        h.Sender.Sent.Should().BeEmpty("避免叠加帧");
    }

    [Fact]
    public async Task SendOnce_With_Channel_Mismatch_Returns_Failure()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        var planForOtherChannel = new BenchSendPlan(
            new ChannelId(0x52), new[] { h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3)) });

        var result = await h.Scheduler.SendOnceAsync(() => planForOtherChannel);

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().Contain("通道");
        h.Sender.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task SendOnce_Uses_Same_Backfill_Refusal()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();

        var result = await h.Scheduler.SendOnceAsync(() => h.Plan(h.Target(msg, null, ("A", 1))));

        result.IsSuccess.Should().BeFalse();
        result.GroupErrors["BMS_Status"].Should().Contain("缺少基线帧");
        h.Sender.Sent.Should().BeEmpty();
    }

    /// <summary>
    /// 单次发送必须与周期拍产生逐字节相同的帧：两者共用同一套
    /// 「回填基线 → 覆盖武装位 → 保留其余基线位」的构建路径。
    /// 这里只武装 A，B/C 与 3..7 字节都没有武装信号覆盖，靠基线回填。
    /// </summary>
    [Fact]
    public async Task SendOnce_Produces_Same_Bytes_As_Cyclic_Tick_With_Partial_Baseline()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        var baseline = new byte[] { 0x11, 0x22, 0x33, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE };
        h.PushBaseline(msg, baseline);
        var plan = h.Plan(h.Target(msg, null, ("A", 1)));

        h.Scheduler.Start(() => plan, TimeSpan.FromMilliseconds(100));
        h.Tick();
        h.Scheduler.Stop(BenchStopReason.Manual);
        var cyclicBytes = h.Sender.Sent[0].Data.ToArray();

        var result = await h.Scheduler.SendOnceAsync(() => plan);

        result.IsSuccess.Should().BeTrue();
        h.Sender.Sent.Should().HaveCount(2);
        var onceBytes = h.Sender.Sent[1].Data.ToArray();
        onceBytes.Should().Equal(cyclicBytes, "单次发送必须与周期拍逐字节一致");
        onceBytes[0].Should().Be(0x01, "武装信号 A 覆盖第 0 字节");
        onceBytes.Skip(3).Should().Equal(baseline.Skip(3),
            "没有任何武装信号覆盖的字节必须沿用基线，不能被编码清零");
    }
}
