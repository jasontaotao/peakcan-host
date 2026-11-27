using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using Xunit;
using ValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.Services;

/// <summary>
/// v1.5.1 PATCH Item 2 (Periodic DBC send): verifies
/// <see cref="CyclicDbcSendService"/> start/stop lifecycle and per-tick
/// re-encoding of <see cref="Message"/> + signal values via
/// <see cref="DbcEncodeService"/> + dispatch through
/// <see cref="SendService"/>. Mirrors <c>CyclicSendServiceTests.cs</c> but
/// exercises the DBC encode path independently of the cyclic raw-frame
/// service (per Decision 7).
/// </summary>
public class CyclicDbcSendServiceTests
{
    /// <summary>
    /// Hand-rolled <see cref="SendService"/> subclass that captures every
    /// <see cref="SendAsync"/> invocation. Same pattern as
    /// <c>CountingSendService</c> in <c>CyclicSendServiceRaceTests.cs</c> +
    /// <c>FakeSendService</c> in <c>DbcSendViewModelTests.cs</c>.
    /// </summary>
    private sealed class CountingDbcSendService : SendService
    {
        public CountingDbcSendService() : base(NullLogger<SendService>.Instance) { }
        public List<CanFrame> Sent { get; } = new();
        public int CallCount => Sent.Count;

        public override ValueTask<Result<Unit>> SendAsync(CanFrame frame, CancellationToken ct = default)
        {
            Sent.Add(frame);
            return ValueTask.FromResult(Result<Unit>.Ok(default));
        }
    }

    /// <summary>
    /// 固定载荷编码器桩：不管报文的 DLC 是多少都返回同一份 payload，
    /// 用来把「报文声明 DLC 65」喂给真正的 <see cref="DbcFrameFactory"/>。
    /// </summary>
    private sealed class FixedPayloadEncoder : DbcEncodeService
    {
        private readonly byte[] _payload;

        public FixedPayloadEncoder(byte[] payload) => _payload = payload;

        public override byte[] Encode(Message message, IReadOnlyDictionary<string, double> signalValues)
            => _payload;
    }

    /// <summary>
    /// 捕获 <c>async void</c> 逃逸异常：<c>AsyncVoidMethodBuilder</c> 会把
    /// 未处理异常 Post 回进入方法时捕获的 <see cref="SynchronizationContext"/>，
    /// 而不是同步抛出。这里把 Post 进来的回调直接执行并记录异常，测试线程
    /// 上就能确定性地断言「回调没有把异常甩出去」。
    /// </summary>
    private sealed class RecordingSynchronizationContext : SynchronizationContext
    {
        public List<Exception> PostedExceptions { get; } = new();

        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                d(state);
            }
            catch (Exception ex)
            {
                PostedExceptions.Add(ex);
            }
        }
    }

    private static Signal SignalUnsigned(string name) =>
        new(name, 0, 8, ByteOrder.LittleEndian, ValueType.Unsigned, 1, 0, 0, 100, "", Array.Empty<string>());

    private static Message MakeMessage(uint id = 0x100, string name = "TestMsg", byte dlc = 8, params Signal[] signals) =>
        new(id, name, dlc, "Test",
            signals,
            IsMultiplexed: false,
            MultiplexorSignalIndex: null);

    [Fact]
    public void IsRunning_False_By_Default()
    {
        var send = new CountingDbcSendService();
        var svc = new CyclicDbcSendService(
            new DbcEncodeService(), send, NullLogger<CyclicDbcSendService>.Instance);
        svc.IsRunning.Should().BeFalse();
    }

    [Fact]
    public void Start_Sets_IsRunning_True()
    {
        var send = new CountingDbcSendService();
        var svc = new CyclicDbcSendService(
            new DbcEncodeService(), send, NullLogger<CyclicDbcSendService>.Instance);
        var msg = MakeMessage(signals: SignalUnsigned("S"));

        svc.Start(() => (msg, new Dictionary<string, double> { ["S"] = 1 }), TimeSpan.FromMilliseconds(100));
        try
        {
            svc.IsRunning.Should().BeTrue();
        }
        finally
        {
            svc.Stop();
        }
    }

    [Fact]
    public void Stop_Sets_IsRunning_False()
    {
        var send = new CountingDbcSendService();
        var svc = new CyclicDbcSendService(
            new DbcEncodeService(), send, NullLogger<CyclicDbcSendService>.Instance);
        var msg = MakeMessage(signals: SignalUnsigned("S"));

        svc.Start(() => (msg, new Dictionary<string, double> { ["S"] = 1 }), TimeSpan.FromMilliseconds(100));
        svc.Stop();
        svc.IsRunning.Should().BeFalse();
    }

    [Fact]
    public void Stop_Is_Idempotent()
    {
        var send = new CountingDbcSendService();
        var svc = new CyclicDbcSendService(
            new DbcEncodeService(), send, NullLogger<CyclicDbcSendService>.Instance);

        svc.Stop();
        svc.Stop();
        // must not throw
    }

    [Fact]
    public async Task Start_EncodesDbcMessage_Periodically()
    {
        var send = new CountingDbcSendService();
        var svc = new CyclicDbcSendService(
            new DbcEncodeService(), send, NullLogger<CyclicDbcSendService>.Instance);
        var msg = MakeMessage(signals: SignalUnsigned("S"));

        svc.Start(() => (msg, new Dictionary<string, double> { ["S"] = 0x42 }),
                  TimeSpan.FromMilliseconds(50));
        // Wait up to 2 s for at least one tick (CI Windows runners can be slow).
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (send.CallCount == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }
        svc.Stop();

        send.CallCount.Should().BeGreaterThan(0, "cyclic DBC send should have fired at least once");
        svc.SuccessCount.Should().BeGreaterThan(0);
        svc.FailureCount.Should().Be(0);

        // Verify the encoded frame has the expected ID + payload
        var frame = send.Sent[0];
        frame.Id.Raw.Should().Be(0x100u);
        frame.Data.ToArray()[0].Should().Be(0x42);
    }

    [Fact]
    public async Task Start_EncodesWithUpdatedSignalValues_OnEachTick()
    {
        var send = new CountingDbcSendService();
        var svc = new CyclicDbcSendService(
            new DbcEncodeService(), send, NullLogger<CyclicDbcSendService>.Instance);
        var msg = MakeMessage(signals: SignalUnsigned("S"));
        int counter = 0;

        svc.Start(() =>
        {
            counter++;
            return (msg, new Dictionary<string, double> { ["S"] = (double)(counter & 0xFF) });
        }, TimeSpan.FromMilliseconds(30));

        // Wait long enough to capture at least 2 distinct payload values.
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (send.CallCount < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }
        svc.Stop();

        send.CallCount.Should().BeGreaterThanOrEqualTo(2);
        // At least two distinct payload values
        var distinctPayloads = send.Sent.Select(f => f.Data.ToArray()[0]).Distinct().ToList();
        distinctPayloads.Count.Should().BeGreaterThan(1,
            "value-provider should be re-invoked each tick so updates flow into encoded frames");
    }

    [Fact]
    public void Start_Stops_Previous_Cyclic_DbcSend()
    {
        var send = new CountingDbcSendService();
        var svc = new CyclicDbcSendService(
            new DbcEncodeService(), send, NullLogger<CyclicDbcSendService>.Instance);
        var msg1 = MakeMessage(id: 0x100, signals: SignalUnsigned("S"));
        var msg2 = MakeMessage(id: 0x200, signals: SignalUnsigned("S"));

        svc.Start(() => (msg1, new Dictionary<string, double> { ["S"] = 1 }),
                  TimeSpan.FromMilliseconds(100));
        svc.Start(() => (msg2, new Dictionary<string, double> { ["S"] = 1 }),
                  TimeSpan.FromMilliseconds(100));
        svc.IsRunning.Should().BeTrue();
        svc.Stop();
    }

    [Fact]
    public async Task Start_EncodeFailure_IncrementsFailureCount()
    {
        var send = new CountingDbcSendService();
        var svc = new CyclicDbcSendService(
            new DbcEncodeService(), send, NullLogger<CyclicDbcSendService>.Instance);
        var msg = MakeMessage(signals: SignalUnsigned("S"));

        // Value 200.0 is outside the [0, 100] range defined by SignalUnsigned
        // → DbcEncodeService.Encode throws DbcSignalValueOutOfRangeException
        svc.Start(() => (msg, new Dictionary<string, double> { ["S"] = 200.0 }),
                  TimeSpan.FromMilliseconds(30));

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (svc.FailureCount == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }
        svc.Stop();

        svc.FailureCount.Should().BeGreaterThan(0);
        svc.SuccessCount.Should().Be(0);
        send.CallCount.Should().Be(0, "encode failure must NOT reach SendService.SendAsync");
    }

    [Fact]
    public async Task Start_MessageChangedMidRun_StopsService()
    {
        var send = new CountingDbcSendService();
        var svc = new CyclicDbcSendService(
            new DbcEncodeService(), send, NullLogger<CyclicDbcSendService>.Instance);
        var msg1 = MakeMessage(id: 0x100, signals: SignalUnsigned("S"));
        var msg2 = MakeMessage(id: 0x200, signals: SignalUnsigned("S"));
        int tick = 0;

        svc.Start(() =>
        {
            // Return msg1 first, then switch to msg2 to simulate user
            // changing the message dropdown while periodic send is active.
            tick++;
            return (tick <= 2 ? msg1 : msg2, new Dictionary<string, double> { ["S"] = 1 });
        }, TimeSpan.FromMilliseconds(40));

        // Wait until both ticks occurred and service stopped itself
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (svc.IsRunning && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        svc.IsRunning.Should().BeFalse(
            "message change mid-run should auto-stop the cyclic DBC send");

        // FailureCount should have at least one tick that observed the id mismatch.
        // (It may also have encode failures if the new message has different signals,
        //  but the key invariant is auto-stop + non-zero FailureCount increment.)
        svc.FailureCount.Should().BeGreaterThan(0);
    }

    /// <summary>
    /// 帧构造失败（报文声明 DLC 65，超过 CAN FD 上限 64）必须只算一次
    /// tick 失败，且不能从计时器回调逃逸：生产环境里 <c>OnTimerTick</c>
    /// 是 <c>async void</c>，未捕获异常会直接终止进程。
    /// <para>
    /// 回归保护：把 <c>DbcFrameFactory.Create</c> 挪出 try/catch 会让本测试
    /// 变红。注意 <c>OnTimerTick</c> 是 <c>async void</c>，异常会从
    /// <c>AsyncVoidMethodBuilder</c> 被 Post 回进入方法时的
    /// <see cref="SynchronizationContext"/>，而不会从 <c>Fire()</c> 同步抛出
    /// （单独用 <c>NotThrow</c> 会假通过）；本测试用
    /// <see cref="RecordingSynchronizationContext"/> 捕获逃逸异常，并断言
    /// <c>FailureCount</c>。
    /// </para>
    /// </summary>
    [Fact]
    public void Frame_Build_Failure_Counts_One_And_Does_Not_Escape_Timer_Thread()
    {
        var send = new CountingDbcSendService();
        var factory = new FakeTimerFactory();
        var svc = new CyclicDbcSendService(
            new FixedPayloadEncoder(new byte[65]), send,
            NullLogger<CyclicDbcSendService>.Instance, factory);
        var msg = MakeMessage(dlc: 65);

        svc.Start(() => (msg, new Dictionary<string, double>()), TimeSpan.FromMilliseconds(20));
        var timer = factory.CreatedCyclicTimers.Single();

        // OnTimerTick 是 async void：未捕获异常不会从 Fire() 同步抛出，
        // 而是 Post 回进入方法时的 SynchronizationContext。换成记录型
        // 上下文，才能确定性地观察「异常是否逃出了计时器回调」。
        var originalContext = SynchronizationContext.Current;
        var recorder = new RecordingSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(recorder);
        try
        {
            Action fire = () => timer.Fire();
            fire.Should().NotThrow("帧构造失败不能同步抛出到计时器线程");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(originalContext);
        }

        recorder.PostedExceptions.Should().BeEmpty(
            "帧构造失败必须被 OnTimerTick 捕获并计数，而不是从 async void 回调逃逸");

        svc.Stop();

        svc.FailureCount.Should().Be(1, "一次帧构造失败恰好增加一次 FailureCount");
        svc.SuccessCount.Should().Be(0);
        send.CallCount.Should().Be(0, "帧没构造出来，绝不能到达 SendService.SendAsync");
    }
}
