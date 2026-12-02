using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core;
using PeakCan.Host.Core.Services;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.Observation;

namespace PeakCan.Host.App.Services.Uds;

/// <summary>
/// 在线 UDS 事务追踪：把请求与响应配对成可引用的记录。
/// <para>
/// <b>纯服务层</b>：不认识 WPF、不认识视图。UI 通过 <see cref="TransactionAdded"/> /
/// <see cref="TransactionUpdated"/> 与 <see cref="Snapshot"/> 取数据。
/// </para>
/// <para>
/// <b>两个容器</b>：诊断事务进环形缓冲（可回溯、有上限）；刷写事务进独立列表
/// （一轮刷写数千条，不能挤掉诊断历史）。刷写容器随副栈释放清空，见
/// <see cref="ClearFlash"/>。
/// </para>
/// </summary>
public sealed class UdsTransactionTracker : IDisposable
{
    private readonly object _gate = new();
    private readonly int _diagnosticCapacity;
    private readonly TimeProvider _clock;
    private readonly ITimerFactory _timers;
    private readonly ILogger<UdsTransactionTracker>? _logger;
    private readonly List<UdsTransaction> _diagnostic = new();
    private readonly List<UdsTransaction> _flash = new();
    private IPeriodicTimer? _scanTimer;
    private CancellationTokenSource? _scanCts;
    private int _nextIndex;
    private bool _disposed;

    public UdsTransactionTracker(
        int diagnosticCapacity = 5000,
        TimeProvider? clock = null,
        ITimerFactory? timers = null,
        ILogger<UdsTransactionTracker>? logger = null)
    {
        _diagnosticCapacity = Math.Max(1, diagnosticCapacity);
        _clock = clock ?? TimeProvider.System;
        _timers = timers ?? new PeriodicTimerFactory();
        _logger = logger;
    }

    /// <summary>新增了一条事务（Pending / Completed / Orphan / TimedOut 的首次出现）。</summary>
    public event Action<UdsTransaction>? TransactionAdded;

    /// <summary>既有事务的状态变化（0x78 计数、闭合、超时）。</summary>
    public event Action<UdsTransaction>? TransactionUpdated;

    /// <summary>为某套栈造一个带固定 origin 的观察者。</summary>
    public IUdsTransactionObserver CreateObserver(UdsStackOrigin origin) => new Observer(this, origin);

    /// <summary>当前快照（按序号升序）。</summary>
    public IReadOnlyList<UdsTransaction> Snapshot(UdsStackOrigin origin)
    {
        lock (_gate)
        {
            return Container(origin).ToArray();
        }
    }

    /// <summary>清空刷写容器。副栈释放时调用——刷写结束了，中间过程不再可查。</summary>
    public void ClearFlash()
    {
        lock (_gate) { _flash.Clear(); }
        // 刷写 Pending 可能正是最后一批：清空后要停扫描，否则 50ms 定时器空转。
        StopScanIfIdle();
    }

    /// <summary>
    /// 扫一遍所有 Pending 的截止时刻，把过期的标成 <see cref="UdsTransactionState.TimedOut"/>。
    /// 生产由定时器调用；测试也直接调这个（<c>internal</c> + <c>InternalsVisibleTo</c>），
    /// **不要再造一个 <c>ScanOnceForTest</c> 同义入口**——多一个 internal 方法只会多一处
    /// 未使用成员的告警面。
    /// </summary>
    internal void ScanOnce(DateTimeOffset now)
    {
        List<UdsTransaction> expired = new();
        lock (_gate)
        {
            foreach (var origin in (ReadOnlySpan<UdsStackOrigin>)[UdsStackOrigin.Diagnostic, UdsStackOrigin.Flash])
            {
                var container = Container(origin);
                for (var i = 0; i < container.Count; i++)
                {
                    var tx = container[i];
                    if (tx.State != UdsTransactionState.Pending) continue;
                    if (tx.DeadlineUtc > now) continue;

                    var timedOut = tx with { State = UdsTransactionState.TimedOut };
                    container[i] = timedOut;
                    expired.Add(timedOut);
                }
            }
        }

        // 逐个隔离：任一订阅者抛异常都不得中断派发，更不得穿出这里——
        // 生产路径上 ScanOnce 由 fire-and-forget 的扫描循环调用，异常会让该循环
        // fault 且 _scanTimer 残留，此后 P2/P2* 超时永久失效且无日志。
        foreach (var tx in expired)
        {
            try
            {
                TransactionUpdated?.Invoke(tx);
            }
            catch (Exception ex)
            {
                // 静默降级禁止：记录后继续，超时判定本身不受订阅者影响。
                _logger?.LogError(ex,
                    "UdsTransactionTracker: TransactionUpdated subscriber threw for transaction {Index}",
                    tx.Index);
            }
        }

        // 超时是 Pending 消失的一种路径。只认响应路径会让定时器空转到进程结束。
        StopScanIfIdle();
    }

    private List<UdsTransaction> Container(UdsStackOrigin origin)
        => origin == UdsStackOrigin.Flash ? _flash : _diagnostic;

    private void HandleRequestSent(UdsStackOrigin origin, byte sid, ReadOnlyMemory<byte> payload,
        TimeSpan p2, TimeSpan p2Star)
    {
        UdsTransaction added;
        lock (_gate)
        {
            if (_disposed) return;
            added = new UdsTransaction(
                Index: _nextIndex++,
                RequestSid: sid,
                RequestName: UdsRequestNaming.Describe(sid, payload.Span),
                State: UdsTransactionState.Pending,
                Origin: origin,
                DeadlineUtc: _clock.GetUtcNow() + p2,
                P2StarTimeout: p2Star);
            Append(origin, added);
        }
        EnsureScanRunning();
        TransactionAdded?.Invoke(added);
    }

    private void HandleResponseReceived(UdsStackOrigin origin, ReadOnlyMemory<byte> payload, CanFrame frame)
    {
        if (payload.Length < 1) return;
        var data = payload.Span;
        var sid = data[0];

        UdsTransaction? updated = null;
        UdsTransaction? added = null;

        lock (_gate)
        {
            if (_disposed) return;
            var container = Container(origin);

            if (sid == 0x7F && data.Length >= 3)
            {
                var requestSid = data[1];
                var nrc = data[2];
                var match = FindEarliestPending(container, requestSid);
                if (match < 0) { added = MakeOrphan(origin, requestSid, frame); Append(origin, added); }
                else if (nrc == 0x78)
                {
                    var tx = container[match];
                    updated = tx with
                    {
                        ResponsePendingCount = tx.ResponsePendingCount + 1,
                        // 收到 0x78 后切到 P2*：ECU 明说「还在处理」。
                        DeadlineUtc = _clock.GetUtcNow() + tx.P2StarTimeout,
                    };
                    container[match] = updated;
                }
                else
                {
                    var tx = container[match];
                    updated = Close(tx, UdsTransactionState.NegativeResponse, frame, nrc);
                    container[match] = updated;
                }
            }
            else if (sid is >= 0x40 and <= 0x7E)
            {
                var requestSid = (byte)(sid - 0x40);
                var match = FindEarliestPending(container, requestSid);
                if (match < 0) { added = MakeOrphan(origin, requestSid, frame); Append(origin, added); }
                else
                {
                    var tx = container[match];
                    updated = Close(tx, UdsTransactionState.Completed, frame, nrc: null);
                    container[match] = updated;
                }
            }
            else
            {
                // 既不是正响应也不是否定响应：无从反推请求 SID，按响应 SID 记 Orphan。
                added = MakeOrphan(origin, sid, frame);
                Append(origin, added);
            }
        }

        if (added is not null) TransactionAdded?.Invoke(added);
        if (updated is not null) TransactionUpdated?.Invoke(updated);
        // 两处都要跟一次：新增可能是 Orphan（无 Pending），更新可能是闭合。
        StopScanIfIdle();
    }

    private static int FindEarliestPending(List<UdsTransaction> container, byte requestSid)
    {
        for (var i = 0; i < container.Count; i++)
        {
            if (container[i].State == UdsTransactionState.Pending
                && container[i].RequestSid == requestSid)
                return i;
        }
        return -1;
    }

    private static UdsTransaction Close(
        UdsTransaction tx, UdsTransactionState state, CanFrame frame, byte? nrc) => tx with
    {
        State = state,
        NegativeResponseCode = nrc,
        ResponseFrameIdRaw = frame.Id.Raw,
        ResponseFrameIsExtended = frame.Id.Format == FrameFormat.Extended,
        ResponseChannelHandle = frame.Channel.Handle,
        ResponseTimestampMicroseconds = frame.Timestamp.TotalMicroseconds,
    };

    private UdsTransaction MakeOrphan(UdsStackOrigin origin, byte requestSid, CanFrame frame) => new(
        Index: _nextIndex++,
        RequestSid: requestSid,
        RequestName: $"{requestSid:X2} 响应（无对应请求）",
        State: UdsTransactionState.Orphan,
        Origin: origin,
        ResponseFrameIdRaw: frame.Id.Raw,
        ResponseFrameIsExtended: frame.Id.Format == FrameFormat.Extended,
        ResponseChannelHandle: frame.Channel.Handle,
        ResponseTimestampMicroseconds: frame.Timestamp.TotalMicroseconds);

    private void Append(UdsStackOrigin origin, UdsTransaction tx)
    {
        var container = Container(origin);
        container.Add(tx);
        if (origin == UdsStackOrigin.Diagnostic && container.Count > _diagnosticCapacity)
            container.RemoveRange(0, container.Count - _diagnosticCapacity);
    }

    /// <summary>有 Pending 时确保扫描在跑。周期固定 50 ms（见计划裁决表）。</summary>
    private void EnsureScanRunning()
    {
        IPeriodicTimer timer;
        CancellationToken token;
        lock (_gate)
        {
            if (_scanTimer is not null || _disposed) return;
            if (!HasPending()) return;
            _scanCts = new CancellationTokenSource();
            // 定时器与 token 在锁内一起取出：锁外的循环体只能看到这一对，
            // 不会读到已被 StopScanIfIdle 换掉的另一个实例。
            timer = _timers.CreateTimer(TimeSpan.FromMilliseconds(50));
            _scanTimer = timer;
            token = _scanCts.Token;
        }
        _ = RunScanLoopAsync(timer, token);
    }

    /// <summary>没有 Pending 了就停掉扫描。</summary>
    private void StopScanIfIdle()
    {
        IPeriodicTimer? timer;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (HasPending()) return;
            timer = _scanTimer;
            cts = _scanCts;
            _scanTimer = null;
            _scanCts = null;
        }

        if (cts is null) return;
        cts.Cancel();
        cts.Dispose();
        if (timer is not null) _ = timer.DisposeAsync().AsTask();
    }

    private bool HasPending()
        => _diagnostic.Any(t => t.State == UdsTransactionState.Pending)
           || _flash.Any(t => t.State == UdsTransactionState.Pending);

    private async Task RunScanLoopAsync(IPeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                ScanOnce(_clock.GetUtcNow());
        }
        catch (OperationCanceledException)
        {
            // 正常停止路径：Pending 清空或 Dispose 取消。
        }
    }

    public void Dispose()
    {
        IPeriodicTimer? timer;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            _disposed = true;
            timer = _scanTimer;
            cts = _scanCts;
            _scanTimer = null;
            _scanCts = null;
        }
        cts?.Cancel();
        cts?.Dispose();
        if (timer is not null) _ = timer.DisposeAsync().AsTask();
    }

    /// <summary>把固定 origin 绑定到共享追踪器上的薄适配器。</summary>
    private sealed class Observer(UdsTransactionTracker tracker, UdsStackOrigin origin)
        : IUdsTransactionObserver
    {
        public void OnRequestSent(byte sid, ReadOnlyMemory<byte> payload, TimeSpan p2, TimeSpan p2Star)
            => tracker.HandleRequestSent(origin, sid, payload, p2, p2Star);

        public void OnResponseReceived(ReadOnlyMemory<byte> payload, CanFrame frame)
            => tracker.HandleResponseReceived(origin, payload, frame);
    }
}
