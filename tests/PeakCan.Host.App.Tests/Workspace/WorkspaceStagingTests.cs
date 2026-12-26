using System.IO;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.HIL.Core;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Resources;
using PeakCan.Host.Core.Services;
using Xunit;
using static PeakCan.Host.App.Tests.Workspace.WorkspaceTestData;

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
        string resourceId, WorkspaceSourceDomain domain, string persistedSourceId,
        string? bundleSourceId = null)
        => new(resourceId, "v", domain, domain.ToString(), persistedSourceId,
            bundleSourceId, null, null, null, null, null, new());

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
            paths.ToDictionary(p => p.ResourceId, p => p.Path, StringComparer.Ordinal),
            // 生产 InspectAsync 从 parsed.Resources 带出 kind；测试按扩展名补齐，
            // 否则 raw .asc 会被误分派到 bundle 分支。
            paths.ToDictionary(p => p.ResourceId, p => KindOfPath(p.Path), StringComparer.Ordinal));

    private static WorkspaceResourceKind KindOfPath(string path)
        => Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".asc" => WorkspaceResourceKind.Asc,
            ".blf" => WorkspaceResourceKind.Blf,
            ".tmtrace" => WorkspaceResourceKind.Tmtrace,
            _ => WorkspaceResourceKind.Unknown,
        };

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
        var ascA = Asc("a.asc");
        var ascB = Asc("b.asc");
        var ascC = Asc("c.asc");
        var (service, library, bundlePath) = MakeService();
        // 两个被 watch/group 引用的源 + 一个只加载、不参与引用的源。
        library.Save(
            new TraceSessionBundleDto
            {
                Sources =
                [
                    new BundleSourceDto { SourceId = "bundle-master", Path = ascA, DisplayName = "A" },
                    new BundleSourceDto { SourceId = "bundle-other", Path = ascB, DisplayName = "B" },
                    new BundleSourceDto { SourceId = "bundle-unref", Path = ascC, DisplayName = "C" },
                ],
                Playback = new BundlePlaybackDto { MasterSourceId = "bundle-master" },
                WatchedSignals =
                [
                    new BundleWatchedSignalDto
                    { CanIdHex = "0x100", SignalName = "RPM", SourceId = "bundle-master" },
                    new BundleWatchedSignalDto
                    { CanIdHex = "0x101", SignalName = "Temp", SourceId = "bundle-other" },
                ],
                Groups =
                [
                    new BundleGroupDto
                    {
                        Id = "g1",
                        SignalKeys =
                        [
                            "0x100.RPM.bundle-master",
                            "0x101.Temp.bundle-other",
                        ],
                    },
                ],
            },
            bundlePath);

        var staging = await service.StageSessionAsync(bundlePath);

        service.Sources.Should().BeEmpty("staging 期间 live 会话不变");
        var map = staging.BundleToRuntimeSourceIds;
        map.Should().HaveCount(3, "三个 bundle 源都必须真实加载并记账");
        var loadedIds = staging.Registry.Sources.Select(s => s.SourceId).ToList();
        loadedIds.Should().HaveCount(3);
        map.Values.Should().OnlyContain(id => loadedIds.Contains(id),
            "映射值必须是 registry 真实加载出的 source id");

        var master = map["bundle-master"];
        var other = map["bundle-other"];
        var unref = map["bundle-unref"];
        master.Should().NotBe("bundle-master");
        staging.MigratedMasterSourceId.Should().Be(master);
        staging.WatchedSignals.Select(w => w.SourceId).Should().Equal(master, other);
        staging.WatchedSignals.Should().HaveCount(2);
        staging.SignalGroups.Single().SignalKeys.Should().Equal(
            $"0x100.RPM.{master}", $"0x101.Temp.{other}");
        staging.WatchedSignals.Select(w => w.SourceId).Should().NotContain(unref,
            "未被引用的源不得凭空出现在 watch 列表");
        staging.SignalGroups.Single().SignalKeys.Should().NotContain(
            key => key.EndsWith("." + unref, StringComparison.Ordinal));

        var stagedWatched = staging.WatchedSignals
            .Select(w => (w.CanIdHex, w.SignalName, w.SourceId)).ToList();
        var stagedGroupIds = staging.SignalGroups.Select(g => g.Id).ToList();
        var stagedGroupKeys = staging.SignalGroups.Single().SignalKeys.ToList();

        service.CommitStaged(staging);

        service.Sources.Should().HaveCount(3);
        service.Sources.Select(s => s.SourceId).Should().BeEquivalentTo(loadedIds);
        service.MasterSourceId.Should().Be(master);
        service.WatchedSignals.Select(w => (w.CanIdHex, w.SignalName, w.SourceId))
            .Should().Equal(stagedWatched);
        service.SignalGroups.Select(g => g.Id).Should().Equal(stagedGroupIds);
        service.SignalGroups.Single().SignalKeys.Should().Equal(stagedGroupKeys);
    }

    [Fact]
    public async Task Trace_SourceId_Map_Roundtrips()
    {
        var ascA = Asc("map-a.asc");
        var ascB = Asc("map-b.asc");
        var (service, library, bundlePath) = MakeService();
        library.Save(
            new TraceSessionBundleDto
            {
                Sources =
                [
                    new BundleSourceDto { SourceId = "bundle-A", Path = ascA },
                    new BundleSourceDto { SourceId = "bundle-B", Path = ascB },
                ],
                Playback = new BundlePlaybackDto { MasterSourceId = "bundle-A" },
                WatchedSignals =
                [
                    new BundleWatchedSignalDto
                    { CanIdHex = "0x100", SignalName = "RPM", SourceId = "bundle-A" },
                    new BundleWatchedSignalDto
                    { CanIdHex = "0x101", SignalName = "Temp", SourceId = "bundle-B" },
                ],
                Groups =
                [
                    new BundleGroupDto
                    {
                        Id = "g1",
                        SignalKeys = ["0x100.RPM.bundle-A", "0x101.Temp.bundle-B"],
                    },
                ],
            },
            bundlePath);

        var staging = await service.StageSessionAsync(bundlePath);

        var map = staging.BundleToRuntimeSourceIds;
        map.Keys.Should().BeEquivalentTo(["bundle-A", "bundle-B"]);
        var loadedIds = staging.Registry.Sources
            .Select(s => s.SourceId).ToHashSet(StringComparer.Ordinal);
        loadedIds.Should().HaveCount(2, "staging registry 必须真实加载两个源");
        map.Values.Should().OnlyContain(id => loadedIds.Contains(id),
            "BundleToRuntimeSourceIds 的值必须是真实加载 id");
        map.Values.Should().NotContain("bundle-A");
        map.Values.Should().NotContain("bundle-B");

        var expected = map.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        service.CommitStaged(staging);

        service.Sources.Select(s => s.SourceId).Should().BeEquivalentTo(expected.Values,
            "commit 后真实源 id 必须与 staging 映射一一对应（roundtrip）");
    }

    [Fact]
    public async Task StageSources_Records_Raw_Results_By_Input_Occurrence()
    {
        var ascA = Asc("dup.asc");
        var ascB = Asc("dup.asc"); // 同一路径的两次输入：必须按 occurrence 而非文件名分配
        var (service, _, _) = MakeService();

        var staging = await service.StageSourcesAsync(
            [ascA, ascB, Path.Combine(_dir, "missing.asc")]);

        staging.RawSourceResults.Should().HaveCount(3);
        staging.RawSourceResults[0].Index.Should().Be(0);
        staging.RawSourceResults[0].Path.Should().Be(ascA);
        staging.RawSourceResults[0].RuntimeSourceId.Should().NotBeNullOrEmpty();
        staging.RawSourceResults[1].RuntimeSourceId.Should().NotBeNullOrEmpty();
        staging.RawSourceResults[0].RuntimeSourceId.Should()
            .NotBe(staging.RawSourceResults[1].RuntimeSourceId);
        staging.RawSourceResults[2].RuntimeSourceId.Should().BeNull();
        staging.RawSourceResults[2].Error.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task StageAsync_StagesResources_CommitPublishes_DiscardLeavesUntouched()
    {
        var asc = Asc("resources.asc");
        var (service, library, _) = MakeService();
        var resources = new ProjectResources();
        var host = new WorkspaceRecoveryHost(
            service, MakeReplay(), library, Substitute.For<IWorkspaceContentHasher>(),
            resources: resources);
        var binding = NewBinding("r1", WorkspaceSourceDomain.TraceViewer, "src:a");
        var plan = new WorkspaceRestorePlan(
            [new WorkspaceResourceStatus("r1", WorkspaceResourceState.Ok, asc, "sha256:abc", null)],
            [new WorkspaceBindingStatus(binding, WorkspaceLocatorOutcome.Unresolved, null, [])],
            [], []);
        var inspection = NewInspection(("r1", asc));

        var staged = await host.StageAsync(
            inspection, plan, WorkspaceDecisionSet.Empty, CancellationToken.None);
        resources.All.Should().BeEmpty("暂存阶段不得污染当前工程资源台账");

        host.Commit(staged);
        staged.Dispose();

        var resource = resources.All.Should().ContainSingle(r => r.Id == "r1").Subject;
        resource.Kind.Should().Be(ResourceKind.Log);
        resource.Path.Should().Be(asc);
        resource.Fingerprint.Should().Be("sha256:abc");
        resource.PersistedKind.Should().Be("asc");

        var discarded = await host.StageAsync(
            inspection,
            new WorkspaceRestorePlan(
                [new WorkspaceResourceStatus("r2", WorkspaceResourceState.Ok, asc, "sha256:def", null)],
                [], [], []),
            WorkspaceDecisionSet.Empty, CancellationToken.None);
        discarded.Dispose();

        resources.All.Should().ContainSingle(r => r.Id == "r1",
            "未 Commit 的恢复事务必须丢弃，不得留下 r2");
    }

    [Fact]
    public async Task Commit_SwapFailure_RollsBackResourceTransaction()
    {
        var asc = Asc("rollback.asc");
        var (real, library, _) = MakeService();
        var trace = Substitute.For<ITraceSessionService>();
        trace.StageSourcesAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(ci => real.StageSourcesAsync(
                ci.ArgAt<IReadOnlyList<string>>(0), ci.ArgAt<CancellationToken>(1)));
        trace.When(t => t.CommitStaged(Arg.Any<TraceSessionStaging>()))
            .Do(_ => throw new InvalidOperationException("swap boom"));
        var resources = new ProjectResources();
        using (var seed = resources.BeginTransaction())
        {
            seed.Stage(ResourceKind.Log, "old", "old.asc", "sha256:old", persistedKind: "asc");
            seed.Commit();
        }
        var host = new WorkspaceRecoveryHost(
            trace, MakeReplay(), library, Substitute.For<IWorkspaceContentHasher>(),
            resources: resources);
        var binding = NewBinding("r1", WorkspaceSourceDomain.TraceViewer, "src:a");
        var plan = new WorkspaceRestorePlan(
            [new WorkspaceResourceStatus("r1", WorkspaceResourceState.Ok, asc, "sha256:abc", null)],
            [new WorkspaceBindingStatus(binding, WorkspaceLocatorOutcome.Unresolved, null, [])],
            [], []);
        var inspection = NewInspection(("r1", asc));
        var staged = await host.StageAsync(
            inspection, plan, WorkspaceDecisionSet.Empty, CancellationToken.None);

        var act = () => host.Commit(staged);

        act.Should().Throw<InvalidOperationException>();
        resources.All.Should().HaveCount(1,
            "swap 失败时资源台账必须回滚到提交前，不得留下已提交的新资源");
        resources.All[0].Id.Should().Be("old");
    }

    [Fact]
    public async Task Commit_AssociatesRestoredSourceWithWorkspaceResourceId_AndUnloadClearsIt()
    {
        var asc = Asc("assoc.asc");
        var dataSources = new DataSourceRegistry();
        var resources = new ProjectResources(dataSources);
        var liveRegistry = new TraceSessionRegistry(
            Substitute.For<ITracePalette>(), NullLoggerFactory.Instance,
            ReplayOptions.Default, secOcVerdicts: null,
            dataSources: dataSources, resources: resources,
            hasher: Substitute.For<IAscContentHasher>());
        var (service, library, _) = MakeService(liveRegistry);
        var host = new WorkspaceRecoveryHost(
            service, MakeReplay(), library, Substitute.For<IWorkspaceContentHasher>(),
            resources: resources);
        var binding = NewBinding("r1", WorkspaceSourceDomain.TraceViewer, "src:a");
        var plan = new WorkspaceRestorePlan(
            [new WorkspaceResourceStatus("r1", WorkspaceResourceState.Ok, asc, "sha256:abc", null)],
            [new WorkspaceBindingStatus(binding, WorkspaceLocatorOutcome.Unresolved, null, [])],
            [], []);
        var inspection = NewInspection(("r1", asc));

        var staged = await host.StageAsync(
            inspection, plan, WorkspaceDecisionSet.Empty, CancellationToken.None);
        host.Commit(staged);
        var runtimeSourceId = staged.BindingRuntimeSourceIds[binding.Key];
        staged.Dispose();

        var source = dataSources.Active.Should()
            .ContainSingle(r => r.Key.SourceId == runtimeSourceId).Subject;
        source.ResourceId.Should().Be("r1",
            "恢复来源必须关联工作区资源 id，而不是路径派生的临时 id");

        await liveRegistry.UnloadAsync(runtimeSourceId);
        resources.TryGet("r1", out _).Should().BeFalse("卸载最后一个来源后资源台账应释放 r1");
        dataSources.Active.Should().BeEmpty();
    }

    [Fact]
    public async Task StageAsync_RelocatedResource_StagesNewPathAndFingerprint()
    {
        var asc = Asc("relocated.asc");
        var movedBundle = Path.Combine(_dir, "moved-res.tmtrace");
        var library = new TraceSessionLibrary(movedBundle, NullLogger<TraceSessionLibrary>.Instance);
        library.Save(Bundle(asc), movedBundle);
        var (service, _, _) = MakeService();
        var resources = new ProjectResources();
        var host = new WorkspaceRecoveryHost(
            service, MakeReplay(), library, new Sha256WorkspaceContentHasher(),
            resources: resources);
        var binding = NewBinding("r1", WorkspaceSourceDomain.TraceViewer,
            "src:11111111-1111-1111-1111-111111111111", bundleSourceId: "bundle-A");
        var plan = new WorkspaceRestorePlan(
            [new WorkspaceResourceStatus("r1", WorkspaceResourceState.Missing,
                Path.Combine(_dir, "missing-original.tmtrace"), null, null)],
            [new WorkspaceBindingStatus(binding, WorkspaceLocatorOutcome.Unresolved, null, [])],
            [], []);
        var decisions = new WorkspaceDecisionSet(
            [new WorkspaceResourceDecision("r1", WorkspaceDecisionKind.Relocate, movedBundle)],
            []);

        var staged = await host.StageAsync(
            NewInspection(), plan, decisions, CancellationToken.None);
        host.Commit(staged);
        staged.Dispose();

        var resource = resources.All.Should().ContainSingle(r => r.Id == "r1").Subject;
        resource.Path.Should().Be(movedBundle, "Relocate 决策后的实际路径必须写回资源台账");
        resource.Fingerprint.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Commit_AssociatesBundleTraceSourceWithWorkspaceResourceId()
    {
        var asc = Asc("bundle-assoc.asc");
        var bundlePath = Path.Combine(_dir, "bundle-assoc.tmtrace");
        var bundleLibrary = new TraceSessionLibrary(bundlePath, NullLogger<TraceSessionLibrary>.Instance);
        bundleLibrary.Save(Bundle(asc), bundlePath);
        var dataSources = new DataSourceRegistry();
        var resources = new ProjectResources(dataSources);
        var liveRegistry = new TraceSessionRegistry(
            Substitute.For<ITracePalette>(), NullLoggerFactory.Instance,
            ReplayOptions.Default, secOcVerdicts: null,
            dataSources: dataSources, resources: resources);
        var (service, library, _) = MakeService(liveRegistry);
        var host = new WorkspaceRecoveryHost(
            service, MakeReplay(), bundleLibrary, Substitute.For<IWorkspaceContentHasher>(),
            resources: resources);
        var binding = NewBinding("r1", WorkspaceSourceDomain.TraceViewer,
            "src:11111111-1111-1111-1111-111111111111", bundleSourceId: "bundle-A");
        var plan = new WorkspaceRestorePlan(
            [new WorkspaceResourceStatus("r1", WorkspaceResourceState.Ok, bundlePath, "sha256:abc", null)],
            [new WorkspaceBindingStatus(binding, WorkspaceLocatorOutcome.Unresolved, null, [])],
            [], []);
        var inspection = NewInspection(("r1", bundlePath));

        var staged = await host.StageAsync(
            inspection, plan, WorkspaceDecisionSet.Empty, CancellationToken.None);
        var runtimeSourceId = staged.BindingRuntimeSourceIds[binding.Key];
        host.Commit(staged);
        staged.Dispose();

        var source = dataSources.Active.Should()
            .ContainSingle(r => r.Key.SourceId == runtimeSourceId).Subject;
        source.ResourceId.Should().Be("r1",
            "bundle 内的 Trace 源也必须关联工作区资源 id，不能用内部 asc 路径重新派生");
    }

    [Fact]
    public async Task StageAsync_Maps_Raw_Bindings_To_Runtime_By_Occurrence()
    {
        var ascA = Asc("same.asc");
        var ascB = Asc("same.asc");
        var (service, library, _) = MakeService();
        var replay = MakeReplay();
        var host = new WorkspaceRecoveryHost(
            service, replay, library, Substitute.For<IWorkspaceContentHasher>());
        var bindings = new[]
        {
            NewBinding("r1", WorkspaceSourceDomain.TraceViewer, "src:a"),
            NewBinding("r2", WorkspaceSourceDomain.TraceViewer, "src:b"),
        };
        var plan = NewPlan(bindings);
        var inspection = NewInspection(("r1", ascA), ("r2", ascB));

        var staged = await host.StageAsync(
            inspection, plan, WorkspaceDecisionSet.Empty, CancellationToken.None);

        staged.BindingRuntimeSourceIds[bindings[0].Key].Should().NotBeNullOrEmpty();
        staged.BindingRuntimeSourceIds[bindings[1].Key].Should().NotBeNullOrEmpty();
        staged.BindingRuntimeSourceIds[bindings[0].Key]
            .Should().NotBe(staged.BindingRuntimeSourceIds[bindings[1].Key]);
        staged.SourceIdentity.PersistedToRuntime[
            WorkspaceSourceIdentityResolver.CompositeKey(
                WorkspaceSourceDomain.TraceViewer, "v", "src:a")]
            .Should().Be(staged.BindingRuntimeSourceIds[bindings[0].Key]);
        staged.Dispose();
    }

    [Fact]
    public async Task SameFile_MultipleBindings_MapsByPersistedId()
    {
        // 两个资源指向同一路径：raw 配对必须按输入 occurrence，不是按路径 First。
        var asc = Asc("same-file.asc");
        var (service, library, _) = MakeService();
        var host = new WorkspaceRecoveryHost(
            service, MakeReplay(), library, Substitute.For<IWorkspaceContentHasher>());
        var first = NewBinding("r1", WorkspaceSourceDomain.TraceViewer, "src:a");
        var second = NewBinding("r2", WorkspaceSourceDomain.TraceViewer, "src:b");
        var inspection = NewInspection(("r1", asc), ("r2", asc));

        var staged = await host.StageAsync(
            inspection, NewPlan(first, second), WorkspaceDecisionSet.Empty,
            CancellationToken.None);

        var firstRuntime = staged.BindingRuntimeSourceIds[first.Key];
        var secondRuntime = staged.BindingRuntimeSourceIds[second.Key];
        firstRuntime.Should().NotBeNullOrEmpty();
        secondRuntime.Should().NotBeNullOrEmpty();
        firstRuntime.Should().NotBe(secondRuntime,
            "同文件的两个 binding 必须各自绑定一个运行时源");
        staged.SourceIdentity.PersistedToRuntime[
            WorkspaceSourceIdentityResolver.CompositeKey(
                WorkspaceSourceDomain.TraceViewer, "v", "src:a")]
            .Should().Be(firstRuntime);
        staged.SourceIdentity.PersistedToRuntime[
            WorkspaceSourceIdentityResolver.CompositeKey(
                WorkspaceSourceDomain.TraceViewer, "v", "src:b")]
            .Should().Be(secondRuntime);
        staged.Dispose();
    }

    [Fact]
    public async Task Bundle_MultiSource_BindingToRuntime()
    {
        var ascA = Asc("bundle-a.asc");
        var ascB = Asc("bundle-b.asc");
        var (service, library, _) = MakeService();
        var bundlePath = Path.Combine(_dir, "multi-source.tmtrace");
        library.Save(
            new TraceSessionBundleDto
            {
                Sources =
                [
                    new BundleSourceDto { SourceId = "bundle-A", Path = ascA, DisplayName = "A" },
                    new BundleSourceDto { SourceId = "bundle-B", Path = ascB, DisplayName = "B" },
                ],
                Playback = new BundlePlaybackDto { MasterSourceId = "bundle-A" },
                WatchedSignals =
                [
                    new BundleWatchedSignalDto
                    { CanIdHex = "0x100", SignalName = "SigA", SourceId = "bundle-A" },
                    new BundleWatchedSignalDto
                    { CanIdHex = "0x101", SignalName = "SigB", SourceId = "bundle-B" },
                ],
                Groups =
                [
                    new BundleGroupDto
                    {
                        Id = "g1",
                        SignalKeys = ["0x100.SigA.bundle-A", "0x101.SigB.bundle-B"],
                    },
                ],
            },
            bundlePath);
        var host = new WorkspaceRecoveryHost(
            service, MakeReplay(), library, Substitute.For<IWorkspaceContentHasher>());
        var bindingA = NewBinding(
            "r1", WorkspaceSourceDomain.TraceViewer, "src:a", "bundle-A");
        var bindingB = NewBinding(
            "r1", WorkspaceSourceDomain.TraceViewer, "src:b", "bundle-B");

        var staged = await host.StageAsync(
            NewInspection(("r1", bundlePath)), NewPlan(bindingA, bindingB),
            WorkspaceDecisionSet.Empty, CancellationToken.None);

        staged.Trace.Should().NotBeNull();
        var runtimeA = staged.Trace!.BundleToRuntimeSourceIds["bundle-A"];
        var runtimeB = staged.Trace.BundleToRuntimeSourceIds["bundle-B"];
        runtimeA.Should().NotBe(runtimeB);
        staged.BindingRuntimeSourceIds[bindingA.Key].Should().Be(runtimeA);
        staged.BindingRuntimeSourceIds[bindingB.Key].Should().Be(runtimeB);
        staged.SourceIdentity.PersistedToRuntime[
            WorkspaceSourceIdentityResolver.CompositeKey(
                WorkspaceSourceDomain.TraceViewer, "v", "src:a")]
            .Should().Be(runtimeA);
        staged.SourceIdentity.PersistedToRuntime[
            WorkspaceSourceIdentityResolver.CompositeKey(
                WorkspaceSourceDomain.TraceViewer, "v", "src:b")]
            .Should().Be(runtimeB);
        staged.Dispose();
    }

    [Fact]
    public void SourceIdentityResolver_Rejects_OneToMany_Mappings()
    {
        Action sameRuntime = () => _ = new WorkspaceSourceIdentityResolver(
        [
            (WorkspaceSourceDomain.TraceViewer, "v", "src:a", "runtime-x"),
            (WorkspaceSourceDomain.TraceViewer, "v", "src:b", "runtime-x"),
        ]);
        Action samePersisted = () => _ = new WorkspaceSourceIdentityResolver(
        [
            (WorkspaceSourceDomain.TraceViewer, "v", "src:a", "runtime-x"),
            (WorkspaceSourceDomain.TraceViewer, "v", "src:a", "runtime-y"),
        ]);

        sameRuntime.Should().Throw<InvalidOperationException>(
            "同一 runtime 对应多个 persisted id 属于一对多");
        samePersisted.Should().Throw<InvalidOperationException>(
            "同一 persisted id 对应多个 runtime 属于一对多");
    }

    [Fact]
    public void SourceIdentityMap_RemapPersisted_Rewrites_BothDirections()
    {
        var first = NewBinding("r1", WorkspaceSourceDomain.TraceViewer, "src:old1");
        var second = NewBinding("r2", WorkspaceSourceDomain.TraceViewer, "src:old2");
        var map = WorkspaceSourceIdentityMap.FromBindingRuntimeMap(
            [first, second],
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [first.Key] = "runtime-x",
                [second.Key] = "runtime-y",
            });

        var remapped = map.RemapPersisted(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["src:old1"] = "src:new1",
                ["src:old2"] = "src:new2",
            });

        remapped.PersistedToRuntime[
            WorkspaceSourceIdentityResolver.CompositeKey(
                WorkspaceSourceDomain.TraceViewer, "v", "src:new1")]
            .Should().Be("runtime-x");
        remapped.RuntimeToPersisted[
            WorkspaceSourceIdentityResolver.CompositeKey(
                WorkspaceSourceDomain.TraceViewer, "v", "runtime-x")]
            .Should().Be("src:new1", "resolver 的 runtime→persisted 也必须换到新 id");
        remapped.PersistedToRuntime.Should().NotContainKey(
            WorkspaceSourceIdentityResolver.CompositeKey(
                WorkspaceSourceDomain.TraceViewer, "v", "src:old1"),
            "UseAsNew 后旧 persisted id 不再是 resolver 的身份");

        map.RemapPersisted(new Dictionary<string, string>())
            .Should().BeSameAs(map, "无 UseAsNew 时身份映射必须原样保留");

        Action collision = () => map.RemapPersisted(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["src:old1"] = "src:new",
                ["src:old2"] = "src:new",
            });
        collision.Should().Throw<InvalidOperationException>(
            "remap 后同一 persisted id 对应多个 runtime 仍是一对多");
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
    public async Task StageAsync_Partial_Bundle_Leaves_Resource_Original_When_A_Binding_Is_Unrestored()
    {
        // 资源级 restored 只有在全部 staged binding 都成功时成立：否则之后
        // 卸载唯一成功源会写出 binding 指向不存在资源的悬空文档。
        var asc = Asc("partial.asc");
        var missing = Path.Combine(_dir, "partial-gone.asc");
        var (service, library, _) = MakeService();
        var dto = Bundle(asc, "bundle-A");
        dto.Sources.Add(new BundleSourceDto { SourceId = "bundle-B", Path = missing });
        var bundlePath = Path.Combine(_dir, "partial.tmtrace");
        library.Save(dto, bundlePath);

        var b1 = new WorkspaceSessionBinding(
            "r1", "v", WorkspaceSourceDomain.TraceViewer, "TraceViewer",
            "src:11111111-1111-1111-1111-111111111111", "bundle-A",
            null, null, null, null, null, new());
        var b2 = new WorkspaceSessionBinding(
            "r1", "v", WorkspaceSourceDomain.TraceViewer, "TraceViewer",
            "src:22222222-2222-2222-2222-222222222222", "bundle-B",
            null, null, null, null, null, new());
        var plan = NewPlan(b1, b2);
        var inspection = new WorkspaceRecoveryInspection(
            new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>(),
            new Dictionary<string, TraceSessionBundleDto> { ["r1"] = dto },
            new Dictionary<string, string> { ["r1"] = bundlePath },
            new Dictionary<string, WorkspaceResourceKind>
            {
                ["r1"] = WorkspaceResourceKind.Tmtrace,
            });
        var host = new WorkspaceRecoveryHost(
            service, MakeReplay(), library, new Sha256WorkspaceContentHasher());

        var staged = await host.StageAsync(
            inspection, plan, WorkspaceDecisionSet.Empty, CancellationToken.None);

        staged.RestoredBindingKeys.Should().Contain(b1.Key);
        staged.RestoredBindingKeys.Should().NotContain(b2.Key);
        staged.RestoredResourceIds.Should().BeEmpty(
            "只要还有未恢复 binding，资源必须留在 Original 底座");
        staged.Trace.Should().NotBeNull();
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

    [Fact]
    public async Task Commit_Swap_Failure_Leaves_No_Half_State()
    {
        var oldAsc = Asc("old.asc");
        var newAsc = Asc("new.asc");
        var liveRegistry = new TraceSessionRegistry(
            Substitute.For<ITracePalette>(), NullLoggerFactory.Instance);
        var (service, library, _) = MakeService(liveRegistry);

        // 预置一个真实旧会话：旧源 + master/watch/group/filter 全非空。
        var oldBundle = Path.Combine(_dir, "old.tmtrace");
        library.Save(Bundle(oldAsc, "bundle-old"), oldBundle);
        var oldStaging = await service.StageSessionAsync(oldBundle);
        service.CommitStaged(oldStaging);

        var oldSourceIds = service.Sources.Select(s => s.SourceId).ToList();
        oldSourceIds.Should().ContainSingle("fixture 必须真的建立旧会话");
        var oldMaster = service.MasterSourceId;
        oldMaster.Should().NotBeNull();
        var oldWatched = service.WatchedSignals.Select(w => w.SignalKey).ToList();
        var oldGroups = service.SignalGroups.Select(g => g.Id).ToList();
        var oldFilter = service.GlobalCanIdFilter;
        oldWatched.Should().NotBeEmpty();
        oldGroups.Should().NotBeEmpty();

        // 新 bundle + 工作区文档（资源指纹合法 → 计划无需决策，直接 staging）。
        var newBundle = Path.Combine(_dir, "new.tmtrace");
        library.Save(Bundle(newAsc, "bundle-new"), newBundle);
        var hasher = new Sha256WorkspaceContentHasher();
        var fingerprint = await hasher.ComputeAsync(newBundle);
        var workspacePath = Path.Combine(_dir, "half-state.pcworkspace.json");
        var document = new WorkspaceDocument(
            1, "half-state", null,
            [
                new WorkspaceViewEntry(
                    "trace", "trace", WorkspaceLifecycle.Visible, new JsonObject(), null),
                new WorkspaceViewEntry(
                    "traceviewer", "traceviewer", WorkspaceLifecycle.Visible,
                    new JsonObject(), null),
            ],
            new WorkspaceDockTree(
                DockNodeJson.Write(new DockTabs(["trace", "traceviewer"], 0)),
                "trace", [], null),
            null,
            new JsonArray(new JsonObject
            {
                ["id"] = "r1", ["kind"] = "tmtrace", ["path"] = newBundle,
                ["pathKind"] = "absolute", ["fingerprint"] = fingerprint,
            }),
            new JsonArray(new JsonObject
            {
                ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
                ["sourceDomain"] = "TraceViewer",
                ["persistedSourceId"] = "src:11111111-1111-1111-1111-111111111111",
                ["bundleSourceId"] = "bundle-new",
            }),
            null, null, new JsonArray(), new JsonObject(), null, null);
        var store = new WorkspaceStore(new WorkspaceFileStore());
        store.Save(document, workspacePath).Ok.Should().BeTrue();
        var before = File.ReadAllBytes(workspacePath);

        var shell = new TestWorkspaceShellAdapter();
        shell.Views.AddRange([
            new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible),
            new WorkspaceLiveView("traceviewer", "traceviewer", ViewInstanceState.Visible),
        ]);
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), new WorkspaceSession(), shell,
            new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance,
            new WorkspaceRecoveryHost(service, MakeReplay(), library, hasher),
            new NeverAskedChoicePrompt(), hasher);

        // swap 后、状态提交前抛异常：必须回滚而不是留下“新源 + 旧 master/watch”。
        service.AfterCommitSourcesForTest =
            () => throw new InvalidOperationException("post-swap state boom");

        var result = await coordinator.OpenAsync(workspacePath, null);

        result.Ok.Should().BeFalse();
        result.Message.Should().Contain("部分恢复");
        result.Warnings.Should().Contain("CommitFailed");
        coordinator.Session.CurrentPath.Should().BeNull();
        coordinator.Session.IsDirty.Should().BeTrue();
        coordinator.IsPartialRestore.Should().BeTrue();
        File.ReadAllBytes(workspacePath).Should().Equal(before,
            "提交失败不得改写原工作区文件");

        // 回滚后 live 会话逐项等于操作前快照，且旧服务未提前释放。
        service.LastCommitRolledBackForTest.Should().BeTrue(
            "post-swap 失败必须走成功回滚分支");
        service.LastCommitRollbackDisposedForTest.Should().Be(1,
            "回滚必须释放本次换入的 staging 新源且只释放一次");
        service.Sources.Select(s => s.SourceId).Should().Equal(oldSourceIds,
            "不得残留新源");
        service.MasterSourceId.Should().Be(oldMaster);
        service.GlobalCanIdFilter.Should().Be(oldFilter);
        service.WatchedSignals.Select(w => w.SignalKey).Should().Equal(oldWatched);
        service.SignalGroups.Select(g => g.Id).Should().Equal(oldGroups);
        liveRegistry.GetFrames(oldSourceIds[0]).Should().NotBeEmpty(
            "旧源必须仍在 live registry 中可用，不能被回滚提前释放");
    }

    [Fact]
    public async Task Restored_Tmtrace_Workspace_Saves_Without_Corrupt_Resource_Reference()
    {
        // Critical 1：bundle 恢复后 live 源是 .asc，但工作区资源是 .tmtrace。
        // 保存投影必须复用原 tmtrace 资源，不得派生路径资源而让 binding 悬空。
        const string persisted = "src:11111111-1111-1111-1111-111111111111";
        var asc = Asc("tmtrace-save.asc");
        var (service, library, bundlePath) = MakeService();
        library.Save(Bundle(asc, "bundle-A"), bundlePath);
        var hasher = new Sha256WorkspaceContentHasher();
        var bundleFingerprint = await hasher.ComputeAsync(bundlePath);
        var storedBundlePath = Path.GetFileName(bundlePath);

        var store = new WorkspaceStore(new WorkspaceFileStore());
        var workspacePath = Path.Combine(_dir, "tmtrace-ws.pcworkspace.json");
        var document = DocumentWithState("""{"zoom":1}""") with
        {
            Resources = new JsonArray(new JsonObject
            {
                ["id"] = "r1", ["kind"] = "tmtrace", ["path"] = storedBundlePath,
                ["pathKind"] = "relative", ["fingerprint"] = bundleFingerprint,
            }),
            SessionBindings = new JsonArray(new JsonObject
            {
                ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
                ["sourceDomain"] = "TraceViewer",
                ["persistedSourceId"] = persisted,
                ["bundleSourceId"] = "bundle-A",
            }),
        };
        store.Save(document, workspacePath).Ok.Should().BeTrue();

        var shell = new TestWorkspaceShellAdapter();
        shell.Views.AddRange([
            new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible),
            new WorkspaceLiveView("traceviewer", "traceviewer", ViewInstanceState.Visible),
        ]);
        var host = new WorkspaceRecoveryHost(service, MakeReplay(), library, hasher);
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), new WorkspaceSession(), shell,
            new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance, host,
            new NeverAskedChoicePrompt(), hasher);

        var opened = await coordinator.OpenAsync(workspacePath, null);
        opened.Ok.Should().BeTrue(opened.Message);
        var saved = await coordinator.SaveCoreAsync();
        saved.Ok.Should().BeTrue(saved.Message);

        var reloaded = store.Load(workspacePath);
        reloaded.Error.Should().BeNull(
            "保存结果必须能被生产 Loader 接受，不得出现悬空 resourceId");
        var loaded = reloaded.Document!;
        loaded.Resources.Should().ContainSingle()
            .Which["id"]!.GetValue<string>().Should().Be("r1");
        loaded.Resources[0]!["kind"]!.GetValue<string>().Should().Be("tmtrace");
        loaded.Resources[0]!["path"]!.GetValue<string>().Should().Be(storedBundlePath);
        loaded.SessionBindings.Should().ContainSingle()
            .Which["resourceId"]!.GetValue<string>().Should().Be("r1");
        loaded.SessionBindings[0]!["persistedSourceId"]!.GetValue<string>()
            .Should().Be(persisted);
    }

    [Fact]
    public async Task Replay_StageFileAsync_Loads_Fresh_Service_And_Commits()
    {
        var library = new TraceSessionLibrary(
            Path.Combine(_dir, $"replay-lib-{Guid.NewGuid():N}.tmtrace"),
            NullLogger<TraceSessionLibrary>.Instance);
        var recent = new RecentSessionsService(
            NullLogger<RecentSessionsService>.Instance,
            Path.Combine(_dir, $"recent-{Guid.NewGuid():N}.json"));
        var liveService = Substitute.For<IReplayService>();
        liveService.Loop.Returns(false);
        liveService.Speed.Returns(1.0);
        var replay = new ReplayViewModel(
            liveService,
            Substitute.For<IFileDialogService>(),
            Substitute.For<IAscContentHasher>(),
            Substitute.For<IAscLocator>(),
            library,
            recent,
            NullLogger<ReplayViewModel>.Instance);
        var freshService = Substitute.For<IReplayService>();
        freshService.Loop.Returns(false);
        freshService.Speed.Returns(1.0);
        freshService.TotalDuration.Returns(42.0);
        var created = 0;
        replay.StagingServiceFactory = () =>
        {
            created++;
            return freshService;
        };
        var rawPath = Path.Combine(_dir, "replay-raw.asc");
        File.WriteAllText(rawPath, "payload");

        var staging = await replay.StageFileAsync(rawPath);

        created.Should().Be(1, "raw 文件恢复必须使用隔离服务工厂");
        await freshService.Received(1).LoadAsync(
            rawPath, Arg.Any<CancellationToken>());
        await liveService.DidNotReceive().LoadAsync(
            Arg.Any<string>(), Arg.Any<CancellationToken>());
        replay.LoadedFilePath.Should().BeNull("commit 前 live 会话不得变化");
        replay.IsLoaded.Should().BeFalse();
        staging.Dto.Sources.Should().ContainSingle()
            .Which.Path.Should().Be(rawPath);

        replay.CommitStaged(staging);

        // 换入 staging 服务前必须停掉旧服务（CommitStaged 的既有契约）。
        liveService.Received(1).Stop();
        replay.LoadedFilePath.Should().Be(rawPath);
        replay.IsLoaded.Should().BeTrue();
        replay.TotalDuration.Should().Be(42.0);
    }

    [Fact]
    public async Task Restored_MultiSource_Tmtrace_Saves_One_Bundle_Resource_And_No_Phantom_Asc()
    {
        // Important 1：两个源共享同一个 bundle 资源时，每个源路径都必须登记到该
        // 资源 id；保存结果只能是 1 个 tmtrace 资源，不能多出 N-1 个 asc 资源。
        const string firstId = "src:11111111-1111-1111-1111-111111111111";
        const string secondId = "src:22222222-2222-2222-2222-222222222222";
        var ascA = Asc("multi-a.asc");
        var ascB = Asc("multi-b.asc");
        var (service, library, bundlePath) = MakeService();
        library.Save(new TraceSessionBundleDto
        {
            Sources =
            [
                new BundleSourceDto { SourceId = "bundle-A", Path = ascA, DisplayName = "A" },
                new BundleSourceDto { SourceId = "bundle-B", Path = ascB, DisplayName = "B" },
            ],
            Playback = new BundlePlaybackDto { MasterSourceId = "bundle-A" },
        }, bundlePath);
        var hasher = new Sha256WorkspaceContentHasher();
        var bundleFingerprint = await hasher.ComputeAsync(bundlePath);
        var storedBundlePath = Path.GetFileName(bundlePath);

        var store = new WorkspaceStore(new WorkspaceFileStore());
        var workspacePath = Path.Combine(_dir, "multi-ws.pcworkspace.json");
        var document = DocumentWithState("""{"zoom":1}""") with
        {
            Resources = new JsonArray(new JsonObject
            {
                ["id"] = "r1", ["kind"] = "tmtrace", ["path"] = storedBundlePath,
                ["pathKind"] = "relative", ["fingerprint"] = bundleFingerprint,
            }),
            SessionBindings = new JsonArray(
                new JsonObject
                {
                    ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
                    ["sourceDomain"] = "TraceViewer",
                    ["persistedSourceId"] = firstId,
                    ["bundleSourceId"] = "bundle-A",
                },
                new JsonObject
                {
                    ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
                    ["sourceDomain"] = "TraceViewer",
                    ["persistedSourceId"] = secondId,
                    ["bundleSourceId"] = "bundle-B",
                }),
        };
        store.Save(document, workspacePath).Ok.Should().BeTrue();

        var shell = new TestWorkspaceShellAdapter();
        shell.Views.AddRange([
            new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible),
            new WorkspaceLiveView("traceviewer", "traceviewer", ViewInstanceState.Visible),
        ]);
        var host = new WorkspaceRecoveryHost(service, MakeReplay(), library, hasher);
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), new WorkspaceSession(), shell,
            new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance, host,
            new NeverAskedChoicePrompt(), hasher);

        var opened = await coordinator.OpenAsync(workspacePath, null);
        opened.Ok.Should().BeTrue(opened.Message);
        var saved = await coordinator.SaveCoreAsync();
        saved.Ok.Should().BeTrue(saved.Message);

        var reloaded = store.Load(workspacePath);
        reloaded.Error.Should().BeNull();
        var resources = reloaded.Document!.Resources;
        resources.Should().ContainSingle("同一 bundle 的两个源只能写回一个 bundle 资源");
        var resource = resources[0]!;
        resource["id"]!.GetValue<string>().Should().Be("r1");
        resource["kind"]!.GetValue<string>().Should().Be("tmtrace");
        resource["path"]!.GetValue<string>().Should().Be(storedBundlePath);
        resources.Should().NotContain(
            r => r!["kind"]!.GetValue<string>() == "asc",
            "显式 bundle 源不得再派生 asc 路径资源");
        reloaded.Document.SessionBindings.Should().HaveCount(2);
        reloaded.Document.SessionBindings.Should().OnlyContain(
            b => b!["resourceId"]!.GetValue<string>() == "r1");
    }

    [Fact]
    public async Task Replay_Bundle_Capture_Tags_Bundle_Resource_Only_While_Staged_Path_Is_Loaded()
    {
        // Important 2：bundle 恢复后用户直接改开另一个 raw 文件，捕获必须按 raw
        // 资源保存新路径，不能继续打旧 bundle 资源 id。
        await RunScenario(keepStagedPath: true);
        await RunScenario(keepStagedPath: false);

        async Task RunScenario(bool keepStagedPath)
        {
            var tag = keepStagedPath ? "staged" : "direct";
            var replaySource = Asc($"replay-bundle-src-{tag}.asc");
            var (service, library, _) = MakeService();
            var bundlePath = Path.Combine(_dir, $"replay-{tag}.tmtrace");
            var hasher = new Sha256WorkspaceContentHasher();
            var sourceFingerprint = await hasher.ComputeAsync(replaySource);
            library.Save(new TraceSessionBundleDto
            {
                Sources =
                [
                    new BundleSourceDto
                    {
                        SourceId = "bundle-R", Path = replaySource, DisplayName = "Replay",
                        ContentHash = sourceFingerprint!["sha256:".Length..],
                    },
                ],
                Playback = new BundlePlaybackDto { MasterSourceId = "bundle-R" },
            }, bundlePath);
            var bundleFingerprint = await hasher.ComputeAsync(bundlePath);

            var store = new WorkspaceStore(new WorkspaceFileStore());
            var workspacePath = Path.Combine(_dir, $"replay-{tag}-ws.pcworkspace.json");
            var document = new WorkspaceDocument(
                1, "replay-ws", null,
                [
                    new WorkspaceViewEntry(
                        "replay", "replay", WorkspaceLifecycle.Visible, new JsonObject(), null),
                ],
                new WorkspaceDockTree(
                    DockNodeJson.Write(new DockLeaf("replay")), "replay", [], null),
                null,
                new JsonArray(new JsonObject
                {
                    ["id"] = "r1", ["kind"] = "tmtrace",
                    ["path"] = Path.GetFileName(bundlePath), ["pathKind"] = "relative",
                    ["fingerprint"] = bundleFingerprint,
                }),
                new JsonArray(new JsonObject
                {
                    ["resourceId"] = "r1", ["viewInstance"] = "replay",
                    ["sourceDomain"] = "Replay",
                    ["persistedSourceId"] = "src:11111111-1111-1111-1111-111111111111",
                    ["sourceFingerprint"] = sourceFingerprint,
                }),
                null, null, new JsonArray(), new JsonObject(), null, null);
            store.Save(document, workspacePath).Ok.Should().BeTrue();

            var replay = MakeReplay();
            replay.StagingServiceFactory = () =>
            {
                var stagingService = Substitute.For<IReplayService>();
                stagingService.Loop.Returns(false);
                stagingService.Speed.Returns(1.0);
                stagingService.LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(Task.CompletedTask);
                return stagingService;
            };
            var host = new WorkspaceRecoveryHost(service, replay, library, hasher);
            var shell = new TestWorkspaceShellAdapter();
            shell.Views.Add(
                new WorkspaceLiveView("replay", "replay", ViewInstanceState.Visible));
            var coordinator = new WorkspaceCoordinator(
                store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
                new WorkspaceViewStateCodecRegistry(), new WorkspaceSession(), shell,
                new AlwaysSavePrompt(), new RecordingRecent(),
                NullLogger<WorkspaceCoordinator>.Instance, host,
                new NeverAskedChoicePrompt(), hasher);

            var opened = await coordinator.OpenAsync(workspacePath, null);
            opened.Ok.Should().BeTrue(opened.Message);
            replay.LoadedFilePath.Should().Be(Path.GetFullPath(replaySource));

            string? directLoad = null;
            if (!keepStagedPath)
            {
                directLoad = Path.Combine(_dir, "replay-direct.asc");
                File.WriteAllText(directLoad, "direct-load");
                replay.LoadedFilePath = directLoad;
            }

            var saved = await coordinator.SaveCoreAsync();
            saved.Ok.Should().BeTrue(saved.Message);
            var reloaded = store.Load(workspacePath);
            reloaded.Error.Should().BeNull();
            var resources = reloaded.Document!.Resources;
            resources.Should().ContainSingle();
            var resource = resources[0]!;

            if (keepStagedPath)
            {
                resource["id"]!.GetValue<string>().Should().Be("r1");
                resource["kind"]!.GetValue<string>().Should().Be(
                    "tmtrace", "LoadedFilePath 仍是 bundle 恢复路径时必须复用 bundle 资源");
                reloaded.Document.SessionBindings.Should().ContainSingle()
                    .Which["resourceId"]!.GetValue<string>().Should().Be("r1");
            }
            else
            {
                resource["kind"]!.GetValue<string>().Should().Be(
                    "asc", "直接打开 raw 文件后必须写 raw 资源，而不是旧 bundle 资源");
                Path.GetFullPath(Path.Combine(
                        Path.GetDirectoryName(workspacePath)!,
                        resource["path"]!.GetValue<string>()))
                    .Should().Be(Path.GetFullPath(directLoad!),
                        "新 raw 路径必须真正写入工作区");
                reloaded.Document.SessionBindings.Should().ContainSingle()
                    .Which["resourceId"]!.GetValue<string>()
                    .Should().Be(resource["id"]!.GetValue<string>());
            }
        }
    }

    [Fact]
    public async Task Raw_Asc_Workspace_Roundtrips_Through_Real_Trace_Session()
    {
        // C1 端到端：生产捕获记录 raw .asc（不是 .tmtrace）。保存 → 清空 live
        // 会话 → 全新 service/host 打开同一文档，必须恢复源而不是停在 Unresolved。
        var asc = Asc("raw-e2e.asc");
        var liveRegistry = new TraceSessionRegistry(
            Substitute.For<ITracePalette>(), NullLoggerFactory.Instance);
        var (service, library, _) = MakeService(liveRegistry);
        var live = await liveRegistry.LoadAsync(asc);
        var channel = live.ChannelDbcs.Snapshot.Keys.Min();
        var dbcPath = Path.Combine(_dir, "raw-e2e.dbc");
        await File.WriteAllTextAsync(dbcPath, "VERSION \"\"\nNS_ :\nBS_ :\nBU_: ECU1\nBO_ 256 ChDbc: 8 ECU1\n");
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        await dbc.LoadAsync(dbcPath);
        live.ChannelDbcs.Bind(channel, dbc.Current!, dbc.ContentHash);
        var hasher = new Sha256WorkspaceContentHasher();
        var host = new WorkspaceRecoveryHost(service, MakeReplay(), library, hasher);
        var captured = await host.CaptureLiveSourcesAsync(CancellationToken.None);
        captured.Should().ContainSingle()
            .Which.BundleSourceId.Should().BeNull("raw 源没有 bundle 身份");

        var store = new WorkspaceStore(new WorkspaceFileStore());
        var workspacePath = Path.Combine(_dir, "raw-ws.pcworkspace.json");
        store.Save(DocumentWithState("""{"zoom":1}"""), workspacePath).Ok.Should().BeTrue();
        var shell = new TestWorkspaceShellAdapter();
        shell.Views.AddRange([
            new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible),
            new WorkspaceLiveView("traceviewer", "traceviewer", ViewInstanceState.Visible),
        ]);
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), new WorkspaceSession(), shell,
            new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance, host,
            new NeverAskedChoicePrompt(), hasher);

        (await coordinator.OpenAsync(workspacePath, null)).Ok.Should().BeTrue();
        var saved = await coordinator.SaveCoreAsync();
        saved.Ok.Should().BeTrue(saved.Message);
        var savedDocument = store.Load(workspacePath).Document!;
        savedDocument.Resources.Should().ContainSingle()
            .Which["kind"]!.GetValue<string>().Should().Be("asc");

        // 模拟重启：旧 live 会话彻底消失。
        foreach (var source in liveRegistry.Sources.ToList())
            await liveRegistry.UnloadAsync(source.SourceId);
        liveRegistry.Sources.Should().BeEmpty();

        var freshRegistry = new TraceSessionRegistry(
            Substitute.For<ITracePalette>(), NullLoggerFactory.Instance);
        var (freshService, freshLibrary, _) = MakeService(freshRegistry);
        var freshHost = new WorkspaceRecoveryHost(
            freshService, MakeReplay(), freshLibrary, hasher);
        var freshShell = new TestWorkspaceShellAdapter();
        freshShell.Views.AddRange([
            new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible),
            new WorkspaceLiveView("traceviewer", "traceviewer", ViewInstanceState.Visible),
        ]);
        var freshCoordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), new WorkspaceSession(), freshShell,
            new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance, freshHost,
            new NeverAskedChoicePrompt(), hasher);

        var opened = await freshCoordinator.OpenAsync(workspacePath, null);

        opened.Ok.Should().BeTrue(opened.Message);
        opened.Warnings.Should().NotContain(w =>
            w.StartsWith("BundleMissing", StringComparison.Ordinal)
            || w.Contains("Unresolved", StringComparison.Ordinal));
        freshService.Sources.Should().ContainSingle("raw ASC 必须被真实加载");
        var restored = freshService.Sources[0];
        restored.Path.Should().Be(Path.GetFullPath(asc));
        restored.DisplayName.Should().Be("raw-e2e");
        var binding = restored.ChannelDbcs[channel];
        binding.Shared.Should().BeFalse();
        binding.Document!.SourcePath.Should().Be(dbcPath);
        binding.Hash.Should().Be(dbc.ContentHash);
        freshService.MasterSourceId.Should().Be(
            restored.SourceId, "raw 恢复以首个成功加载源为 master");
        freshService.WatchedSignals.Should().BeEmpty("raw 恢复没有 bundle watch 数据");
        freshService.SignalGroups.Should().BeEmpty("raw 恢复没有 bundle group 数据");
    }

    [Fact]
    public async Task Raw_Asc_Missing_Relocate_Restores_New_Copy_And_Keeps_Identity()
    {
        // C1 回归：缺失 raw 文件 Relocate 到现存副本后必须真实恢复，稳定身份不变。
        const string persisted = "src:11111111-1111-1111-1111-111111111111";
        const string staleFp = "sha256:" + "0000000000000000000000000000000000000000000000000000000000000000";
        var copy = Asc("relocated.asc");
        var hasher = new Sha256WorkspaceContentHasher();
        var fingerprint = await hasher.ComputeAsync(copy);

        var store = new WorkspaceStore(new WorkspaceFileStore());
        var workspacePath = Path.Combine(_dir, "relocate-ws.pcworkspace.json");
        var document = DocumentWithState("""{"zoom":1}""") with
        {
            Resources = new JsonArray(new JsonObject
            {
                ["id"] = "r1", ["kind"] = "asc", ["path"] = "missing.asc",
                ["pathKind"] = "relative", ["fingerprint"] = staleFp,
            }),
            SessionBindings = new JsonArray(new JsonObject
            {
                ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
                ["sourceDomain"] = "TraceViewer",
                ["persistedSourceId"] = persisted,
                ["sourceFingerprint"] = staleFp,
            }),
        };
        store.Save(document, workspacePath).Ok.Should().BeTrue();

        var liveRegistry = new TraceSessionRegistry(
            Substitute.For<ITracePalette>(), NullLoggerFactory.Instance);
        var (service, library, _) = MakeService(liveRegistry);
        var host = new WorkspaceRecoveryHost(service, MakeReplay(), library, hasher);
        var shell = new TestWorkspaceShellAdapter();
        shell.Views.AddRange([
            new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible),
            new WorkspaceLiveView("traceviewer", "traceviewer", ViewInstanceState.Visible),
        ]);
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), new WorkspaceSession(), shell,
            new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance, host,
            new ScriptedRelocateChoicePrompt("r1", copy), hasher);

        var opened = await coordinator.OpenAsync(workspacePath, null);

        opened.Ok.Should().BeTrue(opened.Message);
        opened.Warnings.Should().NotContain(w =>
            w.StartsWith("BundleMissing", StringComparison.Ordinal));
        service.Sources.Should().ContainSingle();
        service.Sources[0].Path.Should().Be(Path.GetFullPath(copy));
        service.MasterSourceId.Should().Be(service.Sources[0].SourceId);
        coordinator.Session.IsDirty.Should().BeTrue("Relocate 改写了 locator，需保存落盘");

        var saved = await coordinator.SaveCoreAsync();
        saved.Ok.Should().BeTrue(saved.Message);
        var reloaded = store.Load(workspacePath).Document!;
        var binding = reloaded.SessionBindings.Should().ContainSingle().Subject;
        binding["persistedSourceId"]!.GetValue<string>().Should().Be(
            persisted, "Relocate 不迁移稳定身份");
        binding["sourceFingerprint"]!.GetValue<string>().Should().Be(fingerprint);
        var resource = reloaded.Resources.Should().ContainSingle().Subject;
        Path.GetFullPath(Path.Combine(
                Path.GetDirectoryName(workspacePath)!,
                resource["path"]!.GetValue<string>()))
            .Should().Be(Path.GetFullPath(copy));
    }

    [Fact]
    public async Task CaptureLiveSources_Emits_BundleSourceId_For_Bundle_Loaded_Sources()
    {
        // I1 宿主侧：bundle 加载源必须把 bundle 内 source id 带进 live 捕获。
        var asc = Asc("bundle-id.asc");
        var (service, library, bundlePath) = MakeService();
        library.Save(Bundle(asc, "bundle-A"), bundlePath);
        var staging = await service.StageSessionAsync(bundlePath);
        service.CommitStaged(staging);

        var runtimeId = service.Sources.Single().SourceId;
        service.GetBundleSourceId(runtimeId).Should().Be("bundle-A");

        var host = new WorkspaceRecoveryHost(
            service, MakeReplay(), library, new Sha256WorkspaceContentHasher());
        var live = await host.CaptureLiveSourcesAsync(CancellationToken.None);

        live.Should().ContainSingle()
            .Which.BundleSourceId.Should().Be("bundle-A");
    }

    private sealed class NeverAskedChoicePrompt : IWorkspaceResourceChoicePrompt
    {
        public WorkspaceResourceChoiceResult Ask(WorkspaceRestorePlan plan, System.Windows.Window? owner)
            => throw new InvalidOperationException("plan must not require decisions");
    }

    private sealed class ScriptedRelocateChoicePrompt(string resourceId, string newPath)
        : IWorkspaceResourceChoicePrompt
    {
        public WorkspaceResourceChoiceResult Ask(WorkspaceRestorePlan plan, System.Windows.Window? owner)
            => new([new WorkspaceResourceDecision(
                resourceId, WorkspaceDecisionKind.Relocate, newPath)], [], false);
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

    private sealed class StubUdsProvider(WorkspaceLiveSource? source)
        : IUdsOfflineLiveSourceProvider
    {
        public WorkspaceLiveSource? CreateLiveSource() => source;
    }

    [Fact]
    public async Task Capture_Live_Sources_Includes_Uds_Offline_Source()
    {
        var (service, library, _) = MakeService();
        var source = new WorkspaceLiveSource(
            WorkspaceSourceDomain.UdsOffline, "uds.logAnalysis",
            UdsOfflineFixtures.FingerprintA, null, UdsOfflineFixtures.FingerprintA,
            0, "a.asc", null, "C:\\logs\\a.asc");
        var host = new WorkspaceRecoveryHost(
            service, MakeReplay(), library, new Sha256WorkspaceContentHasher(),
            new StubUdsProvider(source));

        var captured = await host.CaptureLiveSourcesAsync(CancellationToken.None);

        captured.Should().ContainSingle(s => s.Domain == WorkspaceSourceDomain.UdsOffline)
            .Which.RuntimeSourceId.Should().Be(UdsOfflineFixtures.FingerprintA);
    }

    [Fact]
    public async Task Inspect_Creates_UdsOffline_Candidates_By_Fingerprint()
    {
        var path = Path.Combine(_dir, "uds-offline.asc");
        File.WriteAllText(path, "header");
        var fingerprint = await new Sha256WorkspaceContentHasher().ComputeAsync(path);

        var parsed = new WorkspaceResourceParseResult(
            [new WorkspaceResourceEntry(
                "r1", WorkspaceResourceKind.Asc, "asc", Path.GetFileName(path), "relative",
                fingerprint, null, ["uds.logAnalysis"], new JsonObject())],
            [new WorkspaceSessionBinding(
                "r1", "uds.logAnalysis", WorkspaceSourceDomain.UdsOffline, "UdsOffline",
                "src-1", null, fingerprint, 0, null, "a.asc", null, new JsonObject())],
            [], []);

        var (service, library, _) = MakeService();
        var hasher = new Sha256WorkspaceContentHasher();
        var host = new WorkspaceRecoveryHost(service, MakeReplay(), library, hasher);
        var workspacePath = Path.Combine(_dir, "ws.json");
        var inspection = await host.InspectAsync(parsed, workspacePath, CancellationToken.None);
        var plan = await WorkspaceRestorePlanner.PlanAsync(
            parsed, workspacePath, hasher, inspection.CandidatesByBindingKey);

        var status = plan.Bindings.Single();
        status.Outcome.Should().Be(WorkspaceLocatorOutcome.Matched);
        status.RuntimeSourceId.Should().Be(fingerprint,
            "UdsOffline 的运行时身份是文件指纹，不是资源 id");
    }

    [Fact]
    public async Task Stage_Restores_UdsOffline_Binding_With_Fingerprint_RuntimeId()
    {
        var path = Path.Combine(_dir, "uds-stage.asc");
        await File.WriteAllTextAsync(path, "header");
        var fingerprint = await new Sha256WorkspaceContentHasher().ComputeAsync(path);
        var parsed = new WorkspaceResourceParseResult(
            [new WorkspaceResourceEntry(
                "r1", WorkspaceResourceKind.Asc, "asc", Path.GetFileName(path), "relative",
                fingerprint, null, ["uds.logAnalysis"], new JsonObject())],
            [new WorkspaceSessionBinding(
                "r1", "uds.logAnalysis", WorkspaceSourceDomain.UdsOffline, "UdsOffline",
                "src-1", null, fingerprint, 0, null, "a.asc", null, new JsonObject())],
            [], []);
        var (service, library, _) = MakeService();
        var hasher = new Sha256WorkspaceContentHasher();
        var host = new WorkspaceRecoveryHost(service, MakeReplay(), library, hasher);
        var workspacePath = Path.Combine(_dir, "ws.json");
        var inspection = await host.InspectAsync(parsed, workspacePath, CancellationToken.None);
        var plan = await WorkspaceRestorePlanner.PlanAsync(
            parsed, workspacePath, hasher, inspection.CandidatesByBindingKey);

        using var staged = await host.StageAsync(
            inspection, plan, new WorkspaceDecisionSet([], []), CancellationToken.None);

        staged.BindingRuntimeSourceIds.Should().ContainKey("binding:UdsOffline:src-1")
            .WhoseValue.Should().Be(fingerprint);
        staged.RestoredBindingKeys.Should().Contain("binding:UdsOffline:src-1");
        staged.RestoredResourceIds.Should().Contain("r1");
        staged.Trace.Should().BeNull("UdsOffline staging 不加载 Trace 会话");
        staged.Replay.Should().BeNull("UdsOffline staging 不加载 Replay 会话");
    }

    [Fact]
    public async Task Missing_File_Leaves_UdsOffline_Binding_Unresolved()
    {
        var path = Path.Combine(_dir, "uds-missing.asc");
        await File.WriteAllTextAsync(path, "header");
        var fingerprint = await new Sha256WorkspaceContentHasher().ComputeAsync(path);
        var parsed = new WorkspaceResourceParseResult(
            [new WorkspaceResourceEntry(
                "r1", WorkspaceResourceKind.Asc, "asc", Path.GetFileName(path), "relative",
                fingerprint, null, ["uds.logAnalysis"], new JsonObject())],
            [new WorkspaceSessionBinding(
                "r1", "uds.logAnalysis", WorkspaceSourceDomain.UdsOffline, "UdsOffline",
                "src-1", null, fingerprint, 0, null, "a.asc", null, new JsonObject())],
            [], []);
        var (service, library, _) = MakeService();
        var hasher = new Sha256WorkspaceContentHasher();
        var host = new WorkspaceRecoveryHost(service, MakeReplay(), library, hasher);
        var workspacePath = Path.Combine(_dir, "ws.json");
        var inspection = await host.InspectAsync(parsed, workspacePath, CancellationToken.None);
        var plan = await WorkspaceRestorePlanner.PlanAsync(
            parsed, workspacePath, hasher, inspection.CandidatesByBindingKey);
        plan.Resources.Single().State.Should().Be(WorkspaceResourceState.Ok,
            "前提：计划时文件存在且指纹匹配");

        File.Delete(path); // 计划之后文件消失：staging 必须重新确认存在性

        using var staged = await host.StageAsync(
            inspection, plan, new WorkspaceDecisionSet([], []), CancellationToken.None);

        staged.BindingRuntimeSourceIds.Should().NotContainKey("binding:UdsOffline:src-1");
        staged.UnresolvedBindingKeys.Should().Contain("binding:UdsOffline:src-1");
        staged.Warnings.Should().Contain(
            w => w.StartsWith("UdsOfflineResourceMissing:", StringComparison.Ordinal),
            "缺文件的恢复失败必须结构化上报，不能只进 unresolved");
    }

    [Fact]
    public async Task Changed_Resource_Requires_Decision_And_Does_Not_Restore()
    {
        var path = Path.Combine(_dir, "uds-changed.asc");
        await File.WriteAllTextAsync(path, "new content");
        var parsed = new WorkspaceResourceParseResult(
            [new WorkspaceResourceEntry(
                "r1", WorkspaceResourceKind.Asc, "asc", Path.GetFileName(path), "relative",
                UdsOfflineFixtures.FingerprintA, null, ["uds.logAnalysis"], new JsonObject())],
            [new WorkspaceSessionBinding(
                "r1", "uds.logAnalysis", WorkspaceSourceDomain.UdsOffline, "UdsOffline",
                "src-1", null, UdsOfflineFixtures.FingerprintA, 0, null, "a.asc", null, new JsonObject())],
            [], []);
        var (service, library, _) = MakeService();
        var hasher = new Sha256WorkspaceContentHasher();
        var host = new WorkspaceRecoveryHost(service, MakeReplay(), library, hasher);
        var workspacePath = Path.Combine(_dir, "ws.json");
        var inspection = await host.InspectAsync(parsed, workspacePath, CancellationToken.None);
        var plan = await WorkspaceRestorePlanner.PlanAsync(
            parsed, workspacePath, hasher, inspection.CandidatesByBindingKey);
        plan.Resources.Single().State.Should().Be(WorkspaceResourceState.Changed, "前提：实际内容已变");

        using var staged = await host.StageAsync(
            inspection, plan, new WorkspaceDecisionSet([], []), CancellationToken.None);

        staged.BindingRuntimeSourceIds.Should().NotContainKey("binding:UdsOffline:src-1",
            "内容变化必须先让用户决策，不得静默按新内容恢复");
        staged.UnresolvedBindingKeys.Should().Contain("binding:UdsOffline:src-1",
            "未决策的 Changed 资源必须在结构化出口里显式暴露");
    }

    [Fact]
    public async Task Inspect_Does_Not_Create_UdsOffline_Candidate_Without_Fingerprint()
    {
        var path = Path.Combine(_dir, "uds-nofp.asc");
        await File.WriteAllTextAsync(path, "header");
        var parsed = new WorkspaceResourceParseResult(
            [new WorkspaceResourceEntry(
                "r1", WorkspaceResourceKind.Asc, "asc", Path.GetFileName(path), "relative",
                null, null, ["uds.logAnalysis"], new JsonObject())],
            [new WorkspaceSessionBinding(
                "r1", "uds.logAnalysis", WorkspaceSourceDomain.UdsOffline, "UdsOffline",
                "src-1", null, null, 0, null, "a.asc", null, new JsonObject())],
            [], []);
        var (service, library, _) = MakeService();
        var hasher = new Sha256WorkspaceContentHasher();
        var host = new WorkspaceRecoveryHost(service, MakeReplay(), library, hasher);
        var workspacePath = Path.Combine(_dir, "ws.json");
        var inspection = await host.InspectAsync(parsed, workspacePath, CancellationToken.None);
        inspection.CandidatesByBindingKey.Should().NotContainKey(
            "binding:UdsOffline:src-1", "没有指纹就不得生成候选");
        var plan = await WorkspaceRestorePlanner.PlanAsync(
            parsed, workspacePath, hasher, inspection.CandidatesByBindingKey);

        plan.Bindings.Single().Outcome.Should().Be(WorkspaceLocatorOutcome.Unresolved,
            "指纹缺失时不得凭空发明运行时身份");
    }

    [Fact]
    public async Task Changed_Resource_Restores_When_User_Relocates_To_A_New_File()
    {
        var oldPath = Path.Combine(_dir, "uds-relocate-old.asc");
        await File.WriteAllTextAsync(oldPath, "old content");
        var oldFingerprint = await new Sha256WorkspaceContentHasher().ComputeAsync(oldPath);
        var newPath = Path.Combine(_dir, "uds-relocate-new.asc");
        await File.WriteAllTextAsync(newPath, "new content");
        var newFingerprint = await new Sha256WorkspaceContentHasher().ComputeAsync(newPath);
        // 计划时看到的是变化后的内容：资源进入 Changed，等待用户决策。
        await File.WriteAllTextAsync(oldPath, "changed content");

        var parsed = new WorkspaceResourceParseResult(
            [new WorkspaceResourceEntry(
                "r1", WorkspaceResourceKind.Asc, "asc", Path.GetFileName(oldPath), "relative",
                oldFingerprint, null, ["uds.logAnalysis"], new JsonObject())],
            [new WorkspaceSessionBinding(
                "r1", "uds.logAnalysis", WorkspaceSourceDomain.UdsOffline, "UdsOffline",
                "src-1", null, oldFingerprint, 0, null, "a.asc", null, new JsonObject())],
            [], []);
        var (service, library, _) = MakeService();
        var hasher = new Sha256WorkspaceContentHasher();
        var host = new WorkspaceRecoveryHost(service, MakeReplay(), library, hasher);
        var workspacePath = Path.Combine(_dir, "ws.json");
        var inspection = await host.InspectAsync(parsed, workspacePath, CancellationToken.None);
        var plan = await WorkspaceRestorePlanner.PlanAsync(
            parsed, workspacePath, hasher, inspection.CandidatesByBindingKey);
        plan.Resources.Single().State.Should().Be(WorkspaceResourceState.Changed,
            "前提：原文件内容已变");

        using var staged = await host.StageAsync(
            inspection, plan,
            new WorkspaceDecisionSet(
                [new WorkspaceResourceDecision("r1", WorkspaceDecisionKind.Relocate, newPath)], []),
            CancellationToken.None);

        staged.BindingRuntimeSourceIds["binding:UdsOffline:src-1"].Should().Be(newFingerprint,
            "用户重定位后运行时身份必须是新文件的实际指纹");
        staged.UnresolvedBindingKeys.Should().NotContain("binding:UdsOffline:src-1");
    }

    [Fact]
    public async Task Missing_Resource_With_Relocate_Decision_Restores_New_File()
    {
        // 计划时原文件不存在（Missing），用户通过 Relocate 指向真实新文件：
        // Missing 也是可决策状态，必须按新路径重新取指纹并恢复。
        var missingPath = Path.Combine(_dir, "uds-missing-relocate.asc");
        var newPath = Path.Combine(_dir, "uds-relocated.asc");
        await File.WriteAllTextAsync(newPath, "relocated");
        var storedFingerprint = UdsOfflineFixtures.FingerprintA;
        var parsed = new WorkspaceResourceParseResult(
            [new WorkspaceResourceEntry(
                "r1", WorkspaceResourceKind.Asc, "asc", Path.GetFileName(missingPath), "relative",
                storedFingerprint, null, ["uds.logAnalysis"], new JsonObject())],
            [new WorkspaceSessionBinding(
                "r1", "uds.logAnalysis", WorkspaceSourceDomain.UdsOffline, "UdsOffline",
                "src-1", null, storedFingerprint, 0, null, "a.asc", null, new JsonObject())],
            [], []);
        var (service, library, _) = MakeService();
        var hasher = new Sha256WorkspaceContentHasher();
        var host = new WorkspaceRecoveryHost(service, MakeReplay(), library, hasher);
        var workspacePath = Path.Combine(_dir, "ws.json");
        var inspection = await host.InspectAsync(parsed, workspacePath, CancellationToken.None);
        var plan = await WorkspaceRestorePlanner.PlanAsync(
            parsed, workspacePath, hasher, inspection.CandidatesByBindingKey);
        plan.Resources.Single().State.Should().Be(
            WorkspaceResourceState.Missing, "前提：计划时原文件不存在");

        var newFingerprint = await hasher.ComputeAsync(newPath);
        using var staged = await host.StageAsync(
            inspection, plan,
            new WorkspaceDecisionSet(
                [new WorkspaceResourceDecision("r1", WorkspaceDecisionKind.Relocate, newPath)], []),
            CancellationToken.None);

        staged.BindingRuntimeSourceIds["binding:UdsOffline:src-1"].Should().Be(newFingerprint,
            "Missing 资源经用户重定位后必须按新文件指纹恢复");
        staged.UnresolvedBindingKeys.Should().NotContain("binding:UdsOffline:src-1");
        staged.RestoredResourceIds.Should().Contain("r1");
    }

    [Fact]
    public async Task Unreadable_File_Leaves_Binding_Unresolved_With_Warning()
    {
        // 计划时文件可读（Ok），staging 前被独占锁住：不得让整个打开失败，
        // 必须结构化告警 + unresolved。
        var path = Path.Combine(_dir, "uds-locked.asc");
        await File.WriteAllTextAsync(path, "header");
        var fingerprint = await new Sha256WorkspaceContentHasher().ComputeAsync(path);
        var parsed = new WorkspaceResourceParseResult(
            [new WorkspaceResourceEntry(
                "r1", WorkspaceResourceKind.Asc, "asc", Path.GetFileName(path), "relative",
                fingerprint, null, ["uds.logAnalysis"], new JsonObject())],
            [new WorkspaceSessionBinding(
                "r1", "uds.logAnalysis", WorkspaceSourceDomain.UdsOffline, "UdsOffline",
                "src-1", null, fingerprint, 0, null, "a.asc", null, new JsonObject())],
            [], []);
        var (service, library, _) = MakeService();
        var hasher = new Sha256WorkspaceContentHasher();
        var host = new WorkspaceRecoveryHost(service, MakeReplay(), library, hasher);
        var workspacePath = Path.Combine(_dir, "ws.json");
        var inspection = await host.InspectAsync(parsed, workspacePath, CancellationToken.None);
        var plan = await WorkspaceRestorePlanner.PlanAsync(
            parsed, workspacePath, hasher, inspection.CandidatesByBindingKey);
        plan.Resources.Single().State.Should().Be(WorkspaceResourceState.Ok, "前提：计划时文件可读");

        using var exclusive = new FileStream(
            path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var staged = await host.StageAsync(
            inspection, plan, new WorkspaceDecisionSet([], []), CancellationToken.None);

        staged.BindingRuntimeSourceIds.Should().NotContainKey("binding:UdsOffline:src-1");
        staged.UnresolvedBindingKeys.Should().Contain("binding:UdsOffline:src-1");
        staged.Warnings.Should().Contain(
            w => w.StartsWith("UdsOfflineResourceUnreadable:", StringComparison.Ordinal),
            "读取失败必须是带前缀的结构化告警，不能静默降级");
    }
}
