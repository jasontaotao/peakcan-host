namespace PeakCan.Host.App.Services;

/// <summary>谁能占用诊断总线。</summary>
public enum DiagnosticOperationOwner { Flash, HilRun, HilTrial }

/// <summary>
/// 刷写与 HIL 的启动互斥（spec 3.7）。HIL 每次运行会新建自己的 UdsClient，
/// Core 事务锁跨不过去，所以互斥必须放在 App 层。
/// <para>调用方必须在任何 await / 文件读取 / 通道枚举之前 TryAcquire，并在 finally 释放。</para>
/// </summary>
public sealed class DiagnosticOperationGate
{
    private readonly object _sync = new();
    private DiagnosticOperationOwner? _current;

    public DiagnosticOperationOwner? CurrentOwner
    {
        get { lock (_sync) return _current; }
    }

    public bool TryAcquire(DiagnosticOperationOwner owner, out IDisposable lease)
    {
        lock (_sync)
        {
            if (_current is not null)
            {
                lease = NoopLease.Instance;
                return false;
            }
            _current = owner;
            lease = new Lease(this, owner);
            return true;
        }
    }

    private void Release(DiagnosticOperationOwner owner)
    {
        lock (_sync)
        {
            // 只有当前持有者能释放：旧 lease 的晚到 Dispose 不得放掉新 owner
            if (_current == owner) _current = null;
        }
    }

    private sealed class Lease(DiagnosticOperationGate gate, DiagnosticOperationOwner owner) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            gate.Release(owner);
        }
    }

    private sealed class NoopLease : IDisposable
    {
        public static readonly NoopLease Instance = new();
        public void Dispose() { }
    }
}
