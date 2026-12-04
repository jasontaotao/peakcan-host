using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.App.Workspace.Registry;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// 9b §8 验收缺口（Task 10）：四域连续保存稳定 id、UseNew/Relocate locator 更新、
/// SaveAs original/live 重写、资源级部分恢复保存与重试。
/// 全部使用真实临时文件与真实 WorkspaceStore.Load 核对。
/// </summary>
public sealed class WorkspaceAcceptanceGapTests : IDisposable
{
    private const string TraceId = "src:aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string ReplayId = "src:bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
    private const string UdsId = "src:cccccccc-cccc-cccc-cccc-cccccccccccc";
    private const string SignalId = "src:dddddddd-dddd-dddd-dddd-dddddddddddd";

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

        // SaveAs 腿：换目录后四个域的稳定 id 必须原样保留。
        var targetDir = Directory.CreateDirectory(Path.Combine(_dir, "saved")).FullName;
        var targetPath = Path.Combine(targetDir, "ws.pcworkspace.json");
        var saveAs = await coordinator.SaveAsAsync(targetPath);
        saveAs.Ok.Should().BeTrue(saveAs.Message);
        var saveAsReload = Store.Load(targetPath);
        saveAsReload.Error.Should().BeNull(saveAsReload.Message);
        AssertStableIds(saveAsReload.Document!, "SaveAs 后");
        foreach (var (domain, id) in expected)
        {
            BindingOf(saveAsReload.Document!.SessionBindings, domain)!
                ["persistedSourceId"]!.GetValue<string>().Should().Be(id,
                $"{domain} 的稳定 id 必须在 SaveAs 后保留");
        }
    }

    [Fact]
    public Task UseNew_Updates_Locator_Only_And_Keeps_Persisted_Id()
        => AssertLocatorOnlyUpdate(WorkspaceDecisionKind.UseNew);

    [Fact]
    public Task Relocate_Updates_Locator_Only_And_Keeps_Persisted_Id()
        => AssertLocatorOnlyUpdate(WorkspaceDecisionKind.Relocate);

    private async Task AssertLocatorOnlyUpdate(WorkspaceDecisionKind kind)
    {
        // old.asc 不存在 → 资源 Missing，触发 Relocate/UseNew 决策；候选指纹与 binding 一致。
        const string oldFingerprint = "sha256:" + "0000000000000000000000000000000000000000000000000000000000000000";
        var newPath = WriteAsc($"new-{kind}.asc", "new-payload");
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
            [new WorkspaceResourceDecision("r1", kind, newPath)], []);
        var coordinator = NewCoordinator(
            new TestWorkspaceShellAdapter(), new WorkspaceSession(), host, prompt);

        var opened = await coordinator.OpenAsync(WorkspacePath, null);

        opened.Ok.Should().BeTrue(opened.Message);
        host.StagedDecisions.Should().NotBeEmpty("locator 决策必须在 teardown 前重新 staging");
        host.StagedDecisions[^1].Resources.Should().ContainSingle()
            .Which.Should().Be(new WorkspaceResourceDecision("r1", kind, newPath));
        coordinator.Session.IsDirty.Should().BeTrue(
            "locator 已被改写，必须保持脏等待下一次保存落盘");

        var saved = await coordinator.SaveCoreAsync();
        saved.Ok.Should().BeTrue(saved.Message);

        var reloaded = Store.Load(WorkspacePath);
        reloaded.Error.Should().BeNull(reloaded.Message);
        var loaded = reloaded.Document!;
        loaded.Resources.Should().ContainSingle();
        var resource = loaded.Resources[0]!.AsObject();
        resource["id"]!.GetValue<string>().Should().Be("r1", "locator 更新不换资源 id");
        resource["pathKind"]!.GetValue<string>().Should().Be("relative");
        Path.GetFullPath(Path.Combine(_dir, resource["path"]!.GetValue<string>()))
            .Should().Be(Path.GetFullPath(newPath));
        resource["fingerprint"]!.GetValue<string>().Should().Be(newFingerprint);
        resource["customField"]!.GetValue<string>().Should().Be("keep-me",
            "locator 更新不得丢掉未知字段");

        loaded.SessionBindings.Should().ContainSingle();
        var binding = loaded.SessionBindings[0]!.AsObject();
        binding["persistedSourceId"]!.GetValue<string>().Should().Be(
            TraceId, "locator 更新不迁移稳定身份");
        binding["bundleSourceId"]!.GetValue<string>().Should().Be("bundle-1");
        binding["sourceFingerprint"]!.GetValue<string>().Should().Be(
            newFingerprint, "引用资源的 binding 必须同步新指纹");
        binding["customBindingField"]!.GetValue<string>().Should().Be("keep-binding");

        File.ReadAllBytes(newPath).Should().Equal(newBytes, "保存工作区不得改写资源文件");
        File.Exists(Path.Combine(_dir, "old.asc")).Should().BeFalse(
            "决策不创建/不删除任何资源文件");
    }

    [Fact]
    public async Task UseNew_Second_Target_Missing_Fails_Atomically_And_Disposes_Staging()
    {
        const string oldFingerprint = "sha256:" + "0000000000000000000000000000000000000000000000000000000000000000";
        var firstPath = WriteAsc("first-new.asc", "first-new");
        var missingPath = Path.Combine(_dir, "missing-new.asc");
        var document = HiddenDocument(
            new JsonArray(
                Resource("r1", "old1.asc", oldFingerprint),
                Resource("r2", "old2.asc", oldFingerprint)),
            new JsonArray(
                Binding("r1", "traceviewer", "TraceViewer", TraceId,
                    "bundle-1", oldFingerprint),
                Binding("r2", "replay", "Replay", ReplayId,
                    "bundle-2", oldFingerprint)));
        Store.Save(document, WorkspacePath).Ok.Should().BeTrue();

        var stagingRegistries = new List<ITraceSessionRegistry>();
        var host = new GapRecoveryHost
        {
            Inspection = Inspection(
                ($"binding:TraceViewer:{TraceId}", "runtime-1", "bundle-1", oldFingerprint),
                ($"binding:Replay:{ReplayId}", "runtime-2", "bundle-2", oldFingerprint)),
            StagingFactory = () =>
            {
                var registry = Substitute.For<ITraceSessionRegistry>();
                stagingRegistries.Add(registry);
                return new WorkspaceStagedSession(
                    new TraceSessionStaging { Registry = registry }, null, []);
            },
        };
        var prompt = new ScriptedChoicePrompt(
            [
                new WorkspaceResourceDecision("r1", WorkspaceDecisionKind.UseNew, firstPath),
                new WorkspaceResourceDecision("r2", WorkspaceDecisionKind.UseNew, missingPath),
            ], []);
        var session = new WorkspaceSession();
        var coordinator = NewCoordinator(
            new TestWorkspaceShellAdapter(), session, host, prompt);
        coordinator.SetCurrentDocumentForTest(document, WorkspacePath);

        var opened = await coordinator.OpenAsync(WorkspacePath, null);

        opened.Ok.Should().BeFalse();
        opened.Error.Should().Be(WorkspaceLoadError.IoError,
            "缺失目标文件是 IO 失败，不是文档损坏");
        opened.Message.Should().Contain("应用资源决策失败");
        coordinator.CurrentDocument.Should().BeSameAs(document,
            "失败不得提交半更新的工作文档");
        coordinator.Session.CurrentPath.Should().Be(WorkspacePath);

        // 第一个资源/binding 的 locator 与稳定身份保持原值，没有任何半更新。
        ResourceOf(coordinator.CurrentDocument!.Resources, "r1")!
            ["path"]!.GetValue<string>().Should().Be("old1.asc");
        ResourceOf(coordinator.CurrentDocument!.Resources, "r1")!
            ["fingerprint"]!.GetValue<string>().Should().Be(oldFingerprint);
        BindingOf(coordinator.CurrentDocument!.SessionBindings, "TraceViewer")!
            ["persistedSourceId"]!.GetValue<string>().Should().Be(TraceId);
        BindingOf(coordinator.CurrentDocument!.SessionBindings, "TraceViewer")!
            ["sourceFingerprint"]!.GetValue<string>().Should().Be(oldFingerprint);

        stagingRegistries.Should().HaveCount(2, "初始 staging + 决策后重新 staging");
        foreach (var registry in stagingRegistries)
            registry.Received(1).DisposeAllSources();
    }

    [Fact]
    public async Task UseNew_Malformed_Target_Classifies_As_InvalidPath()
    {
        const string oldFingerprint = "sha256:" + "0000000000000000000000000000000000000000000000000000000000000000";
        var document = HiddenDocument(
            new JsonArray(Resource("r1", "old.asc", oldFingerprint)),
            new JsonArray(Binding(
                "r1", "traceviewer", "TraceViewer", TraceId, "bundle-1", oldFingerprint)));
        Store.Save(document, WorkspacePath).Ok.Should().BeTrue();
        var host = new GapRecoveryHost
        {
            Inspection = Inspection(
                ($"binding:TraceViewer:{TraceId}", "runtime-1", "bundle-1", oldFingerprint)),
        };
        var prompt = new ScriptedChoicePrompt(
            [new WorkspaceResourceDecision("r1", WorkspaceDecisionKind.UseNew, "bad\0path")], []);
        var coordinator = NewCoordinator(
            new TestWorkspaceShellAdapter(), new WorkspaceSession(), host, prompt);

        var opened = await coordinator.OpenAsync(WorkspacePath, null);

        opened.Ok.Should().BeFalse();
        opened.Error.Should().Be(WorkspaceLoadError.InvalidPath,
            "非法路径必须是 InvalidPath，而不是 IoError/Corrupt");
        opened.Message.Should().Contain("资源路径无效");
    }

    [Fact]
    public async Task SaveAs_Rewrites_Original_And_Live_To_Same_Target()
    {
        // 旧工作区在 proj/old、资源在兄弟 logs、目标在 target：旧→目标基准深度不同，
        // 能抓住“投影按目标预重写 + Store 再重写”的双重 rebase。
        var oldDir = Directory.CreateDirectory(Path.Combine(_dir, "proj", "old")).FullName;
        var logsDir = Directory.CreateDirectory(Path.Combine(_dir, "logs")).FullName;
        var targetDir = Directory.CreateDirectory(Path.Combine(_dir, "target")).FullName;
        var oldWorkspace = Path.Combine(oldDir, "ws.pcworkspace.json");
        var targetPath = Path.Combine(targetDir, "ws.pcworkspace.json");
        var tracePath = Path.Combine(logsDir, "trace.asc");
        var replayPath = Path.Combine(logsDir, "replay.asc");
        File.WriteAllText(tracePath, "trace-live");
        File.WriteAllText(replayPath, "replay-original");
        var traceBytes = File.ReadAllBytes(tracePath);
        var replayBytes = File.ReadAllBytes(replayPath);
        var traceFp = await Hasher.ComputeAsync(tracePath);
        var replayFp = await Hasher.ComputeAsync(replayPath);
        const string staleFp =
            "sha256:" + "1111111111111111111111111111111111111111111111111111111111111111";
        var traceRel = Path.GetRelativePath(oldDir, tracePath);
        var replayRel = Path.GetRelativePath(oldDir, replayPath);

        // r2 只以 overlay Original 形式存在（用户 Skip，未恢复 live）；r1 有 live 源。
        var originalReplayResource = Resource(
            "r2", replayRel, staleFp, "customResourceField", "keep-resource");
        var originalReplayBinding = Binding(
            "r2", "replay", "Replay", ReplayId, "bundle-2", null,
            "customBindingField", "keep-binding");
        var document = HiddenDocument(
            new JsonArray(
                Resource("r1", traceRel, staleFp),
                originalReplayResource),
            new JsonArray(
                Binding("r1", "traceviewer", "TraceViewer", TraceId, "bundle-1"),
                originalReplayBinding));
        Store.Save(document, oldWorkspace).Ok.Should().BeTrue();

        var host = new GapRecoveryHost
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
            new TestWorkspaceShellAdapter(), new WorkspaceSession(), host, prompt,
            new WorkspaceStore(new WorkspaceFileStore()));

        var opened = await coordinator.OpenAsync(oldWorkspace, null);
        opened.Ok.Should().BeTrue(opened.Message);

        var firstSave = await coordinator.SaveCoreAsync();
        firstSave.Ok.Should().BeTrue(firstSave.Message);
        var oldBytes = File.ReadAllBytes(oldWorkspace);

        var saveAs = await coordinator.SaveAsAsync(targetPath);
        saveAs.Ok.Should().BeTrue(saveAs.Message);

        File.ReadAllBytes(oldWorkspace).Should().Equal(oldBytes,
            "SaveAs 不得改写原工作区文件");

        var reloaded = Store.Load(targetPath);
        reloaded.Error.Should().BeNull(reloaded.Message);
        var loaded = reloaded.Document!;
        loaded.Resources.Should().HaveCount(2, "Original 与 Live 条目必须同时存在");

        // Live 条目：使用 live 指纹，路径按旧基准→目标目录重写一次。
        var liveResource = ResourceOf(loaded.Resources, "r1")!;
        liveResource["fingerprint"]!.GetValue<string>().Should().Be(traceFp);
        var liveStored = liveResource["path"]!.GetValue<string>();
        liveStored.Should().Be(Path.GetRelativePath(targetDir, tracePath),
            "Live 路径只能重写一次（旧基准→目标），不得被目标基准二次重写");
        Path.GetFullPath(Path.Combine(targetDir, liveStored)).Should()
            .Be(Path.GetFullPath(tracePath), "保存后必须解析回真实 live 源");

        // Original 条目：除路径外逐字段保持原样（含 stale 指纹与未知字段）。
        var originalResource = ResourceOf(loaded.Resources, "r2")!;
        originalResource["id"]!.GetValue<string>().Should().Be("r2");
        originalResource["fingerprint"]!.GetValue<string>().Should().Be(staleFp,
            "未恢复资源必须保留原始指纹，不得被投影默认值改写");
        originalResource["customResourceField"]!.GetValue<string>().Should().Be("keep-resource");
        var originalStored = originalResource["path"]!.GetValue<string>();
        originalStored.Should().Be(Path.GetRelativePath(targetDir, replayPath),
            "Original 路径与 Live 路径共用同一旧→目标重写口径");
        Path.GetFullPath(Path.Combine(targetDir, originalStored)).Should()
            .Be(Path.GetFullPath(replayPath), "Original 资源仍指向原文件位置");

        var liveBinding = BindingOf(loaded.SessionBindings, "TraceViewer")!;
        liveBinding["persistedSourceId"]!.GetValue<string>().Should().Be(TraceId);
        liveBinding["sourceFingerprint"]!.GetValue<string>().Should().Be(traceFp);
        var originalBinding = BindingOf(loaded.SessionBindings, "Replay")!;
        originalBinding["persistedSourceId"]!.GetValue<string>().Should().Be(ReplayId);
        originalBinding["bundleSourceId"]!.GetValue<string>().Should().Be("bundle-2");
        originalBinding.ContainsKey("sourceFingerprint").Should().BeFalse(
            "未恢复 binding 的 locator 必须保持原始形状（无 live 指纹）");
        originalBinding["customBindingField"]!.GetValue<string>().Should().Be("keep-binding");

        File.ReadAllBytes(tracePath).Should().Equal(traceBytes);
        File.ReadAllBytes(replayPath).Should().Equal(replayBytes);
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

        /// <summary>可选：为每次 staging 生成带可观测资源的 staging 容器。</summary>
        public Func<WorkspaceStagedSession>? StagingFactory { get; set; }

        public Task<WorkspaceRecoveryInspection> InspectAsync(
            WorkspaceResourceParseResult parsed, string workspacePath, CancellationToken ct)
            => Task.FromResult(Inspection);

        public Task<WorkspaceStagedSession> StageAsync(
            WorkspaceRecoveryInspection inspection, WorkspaceRestorePlan plan,
            WorkspaceDecisionSet decisions, CancellationToken ct)
        {
            StagedDecisions.Add(decisions);
            return Task.FromResult(StagingFactory?.Invoke()
                ?? new WorkspaceStagedSession(null, null, []));
        }

        public void Commit(WorkspaceStagedSession staged) { }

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
