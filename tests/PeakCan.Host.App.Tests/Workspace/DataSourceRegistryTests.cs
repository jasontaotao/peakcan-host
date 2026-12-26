using FluentAssertions;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.Core.DataSources;
using PeakCan.HIL.Core;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class DataSourceRegistryTests
{
    private static readonly HilViewModel.ConnectedChannel ChannelA =
        new(0x51, BaudRate.Can1Mbps, false, "CAN1");

    private static readonly HilViewModel.ConnectedChannel ChannelB =
        new(0x52, BaudRate.Can1Mbps, false, "CAN2");

    [Fact]
    public void SamePathReload_AdvancesRevision_AndInvalidatesOldSession()
    {
        var registry = new DataSourceRegistry();
        var first = registry.Publish("replay", DataSourceKind.Replay,
            resourceId: "log:1", channelHandle: null, parseConfigFingerprint: "dbc:fp1",
            epoch: 0, displayLabel: "a.asc");
        var session = registry.Open(first.Key);
        session.IsAvailable.Should().BeTrue();
        var invalidated = 0;
        session.Invalidated += () => invalidated++;

        var second = registry.Publish("replay", DataSourceKind.Replay,
            resourceId: "log:1", channelHandle: null, parseConfigFingerprint: "dbc:fp1",
            epoch: 0, displayLabel: "a.asc");

        second.Key.SourceId.Should().Be("replay");
        second.Key.Revision.Should().BeGreaterThan(first.Key.Revision);
        registry.IsCurrent(first.Key).Should().BeFalse();
        registry.TryResolve(first.Key, out _).Should().BeFalse();
        registry.TryResolve(second.Key, out _).Should().BeTrue();
        session.IsAvailable.Should().BeFalse();
        invalidated.Should().Be(1);
    }

    [Fact]
    public void ConnectionEpochAdvances_InvalidatesRealtimeSession()
    {
        var channels = new ConnectedChannelsSource();
        PrepareChannels(channels);
        var registry = new DataSourceRegistry(channels);
        var first = registry.Publish("realtime", DataSourceKind.Realtime, null, null, "dbc:fp1",
            epoch: channels.Epoch);
        var session = registry.Open(first.Key);
        session.IsAvailable.Should().BeTrue();

        channels.Publish([ChannelB]);
        session.IsAvailable.Should().BeFalse("连接快照变化推进 epoch 后旧实时来源失效");

        var next = registry.Publish("realtime", DataSourceKind.Realtime, null, null, "dbc:fp1",
            epoch: channels.Epoch);
        next.Key.Revision.Should().BeGreaterThan(first.Key.Revision);
    }

    private static void PrepareChannels(ConnectedChannelsSource channels)
    {
        // 既有 epoch 语义：空→首次连接不递增；先建立非空快照，再切到另一快照才会推进 epoch。
        channels.Publish([ChannelA]);
    }

    [Fact]
    public void UnknownKind_RemainsUnknown()
    {
        DataSourceRegistry.MapKind(ViewDataSource.Unknown).Should().Be(DataSourceKind.Unknown);
    }

    [Fact]
    public void Invalidate_MatchingKeyRemovesIt_ButNewerRevisionStaysCurrent()
    {
        var registry = new DataSourceRegistry();
        var first = registry.Publish("replay", DataSourceKind.Replay, "log:1", null, "dbc:fp1", 0);
        var second = registry.Publish("replay", DataSourceKind.Replay, "log:1", null, "dbc:fp1", 0);

        registry.Invalidate(first.Key);

        registry.IsCurrent(first.Key).Should().BeFalse();
        registry.TryResolve(second.Key, out _).Should().BeTrue();
        registry.Active.Should().ContainSingle(r => r.Key == second.Key);
        registry.Invalidate(second.Key);
        registry.Active.Should().BeEmpty();
    }
}
