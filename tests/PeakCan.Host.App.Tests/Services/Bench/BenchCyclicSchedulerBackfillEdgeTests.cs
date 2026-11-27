using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.Core;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Bench;

/// <summary>
/// 基线回填的拒绝边界：截断帧、越界值、muxor 不可解。
/// 三条都钉「拒绝发送并给出具体原因」，不是静默补零 / 夹取 / 猜分支。
/// </summary>
public class BenchCyclicSchedulerBackfillEdgeTests
{
    private static void PushBaseline(SchedulerHarness h, Message msg, byte[] data)
    {
        var isExtended = (msg.Id & 0x80000000u) != 0u;
        var raw = isExtended ? (msg.Id & 0x1FFFFFFFu) : (msg.Id & 0x7FFu);
        h.Hub.SetSubscriptions(new[] { new BenchFrameKey(h.Channel, raw, isExtended) });
        h.Hub.OnFrame(new CanFrame(
            new CanId(raw, isExtended ? FrameFormat.Extended : FrameFormat.Standard),
            data, FrameFlags.None, h.Channel, default));
    }

    [Fact]
    public void Short_Baseline_Frame_Is_Rejected_Not_Zero_Filled()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();          // C 在 bit16..23 → 需要 3 字节
        PushBaseline(h, msg, new byte[] { 0x11, 0x22 }); // 只有 2 字节
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().BeEmpty("把缺失字节补 0 后照发等于擅自改 ECU 状态");
        h.Scheduler.Status.GroupErrors["BMS_Status"].Should().Contain("基线帧过短");
    }

    [Fact]
    public void Baseline_Value_Outside_Dbc_Range_Is_Rejected_Not_Clamped()
    {
        using var h = new SchedulerHarness();
        // B 的范围收窄到 0..0（模拟 [0|0]），基线里 B=0x22 → 越界
        var msg = BenchTestDbc.ThreeSignals() with
        {
            Signals = new[]
            {
                BenchTestDbc.Sig("A", 0, 8),
                BenchTestDbc.Sig("B", 8, 8, min: 0, max: 0),
                BenchTestDbc.Sig("C", 16, 8),
            },
        };
        PushBaseline(h, msg, new byte[] { 0x11, 0x22, 0x33, 0, 0, 0, 0, 0 });
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1), ("C", 3))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().BeEmpty("夹取会改变 ECU 当前状态，且用户无法从 UI 预见");
        h.Scheduler.Status.GroupErrors["BMS_Status"].Should().Contain("超出 DBC 范围");
    }

    [Fact]
    public void Muxor_Bits_Beyond_Payload_Is_Reported_Explicitly()
    {
        using var h = new SchedulerHarness();
        // 报文必须真的需要读基线（这里有未武装的常驻信号 Status），
        // 否则「当前分支全部武装」会按设计直接从零编码、根本不看基线。
        // 基线只有 1 字节：Status(bit0..7) 可解，但 muxor 在 bit8..11 超出载荷，
        // 既无法确认基线分支也不能猜，必须显式拒绝。
        var msg = BenchTestDbc.Muxed() with
        {
            Signals = new[]
            {
                BenchTestDbc.Sig("Status", 0, 8),
                BenchTestDbc.Sig("Mux", 8, 4, min: 0, max: 15, isMuxor: true),
                BenchTestDbc.Sig("A0", 16, 16, min: 0, max: 65535, isMuxed: true, muxValue: 0),
            },
            MultiplexorSignalIndex = 1,
        };
        PushBaseline(h, msg, new byte[] { 0x11 });
        h.Scheduler.Start(() => h.Plan(h.Target(msg, branch: 0, ("A0", 5))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().BeEmpty();
        h.Scheduler.Status.GroupErrors["BMS_CellVolt"].Should().Contain("muxor 无法从基线帧解码");
    }
}
