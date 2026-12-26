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
    private readonly Channel<(long Revision, ReplayFrame Frame)> _queue =
        Channel.CreateUnbounded<(long, ReplayFrame)>(
            new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });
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
        var wasActive = _authorization is not null;
        lock (_queue)
        {
            _authorization = null;
            _revision++;
            while (_queue.Reader.TryRead(out _)) { }
        }
        if (!wasActive) return;
        AuthorizationChanged?.Invoke();
        if (notifyFailure)
            FailureOccurred?.Invoke(new ReplayOutputFailure(kind, reason, frame));
    }

    /// <summary>FrameEmitted 回调入口（timer 线程）；未授权时直接忽略。</summary>
    public void OnFrameEmitted(ReplayFrame frame)
    {
        var auth = _authorization;
        if (auth is null) return;
        _queue.Writer.TryWrite((auth.Revision, frame));
    }

    private void OnChannelsChanged()
    {
        if (_authorization is not null)
            Revoke(ReplayOutputFailureKind.AuthorizationRevoked, "连接已变化，总线输出授权已解除");
    }

    private async Task ProcessLoopAsync()
    {
        try
        {
            while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (_queue.Reader.TryRead(out var item))
                {
                    var auth = _authorization;
                    if (auth is null || auth.Revision != item.Revision)
                        continue;

                    ReplayOutputFailure? failure;
                    try
                    {
                        failure = await SendOneAsync(item.Frame, auth).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        failure = new ReplayOutputFailure(
                            ReplayOutputFailureKind.WriteFailed,
                            $"发送异常：{ex.Message}",
                            item.Frame);
                    }

                    if (failure is null) continue;

                    FailAndRevoke(auth, failure);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Dispose/撤销路径的预期取消。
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

    private void FailAndRevoke(ReplayOutputAuthorization auth, ReplayOutputFailure failure)
    {
        lock (_queue)
        {
            // 在途写入期间授权可能已被撤销/重新授权（例如工作区恢复或用户切回仅预览再确认）：
            // 旧授权的迟到失败不得清掉新授权，也不得通知上层暂停新会话。
            if (!ReferenceEquals(_authorization, auth)) return;
            _authorization = null;
            _revision++;
            while (_queue.Reader.TryRead(out _)) { }
        }
        AuthorizationChanged?.Invoke();
        // 极窄窗口内可能在释放锁后被重新授权；此时新授权已生效，旧失败不得再通知上层。
        if (_authorization is null)
            FailureOccurred?.Invoke(failure);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_channels is not null)
            _channels.Changed -= OnChannelsChanged;
        lock (_queue)
        {
            _authorization = null;
            _revision++;
        }
        _queue.Writer.TryComplete();
        _ = _worker;
    }
}
