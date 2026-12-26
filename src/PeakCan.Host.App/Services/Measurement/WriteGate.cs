namespace PeakCan.Host.App.Services.Measurement;

/// <summary>
/// 全局写闸门（总 spec §6.3 / §2.3）。
/// </summary>
public sealed class WriteGate
{
    private readonly object _lock = new();
    private readonly AsyncLocal<CleanupLease?> _cleanupLease = new();
    private readonly List<TaskCompletionSource> _drainWaiters = new();
    private volatile bool _closed;
    private int _inFlightWrites;

    public bool IsClosed => _closed;

    /// <summary>
    /// 当前异步调用流是否允许写。闸门关闭时，只有携带活跃 cleanup lease 的
    /// 停止流程调用流可以写；普通并发发送流一律拒绝。
    /// </summary>
    public bool AllowsWrite => !_closed || _cleanupLease.Value is { IsActive: true };

    public int InFlightWriteCount => Volatile.Read(ref _inFlightWrites);

    public void Close()
    {
        lock (_lock)
        {
            _closed = true;
        }
    }

    public void Open()
    {
        lock (_lock)
        {
            _closed = false;
        }
    }

    /// <summary>
    /// 开启一个仅对当前异步调用流可见的 cleanup 豁免作用域。
    /// </summary>
    public IDisposable Suspend()
    {
        var lease = new CleanupLease(this, _cleanupLease.Value);
        _cleanupLease.Value = lease;
        return lease;
    }

    /// <summary>
    /// 准入一次实际写入并登记 in-flight。返回的 ticket 释放时标记完成。
    /// </summary>
    public bool TryBeginWrite(out WriteTicket ticket)
    {
        lock (_lock)
        {
            if (!AllowsWrite)
            {
                ticket = default;
                return false;
            }
            Interlocked.Increment(ref _inFlightWrites);
            ticket = new WriteTicket(this);
            return true;
        }
    }

    private void CompleteWrite()
    {
        List<TaskCompletionSource>? toComplete = null;
        lock (_lock)
        {
            if (Interlocked.Decrement(ref _inFlightWrites) == 0 && _drainWaiters.Count > 0)
            {
                toComplete = new List<TaskCompletionSource>(_drainWaiters);
                _drainWaiters.Clear();
            }
        }
        if (toComplete is null) return;
        foreach (var waiter in toComplete)
            waiter.TrySetResult();
    }

    /// <summary>
    /// 等待所有已准入写入完成；取消时抛出 <see cref="OperationCanceledException"/>。
    /// </summary>
    public async Task WaitForInFlightAsync(CancellationToken ct = default)
    {
        while (Volatile.Read(ref _inFlightWrites) > 0)
        {
            var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock)
            {
                if (Volatile.Read(ref _inFlightWrites) == 0) return;
                _drainWaiters.Add(waiter);
            }
            using var registration = ct.Register(
                static state => ((TaskCompletionSource)state!).TrySetCanceled(),
                waiter);
            await waiter.Task.ConfigureAwait(false);
        }
    }

    public readonly struct WriteTicket : IDisposable
    {
        private readonly WriteGate? _gate;

        internal WriteTicket(WriteGate gate) => _gate = gate;

        public void Dispose() => _gate?.CompleteWrite();
    }

    private sealed class CleanupLease : IDisposable
    {
        private readonly WriteGate _gate;
        private readonly CleanupLease? _previous;
        private volatile bool _active = true;

        public CleanupLease(WriteGate gate, CleanupLease? previous)
        {
            _gate = gate;
            _previous = previous;
        }

        public bool IsActive => _active;

        public void Dispose()
        {
            if (!_active) return;
            _active = false;
            if (ReferenceEquals(_gate._cleanupLease.Value, this))
                _gate._cleanupLease.Value = _previous;
        }
    }
}
