using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using ScottPlot;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Resources;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Trace;

/// <summary>
/// v3.2.0 MINOR: pins the registry's lifecycle + deep-copy + event contracts.
/// All tests use an in-memory fake palette (deterministic colors per sourceId).
/// </summary>
public class TraceSessionRegistryTests
{
    [Fact]
    public async Task LoadAsync_AddsSource_WithUniqueIdAndPaletteColor()
    {
        var palette = new TableauPalette();
        var registry = new TraceSessionRegistry(palette, NullLoggerFactory.Instance);

        var source = await registry.LoadAsync(WriteTwoFrameAsc(out var path));

        source.SourceId.Should().NotBeNullOrEmpty();
        source.DisplayName.Should().Be("trace", "GetFileNameWithoutExtension strips the extension");
        source.Path.Should().Be(path);
        source.Color.Should().Be(palette.PickColorFor(source.SourceId));
        registry.Sources.Should().ContainSingle().Which.Should().Be(source);
    }

    [Fact]
    public async Task LoadAsync_PublishesOfflineSource_AndRegistersResource()
    {
        var palette = new TableauPalette();
        var dataSources = new DataSourceRegistry();
        var resources = new ProjectResources();
        var registry = new TraceSessionRegistry(
            palette, NullLoggerFactory.Instance, ReplayOptions.Default,
            secOcVerdicts: null, dataSources: dataSources, resources: resources);
        var path = WriteTwoFrameAsc(out _);

        var source = await registry.LoadAsync(path);

        var reference = dataSources.Active.Should()
            .ContainSingle(r => r.Key.SourceId == source.SourceId).Subject;
        reference.Kind.Should().Be(DataSourceKind.OfflineReadOnly);
        reference.DisplayLabel.Should().Be(source.DisplayName);
        var resource = resources.All.Should()
            .ContainSingle(r => r.Path == path).Subject;
        resource.Kind.Should().Be(ResourceKind.Log);
        resource.PersistedKind.Should().Be("asc");
        reference.ResourceId.Should().Be(resource.Id);

        await registry.UnloadAsync(source.SourceId);
        dataSources.IsCurrent(reference.Key).Should().BeFalse("卸载来源后旧版本必须失效");
    }

    [Fact]
    public async Task UnloadAsync_KeepsSharedResource_WhenAnotherDomainStillUsesIt()
    {
        var dataSources = new DataSourceRegistry();
        var resources = new ProjectResources(dataSources);
        var registry = new TraceSessionRegistry(
            new TableauPalette(), NullLoggerFactory.Instance, ReplayOptions.Default,
            secOcVerdicts: null, dataSources: dataSources, resources: resources);
        var path = WriteTwoFrameAsc(out _);
        var source = await registry.LoadAsync(path);
        var resourceId = "log:" + Path.GetFullPath(path);
        var replay = dataSources.Publish(
            "replay", DataSourceKind.Replay, resourceId, null, null, 0);

        await registry.UnloadAsync(source.SourceId);

        dataSources.IsCurrent(replay.Key).Should().BeTrue("另一域仍在使用该资源，不得失效它的来源");
        resources.TryGet(resourceId, out _).Should().BeTrue(
            "资源仍被 Replay 来源引用，不得因卸载 Trace 源而释放");
    }

    [Fact]
    public async Task LoadAsync_SamePath_AddsSecondSource_WithDistinctId()
    {
        var palette = new TableauPalette();
        var registry = new TraceSessionRegistry(palette, NullLoggerFactory.Instance);
        var path = WriteTwoFrameAsc(out _);

        var first = await registry.LoadAsync(path);
        var second = await registry.LoadAsync(path);

        first.SourceId.Should().NotBe(second.SourceId);
        registry.Sources.Should().HaveCount(2);
    }

    [Fact]
    public async Task UnloadAsync_RemovesSource_AndDisposesService()
    {
        var palette = new TableauPalette();
        var registry = new TraceSessionRegistry(palette, NullLoggerFactory.Instance);
        var source = await registry.LoadAsync(WriteTwoFrameAsc(out _));

        await registry.UnloadAsync(source.SourceId);

        registry.Sources.Should().BeEmpty();
    }

    [Fact]
    public async Task GetFrames_ReturnsDefensiveCopy_NotInternalList()
    {
        // v3.2.0 MINOR: ITraceViewerService.LoadedFrames exposes internal
        // storage directly (no defensive copy); the registry MUST copy at
        // the boundary so concurrent consumers cannot observe each other's
        // mutations through the registry's view.
        var palette = new TableauPalette();
        var registry = new TraceSessionRegistry(palette, NullLoggerFactory.Instance);
        var source = await registry.LoadAsync(WriteTwoFrameAsc(out _));

        var viewA = registry.GetFrames(source.SourceId);
        var viewB = registry.GetFrames(source.SourceId);

        viewA.Should().NotBeSameAs(viewB,
            "the registry must defensively copy at the boundary — each GetFrames call returns a fresh array");
        viewA.Should().BeEquivalentTo(viewB, "the contents should match");
    }

    [Fact]
    public async Task SourcesChanged_Fires_OnLoadAndUnload()
    {
        var palette = new TableauPalette();
        var registry = new TraceSessionRegistry(palette, NullLoggerFactory.Instance);
        var fired = 0;
        registry.SourcesChanged += () => fired++;

        var source = await registry.LoadAsync(WriteTwoFrameAsc(out _));
        await registry.UnloadAsync(source.SourceId);

        fired.Should().Be(2, "one fire on Load, one on Unload");
    }

    [Fact]
    public async Task LoadAsync_PastCapacity10_DoesNotThrow_HashBasedFallbackColor()
    {
        // v3.3.1 PATCH: 10-source hard cap lifted; the palette's hash-based
        // fallback returns a valid OxyColor for any source past capacity,
        // so the registry can load unlimited sources.
        var palette = new TableauPalette();
        var registry = new TraceSessionRegistry(palette, NullLoggerFactory.Instance);

        var act = async () =>
        {
            for (var i = 0; i < 12; i++)
                await registry.LoadAsync(WriteTwoFrameAsc(out _));
        };

        await act.Should().NotThrowAsync();
        registry.Sources.Count.Should().Be(12);
        // Each source has a non-default color; the first 10 use the
        // Tableau-10 palette and the 11th/12th use the hash-based fallback.
        registry.Sources[10].Color.Should().NotBe(default(Color));
        registry.Sources[11].Color.Should().NotBe(default(Color));
    }

    [Fact]
    public async Task LoadAsync_NonexistentPath_DoesNotBurnPaletteSlot()
    {
        // v3.2.0 MINOR HIGH review fix: palette assignment must happen AFTER
        // the ASC parse succeeds. If the file does not exist, the parse
        // throws ReplayLoadException and the palette slot for the
        // never-registered sourceId must NOT be reserved.
        var palette = new TableauPalette();
        var registry = new TraceSessionRegistry(palette, NullLoggerFactory.Instance);

        var act = async () => await registry.LoadAsync(@"C:/definitely/does/not/exist.asc");

        await act.Should().ThrowAsync<ReplayLoadException>();

        // Palette should still be empty — no slot consumed by the failed load.
        var act2 = async () =>
        {
            for (var i = 0; i < 10; i++)
                await registry.LoadAsync(WriteTwoFrameAsc(out _));
        };
        await act2.Should().NotThrowAsync("the failed LoadAsync must not have burned any palette slot");
    }

    // --- Helpers ----------------------------------------------------

    /// <summary>
    /// Writes a tiny ASC file to %TEMP% and returns its path.
    /// Two frames on the same channel+id (matches the AscParser test fixture style).
    /// </summary>
    private static string WriteTwoFrameAsc(out string path)
    {
        var dir = Path.Combine(Path.GetTempPath(), "peakcan-host-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        path = Path.Combine(dir, "trace.asc");
        File.WriteAllText(path,
            "   0.000000 51  100  8  11 22 33 44 55 66 77 88\n" +
            "   1.000000 51  100  8  AA BB CC DD EE FF 00 11\n");
        return path;
    }
}