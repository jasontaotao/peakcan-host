using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Uds.IsoTp;
using PeakCan.Host.App.Composition;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;

namespace PeakCan.Host.App.Tests.Composition;

internal static class DiagnosticRouteFixture
{
    // 只发布模拟通道，测试不接设备。绑定后路由不持有 UdsClient。
    internal static DiagnosticChannelRoute Create(ushort channel = 0x51)
    {
        var channels = new ConnectedChannelsSource();
        channels.Publish([new HilViewModel.ConnectedChannel(channel, BaudRate.Can1Mbps, false, "Test")]);
        var route = new DiagnosticChannelRoute(channels, new CoreSendService(NullLogger<SendService>.Instance));
        var config = new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 };
        using var client = new UdsClient(new IsoTpLayer(config, _ => Task.CompletedTask));
        if (!route.TryBind(client, channel, out var error)) throw new InvalidOperationException(error);
        return route;
    }
}
