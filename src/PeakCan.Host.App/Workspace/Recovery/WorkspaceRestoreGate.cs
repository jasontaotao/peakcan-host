namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>
/// 进程级恢复门闩的最小契约（spec §5.1）。AutoSaver 的 restore 与
/// workspace Open/启动恢复共用同一排他通道。
/// </summary>
public interface IWorkspaceRestoreGate
{
    /// <summary>单向关门；本进程内不复位。</summary>
    void Close();

    /// <summary>门闩是否已关闭。</summary>
    bool IsClosed { get; }

    /// <summary>
    /// 取得 restore 排他租约。门闩已关闭时抛
    /// <see cref="WorkspaceRestoreSuppressedException"/>；调用方必须 Dispose 返回值。
    /// </summary>
    Task<IDisposable> EnterRestoreAsync(CancellationToken ct);

    /// <summary>等待当前持有租约的 restore 完成；无持有者时立即返回。</summary>
    Task WaitForRestoresToFinishAsync(CancellationToken ct);
}

/// <summary>门闩已关闭时 AutoSaver 的 restore 被抑制。</summary>
public sealed class WorkspaceRestoreSuppressedException : Exception
{
    public WorkspaceRestoreSuppressedException()
        : base("workspace restore latch is closed")
    {
    }
}

/// <summary>
/// 进程级恢复门闩。关门单向、不复位：一旦启动解析出工作区文档，
/// 旧 Trace/Replay AutoSaver 在本进程内不得再提示或应用快照。
/// <para>
/// <see cref="EnterRestoreAsync"/> 的租约覆盖 AutoSaver 的 prefs→prompt→apply
/// 全过程；workspace Open 在关门后经 <see cref="WaitForRestoresToFinishAsync"/>
/// 等待租约释放，再进入 staging/teardown，避免与旧快照 apply 并发。
/// </para>
/// </summary>
public sealed class WorkspaceRestoreGate : IWorkspaceRestoreGate, IDisposable
{
    private readonly SemaphoreSlim _mutex = new(1, 1);
    private volatile bool _closed;

    public bool IsClosed => _closed;

    public void Close() => _closed = true;

    /// <summary>释放底层信号量；由 DI 容器在宿主销毁时调用。</summary>
    public void Dispose()
    {
        _mutex.Dispose();
        GC.SuppressFinalize(this);
    }

    public async Task<IDisposable> EnterRestoreAsync(CancellationToken ct)
    {
        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        if (_closed)
        {
            _mutex.Release();
            throw new WorkspaceRestoreSuppressedException();
        }

        return new Lease(this);
    }

    public async Task WaitForRestoresToFinishAsync(CancellationToken ct)
    {
        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        _mutex.Release();
    }

    private sealed class Lease(WorkspaceRestoreGate owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner._mutex.Release();
        }
    }
}
