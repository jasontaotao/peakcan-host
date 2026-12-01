using System.IO;
using System.Threading;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core;
using PeakCan.Host.Core.Services;
using PeakCan.Host.Infrastructure.Channel;

namespace PeakCan.Host.App.Services;

/// <summary>
/// Records received CAN frames to disk in ASC or CSV format.
/// Implements <see cref="IFrameSink"/> so the <see cref="ChannelRouter"/>
/// can attach it as a fan-out target.
/// <para>
/// <b>Thread-safety:</b> <see cref="OnFrame"/> is called on the SDK read
/// thread. Frames are enqueued via a bounded
/// <see cref="Channel{T}"/> and drained by a single writer thread, so
/// the read thread never blocks on file I/O. The writer flushes the
/// <see cref="StreamWriter"/> every 1 second (or on stop), keeping
/// data loss under 1 s in the event of a crash.
/// </para>
/// <para>
/// <b>File formats:</b>
/// <list type="bullet">
///   <item><b>ASC</b> — Vector ASCII format, compatible with CANoe/CANalyzer.
///     One line per frame: <c>timestamp channel ID dlc data flags</c>.</item>
///   <item><b>CSV</b> — Simple comma-separated: <c>timestamp,channel,id,dlc,data,flags</c>.</item>
/// </list>
/// </para>
/// <para>
/// <b>Back-pressure:</b> the channel uses
/// <see cref="BoundedChannelFullMode.DropOldest"/> with capacity 8192;
/// if the writer falls behind (slow disk / AV scan), the oldest
/// queued frame is silently dropped and counted in
/// <see cref="FrameDroppedOnFullChannel"/>. Counters are exposed via
/// <see cref="FrameEnqueuedCount"/>, <see cref="FrameCount"/>, and
/// <see cref="FrameDroppedOnFullChannel"/>.
/// </para>
/// </summary>
public sealed partial class RecordService : BackgroundService, IFrameSink
{
    /// <summary>Supported recording formats.</summary>
    public enum RecordFormat
    {
        /// <summary>Vector ASCII format (CANoe/CANalyzer compatible).</summary>
        Asc,
        /// <summary>Comma-separated values.</summary>
        Csv
    }

    /// <summary>Bounded channel capacity; matches the SDK ring buffer budget.</summary>
    private const int FrameChannelCapacity = 8192;

    /// <summary>1 Hz flush cadence; matches the doc-promised behavior.</summary>
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(1);

    private readonly ILogger<RecordService> _logger;
    // v3.5.2 PATCH: hold the factory, not a concrete PeriodicTimer, so
    // unit tests can drive flush ticks deterministically (see
    // FakeTimerFactory in App.Tests). Default ctor wires a real
    // PeriodicTimer-backed factory for production; internal ctor lets
    // tests inject a fake.
    private readonly ITimerFactory _timerFactory;
    private readonly Channel<CanFrame> _frameChannel = Channel.CreateBounded<CanFrame>(
        new BoundedChannelOptions(FrameChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false  // SDK thread + UI thread can both write
        });

    private RecordFormat _format;
    private DateTime _startTime;
    private long _frameEnqueuedCount;
    private long _frameCount;
    private long _frameDroppedOnFullChannel;
    private volatile bool _isRecording;
    private volatile TextWriter? _writer;

    // 2026-09-06 忙等修复（review HIGH）：StopRecordingInner 不再用 Thread.Sleep(1)
    // 轮询计数收敛（UI 线程忙等最多 5s），改为事件驱动——drain task 每写完一帧检查
    // 收敛条件并置位 _drainConverged；停止方 Reset 后等待该信号（有 5s 上限兜底，
    // 覆盖 DropOldest 丢帧导致计数永不收敛的场景）。
    private readonly ManualResetEventSlim _drainConverged = new(initialState: false);
    // Not volatile: every access goes through Volatile.Read/Write (a `volatile`
    // field would yield CS0420 when passed by ref and give false assurance).
    private bool _stopPending;

    // 录制代次：StartRecording 每开新 writer 递增。StopRecordingInner 等待期间若代次
    // 变化（并发 StartRecording 已换 writer），本次停止不得 footer/dispose 新 writer
    // （2026-09-06 review：pre-existing 竞态，一并守卫）。
    private int _recordingGeneration;
    // 语义由 Volatile.Read/Write 提供（volatile 关键字 + Volatile.* 传 ref 会触发 CS0420）。
    private bool _drainConvergedDisposed;

    /// <summary>True when actively recording to a file.</summary>
    public bool IsRecording => _isRecording;

    /// <summary>
    /// 录制开关翻转（含「已录制中再次 StartRecording 导致的重开」）。
    /// 全局测量的记录参与者据此刷新 <c>ActiveChanged</c>，不靠 200 ms 轮询——
    /// 轮询意味着用户按下 Stop 后按钮最多还亮 200 ms，且期间再按一次会重复执行。
    /// <para>
    /// <b>订阅者约束</b>：事件在 <see cref="StartRecording"/> 的 try 块内触发且不隔离异常，
    /// 处理器必须只做轻量转发、不得抛异常——否则会被当成「启动录制失败」并回收 writer。
    /// </para>
    /// </summary>
    public event Action? RecordingStateChanged;

    /// <summary>Number of frames written to disk since the last <see cref="StartRecording"/>.</summary>
    public long FrameCount => Interlocked.Read(ref _frameCount);

    /// <summary>Number of frames enqueued into the channel (including those later dropped).</summary>
    public long FrameEnqueuedCount => Interlocked.Read(ref _frameEnqueuedCount);

    /// <summary>Number of frames the channel refused because it was full (oldest dropped).</summary>
    public long FrameDroppedOnFullChannel => Interlocked.Read(ref _frameDroppedOnFullChannel);

    public RecordService(ILogger<RecordService> logger)
        : this(logger, new PeriodicTimerFactory())
    {
    }

    /// <summary>
    /// v3.5.2 PATCH: internal ctor lets unit tests inject an
    /// <see cref="ITimerFactory"/> (typically a <c>FakeTimerFactory</c>)
    /// so flush-tick tests can advance time deterministically without a
    /// real <see cref="System.Threading.PeriodicTimer"/>. Production DI
    /// uses the public single-arg ctor above, which constructs a real
    /// <see cref="PeriodicTimerFactory"/>.
    /// </summary>
    internal RecordService(ILogger<RecordService> logger, ITimerFactory timerFactory)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timerFactory = timerFactory ?? throw new ArgumentNullException(nameof(timerFactory));
    }

    // === Flow A methods moved to RecordService/Lifecycle.partial.cs (W22 Task 1) ===



    /// <summary>
    /// Writer thread: drain the channel, write each frame, and flush the
    /// <see cref="StreamWriter"/> every 1 second so a crash loses at most
    /// 1 second of recording. Runs for the lifetime of the host (until
    /// <see cref="StopAsync"/> cancels <paramref name="stoppingToken"/>).
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // v3.5.2 PATCH: factory-supplied timer so flush ticks are
        // test-deterministic (FakeTimerFactory.Fire()) when wired by
        // the internal test-only ctor. await using because
        // IPeriodicTimer is IAsyncDisposable (PeriodicTimer dispose is
        // sync but the IAsyncDisposable contract is required of any
        // async-capable timer).
        await using var flushTimer = _timerFactory.CreateTimer(FlushInterval);
        try
        {
            // Drain loop: read frames from the channel and write to disk.
            // ReadAllAsync yields when the channel is empty and returns
            // only when the writer is completed OR the token is canceled.
            // We never complete the channel writer (the channel outlives
            // individual recordings), so this loop only exits on host
            // shutdown via stoppingToken.
            var drainTask = Task.Run(async () =>
            {
                try
                {
                    await foreach (var frame in _frameChannel.Reader.ReadAllAsync(stoppingToken))
                    {
                        try
                        {
                            WriteFrame(frame);
                            Interlocked.Increment(ref _frameCount);
                            // 停止等待方（StopRecordingInner）在等收敛信号：写完一帧后
                            // 检查计数是否追平入队数，追平则置位事件（见 _drainConverged 注释）。
                            if (Volatile.Read(ref _stopPending)
                                && Interlocked.Read(ref _frameCount) >= Interlocked.Read(ref _frameEnqueuedCount))
                            {
                                // Dispose 竞态兜底：宿主关停路径 Dispose 事件时 drain 可能仍在写最后一帧。
                                try { _drainConverged.Set(); }
                                catch (ObjectDisposedException) { /* host shutting down */ }
                            }                        }
                        catch (Exception ex)
                        {
                            // Don't stop recording on a single write failure —
                            // the file might be on a network share that
                            // briefly lost connection.
                            LogFrameWriteFailed(_logger, ex);
                        }
                    }
                }
                catch (OperationCanceledException) { /* shutdown */ }
            }, stoppingToken);

            // Flush loop: timer tick → Flush(). This is the
            // "1 Hz flush" promised by the class doc.
            var flushTask = Task.Run(async () =>
            {
                try
                {
                    while (await flushTimer.WaitForNextTickAsync(stoppingToken))
                    {
                        try { _writer?.Flush(); }
                        catch (Exception ex) { LogFrameWriteFailed(_logger, ex); }
                    }
                }
                catch (OperationCanceledException) { /* shutdown */ }
            }, stoppingToken);

            await Task.WhenAll(drainTask, flushTask);
        }
        catch (OperationCanceledException) { /* shutdown */ }
    }
    // === Flow C methods moved to RecordService/Logging.partial.cs (W22 Task 3) ===
}
