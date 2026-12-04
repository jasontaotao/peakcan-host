using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.App.Workspace.Registry;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// 9b §8 验收缺口（Task 10）：四域连续保存稳定 id、UseNew/Relocate locator 更新、
/// 资源级部分恢复保存与重试。全部使用真实临时文件与真实 WorkspaceStore.Load 核对。
/// </summary>
public sealed class WorkspaceAcceptanceGapTests : IDisposable
{
    private const string TraceId = "src:aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string ReplayId = "src:bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
    private const string UdsId = "src:cccccccc-cccc-cccc-cccc-cccccccccccc";
    private const string SignalId = "src:dddddddd-dddd-dddd-dddd-dddddddddddd";
    private const string SecondId = "src:eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee";

    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string WriteAsc(string name, string content = "payload")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private string WorkspacePath => Path.Combine(_dir, "ws.pcworkspace.json");

    private WorkspaceStore Store => new(new WorkspaceFileStore());

    private static Sha256WorkspaceContentHasher Hasher => new();

    private WorkspaceCoordinator NewCoordinator(
        TestWorkspaceShellAdapter shell,
        WorkspaceSession session,
        IWorkspaceRecoveryHost host,
        IWorkspaceResourceChoicePrompt? prompt,
        WorkspaceStore? store = null)
    {
        var s = store ?? new WorkspaceStore(new WorkspaceFileStore());
        return new WorkspaceCoordinator(
            s, new ImmediateLoader(s), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), session, shell, new AlwaysSavePrompt(),
            new RecordingRecent(), NullLogger<WorkspaceCoordinator>.Instance,
            host, prompt, Hasher);
    }

    private static WorkspaceDocument HiddenDocument(JsonArray resources, JsonArray bindings)
        => new(
            1, "gaps", null,
            [
                new WorkspaceViewEntry(
                    "traceviewer", "traceviewer", WorkspaceLifecycle.Hidden, new JsonObject(), null),
                new WorkspaceViewEntry(
                    "replay", "replay", WorkspaceLifecycle.Hidden, new JsonObject(), null),
                new WorkspaceViewEntry(
                    "uds.logAnalysis", "uds.logAnalysis", WorkspaceLifecycle.Hidden,
                    new JsonObject(), null),
                new WorkspaceViewEntry(
                    "signal.data", "signal.data", WorkspaceLifecycle.Hidden,
                    new JsonObject(), null),
            ],
            new WorkspaceDockTree(null, null, [], null),
            null, resources, bindings, null, null, new JsonArray(), new JsonObject(), null, null);

    private static JsonObject Resource(
        string id, string path, string? fingerprint = null, string? extraKey = null,
        string? extraValue = null)
    {
        var resource = new JsonObject
        {
            ["id"] = id,
            ["kind"] = "asc",
            ["path"] = path,
            ["pathKind"] = "relative",
        };
        if (fingerprint is not null) resource["fingerprint"] = fingerprint;
        if (extraKey is not null) resource[extraKey] = extraValue;
        return resource;
    }

    private static JsonObject Binding(
        string resourceId, string viewInstance, string domain, string persistedId,
        string? bundleSourceId = null, string? fingerprint = null,
        string? extraKey = null, string? extraValue = null)
    {
        var binding = new JsonObject
        {
            ["resourceId"] = resourceId,
            ["viewInstance"] = viewInstance,
            ["sourceDomain"] = domain,
            ["persistedSourceId"] = persistedId,
        };
        if (bundleSourceId is not null) binding["bundleSourceId"] = bundleSourceId;
        if (fingerprint is not null) binding["sourceFingerprint"] = fingerprint;
        if (extraKey is not null) binding[extraKey] = extraValue;
        return binding;
    }

    private static JsonObject? BindingOf(JsonArray bindings, string domain)
        => bindings.OfType<JsonObject>()
            .SingleOrDefault(o => o["sourceDomain"]!.GetValue<string>() == domain);

    private static JsonObject? ResourceOf(JsonArray resources, string id)
        => resources.OfType<JsonObject>().SingleOrDefault(o => o["id"]!.GetValue<string>() == id);

    private static WorkspaceRecoveryInspection Inspection(
        params (string BindingKey, string RuntimeId, string BundleId, string Fingerprint)[] candidates)
        => new(
            candidates.ToDictionary(
                c => c.BindingKey,
                c => (IReadOnlyList<WorkspaceLocatorCandidate>)
                    [new WorkspaceLocatorCandidate(c.RuntimeId, c.BundleId, c.Fingerprint, 0)],
                StringComparer.Ordinal),
            new Dictionary<string, TraceSessionBundleDto>(),
            new Dictionary<string, string>());

    [Fact]
    public async Task Consecutive_Saves_Keep_Trace_Replay_Uds_Signal_Stable_Ids()
    {
        var tracePath = WriteAsc("trace.asc", "trace-payload");
        var replayPath = WriteAsc("replay.asc", "replay-payload");
        var udsPath = WriteAsc("uds.asc", "uds-payload");
        var signalPath = WriteAsc("signal.asc", "signal-payload");
        var traceFp = await Hasher.ComputeAsync(tracePath);
        var replayFp = await Hasher.ComputeAsync(replayPath);
        var udsFp = await Hasher.ComputeAsync(udsPath);
        var signalFp = await Hasher.ComputeAsync(signalPath);

        var document = HiddenDocument(
            new JsonArray(
                Resource("r-trace", "trace.asc", traceFp),
                Resource("r-replay", "replay.asc", replayFp),
                Resource("r-uds", "uds.asc", udsFp),
                Resource("r-signal", "signal.asc", signalFp)),
            new JsonArray(
                Binding("r-trace", "traceviewer", "TraceViewer", TraceId, "bundle-trace", traceFp),
                Binding("r-replay", "replay", "Replay", ReplayId, "bundle-replay", replayFp),
                Binding("r-uds", "uds.logAnalysis", "UdsOffline", UdsId, "bundle-uds", udsFp),
                Binding("r-signal", "signal.data", "Signal", SignalId, "bundle-signal", signalFp)));
        Store.Save(document, WorkspacePath).Ok.Should().BeTrue();

        var host = new GapRecoveryHost
        {
            Inspection = Inspection(
                ($"binding:TraceViewer:{TraceId}", "runtime-trace", "bundle-trace", traceFp!),
                ($"binding:Replay:{ReplayId}", "runtime-replay", "bundle-replay", replayFp!),
                ($"binding:UdsOffline:{UdsId}", "runtime-uds", "bundle-uds", udsFp!),
                ($"binding:Signal:{SignalId}", "runtime-signal", "bundle-signal", signalFp!)),
            LiveSources =
            [
                new WorkspaceLiveSource(
                    WorkspaceSourceDomain.TraceViewer, "traceviewer", "runtime-trace",
                    "bundle-trace", traceFp, 0, "trace", null, tracePath),
                new WorkspaceLiveSource(
                    WorkspaceSourceDomain.Replay, "replay", "runtime-replay",
                    "bundle-replay", replayFp, 1, "replay", null, replayPath),
                new WorkspaceLiveSource(
                    WorkspaceSourceDomain.UdsOffline, "uds.logAnalysis", "runtime-uds",
                    "bundle-uds", udsFp, 2, "uds", null, udsPath),
                new WorkspaceLiveSource(
                    WorkspaceSourceDomain.Signal, "signal.data", "runtime-signal",
                    "bundle-signal", signalFp, 3, "signal", null, signalPath),
            ],
        };
        var coordinator = NewCoordinator(
            new TestWorkspaceShellAdapter(), new WorkspaceSession(), host,
            new ThrowIfAskedChoicePrompt());

        var opened = await coordinator.OpenAsync(WorkspacePath, null);
        opened.Ok.Should().BeTrue(opened.Message);

        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["TraceViewer"] = TraceId,
            ["Replay"] = ReplayId,
            ["UdsOffline"] = UdsId,
            ["Signal"] = SignalId,
        };
        void AssertStableIds(WorkspaceDocument reloaded, string moment)
        {
            reloaded.SessionBindings.Should().HaveCount(4, moment);
            reloaded.Resources.Should().HaveCount(4, moment);
            foreach (var (domain, id) in expected)
            {
                var binding = BindingOf(reloaded.SessionBindings, domain);
                binding.Should().NotBeNull($"{domain} binding 必须存在（{moment}）");
                binding!["persistedSourceId"]!.GetValue<string>().Should().Be(id, moment);
            }
        }

        var first = await coordinator.SaveCoreAsync();
        first.Ok.Should().BeTrue(first.Message);
        var firstReload = Store.Load(WorkspacePath);
        firstReload.Error.Should().BeNull(firstReload.Message);
        AssertStableIds(firstReload.Document!, "第一次保存后");

        var second = await coordinator.SaveCoreAsync();
        second.Ok.Should().BeTrue(second.Message);
        var secondReload = Store.Load(WorkspacePath);
        secondReload.Error.Should().BeNull(secondReload.Message);
        AssertStableIds(secondReload.Document!, "第二次保存后");

        // 两次保存之间 id 不变（按域逐个比较，而不是只看数量）。
        foreach (var (domain, _) in expected)
        {
            BindingOf(firstReload.Document!.SessionBindings, domain)!
                ["persistedSourceId"]!.GetValue<string>().Should().Be(
                    BindingOf(secondReload.Document!.SessionBindings, domain)!
                        ["persistedSourceId"]!.GetValue<string>(),
                    $"{domain} 的稳定 id 不得在连续保存间漂移");
        }
    }

    [Fact]
    public async Task UseNew_Updates_Locator_Only_And_Keeps_Persisted_Id()
    {
        // old.asc 不存在 → 资源 Missing，触发 UseNew 决策；候选指纹与 binding 一致。
        const string oldFingerprint = "sha256:" + "0000000000000000000000000000000000000000000000000000000000000000";
        var newPath = WriteAsc("new.asc", "new-payload");
        var newFingerprint = await Hasher.ComputeAsync(newPath);
        var newBytes = File.ReadAllBytes(newPath);

        var document = HiddenDocument(
            new JsonArray(Resource("r1", "old.asc", oldFingerprint, "customField", "keep-me")),
            new JsonArray(Binding(
                "r1", "traceviewer", "TraceViewer", TraceId,
                "bundle-1", oldFingerprint, "customBindingField", "keep-binding")));
        Store.Save(document, WorkspacePath).Ok.Should().BeTrue();

        var host = new GapRecoveryHost
        {
            Inspection = Inspection(
                ($"binding:TraceViewer:{TraceId}", "runtime-1", "bundle-1", oldFingerprint)),
            LiveSources =
            [
                new WorkspaceLiveSource(
                    WorkspaceSourceDomain.TraceViewer, "traceviewer", "runtime-1",
                    "bundle-1", newFingerprint, 0, "new", null, newPath),
            ],
        };
        var prompt = new ScriptedChoicePrompt(
            [new WorkspaceResourceDecision("r1", WorkspaceDecisionKind.UseNew, newPath)], []);
        var coordinator = NewCoordinator(
            new TestWorkspaceShellAdapter(), new WorkspaceSession(), host, prompt);

        var opened = await coordinator.OpenAsync(WorkspacePath, null);

        opened.Ok.Should().BeTrue(opened.Message);
        host.StagedDecisions.Should().NotBeEmpty("UseNew 决策必须在 teardown 前重新 staging");
        host.StagedDecisions[^1].Resources.Should().ContainSingle()
            .Which.Should().Be(new WorkspaceResourceDecision(
                "r1", WorkspaceDecisionKind.UseNew, newPath));
        coordinator.Session.IsDirty.Should().BeTrue(
            "locator 已被改写，必须保持脏等待下一次保存落盘");

        var saved = await coordinator.SaveCoreAsync();
        saved.Ok.Should().BeTrue(saved.Message);

        var reloaded = Store.Load(WorkspacePath);
        reloaded.Error.Should().BeNull(reloaded.Message);
        var loaded = reloaded.Document!;
        loaded.Resources.Should().ContainSingle();
        var resource = loaded.Resources[0]!.AsObject();
        resource["id"]!.GetValue<string>().Should().Be("r1", "UseNew 只更新 locator，不换资源 id");
        resource["pathKind"]!.GetValue<string>().Should().Be("relative");
        Path.GetFullPath(Path.Combine(_dir, resource["path"]!.GetValue<string>()))
            .Should().Be(Path.GetFullPath(newPath));
        resource["fingerprint"]!.GetValue<string>().Should().Be(newFingerprint);
        resource["customField"]!.GetValue<string>().Should().Be("keep-me",
            "locator 更新不得丢掉未知字段");

        loaded.SessionBindings.Should().ContainSingle();
        var binding = loaded.SessionBindings[0]!.AsObject();
        binding["persistedSourceId"]!.GetValue<string>().Should().Be(
            TraceId, "UseNew 不迁移稳定身份");
        binding["bundleSourceId"]!.GetValue<string>().Should().Be("bundle-1");
        binding["sourceFingerprint"]!.GetValue<string>().Should().Be(
            newFingerprint, "引用资源的 binding 必须同步新指纹");
        binding["customBindingField"]!.GetValue<string>().Should().Be("keep-binding");

        File.ReadAllBytes(newPath).Should().Equal(newBytes, "保存工作区不得改写资源文件");
        File.Exists(Path.Combine(_dir, "old.asc")).Should().BeFalse(
            "UseNew 不创建/不删除任何资源文件");
    }

    [Fact]
    public async Task PartialRestore_Save_Keeps_OriginalRefs()
    {
        var tracePath = WriteAsc("trace.asc", "trace-live");
        var replayPath = WriteAsc("replay.asc", "replay-original");
        var replayBytes = File.ReadAllBytes(replayPath);
        var traceFp = await Hasher.ComputeAsync(tracePath);
        var replayFp = await Hasher.ComputeAsync(replayPath);
        // 第一个资源指纹过期 → 计划 Changed（触发决策）；第二个资源健康。
        const string staleTraceFp =
            "sha256:" + "1111111111111111111111111111111111111111111111111111111111111111";

        var originalReplayResource = Resource(
            "r2", "replay.asc", replayFp, "customResourceField", "keep-resource");
        var originalReplayBinding = Binding(
            "r2", "replay", "Replay", ReplayId, "bundle-2", null,
            "customBindingField", "keep-binding");
        var document = HiddenDocument(
            new JsonArray(
                Resource("r1", "trace.asc", staleTraceFp),
                originalReplayResource),
            new JsonArray(
                Binding("r1", "traceviewer", "TraceViewer", TraceId, "bundle-1", traceFp),
                originalReplayBinding));
        Store.Save(document, WorkspacePath).Ok.Should().BeTrue();

        // 第一个 binding 命中；第二个候选 bundle id 与 binding 不同 → Unresolved。
        var firstHost = new GapRecoveryHost
        {
            Inspection = Inspection(
                ($"binding:TraceViewer:{TraceId}", "runtime-1", "bundle-1", traceFp!),
                ($"binding:Replay:{ReplayId}", "runtime-2", "bundle-other", replayFp!)),
            LiveSources =
            [
                new WorkspaceLiveSource(
                    WorkspaceSourceDomain.TraceViewer, "traceviewer", "runtime-1",
                    "bundle-1", traceFp, 0, "trace", null, tracePath),
            ],
        };
        var prompt = new SkipAllNeededChoicePrompt();
        var coordinator = NewCoordinator(
            new TestWorkspaceShellAdapter(), new WorkspaceSession(), firstHost, prompt);

        var opened = await coordinator.OpenAsync(WorkspacePath, null);
        opened.Ok.Should().BeTrue(opened.Message);
        prompt.Asked.Should().BeTrue("过期资源与未命中 binding 必须让用户决策");

        var saved = await coordinator.SaveCoreAsync();
        saved.Ok.Should().BeTrue(saved.Message);

        var reloaded = Store.Load(WorkspacePath);
        reloaded.Error.Should().BeNull(reloaded.Message);
        var loaded = reloaded.Document!;

        // 未恢复项逐字段保持原始 JSON（含未知字段）。
        var resource2 = ResourceOf(loaded.Resources, "r2");
        resource2.Should().NotBeNull();
        JsonNode.DeepEquals(resource2, originalReplayResource).Should().BeTrue(
            "未恢复资源必须由 overlay 原样补回");
        var binding2 = BindingOf(loaded.SessionBindings, "Replay");
        binding2.Should().NotBeNull();
        JsonNode.DeepEquals(binding2, originalReplayBinding).Should().BeTrue(
            "未恢复 binding 必须由 overlay 原样补回");

        // 已恢复项使用 live 值。
        var resource1 = ResourceOf(loaded.Resources, "r1");
        resource1!["fingerprint"]!.GetValue<string>().Should().Be(
            traceFp, "live 源必须覆盖过期指纹");
        BindingOf(loaded.SessionBindings, "TraceViewer")!
            ["sourceFingerprint"]!.GetValue<string>().Should().Be(traceFp);

        File.ReadAllBytes(replayPath).Should().Equal(replayBytes,
            "未恢复资源的文件不得被改写");
    }

    [Fact]
    public async Task PartialRestore_Reopen_Can_Retry()
    {
        var tracePath = WriteAsc("trace.asc", "trace-live");
        var replayPath = WriteAsc("replay.asc", "replay-original");
        var traceFp = await Hasher.ComputeAsync(tracePath);
        var replayFp = await Hasher.ComputeAsync(replayPath);
        const string staleTraceFp =
            "sha256:" + "1111111111111111111111111111111111111111111111111111111111111111";

        var document = HiddenDocument(
            new JsonArray(
                Resource("r1", "trace.asc", staleTraceFp),
                Resource("r2", "replay.asc", replayFp)),
            new JsonArray(
                Binding("r1", "traceviewer", "TraceViewer", TraceId, "bundle-1", traceFp),
                Binding("r2", "replay", "Replay", ReplayId, "bundle-2", null)));
        Store.Save(document, WorkspacePath).Ok.Should().BeTrue();

        var firstHost = new GapRecoveryHost
        {
            Inspection = Inspection(
                ($"binding:TraceViewer:{TraceId}", "runtime-1", "bundle-1", traceFp!),
                ($"binding:Replay:{ReplayId}", "runtime-2", "bundle-other", replayFp!)),
            LiveSources =
            [
                new WorkspaceLiveSource(
                    WorkspaceSourceDomain.TraceViewer, "traceviewer", "runtime-1",
                    "bundle-1", traceFp, 0, "trace", null, tracePath),
            ],
        };
        var firstPrompt = new SkipAllNeededChoicePrompt();
        var first = NewCoordinator(
            new TestWorkspaceShellAdapter(), new WorkspaceSession(), firstHost, firstPrompt);
        (await first.OpenAsync(WorkspacePath, null)).Ok.Should().BeTrue();
        (await first.SaveCoreAsync()).Ok.Should().BeTrue();

        // 第二次打开：新宿主对第二个 binding 返回匹配候选 → 计划 Matched，不再询问。
        var secondHost = new GapRecoveryHost
        {
            Inspection = Inspection(
                ($"binding:TraceViewer:{TraceId}", "runtime-1", "bundle-1", traceFp!),
                ($"binding:Replay:{ReplayId}", "runtime-2", "bundle-2", replayFp!)),
            LiveSources =
            [
                new WorkspaceLiveSource(
                    WorkspaceSourceDomain.TraceViewer, "traceviewer", "runtime-1",
                    "bundle-1", traceFp, 0, "trace", null, tracePath),
                new WorkspaceLiveSource(
                    WorkspaceSourceDomain.Replay, "replay", "runtime-2",
                    "bundle-2", replayFp, 1, "replay", null, replayPath),
            ],
        };
        var second = NewCoordinator(
            new TestWorkspaceShellAdapter(), new WorkspaceSession(), secondHost,
            new ThrowIfAskedChoicePrompt());

        var reopened = await second.OpenAsync(WorkspacePath, null);

        reopened.Ok.Should().BeTrue(reopened.Message);
        second.State.Should().Be(WorkspaceOperation.Idle);
        var saved = await second.SaveCoreAsync();
        saved.Ok.Should().BeTrue(saved.Message);

        var loaded = Store.Load(WorkspacePath).Document!;
        var binding2 = BindingOf(loaded.SessionBindings, "Replay");
        binding2.Should().NotBeNull("原始项仍可再次恢复");
        binding2!["persistedSourceId"]!.GetValue<string>().Should().Be(
            ReplayId, "重试不得迁移稳定身份");
        binding2["sourceFingerprint"]!.GetValue<string>().Should().Be(
            replayFp, "第二次打开/保存后第二个 binding 必须使用 live 指纹");
        ResourceOf(loaded.Resources, "r2")!["fingerprint"]!.GetValue<string>()
            .Should().Be(replayFp);
    }

    /// <summary>可配置预检/直播源、记录 staging 决策的恢复宿主替身。</summary>
    private sealed class GapRecoveryHost : IWorkspaceRecoveryHost
    {
        public WorkspaceRecoveryInspection Inspection { get; set; } = new(
            new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>(),
            new Dictionary<string, TraceSessionBundleDto>(),
            new Dictionary<string, string>());

        public IReadOnlyList<WorkspaceLiveSource> LiveSources { get; set; } = [];

        public List<WorkspaceDecisionSet> StagedDecisions { get; } = [];

        public int CommitCalls { get; private set; }

        public Task<WorkspaceRecoveryInspection> InspectAsync(
            WorkspaceResourceParseResult parsed, string workspacePath, CancellationToken ct)
            => Task.FromResult(Inspection);

        public Task<WorkspaceStagedSession> StageAsync(
            WorkspaceRecoveryInspection inspection, WorkspaceRestorePlan plan,
            WorkspaceDecisionSet decisions, CancellationToken ct)
        {
            StagedDecisions.Add(decisions);
            return Task.FromResult(new WorkspaceStagedSession(null, null, []));
        }

        public void Commit(WorkspaceStagedSession staged) => CommitCalls++;

        public void Discard(WorkspaceStagedSession staged) { }

        public Task<IReadOnlyList<WorkspaceLiveSource>> CaptureLiveSourcesAsync(CancellationToken ct)
            => Task.FromResult(LiveSources);
    }

    private sealed class ScriptedChoicePrompt(
        IReadOnlyList<WorkspaceResourceDecision> resources,
        IReadOnlyList<WorkspaceBindingDecision> bindings) : IWorkspaceResourceChoicePrompt
    {
        public WorkspaceResourceChoiceResult Ask(WorkspaceRestorePlan plan, Window? owner)
            => new(resources, bindings, false);
    }

    /// <summary>对计划中所有需决策项返回 Skip；用于资源级部分恢复。</summary>
    private sealed class SkipAllNeededChoicePrompt : IWorkspaceResourceChoicePrompt
    {
        public bool Asked { get; private set; }

        public WorkspaceResourceChoiceResult Ask(WorkspaceRestorePlan plan, Window? owner)
        {
            Asked = true;
            var resources = plan.Resources
                .Where(r => r.State is WorkspaceResourceState.Missing
                            or WorkspaceResourceState.Changed
                            or WorkspaceResourceState.Unresolved)
                .Select(r => new WorkspaceResourceDecision(r.ResourceId, WorkspaceDecisionKind.Skip, null))
                .ToList();
            var bindings = plan.Bindings
                .Where(b => b.Outcome != WorkspaceLocatorOutcome.Matched)
                .Select(b => new WorkspaceBindingDecision(
                    b.Binding.Key, WorkspaceDecisionKind.Skip, null))
                .ToList();
            return new WorkspaceResourceChoiceResult(resources, bindings, false);
        }
    }

    private sealed class ThrowIfAskedChoicePrompt : IWorkspaceResourceChoicePrompt
    {
        public WorkspaceResourceChoiceResult Ask(WorkspaceRestorePlan plan, Window? owner)
            => throw new InvalidOperationException("choice prompt must not be asked");
    }
}
