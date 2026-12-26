using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.Host.Analysis.ChatTools;
using PeakCan.Host.Analysis.Evidence;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.Core.Analysis.Uds;
using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Evidence;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Services;
using PeakCan.Host.Core.Uds.Database;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class EvidenceQueryTests
{
    [Theory]
    [InlineData(1_000)]
    [InlineData(100_000)]
    [InlineData(1_000_000)]
    public async Task FramePage_DoesNotCopyEveryFrame_OrEchoAnUnregisteredRevision(int count)
    {
        var trace = new TraceSessionRegistry(new TableauPalette(), NullLoggerFactory.Instance);
        var source = new TraceSource("a", "A", "a.asc", new ScottPlot.Color(), new ScottPlot.LineStyle());
        var service = Substitute.For<ITraceViewerService>();
        var frames = Enumerable.Repeat(new ReplayFrame(1, 0x101, 1, [1], FrameFlags.None, false, 0x51), count).ToArray();
        service.LoadedFrames.Returns(frames);
        trace.ReplaceAll([(service, source)]);
        var reader = new AppEvidenceQuery(trace);
        var query = new EvidenceQuery(EvidenceKind.Frame, Offset: frames.Length - 1, MaxResults: 1);
        await reader.QueryAsync(query, default);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var page = await reader.QueryAsync(query, default);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        page.TotalCount.Should().Be(frames.Length);
        page.HasMore.Should().BeFalse();
        page.Items.Should().ContainSingle().Which.Source.Should().Be(new DataSourceKey("a", 0));
        bytes.Should().BeLessThan(128 * 1024, "只需保存命中页，不能复制全部帧");

        var stale = await reader.QueryAsync(query with { Source = new DataSourceKey("a", 99) }, default);
        stale.TotalCount.Should().Be(0);
    }

    [Fact]
    public void EvidenceQueryPaging_PagesAndClampsMaxResults()
    {
        var all = Enumerable.Range(0, 5)
            .Select(i => new EvidenceSummary(
                EvidenceKind.Frame, new DataSourceKey("replay", 1),
                0x51, (ulong)i, $"frame-{i}", null))
            .ToList();
        var query = new EvidenceQuery(
            EvidenceKind.Frame, new DataSourceKey("replay", 1), Offset: 1, MaxResults: 2);

        var page = EvidenceQueryPaging.Page(all, query);

        page.Items.Select(i => i.TimestampMicroseconds).Should().Equal(1UL, 2UL);
        page.TotalCount.Should().Be(5);
        page.HasMore.Should().BeTrue();
        EvidenceQueryPaging.MaxResultsFor(5000).Should().Be(1000, "MaxResults 上限钳制");
    }

    [Fact]
    public void EvidenceQueryPaging_FiltersByKindSourceChannelAndTime()
    {
        var source = new DataSourceKey("replay", 1);
        var otherSource = new DataSourceKey("replay", 2);
        EvidenceSummary[] all =
        [
            new(EvidenceKind.Frame, source, 0x51, 100, "f1", null),
            new(EvidenceKind.Signal, source, 0x51, 100, "s1", null),
            new(EvidenceKind.Frame, source, 0x52, 100, "f2", null),
            new(EvidenceKind.Frame, source, 0x51, 200, "f3", null),
            new(EvidenceKind.Frame, otherSource, 0x51, 100, "f4", null),
        ];
        var query = new EvidenceQuery(
            EvidenceKind.Frame,
            source,
            ChannelHandle: 0x51,
            FromMicroseconds: 100,
            ToMicroseconds: 150);

        var page = EvidenceQueryPaging.Page(all, query);

        page.Items.Should().ContainSingle(i => i.Label == "f1");
        page.TotalCount.Should().Be(1);
        page.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task A_legacy_source_key_roundtrips_until_a_version_is_registered()
    {
        var trace = Substitute.For<ITraceSessionRegistry>();
        trace.Sources.Returns([new TraceSource("legacy", "A", "a.asc", new ScottPlot.Color(), new ScottPlot.LineStyle())]);
        trace.GetFrames("legacy").Returns([new ReplayFrame(1, 0x101, 1, [1], FrameFlags.None, false, 0x51)]);
        using var registry = new DataSourceRegistry();
        var reader = new AppEvidenceQuery(trace, registry);
        var query = new EvidenceQuery(EvidenceKind.Frame);
        var first = (await reader.QueryAsync(query, default)).Items.Single();
        first.Source.Revision.Should().Be(0);
        var scoped = query with { Source = first.Source };
        (await reader.QueryAsync(scoped, default)).Items.Should().ContainSingle().Which.Should().Be(first);

        registry.Publish("legacy", DataSourceKind.OfflineReadOnly, null, null, null, 0);
        (await reader.QueryAsync(scoped, default)).Items.Should().BeEmpty();
        var tool = new QueryEvidenceTool(reader, NullLogger<QueryEvidenceTool>.Instance);
        var result = await tool.ExecuteAsync("""{"kind":"frame","source_id":"legacy","revision":0}""", default);
        result.Should().Contain("\"hint\"");
    }

    [Fact]
    public async Task UnscopedTracePage_ReturnsReusableSourceVersion_AndSurvivesPagingAcrossSources()
    {
        using var sources = new DataSourceRegistry();
        sources.Publish("a", DataSourceKind.OfflineReadOnly, null, null, null, 0);
        sources.Publish("b", DataSourceKind.OfflineReadOnly, null, null, null, 0);
        var b = sources.Publish("b", DataSourceKind.OfflineReadOnly, null, null, null, 0);
        var trace = Substitute.For<ITraceSessionRegistry>();
        trace.Sources.Returns(new[]
        {
            new TraceSource("a", "A", "a.asc", new ScottPlot.Color(), new ScottPlot.LineStyle()),
            new TraceSource("b", "B", "b.asc", new ScottPlot.Color(), new ScottPlot.LineStyle()),
        });
        trace.GetFrames("a").Returns(new[] { new ReplayFrame(1, 0x100, 1, [1], FrameFlags.None, false, 0x51) });
        trace.GetFrames("b").Returns(new[]
        {
            new ReplayFrame(2, 0x101, 1, [2], FrameFlags.None, false, 0x51),
            new ReplayFrame(3, 0x102, 1, [3], FrameFlags.None, false, 0x51),
        });
        var reader = new AppEvidenceQuery(trace, sources);
        var page = await reader.QueryAsync(new EvidenceQuery(EvidenceKind.Frame, Offset: 1, MaxResults: 1), default);
        page.TotalCount.Should().Be(3);
        page.HasMore.Should().BeTrue();
        var first = page.Items.Should().ContainSingle().Subject;
        first.Source.Should().Be(b.Key);
        var repeat = new EvidenceQuery(EvidenceKind.Frame, first.Source, ChannelHandle: 0x51,
            FromMicroseconds: 2_000_000, ToMicroseconds: 2_000_000);
        (await reader.QueryAsync(repeat, default)).Items.Should().ContainSingle().Which.Should().Be(first);
        sources.Publish("b", DataSourceKind.OfflineReadOnly, null, null, null, 0);
        (await reader.QueryAsync(repeat, default)).Items.Should().BeEmpty();
    }

    [Fact]
    public async Task AppEvidenceQuery_QueriesTraceFrames_AndRejectsStaleRevision()
    {
        var dataSources = new DataSourceRegistry();
        var current = dataSources.Publish("live", DataSourceKind.Realtime, null, null, null, 0);
        var trace = Substitute.For<ITraceSessionRegistry>();
        var source = new TraceSource(
            "live", "live", "a.asc", new ScottPlot.Color(), new ScottPlot.LineStyle());
        trace.Sources.Returns(new[] { source });
        ReplayFrame[] frames =
        [
            new(1.5, 0x100, 1, new byte[] { 0x01 }, FrameFlags.None, false, 0x51),
            new(2.0, 0x101, 1, new byte[] { 0x02 }, FrameFlags.None, false, 0x52),
        ];
        trace.GetFrames("live").Returns(frames);
        var query = new AppEvidenceQuery(trace, dataSources);

        var page = await query.QueryAsync(
            new EvidenceQuery(EvidenceKind.Frame, current.Key), CancellationToken.None);

        page.Items.Should().HaveCount(2);
        page.Items[0].Source.Should().Be(current.Key);
        page.Items[0].ChannelHandle.Should().Be(0x51);
        page.Items[0].TimestampMicroseconds.Should().Be(1_500_000);
        page.Items[0].Label.Should().Be("0x100");

        var newer = dataSources.Publish("live", DataSourceKind.Realtime, null, null, null, 0);
        var stale = await query.QueryAsync(
            new EvidenceQuery(EvidenceKind.Frame, current.Key), CancellationToken.None);
        stale.Items.Should().BeEmpty("旧来源版本不得返回当前文件/会话的摘要");
        var fresh = await query.QueryAsync(
            new EvidenceQuery(EvidenceKind.Frame, newer.Key), CancellationToken.None);
        fresh.Items.Should().HaveCount(2);
    }

    [Fact]
    public async Task AppEvidenceQuery_FiltersByChannelAndNonFrameKindReturnsEmpty()
    {
        var trace = Substitute.For<ITraceSessionRegistry>();
        var source = new TraceSource(
            "live", "live", "a.asc", new ScottPlot.Color(), new ScottPlot.LineStyle());
        trace.Sources.Returns(new[] { source });
        ReplayFrame[] frames =
        [
            new(1.5, 0x100, 1, new byte[] { 0x01 }, FrameFlags.None, false, 0x51),
            new(2.0, 0x101, 1, new byte[] { 0x02 }, FrameFlags.None, false, 0x52),
        ];
        trace.GetFrames("live").Returns(frames);
        var query = new AppEvidenceQuery(trace, new DataSourceRegistry());

        var page = await query.QueryAsync(
            new EvidenceQuery(EvidenceKind.Frame, ChannelHandle: 0x52), CancellationToken.None);
        page.Items.Should().ContainSingle(i => i.Label == "0x101");

        var signalPage = await query.QueryAsync(
            new EvidenceQuery(EvidenceKind.Signal), CancellationToken.None);
        signalPage.Items.Should().BeEmpty("未接入 Signal 视图时不伪造信号摘要");
    }

    [Fact]
    public async Task AppEvidenceQuery_QueriesSignalSummaries_FromSignalViewModel()
    {
        var dataSources = new DataSourceRegistry();
        var live = dataSources.Publish("live-1", DataSourceKind.Realtime, null, null, null, 0);
        using var signals = new SignalViewModel();
        signals.Latest.Add(new SignalEntry
        {
            Message = "Engine",
            Signal = "Speed",
            Channel = new ChannelId(0x51),
            TimestampMicroseconds = 1_500_000,
            FrameIdRaw = 0x100,
            FrameIsExtended = false,
            Raw = "0x0A",
            Physical = "10",
            Unit = "rpm",
        });
        var query = new AppEvidenceQuery(dataSources: dataSources, signals: signals);

        var page = await query.QueryAsync(
            new EvidenceQuery(EvidenceKind.Signal, live.Key, ChannelHandle: 0x51),
            CancellationToken.None);

        var item = page.Items.Should().ContainSingle().Subject;
        item.Kind.Should().Be(EvidenceKind.Signal);
        item.Source.Should().Be(live.Key);
        item.ChannelHandle.Should().Be(0x51);
        item.TimestampMicroseconds.Should().Be(1_500_000);
        item.Label.Should().Be("Engine.Speed");
        item.Detail.Should().Contain("10");
    }

    [Fact]
    public async Task AppEvidenceQuery_QueriesUdsOfflineTransactions_FromReport()
    {
        var vm = new UdsLogAnalysisViewModel(
            Substitute.For<IUdsOfflineTraceLoader>(),
            new UdsOfflineAnalyzer(),
            AppShellViewModelTests.NewAiConversationVm(),
            Substitute.For<IFileDialogService>(),
            Substitute.For<IUdsExportPrompt>(),
            new DidDatabase(userJsonPath: null),
            new RoutineDatabase(userJsonPath: null),
            new OdxImportViewModel(Substitute.For<IOdxImportService>()));
        vm.Report = UdsOfflineFixtures.Report();
        var query = new AppEvidenceQuery(dataSources: new DataSourceRegistry(), udsOffline: vm);

        var page = await query.QueryAsync(
            new EvidenceQuery(EvidenceKind.UdsOfflineTransaction), CancellationToken.None);

        var item = page.Items.Should().ContainSingle().Subject;
        item.Kind.Should().Be(EvidenceKind.UdsOfflineTransaction);
        item.Source.SourceId.Should().Be("src-1");
        item.ChannelHandle.Should().Be(1);
        item.Label.Should().Contain("ReadDataByIdentifier");
    }

    [Fact]
    public async Task AppEvidenceQuery_QueriesReplayFrames_FromReplayViewModel()
    {
        var service = Substitute.For<IReplayService>();
        service.Frames.Returns(new[]
        {
            new ReplayFrame(1.5, 0x200, 1, new byte[] { 0x01 }, FrameFlags.None, false, 0x52),
        });
        service.TotalDuration.Returns(2.0);
        service.LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var dialogs = Substitute.For<IFileDialogService>();
        dialogs.ShowOpenDialog(Arg.Any<string>()).Returns("/tmp/replay.asc");
        var libraryPath = Path.Combine(Path.GetTempPath(), $"evidence-replay-{Guid.NewGuid():N}.tmtrace");
        var recentPath = Path.Combine(Path.GetTempPath(), $"evidence-recent-{Guid.NewGuid():N}.json");
        var library = new TraceSessionLibrary(
            libraryPath, NullLogger<TraceSessionLibrary>.Instance);
        var recent = new RecentSessionsService(
            NullLogger<RecentSessionsService>.Instance, recentPath);
        var dataSources = new DataSourceRegistry();
        using var replay = new ReplayViewModel(
            service, dialogs, Substitute.For<IAscContentHasher>(),
            Substitute.For<IAscLocator>(), library, recent, dataSources: dataSources);
        await replay.OpenCommand.ExecuteAsync(null);
        var query = new AppEvidenceQuery(dataSources: dataSources, replay: replay);

        var page = await query.QueryAsync(
            new EvidenceQuery(EvidenceKind.Frame), CancellationToken.None);

        var item = page.Items.Should().ContainSingle().Subject;
        item.Kind.Should().Be(EvidenceKind.Frame);
        item.Source.SourceId.Should().Be("replay");
        item.ChannelHandle.Should().Be(0x52);
        item.TimestampMicroseconds.Should().Be(1_500_000);
        item.Label.Should().Be("0x200");
    }
}
