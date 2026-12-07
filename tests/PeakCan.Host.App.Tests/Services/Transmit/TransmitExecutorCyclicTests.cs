using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.J1939;
using PeakCan.Host.App.Models;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Transmit;
using PeakCan.Host.App.Tests.Services;

namespace PeakCan.Host.App.Tests.Services.Transmit;

public sealed class TransmitExecutorCyclicTests
{
    [Fact]
    public async Task Each_Row_Runs_On_Its_Own_Timer()
    {
        var send = new RecordingSend();
        var timers = new FakeTimerFactory();
        var exec = TestExecutor.Create(send, timers);
        var a = new TransmitRow { DataHex = "AA", PeriodMs = 10 };
        var b = new TransmitRow { DataHex = "BB", PeriodMs = 20 };

        exec.StartCyclic([a, b]);
        timers.CreatedCyclicTimers.Should().HaveCount(2);
        timers.CreatedCyclicTimers[0].Fire();
        timers.CreatedCyclicTimers[1].Fire();

        send.Sent.Should().HaveCount(2);
        await exec.StopAllAndWaitAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Start_Cyclic_For_Selected_Row_Only_Starts_That_Row()
    {
        var send = new RecordingSend();
        var timers = new FakeTimerFactory();
        var exec = TestExecutor.Create(send, timers);
        var a = new TransmitRow { PeriodMs = 10 };
        var b = new TransmitRow { PeriodMs = 10 };

        exec.StartCyclic(a);

        timers.CreatedCyclicTimers.Should().ContainSingle();
        await exec.StopCyclicAsync(a, CancellationToken.None);
        timers.CreatedCyclicTimers[0].Fire(); // Dispose 后 Fire 是 no-op
        send.Sent.Should().BeEmpty();
        _ = b;
    }

    [Fact]
    public async Task Cyclic_Tick_Reads_Latest_Data()
    {
        var send = new RecordingSend();
        var timers = new FakeTimerFactory();
        var exec = TestExecutor.Create(send, timers);
        var row = new TransmitRow { DataHex = "AA", PeriodMs = 10 };
        exec.StartCyclic(row);

        row.DataHex = "BB";
        timers.CreatedCyclicTimers[0].Fire();

        send.Sent.Single().Frame.Data.ToArray().Should().Equal(0xBB);
        await exec.StopAllAndWaitAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Pdu2_Single_Row_Fails_Under_Cyclic_Run()
    {
        var timers = new FakeTimerFactory();
        var exec = TestExecutor.Create(new RecordingSend(), timers);
        var row = TestExecutor.J1939Row(0xFEF0, 0xF4, 0xFF, TpMode.Single);
        row.DestinationAddressHex = ""; // PDU2 不带 DA
        row.PayloadHex = "0011223344556677"; // 单帧 8 字节
        row.PeriodMs = 10;
        exec.StartCyclic(row);

        timers.CreatedCyclicTimers[0].Fire();

        row.LastError.Should().Contain("周期", "spec §4.2：单帧 + PDU2 不允许周期发送");
        await exec.StopAllAndWaitAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Stale_Generation_Result_Is_Ignored()
    {
        var exec = TestExecutor.Create(new RecordingSend(), new FakeTimerFactory());
        var row = new TransmitRow { PeriodMs = 10 };
        exec.StartCyclic(row);
        await exec.StopAllAndWaitAsync(CancellationToken.None);

        // 停后手动按旧代际上报，不应增加计数
        var before = row.SuccessCount;
        exec.Report(row, true, null, generation: 0); // 0 永远不是有效代际
        row.SuccessCount.Should().Be(before);
    }

    [Fact]
    public async Task Stop_Waits_For_InFlight_Work()
    {
        var gate = new TaskCompletionSource<bool>();
        var send = new BlockingSend(gate.Task);
        var timers = new FakeTimerFactory();
        var exec = TestExecutor.Create(send, timers);
        var row = new TransmitRow { PeriodMs = 10 };
        exec.StartCyclic(row);
        timers.CreatedCyclicTimers[0].Fire();

        var stopping = exec.StopAllAndWaitAsync(CancellationToken.None);
        stopping.IsCompleted.Should().BeFalse();
        gate.SetResult(true);
        await stopping;
        exec.IsCyclicRunning.Should().BeFalse();
    }

    [Fact]
    public async Task Tp_Row_Can_Repeat_Across_Iterations()
    {
        // TP 同键只约束「同时进行」的会话：同一行重复迭代不能在第 2 轮被判重复。
        var exec = TestExecutor.Create(new RecordingSend());
        var row = TestExecutor.J1939Row(0x0200, sa: 0xF4, da: 0xFF, TpMode.Bam);

        var result = await exec.SendOnceAsync([row], TransmitRunMode.Sequential, 0, 2);

        result.SentCount.Should().Be(2);
        result.FailureCount.Should().Be(0);
    }

    [Fact]
    public async Task Cyclic_Duplicate_Tp_Keys_Are_Rejected_At_Start()
    {
        var timers = new FakeTimerFactory();
        var exec = TestExecutor.Create(new RecordingSend(), timers);
        var a = TestExecutor.J1939Row(0x0200, sa: 0xF4, da: 0xFF, TpMode.Bam);
        var b = TestExecutor.J1939Row(0x0200, sa: 0xF4, da: 0xFF, TpMode.Bam);
        a.PeriodMs = b.PeriodMs = 10;

        exec.StartCyclic([a, b]);

        timers.CreatedCyclicTimers.Should().ContainSingle();
        (a.LastError ?? b.LastError).Should().Contain("重复");
        await exec.StopAllAndWaitAsync(CancellationToken.None);
    }
}

/// <summary>发送被门闩挂住的 SendService：用于验证停止等待在途工作。</summary>
internal sealed class BlockingSend : SendService
{
    private readonly Task _gate;

    public BlockingSend(Task gate) : base(NullLogger<SendService>.Instance) => _gate = gate;

    public override bool IsChannelAvailable(ChannelId channelId) => true;

    public override async ValueTask<Result<Unit>> SendAsync(CanFrame frame, CancellationToken ct = default)
    {
        await _gate.ConfigureAwait(false);
        return Result<Unit>.Ok(default);
    }
}
