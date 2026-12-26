using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Services;

/// <summary>
/// P1-2（2026-09-06，setter 注入清零）：已连接通道快照源。AppShellViewModel 在
/// 连接状态变化时 <see cref="Publish"/>，<see cref="HilViewModel"/> ctor 注入本接口
/// 读取快照。取代旧 <c>HilViewModel.SetConnectedChannelsProvider</c> setter 注入
/// （AppShell 构造时直连 HilViewModel——因 DI factory 引用 shell 会形成
/// AppShell⇄HilViewModel 循环解析死锁，被迫 transient + setter）。本服务无依赖，
/// DI 可先于两者解析，环消失，HilViewModel 恢复 singleton。
/// </summary>
public interface IConnectedChannelsSource
{
    /// <summary>最近一次发布的已连接通道快照（未发布过 = 空列表）。</summary>
    IReadOnlyList<HilViewModel.ConnectedChannel> Current { get; }

    /// <summary>连接快照变化 epoch；每次发布递增，用于隔离上一轮连接的队列帧/旧值。</summary>
    long Epoch { get; }

    /// <summary>快照替换后触发，HilViewModel 刷新可用通道与命令状态。</summary>
    event Action? Changed;

    /// <summary>发布新快照（整体替换，读方拿原子快照）。生产者：AppShellViewModel。</summary>
    void Publish(IReadOnlyList<HilViewModel.ConnectedChannel> snapshot);
}

/// <inheritdoc/>
public sealed class ConnectedChannelsSource : IConnectedChannelsSource
{
    private volatile IReadOnlyList<HilViewModel.ConnectedChannel> _current =
        Array.Empty<HilViewModel.ConnectedChannel>();
    private long _epoch;

    /// <inheritdoc/>
    public IReadOnlyList<HilViewModel.ConnectedChannel> Current => _current;

    /// <inheritdoc/>
    public long Epoch => Interlocked.Read(ref _epoch);

    /// <inheritdoc/>
    public event Action? Changed;

    /// <summary>
    /// 发布新快照（整体替换，读方拿原子快照）。epoch 仅在“已连接集合”发生变化
    /// （断开/目标切换）时递增；首次连接建立不再把刚收到的帧作废。
    /// </summary>
    public void Publish(IReadOnlyList<HilViewModel.ConnectedChannel> snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var previous = _current;
        var oldEmpty = previous.Count == 0;
        var newEmpty = snapshot.Count == 0;
        var changed = !SnapshotEquals(previous, snapshot);
        if (!oldEmpty && (newEmpty || changed))
            Interlocked.Increment(ref _epoch);
        _current = snapshot;
        Changed?.Invoke();
    }

    private static bool SnapshotEquals(
        IReadOnlyList<HilViewModel.ConnectedChannel> left,
        IReadOnlyList<HilViewModel.ConnectedChannel> right)
    {
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
        {
            if (left[i].Handle != right[i].Handle
                || !ReferenceEquals(left[i].Channel, right[i].Channel)
                || !string.Equals(left[i].Name, right[i].Name, StringComparison.Ordinal)
                || left[i].BaudRate != right[i].BaudRate
                || left[i].Fd != right[i].Fd)
                return false;
        }
        return true;
    }
}
