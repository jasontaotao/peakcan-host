using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.Core.Replay;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceStagingTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string Asc(string name)
    {
        var source = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Can", "Logging.asc");
        var target = Path.Combine(_dir, name);
        File.Copy(source, target, overwrite: true);
        return target;
    }

    private (TraceSessionService Service, TraceSessionLibrary Library, string BundlePath) MakeService()
    {
        var bundlePath = Path.Combine(_dir, $"bundle-{Guid.NewGuid():N}.tmtrace");
        var library = new TraceSessionLibrary(bundlePath, NullLogger<TraceSessionLibrary>.Instance);
        var liveRegistry = new TraceSessionRegistry(
            Substitute.For<ITracePalette>(), NullLoggerFactory.Instance);
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        var service = new TraceSessionService(
            liveRegistry, library, dbc,
            Substitute.For<PeakCan.Host.Core.Services.IAscLocator>(),
            Substitute.For<PeakCan.Host.Core.Services.IAscContentHasher>(),
            new TraceSessionSnapshotBuilder(
                Substitute.For<PeakCan.Host.Core.Services.IAscContentHasher>()),
            NullLogger<TraceSessionService>.Instance);
        return (service, library, bundlePath);
    }

    private static TraceSessionBundleDto Bundle(string sourcePath, string bundleSourceId = "bundle-A")
        => new()
        {
            Sources =
            [
                new BundleSourceDto
                {
                    SourceId = bundleSourceId, Path = sourcePath, DisplayName = "Logging",
                },
            ],
            Playback = new BundlePlaybackDto { MasterSourceId = bundleSourceId },
            WatchedSignals =
            [
                new BundleWatchedSignalDto
                {
                    CanIdHex = "0x100", SignalName = "Sig", SourceId = bundleSourceId,
                },
            ],
            Groups =
            [
                new BundleGroupDto { Id = "g1", SignalKeys = { $"0x100.Sig.{bundleSourceId}" } },
            ],
        };

    [Fact]
    public async Task Staging_And_Commit_Migrate_Ids_And_Keep_Live_Untouched_Until_Commit()
    {
        var asc = Asc("a.asc");
        var (service, library, bundlePath) = MakeService();
        library.Save(Bundle(asc), bundlePath);

        var staging = await service.StageSessionAsync(bundlePath);

        service.Sources.Should().BeEmpty("staging 期间 live 会话不变");
        staging.MigratedMasterSourceId.Should().NotBeNull();
        staging.WatchedSignals.Single().SourceId.Should().Be(staging.MigratedMasterSourceId);
        staging.SignalGroups.Single().SignalKeys.Single().Should()
            .EndWith("." + staging.MigratedMasterSourceId);

        service.CommitStaged(staging);

        service.Sources.Should().ContainSingle();
        service.MasterSourceId.Should().Be(staging.MigratedMasterSourceId);
        service.WatchedSignals.Single().SourceId.Should().Be(staging.MigratedMasterSourceId);
    }

    [Fact]
    public async Task Commit_Stage_Performs_Zero_Load_Calls()
    {
        var asc = Asc("a.asc");
        var (service, library, bundlePath) = MakeService();
        library.Save(Bundle(asc), bundlePath);

        var spy = new SpyRegistry(new TraceSessionRegistry(
            Substitute.For<ITracePalette>(), NullLoggerFactory.Instance));
        service.StagingRegistryFactory = () => spy;

        var staging = await service.StageSessionAsync(bundlePath);
        spy.LoadCount.Should().BeGreaterThan(0, "staging 阶段必须真实加载，证明 spy 有效");

        spy.ResetCounts();
        service.CommitStaged(staging);

        spy.LoadCount.Should().Be(0);
        spy.UnloadCount.Should().Be(0);
    }

    private sealed class SpyRegistry(ITraceSessionRegistry inner) : ITraceSessionRegistry
    {
        public int LoadCount { get; private set; }
        public int UnloadCount { get; private set; }
        public void ResetCounts() { LoadCount = 0; UnloadCount = 0; }

        public IReadOnlyList<TraceSource> Sources => inner.Sources;
        public event Action? SourcesChanged { add => inner.SourcesChanged += value; remove => inner.SourcesChanged -= value; }
        public async Task<TraceSource> LoadAsync(string path, CancellationToken ct = default)
        { LoadCount++; return await inner.LoadAsync(path, ct); }
        public async Task UnloadAsync(string sourceId) { UnloadCount++; await inner.UnloadAsync(sourceId); }
        public IReadOnlyList<PeakCan.Host.Core.Replay.ReplayFrame> GetFrames(string sourceId) => inner.GetFrames(sourceId);
        public ITraceViewerService? GetService(string sourceId) => inner.GetService(sourceId);
        public ITraceSessionRegistry CreateStagingRegistry() => inner.CreateStagingRegistry();
        public IReadOnlyList<ITraceViewerService> ReplaceAll(
            IReadOnlyList<(ITraceViewerService Service, TraceSource Meta)> entries) => inner.ReplaceAll(entries);
        public IReadOnlyList<(ITraceViewerService Service, TraceSource Meta)> DetachAll() => inner.DetachAll();
        public void DisposeAllSources() => inner.DisposeAllSources();
    }

    [Fact]
    public async Task StagingLoadFailure_LeavesCurrentSessionUnchanged()
    {
        var asc = Asc("a.asc");
        var missing = Path.Combine(_dir, "gone.asc");
        var (service, library, bundlePath) = MakeService();
        var dto = Bundle(asc);
        dto.Sources.Add(new BundleSourceDto { SourceId = "bundle-B", Path = missing });
        dto.WatchedSignals.Add(new BundleWatchedSignalDto
        { CanIdHex = "0x101", SignalName = "Other", SourceId = "bundle-B" });
        library.Save(dto, bundlePath);

        // 不抛：staging 把缺失源记入 MissingPaths，不假装成功。
        var staging = await service.StageSessionAsync(bundlePath);

        staging.MissingPaths.Should().Contain(missing);
        service.Sources.Should().BeEmpty();
    }

    [Fact]
    public void Staging_Registry_Is_Not_Singleton()
    {
        var live = new TraceSessionRegistry(Substitute.For<ITracePalette>(), NullLoggerFactory.Instance);
        var a = live.CreateStagingRegistry();
        var b = live.CreateStagingRegistry();

        a.Should().NotBeSameAs(b);
        a.Should().NotBeSameAs(live);
        b.Should().NotBeSameAs(live);
    }
}
