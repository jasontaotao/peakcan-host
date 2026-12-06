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

        _runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _runCts.Token;
        var sent = 0;
        var failed = 0;
        var completedIterations = 0;
        var tpKeys = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            for (var iteration = 0; iteration < iterations; iteration++)
            {
                token.ThrowIfCancellationRequested();
                if (mode == TransmitRunMode.Concurrent)
                {
                    var tasks = rows.Select(row => SendRowOnceAsync(row, gen, tpKeys, token)).ToArray();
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
                        var ok = await SendRowOnceAsync(rows[i], gen, tpKeys, token).ConfigureAwait(false);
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
        TransmitRow row, long gen, HashSet<string> tpKeys, CancellationToken ct)
    {
        var request = TransmitRequestBuilder.Build(row, _dbc, _encoder);
        if (!request.IsSuccess)
        {
            Report(row, false, request.Error, gen);
            return false;
        }

        if (request.J1939 is { } spec)
        {
            var key = spec.Mode switch
            {
                TpMode.Bam => $"BAM:{spec.Pgn}:{spec.Sa}",
                TpMode.RtsCts => $"RTS:{spec.Sa}:{spec.Da}",
                _ => null,
            };
            if (key is not null)
            {
                lock (_gate)
                {
                    if (!tpKeys.Add(key))
                    {
                        Report(row, false, "J1939 TP 目标重复，已拒绝并发", gen);
                        return false;
                    }
                }
            }

            var result = await SendTpAsync(row, spec, ct).ConfigureAwait(false);
            // 失败的 TP 键要释放，否则同一次运行内后续迭代会被误判为重复。
            if (key is not null)
            {
                lock (_gate)
                {
                    if (!result.Ok) tpKeys.Remove(key);
                }
            }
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

    internal void Report(TransmitRow row, bool ok, string? error, long gen)
    {
        if (gen != Volatile.Read(ref _generation)) return; // 丢弃旧 generation
        ((Action)(() =>
        {
            if (ok) row.SuccessCount++;
            else row.FailureCount++;
            row.LastError = error;
            RowCompleted?.Invoke(this, new TransmitRowResult(row, ok, error, gen));
        })).RunOnUiPost();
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
        // Task 4 在此补周期停止。
    }
}
