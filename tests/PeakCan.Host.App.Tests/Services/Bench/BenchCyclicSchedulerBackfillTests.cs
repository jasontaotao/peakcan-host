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

    [Fact]
    public void Le_Partial_Byte_Armed_Signal_Keeps_Baseline_High_Nibble()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals() with
        {
            Signals = new[] { BenchTestDbc.Sig("A", 0, 4), BenchTestDbc.Sig("B", 8, 8) },
        };
        PushBaseline(h, msg, new byte[] { 0xA5, 0x22, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 });
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 3))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        var data = h.Sender.Sent[0].Data.ToArray();
        data[0].Should().Be(0xA3, "A 只占低 4 位，高 4 位必须沿用基线的 0x5");
        data[1].Should().Be(0x22, "未武装的 B 必须原样沿用基线");
    }

    [Fact]
    public void Be_Partial_Byte_Armed_Signal_Keeps_Baseline_High_Nibble()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals() with
        {
            Signals = new[]
            {
                BenchTestDbc.Sig("A", 4, 4) with { Order = ByteOrder.BigEndian },
                BenchTestDbc.Sig("B", 16, 8),
            },
        };
        PushBaseline(h, msg, new byte[] { 0x5F, 0x99, 0x22, 0x00, 0x00, 0x00, 0x00, 0x00 });
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 0xA))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        var data = h.Sender.Sent[0].Data.ToArray();
        data[0].Should().Be(0x5A, "BE 的 A 占字节 0 低 4 位，高 4 位沿用基线 0x5");
        data[1].Should().Be(0x99, "字节 1 无信号，必须逐位沿用基线");
        data[2].Should().Be(0x22, "未武装的 B 必须原样沿用基线");
    }

    [Fact]
    public void Be_Full_Byte_Span_Armed_Signal_Does_Not_Overmark_Neighbours()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals() with
        {
            Signals = new[]
            {
                BenchTestDbc.Sig("A", 0, 16, min: 0, max: 65535) with { Order = ByteOrder.BigEndian },
                BenchTestDbc.Sig("B", 24, 8),
            },
        };
        PushBaseline(h, msg, new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0x00, 0x00, 0x00, 0x00 });
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 0x1234))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        var data = h.Sender.Sent[0].Data.ToArray();
        data[0].Should().Be(0x12);
        data[1].Should().Be(0x34);
        data[2].Should().Be(0xCC, "字节 2 没有任何信号，必须沿用基线，不能被越界覆盖");
        data[3].Should().Be(0xDD, "未武装的 B 必须原样沿用基线");
    }

    [Fact]
    public void Backfilled_Signal_Is_Copied_From_Baseline_Not_Re_Encoded()
    {
        using var h = new SchedulerHarness();
        // 64 位有符号信号走 Decode → Encode 不保证位级恒等：
        // Encode 的掩码 (1UL << 64) - 1 在 C# 里是 0，会把回填值编码成全 0。
        // 未武装信号必须逐位复制基线，不能信任 Encode 的结果。
        var msg = BenchTestDbc.ThreeSignals() with
        {
            Dlc = 16,
            Signals = new[]
            {
                BenchTestDbc.Sig("S64", 0, 64, min: long.MinValue, max: long.MaxValue)
                    with { ValueType = PeakCan.HIL.Core.Dbc.ValueType.Signed },
                BenchTestDbc.Sig("A", 64, 8),
            },
        };
        var baseline = new byte[16];
        baseline[7] = 0x01; // S64 = 1
        baseline[8] = 0xEE; // 武装卡覆盖前的旧值
        PushBaseline(h, msg, baseline);
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 0x55))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        var data = h.Sender.Sent[0].Data.ToArray();
        data[7].Should().Be(0x01, "未武装的 S64 必须原样复制基线，而不是走有损的 Encode 往返");
        data[8].Should().Be(0x55, "武装的 A 必须覆盖基线");
    }
}
