using Microsoft.Extensions.Logging;
using PeakCan.Host.Core;

namespace PeakCan.Host.Infrastructure.Channel.SecOc;

/// <summary>
/// Single assembly point for the HIL channel decorator chain (spec §5-D1):
/// <c>SecOcChannel( ReceivePathFaultInjector( FaultInjector( raw ) ) )</c>.
/// One static order satisfies both directions: TX signs before inner corruption,
/// RX verifies after inner corruption. Idempotent — decorators are added only
/// when not already present on the chain.
/// </summary>
public static class HilChannelComposer
{
    public static ICanChannel Compose(
        ICanChannel raw,
        IReadOnlyDictionary<uint, SecOcPduConfig>? secocPdus = null,
        SecOcVerdictTable? verdictTable = null,
        SecOcStats? stats = null,
        ILogger? logger = null)
    {
        var channel = raw;

        // 故障注入装饰器始终存在；已组装过的链上不重复叠加同类型装饰器（幂等）。
        var (hasTx, hasRx, hasSecOc) = InspectChain(channel);
        if (!hasTx)
            channel = new FaultInjector(channel);
        if (!hasRx)
            channel = new ReceivePathFaultInjector(channel);

        if (secocPdus is { Count: > 0 } && !hasSecOc)
            channel = new SecOcChannel(channel,
                new SecOcChannelOptions { ProtectedPdus = secocPdus },
                verdictTable, stats, logger);

        return channel;
    }

    /// <summary>沿装饰器链检查已存在的装饰器类型（幂等判定的依据）。</summary>
    private static (bool HasTx, bool HasRx, bool HasSecOc) InspectChain(ICanChannel channel)
    {
        bool hasTx = false, hasRx = false, hasSecOc = false;
        var current = channel;
        while (true)
        {
            switch (current)
            {
                case FaultInjector f:
                    hasTx = true;
                    current = f.Inner;
                    continue;
                case ReceivePathFaultInjector r:
                    hasRx = true;
                    current = r.Inner;
                    continue;
                case SecOcChannel s:
                    hasSecOc = true;
                    current = s.Inner;
                    continue;
                default:
                    return (hasTx, hasRx, hasSecOc);
            }
        }
    }
}
