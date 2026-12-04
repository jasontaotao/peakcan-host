using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.HIL.Core;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Services;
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

    private (TraceSessionService Service, TraceSessionLibrary Library, string BundlePath) MakeService(
        ITraceSessionRegistry? liveRegistry = null)
    {
        var bundlePath = Path.Combine(_dir, $"bundle-{Guid.NewGuid():N}.tmtrace");
        var library = new TraceSessionLibrary(bundlePath, NullLogger<TraceSessionLibrary>.Instance);
        liveRegistry ??= new TraceSessionRegistry(
            Substitute.For<ITracePalette>(), NullLoggerFactory.Instance);
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        var service = new TraceSessionService(
            liveRegistry, library, dbc,
            Substitute.For<IAscLocator>(),
            Substitute.For<IAscContentHasher>(),
            new TraceSessionSnapshotBuilder(
                Substitute.For<IAscContentHasher>()),
            NullLogger<TraceSessionService>.Instance);
        return (service, library, bundlePath);
    }

    private ReplayViewModel MakeReplay()
    {
        var library = new TraceSessionLibrary(
            Path.Combine(_dir, $"replay-lib-{Guid.NewGuid():N}.tmtrace"),
            NullLogger<TraceSessionLibrary>.Instance);
        var recent = new RecentSessionsService(
            NullLogger<RecentSessionsService>.Instance,
            Path.Combine(_dir, $"recent-{Guid.NewGuid():N}.json"));
        return new ReplayViewModel(
            Substitute.For<IReplayService>(),
            Substitute.For<IFileDialogService>(),
            Substitute.For<IAscContentHasher>(),
            Substitute.For<IAscLocator>(),
            library,
            recent,
            NullLogger<ReplayViewModel>.Instance);
    }

    private static WorkspaceSessionBinding NewBinding(
        string resourceId, WorkspaceSourceDomain domain, string persistedSourceId)
        => new(resourceId, "v", domain, domain.ToString(), persistedSourceId,
            null, null, null, null, null, null, new());

    private static WorkspaceRestorePlan NewPlan(params WorkspaceSessionBinding[] bindings)
        => new([], bindings
                .Select(b => new WorkspaceBindingStatus(
                    b, WorkspaceLocatorOutcome.Unresolved, null, []))
                .ToList(), [], []);

    private static WorkspaceRecoveryInspection NewInspection(
        params (string ResourceId, string Path)[] paths)
        => new(
            new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>(),
            new Dictionary<string, TraceSessionBundleDto>(),
            paths.ToDictionary(p => p.ResourceId, p => p.Path, StringComparer.Ordinal));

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
        // live registry 也套 spy：commit 若偷偷调用 Load/Unload 必须被抓到。
        var liveSpy = new SpyRegistry(new TraceSessionRegistry(
            Substitute.For<ITracePalette>(), NullLoggerFactory.Instance));
        var (service, library, bundlePath) = MakeService(liveSpy);
        library.Save(Bundle(asc), bundlePath);

        var stagingSpy = new SpyRegistry(new TraceSessionRegistry(
            Substitute.For<ITracePalette>(), NullLoggerFactory.Instance));
        service.StagingRegistryFactory = () => stagingSpy;

        var staging = await service.StageSessionAsync(bundlePath);
        stagingSpy.LoadCount.Should().BeGreaterThan(0, "staging 阶段必须真实加载，证明 spy 有效");

        stagingSpy.ResetCounts();
        liveSpy.ResetCounts();
        service.CommitStaged(staging);

        stagingSpy.LoadCount.Should().Be(0);
        stagingSpy.UnloadCount.Should().Be(0);
        liveSpy.LoadCount.Should().Be(0, "commit 不得调用 live registry.LoadAsync");
        liveSpy.UnloadCount.Should().Be(0, "commit 不得调用 live registry.UnloadAsync");
    }

    [Fact]
    public async Task StageAsync_Stages_Only_First_TraceViewer_Resource_And_Warns_Skipped()
    {
        var ascA = Asc("a.asc");
        var ascB = Asc("b.asc");
        var (service, library, _) = MakeService();
        var bundleA = Path.Combine(_dir, "trace-a.tmtrace");
        var bundleB = Path.Combine(_dir, "trace-b.tmtrace");
        library.Save(Bundle(ascA, "bundle-A"), bundleA);
        library.Save(Bundle(ascB, "bundle-B"), bundleB);

        var spy = new SpyRegistry(new TraceSessionRegistry(
            Substitute.For<ITracePalette>(), NullLoggerFactory.Instance));
        service.StagingRegistryFactory = () => spy;

        var host = new WorkspaceRecoveryHost(
            service, MakeReplay(), library, new Sha256WorkspaceContentHasher());
        var plan = NewPlan(
            NewBinding("r1", WorkspaceSourceDomain.TraceViewer,
                "src:11111111-1111-1111-1111-111111111111"),
            NewBinding("r2", WorkspaceSourceDomain.TraceViewer,
                "src:22222222-2222-2222-2222-222222222222"));
        var inspection = NewInspection(("r1", bundleA), ("r2", bundleB));

        var staged = await host.StageAsync(
            inspection, plan, WorkspaceDecisionSet.Empty, CancellationToken.None);

        spy.LoadCount.Should().Be(1, "只允许 stage 第一个 TraceViewer 资源");
        staged.Warnings.Should().Contain("MultipleTraceViewerBundlesUnsupported:r2");
        staged.Warnings.Should().NotContain(
            w => w.Contains("MultipleTraceViewerBundlesUnsupported:r1", StringComparison.Ordinal));
        staged.Trace.Should().NotBeNull();
        staged.Dispose();
    }

    [Fact]
    public async Task StageAsync_Stages_Only_First_Replay_Binding_And_Warns_Skipped()
    {
        var asc = Asc("a.asc");
        var (service, library, _) = MakeService();
        var replayBundleA = Path.Combine(_dir, "replay-a.tmtrace");
        var replayBundleB = Path.Combine(_dir, "replay-b.tmtrace");
        library.Save(Bundle(asc), replayBundleA);
        library.Save(Bundle(asc), replayBundleB);

        var replay = MakeReplay();
        var created = new List<IReplayService>();
        replay.StagingServiceFactory = () =>
        {
            var svc = Substitute.For<IReplayService>();
            svc.LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.CompletedTask);
            created.Add(svc);
            return svc;
        };

        var host = new WorkspaceRecoveryHost(
            service, replay, library, new Sha256WorkspaceContentHasher());
        var plan = NewPlan(
            NewBinding("r1", WorkspaceSourceDomain.Replay,
                "src:11111111-1111-1111-1111-111111111111"),
            NewBinding("r2", WorkspaceSourceDomain.Replay,
                "src:22222222-2222-2222-2222-222222222222"));
        var inspection = NewInspection(("r1", replayBundleA), ("r2", replayBundleB));

        var staged = await host.StageAsync(
            inspection, plan, WorkspaceDecisionSet.Empty, CancellationToken.None);

        created.Should().HaveCount(1, "只允许 stage 第一个 Replay binding");
        staged.Warnings.Should().Contain("MultipleReplayBundlesUnsupported:r2");
        staged.Replay.Should().NotBeNull();
        staged.Dispose();
    }

    [Fact]
    public async Task StageAsync_Relocated_Resource_Uses_Decision_Path()
    {
        var asc = Asc("a.asc");
        var (service, library, _) = MakeService();
        var movedBundle = Path.Combine(_dir, "moved.tmtrace");
        library.Save(Bundle(asc), movedBundle);

        var spy = new SpyRegistry(new TraceSessionRegistry(
            Substitute.For<ITracePalette>(), NullLoggerFactory.Instance));
        service.StagingRegistryFactory = () => spy;

        var host = new WorkspaceRecoveryHost(
            service, MakeReplay(), library, new Sha256WorkspaceContentHasher());
        var plan = NewPlan(
            NewBinding("r1", WorkspaceSourceDomain.TraceViewer,
                "src:11111111-1111-1111-1111-111111111111"));
        // 原 bundle 已不存在（真实流程里 InspectAsync 不会产出路径），
        // Relocate 决策把它指向移动后的副本。
        var inspection = NewInspection();
        var decisions = new WorkspaceDecisionSet(
            [new WorkspaceResourceDecision("r1", WorkspaceDecisionKind.Relocate, movedBundle)],
            []);

        var staged = await host.StageAsync(
            inspection, plan, decisions, CancellationToken.None);

        staged.Trace.Should().NotBeNull("Relocate 决策路径必须用于 staging");
        spy.LoadCount.Should().Be(1);
        staged.Warnings.Should().NotContain(w => w.StartsWith("BundleMissing:", StringComparison.Ordinal));
        staged.Dispose();
    }

    [Fact]
    public async Task StageAsync_Skipped_Resource_Is_Not_Staged_And_Warns()
    {
        var asc = Asc("a.asc");
        var (service, library, _) = MakeService();
        var bundle = Path.Combine(_dir, "skip.tmtrace");
        library.Save(Bundle(asc), bundle);

        var spy = new SpyRegistry(new TraceSessionRegistry(
            Substitute.For<ITracePalette>(), NullLoggerFactory.Instance));
        service.StagingRegistryFactory = () => spy;

        var host = new WorkspaceRecoveryHost(
            service, MakeReplay(), library, new Sha256WorkspaceContentHasher());
        var plan = NewPlan(
            NewBinding("r1", WorkspaceSourceDomain.TraceViewer,
                "src:11111111-1111-1111-1111-111111111111"));
        var inspection = NewInspection(("r1", bundle));
        var decisions = new WorkspaceDecisionSet(
            [new WorkspaceResourceDecision("r1", WorkspaceDecisionKind.Skip, null)],
            []);

        var staged = await host.StageAsync(
            inspection, plan, decisions, CancellationToken.None);

        staged.Trace.Should().BeNull("Skip 的资源不得 staging");
        spy.LoadCount.Should().Be(0);
        staged.Warnings.Should().Contain("ResourceSkipped:r1");
        staged.Bindings.Should().BeEmpty("Skip 资源的 binding 不得进入 staging 结果");
        staged.Dispose();
    }

    [Fact]
    public async Task StageAsync_Chosen_Runtime_Source_Marks_Returned_Binding()
    {
        var asc = Asc("a.asc");
        var (service, library, _) = MakeService();
        var bundle = Path.Combine(_dir, "chosen.tmtrace");
        library.Save(Bundle(asc, "bundle-A"), bundle);

        var host = new WorkspaceRecoveryHost(
            service, MakeReplay(), library, new Sha256WorkspaceContentHasher());
        var plan = NewPlan(
            NewBinding("r1", WorkspaceSourceDomain.TraceViewer,
                "src:11111111-1111-1111-1111-111111111111"));
        var inspection = NewInspection(("r1", bundle));
        var decisions = new WorkspaceDecisionSet([], [
            new WorkspaceBindingDecision(
                "binding:TraceViewer:src:11111111-1111-1111-1111-111111111111",
                WorkspaceDecisionKind.UseNew, "bundle-A"),
        ]);

        var staged = await host.StageAsync(
            inspection, plan, decisions, CancellationToken.None);

        staged.Bindings.Should().ContainSingle()
            .Which.BundleSourceId.Should().Be("bundle-A");
        staged.Dispose();
    }

    [Fact]
    public async Task StageAsync_Disposes_Trace_Staging_When_Replay_Staging_Throws()
    {
        var asc = Asc("a.asc");
        var (service, library, _) = MakeService();
        var traceBundle = Path.Combine(_dir, "trace.tmtrace");
        var replayBundle = Path.Combine(_dir, "replay.tmtrace");
        library.Save(Bundle(asc), traceBundle);
        library.Save(Bundle(asc), replayBundle);

        var spy = new SpyRegistry(new TraceSessionRegistry(
            Substitute.For<ITracePalette>(), NullLoggerFactory.Instance));
        service.StagingRegistryFactory = () => spy;

        var replay = MakeReplay();
        replay.StagingServiceFactory = () => throw new InvalidOperationException("replay staging boom");

        var host = new WorkspaceRecoveryHost(
            service, replay, library, new Sha256WorkspaceContentHasher());
        var plan = NewPlan(
            NewBinding("r1", WorkspaceSourceDomain.TraceViewer,
                "src:11111111-1111-1111-1111-111111111111"),
            NewBinding("r2", WorkspaceSourceDomain.Replay,
                "src:22222222-2222-2222-2222-222222222222"));
        var inspection = NewInspection(("r1", traceBundle), ("r2", replayBundle));

        var act = () => host.StageAsync(
            inspection, plan, WorkspaceDecisionSet.Empty, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("replay staging boom");
        spy.DisposeAllSourcesCount.Should().Be(1,
            "Replay staging 失败后必须释放已 stage 的 Trace 源，不能等 GC");
    }

    [Fact]
    public async Task StageAsync_Emits_Canonical_Missing_Source_Warning_And_ReplayBundleMissing()
    {
        var asc = Asc("a.asc");
        var missing = Path.Combine(_dir, "gone.asc");
        var (service, library, _) = MakeService();
        var dto = Bundle(asc);
        dto.Sources.Add(new BundleSourceDto { SourceId = "bundle-B", Path = missing });
        var traceBundle = Path.Combine(_dir, "trace.tmtrace");
        library.Save(dto, traceBundle);

        var host = new WorkspaceRecoveryHost(
            service, MakeReplay(), library, new Sha256WorkspaceContentHasher());
        var plan = NewPlan(
            NewBinding("r1", WorkspaceSourceDomain.TraceViewer,
                "src:11111111-1111-1111-1111-111111111111"),
            NewBinding("r2", WorkspaceSourceDomain.Replay,
                "src:22222222-2222-2222-2222-222222222222"));
        // InspectAsync 对不可读的 bundle 不产出条目 → 这里模拟 TryGetValue miss。
        var inspection = NewInspection(("r1", traceBundle));

        var staged = await host.StageAsync(
            inspection, plan, WorkspaceDecisionSet.Empty, CancellationToken.None);

        staged.Warnings.Should().Contain($"BundleSourceMissing:{missing}");
        staged.Warnings.Should().NotContain($"SourceMissing:{missing}");
        staged.Warnings.Should().Contain("ReplayBundleMissing:r2");
        staged.Dispose();
    }

    [Fact]
    public void Replay_Commit_Resyncs_Mirror_State_To_New_Service()
    {
        var replay = MakeReplay();
        replay.IsPlaying = true;
        replay.Speed = 2.0;
        replay.StartTimestamp = 1.0;
        replay.EndTimestamp = 5.0;
        replay.CanIdFilterText = "0x100";
        replay.ErrorMessage = "old error";
        replay.StatusMessage = "old status";

        var newService = Substitute.For<IReplayService>();
        newService.Speed.Returns(1.0);
        newService.TotalDuration.Returns(12.0);
        newService.Loop.Returns(false);
        var staging = new ReplayStaging(
            newService, new TraceSessionBundleDto(), Path.Combine(_dir, "staged.asc"));

        replay.CommitStaged(staging);

        replay.IsLoaded.Should().BeTrue();
        replay.LoadedFilePath.Should().Be(staging.LoadPath);
        replay.TotalDuration.Should().Be(12.0);
        replay.IsPlaying.Should().BeFalse("swap 后不得沿用旧会话的播放状态");
        replay.IsPaused.Should().BeFalse();
        replay.Speed.Should().Be(1.0, "Speed 必须按新服务的默认值重新同步");
        replay.StartTimestamp.Should().BeNull();
        replay.EndTimestamp.Should().BeNull();
        replay.CanIdFilterText.Should().BeEmpty();
        replay.CanIdFilterError.Should().BeNull();
        replay.ErrorMessage.Should().BeNull("旧会话的错误不得残留");
        replay.StatusMessage.Should().Be("Ready", "旧会话的状态文案不得残留");
        newService.Received().StartTimestamp = null;
        newService.Received().EndTimestamp = null;
        newService.Received().CanIdFilter = null;
        staging.Dispose();
    }

    private sealed class SpyRegistry(ITraceSessionRegistry inner) : ITraceSessionRegistry
    {
        public int LoadCount { get; private set; }
        public int UnloadCount { get; private set; }
        public int DisposeAllSourcesCount { get; private set; }
        public void ResetCounts() { LoadCount = 0; UnloadCount = 0; }

        public IReadOnlyList<TraceSource> Sources => inner.Sources;
        public event Action? SourcesChanged { add => inner.SourcesChanged += value; remove => inner.SourcesChanged -= value; }
        public async Task<TraceSource> LoadAsync(string path, CancellationToken ct = default)
        { LoadCount++; return await inner.LoadAsync(path, ct); }
        public async Task UnloadAsync(string sourceId) { UnloadCount++; await inner.UnloadAsync(sourceId); }
        public IReadOnlyList<ReplayFrame> GetFrames(string sourceId) => inner.GetFrames(sourceId);
        public ITraceViewerService? GetService(string sourceId) => inner.GetService(sourceId);
        public ITraceSessionRegistry CreateStagingRegistry() => inner.CreateStagingRegistry();
        public IReadOnlyList<ITraceViewerService> ReplaceAll(
            IReadOnlyList<(ITraceViewerService Service, TraceSource Meta)> entries) => inner.ReplaceAll(entries);
        public IReadOnlyList<(ITraceViewerService Service, TraceSource Meta)> DetachAll() => inner.DetachAll();
        public void DisposeAllSources()
        {
            DisposeAllSourcesCount++;
            inner.DisposeAllSources();
        }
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
