using PeakCan.Host.Core;
using PeakCan.Host.Infrastructure.Channel;
using PeakCan.Host.Infrastructure.Channel.SecOc;

namespace PeakCan.Host.Infrastructure.HIL;

/// <summary>
/// 沿装饰器链（由外向内）解析故障注入能力（spec §5-D1 单点组装，能力靠链路解析）。
/// HILAssertionContext 与 SingleChannelContext 共用本解析器，避免两处各写一份遍历逻辑。
/// </summary>
internal static class FaultInjectorResolver
{
    internal static (FaultInjector? Tx, ReceivePathFaultInjector? Rx) Resolve(ICanChannel channel)
    {
        FaultInjector? tx = null;
        ReceivePathFaultInjector? rx = null;
        var current = channel;
        while (true)
        {
            switch (current)
            {
                case ReceivePathFaultInjector r:
                    rx ??= r;
                    current = r.Inner;
                    continue;
                case FaultInjector f:
                    tx ??= f;
                    current = f.Inner;
                    continue;
                case SecOcChannel s:
                    current = s.Inner;
                    continue;
                default:
                    return (tx, rx);
            }
        }
    }
}
