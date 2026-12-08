using System.Diagnostics.CodeAnalysis;

namespace PeakCan.Host.Mcp.Adapter;

/// <summary>
/// 单槽串行门：MCP 协议层默认并发派发 tools/call，本门只保证调用不交错，
/// 不重排依赖顺序（spec §6.1）。
/// </summary>
[SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "Serial gate lives for the process lifetime; SemaphoreSlim holds no unmanaged handle unless AvailableWaitHandle is used.")]
public sealed class SerialGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        return new Releaser(_gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) gate.Release();
        }
    }
}
