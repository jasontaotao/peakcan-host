using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.Tests.TestKit;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.Core.DataSources;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// 证据版本闭合：实时会话发布带版本的来源，各证据发布器把当前 Revision
/// 写进 EvidenceRef，避免旧证据在新连接/新版本下仍被当作当前证据。
/// </summary>
public sealed class EvidenceVersionClosureTests
{
    private static TraceEntry Entry(uint id, ulong micros = 1_000_000UL)
        => new()
        {
            Timestamp = Timestamp.FromMicroseconds(micros),
            Channel = new ChannelId(0x51),
            Id = new CanId(id, FrameFormat.Standard),
            Dlc = 1,
            DataHex = "01",
            Data = new byte[] { 0x01 },
        };

    [Fact]
    public void Provider_BeginSession_PublishesRealtimeSource_AndEndInvalidates()
    {
        var channels = new ConnectedChannelsSource();
        var registry = new DataSourceRegistry(channels);
        var provider = new EvidenceSourceIdProvider(registry, () => channels.Epoch);

        provider.BeginSession();

        var active = registry.Active.Should()
            .ContainSingle(r => r.Kind == DataSourceKind.Realtime).Subject;
        active.Key.SourceId.Should().Be(provider.Current);
        active.Epoch.Should().Be(channels.Epoch);
        provider.CurrentRevision.Should().Be(active.Key.Revision);

        provider.EndSession();

        registry.TryResolve(active.Key, out _).Should().BeFalse("会话结束后旧来源版本必须失效");
        provider.CurrentRevision.Should().Be(0);
    }

    [Fact]
    public void Provider_RepublishesCurrentRevision_WhenEpochChangeInvalidatesSource()
    {
        var channels = new ConnectedChannelsSource();
        channels.Publish([new HilViewModel.ConnectedChannel(0x51, BaudRate.Can1Mbps, false, "CAN1")]);
        var registry = new DataSourceRegistry(channels);
        using var provider = new EvidenceSourceIdProvider(
            registry, () => channels.Epoch, () => true);

        provider.BeginSession();
        var first = provider.CurrentRevision;
        var sourceId = provider.Current;

        channels.Publish([new HilViewModel.ConnectedChannel(0x52, BaudRate.Can1Mbps, false, "CAN2")]);

        provider.CurrentRevision.Should().BeGreaterThan(first);
        registry.TryResolve(
            new DataSourceKey(sourceId, provider.CurrentRevision), out var active).Should().BeTrue();
        active.Epoch.Should().Be(channels.Epoch);
        registry.IsCurrent(new DataSourceKey(sourceId, first)).Should().BeFalse(
            "旧 epoch 的版本必须失效，新证据使用重新发布后的版本");
    }

    [Fact]
    public void EndSession_InvalidatesRealtimeSource_WithoutRepublishingOldSession()
    {
        var registry = new DataSourceRegistry();
        using var provider = new EvidenceSourceIdProvider(
            registry, epochProvider: () => 0, isConnected: () => true);
        provider.BeginSession();
        var sourceId = provider.Current;
        registry.Active.Should().ContainSingle(r => r.Key.SourceId == sourceId);

        provider.EndSession();

        registry.Active.Should().BeEmpty("结束会话后不得留下旧会话的重新发布版本");
        provider.CurrentRevision.Should().Be(0);
    }

    [Fact]
    public void TraceSelectionPublisher_StampsCurrentSourceRevision()
    {
        var registry = new DataSourceRegistry();
        var provider = new EvidenceSourceIdProvider(registry);
        provider.BeginSession();
        var context = new WorkspaceContext();
        var vm = new TraceViewModel();
        using var publisher = new TraceSelectionPublisher(context, vm, provider, "trace");

        vm.SelectedEntry = Entry(0x100);

        context.SelectedEvidence.Should().NotBeNull();
        context.SelectedEvidence!.SourceRevision.Should().Be(provider.CurrentRevision);
        context.SelectedEvidence.SourceRevision.Should().BeGreaterThan(0);
    }

    [Fact]
    public void SignalSelectionPublisher_StampsCurrentSourceRevision()
    {
        var registry = new DataSourceRegistry();
        var provider = new EvidenceSourceIdProvider(registry);
        provider.BeginSession();
        var context = new WorkspaceContext();
        var vm = new SignalViewModel();
        vm.Latest.Add(new SignalEntry
        {
            Message = "M1",
            Signal = "S1",
            Channel = new ChannelId(0x51),
            TimestampMicroseconds = 1_000_000,
            FrameIdRaw = 0x100,
            FrameIsExtended = false,
        });
        vm.FilteredSignals.Add(vm.Latest[0]);
        using var publisher = new SignalSelectionPublisher(context, vm, provider, "signal.data");

        vm.SelectedSignalKey = TestSignalKeys.Key("M1", "S1", channel: 0x51);

        context.SelectedEvidence.Should().NotBeNull();
        context.SelectedEvidence!.SourceRevision.Should().Be(provider.CurrentRevision);
        context.SelectedEvidence.SourceRevision.Should().BeGreaterThan(0);
    }

    [Fact]
    public void UdsSelectionPublisher_StampsProvidedSourceRevision()
    {
        var context = new WorkspaceContext();
        using var publisher = new UdsSelectionPublisher(
            context, "uds.session", () => 3L);
        var transaction = new UdsTransaction(
            Index: 0, RequestSid: 0x22, RequestName: "读取 DID 0xF190",
            State: UdsTransactionState.Completed, Origin: UdsStackOrigin.Diagnostic,
            ResponseTimestampMicroseconds: 5_000_000UL,
            ResponseChannelHandle: 0x51,
            ResponseFrameIdRaw: 0x7E8,
            ResponseFrameIsExtended: false);

        publisher.Publish(transaction, "session-1");

        context.SelectedEvidence.Should().NotBeNull();
        context.SelectedEvidence!.SourceRevision.Should().Be(3);
    }

    [Fact]
    public void EvidenceSourceVersion_ResolvesActiveRevision_AndReturnsZeroForUnknown()
    {
        var registry = new DataSourceRegistry();
        var published = registry.Publish(
            "replay", DataSourceKind.Replay, "log:1", null, null, 0);

        EvidenceSourceVersion.Resolve(registry, "replay")
            .Should().Be(published.Key.Revision);
        EvidenceSourceVersion.Resolve(registry, "missing").Should().Be(0);
        EvidenceSourceVersion.Resolve(null, "replay").Should().Be(0);
    }
}
