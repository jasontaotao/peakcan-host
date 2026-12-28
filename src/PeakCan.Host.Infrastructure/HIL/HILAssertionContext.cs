using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.HIL.Core.HIL.Contracts;
using PeakCan.Host.Infrastructure.Channel;
using PeakCan.Host.Core.HIL.Contracts;
using PeakCan.Host.Core;

namespace PeakCan.Host.Infrastructure.HIL;

/// <summary>
/// Bridges a virtual CAN channel to the HIL assertion context.
/// Subscribes to channel.FrameReceived, decodes frames via DBC, caches signal values.
/// </summary>
internal sealed class HILAssertionContext : IAssertionContext, IFaultInjectionContext, IHasRecentFrames, IStepVariableStore, IHasFrameSink, IDisposable,
    PeakCan.Host.Core.HIL.Contracts.ISecOcStatsSource, PeakCan.Host.Core.HIL.Contracts.IPerCaseReset
{
    private readonly ICanChannel _channel;
    private readonly ICanChannel _effectiveChannel; // FaultInjector wrapper or raw channel
    private readonly FaultInjector? _faultInjector;
    private readonly ReceivePathFaultInjector? _receiveFaultInjector;
    private readonly PeakCan.Host.Core.HIL.Contracts.ISecOcStats? _secOcStats;
    private readonly IDbcLookup _dbcLookup;
    private readonly ILogger? _logger;
    private readonly Channel<CanFrame> _frameChannel;
    private readonly CancellationTokenSource _consumerCts = new();
    private readonly Task _consumerTask;
    private readonly ConcurrentDictionary<string, (double Value, double TimestampUs)> _signalCache = new();
    private double _currentTimestamp;
    private readonly IDisposable _frameSubscription;
    private ImmutableList<Action<DecodedFrame>> _subscribers = ImmutableList<Action<DecodedFrame>>.Empty;
    private readonly CircularBuffer<CanFrame> _recentFrames = new(capacity: 50);
    // 同一逻辑 ID 可对应多个句柄（Both 方向的发送/接收各一个）
    private readonly ConcurrentDictionary<string, List<IDisposable>> _faultHandles = new(StringComparer.Ordinal);

    public HILAssertionContext(ICanChannel channel, IDbcLookup dbcLookup, ILogger? logger = null,
        PeakCan.Host.Core.HIL.Contracts.ISecOcStats? secOcStats = null)
    {
        _channel = channel;
        _dbcLookup = dbcLookup;
        _logger = logger;
        _secOcStats = secOcStats;

        // Spec §5-D1: the context never self-wraps. The decorator chain
        // (FaultInjector / ReceivePathFaultInjector / SecOcChannel) is composed
        // at the single assembly point (HilChannelComposer); capabilities are
        // resolved by walking the chain.
        (_faultInjector, _receiveFaultInjector) = FaultInjectorResolver.Resolve(channel);
        _effectiveChannel = channel;

        _frameChannel = System.Threading.Channels.Channel.CreateBounded<CanFrame>(
            new BoundedChannelOptions(FrameChannelCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleWriter = true,
                SingleReader = true,
            });
        _frameSubscription = new FrameReceivedSubscription(_effectiveChannel, OnFrame);
        _consumerTask = Task.Run(() => ConsumerLoop(_consumerCts.Token));
    }

    public double CurrentTimestamp => _currentTimestamp;

    public IDisposable SubscribeDecodedFrames(Action<DecodedFrame> onFrame)
    {
        // Thread-safe add: spin until Interlocked.Exchange succeeds
        ImmutableList<Action<DecodedFrame>> current, updated;
        do
        {
            current = Volatile.Read(ref _subscribers);
            updated = current.Add(onFrame);
        } while (Interlocked.CompareExchange(ref _subscribers, updated, current) != current);

        return new SubscriberSubscription(() =>
        {
            ImmutableList<Action<DecodedFrame>> cur, upd;
            do
            {
                cur = Volatile.Read(ref _subscribers);
                upd = cur.Remove(onFrame);
            } while (Interlocked.CompareExchange(ref _subscribers, upd, cur) != cur);
        });
    }

    public double? GetSignalValue(string signalName, int maxAgeMs = 5000)
    {
        if (!_signalCache.TryGetValue(signalName, out var entry))
            return null;

        if (maxAgeMs > 0)
        {
            var ageUs = _currentTimestamp - entry.TimestampUs;
            if (ageUs > maxAgeMs * 1000.0)
                return null;
        }

        return entry.Value;
    }

    public ValueTask<Result<Unit>> SendFrameAsync(CanFrame frame, CancellationToken ct = default)
    {
        // Delegate to effective channel (FaultInjector wrapper or raw channel)
        return _effectiveChannel.WriteAsync(frame, ct);
    }

    // --- IFaultInjectionContext ---

    public IDisposable AddFault(FaultRule fault, string? channelName = null)
    {
        if (!string.IsNullOrEmpty(channelName))
            throw new ArgumentException(
                $"单通道上下文不接受非空 channelName '{channelName}'；多通道场景请使用 MultiChannelAssertionContext。",
                nameof(channelName));
        if (_faultInjector is null)
            throw new InvalidOperationException(
                "Send-path fault injection is unavailable: no FaultInjector found on the channel chain. " +
                "Compose the channel via HilChannelComposer.Compose at the assembly point.");
        return _faultInjector.AddFault(fault);
    }

    public IDisposable AddReceiveFault(FaultRule fault, string? channelName = null)
    {
        if (!string.IsNullOrEmpty(channelName))
            throw new ArgumentException(
                $"单通道上下文不接受非空 channelName '{channelName}'；多通道场景请使用 MultiChannelAssertionContext。",
                nameof(channelName));
        if (_receiveFaultInjector is null)
            throw new InvalidOperationException(
                "Receive-path fault injection is unavailable: no ReceivePathFaultInjector found on the channel chain. " +
                "Compose the channel via HilChannelComposer.Compose at the assembly point.");
        return _receiveFaultInjector.AddReceiveFault(fault);
    }

    public void TagFault(string faultId, IDisposable handle)
    {
        var list = _faultHandles.GetOrAdd(faultId, _ => new List<IDisposable>());
        lock (list) list.Add(handle);
    }

    public void ClearFaults(string? faultId = null)
    {
        var failures = new List<Exception>();
        if (faultId is null)
        {
            // 先清注入器全部规则，再释放所有已登记句柄（Dispose 幂等，重复移除无副作用）
            _faultInjector?.ClearAll();
            _receiveFaultInjector?.ClearAll();
            foreach (var key in _faultHandles.Keys.ToList())
            {
                if (_faultHandles.TryRemove(key, out var handles))
                    DisposeAll(handles, failures);
            }
        }
        else if (_faultHandles.TryRemove(faultId, out var handles))
        {
            DisposeAll(handles, failures);
        }
        // 全部尝试完毕后上抛：清理失败必须让引擎 fail/abort，不得静默吞掉
        ThrowIfFailures(failures);
    }

    private static void DisposeAll(List<IDisposable> handles, List<Exception> failures)
    {
        lock (handles)
        {
            foreach (var handle in handles)
            {
                try { handle.Dispose(); }
                catch (Exception ex) { failures.Add(ex); /* 单个句柄失败不阻断其余句柄释放 */ }
            }
            handles.Clear();
        }
    }

    private static void ThrowIfFailures(List<Exception> failures)
    {
        if (failures.Count == 0) return;
        if (failures.Count == 1)
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        throw new AggregateException(failures);
    }

    public IReadOnlyList<CanFrame> GetRecentFrames() => _recentFrames.Snapshot();

    // --- ISecOcStatsSource (spec §5-D6.2) ---
    public PeakCan.Host.Core.HIL.Contracts.ISecOcStats? SecOcStats => _secOcStats;

    // --- IPerCaseReset (spec Rev7) ---
    // 引擎在每个 case 开头调用：清空 per-canId 验签统计，防跨 case 累计导致攻击断言假通过。
    public void ResetPerCase()
    {
        _recentFrames.Clear();
        global::PeakCan.Host.Infrastructure.Channel.SecOc.SecOcStatsReset.ResetPerCase(_secOcStats);
    }

    // --- IHasFrameSink ---
    // 跨线程：sink 由引擎线程 SetFrameSink 挂载/摘除，consumer 线程读；用 Volatile 保证可见性。
    private IHilFrameSink? _frameSink;

    public void SetFrameSink(IHilFrameSink? sink)
        => Volatile.Write(ref _frameSink, sink);

    public async Task WaitForFrameDrainAsync(CancellationToken ct = default)
    {
        // 等「已处理 + 已丢弃」≥「已写入」，而非仅 reader 空：帧出队后仍需解码 + 更新 cache
        // （spec Rev9 残余 B3；与 SingleChannelContext 同构）。
        var deadline = DateTime.UtcNow.AddMilliseconds(500);
        try
        {
            while (Volatile.Read(ref _framesProcessed) + Volatile.Read(ref _framesDropped)
                       < Volatile.Read(ref _framesWritten)
                   && DateTime.UtcNow < deadline)
                await Task.Delay(5, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* 取消时放弃排空，文件仍合法 */ }
    }

    // IStepVariableStore — 步骤间传值（Phase A）。同 case 内串行执行，无并发写。
    public IDictionary<string, object> Variables { get; } = new Dictionary<string, object>();

    // IAssertionContext.GetRecentDecodedFrames — tracks decoded frames for race-condition-free WaitForFrame
    private readonly List<DecodedFrame> _decodedRecentFrames = new();
    private readonly object _decodedFramesLock = new();

    public IReadOnlyList<DecodedFrame> GetRecentDecodedFrames()
    {
        lock (_decodedFramesLock) return _decodedRecentFrames.ToList();
    }

    private int _disposed; // 0=active, 1=disposed (CAS for idempotency)

    public void Dispose()
    {
        // 幂等（与 SingleChannelContext / FaultInjector 一致）：DI 容器与引擎会各释放一次，
        // 非幂等的 `_consumerCts.Cancel()` 二次调用会抛 ObjectDisposedException（--ecu/--matrix/--trace 关停时）。
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        // 1. 先取消 consumer loop（阻止处理新帧）
        _consumerCts.Cancel();

        // 2. 再取消 channel 订阅（阻止新帧进入 channel）
        _frameSubscription.Dispose();

        // 3. 等待 consumer 线程退出（确保所有 subscriber 回调已完成）
        try
        {
            _consumerTask.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            // Expected on Cancel
        }
        catch (TimeoutException)
        {
            // Consumer didn't exit in time — continue with best-effort cleanup
        }

        _frameChannel.Writer.Complete();
        _consumerCts.Dispose();
    }

    // 帧处理计数（spec Rev9 残余 B3）：drain 需等「已处理 + 已丢弃」追上「已写入」。
    private const int FrameChannelCapacity = 10000;
    private long _framesWritten;
    private long _framesProcessed;
    private long _framesDropped;

    private void OnFrame(CanFrame frame)
    {
        // 按接收时刻归入用例，避免上一用例排队待解码的帧在复位后重新进入失败现场。
        Volatile.Read(ref _frameSink)?.Timeline?.Observe(frame);
        _recentFrames.Add(frame);
        _currentTimestamp = frame.Timestamp.TotalMicroseconds;
        // DropOldest 满载时静默丢最旧一帧（仍返回 true）→ 显式记账
        if (_frameChannel.Reader.Count >= FrameChannelCapacity)
            Interlocked.Increment(ref _framesDropped);
        // 先计数再入队：drain 不会在该帧入队前误判「已处理完」
        Interlocked.Increment(ref _framesWritten);
        _frameChannel.Writer.TryWrite(frame);
    }

    private async Task ConsumerLoop(CancellationToken ct)
    {
        try
        {
            await foreach (var frame in _frameChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                // 逐帧检查取消信号，确保 Cancel 后立即停止调用 subscriber
                ct.ThrowIfCancellationRequested();

                // 所有帧都写 sink（无论 DBC 解码是否成功），G1 约束
                Volatile.Read(ref _frameSink)?.Write(frame);

                var key = ToDbcLookupKey(frame.Id.Raw, frame.Id.IsExtended);
                var message = _dbcLookup.FindMessage(key);

                DecodedFrame decoded;
                // FIND-001 fix: use frame.Timestamp instead of _currentTimestamp.
                // _currentTimestamp is written by OnFrame (producer) and can be overwritten
                // before the consumer processes this frame, causing signal cache to store
                // incorrect timestamps.
                var frameTimestampUs = frame.Timestamp.TotalMicroseconds;

                if (message is not null)
                {
                    var signals = new Dictionary<string, double>();
                    foreach (var signal in message.Signals)
                    {
                        var signalName = $"{message.Name}.{signal.Name}";
                        try
                        {
                            // FIND-004 fix: protect against decode exceptions (e.g.,
                            // ArgumentOutOfRangeException for signal.Length > 64).
                            var value = SignalDecoder.Decode(frame.Data.Span, signal);
                            signals[signalName] = value;
                            _signalCache[signalName] = (value, frameTimestampUs);
                        }
                        catch (Exception ex)
                        {
                            // Log and skip this signal — don't kill the consumer loop.
                            _logger?.LogWarning(ex, "Failed to decode signal {Signal} in message {Message}",
                                signal.Name, message.Name);
                        }
                    }
                    decoded = new DecodedFrame(frame, signals);
                }
                else
                {
                    decoded = new DecodedFrame(frame, new Dictionary<string, double>());
                }

                // Track decoded frames for GetRecentDecodedFrames (race-condition-free WaitForFrame)
                lock (_decodedFramesLock)
                {
                    _decodedRecentFrames.Add(decoded);
                    if (_decodedRecentFrames.Count > 100)
                        _decodedRecentFrames.RemoveRange(0, _decodedRecentFrames.Count - 100);
                }

                var subscribers = Volatile.Read(ref _subscribers);
                foreach (var subscriber in subscribers)
                {
                    try
                    {
                        subscriber(decoded);
                    }
                    catch (Exception)
                    {
                        // Isolate per subscriber; swallow to prevent one bad callback from killing the loop
                    }
                }

                // 本帧全部处理完成（解码 + cache + sink + subscribers）后才计数
                Interlocked.Increment(ref _framesProcessed);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown
        }
    }

    /// <summary>
    /// DBC Message.Id stores extended IDs with bit 31 set (e.g., 0x98FEF100).
    /// CanFrame.Id.Raw stores the raw ID without bit 31 (e.g., 0x18FEF100).
    /// </summary>
    private static uint ToDbcLookupKey(uint rawId, bool isExtended) =>
        isExtended ? rawId | 0x80000000u : rawId;
}

/// <summary>
/// IDisposable that removes a subscriber on Dispose.
/// </summary>
internal sealed class SubscriberSubscription : IDisposable
{
    private Action? _dispose;

    public SubscriberSubscription(Action dispose) => _dispose = dispose;

    public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
}
