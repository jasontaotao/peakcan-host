using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.HIL.Core.J1939;
using PeakCan.Host.App.Models;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core.J1939;
using PeakCan.Host.Core.Services;

namespace PeakCan.Host.App.Services.Transmit;

/// <summary>一次「发送」操作的总结果。</summary>
public sealed record TransmitRunResult(int SentCount, int FailureCount, int IterationsCompleted);

/// <summary>单行完成事件载荷。</summary>
public sealed record TransmitRowResult(TransmitRow Row, bool Ok, string? Error, long Generation);

/// <summary>
/// 发送列表的执行器：把行翻译成帧或 TP 会话并发出。
/// <para>
/// 执行器只产出结果事件，不持有可观察 UI 状态——计数与 LastError 写回行，
/// 由 VM 通过 <see cref="RowCompleted"/> 感知。
/// </para>
/// </summary>
public sealed partial class TransmitExecutor : IDisposable, IAsyncDisposable
{
    private readonly SendService _send;
    private readonly DbcEncodeService _encoder;
    private readonly DbcService _dbc;
    private readonly J1939TpLayer _tp;
    private readonly ITimerFactory _timerFactory;
    private readonly ILogger<TransmitExecutor> _logger;
    private readonly Func<long>? _rejectedCount;
    private readonly object _gate = new();
    private readonly Dictionary<TransmitRow, ICyclicTimer> _cyclicTimers = new();
    private readonly Dictionary<TransmitRow, Task> _inFlight = new();
    private readonly HashSet<string> _cyclicTpKeys = new(StringComparer.Ordinal);
    // 每行自己的代际：一次运行的结果只对「当前仍属该行」的世代有效。
    // 用全局单一计数器会让后启动的行把先前行的结果全部作废。
    private readonly ConcurrentDictionary<TransmitRow, long> _rowGeneration = new();
    private CancellationTokenSource? _runCts;
    private long _generation;

    public TransmitExecutor(
        SendService send,
        DbcEncodeService encoder,
        DbcService dbc,
        J1939TpLayer tp,
        ITimerFactory timerFactory,
        ILogger<TransmitExecutor> logger,
        Func<long>? rejectedCountProvider = null)
    {
        _send = send ?? throw new ArgumentNullException(nameof(send));
        _encoder = encoder ?? throw new ArgumentNullException(nameof(encoder));
        _dbc = dbc ?? throw new ArgumentNullException(nameof(dbc));
        _tp = tp ?? throw new ArgumentNullException(nameof(tp));
        _timerFactory = timerFactory ?? throw new ArgumentNullException(nameof(timerFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _rejectedCount = rejectedCountProvider;
    }

    public event EventHandler<TransmitRowResult>? RowCompleted;
    public event EventHandler? BusyStateChanged;

    public bool IsRunning { get; private set; }
    public bool IsCyclicRunning { get; private set; }
    public bool IsBusy => IsRunning || IsCyclicRunning;

    /// <summary>外部统计的拒绝计数（如写闸门），供 VM 展示。</summary>
    public long RejectedCount => _rejectedCount?.Invoke() ?? 0;

    public async Task<TransmitRunResult> SendOnceAsync(
        IReadOnlyList<TransmitRow> rows, TransmitRunMode mode,
        int delayMs, int iterations, IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentOutOfRangeException.ThrowIfLessThan(iterations, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(delayMs);

        var gen = Interlocked.Increment(ref _generation);
        lock (_gate)
        {
            if (IsRunning) throw new InvalidOperationException("已有一次性发送任务在运行");
            SetRunning(true);
        }

        foreach (var row in rows) _rowGeneration[row] = gen;
        // TP 同键在启动前静态判定：并发帧交互时序不可预测，发送后再仲裁就晚了。
        var tpConflicts = TransmitRequestBuilder.FindDuplicateTpRows(rows);

        _runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _runCts.Token;
        var sent = 0;
        var failed = 0;
        var completedIterations = 0;

        try
        {
            for (var iteration = 0; iteration < iterations; iteration++)
            {
                token.ThrowIfCancellationRequested();
                if (mode == TransmitRunMode.Concurrent)
                {
                    var tasks = rows.Select(row => SendRowOnceAsync(row, gen, tpConflicts, token)).ToArray();
                    var results = await Task.WhenAll(tasks).ConfigureAwait(false);
                    sent += results.Count(ok => ok);
                    failed += results.Count(ok => !ok);
                }
                else
                {
                    for (var i = 0; i < rows.Count; i++)
                    {
                        if (i > 0 && delayMs > 0)
                            await Task.Delay(delayMs, token).ConfigureAwait(false);
                        var ok = await SendRowOnceAsync(rows[i], gen, tpConflicts, token).ConfigureAwait(false);
                        if (ok) sent++; else failed++;
                    }
                }

                completedIterations++;
                progress?.Report(sent + failed);
            }
        }
        finally
        {
            _runCts?.Dispose();
            _runCts = null;
            SetRunning(false);
        }

        return new TransmitRunResult(sent, failed, completedIterations);
    }

    private async Task<bool> SendRowOnceAsync(
        TransmitRow row, long gen,
        IReadOnlyDictionary<TransmitRow, string>? tpConflicts,
        CancellationToken ct)
    {
        if (tpConflicts is not null && tpConflicts.TryGetValue(row, out var conflictKey))
        {
            Report(row, false, $"J1939 TP 目标重复，已拒绝并发（{conflictKey}）", gen);
            return false;
        }

        var request = TransmitRequestBuilder.Build(row, _dbc, _encoder);
        if (!request.IsSuccess)
        {
            Report(row, false, request.Error, gen);
            return false;
        }

        if (request.J1939 is { } spec)
        {
            var result = await SendTpAsync(row, spec, ct).ConfigureAwait(false);
            Report(row, result.Ok, result.Error, gen);
            return result.Ok;
        }

        if (row.Channel is { } channel && !_send.IsChannelAvailable(channel))
        {
            Report(row, false, $"通道不可用：{channel}", gen);
            return false;
        }

        try
        {
            // CanFrame 是 readonly record struct，Frame 是 Nullable<CanFrame>。
            var frame = request.Frame!.Value;
            var result = row.Channel is { } cid
                ? await _send.SendAsync(frame, cid, ct).ConfigureAwait(false)
                : await _send.SendAsync(frame, ct).ConfigureAwait(false);
            Report(row, result.IsSuccess, result.IsSuccess ? null : $"{result.Error!.Code} {result.Error.Message}", gen);
            return result.IsSuccess;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Transmit row failed");
            Report(row, false, ex.Message, gen);
            return false;
        }
    }

    private async Task<(bool Ok, string? Error)> SendTpAsync(
        TransmitRow row, J1939TransmitSpec spec, CancellationToken ct)
    {
        switch (spec.Mode)
        {
            case TpMode.Single:
                // 单帧走 SendService，保留行通道。
                if (row.Channel is { } channel && !_send.IsChannelAvailable(channel))
                    return (false, $"通道不可用：{channel}");
                var frame = new CanFrame(
                    new CanId(J1939Id.Compose(spec.Priority, spec.Pgn, spec.Sa, spec.Da), FrameFormat.Extended),
                    spec.Payload, FrameFlags.None, ChannelId.None, default);
                var r = row.Channel is { } cid
                    ? await _send.SendAsync(frame, cid, ct).ConfigureAwait(false)
                    : await _send.SendAsync(frame, ct).ConfigureAwait(false);
                return (r.IsSuccess, r.IsSuccess ? null : r.Error!.Message);
            case TpMode.Bam:
                var bam = await _tp.SendBamAsync(spec.Pgn, spec.Priority, spec.Sa, spec.Payload, ct)
                    .ConfigureAwait(false);
                return (bam.IsSuccess, bam.IsSuccess ? null : bam.Error!.Message);
            case TpMode.RtsCts:
                var rts = await _tp.SendRtsCtsAsync(
                    spec.Pgn, spec.Priority, spec.Sa, spec.Da!.Value, spec.Payload, ct).ConfigureAwait(false);
                return (rts.IsSuccess, rts.IsSuccess ? null : rts.Error!.Message);
            default:
                return (false, $"未知 J1939 模式：{spec.Mode}");
        }
    }

    internal void Report(TransmitRow row, bool ok, string? error, long generation)
    {
        // 该行当前的有效代际不匹配 → 结果来自已停止 / 已重开的旧任务，丢弃。
        if (!_rowGeneration.TryGetValue(row, out var current) || current != generation) return;
        ((Action)(() =>
        {
            if (ok) row.SuccessCount++;
            else row.FailureCount++;
            row.LastError = error;
            RowCompleted?.Invoke(this, new TransmitRowResult(row, ok, error, generation));
        })).RunOnUiPost();
    }

    // ================= 周期发送 =================

    /// <summary>为所有 <see cref="TransmitRow.PeriodMs"/> &gt; 0 的行各起一个定时器。</summary>
    public void StartCyclic(IReadOnlyList<TransmitRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        foreach (var row in rows)
        {
            if (row.PeriodMs > 0) StartCyclicCore(row);
        }
    }

    public void StartCyclic(TransmitRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        StartCyclicCore(row);
    }

    private void StartCyclicCore(TransmitRow row)
    {
        if (row.PeriodMs <= 0) return;
        if (row.PeriodMs > 60_000)
        {
            // spec §4：周期范围 1–60000 ms。超范围直接拒绝，不让定时器按越界值跑。
            row.LastError = $"周期 {row.PeriodMs} ms 超出 1–60000 ms 范围";
            row.FailureCount++;
            BusyStateChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        lock (_gate)
        {
            if (_cyclicTimers.ContainsKey(row)) return;

            var key = TransmitRequestBuilder.TpKey(row);
            if (key is not null && !_cyclicTpKeys.Add(key))
            {
                // 同一 TP 目标已有周期会话：拒绝启动，不留一个永远失败的定时器。
                row.LastError = $"J1939 TP 目标重复，已拒绝并发（{key}）";
                row.FailureCount++;
                BusyStateChanged?.Invoke(this, EventArgs.Empty);
                return;
            }

            row.SuccessCount = 0;
            row.FailureCount = 0;
            var gen = Interlocked.Increment(ref _generation);
            _rowGeneration[row] = gen;
            var timer = _timerFactory.CreateCyclicTimer(
                _ => _ = TickAsync(row, gen), null,
                TimeSpan.FromMilliseconds(row.PeriodMs));
            _cyclicTimers[row] = timer;
            IsCyclicRunning = true;
        }

        BusyStateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 一次 tick：每行最多一个在途发送。数据（ID/hex/信号值）在发送时读取，
    /// 因此运行中改值下一拍即生效（spec §0）。
    /// </summary>
    private async Task TickAsync(TransmitRow row, long gen)
    {
        Task task;
        lock (_gate)
        {
            if (_inFlight.ContainsKey(row)) return; // 行级 in-flight 闸
            task = SendRowOnceAsync(row, gen, tpConflicts: null, CancellationToken.None);
            _inFlight[row] = task;
        }

        try { await task.ConfigureAwait(false); }
        finally { lock (_gate) _inFlight.Remove(row); }
    }

    /// <param name="row">null = 停止全部行。</param>
    public async Task StopCyclicAsync(TransmitRow? row, CancellationToken ct)
    {
        Task[] pending;
        lock (_gate)
        {
            if (row is null)
            {
                foreach (var kv in _cyclicTimers)
                {
                    kv.Value.Dispose();
                    Invalidate(kv.Key);
                }
                _cyclicTimers.Clear();
                _cyclicTpKeys.Clear();
                pending = _inFlight.Values.ToArray();
            }
            else
            {
                if (_cyclicTimers.Remove(row, out var timer)) timer.Dispose();
                Invalidate(row);
                pending = _inFlight.TryGetValue(row, out var task) ? [task] : [];
            }

            IsCyclicRunning = _cyclicTimers.Count > 0;
        }

        BusyStateChanged?.Invoke(this, EventArgs.Empty);
        await WaitForInFlightAsync(pending, ct).ConfigureAwait(false);
    }

    public async Task StopAllAndWaitAsync(CancellationToken ct)
    {
        _runCts?.Cancel();
        await StopCyclicAsync(null, ct).ConfigureAwait(false);
    }

    /// <summary>停止后让该行的在途结果作废，并释放其 TP 键。</summary>
    private void Invalidate(TransmitRow row)
    {
        _rowGeneration.TryRemove(row, out _);
        var key = TransmitRequestBuilder.TpKey(row);
        if (key is not null) _cyclicTpKeys.Remove(key);
    }

    private async Task WaitForInFlightAsync(Task[] pending, CancellationToken ct)
    {
        if (pending.Length == 0) return;

        // 停止本身已经生效（定时器已 Dispose、代际已失效）；这里只等收尾帧写完。
        // 超时不是错误：写接口可能卡在驱动层，活动真值由测量协调器停后复核。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await Task.WhenAll(pending).WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Transmit cyclic stop timed out; in-flight send may still be finishing");
        }
    }

    private void SetRunning(bool value)
    {
        IsRunning = value;
        BusyStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => StopAllCore();

    public ValueTask DisposeAsync()
    {
        StopAllCore();
        return ValueTask.CompletedTask;
    }

    private void StopAllCore()
    {
        _runCts?.Cancel();
        lock (_gate)
        {
            foreach (var kv in _cyclicTimers)
            {
                kv.Value.Dispose();
                Invalidate(kv.Key);
            }
            _cyclicTimers.Clear();
            _cyclicTpKeys.Clear();
            IsCyclicRunning = false;
        }
    }
}
