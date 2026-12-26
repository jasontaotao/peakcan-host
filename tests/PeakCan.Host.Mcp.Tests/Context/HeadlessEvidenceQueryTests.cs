using FluentAssertions;
using PeakCan.Host.Analysis.Evidence;
using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Evidence;
using PeakCan.Host.Mcp.Context;
using PeakCan.Host.Mcp.Session;
using Xunit;

namespace PeakCan.Host.Mcp.Tests.Context;

public sealed class HeadlessEvidenceQueryTests
{
    private const string Asc = "Fixtures/Can/Logging.asc";

    private static async Task<(HeadlessTraceStore Store, string SourceId)> LoadAsync()
    {
        var store = new HeadlessTraceStore();
        var result = await store.LoadAsync(Asc, default);
        return (store, result.SourceId);
    }

    [Fact]
    public async Task Frame_Query_Returns_Store_Frame_Summaries()
    {
        var (store, sourceId) = await LoadAsync();
        await using var _ = store;
        var query = new HeadlessEvidenceQuery(store);

        var page = await query.QueryAsync(
            new EvidenceQuery(EvidenceKind.Frame, MaxResults: 5), default);

        page.TotalCount.Should().Be(store.GetFrames(sourceId).Count);
        page.Items.Should().HaveCount(5);
        page.HasMore.Should().BeTrue();
        var first = page.Items[0];
        first.Kind.Should().Be(EvidenceKind.Frame);
        first.Source.Should().Be(new DataSourceKey(sourceId, 0));
        first.Label.Should().StartWith("0x");
        first.ChannelHandle.Should().NotBeNull();
    }

    [Fact]
    public async Task Frame_Query_Filters_By_Channel_TimeWindow_Source_And_Pages()
    {
        var (store, sourceId) = await LoadAsync();
        await using var _ = store;
        var query = new HeadlessEvidenceQuery(store);
        var channel = store.Entries[0].Channels[0];

        var channelPage = await query.QueryAsync(
            new EvidenceQuery(EvidenceKind.Frame, ChannelHandle: channel, MaxResults: 1000), default);
        channelPage.Items.Should().NotBeEmpty();
        channelPage.Items.Should().OnlyContain(i => i.ChannelHandle == channel);

        var timestamps = channelPage.Items.Select(i => i.TimestampMicroseconds)
            .OrderBy(t => t).ToArray();
        var from = timestamps[0];
        var to = timestamps[^1];
        var windowed = await query.QueryAsync(
            new EvidenceQuery(
                EvidenceKind.Frame,
                new DataSourceKey(sourceId, 0),
                channel,
                from,
                to,
                0,
                2), default);
        windowed.TotalCount.Should().Be(timestamps.Length);
        windowed.Items.Should().HaveCount(2);
        windowed.HasMore.Should().Be(timestamps.Length > 2);

        var offsetPage = await query.QueryAsync(
            new EvidenceQuery(EvidenceKind.Frame, Offset: 1, MaxResults: 2), default);
        offsetPage.TotalCount.Should().Be(store.GetFrames(sourceId).Count);
        offsetPage.Items.Should().HaveCount(2);
    }

    [Fact]
    public async Task One_Frame_Page_Does_Not_Materialize_The_Entire_Trace()
    {
        var (store, id) = await LoadAsync();
        await using var _ = store;
        var reader = new HeadlessEvidenceQuery(store);
        var query = new EvidenceQuery(EvidenceKind.Frame, MaxResults: 1);
        await reader.QueryAsync(query, default);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var page = await reader.QueryAsync(query, default);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        page.Items.Should().ContainSingle();
        page.TotalCount.Should().Be(store.GetFrames(id).Count);
        page.HasMore.Should().BeTrue();
        bytes.Should().BeLessThan(128 * 1024);
    }

    [Fact]
    public async Task Unmatched_Source_Revision_Returns_Empty_Page()
    {
        var (store, sourceId) = await LoadAsync();
        await using var _ = store;
        var query = new HeadlessEvidenceQuery(store);

        var page = await query.QueryAsync(
            new EvidenceQuery(EvidenceKind.Frame, new DataSourceKey(sourceId, 1)), default);

        page.Items.Should().BeEmpty();
        page.TotalCount.Should().Be(0);
        page.HasMore.Should().BeFalse();
    }

    [Theory]
    [InlineData(EvidenceKind.Signal)]
    [InlineData(EvidenceKind.UdsTransaction)]
    [InlineData(EvidenceKind.UdsOfflineTransaction)]
    [InlineData(EvidenceKind.Anomaly)]
    [InlineData(EvidenceKind.TestStep)]
    public async Task Kinds_Without_Headless_Producers_Return_Empty_Page(EvidenceKind kind)
    {
        var (store, _) = await LoadAsync();
        await using var __ = store;
        var query = new HeadlessEvidenceQuery(store);

        var page = await query.QueryAsync(new EvidenceQuery(kind), default);

        page.Items.Should().BeEmpty();
        page.TotalCount.Should().Be(0);
        page.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task Cancelled_Query_Throws()
    {
        var (store, _) = await LoadAsync();
        await using var __ = store;
        var query = new HeadlessEvidenceQuery(store);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => query.QueryAsync(new EvidenceQuery(EvidenceKind.Frame), cts.Token));
    }
}
