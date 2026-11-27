using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.Core;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Bench;

public class BenchCyclicSchedulerBackfillTests
{
    private static readonly byte[] EcuBaseline = { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88 };

    private static void PushBaseline(SchedulerHarness h, Message msg, byte[] data, ChannelId? ch = null)
    {
        var channel = ch ?? h.Channel;
        var isExtended = (msg.Id & 0x80000000u) != 0u;
        var raw = isExtended ? (msg.Id & 0x1FFFFFFFu) : (msg.Id & 0x7FFu);
        h.Hub.SetSubscriptions(new[] { new BenchFrameKey(channel, raw, isExtended) });
        h.Hub.OnFrame(new CanFrame(
            new CanId(raw, isExtended ? FrameFormat.Extended : FrameFormat.Standard),
            data, FrameFlags.None, channel, default));
    }

    [Fact]
    public void Only_Armed_Signal_Overridden_Others_Copied_From_Baseline()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        PushBaseline(h, msg, EcuBaseline);
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 0xAA))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().HaveCount(1);
        h.Sender.Sent[0].Data.ToArray().Should().Equal(
            new byte[] { 0xAA, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88 },
            "只覆盖武装的 A（字节 0）；B/C 必须沿用 ECU 基线，不是 0");
    }

    [Fact]
    public void No_Baseline_And_Not_All_Armed_Is_Refused_With_Group_Error()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().BeEmpty("没有基线且不全武装时必须拒发，不能以 0 为底");
        h.Scheduler.Status.GroupErrors["BMS_Status"].Should().Contain("缺少基线帧");
    }

    [Fact]
    public void No_Baseline_But_All_Armed_Encodes_From_Zero()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().HaveCount(1);
        h.Sender.Sent[0].Data.ToArray().Should().Equal(1, 2, 3, 0, 0, 0, 0, 0);
    }

    [Fact]
    public void Signal_That_Is_Not_Armed_And_Has_No_Card_Still_Uses_Baseline()
    {
        using var h = new SchedulerHarness();
        // 报文里 4 个信号，只有 A/B/C 有定义；这里直接把 D 加进报文，模拟「没有卡的信号」
        var msg = BenchTestDbc.ThreeSignals() with
        {
            Signals = new[]
            {
                BenchTestDbc.Sig("A", 0, 8), BenchTestDbc.Sig("B", 8, 8),
                BenchTestDbc.Sig("C", 16, 8), BenchTestDbc.Sig("D", 24, 8),
            },
        };
        PushBaseline(h, msg, EcuBaseline);
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 0xAA), ("B", 0xBB), ("C", 0xCC))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent[0].Data.ToArray()[3].Should().Be(0x44, "D 没有卡也必须回填，否则会被编码成 0");
    }

    [Fact]
    public void Baseline_On_Other_Channel_Is_Not_Used()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        PushBaseline(h, msg, EcuBaseline, ch: new ChannelId(0x52));
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().BeEmpty();
        h.Scheduler.Status.GroupErrors["BMS_Status"].Should().Contain("缺少基线帧");
    }
}
