using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.ViewModels;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Infrastructure.Channel;

namespace PeakCan.Host.App.Services;

/// <summary>
/// Consumes raw <see cref="CanFrame"/>s on the SDK read thread
/// (via <see cref="IFrameSink.OnFrame"/>) and runs the DBC lookup +
/// signal decode on its own worker thread, offloading work that
/// previously ran inline on the read loop.
/// <para>
/// <b>Why a service?</b> the SDK read loop must stay non-blocking at
/// ~8 000 fps; any per-frame dictionary lookup + signal-decode +
/// collection mutation budget eats into that. The offload path uses a
/// bounded <see cref="Channel{T}"/> with <see cref="BoundedChannelFullMode.DropOldest"/>
/// so back-pressure is bounded — if the worker falls behind, oldest
/// frames are dropped rather than ballooning memory.
/// </para>
/// <para>
/// <b>Lifecycle:</b> the service implements both <see cref="IFrameSink"/>
/// (for the SDK-thread <see cref="OnFrame"/> call) and
/// <see cref="BackgroundService"/> (so <see cref="PeakCan.Host.App.Composition.SinkWiringService"/> can
/// attach it to the <c>ChannelRouter</c> and so the worker
/// thread starts on <see cref="BackgroundService.StartAsync"/>).
/// </para>
/// </summary>
public sealed partial class DbcDecodeBackgroundService : BackgroundService, IFrameSink, IMeasurementSink
{
    /// <summary>Bounded capacity; matches TraceService's drop semantics.</summary>
    private const int DecodeQueueCapacity = 10_000;

    private readonly DbcService _dbc;
    private readonly SignalViewModel _signalVm;
    private readonly Trace.TraceInstanceHub _hub;
    private readonly LiveFrameSlot _liveSlot;
    private readonly IConnectedChannelsSource? _connectedChannels;
    private long _lastEpoch;
    private readonly ILogger<DbcDecodeBackgroundService> _logger;
    private readonly Channel<QueuedFrame> _queue = Channel.CreateBounded<QueuedFrame>(
        new BoundedChannelOptions(DecodeQueueCapacity) { FullMode = BoundedChannelFullMode.DropOldest });

    private readonly record struct QueuedFrame(CanFrame Frame, long Epoch, DbcDocument? Document);
    private readonly object _decodeGate = new();

    /// <summary>待回填解码文本的硬上限：UI 严重落后时丢弃新结果，不再占内存。</summary>
    private const int MaxPendingDecodedWrites = 20_000;

    // key 是行引用（TraceEntry 未重写 Equals → 引用相等）。用字典缓冲而不是
    // 每帧一次 Dispatcher.InvokeAsync：8 kfps 就是 8 000 次/秒投递，Dispatcher
    // 队列无界积压 → 内存持续上涨。v1.2.3 在 SignalViewModel 修过同类问题，
    // trace 回填这条支路当时漏了。
    private readonly System.Collections.Concurrent.ConcurrentDictionary<TraceEntry, (string Text, DbcDocument? Document)> _pendingDecoded = new();
    private long _droppedDecodedWrites;

    /// <summary>测试接缝：关闭自动 UI flush，让测试手动驱动 drain。</summary>
    internal bool FlushTimerEnabled { get; set; } = true;

    /// <summary>测试接缝：待回填条目数。</summary>
    internal int PendingDecodedCount => _pendingDecoded.Count;

    /// <summary>测试接缝：因缓冲满被丢弃的回填条数。</summary>
    internal long DroppedDecodedWrites => Interlocked.Read(ref _droppedDecodedWrites);

    /// <summary>
    /// UI 线程调用：立即把缓冲里的解码文本写回行。导出等"需要立刻拿到最新
    /// 解码结果"的场景用它，否则最多落后一个 33ms 窗口。
    /// </summary>
    public void FlushPendingDecoded()
    {
        // 必须 UI 线程调用：Decoded 的 setter 会触发 INPC，跨线程会被 WPF
        // 绑定层拒绝。当前调用方（导出、33ms 定时器经 RunOnUiPost）都在 UI 线程。
        System.Diagnostics.Debug.Assert(
            System.Windows.Application.Current?.Dispatcher.CheckAccess() ?? true,
            "FlushPendingDecoded must run on the WPF UI thread");
        DrainPendingDecoded();
    }

    /// <summary>测试接缝：同步执行一次 UI 侧回填。</summary>
    internal void DrainPendingDecodedForTest() => FlushPendingDecoded();

    /// <summary>测试接缝：直接入队一条回填结果（验证有界性）。</summary>
    internal void EnqueueDecodedForTest(TraceEntry entry, string decoded)
        => EnqueueDecoded(entry, decoded, _dbc.ResolveLive(entry.Channel.Handle));

    public DbcDecodeBackgroundService(
        DbcService dbc,
        SignalViewModel signalVm,
        Trace.TraceInstanceHub hub,
        LiveFrameSlot liveSlot,
        ILogger<DbcDecodeBackgroundService> logger,
        IConnectedChannelsSource? connectedChannels = null)
    {
        _dbc = dbc ?? throw new ArgumentNullException(nameof(dbc));
        _signalVm = signalVm ?? throw new ArgumentNullException(nameof(signalVm));
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        _liveSlot = liveSlot ?? throw new ArgumentNullException(nameof(liveSlot));
        _connectedChannels = connectedChannels;
        _lastEpoch = connectedChannels?.Epoch ?? 0;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _signalVm.SetDbcService(dbc);
        if (_connectedChannels is not null)
        {
            _connectedChannels.Changed += OnConnectedChannelsChanged;
            _dbc.LiveChannels.SetChannels(_connectedChannels.Current.Select(c => c.Handle));
        }
        _dbc.LiveChannels.Changed += OnLiveDbcChanged;

        // 导出前先把缓冲里的解码结果落地，否则 CSV 的 Decoded 列会缺最近
        // 一个 33ms 窗口。2c：pending 按 TraceEntry 引用全局存放、与实例无关，
        // 所以 flush 是**全局的**（§3.2 方案 B）——hub 把它接给每个实例。
        _hub.SetDecodedFlush(FlushPendingDecoded);
    }

    /// <summary>
    /// 单实例便利构造（既有测试与单 VM 调用点）：包一个只含该 VM 的 hub。
    /// 生产走 <see cref="DbcDecodeBackgroundService(DbcService, SignalViewModel,
    /// Trace.TraceInstanceHub, LiveFrameSlot, ILogger{DbcDecodeBackgroundService})"/>。
    /// </summary>
    public DbcDecodeBackgroundService(
        DbcService dbc,
        SignalViewModel signalVm,
        TraceViewModel traceVm,
        LiveFrameSlot liveSlot,
        ILogger<DbcDecodeBackgroundService> logger,
        IConnectedChannelsSource? connectedChannels = null)
        : this(dbc, signalVm,
               Trace.TraceInstanceHub.ForSingle(
                   traceVm ?? throw new ArgumentNullException(nameof(traceVm))),
               liveSlot, logger, connectedChannels)
    {
    }

    /// <summary>
    /// SDK-thread entrypoint. Non-blocking: enqueues into the bounded
    /// channel. If the worker is behind, the oldest frame is silently
    /// dropped (consistent with TraceService's policy).
    /// </summary>
    public void OnFrame(CanFrame frame)
        => _queue.Writer.TryWrite(new QueuedFrame(frame, _connectedChannels?.Epoch ?? _liveSlot.Epoch,
            _dbc.ResolveLive(frame.Channel.Handle)));

    private void OnLiveDbcChanged(ushort? channel)
    {
        if (channel is not { } id) return;
        lock (_decodeGate)
        {
            _signalVm.ResetChannel(id);
            _liveSlot.ClearChannel(id);
        }
    }

    private void OnConnectedChannelsChanged()
    {
        if (_connectedChannels is null) return;
        var epoch = _connectedChannels.Epoch;
        _dbc.LiveChannels.SetChannels(_connectedChannels.Current.Select(c => c.Handle), reset: epoch != _lastEpoch);
        if (epoch == _lastEpoch) return;
        _lastEpoch = epoch;
        // 连接代际真正变化（断开/目标切换）：清上一轮旧值并推进 slot epoch；
        // 队列里上一轮帧由 epoch 比较丢弃。
        _signalVm.Reset();
        _liveSlot.ClearAndAdvanceEpoch();
    }

    public override void Dispose()
    {
        _dbc.LiveChannels.Changed -= OnLiveDbcChanged;
        if (_connectedChannels is not null)
            _connectedChannels.Changed -= OnConnectedChannelsChanged;
        base.Dispose();
    }

    /// <summary>Sink-isolation hook — logs via ILogger. Debug.WriteLine stripped in Release builds; ILogger is not.</summary>
    public void OnError(Exception ex)
    {
        LogSinkError(_logger, ex, nameof(DbcDecodeBackgroundService));
    }

    /// <summary>
    /// Worker loop: drain the queue and run the DBC decode on this
    /// service's thread. <see cref="SignalViewModel.ApplyFrame"/>
    /// marshals the resulting collection mutation to the WPF UI thread.
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 33ms 批量回填：每帧一次 UI 投递 → worker 只入队、≤30 次/秒统一应用。
        System.Threading.Timer? flushTimer = FlushTimerEnabled
            ? new System.Threading.Timer(
                _ => ((Action)DrainPendingDecoded).RunOnUiPost(),
                state: null,
                dueTime: TimeSpan.FromMilliseconds(33),
                period: TimeSpan.FromMilliseconds(33))
            : null;

        try
        {
            while (await _queue.Reader.WaitToReadAsync(stoppingToken))
            {
                while (_queue.Reader.TryRead(out var queued))
                {
                    if (_connectedChannels is not null && queued.Epoch != _connectedChannels.Epoch)
                        continue;
                    var frame = queued.Frame;
                    var doc = queued.Document;
                    if (doc is null || !ReferenceEquals(doc, _dbc.ResolveLive(frame.Channel.Handle))) continue;
                    // PEAK's CanId.Raw carries the pure 11/29-bit
                    // identifier (bit 31 = 0, enforced by CanId ctor
                    // validation), while DbcDocument.MessagesById is keyed
                    // by the IDE-merged 32-bit ID (bit 31 set for Extended,
                    // same domain as Message.Id). Merge before the lookup —
                    // without this, every Extended frame misses and
                    // SignalViewModel stays empty for any extended-ID DBC.
                    //
                    // The bare-ID probe is a defensive fallback only: it
                    // keeps decoding if a caller hands us a document whose
                    // keys were built by an older/foreign convention.
                    //
                    // NOTE: the scripting API
                    // (Scripting/CanApi.cs:217 _messageCallbacks lookup)
                    // keys its *own* callback dictionary by raw ID because
                    // script authors pass int literals; that is unrelated
                    // to MessagesById.
                    var lookupId = frame.Id.IsExtended
                        ? frame.Id.Raw | 0x80000000u
                        : frame.Id.Raw;
                    var found = doc.MessagesById.TryGetValue(lookupId, out var msg);
                    // 裸键回退只对「旧式裸键文档」启用（扩展报文的合并键不在
                    // 字典里）。否则：DBC 只有标准 0x100、总线上来一帧扩展
                    // 0x100 时，回退会拿标准报文的信号表去解扩展帧，显示出
                    // 看似有效但属于另一条报文的值。
                    if (!found && lookupId != frame.Id.Raw && UsesBareExtendedKeys(doc))
                        found = doc.MessagesById.TryGetValue(frame.Id.Raw, out msg);
                    if (!found || msg is null) continue;
                    // 换库与旧帧写入互斥，避免重置表格后又收到上一份定义的结果。
                    lock (_decodeGate)
                    {
                        if ((_connectedChannels is not null && queued.Epoch != _connectedChannels.Epoch)
                            || !ReferenceEquals(doc, _dbc.ResolveLive(frame.Channel.Handle))) continue;
                        _signalVm.ApplyFrame(frame, msg);
                        _liveSlot.Publish(frame.Channel, msg.Id, frame.Data.Span, queued.Epoch);
                    }

                    // v1.2.11 PATCH Item 2 fan-out: if a TraceEntry is
                    // awaiting DBC decode for this frame, fill its Decoded
                    // string. The lookup key matches the (IdRaw,
                    // TimestampMicroseconds, ChannelHandle) tuple that
                    // TraceViewModel.AppendBatchAsync registered — pure ID
                    // without IDE-merge, since that's what was registered.
                    var pendingKey = new TraceEntryKey(
                        frame.Id.Raw,
                        frame.Timestamp.TotalMicroseconds,
                        frame.Channel.Handle);
                    // 2c §3.2「一次、分发」：解码只算一次（CPU 热点），结果分发给
                    // **所有**持有该 key 的实例，不得「首个 sink 命中即停」。
                    // TryCompletePending 原子出列，所以同一实例的同一行不会被回填两次。
                    var decoded = FormatDecoded(msg, frame);
                    // worker 只入队；UI 侧 33ms 定时批量写回并触发 INPC。
                    // 此前是每帧一次 RunOnUiPost（8 kfps → 8 000 次/秒），
                    // Dispatcher 队列无界积压，内存和响应一起恶化。
                    _hub.CompletePendingForAll(pendingKey, entry => EnqueueDecoded(entry, decoded, doc));
                }
            }
        }
        catch (OperationCanceledException) { /* expected on shutdown */ }
        finally
        {
            flushTimer?.Dispose();
            // LOW fix: complete the writer on shutdown. Without this,
            // OnFrame can still write to the channel after the worker
            // exits, violating the Channel contract. TryWrite succeeds
            // silently but the data is never consumed.
            _queue.Writer.TryComplete();
        }
    }

    /// <summary>
    /// 是否为「旧式裸键文档」：存在扩展报文，但它的合并键不在
    /// <c>MessagesById</c> 里。只有这种文档才允许用裸 29 位 ID 回退查表，
    /// 否则会把扩展帧错配到同数值的标准报文。判定只在扩展帧未命中时
    /// 执行（8kfps 下几乎不会触发），成本可接受。
    /// </summary>
    private static bool UsesBareExtendedKeys(DbcDocument doc)
    {
        foreach (var message in doc.Messages)
        {
            if ((message.Id & 0x80000000u) != 0 && !doc.MessagesById.ContainsKey(message.Id))
                return true;
        }
        return false;
    }

    /// <summary>
    /// worker 线程调用：只入队，不碰 UI、不碰行属性。已经离开表格的行不再
    /// 保留引用；缓冲达到上限时丢弃新结果（计数可见），保证内存有界。
    /// </summary>
    private void EnqueueDecoded(TraceEntry entry, string decoded, DbcDocument? document)
    {
        if (entry.IsEvicted) return;

        if (_pendingDecoded.Count >= MaxPendingDecodedWrites)
        {
            // 有丢弃必须可见（对齐 TraceService 的限频计数模式）。
            var dropped = Interlocked.Increment(ref _droppedDecodedWrites);
            if (dropped % 100 == 1) LogDecodedWritesDropped(_logger, dropped);
            return;
        }

        _pendingDecoded[entry] = (decoded, document);
    }

    /// <summary>
    /// UI 线程执行：把积压的解码文本一次性写回行（触发一次 INPC 由
    /// <see cref="TraceEntry.Decoded"/> 的 setter 负责）。取出即移除引用；
    /// 已淘汰的行跳过，不为已经不存在的行发通知。
    /// </summary>
    private void DrainPendingDecoded()
    {
        if (_pendingDecoded.IsEmpty) return;

        foreach (var pair in _pendingDecoded)
        {
            if (!_pendingDecoded.TryRemove(pair.Key, out var decoded)) continue;
            if (pair.Key.IsEvicted) continue;
            if (ReferenceEquals(decoded.Document, _dbc.ResolveLive(pair.Key.Channel.Handle)))
                pair.Key.Decoded = decoded.Text;
        }
    }

    /// <summary>
    /// v1.2.11 PATCH Item 2: format a DBC message's decoded signals as
    /// "Name=Value, Name=Value, ...". Uses invariant culture so the
    /// Trace Decoded column reads consistently across locales.
    /// </summary>
    internal static string FormatDecoded(Message msg, CanFrame frame)
        => FormatDecoded(msg, frame.Data.Span);

    /// <summary>
    /// 解码共享入口：离线原始帧表（ReplayFrame）与在线 Trace（CanFrame）走同一份
    /// 格式化逻辑，避免两套口径。调用方负责先判断数据长度是否足够——短数据交给
    /// SignalDecoder 会按 0 补齐并造出假值。
    /// </summary>
    internal static string FormatDecoded(Message msg, ReadOnlySpan<byte> data)
    {
        if (msg.Signals.Count == 0) return string.Empty;
        var parts = new List<string>(msg.Signals.Count);
        foreach (var signal in msg.Signals)
        {
            var value = SignalDecoder.Decode(data, signal);
            // G format keeps doubles compact (no trailing zeros); InvariantCulture
            // prevents de-DE locale from emitting "0,42" with a comma.
            parts.Add($"{signal.Name}={value.ToString("G", System.Globalization.CultureInfo.InvariantCulture)}");
        }
        return string.Join(", ", parts);
    }

    // v1.2.12 PATCH Item 11: sink OnError → ILogger. The previous
    // Debug.WriteLine was stripped in Release builds, leaving production
    // with no record of forwarded errors. EventId 6002.
    [LoggerMessage(EventId = 6002, Level = LogLevel.Warning, Message = "{Service} OnError forwarded")]
    private static partial void LogSinkError(ILogger logger, Exception ex, string service);

    [LoggerMessage(EventId = 6003, Level = LogLevel.Warning,
        Message = "Decoded write buffer full; {Dropped} writes dropped since startup")]
    private static partial void LogDecodedWritesDropped(ILogger logger, long dropped);
}
