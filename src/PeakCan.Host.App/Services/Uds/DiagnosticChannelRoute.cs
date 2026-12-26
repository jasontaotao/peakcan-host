using PeakCan.HIL.Core;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;

namespace PeakCan.Host.App.Services.Uds;

/// <summary>诊断请求、流控帧与响应共用同一通道。连接代际变化立即使旧绑定失效。</summary>
internal sealed class DiagnosticChannelRoute(IConnectedChannelsSource channels, SendService send)
{
    internal sealed record Binding(ChannelId Channel, long Epoch);

    private readonly object _sync = new();
    private volatile Binding? _binding;

    internal Binding? Current => _binding is { } target && target.Epoch == channels.Epoch
        ? target : null;

    internal bool TryBind(UdsClient client, ushort handle, out string? error)
    {
        lock (_sync)
        {
            var epoch = channels.Epoch;
            if (!channels.Current.Any(ch => ch.Handle == handle))
            {
                error = "目标通道已断开，请重新选择";
                return false;
            }

            var next = new Binding(new ChannelId(handle), epoch);
            if (!client.TryChangeDiagnosticChannel(() => _binding = next, out error)) return false;
            if (ReferenceEquals(Current, next)) return true;
            error = "连接已变化，请重新选择诊断通道";
            return false;
        }
    }

    // 刷写栈持有启动时的绑定。即使重连后仍使用同一端口，也不允许跨代继续。
    internal Binding Capture() => Current ?? throw new InvalidOperationException("请先选择已连接的诊断通道");

    internal void Receive(IsoTpLayer layer, CanFrame frame, Binding? frozen)
    {
        if (Current is not { } target || frame.Channel != target.Channel) return;
        lock (_sync)
        {
            if (!ReferenceEquals(Current, target) || (frozen is not null && !ReferenceEquals(target, frozen))) return;
            layer.ProcessFrame(frame);
        }
    }

    internal async Task SendAsync(CanFrame frame, Binding? frozen = null)
    {
        ValueTask<Result<Unit>> write;
        lock (_sync)
        {
            var target = Capture();
            if (frozen is not null && !ReferenceEquals(target, frozen))
                throw new InvalidOperationException("刷写通道已变更，已拒绝发送");
            write = send.SendAsyncStrict(frame with { Channel = target.Channel }, target.Channel);
        }
        var result = await write.ConfigureAwait(false);
        if (!result.IsSuccess)
            throw new InvalidOperationException(result.Error?.Message ?? "诊断通道发送失败");
    }
}
