using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Services.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Bench;

/// <summary>
/// mux 分支切换语义（spec §7.6）：
/// 同分支未武装信号沿用基线；切到「有未武装信号」的新分支拒绝发送；
/// 新分支全武装可直接发；无论卡上 muxor 是什么，组级分支值永远赢；
/// 非 muxed 信号在所有分支有效，照常回填。
/// </summary>
public class BenchCyclicSchedulerMuxTests
{
    /// <summary>Mux=0，A0=0x1234 (LE: 0x34,0x12)，其余 0。</summary>
    private static readonly byte[] Mux0Baseline = { 0x00, 0x34, 0x12, 0, 0, 0, 0, 0 };

    [Fact]
    public void Same_Branch_Uses_Baseline_For_Unarmed_Sub_Signal()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.Muxed();
        h.PushBaseline(msg, Mux0Baseline);
        h.Scheduler.Start(() => h.Plan(h.Target(msg, branch: 0, ("Mux", 0))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().HaveCount(1);
        h.Sender.Sent[0].Data.ToArray().Skip(1).Take(2).Should().Equal(new byte[] { 0x34, 0x12 },
            "A0 未武装 → 沿用基线，不能编码成 0");
    }

    [Fact]
    public void Switching_To_Branch_With_Unarmed_Signals_Is_Refused()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.Muxed();
        h.PushBaseline(msg, Mux0Baseline);   // 基线是 m0
        h.Scheduler.Start(() => h.Plan(h.Target(msg, branch: 1, ("Mux", 1))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().BeEmpty("基线是 m0，A1 没有可回填的值");
        h.Scheduler.Status.GroupErrors["BMS_CellVolt"].Should().Contain("请武装该分支全部信号");
    }

    [Fact]
    public void Branch_With_All_Signals_Armed_Encodes_From_Zero_Without_Baseline()
    {
        // 不推基线：新分支信号已全部武装，按设计无需读取基线即可从零编码。
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.Muxed();
        h.Scheduler.Start(() => h.Plan(h.Target(msg, branch: 1, ("Mux", 1), ("A1", 0x5678))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().HaveCount(1, "新分支全武装时无需基线帧");
        h.Sender.Sent[0].Data.ToArray()[0].Should().Be(1, "muxor 必须是组级分支值");
        h.Sender.Sent[0].Data.ToArray().Skip(1).Take(2).Should().Equal(0x78, 0x56);
    }

    [Fact]
    public void Branch_Value_Wins_Over_Stale_Muxor_Card()
    {
        // 卡上残留旧 muxor 值（0），组级分支选择却是 1：
        // 武装卡值绝不能改分组级分支，帧里的 muxor 必须是 1。
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.Muxed();
        h.Scheduler.Start(() => h.Plan(h.Target(msg, branch: 1, ("Mux", 0), ("A1", 0x5678))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().HaveCount(1);
        h.Sender.Sent[0].Data.ToArray()[0].Should().Be(1,
            "武装卡上的旧 muxor 值不得覆盖组级分支选择");
        h.Sender.Sent[0].Data.ToArray().Skip(1).Take(2).Should().Equal(0x78, 0x56);
    }

    [Fact]
    public void Fully_Armed_Current_Branch_With_No_Baseline_Sends_From_Zero()
    {
        // spec line 220：报文所有非 muxor 信号都在 armed 中 → 可以从零编码，不需要基线。
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.Muxed();
        h.Scheduler.Start(() => h.Plan(h.Target(msg, branch: 0, ("Mux", 0), ("A0", 0x1234))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().HaveCount(1, "当前分支全武装时无需基线帧");
        var data = h.Sender.Sent[0].Data.ToArray();
        data[0].Should().Be(0);
        data.Skip(1).Take(2).Should().Equal(0x34, 0x12);
    }

    [Fact]
    public void Non_Muxed_Signal_Is_Backfilled_When_Switching_Branch()
    {
        // spec §7.6：非 muxed 信号在所有分支有效，照常回填。
        // 基线是 m0（Mux=0，Status=0xAB，A0=0x1234），新分支是 m1 且 m1 没有专属信号；
        // 只武装 muxor → 不能因为「基线分支 != 目标分支」就整体拒发，
        // Status 必须逐字节沿用 m0 基线。
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.MuxedWithAlwaysPresent();
        h.PushBaseline(msg, new byte[] { 0x00, 0xAB, 0x34, 0x12, 0, 0, 0, 0 });
        h.Scheduler.Start(() => h.Plan(h.Target(msg, branch: 1, ("Mux", 1))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().HaveCount(1, "新分支没有未武装的 muxed 信号，非 muxed 信号可回填");
        var data = h.Sender.Sent[0].Data.ToArray();
        data[0].Should().Be(1);
        data[1].Should().Be(0xAB, "非 muxed 的 Status 必须逐字节沿用 m0 基线");
    }
}
