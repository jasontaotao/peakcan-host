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
using PeakCan.Host.Core;
using PeakCan.Host.Core.J1939;
using PeakCan.Host.Core.Services;

namespace PeakCan.Host.App.Services.Transmit;

public enum TransmitRowOutcome
{
    Failed,
    Queued,
    Confirmed,
}

/// <summary>一次「发送」操作的总结果。</summary>
public sealed record TransmitRunResult(
    int SentCount, int FailureCount, int IterationsCompleted, int ConfirmedCount = 0);

/// <summary>单行完成事件载荷。</summary>
public sealed record TransmitRowResult(
    TransmitRow Row, bool Ok, string? Error, long Generation, TransmitRowOutcome Outcome);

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
    // 一次性运行期间占用的 TP 键：周期启动要避让它们，否则同一 BAM (PGN,SA)
    // 的两条会话会在总线上交错。
    private readonly HashSet<string> _oneShotTpKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<TransmitRow, CancellationTokenSource> _cyclicCts = new();
    // 每行自己的代际：周期结果只对「当前仍属该行」的世代有效。
    // 用全局单一计数器会让后启动的行把先前行的结果全部作废。
    private readonly ConcurrentDictionary<TransmitRow, long> _rowGeneration = new();
    private CancellationTokenSource? _runCts;
    private Task? _oneShotTask;
    private long _generation;
    private long _oneShotGeneration;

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
    public ChannelId? ActiveChannelId => _send.ActiveChannel?.Id;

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

        var runGen = Interlocked.Increment(ref _oneShotGeneration);
        Dictionary<TransmitRow, string> tpConflicts;
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (IsRunning) throw new InvalidOperationException("已有一次性发送任务在运行");
            SetRunning(true);

            // 周期行的上报所有权不能被一次性运行夺走——否则一次性结束后
            // 该行所有周期 tick 都会因代际不符而永久丢弃（计数冻结）。
            foreach (var row in rows)
            {
                if (!_cyclicTimers.ContainsKey(row)) _rowGeneration[row] = runGen;
            }

            // TP 同键在启动前静态判定：既要查本批行，也要避让正在运行的周期会话。
            tpConflicts = TransmitRequestBuilder.FindDuplicateTpRows(rows, _cyclicTpKeys);
            _oneShotTpKeys.Clear();
            foreach (var row in rows)
            {
                if (TransmitRequestBuilder.TpKey(row) is { } key) _oneShotTpKeys.Add(key);
            }

            cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _runCts = cts;
        }

        var token = cts.Token;
        var sent = 0;
        var failed = 0;
        var confirmed = 0;
        var completedIterations = 0;

        var run = RunIterationsAsync();
        lock (_gate) _oneShotTask = run;

        try
        {
            return await run.ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _oneShotTask = null;
                _oneShotTpKeys.Clear();
                _runCts = null;
                SetRunning(false);
            }
            cts.Dispose();
        }

        async Task<TransmitRunResult> RunIterationsAsync()
        {
            for (var iteration = 0; iteration < iterations; iteration++)
            {
                token.ThrowIfCancellationRequested();
                if (mode == TransmitRunMode.Concurrent)
                {
                    var tasks = rows.Select(row => SendRowOnceAsync(
                        row, runGen, tpConflicts, countOnRow: false, token,
                        waitForConfirmation: rows.Count == 1)).ToArray();
                    var results = await Task.WhenAll(tasks).ConfigureAwait(false);
                    sent += results.Count(outcome => outcome != TransmitRowOutcome.Failed);
                    failed += results.Count(outcome => outcome == TransmitRowOutcome.Failed);
                    confirmed += results.Count(outcome => outcome == TransmitRowOutcome.Confirmed);
                }
                else
                {
                    for (var i = 0; i < rows.Count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        if (i > 0 && delayMs > 0)
                            await Task.Delay(delayMs, token).ConfigureAwait(false);
                        var outcome = await SendRowOnceAsync(
                            rows[i], runGen, tpConflicts, countOnRow: false, token,
                            waitForConfirmation: rows.Count == 1)
                            .ConfigureAwait(false);
                        if (outcome == TransmitRowOutcome.Failed) failed++;
                        else sent++;
                        if (outcome == TransmitRowOutcome.Confirmed) confirmed++;
                    }
                }

                completedIterations++;
                progress?.Report(sent + failed);
            }

            return new TransmitRunResult(sent, failed, completedIterations, confirmed);
        }
    }

    private async Task<TransmitRowOutcome> SendRowOnceAsync(
        TransmitRow row, long gen,
        IReadOnlyDictionary<TransmitRow, string>? tpConflicts,
        bool countOnRow, CancellationToken ct, bool waitForConfirmation = false)
    {
        TransmitRowOutcome ReportResult(TransmitRowOutcome outcome, string? error)
        {
            Report(row, outcome != TransmitRowOutcome.Failed, error, gen, countOnRow, outcome);
            return outcome;
        }

        if (tpConflicts is not null && tpConflicts.TryGetValue(row, out var conflictKey))
            return ReportResult(
                TransmitRowOutcome.Failed,
                $"J1939 TP 目标重复，已拒绝并发（{conflictKey}）");

        TransmitRequest request;
        try
        {
            // countOnRow 同时是「周期发送」的标记：只有周期 tick 传 true，
            // 一次性发送即使行上填了周期也按一次性校验。
            request = TransmitRequestBuilder.Build(row, _dbc, _encoder, cyclic: countOnRow);
        }
        catch (Exception ex)
        {
            // 行字段损坏（例如库文件里 PgnHex 为 null）不能让整轮发送崩掉，
            // 更不能把 IsRunning 卡在 true——按该行失败上报。
            _logger.LogError(ex, "Transmit row build failed");
            return ReportResult(TransmitRowOutcome.Failed, $"行构建失败：{ex.Message}");
        }

        if (!request.IsSuccess)
            return ReportResult(TransmitRowOutcome.Failed, request.Error);

        if (request.J1939 is { } spec)
        {
            try
            {
                var result = await SendTpAsync(row, spec, ct).ConfigureAwait(false);
                return ReportResult(
                    result.Ok ? TransmitRowOutcome.Queued : TransmitRowOutcome.Failed,
                    result.Error);
            }
            catch (OperationCanceledException)
            {
                throw; // 停止：由调用方按取消处理，不算行失败
            }
            catch (Exception ex)
            {
                // TP 层/组 ID 的意外异常必须变成该行失败：周期 tick 是 async void，
                // 漏出去会打穿进程。
                _logger.LogError(ex, "Transmit TP send failed");
                return ReportResult(TransmitRowOutcome.Failed, $"TP 发送失败：{ex.Message}");
            }
        }

        if (row.Channel is { } channel && !_send.IsChannelAvailable(channel))
            return ReportResult(TransmitRowOutcome.Failed, $"通道不可用：{channel}");

        try
        {
            // CanFrame 是 readonly record struct，Frame 是 Nullable<CanFrame>。
            var frame = request.Frame!.Value;
            var target = row.Channel ?? _send.ActiveChannel?.Id;
            if (waitForConfirmation && target is { } targetId)
            {
                var write = await _send
                    .WriteAndWaitForConfirmationAsync(frame, targetId, ct)
                    .ConfigureAwait(false);
                var outcome = write.Completion switch
                {
                    CanWriteCompletion.Confirmed => TransmitRowOutcome.Confirmed,
                    CanWriteCompletion.Queued => TransmitRowOutcome.Queued,
                    _ => TransmitRowOutcome.Failed,
                };
                var error = outcome == TransmitRowOutcome.Failed
                    ? $"{write.Code} {write.Message}".Trim()
                    : write.Message;
                if (!countOnRow)
                {
                    if (outcome == TransmitRowOutcome.Failed)
                    {
                        _logger.LogWarning(
                            "One-shot transmit failed: kind={Kind}, channel=0x{Channel:X}, id=0x{Id:X}, error={Error}",
                            row.Kind, targetId.Handle, frame.Id.Raw, error);
                    }
                    else if (outcome == TransmitRowOutcome.Confirmed)
                    {
                        _logger.LogInformation(
                            "One-shot transmit confirmed: kind={Kind}, channel=0x{Channel:X}, id=0x{Id:X}",
                            row.Kind, targetId.Handle, frame.Id.Raw);
                    }
                    else
                    {
                        _logger.LogInformation(
                            "One-shot transmit queued (unconfirmed): kind={Kind}, channel=0x{Channel:X}, id=0x{Id:X}, detail={Detail}",
                            row.Kind, targetId.Handle, frame.Id.Raw, error);
                    }
                }
                return ReportResult(outcome, error);
            }

            // 指定通道必须走严格重载：快照竞争窗口里也绝不回落到 ActiveChannel。
            var result = row.Channel is { } cid
                ? await _send.SendAsyncStrict(frame, cid, ct).ConfigureAwait(false)
                : await _send.SendAsync(frame, ct).ConfigureAwait(false);
            if (!countOnRow)
            {
                if (result.IsSuccess)
                {
                    _logger.LogInformation(
                        "One-shot transmit queued (unconfirmed): kind={Kind}, channel=0x{Channel:X}, id=0x{Id:X}",
                        row.Kind, target?.Handle ?? 0, frame.Id.Raw);
                }
                else
                {
                    _logger.LogWarning(
                        "One-shot transmit failed: kind={Kind}, channel=0x{Channel:X}, id=0x{Id:X}, error={Error}",
                        row.Kind, target?.Handle ?? 0, frame.Id.Raw, result.Error?.Message);
                }
            }
            return result.IsSuccess
                ? ReportResult(TransmitRowOutcome.Queued, null)
                : ReportResult(
                    TransmitRowOutcome.Failed,
                    $"{result.Error!.Code} {result.Error.Message}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Transmit row failed");
            return ReportResult(TransmitRowOutcome.Failed, ex.Message);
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
                    ? await _send.SendAsyncStrict(frame, cid, ct).ConfigureAwait(false)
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

    /// <param name="countOnRow">
    /// true = 周期 tick 的结果：写行计数，并受该行代际约束；
    /// false = 一次性结果：只写 <see cref="TransmitRow.LastError"/>（spec §5.6），
    /// 计数留给完成摘要，也绝不改动周期行的代际。
    /// </param>
    internal void Report(
        TransmitRow row, bool ok, string? error, long generation,
        bool countOnRow = true, TransmitRowOutcome? outcome = null)
    {
        var resolved = outcome ?? (ok ? TransmitRowOutcome.Queued : TransmitRowOutcome.Failed);
        bool IsCurrent() => countOnRow
            ? _rowGeneration.TryGetValue(row, out var current) && current == generation
            : generation == Volatile.Read(ref _oneShotGeneration);

        // 先粗筛再排队；委托真正在 UI 线程执行时再复核一次，
        // 防止「通过检查 → 停止并重启 → 旧委托才执行」污染新一轮计数。
        if (!IsCurrent()) return;

        ((Action)(() =>
        {
            if (!IsCurrent()) return;
            if (countOnRow)
            {
                if (ok) row.SuccessCount++;
                else row.FailureCount++;
            }
            row.LastError = error;
            row.LastStatus = resolved switch
            {
                TransmitRowOutcome.Confirmed => $"链路确认 {DateTime.Now:HH:mm:ss}",
                TransmitRowOutcome.Queued => countOnRow
                    ? "未确认"
                    : string.IsNullOrWhiteSpace(error)
                        ? $"未确认 {DateTime.Now:HH:mm:ss}"
                        : $"未确认 {DateTime.Now:HH:mm:ss}：{error}",
                _ => $"失败：{error}",
            };
            RowCompleted?.Invoke(
                this, new TransmitRowResult(row, ok, error, generation, resolved));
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
            row.LastStatus = $"失败：{row.LastError}";
            row.FailureCount++;
            BusyStateChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        lock (_gate)
        {
            if (_cyclicTimers.ContainsKey(row)) return;

            var key = TransmitRequestBuilder.TpKey(row);
            if (key is not null)
            {
                // 同一 TP 目标已有周期会话（或正在跑的一次性会话）：拒绝启动，
                // 不留一个永远失败的定时器，更不让两个 BAM 会话在总线上交错。
                var conflict = _oneShotTpKeys.Contains(key) || !_cyclicTpKeys.Add(key);
                if (conflict)
                {
                    row.LastError = $"J1939 TP 目标重复，已拒绝并发（{key}）";
                    row.LastStatus = $"失败：{row.LastError}";
                    row.FailureCount++;
                    BusyStateChanged?.Invoke(this, EventArgs.Empty);
                    return;
                }
            }

            row.SuccessCount = 0;
            row.FailureCount = 0;
            var gen = Interlocked.Increment(ref _generation);
            _rowGeneration[row] = gen;
            var rowCts = new CancellationTokenSource();
            _cyclicCts[row] = rowCts;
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
    /// <para>
    /// 停止后 Timer.Dispose 不会取消已经排队的回调——这里先校验该行代际仍然
    /// 有效，再用行级 token 发送，保证停止后的排队 tick 与在途 TP 等待都能终止。
    /// </para>
    /// </summary>
    private async Task TickAsync(TransmitRow row, long gen)
    {
        Task task;
        lock (_gate)
        {
            if (!_rowGeneration.TryGetValue(row, out var current) || current != gen) return;
            if (!_cyclicCts.TryGetValue(row, out var rowCts)) return;
            if (_inFlight.ContainsKey(row)) return; // 行级 in-flight 闸
            task = SendRowOnceAsync(row, gen, tpConflicts: null, countOnRow: true, rowCts.Token);
            _inFlight[row] = task;
        }

        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException) { /* 停止：结果已被代际作废，不当作行失败 */ }
        finally { lock (_gate) _inFlight.Remove(row); }
    }

    /// <param name="row">null = 停止全部行。</param>
    public async Task StopCyclicAsync(TransmitRow? row, CancellationToken ct)
    {
        Task[] pending;
        var cancelled = new List<CancellationTokenSource>();
        lock (_gate)
        {
            if (row is null)
            {
                foreach (var kv in _cyclicTimers)
                {
                    kv.Value.Dispose();
                    CancelRow(kv.Key, cancelled);
                    Invalidate(kv.Key);
                }
                _cyclicTimers.Clear();
                _cyclicTpKeys.Clear();
                pending = _inFlight.Values.ToArray();
            }
            else
            {
                if (_cyclicTimers.Remove(row, out var timer)) timer.Dispose();
                CancelRow(row, cancelled);
                Invalidate(row);
                pending = _inFlight.TryGetValue(row, out var task) ? [task] : [];
            }

            IsCyclicRunning = _cyclicTimers.Count > 0;
        }

        BusyStateChanged?.Invoke(this, EventArgs.Empty);
        await WaitForInFlightAsync(pending, ct).ConfigureAwait(false);
        foreach (var cts in cancelled) cts.Dispose();
    }

    public async Task StopAllAndWaitAsync(CancellationToken ct)
    {
        Task? oneShot;
        lock (_gate)
        {
            _runCts?.Cancel();
            oneShot = _oneShotTask;
        }

        await StopCyclicAsync(null, ct).ConfigureAwait(false);

        // 一次性运行也必须等收尾：只 Cancel 不等待会让「已停止」早于最后几帧。
        if (oneShot is not null)
            await WaitForInFlightAsync([oneShot], ct).ConfigureAwait(false);
    }

    /// <summary>取消该行的周期 token；CTS 由停止流程在等待结束后释放。</summary>
    private void CancelRow(TransmitRow row, List<CancellationTokenSource> cancelled)
    {
        if (_cyclicCts.Remove(row, out var cts))
        {
            cts.Cancel();
            cancelled.Add(cts);
        }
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
        lock (_gate)
        {
            _runCts?.Cancel();
            var cancelled = new List<CancellationTokenSource>();
            foreach (var kv in _cyclicTimers)
            {
                kv.Value.Dispose();
                CancelRow(kv.Key, cancelled);
                Invalidate(kv.Key);
            }
            _cyclicTimers.Clear();
            _cyclicTpKeys.Clear();
            IsCyclicRunning = false;
            // Dispose 不等待在途任务；它们拿到的是已取消的 token，收尾后自行退出。
            foreach (var cts in cancelled) cts.Dispose();
        }
    }
}
