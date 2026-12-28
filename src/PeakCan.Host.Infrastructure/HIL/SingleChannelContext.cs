using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.HIL.Core.HIL.Contracts;
using PeakCan.Host.Core.HIL.Contracts;
using PeakCan.Host.Core;
using PeakCan.Host.Infrastructure.Channel;

namespace PeakCan.Host.Infrastructure.HIL;

/// <summary>
/// Single-channel assertion context. Migrated from PeakCanAssertionContext.
/// 承担 6 项职责：帧缓冲队列 + 信号缓存 + DBC 解码消费 + recent frames +
/// sink 挂载 + 步骤变量。
///
/// ChannelName 语义：
/// - null（匿名）：接受任何 channelName 作为"自身"（向后兼容，与旧 PeakCanAssertionContext 行为一致）。
/// - 非 null（命名）：channelName 空/空字符串/相等 → 转发到自身；channelName 非空且不等 → 返回空/失败（防误路由）。
/// </summary>
internal sealed class SingleChannelContext : IAssertionContext, IFaultInjectionContext, IHasRecentFrames, IStepVariableStore, IHasFrameSink, IDisposable,
    PeakCan.Host.Core.HIL.Contracts.ISecOcStatsSource, PeakCan.Host.Core.HIL.Contracts.IPerCaseReset
{
    private readonly ICanChannel _channel;
    private readonly FaultInjector? _faultInjector;
    private readonly ReceivePathFaultInjector? _receiveFaultInjector;
    private readonly IDbcLookup _dbcLookup;
    private readonly ILogger? _logger;
    private readonly PeakCan.Host.Core.HIL.Contracts.ISecOcStats? _secOcStats;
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

    /// <summary>逻辑通道名。null = 匿名（接受任何 channelName）。</summary>
    public string? ChannelName { get; }

    /// <summary>物理通道 Id（底层 ICanChannel 的 ChannelId）。</summary>
    public ChannelId ChannelId => _channel.Id;

    /// <summary>底层 ICanChannel 引用（internal，供测试验证多通道模式下默认通道与 DI singleton 共享同一实例）。</summary>
    internal ICanChannel Channel => _channel;

    // --- ISecOcStatsSource / IPerCaseReset (spec §5-D6.2 / Rev7) ---
    public PeakCan.Host.Core.HIL.Contracts.ISecOcStats? SecOcStats => _secOcStats;

    /// <summary>项 2：按通道名取 stats——本通道只对自己有统计（接受自己的名/null/空），
    /// 其他通道名 → null（防误路由到错误通道的统计）。</summary>
    public PeakCan.Host.Core.HIL.Contracts.ISecOcStats? SecOcStatsFor(string? channelName)
        => AcceptsChannelName(channelName) ? _secOcStats : null;

    public void ResetPerCase()
    {
        _recentFrames.Clear();
        global::PeakCan.Host.Infrastructure.Channel.SecOc.SecOcStatsReset.ResetPerCase(_secOcStats);
    }

    /// <summary>
    /// 连接底层通道（多通道模式由 MultiChannelAssertionContext.ConnectAllAsync 转发）。
    /// 单通道模式不经过此处（HilRunnerService 直接对默认 ICanChannel.ConnectAsync）。
    /// 返回 ICanChannel.ConnectAsync 的 Result（不再丢弃——review HIGH-1: 首通道
    /// 连接失败必须由调用方显式检查/上报，防静默降级）。
    /// </summary>
    internal Task<Result<Unit>> ConnectAsync(BaudRate? baud, bool fd, CancellationToken ct)
    {
        // null baud = 调用方保证给具体值（ChannelConfig.BaudRate 或 suite 默认）。
        var rate = baud ?? BaudRate.CanFd1Mbps;
        return _channel.ConnectAsync(rate, fd, ct);
    }

    /// <summary>
    /// 断开底层通道（多通道模式由 MultiChannelAssertionContext.DisconnectAllAsync 转发）。
    /// Bug-1：run 结束时所有通道必须 DisconnectAsync，否则非首通道 PCAN handle 泄漏
    /// （PeakCanChannel 只实现 IAsyncDisposable，MS DI 同步 Dispose 不触发 DisposeAsync，
    /// 且 SingleChannelContext.Dispose 只 cancel ConsumerLoop 不调 _channel.DisconnectAsync）。
    /// </summary>
    internal Task DisconnectAsync(CancellationToken ct) => _channel.DisconnectAsync(ct);

    public SingleChannelContext(ICanChannel channel, IDbcLookup dbcLookup, ILogger? logger = null, string? channelName = null,
        PeakCan.Host.Core.HIL.Contracts.ISecOcStats? secOcStats = null)
    {
        _channel = channel;
        _dbcLookup = dbcLookup;
        _logger = logger;
        _secOcStats = secOcStats;
        ChannelName = channelName;
        // 能力解析走装饰器链（FaultInjectorResolver 与 HILAssertionContext 共用）
        (_faultInjector, _receiveFaultInjector) = FaultInjectorResolver.Resolve(channel);
        _frameChannel = System.Threading.Channels.Channel.CreateBounded<CanFrame>(
            new BoundedChannelOptions(FrameChannelCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleWriter = true,
                SingleReader = true,
            });
        _frameSubscription = new FrameReceivedSubscription(channel, OnFrame);
        _consumerTask = Task.Run(() => ConsumerLoop(_consumerCts.Token));
    }

    public double CurrentTimestamp => _currentTimestamp;

    public IDisposable SubscribeDecodedFrames(Action<DecodedFrame> onFrame)
    {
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

    /// <summary>按通道名订阅（显式实现 override DIM 默认）。</summary>
    public IDisposable SubscribeDecodedFrames(string? channelName, Action<DecodedFrame> onFrame)
    {
        if (!AcceptsChannelName(channelName))
            return new SubscriberSubscription(() => { }); // 空订阅，回调永不触发
        return SubscribeDecodedFrames(onFrame);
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

    /// <summary>按通道名取信号快照（显式实现 override DIM 默认）。null/空/相等名 → 自身；非匹配名 → null。</summary>
    public double? GetSignalValue(string? channelName, string signalName, int maxAgeMs = 5000)
    {
        if (!AcceptsChannelName(channelName))
            return null;   // 非本通道：信号不在本通道缓存，executor 判零样本
        return GetSignalValue(signalName, maxAgeMs);
    }

    public ValueTask<Result<Unit>> SendFrameAsync(CanFrame frame, CancellationToken ct = default)
    {
        return _channel.WriteAsync(frame, ct);
    }

    /// <summary>按通道名发送（显式实现 override DIM 默认）。</summary>
    /// <para>内填 ChannelId：frame.Channel 被设为本通道的物理 ChannelId，
    /// 这样 executor 无需 cast ctx，case log/报告拿到的帧带正确通道。</para>
    public ValueTask<Result<Unit>> SendFrameAsync(string? channelName, CanFrame frame, CancellationToken ct)
    {
        if (!AcceptsChannelName(channelName))
            return ValueTask.FromResult(Result<Unit>.Fail(ErrorCode.InvalidArgument,
                $"Frame send rejected: channelName '{channelName}' does not match this SingleChannelContext ('{ChannelName ?? "<anonymous>"}')"));
        // Fill ChannelId from the underlying channel (executor leaves it default).
        var filled = frame with { Channel = _channel.Id };
        return SendFrameAsync(filled, ct);
    }

    public IReadOnlyList<CanFrame> GetRecentFrames() => _recentFrames.Snapshot();

    // --- IFaultInjectionContext ---

    /// <summary>校验单通道路由：非空 channelName 直接拒绝（多通道场景应由 MultiChannelAssertionContext 路由）。</summary>
    private void RejectNonEmptyChannelName(string? channelName)
    {
        if (!string.IsNullOrEmpty(channelName))
            throw new ArgumentException(
                $"单通道上下文不接受非空 channelName '{channelName}'；多通道场景请使用 MultiChannelAssertionContext。",
                nameof(channelName));
    }

    public IDisposable AddFault(FaultRule fault, string? channelName = null)
    {
        RejectNonEmptyChannelName(channelName);
        if (_faultInjector is null)
            throw new InvalidOperationException(
                "Send-path fault injection is unavailable: no FaultInjector found on the channel chain. " +
                "Compose the channel via HilChannelComposer.Compose at the assembly point.");
        return _faultInjector.AddFault(fault);
    }

    public IDisposable AddReceiveFault(FaultRule fault, string? channelName = null)
    {
        RejectNonEmptyChannelName(channelName);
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
            // 先清注入器全部规则，再释放所有已登记句柄
            _faultInjector?.ClearAll();
            _receiveFaultInjector?.ClearAll();
            foreach (var key in _faultHandles.Keys.ToList())
            {
                if (_faultHandles.TryRemove(key, out var handles))
                    DisposeFaultHandles(handles, failures);
            }
        }
        else if (_faultHandles.TryRemove(faultId, out var handles))
        {
            DisposeFaultHandles(handles, failures);
        }
        // 全部尝试完毕后上抛：清理失败必须让引擎 fail/abort，不得静默吞掉
        ThrowIfFailures(failures);
    }

    private static void DisposeFaultHandles(List<IDisposable> handles, List<Exception> failures)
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

    // --- IHasFrameSink ---
    // 跨线程：sink 由引擎线程 SetFrameSink 挂载/摘除，consumer 线程读；用 Volatile 保证可见性。
    private IHilFrameSink? _frameSink;

    public void SetFrameSink(IHilFrameSink? sink)
        => Volatile.Write(ref _frameSink, sink);

    /// <summary>按通道名挂载 sink（显式实现 override DIM 默认）。</summary>
    public void SetFrameSink(string? channelName, IHilFrameSink? sink)
    {
        if (!AcceptsChannelName(channelName))
            return;
        SetFrameSink(sink);
    }

    public async Task WaitForFrameDrainAsync(CancellationToken ct = default)
    {
        // 等「已处理 + 已丢弃」≥「已写入」，而非仅 reader 空：帧出队后仍需解码 + 更新 signal cache，
        // 只看 Reader.Count 会在解码完成前返回（spec Rev9 残余 B3 的 drain race，
        // 表现为 GetSignalValue 读到未更新的 cache → null）。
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

    // IAssertionContext.GetRecentDecodedFrames
    private readonly List<DecodedFrame> _decodedRecentFrames = new();
    private readonly object _decodedFramesLock = new();

    public IReadOnlyList<DecodedFrame> GetRecentDecodedFrames()
    {
        lock (_decodedFramesLock) return _decodedRecentFrames.ToList();
    }

    /// <summary>按通道名查最近解码帧（显式实现 override DIM 默认）。</summary>
    public IReadOnlyList<DecodedFrame> GetRecentDecodedFrames(string? channelName)
    {
        if (!AcceptsChannelName(channelName))
            return Array.Empty<DecodedFrame>();
        return GetRecentDecodedFrames();
    }

    private int _disposed; // 0=active, 1=disposed (CAS for idempotency)

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        // 1. 先取消 consumer loop（阻止处理新帧）
        _consumerCts.Cancel();

        // 2. 再取消 channel 订阅（阻止新帧进入 channel）
        _frameSubscription.Dispose();

        // 3. 等待 consumer 线程退出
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

        // 4. 释放本 context 持有的通道（spec Rev9 残余 A1）：多通道模式下非默认通道仅由此释放
        //    （默认通道同时是 DI singleton，二次释放幂等）。安全目标：SecOcChannel 的密钥克隆 +
        //    TxGate 必须经其 Dispose 归零 / 释放，否则非默认通道的密钥材料泄漏。
        //    仅「声明了 IDisposable」的类型走同步分支（注意 VirtualChannel/TraceDrivenChannel 有
        //    Dispose() 方法但未声明接口 → 走 DisposeAsync）；其余阻塞等待其 DisposeAsync
        //    （inner 内部 ConfigureAwait(false)，且本方法本身已阻塞等待 consumer loop）。
        //    FaultInjector/ReceivePathFaultInjector 已补幂等，避免与 DI 二次释放冲突。
        if (_channel is IDisposable sync)
            sync.Dispose();
        else
            _channel.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    // 帧处理计数（spec Rev9 残余 B3）：drain 需等「已处理 + 已丢弃」追上「已写入」。
    // DropOldest 满载时 TryWrite 会静默挤掉最旧一帧且仍返回 true —— 必须显式记账丢弃，
    // 否则 written 永远领先 processed，drain 每次都要等满 deadline。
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
        // 满载 → 本次写入会丢弃最旧一帧（SingleWriter=true，仅此线程写）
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

                var key = DbcLookupKey.ToLookupKey(frame.Id.Raw, frame.Id.IsExtended);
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

                // Track decoded frames for GetRecentDecodedFrames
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
                        // Isolate per subscriber
                    }
                }

                // 本帧全部处理完成（解码 + signal cache + sink + subscribers）后才计数，
                // 供 WaitForFrameDrainAsync 判定「已处理」。
                Interlocked.Increment(ref _framesProcessed);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown
        }
    }

    /// <summary>
    /// 判断给定的 channelName 是否应由本 context 处理。
    /// 匿名 context（ChannelName == null）接受任何 channelName；
    /// 命名 context 只接受 null/空/相等。
    /// </summary>
    private bool AcceptsChannelName(string? channelName)
    {
        // 匿名 context 接受任何 channelName（向后兼容）
        if (ChannelName is null)
            return true;
        // null/空 → 视为"本通道"
        if (string.IsNullOrEmpty(channelName))
            return true;
        // 精确匹配
        return string.Equals(channelName, ChannelName, StringComparison.Ordinal);
    }
}
