using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.ViewModels;
using Xunit;

namespace PeakCan.Host.App.Tests.Services;

public sealed class ChannelLabelResolverTests
{
    private static ConnectedChannelsSource SourceWith(params (ushort Handle, string Name)[] items)
    {
        var source = new ConnectedChannelsSource();
        source.Publish(items
            .Select(i => new HilViewModel.ConnectedChannel(i.Handle, BaudRate.Can1Mbps, false, i.Name))
            .ToList());
        return source;
    }

    [Fact]
    public void Resolve_Prefers_Connection_Name()
    {
        var resolver = new ChannelLabelResolver(SourceWith((0x51, "USB1")));
        resolver.Resolve(new ChannelId(0x51)).Should().Be("USB1");
    }

    [Fact]
    public void Resolve_Falls_Back_To_Ch_Handle_When_Unnamed_Or_Unconnected()
    {
        var resolver = new ChannelLabelResolver(SourceWith((0x51, "")));
        resolver.Resolve(new ChannelId(0x51)).Should().Be("ch81");
        resolver.Resolve(new ChannelId(0x52)).Should().Be("ch82");
    }

    [Fact]
    public void Resolve_Without_Source_Falls_Back_To_Ch_Handle()
    {
        ChannelLabelResolver.Fallback.Resolve(new ChannelId(0x51)).Should().Be("ch81");
        ChannelLabelResolver.Fallback.Resolve(ChannelId.None).Should().Be("ch0",
            "handle 0 是合法通道，标签是 ch0 而不是空串");
    }

    [Fact]
    public void Resolve_Reflects_Renamed_Connection_On_Next_Call()
    {
        var source = SourceWith((0x51, "USB1"));
        var resolver = new ChannelLabelResolver(source);
        resolver.Resolve(new ChannelId(0x51)).Should().Be("USB1");

        source.Publish(new[]
        {
            new HilViewModel.ConnectedChannel(0x51, BaudRate.Can1Mbps, false, "CAN-A"),
        });

        resolver.Resolve(new ChannelId(0x51)).Should().Be("CAN-A");
    }

    [Theory]
    [InlineData("81")]
    [InlineData("ch81")]
    [InlineData("CH81")]
    [InlineData("0x51")]
    [InlineData("USB1")]
    public void TryParse_Accepts_Handle_ChHex_And_Connection_Name(string text)
    {
        var resolver = new ChannelLabelResolver(SourceWith((0x51, "USB1")));
        resolver.TryParse(text, out var channel).Should().BeTrue();
        channel.Should().Be(new ChannelId(0x51));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ch99999")]
    [InlineData("0x10000")]
    [InlineData("no-such-channel")]
    [InlineData("-1")]
    public void TryParse_Rejects_Invalid_Text(string text)
    {
        var resolver = new ChannelLabelResolver(SourceWith((0x51, "USB1")));
        resolver.TryParse(text, out _).Should().BeFalse();
    }

    [Fact]
    public void TryParse_Rejects_Duplicate_Connection_Names()
    {
        var resolver = new ChannelLabelResolver(SourceWith((0x51, "USB1"), (0x52, "usb1")));
        resolver.TryParse("USB1", out _).Should().BeFalse("重名连接无法唯一解析");
    }

    [Fact]
    public void Format_Appends_Channel_Label()
        => SignalLabelFormatter.Format("Speed", "USB1").Should().Be("Speed (USB1)");
}
