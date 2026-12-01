namespace PeakCan.Host.App.Services.Measurement;

/// <summary>
/// 全局写闸门（总 spec §6.3 / §2.3）。
/// <para>
/// §6.3 原文：「禁止新的写请求；已经在途的单次写入按领域规则完成或安全中止，并显示结果。」
/// 全局 Stop 执行期间闸门关闭，所有写入入口据此拒绝新的写请求。
/// </para>
/// <para>
/// <b>为什么需要 <see cref="Suspend"/>：</b>关闭闸门后，各领域的安全停止流程
/// （刷写中止、UDS 收尾、TesterPresent 停循环）本身还要写总线。若不给它们豁免，
/// 停止流程会被自己的闸门锁死——那不是「安全中止」，是把总线卡死。
/// 豁免窗口只对停止流程开放，用户侧的新写请求在窗口内同样被拒绝。
/// </para>
/// <para>
/// <b>线程模型：</b>Stop 在 UI 线程执行，但周期发送的 tick 在定时器线程上写总线，
/// 脚本可能在后台线程调用 CanApi。因此状态用 <see cref="Volatile"/> 读写，
/// 豁免计数用 <see cref="Interlocked"/>，不得用普通字段。
/// </para>
/// </summary>
public sealed class WriteGate
{
    private volatile bool _closed;
    private int _suspendCount;

    /// <summary>闸门是否关闭（关闭 ≠ 拒绝一切：见 <see cref="AllowsWrite"/>）。</summary>
    public bool IsClosed => _closed;

    /// <summary>
    /// 当前是否允许写。<b>调用方必须用这个判断</b>，不能只看 <see cref="IsClosed"/>——
    /// 安全停止流程在闸门关闭时仍可写。
    /// </summary>
    public bool AllowsWrite => !_closed || Volatile.Read(ref _suspendCount) > 0;

    /// <summary>关闭闸门：此后新写请求被拒绝。幂等。</summary>
    public void Close() => _closed = true;

    /// <summary>打开闸门：恢复正常写。幂等。</summary>
    public void Open() => _closed = false;

    /// <summary>
    /// 开一个豁免窗口，供安全停止流程写总线。可重入；<see cref="IDisposable.Dispose"/>
    /// 释放一层。多次 Dispose 同一个 lease 不会把计数减成负数。
    /// </summary>
    public IDisposable Suspend()
    {
        Interlocked.Increment(ref _suspendCount);
        return new SuspendLease(this);
    }

    private void Release()
    {
        // 只在计数 > 0 时递减：多释放一次不得把计数推成负数，
        // 否则一次多余的 Dispose 会让闸门永久失效。
        while (true)
        {
            var current = Volatile.Read(ref _suspendCount);
            if (current == 0) return;
            if (Interlocked.CompareExchange(ref _suspendCount, current - 1, current) == current) return;
        }
    }

    private sealed class SuspendLease(WriteGate gate) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            gate.Release();
        }
    }
}
