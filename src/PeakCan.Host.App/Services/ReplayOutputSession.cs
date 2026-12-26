using System.Threading.Channels;
using PeakCan.HIL.Core;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.Services;

public enum ReplayOutputFailureKind
{
    None,
    MappingMissing,
    AuthorizationRevoked,
    NotConnected,
    StopRejected,
    WriteFailed,
    QueueFull,
}

public sealed record ReplayOutputFailure(
    ReplayOutputFailureKind Kind,
    string Message,
    ReplayFrame? Frame = null);

public sealed record ReplayOutputAuthorization(
    long Revision,
    IReadOnlyDictionary<ushort, ChannelId> Mapping);

/// <summary>
/// 显式回放总线输出会话：仅在有确认授权时把 FrameEmitted 串行送到严格目标通道。
/// 预览态不调用 SendService；撤销后已排队帧不再派发。
/// </summary>
public sealed class ReplayOutputSession : IDisposable
{
    private readonly SendService _send;
    private readonly IConnectedChannelsSource? _channels;
    // 通道阻塞时不能无限积压。超过限额立即中止输出，不静默丢帧或阻塞定时器。
    internal const int QueueLimit = 4096;
    private readonly Channel<(long Revision, ReplayFrame Frame)> _queue =
        Channel.CreateBounded<(long, ReplayFrame)>(QueueLimit);
    private bool _finishing;
    private bool _writing;
    private readonly Task _worker;
    private volatile ReplayOutputAuthorization? _authorization;
    private long _revision;
    private int _disposed;

    public event Action<ReplayOutputFailure>? FailureOccurred;

    public event Action? AuthorizationChanged;

    public ReplayOutputSession(SendService send, IConnectedChannelsSource? channels = null)
    {
        _send = send ?? throw new ArgumentNullException(nameof(send));
        _channels = channels;
        if (_channels is not null)
            _channels.Changed += OnChannelsChanged;
        _worker = Task.Run(ProcessLoopAsync);
    }

    public bool IsAuthorized => _authorization is not null;

    public bool IsDraining
    {
        get { lock (_queue) return _finishing || (_writing && _authorization is null); }
    }

    public ReplayOutputAuthorization? Current => _authorization;

    public IReadOnlyList<HilViewModel.ConnectedChannel> ConnectedChannels
        => _channels?.Current ?? Array.Empty<HilViewModel.ConnectedChannel>();

    public bool TryAuthorize(IReadOnlyDictionary<ushort, ChannelId> mapping, out string? error)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        if (mapping.Count == 0)
        {
            error = "没有可输出的源通道映射";
            return false;
        }

        foreach (var target in mapping.Values.Distinct())
        {
            if (!_send.IsChannelAvailable(target))
            {
                error = $"目标通道未连接：{target}";
                return false;
            }
        }

        lock (_queue)
        {
            if (_disposed != 0 || _finishing)
            {
                error = "上次输出尚未结束或会话已关闭";
                return false;
            }
            ClearAuthorization();
            _authorization = new ReplayOutputAuthorization(++_revision, new Dictionary<ushort, ChannelId>(mapping));
        }
        error = null;
        AuthorizationChanged?.Invoke();
        return true;
    }

    public void Revoke(
        ReplayOutputFailureKind kind = ReplayOutputFailureKind.AuthorizationRevoked,
        string reason = "输出授权已解除",
        ReplayFrame? frame = null,
        bool notifyFailure = true)
    {
        lock (_queue)
        {
            if (_authorization is null) return;
            ClearAuthorization();
        }
        AuthorizationChanged?.Invoke();
        if (notifyFailure)
            FailureOccurred?.Invoke(new ReplayOutputFailure(kind, reason, frame));
    }

    // 调用者持有 _queue 锁。在途写入由唯一的派发线程收尾。
    private void ClearAuthorization()
    {
        _authorization = null;
        _finishing = false;
        while (_queue.Reader.TryRead(out _)) { }
    }

    /// <summary>正常播完时保留最后一批帧，等队列写完再解除授权。</summary>
    public void CompletePlayback()
    {
        lock (_queue)
        {
            if (_authorization is null) return;
            if (_writing || _queue.Reader.TryPeek(out _)) _finishing = true;
            else ClearAuthorization();
        }
        AuthorizationChanged?.Invoke();
    }

    public void OnFrameEmitted(ReplayFrame frame)
    {
        var auth = _authorization;
        if (auth is null) return;
        lock (_queue)
        {
            if (_finishing || !ReferenceEquals(auth, _authorization)) return;
            if (_queue.Writer.TryWrite((auth.Revision, frame))) return;
            ClearAuthorization();
        }
        AuthorizationChanged?.Invoke();
        FailureOccurred?.Invoke(new ReplayOutputFailure(ReplayOutputFailureKind.QueueFull,
            $"待发送帧达到 {QueueLimit} 帧上限，已停止输出。请降低回放速度。", frame));
    }

    private void OnChannelsChanged()
    {
        if (_authorization is not null)
            Revoke(ReplayOutputFailureKind.AuthorizationRevoked, "连接已变化，总线输出授权已解除");
    }

    private async Task ProcessLoopAsync()
    {
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            ReplayOutputAuthorization? auth;
            ReplayFrame frame;
            Task<ReplayOutputFailure?> write;
            lock (_queue)
            {
                if (!_queue.Reader.TryRead(out var item)) continue;
                auth = _authorization;
                if (auth is null || auth.Revision != item.Revision) continue;

                // 撤销与开始写入共用同一临界区。发起后立即释放锁，绝不在锁内等待设备。
                _writing = true;
                frame = item.Frame;
                write = SendOneAsync(frame, auth);
            }

            ReplayOutputFailure? failure;
            try
            {
                failure = await write.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failure = new ReplayOutputFailure(ReplayOutputFailureKind.WriteFailed,
                    $"发送异常：{ex.Message}", frame);
            }

            lock (_queue)
            {
                _writing = false;
                if (!ReferenceEquals(auth, _authorization))
                {
                    // 已撤销的写入只结束收尾，不能影响新会话。
                    failure = null;
                    if (_finishing && !_queue.Reader.TryPeek(out _)) ClearAuthorization();
                }
                else if (failure is not null || (_finishing && !_queue.Reader.TryPeek(out _)))
                {
                    ClearAuthorization();
                }
                else continue;
            }
            AuthorizationChanged?.Invoke();
            if (failure is not null && _authorization is null)
                FailureOccurred?.Invoke(failure);
        }
    }

    private async Task<ReplayOutputFailure?> SendOneAsync(
        ReplayFrame frame, ReplayOutputAuthorization auth)
    {
        if (!auth.Mapping.TryGetValue(frame.Channel, out var target))
            return new ReplayOutputFailure(
                ReplayOutputFailureKind.MappingMissing,
                $"源通道 ch{frame.Channel} 没有配置输出目标",
                frame);

        if (!_send.IsChannelAvailable(target))
            return new ReplayOutputFailure(
                ReplayOutputFailureKind.NotConnected,
                $"目标通道已断开：{target}",
                frame);

        var canFrame = new CanFrame(
            Id: new CanId(frame.Id, frame.IsExtended ? FrameFormat.Extended : FrameFormat.Standard),
            Data: frame.Data,
            Flags: frame.Flags,
            Channel: target,
            Timestamp: default);

        var result = await _send.TryWriteStrictAsync(canFrame, target).ConfigureAwait(false);
        if (result.IsSuccess) return null;

        var message = result.Result.Error?.Message ?? "发送失败";
        return result.FailureKind switch
        {
            SendFailureKind.StopRejected => new ReplayOutputFailure(
                ReplayOutputFailureKind.StopRejected,
                $"全局停止中，新的写请求被拒绝：{message}",
                frame),
            SendFailureKind.NotConnected or SendFailureKind.ChannelUnavailable => new ReplayOutputFailure(
                ReplayOutputFailureKind.NotConnected,
                $"目标通道不可用：{message}",
                frame),
            _ => new ReplayOutputFailure(
                ReplayOutputFailureKind.WriteFailed,
                $"发送失败：{message}",
                frame),
        };
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_channels is not null)
            _channels.Changed -= OnChannelsChanged;
        lock (_queue) ClearAuthorization();
        _queue.Writer.TryComplete();
        _ = _worker;
    }
}
