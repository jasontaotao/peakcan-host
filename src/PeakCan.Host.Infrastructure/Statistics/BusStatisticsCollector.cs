using System.Diagnostics;
using PeakCan.HIL.Core;
using PeakCan.Host.Infrastructure.Channel;

namespace PeakCan.Host.Infrastructure.Statistics;

/// <summary>
/// Immutable snapshot of bus statistics at a point in time.
/// <para>
/// Returned by <see cref="BusStatisticsCollector.Snapshot"/> (legacy
/// all-channel aggregate) and <see cref="BusStatisticsCollector.SnapshotChannels"/>
/// (one entry per connected channel). Counts are monotonic per channel bucket;
/// rates are computed over the trailing 1-second window.
/// </para>
/// </summary>
/// <param name="TotalFrames">Total frames observed by this bucket (includes errors).</param>
/// <param name="ErrorFrames">Sub-count of <paramref name="TotalFrames"/> flagged with <see cref="FrameFlags.ErrFrame"/>.</param>
/// <param name="FramesPerSecond">Rolling 1-second window frame rate. Returns <c>0.0</c> when the window is empty.</param>
/// <param name="TotalBytes">Total DLC bytes observed by this bucket.</param>
/// <param name="BytesPerSecond">Rolling 1-second window byte rate. Returns <c>0.0</c> when the window is empty.</param>
/// <param name="BusLoadPercent">Estimated bus load in percent: real bit-budget <c>(frames × overhead bits + DLC bytes × 8) / nominal bitrate</c>, clamped to <c>[0, 100]</c>.</param>
public sealed record BusStatistics(
    long TotalFrames,
    long ErrorFrames,
    double FramesPerSecond,
    long TotalBytes,
    double BytesPerSecond,
    double BusLoadPercent);

/// <summary>
/// 单通道统计快照：通道身份 + 连接代际 + 该通道自己的计数/1 秒窗口/负载。
/// <para>
/// <paramref name="Generation"/> 在每次建立新桶时单调递增（首次出现，或
/// 断线后 <see cref="BusStatisticsCollector.ResetChannel"/> + 重新配置）。
/// 统计界面用它区分“同一通道的新一轮连接”，从而清掉上一轮连接残留的
/// 滚动曲线；总计/错误计数也随新桶从零开始，不跨连接累计。
/// </para>
/// </summary>
/// <param name="Channel">通道身份（在线为设备连接 handle）。</param>
/// <param name="Generation">该通道当前桶的代际号，只增不减。</param>
/// <param name="Statistics">该通道独立的统计快照（自己的波特率分母/窗口/计数）。</param>
public sealed record ChannelBusStatistics(
    ChannelId Channel,
    long Generation,
    BusStatistics Statistics);

/// <summary>
/// <see cref="IFrameSink"/> that accumulates per-frame counters and
/// maintains rolling 1-second windows for FPS / BPS / bus-load metrics.
/// <para>
/// 多通道模型（2026-12-17 修复）：按 <see cref="CanFrame.Channel"/> 分桶，每个
/// 通道拥有独立的累计计数（总帧/错误帧/总字节）、独立的 1 秒滑动窗口和独立
/// 的标称波特率分母。不同速率的总线不能共用分母，也不把一个通道的帧率/负载
/// 加到另一个通道头上；<see cref="SnapshotChannels"/> 是统计界面的生产数据源。
/// </para>
/// <para>
/// <see cref="Snapshot"/> / <see cref="SetBitrate(long)"/> 保留为旧的全通道
/// 聚合兼容口（测试与粗粒度总览用）；生产界面改用 <see cref="SnapshotChannels"/>。
/// </para>
/// <para>
/// Thread-safety: every counter read or write, dictionary mutation and queue
/// mutation happens under a single <c>_gate</c>. <see cref="Snapshot"/> and
/// <see cref="SnapshotChannels"/> are therefore coherent point-in-time views.
/// Safe to call <see cref="OnFrame"/> from any thread (SDK read thread, UI
/// thread, or parallel test producers).
/// </para>
/// <para>
/// <see cref="OnError"/> writes a debug-trace line so the notification is
/// observable on a debugger-attached host (mirroring the ChannelRouter
/// pattern at <c>ChannelRouter.cs:121</c>). The collector itself does not
/// act on errors — it is a downstream consumer, not a failure source.
/// </para>
/// </summary>
public sealed class BusStatisticsCollector : IFrameSink, IMeasurementSink
{
    // Per-channel buckets. Each bucket owns its counters, window and bitrate:
    // frames from different physical buses must never share a denominator or
    // a "bus went silent" window.
    private readonly Dictionary<ChannelId, ChannelState> _channels = new();
    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    // 2026-09-06 设计层 MEDIUM 修复：总线负载从 "fps/80" 启发式改为真实
    // 位预算（见 LoadPercent 文档）。标称波特率默认 1 Mbps（旧启发式的
    // 隐含假设），由连接协调器在每路连接成功时通过 StartChannel 按通道
    // 配置；未显式配置的通道（例如测试直接喂帧）沿用默认值。
    private long _defaultBitrateBps;
    private long _nextGeneration;

    /// <summary>
    /// Construct the collector. <paramref name="nominalBitrateBps"/> is the
    /// default nominal (arbitration-phase) bitrate used as the load
    /// denominator for channels that have not been configured individually.
    /// The default of 1 Mbps matches the legacy assumption so existing callers
    /// see a like-for-like basis.
    /// </summary>
    public BusStatisticsCollector(long nominalBitrateBps = 1_000_000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(nominalBitrateBps, nameof(nominalBitrateBps));
        _defaultBitrateBps = nominalBitrateBps;
    }

    /// <summary>
    /// 旧的全通道兼容口：更新默认标称波特率，并覆盖当前所有已存在桶的分母。
    /// 多通道生产路径改用 <see cref="SetChannelBitrate"/>，按通道独立设置；
    /// 此方法只服务旧单通道调用点/测试。
    /// </summary>
    public void SetBitrate(long nominalBitrateBps)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(nominalBitrateBps, nameof(nominalBitrateBps));
        lock (_gate)
        {
            _defaultBitrateBps = nominalBitrateBps;
            foreach (var state in _channels.Values)
            {
                state.NominalBitrateBps = nominalBitrateBps;
            }
        }
    }

    /// <summary>
    /// 连接成功时的一步配置：在单次加锁内移除旧桶（若有）、创建新代际空桶并
    /// 写入该通道自己的标称波特率。必须在 <c>ChannelRouter.RegisterChannel</c>
    /// 之前调用——注册后读循环立刻可送帧，先注册后重置会把连接瞬间收到的帧清掉；
    /// 单锁完成也避免 1 Hz 快照落在“已重置但尚未设波特率”的中间态。
    /// </summary>
    public void StartChannel(ChannelId channel, long nominalBitrateBps)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(nominalBitrateBps, nameof(nominalBitrateBps));
        lock (_gate)
        {
            _channels.Remove(channel);
            _channels[channel] = new ChannelState(++_nextGeneration, nominalBitrateBps);
        }
    }

    /// <summary>
    /// 为指定通道设置标称波特率（总线负载 % 的位预算分母）。桶不存在时创建
    /// 空桶，使连接后尚未收到帧的通道也能立即出现在统计列表里（0 帧，
    /// 0% 负载）。连接成功路径请用 <see cref="StartChannel"/>（单锁内重置 +
    /// 建新代际 + 写波特率）；本方法供独立调参/测试使用。
    /// </summary>
    public void SetChannelBitrate(ChannelId channel, long nominalBitrateBps)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(nominalBitrateBps, nameof(nominalBitrateBps));
        lock (_gate)
        {
            GetOrCreateStateLocked(channel).NominalBitrateBps = nominalBitrateBps;
        }
    }

    /// <summary>
    /// 清除指定通道的桶（计数、窗口、波特率一并移除）。断开时调用，使统计
    /// 列表不再残留已断开的通道；重连走 <see cref="StartChannel"/>（单锁内
    /// 移除旧桶并创建新代际空桶），新桶获得新的
    /// <see cref="ChannelBusStatistics.Generation"/> 并从零累计。
    /// </summary>
    public void ResetChannel(ChannelId channel)
    {
        lock (_gate)
        {
            _channels.Remove(channel);
        }
    }

    /// <summary>
    /// Records one received frame. MUST NOT throw — the
    /// <see cref="ChannelRouter"/> invariant is that sinks never throw on
    /// <see cref="IFrameSink.OnFrame"/> (see <c>IFrameSink</c> XML doc).
    /// </summary>
    public void OnFrame(CanFrame frame)
    {
        long now = _clock.ElapsedTicks;
        lock (_gate)
        {
            var state = GetOrCreateStateLocked(frame.Channel);
            state.Total++;
            if (frame.IsError)
            {
                state.Errors++;
            }
            state.Bytes += frame.Dlc;
            state.Recent.Enqueue((now, frame.Dlc));
            TrimExpiredLocked(state, now);
        }
    }

    /// <summary>
    /// Surfaces the forwarded exception via <see cref="Debug.WriteLine"/>
    /// for debugger-attached hosts (mirrors <c>ChannelRouter.cs</c>
    /// pattern). The collector does not act on the error — it is purely
    /// informational: the originating sink's failure is the router's
    /// concern, not this collector's.
    /// </summary>
    public void OnError(Exception ex)
    {
        Debug.WriteLine(
            $"[BusStatisticsCollector] forwarded exception (informational, no action taken): {ex.GetType().Name}: {ex.Message}");
    }

    /// <summary>
    /// 旧的全通道聚合兼容快照：总帧/错误帧/字节为各桶求和，FPS/BPS 求和，
    /// 负载为各桶负载之和（clamp 到 [0,100]）。生产统计界面改用
    /// <see cref="SnapshotChannels"/> 按通道展示。
    /// </summary>
    public BusStatistics Snapshot()
    {
        lock (_gate)
        {
            long total = 0;
            long errors = 0;
            long bytes = 0;
            double fps = 0.0;
            double bps = 0.0;
            double load = 0.0;
            long now = _clock.ElapsedTicks;
            foreach (var state in _channels.Values)
            {
                var s = ReadStateLocked(state, now);
                total += s.TotalFrames;
                errors += s.ErrorFrames;
                fps += s.FramesPerSecond;
                bytes += s.TotalBytes;
                bps += s.BytesPerSecond;
                load += s.BusLoadPercent;
            }
            return new BusStatistics(
                total,
                errors,
                fps,
                bytes,
                bps,
                Math.Clamp(load, 0.0, 100.0));
        }
    }

    /// <summary>
    /// 按通道返回当前统计快照（按通道 Handle 升序）。每个通道独立计算自己的
    /// 1 秒窗口（先按当前时间裁剪，静默通道 FPS/负载归零）与自己的波特率
    /// 分母。未连接/已 Reset 的通道不在列表中。
    /// </summary>
    public IReadOnlyList<ChannelBusStatistics> SnapshotChannels()
    {
        lock (_gate)
        {
            long now = _clock.ElapsedTicks;
            var result = new List<ChannelBusStatistics>(_channels.Count);
            foreach (var kv in _channels.OrderBy(kv => kv.Key.Handle))
            {
                result.Add(new ChannelBusStatistics(
                    kv.Key,
                    kv.Value.Generation,
                    ReadStateLocked(kv.Value, now)));
            }
            return result;
        }
    }

    private ChannelState GetOrCreateStateLocked(ChannelId channel)
    {
        if (!_channels.TryGetValue(channel, out var state))
        {
            state = new ChannelState(++_nextGeneration, _defaultBitrateBps);
            _channels[channel] = state;
        }
        return state;
    }

    private BusStatistics ReadStateLocked(ChannelState state, long now)
    {
        TrimExpiredLocked(state, now);
        int count = state.Recent.Count;
        long bytesInWindow = 0L;
        foreach (var entry in state.Recent)
        {
            bytesInWindow += entry.Bytes;
        }

        // windowSeconds is a fixed 1.0 whenever the window has any
        // entries: the trim loop guarantees every retained frame is within
        // 1 second of the snapshot time. Snapshot also trims by "now" so a
        // silent channel decays to 0 fps / 0% instead of freezing at the
        // last burst rate forever.
        double windowSeconds = count > 0 ? 1.0 : 0.0;
        double fps = windowSeconds > 0.0 ? count / windowSeconds : 0.0;
        double bps = windowSeconds > 0.0 ? bytesInWindow / windowSeconds : 0.0;

        return new BusStatistics(
            state.Total,
            state.Errors,
            fps,
            state.Bytes,
            bps,
            LoadPercent(count, bytesInWindow, state.NominalBitrateBps));
    }

    private static void TrimExpiredLocked(ChannelState state, long now)
    {
        while (state.Recent.Count > 0
               && now - state.Recent.Peek().Ticks > OneSecondTicks)
        {
            state.Recent.Dequeue();
        }
    }

    private sealed class ChannelState
    {
        public ChannelState(long generation, long nominalBitrateBps)
        {
            Generation = generation;
            NominalBitrateBps = nominalBitrateBps;
        }

        public long Generation { get; }
        public long NominalBitrateBps { get; set; }
        public long Total;
        public long Errors;
        public long Bytes;
        public Queue<(long Ticks, int Bytes)> Recent { get; } = new();
    }

    /// <summary>
    /// Fixed per-frame overhead estimate, in bits, for a standard CAN
    /// frame at the nominal (arbitration) bitrate: ~47 base bits
    /// (SOF + arbitration + control + CRC + ACK + EOF + IFS) plus a
    /// bit-stuffing margin. Deliberately conservative — the goal is an
    /// honest ±20%-class estimate, not bus-analyzer precision.
    /// </summary>
    private const int FrameOverheadBits = 64;

    /// <summary>
    /// One second expressed in <see cref="Stopwatch.ElapsedTicks"/> units.
    /// Stopwatch tick frequency is not guaranteed to equal
    /// <see cref="TimeSpan.TicksPerSecond"/> (10,000,000) on every platform,
    /// so the rolling window must compare against Stopwatch.Frequency itself.
    /// </summary>
    private static readonly long OneSecondTicks = Stopwatch.Frequency;

    /// <summary>
    /// Real bit-budget bus load: <c>(frames × overhead + DLC bytes × 8) /
    /// nominal bitrate × 100</c>, clamped to <c>[0, 100]</c>.
    /// <para>
    /// 2026-09-06 设计层 MEDIUM 修复：替换旧的 <c>fps / 80</c> 启发式
    ///（其文档自认 CAN FD 低估、500 kbps 高估、固定 8 字节 DLC——
    /// 即显示值不可信）。新公式使用窗口内的真实 DLC 字节数 + 固定帧
    /// 开销估计，除以该通道自己的标称波特率。
    /// </para>
    /// <para>
    /// <b>Caveats:</b>
    /// <list type="bullet">
    ///   <item>CAN FD：数据段以更高数据相位速率传输，按标称速率折算会
    ///   高估负载（方向与旧启发式相反，但同样存在）；FD 帧的固定开销
    ///   也更高（EGA/CRC/动态填充）。按标称速率归一是有意的保守口径。</item>
    ///   <item>错误帧 payload 为 0 字节，按最小帧计 64 开销位进入位预算
    ///（其真实长度协议未定义）；总帧数/FPS 口径不变。</item>
    /// </list>
    /// </para>
    /// </summary>
    private static double LoadPercent(int framesInWindow, long bytesInWindow, long nominalBitrateBps)
    {
        var bits = (long)framesInWindow * FrameOverheadBits + bytesInWindow * 8;
        return Math.Clamp(bits * 100.0 / nominalBitrateBps, 0.0, 100.0);
    }
}
