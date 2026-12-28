using PeakCan.HIL.Core;
using PeakCan.Host.Core;

namespace PeakCan.Host.Infrastructure.Peak;

public sealed partial class PeakCanChannel
{
    // 超时只用于结束「未知」等待，绝不用于推断链路成功。最低支持波特率下，
    // 无 ACK 的连续重发会在几十毫秒内把控制器推入总线错误状态。
    private static readonly TimeSpan LinkObservationWindow = TimeSpan.FromMilliseconds(500);

    private sealed class PendingTransmit
    {
        public required CanFrame Frame { get; init; }
        public TaskCompletionSource<CanWriteOutcome> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly object _pendingTransmitsLock = new();
    private readonly List<PendingTransmit> _pendingTransmits = new();
    private volatile bool _echoEnabled;

    public async ValueTask<CanWriteOutcome> WriteAndWaitForConfirmationAsync(
        CanFrame frame, CancellationToken ct = default)
    {
        var pending = new PendingTransmit { Frame = frame };
        lock (_pendingTransmitsLock) _pendingTransmits.Add(pending);

        try
        {
            var write = await WriteAsync(frame, ct).ConfigureAwait(false);
            if (!write.IsSuccess)
            {
                RemovePending(pending);
                return CanWriteOutcome.Failed(write.Error!.Code, write.Error.Message);
            }

            try
            {
                return await pending.Completion.Task
                    .WaitAsync(LinkObservationWindow, ct)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                RemovePending(pending);
                var detail = _echoEnabled
                    ? "已入队，但 500 毫秒内未收到链路完成确认，也未观察到总线错误"
                    : "已入队；当前设备不提供链路完成回执，且 500 毫秒内未观察到总线错误";
                return CanWriteOutcome.Queued(detail);
            }
        }
        finally
        {
            RemovePending(pending);
        }
    }

    private void CompleteTransmitEcho(CanFrame echo)
    {
        PendingTransmit? matched = null;
        lock (_pendingTransmitsLock)
        {
            for (var i = 0; i < _pendingTransmits.Count; i++)
            {
                if (!SameFrame(_pendingTransmits[i].Frame, echo)) continue;
                matched = _pendingTransmits[i];
                _pendingTransmits.RemoveAt(i);
                break;
            }
        }
        matched?.Completion.TrySetResult(CanWriteOutcome.Confirmed());
    }

    private void FailPendingTransmits(string reason)
    {
        PendingTransmit[] pending;
        lock (_pendingTransmitsLock)
        {
            pending = _pendingTransmits.ToArray();
            _pendingTransmits.Clear();
        }
        foreach (var item in pending)
        {
            item.Completion.TrySetResult(
                CanWriteOutcome.Failed(ErrorCode.IoError, reason));
        }
    }

    private void RemovePending(PendingTransmit pending)
    {
        lock (_pendingTransmitsLock)
            _pendingTransmits.Remove(pending);
    }

    private static bool SameFrame(CanFrame left, CanFrame right)
    {
        const FrameFlags linkFlags = FrameFlags.Fd | FrameFlags.Rtr;
        return left.Id == right.Id
            && (left.Flags & linkFlags) == (right.Flags & linkFlags)
            && left.Data.Span.SequenceEqual(right.Data.Span);
    }
}
