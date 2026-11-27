using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.Host.Infrastructure.Channel;

namespace PeakCan.Host.App.Services.Bench;

/// <summary>帧级快照键：与 <c>Message.Id</c> 的 bit31 约定解耦，直接用帧自身字段。</summary>
public readonly record struct BenchFrameKey(ChannelId Channel, uint RawId, bool IsExtended);

/// <summary>最近一帧的不可变快照。时间戳是本机单调钟（<see cref="Environment.TickCount64"/>）。</summary>
public readonly record struct BenchFrameSnapshot(
    ReadOnlyMemory<byte> Data,
    long Sequence,
    long ReceivedAtTickCount64);

/// <summary>
/// 台架面板的读回 sink：只保留「订阅集里的帧」的最新载荷。不做 DBC 查表——
/// 查表与解码在 UI tick 里用 <c>DbcService.Current</c> 做，避免与
/// <c>DbcDecodeBackgroundService</c> 的裸键回退口径分裂。
/// </summary>
public sealed class BenchFrameHub : IFrameSink
{
    private readonly object _gate = new();
    private readonly Dictionary<BenchFrameKey, BenchFrameSnapshot> _snapshots = new();
    private readonly ILogger<BenchFrameHub> _logger;
    private BenchFrameKey[] _subscriptions = Array.Empty<BenchFrameKey>();
    private long _sequence;

    public BenchFrameHub(ILogger<BenchFrameHub>? logger = null)
        => _logger = logger ?? NullLogger<BenchFrameHub>.Instance;

    /// <summary>router 线程调用：未订阅帧直接返回（不拷贝、不分配）。不得抛异常。</summary>
    public void OnFrame(CanFrame frame)
    {
        try
        {
            var key = new BenchFrameKey(frame.Channel, frame.Id.Raw, frame.Id.IsExtended);
            var subs = Volatile.Read(ref _subscriptions);
            if (Array.IndexOf(subs, key) < 0) return;

            var data = frame.Data.ToArray();
            var snap = new BenchFrameSnapshot(data, Interlocked.Increment(ref _sequence), Environment.TickCount64);
            lock (_gate) { _snapshots[key] = snap; }
        }
        catch (Exception ex)
        {
            // IFrameSink.OnFrame 不得抛：router 在 SDK 读线程上跑它。
            _logger.LogDebug(ex, "BenchFrameHub dropped a frame due to an unexpected error.");
        }
    }

    /// <summary>sink 隔离钩子：只记录，不抛（抛了会被 router 自动摘除）。</summary>
    public void OnError(Exception ex)
        => _logger.LogWarning(ex, "BenchFrameHub: a sibling sink threw in the router fan-out.");

    /// <summary>
    /// UI 线程替换订阅集（帧级键）；幂等。用不可变数组 + <see cref="Volatile.Write"/>
    /// 发布（同 <c>ChannelRouter.AttachSink</c> 的零分配快照约定），不碰快照表。
    /// 掉出订阅集的旧键保留最后一帧、不再更新，直到 <see cref="Clear"/>——
    /// 调用方在 DBC 重载 / 通道切换时必须先 Clear，否则会读到陈旧基线。
    /// </summary>
    public void SetSubscriptions(IReadOnlyCollection<BenchFrameKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var next = keys.Distinct().ToArray();
        Volatile.Write(ref _subscriptions, next);
    }

    public bool TryRead(BenchFrameKey key, out BenchFrameSnapshot snapshot)
    {
        lock (_gate) { return _snapshots.TryGetValue(key, out snapshot); }
    }

    /// <summary>DBC 重载 / 通道切换时清空全部快照。</summary>
    public void Clear()
    {
        lock (_gate) { _snapshots.Clear(); }
    }
}
