using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.Core;
using DbcValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.Services.Bench;

/// <summary>可注入的 DbcEncodeService：默认走真实实现，测试可替换。</summary>
internal sealed class RecordingEncoder : DbcEncodeService
{
    public RecordingEncoder(Func<Message, IReadOnlyDictionary<string, double>, byte[]>? impl = null)
        => Impl = impl;

    /// <summary>可随时替换（测试中途切换成功/失败/抛异常）。</summary>
    public Func<Message, IReadOnlyDictionary<string, double>, byte[]>? Impl { get; set; }

    public List<(Message Message, IReadOnlyDictionary<string, double> Values)> Calls { get; } = new();

    public override byte[] Encode(Message message, IReadOnlyDictionary<string, double> signalValues)
    {
        Calls.Add((message, signalValues));
        return Impl is null ? base.Encode(message, signalValues) : Impl(message, signalValues);
    }
}

/// <summary>记录发送帧；可切换失败。</summary>
internal sealed class FakeSendService : SendService
{
    public FakeSendService() : base(NullLogger<SendService>.Instance) { }

    public List<CanFrame> Sent { get; } = new();

    /// <summary>接下来的 N 次 SendAsync 返回失败；-1 = 永久失败。</summary>
    public int FailNext { get; set; }

    /// <summary>可选的发送钩子；用于制造「在途 tick」而不真正发总线。</summary>
    public Func<CanFrame, ValueTask<Result<Unit>>>? SendOverride { get; set; }

    public override ValueTask<Result<Unit>> SendAsync(CanFrame frame, CancellationToken ct = default)
    {
        if (SendOverride is not null) return SendOverride(frame);

        Sent.Add(frame);
        if (FailNext < 0) return ValueTask.FromResult(Result<Unit>.Fail(ErrorCode.IoError, "fake failure"));
        if (FailNext > 0)
        {
            FailNext--;
            return ValueTask.FromResult(Result<Unit>.Fail(ErrorCode.IoError, "fake failure"));
        }
        return ValueTask.FromResult(Result<Unit>.Ok(default));
    }
}

internal sealed class StubChannel : ICanChannel
{
    public StubChannel(ChannelId id) => Id = id;

    public ChannelId Id { get; }
    public bool IsConnected => true;
    public event Action<CanFrame>? FrameReceived { add { } remove { } }
    public event Action<ReadLoopError>? ReadLoopError { add { } remove { } }

    public Task<Result<Unit>> ConnectAsync(BaudRate baud, bool fd, CancellationToken ct = default)
        => Task.FromResult(Result<Unit>.Ok(default));

    public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;

    public ValueTask<Result<Unit>> WriteAsync(CanFrame frame, CancellationToken ct = default)
        => ValueTask.FromResult(Result<Unit>.Ok(default));

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal static class BenchTestDbc
{
    /// <summary>3 信号、8 字节、非 muxed：A(0|8) B(8|8) C(16|8)，范围 0..255。</summary>
    public static Message ThreeSignals(byte dlc = 8) => new(
        Id: 0x3A1u, Name: "BMS_Status", Dlc: dlc, Sender: "ECU",
        Signals: new[]
        {
            Sig("A", 0, 8), Sig("B", 8, 8), Sig("C", 16, 8),
        },
        IsMultiplexed: false, MultiplexorSignalIndex: null);

    public static Signal Sig(string name, ushort startBit, byte length,
        double min = 0, double max = 255, double factor = 1, double offset = 0,
        bool isMuxor = false, bool isMuxed = false, ushort? muxValue = null)
        => new(Name: name, StartBit: startBit, Length: length, Order: ByteOrder.LittleEndian,
               ValueType: DbcValueType.Unsigned, Factor: factor, Offset: offset, Min: min, Max: max,
               Unit: "", Receivers: Array.Empty<string>(),
               IsMultiplexor: isMuxor, IsMultiplexed: isMuxed, MultiplexValue: muxValue);

    /// <summary>muxed 报文：Mux(0|4) 选择器；m0 分支有 A0；m1 分支有 A1。</summary>
    public static Message Muxed() => new(
        Id: 0x3A2u, Name: "BMS_CellVolt", Dlc: 8, Sender: "ECU",
        Signals: new[]
        {
            Sig("Mux", 0, 4, min: 0, max: 15, isMuxor: true),
            Sig("A0", 8, 16, min: 0, max: 65535, isMuxed: true, muxValue: 0),
            Sig("A1", 8, 16, min: 0, max: 65535, isMuxed: true, muxValue: 1),
        },
        IsMultiplexed: true, MultiplexorSignalIndex: 0);

    /// <summary>
    /// muxed 报文：Mux(0|4) 选择器；Status(8|8) 非 muxed 常驻信号；
    /// A0(16|16) 仅属于 m0。m1 分支没有专属 muxed 信号。
    /// 用来区分「新分支的信号」与「所有分支都有效的非 muxed 信号」。
    /// </summary>
    public static Message MuxedWithAlwaysPresent() => new(
        Id: 0x3A3u, Name: "BMS_Mixed", Dlc: 8, Sender: "ECU",
        Signals: new[]
        {
            Sig("Mux", 0, 4, min: 0, max: 15, isMuxor: true),
            Sig("Status", 8, 8),
            Sig("A0", 16, 16, min: 0, max: 65535, isMuxed: true, muxValue: 0),
        },
        IsMultiplexed: true, MultiplexorSignalIndex: 0);
}

internal sealed class SchedulerHarness : IDisposable
{
    public FakeTimerFactory Timers { get; } = new();
    public RecordingEncoder Encoder { get; } = new();
    public FakeSendService Sender { get; } = new();
    public BenchFrameHub Hub { get; } = new();
    public BenchCyclicScheduler Scheduler { get; }
    public ChannelId Channel { get; } = new(0x51);

    public SchedulerHarness()
    {
        Sender.ActiveChannel = new StubChannel(Channel);
        Scheduler = new BenchCyclicScheduler(
            Timers, Encoder, Sender, Hub, NullLogger<BenchCyclicScheduler>.Instance);
    }

    public BenchSendPlan Plan(params BenchSendTarget[] targets) => new(Channel, targets);

    public BenchSendTarget Target(Message message, ushort? branch, params (string Name, double Value)[] armed)
        => new(message, branch, armed.ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal));

    /// <summary>把一帧 ECU 数据灌进 hub 作为基线；默认用调度器当前通道。</summary>
    public void PushBaseline(Message msg, byte[] data, ChannelId? channel = null)
    {
        var ch = channel ?? Channel;
        var isExtended = (msg.Id & 0x80000000u) != 0u;
        var raw = isExtended ? (msg.Id & 0x1FFFFFFFu) : (msg.Id & 0x7FFu);
        Hub.SetSubscriptions(new[] { new BenchFrameKey(ch, raw, isExtended) });
        Hub.OnFrame(new CanFrame(
            new CanId(raw, isExtended ? FrameFormat.Extended : FrameFormat.Standard),
            data, FrameFlags.None, ch, default));
    }

    public void Tick() => Timers.CreatedCyclicTimers.Last().Fire();

    public void Dispose() => Scheduler.Dispose();
}
