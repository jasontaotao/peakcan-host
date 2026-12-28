using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core;
using PeakCan.Host.Infrastructure.Channel;
using PeakCan.Host.Core;

namespace PeakCan.Host.App.Services;

/// <summary>
/// Manual frame send entry point. The MVP holds a single
/// <see cref="ICanChannel"/> reference and forwards
/// <see cref="SendAsync"/> calls to it; multi-channel routing is a v1.1
/// concern (Task 15+ shell navigation will introduce a per-tab channel
/// picker).
/// <para>
/// The service is intentionally a thin passthrough. It does not retry,
/// does not enqueue, and does not block. The view-model layer
/// (<c>SendViewModel</c>) is responsible for translating the result into
/// a user-facing status string.
/// </para>
/// <para>
/// <b>Thread-safety on <see cref="ActiveChannel"/>:</b> the backing
/// field is mutated with <see cref="Interlocked.Exchange{T}(ref T, T)"/>
/// and read with <see cref="Volatile.Read{T}(ref T)"/> so that the
/// setter can be safely invoked from a background thread (e.g. a
/// Task 17 statistics pump) without tearing or missing the latest
/// value. Both sides still observe a coherent value, but ordering
/// across the field + an external action (e.g. Set + Use) is the
/// caller's responsibility.
/// </para>
/// </summary>
public partial class SendService
{
    private readonly ILogger<SendService> _logger;
    private ICanChannel? _activeChannel;

    /// <summary>
    /// 全局写闸门（总 spec §6.3 / §2.3）。null = 不设闸门（既有测试与无协调器场景）。
    /// <para>
    /// 装在这一层是因为 §2.3 点名的全部写入入口（Send、SequenceSend、周期发送、
    /// Replay、UDS、XCP、Bench、Script/HIL）最终都经 <see cref="SendAsync"/> 写总线。
    /// 放在服务层而不是按钮层，正是 §2.3 的要求：「不能只靠按钮状态」。
    /// </para>
    /// </summary>
    private readonly Measurement.WriteGate? _writeGate;

    /// <summary>
    /// Task 3 (phase 2 A-4): multi-channel snapshot — key = ChannelId (readonly
    /// record struct, value-equality, safe as dict key), value = the live
    /// ICanChannel. Replaced wholesale on shell connect/disconnect via
    /// <see cref="SetChannels"/> (Volatile.Read in the T6
    /// <c>SendAsync(frame, ChannelId)</c> hot path, no per-call delegate alloc).
    /// </summary>
    private IReadOnlyDictionary<ChannelId, ICanChannel>? _channels;

    /// <summary>
    /// The channel the next <see cref="SendAsync"/> will target.
    /// <c>null</c> means "no channel connected" — the next send returns
    /// a failed <see cref="Result{T}"/> with <see cref="ErrorCode.InvalidState"/>
    /// instead of throwing. Thread-safe via
    /// <see cref="Interlocked.Exchange{T}(ref T, T)"/>.
    /// </summary>
    public virtual ICanChannel? ActiveChannel
    {
        get => Volatile.Read(ref _activeChannel);
        set
        {
            var prev = Interlocked.Exchange(ref _activeChannel, value);
            if (ReferenceEquals(prev, value))
            {
                return;
            }
            if (value is null)
            {
                LogActiveChannelCleared(_logger);
            }
            else
            {
                LogActiveChannelChanged(_logger, value.Id.Handle);
            }
        }
    }

    public SendService(ILogger<SendService> logger)
        : this(logger, null)
    {
    }

    /// <param name="logger">日志。</param>
    /// <param name="writeGate">
    /// 全局写闸门；null = 不设闸门。生产 DI 注入同一单例（全局 Stop 关闭它），
    /// 测试可传 null 保持既有行为。
    /// </param>
    public SendService(ILogger<SendService> logger, Measurement.WriteGate? writeGate)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _writeGate = writeGate;
    }

    /// <summary>
    /// Task 3 (phase 2 A-4): replace the multi-channel snapshot wholesale.
    /// Called by the shell after a best-effort connect (all connected channels)
    /// or disconnect (null). Volatile.Write for lock-free read in the T6
    /// <c>SendAsync(frame, ChannelId)</c> hot path.
    /// </summary>
    public virtual void SetChannels(IReadOnlyDictionary<ChannelId, ICanChannel>? channels)
        => Volatile.Write(ref _channels, channels);

    /// <summary>True when the multi-channel snapshot currently contains this id.</summary>
    public virtual bool IsChannelAvailable(ChannelId channelId)
        => Volatile.Read(ref _channels)?.ContainsKey(channelId) == true;

    /// <summary>
    /// Queue one frame and wait for link-layer completion when the channel can
    /// provide it (for example PEAK transmit echoes). Channels without that
    /// capability return <see cref="CanWriteCompletion.Queued"/>, never
    /// <see cref="CanWriteCompletion.Confirmed"/>.
    /// </summary>
    public virtual async ValueTask<CanWriteOutcome> WriteAndWaitForConfirmationAsync(
        CanFrame frame, ChannelId channelId, CancellationToken ct = default)
    {
        if (_writeGate is { AllowsWrite: false })
        {
            return CanWriteOutcome.Failed(
                ErrorCode.InvalidState, "全局停止执行中，新的写请求被拒绝");
        }

        var ch = ResolveChannel(channelId);
        if (ch is null)
        {
            return CanWriteOutcome.Failed(
                ErrorCode.InvalidState, $"通道不可用：{channelId}");
        }
        if (!TryBeginAdmittedWrite(out var ticket))
        {
            return CanWriteOutcome.Failed(
                ErrorCode.InvalidState, "全局停止执行中，新的写请求被拒绝");
        }

        using (ticket)
        {
            if (ch is ICanTransmitConfirmation confirmation)
            {
                return await confirmation
                    .WriteAndWaitForConfirmationAsync(frame, ct)
                    .ConfigureAwait(false);
            }

            var result = await ch.WriteAsync(frame, ct).ConfigureAwait(false);
            return result.IsSuccess
                ? CanWriteOutcome.Queued("驱动已接受请求；当前通道不支持逐帧链路确认")
                : CanWriteOutcome.Failed(result.Error!.Code, result.Error.Message);
        }
    }

    private ICanChannel? ResolveChannel(ChannelId channelId)
    {
        var map = Volatile.Read(ref _channels);
        if (map is not null && map.TryGetValue(channelId, out var mapped))
            return mapped;
        var active = ActiveChannel;
        return active?.Id == channelId ? active : null;
    }

    /// <summary>
    /// Structured strict write used by replay output and other callers that
    /// need to distinguish failure causes without parsing error text.
    /// </summary>
    public virtual ValueTask<StrictSendResult> TryWriteStrictAsync(
        CanFrame frame, ChannelId channelId, CancellationToken ct = default)
    {
        if (_writeGate is { AllowsWrite: false })
        {
            return ValueTask.FromResult(StrictSendResult.Fail(
                SendFailureKind.StopRejected,
                ErrorCode.InvalidState,
                "全局停止执行中，新的写请求被拒绝"));
        }

        var map = Volatile.Read(ref _channels);
        if (map is null || map.Count == 0)
        {
            return ValueTask.FromResult(StrictSendResult.Fail(
                SendFailureKind.NotConnected,
                ErrorCode.InvalidState,
                "通道不可用：未连接任何通道"));
        }

        if (!map.TryGetValue(channelId, out var ch))
        {
            return ValueTask.FromResult(StrictSendResult.Fail(
                SendFailureKind.ChannelUnavailable,
                ErrorCode.InvalidState,
                $"通道不可用：{channelId}"));
        }

        if (!TryBeginAdmittedWrite(out var ticket))
        {
            return ValueTask.FromResult(StrictSendResult.Fail(
                SendFailureKind.StopRejected,
                ErrorCode.InvalidState,
                "全局停止执行中，新的写请求被拒绝"));
        }

        return WriteTrackedAsync(ch, frame, ticket, ct);
    }

    private bool TryBeginAdmittedWrite(out Measurement.WriteGate.WriteTicket ticket)
    {
        if (_writeGate is null)
        {
            ticket = default;
            return true;
        }
        return _writeGate.TryBeginWrite(out ticket);
    }

    private async ValueTask<StrictSendResult> WriteTrackedAsync(
        ICanChannel ch, CanFrame frame,
        Measurement.WriteGate.WriteTicket ticket, CancellationToken ct)
    {
        using (ticket)
        {
            var result = await ch.WriteAsync(frame, ct).ConfigureAwait(false);
            return StrictSendResult.FromWriteResult(result);
        }
    }

    private async ValueTask<Result<Unit>> WriteResultTrackedAsync(
        ICanChannel ch, CanFrame frame,
        Measurement.WriteGate.WriteTicket ticket, CancellationToken ct)
    {
        using (ticket)
        {
            return await ch.WriteAsync(frame, ct).ConfigureAwait(false);
        }
    }

    public virtual async ValueTask<Result<Unit>> SendAsyncStrict(
        CanFrame frame, ChannelId channelId, CancellationToken ct = default)
        => (await TryWriteStrictAsync(frame, channelId, ct).ConfigureAwait(false)).Result;

    /// <summary>
    /// Transmit on an explicitly named channel with <b>no fallback</b>: if the
    /// snapshot is missing the id (or is null), the call fails instead of
    /// falling back to <see cref="ActiveChannel"/>. Callers that promised the
    /// user "this frame goes to channel X" must use this overload — the legacy
    /// <see cref="SendAsync(CanFrame, ChannelId, CancellationToken)"/> keeps
    /// its best-effort fallback for the six old senders.
    /// </summary>

    /// <summary>
    /// Transmit <paramref name="frame"/> on the <see cref="ActiveChannel"/>.
    /// Returns a failed <see cref="Result{T}"/> with
    /// <see cref="ErrorCode.InvalidState"/> when no channel is connected.
    /// </summary>
    public virtual ValueTask<Result<Unit>> SendAsync(CanFrame frame, CancellationToken ct = default)
    {
        // 全局 Stop 期间拒绝新写请求（总 spec §6.3 / §2.3）。
        // 安全停止流程经 WriteGate.Suspend() 豁免，见 WriteGate 的类注释。
        if (_writeGate is { AllowsWrite: false })
        {
            return ValueTask.FromResult(Result<Unit>.Fail(
                ErrorCode.InvalidState, "全局停止执行中，新的写请求被拒绝"));
        }

        // M3 fix: use the ActiveChannel property (Volatile.Read) instead
        // of the backing field directly. Without this, the JIT may cache
        // _activeChannel in a register, causing SendAsync to see a stale
        // non-null value after ActiveChannel is set to null from another
        // thread (e.g. during DisconnectAsync).
        var ch = ActiveChannel;
        if (ch is null)
            return ValueTask.FromResult(Result<Unit>.Fail(ErrorCode.InvalidState, "No active channel"));
        if (!TryBeginAdmittedWrite(out var ticket))
        {
            return ValueTask.FromResult(Result<Unit>.Fail(
                ErrorCode.InvalidState, "全局停止执行中，新的写请求被拒绝"));
        }
        return WriteResultTrackedAsync(ch, frame, ticket, ct);
    }

    /// <summary>
    /// Task 6 (phase 2 A-4): transmit <paramref name="frame"/> on the channel
    /// identified by <paramref name="channelId"/> in the multi-channel snapshot
    /// (set via <see cref="SetChannels"/>). Bypasses <see cref="ActiveChannel"/>
    /// when the channel is found; falls back to <see cref="ActiveChannel"/> when
    /// the snapshot is null or the id is not present (zero regression for the
    /// 6 legacy senders that call <see cref="SendAsync(CanFrame, CancellationToken)"/>).
    /// </summary>
    public virtual ValueTask<Result<Unit>> SendAsync(CanFrame frame, ChannelId channelId, CancellationToken ct = default)
    {
        // 第二条重载同样走闸门——多通道发送不能绕过 §6.3。
        if (_writeGate is { AllowsWrite: false })
        {
            return ValueTask.FromResult(Result<Unit>.Fail(
                ErrorCode.InvalidState, "全局停止执行中，新的写请求被拒绝"));
        }

        var map = Volatile.Read(ref _channels);
        if (map is not null && map.TryGetValue(channelId, out var ch))
        {
            if (!TryBeginAdmittedWrite(out var ticket))
            {
                return ValueTask.FromResult(Result<Unit>.Fail(
                    ErrorCode.InvalidState, "全局停止执行中，新的写请求被拒绝"));
            }
            return WriteResultTrackedAsync(ch, frame, ticket, ct);
        }
        // 未找到（无快照或 id 不在）→ 回落 ActiveChannel（尽力式，不硬失败）
        return SendAsync(frame, ct);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "SendService active channel changed to handle 0x{Handle:X2}")]
    private static partial void LogActiveChannelChanged(ILogger logger, ushort handle);

    [LoggerMessage(Level = LogLevel.Information, Message = "SendService active channel cleared (no channel connected)")]
    private static partial void LogActiveChannelCleared(ILogger logger);
}
