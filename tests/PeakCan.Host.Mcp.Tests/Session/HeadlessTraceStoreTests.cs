using FluentAssertions;
using PeakCan.Host.Mcp.Session;
using Xunit;

namespace PeakCan.Host.Mcp.Tests.Session;

public sealed class HeadlessTraceStoreTests
{
    private const string AscA = "Fixtures/Can/Logging.asc";
    private const string AscB = "Fixtures/Can/gbt27930-charge-hiccup-1.3s.asc";

    [Fact]
    public async Task Load_AssignsMasterAndReportsChannels()
    {
        await using var store = new HeadlessTraceStore();
        var r = await store.LoadAsync(AscA, default);
        store.MasterSourceId.Should().Be(r.SourceId);
        store.Entries.Single().Channels.Should().Contain((ushort)1);
    }

    [Fact]
    public async Task Load_SamePathTwice_ReturnsSameSourceId()
    {
        await using var store = new HeadlessTraceStore();
        var a = await store.LoadAsync(AscA, default);
        var b = await store.LoadAsync(AscA, default);
        b.SourceId.Should().Be(a.SourceId);
        b.Duplicate.Should().BeTrue();
        store.Count.Should().Be(1);
    }

    [Fact]
    public async Task Unload_Master_FallsBackToFirstRemaining()
    {
        await using var store = new HeadlessTraceStore();
        var a = await store.LoadAsync(AscA, default);
        var b = await store.LoadAsync(AscB, default);
        (await store.UnloadAsync(a.SourceId)).Should().BeTrue();
        store.MasterSourceId.Should().Be(b.SourceId);
    }
}
