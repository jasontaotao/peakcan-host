using PeakCan.Host.Core;
using PeakCan.Host.Infrastructure.CanChannels;
using PeakCan.Host.Infrastructure.Channel;
using PeakCan.Host.Infrastructure.Channel.SecOc;
using PeakCan.Security.SecOc;
using Xunit;

namespace PeakCan.Host.Infrastructure.Tests.HIL;

public class HilChannelComposerTests
{
    private static ICanChannel InnerOf(ICanChannel channel) => channel switch
    {
        FaultInjector f => f.Inner,
        ReceivePathFaultInjector r => r.Inner,
        SecOcChannel s => s.Inner,
        _ => channel,
    };

    private static (int Tx, int Rx, int SecOc) CountDecorators(ICanChannel channel)
    {
        int tx = 0, rx = 0, secoc = 0;
        var current = channel;
        while (true)
        {
            switch (current)
            {
                case FaultInjector f: tx++; current = f.Inner; break;
                case ReceivePathFaultInjector r: rx++; current = r.Inner; break;
                case SecOcChannel s: secoc++; current = s.Inner; break;
                default: return (tx, rx, secoc);
            }
        }
    }

    [Fact]
    public void Compose_always_wraps_both_injectors()
    {
        var raw = new VirtualChannel();
        var composed = HilChannelComposer.Compose(raw);

        Assert.IsType<ReceivePathFaultInjector>(composed);
        Assert.IsType<FaultInjector>(InnerOf(composed));
        Assert.Same(raw, InnerOf(InnerOf(composed)));
        Assert.Equal((1, 1, 0), CountDecorators(composed));
    }

    [Fact]
    public void Compose_is_idempotent_on_already_composed_chain()
    {
        var raw = new VirtualChannel();
        var once = HilChannelComposer.Compose(raw);
        var twice = HilChannelComposer.Compose(once);

        Assert.Same(once, twice);
        Assert.Equal((1, 1, 0), CountDecorators(twice));
    }

    [Fact]
    public void Compose_with_secoc_still_has_single_injector_pair_after_recompose()
    {
        var raw = new VirtualChannel();
        var pdus = new Dictionary<uint, SecOcPduConfig>
        {
            [0x123] = new SecOcPduConfig
            {
                Profile = new SecOcProfile { DataId = 0x123, FvLenBits = 16, MacLenBits = 24 },
                Key = new byte[16],
            },
        };
        var once = HilChannelComposer.Compose(raw, pdus, new SecOcVerdictTable(), new SecOcStats());
        var twice = HilChannelComposer.Compose(once, pdus, new SecOcVerdictTable(), new SecOcStats());

        Assert.Equal((1, 1, 1), CountDecorators(twice));
        Assert.IsType<SecOcChannel>(twice);
        Assert.IsType<ReceivePathFaultInjector>(InnerOf(twice));
        Assert.IsType<FaultInjector>(InnerOf(InnerOf(twice)));
        Assert.Same(raw, InnerOf(InnerOf(InnerOf(twice))));
    }
}
