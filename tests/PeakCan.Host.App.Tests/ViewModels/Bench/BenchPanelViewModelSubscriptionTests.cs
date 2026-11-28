using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.App.Tests.Services.Bench;
using PeakCan.Host.App.ViewModels.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Bench;

/// <summary>
/// hub 订阅集的生命周期：打开面板 / 加卡 / 删卡 / 通道切换都必须重算，
/// 只有 DBC 重载时才重算的话，反馈与基线回填永远是空的（Task 17 review）。
/// </summary>
public sealed class BenchPanelViewModelSubscriptionTests
{
    [Fact]
    public void Vm_With_Saved_Card_Subscribes_And_Decodes_Frame_Without_Reload()
    {
        var path = TempLayoutPath();
        var store = new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, path);
        store.Save(BenchPanelLayout.Empty with
        {
            Cards = new[] { new BenchPanelCard(BenchCardRole.Ctrl, "BMS_Status", "SOC", 0x3A1u) },
        });

        using var h = new BenchPanelHarness(layoutPath: path);
        h.HubSubscription.Should().Contain(k => k.RawId == 0x3A1u, "打开面板就要订阅存档卡所在报文");

        h.Hub.OnFrame(Frame(0x3A1u, raw: 100, h.Channel));
        h.Vm.RefreshFeedback();

        h.Vm.Groups[0].Cards[0].FeedbackValue.Should().BeApproximately(
            10.0, 0.001, "订阅生效后 33ms 反馈 tick 必须能解出帧值");
    }

    [Fact]
    public void AddSignals_Subscribes_Newly_Added_Message()
    {
        using var h = new BenchPanelHarness();
        h.HubSubscription.Should().BeEmpty();

        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        h.HubSubscription.Should().Contain(k => k.RawId == 0x3A1u);
    }

    [Fact]
    public void Channel_Switch_Resubscribes_And_Drops_Old_Key()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        var oldKey = new BenchFrameKey(h.Channel, 0x3A1u, IsExtended: false);

        h.Hub.OnFrame(Frame(0x3A1u, raw: 1, h.Channel));
        h.Hub.TryRead(oldKey, out _).Should().BeTrue("初始订阅已生效");

        var newChannel = new ChannelId(0x61);
        h.SendService.ActiveChannel = new StubChannel(newChannel);
        h.Vm.PollSchedulerStatus();

        h.HubSubscription.Should().Contain(k => k.Channel == newChannel && k.RawId == 0x3A1u);
        h.HubSubscription.Should().NotContain(k => k.Channel == h.Channel);
        h.Hub.TryRead(oldKey, out _).Should().BeFalse("旧通道快照必须被裁掉");

        h.Hub.OnFrame(Frame(0x3A1u, raw: 2, h.Channel));
        h.Hub.TryRead(oldKey, out _).Should().BeFalse("旧通道的帧不得再落快照");

        var newKey = new BenchFrameKey(newChannel, 0x3A1u, IsExtended: false);
        h.Hub.OnFrame(Frame(0x3A1u, raw: 3, newChannel));
        h.Hub.TryRead(newKey, out _).Should().BeTrue();
    }

    [Fact]
    public void No_Active_Channel_Leaves_No_Subscriptions()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.HubSubscription.Should().NotBeEmpty();

        h.SendService.ActiveChannel = null;
        h.Vm.PollSchedulerStatus();

        h.HubSubscription.Should().BeEmpty();
    }

    private static string TempLayoutPath()
        => Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");

    /// <summary>SOC 位于 bit0..15（小端、factor 0.1），raw 直接写前两字节。</summary>
    private static CanFrame Frame(uint messageId, ushort raw, ChannelId channel)
        => new(
            new CanId(messageId, FrameFormat.Standard),
            new byte[] { (byte)(raw & 0xFF), (byte)(raw >> 8), 0, 0, 0, 0, 0, 0 },
            FrameFlags.None,
            channel,
            default);
}
