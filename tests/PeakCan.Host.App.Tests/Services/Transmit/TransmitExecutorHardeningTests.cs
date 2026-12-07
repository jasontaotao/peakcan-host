using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.HIL.Core.J1939;
using PeakCan.Host.App.Models;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Transmit;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.Core.J1939;

namespace PeakCan.Host.App.Tests.Services.Transmit;

/// <summary>评审 Important 项的回归：通道严格失败、跨操作 TP 仲裁、停止取消、周期计数所有权。</summary>
public sealed class TransmitExecutorHardeningTests
{
    // ---------- 通道严格失败 ----------

    [Fact]
    public void RateLimited_Decorator_Forwards_Channel_Availability_To_Inner()
    {
        var inner = new RecordingSend { ChannelAvailable = true };
        var decorator = new RateLimitedSendService(inner, 0, NullLogger<RateLimitedSendService>.Instance);

        decorator.IsChannelAvailable(new ChannelId(2)).Should().BeTrue(
            "装饰器必须问内层，不能读自己那份从未写入的快照");
    }

    [Fact]
    public async Task Channel_Vanishing_Between_Check_And_Send_Does_Not_Fall_Back()
    {
        // 预检读到「可用」，真正发送时快照里已没有该通道（连接/断开竞争窗口）。
        // 严格路径必须失败，绝不能回落到 ActiveChannel 把帧发到另一条总线。
        var send = new VanishingSend();
        var exec = TestExecutor.Create(send);
        var row = new TransmitRow { Channel = new ChannelId(7) };

        var result = await exec.SendOnceAsync([row], TransmitRunMode.Concurrent, 0, 1);

        result.FailureCount.Should().Be(1);
        send.SawFallbackSend.Should().BeFalse("指定通道缺失时不得走 ActiveChannel 回落分支");
        row.LastError.Should().Contain("通道不可用");
    }

    // ---------- 跨操作 TP 同键 ----------

    [Fact]
    public async Task OneShot_Tp_Row_Conflicts_With_Running_Cyclic_Same_Key()
    {
        var exec = TestExecutor.Create(new RecordingSend());
        var row = TestExecutor.J1939Row(0x0200, sa: 0xF4, da: 0xFF, TpMode.Bam);
        row.PeriodMs = 10;
        exec.StartCyclic(row);

        var once = await exec.SendOnceAsync([row], TransmitRunMode.Concurrent, 0, 1);

        once.FailureCount.Should().Be(1, "周期 BAM 会话进行中，同键一次性发送必须拒绝，否则帧交错");
        row.LastError.Should().Contain("重复");
        await exec.StopAllAndWaitAsync(CancellationToken.None);
    }

    // ---------- 停止取消在途发送 ----------

    [Fact]
    public async Task Stop_Cancels_InFlight_Send_Instead_Of_Waiting_For_Timeout()
    {
        var send = new CancellableBlockingSend();
        var timers = new FakeTimerFactory();
        var exec = TestExecutor.Create(send, timers);
        var row = new TransmitRow { PeriodMs = 10 };
        exec.StartCyclic(row);

        timers.CreatedCyclicTimers[0].Fire();
        await send.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 停止必须把 token 透到在途发送；否则这里要等 2 秒超时。
        var stopping = exec.StopAllAndWaitAsync(CancellationToken.None);
        await stopping.WaitAsync(TimeSpan.FromSeconds(1));
        exec.IsCyclicRunning.Should().BeFalse();
    }

    // ---------- 计数只属于周期 ----------

    [Fact]
    public async Task OneShot_Does_Not_Freeze_Cyclic_Counter()
    {
        var send = new RecordingSend();
        var timers = new FakeTimerFactory();
        var exec = TestExecutor.Create(send, timers);
        var row = new TransmitRow { DataHex = "AA", PeriodMs = 10 };
        exec.StartCyclic(row);
        timers.CreatedCyclicTimers[0].Fire();
        row.SuccessCount.Should().Be(1);

        await exec.SendOnceAsync([row], TransmitRunMode.Concurrent, 0, 1);
        timers.CreatedCyclicTimers[0].Fire();

        row.SuccessCount.Should().Be(2, "一次性发送不得夺走该行的代际，否则周期计数永久冻结");
        await exec.StopAllAndWaitAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Corrupt_Row_Fields_Fail_Without_Locking_IsRunning()
    {
        // 手改/损坏的库文件可能把字符串字段写成 null；发送必须按行失败，
        // 而不是在 SetRunning(true) 之后抛 NRE 把 IsRunning 永久卡在 true。
        var exec = TestExecutor.Create(new RecordingSend());
        var row = new TransmitRow { Kind = TransmitRowKind.J1939, PgnHex = null! };

        var result = await exec.SendOnceAsync([row], TransmitRunMode.Concurrent, 0, 1);

        result.FailureCount.Should().Be(1);
        exec.IsRunning.Should().BeFalse();
    }

    [Fact]
    public async Task Tp_Layer_Exception_Fails_The_Row_Instead_Of_Escaping()
    {
        // 周期 tick 是 async void：TP 层抛出的意外异常若漏出去会打穿进程。
        // 必须按行失败上报，和普通发送失败同一条通道。
        var exec = new TransmitExecutor(
            new RecordingSend(),
            new DbcEncodeService(),
            new DbcService(NullLogger<DbcService>.Instance),
            new J1939TpLayer(
                (_, _) => throw new InvalidOperationException("tp boom"),
                new J1939TpOptions(), null, TimeProvider.System),
            new FakeTimerFactory(),
            NullLogger<TransmitExecutor>.Instance);
        var row = TestExecutor.J1939Row(0x0200, sa: 0xF4, da: 0xFF, TpMode.Bam);

        var result = await exec.SendOnceAsync([row], TransmitRunMode.Concurrent, 0, 1);

        result.FailureCount.Should().Be(1);
        row.LastError.Should().Contain("TP 发送失败");
    }

    [Fact]
    public async Task OneShot_Does_Not_Change_Row_Cycle_Counters()
    {
        var send = new RecordingSend();
        var exec = TestExecutor.Create(send);
        var row = new TransmitRow { DataHex = "AA" };

        var result = await exec.SendOnceAsync([row], TransmitRunMode.Concurrent, 0, 1);

        result.SentCount.Should().Be(1);
        row.SuccessCount.Should().Be(0, "spec §5.6：一次性结果只进完成摘要，不写行周期计数");
        row.FailureCount.Should().Be(0);
    }
}

/// <summary>预检说通道可用、发送时快照已空：用于证明严格发送不回落到 ActiveChannel。</summary>
internal sealed class VanishingSend : SendService
{
    public VanishingSend() : base(NullLogger<SendService>.Instance) { }

    public bool SawFallbackSend { get; private set; }

    public override bool IsChannelAvailable(ChannelId channelId) => true;

    public override ValueTask<Result<Unit>> SendAsync(CanFrame frame, CancellationToken ct = default)
    {
        SawFallbackSend = true;
        return ValueTask.FromResult(Result<Unit>.Ok(default));
    }

    public override ValueTask<Result<Unit>> SendAsync(CanFrame frame, ChannelId id, CancellationToken ct = default)
    {
        SawFallbackSend = true;
        return ValueTask.FromResult(Result<Unit>.Ok(default));
    }
}

/// <summary>发送挂起直到 token 取消：证明停止会把 token 透传到在途发送。</summary>
internal sealed class CancellableBlockingSend : SendService
{
    public CancellableBlockingSend() : base(NullLogger<SendService>.Instance) { }

    public TaskCompletionSource<bool> Started { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override ValueTask<Result<Unit>> SendAsync(CanFrame frame, CancellationToken ct = default)
        => SendCore(ct);

    public override ValueTask<Result<Unit>> SendAsync(CanFrame frame, ChannelId id, CancellationToken ct = default)
        => SendCore(ct);

    public override ValueTask<Result<Unit>> SendAsyncStrict(CanFrame frame, ChannelId id, CancellationToken ct = default)
        => SendCore(ct);

    private async ValueTask<Result<Unit>> SendCore(CancellationToken ct)
    {
        Started.TrySetResult(true);
        await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        return Result<Unit>.Ok(default);
    }
}
