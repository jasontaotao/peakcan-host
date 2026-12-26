using System.IO;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>
/// 一次恢复预检的只读结果：每个 binding key 的定位候选、每个 tmtrace 资源
/// 解析出的 bundle DTO 与其绝对路径，以及资源 id → kind（raw/bundle 分派依据）。
/// </summary>
public sealed record WorkspaceRecoveryInspection(
    IReadOnlyDictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>> CandidatesByBindingKey,
    IReadOnlyDictionary<string, TraceSessionBundleDto> BundlesByResourceId,
    IReadOnlyDictionary<string, string> BundlePathsByResourceId,
    IReadOnlyDictionary<string, WorkspaceResourceKind>? ResourceKindsByResourceId = null,
    IReadOnlyDictionary<string, string>? ResourceRawKindsByResourceId = null)
{
    public WorkspaceResourceKind KindOf(string resourceId)
        => ResourceKindsByResourceId is not null
           && ResourceKindsByResourceId.TryGetValue(resourceId, out var kind)
            ? kind
            : WorkspaceResourceKind.Unknown;

    /// <summary>保留工作区 JSON 原始 kind；缺失时退回规范小写 kind 字符串。</summary>
    public string RawKindOf(string resourceId)
        => ResourceRawKindsByResourceId is not null
           && ResourceRawKindsByResourceId.TryGetValue(resourceId, out var raw)
            ? raw
            : WorkspaceResourceDocument.CanonicalKind(KindOf(resourceId));
}

/// <summary>
/// 工作区恢复宿主：预检 → staging → 零加载提交/丢弃 → 采集 live 源。
/// staging 阶段不得触碰 live 会话；<see cref="Commit"/> 只做集合 swap。
/// </summary>
public interface IWorkspaceRecoveryHost
{
    Task<WorkspaceRecoveryInspection> InspectAsync(
        WorkspaceResourceParseResult parsed, string workspacePath, CancellationToken ct);
    Task<WorkspaceStagedSession> StageAsync(
        WorkspaceRecoveryInspection inspection, WorkspaceRestorePlan plan,
        WorkspaceDecisionSet decisions, CancellationToken ct);
    void Commit(WorkspaceStagedSession staged);
    void Discard(WorkspaceStagedSession staged);
    Task<IReadOnlyList<WorkspaceLiveSource>> CaptureLiveSourcesAsync(CancellationToken ct);
}

/// <summary>生产实现：持有 Trace 会话服务、Replay VM 与 bundle library。</summary>
public sealed class WorkspaceRecoveryHost : IWorkspaceRecoveryHost
{
    /// <summary>
    /// 本宿主实际参与 staging 的资源类型（Ruling P44）：raw Asc/Blf 与 bundle
    /// Tmtrace（Replay bundle 同 kind）。DBC/ODX/A2L/参数集/Bench 由各自子域消费，
    /// 不在启动资源管线内，因此不能计入“未恢复”数量。
    /// </summary>
    public static bool IsStagedResourceKind(WorkspaceResourceKind kind)
        => kind is WorkspaceResourceKind.Asc or WorkspaceResourceKind.Blf
            or WorkspaceResourceKind.Tmtrace;

    private readonly ITraceSessionService _trace;
    private readonly ReplayViewModel _replay;
    private readonly TraceSessionLibrary _library;
    private readonly IWorkspaceContentHasher _hasher;
    private readonly IUdsOfflineLiveSourceProvider? _udsOffline;
    private readonly PeakCan.Host.Core.Resources.IProjectResources? _resources;

    /// <summary>
    /// Commit 成功后 bundle 加载源的运行时 id → 工作区资源 id。raw 源不在其中；
    /// 保存投影用它在原资源存在时复用原条目，避免为同一 bundle 再派生新资源。
    /// </summary>
    private readonly Dictionary<string, string> _traceResourceIdByRuntimeSource =
        new(StringComparer.Ordinal);

    /// <summary>Commit 成功的 Replay bundle 对应资源 id；raw Replay 为 null。</summary>
    private string? _replayBundleResourceId;

    /// <summary>
    /// Commit 成功的 Replay bundle 实际加载路径（bundle 内源文件路径）。捕获时只有
    /// live <c>LoadedFilePath</c> 仍是该路径才把源归到 bundle 资源；用户随后直接
    /// 打开另一个 raw 文件必须按 raw 资源处理，否则新路径永远不会被写入。
    /// </summary>
    private string? _replayBundleLoadPath;

    public WorkspaceRecoveryHost(
        ITraceSessionService trace, ReplayViewModel replay,
        TraceSessionLibrary library, IWorkspaceContentHasher hasher,
        IUdsOfflineLiveSourceProvider? udsOffline = null,
        PeakCan.Host.Core.Resources.IProjectResources? resources = null)
    {
        _trace = trace ?? throw new ArgumentNullException(nameof(trace));
        _replay = replay ?? throw new ArgumentNullException(nameof(replay));
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _hasher = hasher ?? throw new ArgumentNullException(nameof(hasher));
        _udsOffline = udsOffline;
        _resources = resources;
    }

    public async Task<WorkspaceRecoveryInspection> InspectAsync(
        WorkspaceResourceParseResult parsed, string workspacePath, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(parsed);
        ArgumentException.ThrowIfNullOrEmpty(workspacePath);
        var candidates = new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>(StringComparer.Ordinal);
        var bundles = new Dictionary<string, TraceSessionBundleDto>(StringComparer.Ordinal);
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        var kinds = new Dictionary<string, WorkspaceResourceKind>(StringComparer.Ordinal);
        var rawKinds = new Dictionary<string, string>(StringComparer.Ordinal);
        var dir = Path.GetDirectoryName(Path.GetFullPath(workspacePath)) ?? ".";

        foreach (var resource in parsed.Resources)
        {
            kinds[resource.Id] = resource.Kind;
            rawKinds[resource.Id] = resource.RawKind;
        }

        foreach (var resource in parsed.Resources)
        {
            ct.ThrowIfCancellationRequested();
            if (resource.Kind == WorkspaceResourceKind.Tmtrace)
            {
                var path = resource.PathKind == "absolute"
                    ? resource.Path : Path.GetFullPath(Path.Combine(dir, resource.Path));
                if (!File.Exists(path)) continue;
                var dto = await Task.Run(() => _library.Load(path), ct).ConfigureAwait(true);
                if (dto is null) continue;
                bundles[resource.Id] = dto;
                paths[resource.Id] = path;
                for (var i = 0; i < dto.Sources.Count; i++)
                {
                    var s = dto.Sources[i];
                    var candidate = new WorkspaceLocatorCandidate(
                        s.SourceId, s.SourceId,
                        string.IsNullOrEmpty(s.ContentHash) ? null : "sha256:" + s.ContentHash, i);
                    foreach (var binding in parsed.Bindings.Where(b => b.ResourceId == resource.Id))
                    {
                        if (!candidates.TryGetValue(binding.Key, out var list))
                            candidates[binding.Key] = list = new List<WorkspaceLocatorCandidate>();
                        ((List<WorkspaceLocatorCandidate>)list).Add(candidate);
                    }
                }
            }
            else if (resource.Kind is WorkspaceResourceKind.Asc or WorkspaceResourceKind.Blf)
            {
                // 生产捕获记录的是 raw .asc/.blf 路径。只有一个稳定标记（资源 id），
                // 实际匹配交给指纹；缺失指纹时保持 Unresolved，绝不凭空发明一个。
                var path = resource.PathKind == "absolute"
                    ? resource.Path : Path.GetFullPath(Path.Combine(dir, resource.Path));
                if (!File.Exists(path)) continue;
                paths[resource.Id] = path;
                for (var i = 0; i < parsed.Bindings.Count; i++)
                {
                    var binding = parsed.Bindings[i];
                    if (binding.ResourceId != resource.Id) continue;

                    WorkspaceLocatorCandidate candidate;
                    if (binding.Domain == WorkspaceSourceDomain.UdsOffline)
                    {
                        // 9e：离线证据的运行时身份是文件指纹；指纹缺失时不得造假身份。
                        if (resource.Fingerprint is not { } fps) continue;
                        candidate = new WorkspaceLocatorCandidate(fps, null, fps, i);
                    }
                    else if (binding.Domain is WorkspaceSourceDomain.TraceViewer
                             or WorkspaceSourceDomain.Replay)
                    {
                        candidate = new WorkspaceLocatorCandidate(
                            resource.Id, null, resource.Fingerprint, i);
                    }
                    else
                    {
                        continue;
                    }

                    if (!candidates.TryGetValue(binding.Key, out var list))
                        candidates[binding.Key] = list = new List<WorkspaceLocatorCandidate>();
                    ((List<WorkspaceLocatorCandidate>)list).Add(candidate);
                }
            }
        }

        return new WorkspaceRecoveryInspection(candidates, bundles, paths, kinds, rawKinds);
    }

    public async Task<WorkspaceStagedSession> StageAsync(
        WorkspaceRecoveryInspection inspection, WorkspaceRestorePlan plan,
        WorkspaceDecisionSet decisions, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(inspection);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(decisions);
        var warnings = new List<string>();
        TraceSessionStaging? traceStaging = null;
        ReplayStaging? replayStaging = null;
        PeakCan.Host.Core.Resources.IProjectResourceTransaction? resourceTransaction = null;

        try
        {
            resourceTransaction = _resources?.BeginTransaction();
            ct.ThrowIfCancellationRequested();

            // 资源级决策在选组之前生效：Skip 的资源不参与 staging；Relocate/UseNew
            // 覆盖 bundle 路径（原路径缺失时也必须以新路径为准）。UseAsNew 不改加载
            // 文件，只改变 binding 身份（由协调器迁移）。
            var skippedResources = new HashSet<string>(StringComparer.Ordinal);
            var effectivePaths = new Dictionary<string, string>(
                inspection.BundlePathsByResourceId, StringComparer.Ordinal);
            var actualFingerprints = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var decision in decisions.Resources)
            {
                switch (decision.Kind)
                {
                    case WorkspaceDecisionKind.Skip:
                        skippedResources.Add(decision.ResourceId);
                        warnings.Add($"ResourceSkipped:{decision.ResourceId}");
                        break;
                    case WorkspaceDecisionKind.Relocate:
                    case WorkspaceDecisionKind.UseNew:
                        if (!string.IsNullOrWhiteSpace(decision.NewPath))
                            effectivePaths[decision.ResourceId] = decision.NewPath!;
                        break;
                    case WorkspaceDecisionKind.UseAsNew:
                        break;
                }
            }

            // 用户为某个 binding 选定的运行时源按 bundle 源 id 记账，使后续保存
            // 投影能看到它；下面 staging 分派与 restored 记账共用。
            var chosenSources = decisions.Bindings
                .Where(d => !string.IsNullOrWhiteSpace(d.RuntimeSourceId))
                .ToDictionary(d => d.BindingKey, d => d.RuntimeSourceId!, StringComparer.Ordinal);

            // 成功恢复的资源/binding 记账：只有它们从保存 overlay 的 Original 底座
            // 中移除，用户之后卸载源才不会在下次保存时“复活”。
            var restoredResourceIds = new List<string>();
            var restoredBindingKeys = new List<string>();
            // 打开侧身份记账：只记录最终 staging 真正绑定到 live 运行时源的项；
            // 未命中的 binding key 进 unresolved，由 WorkspaceStagedSession 暴露。
            var bindingRuntime = new Dictionary<string, string>(StringComparer.Ordinal);
            var unresolved = new List<string>();
            string? stagedTraceBundleResourceId = null;
            string? stagedReplayBundleResourceId = null;
            string? stagedReplayResourceId = null;

            // TraceViewer：Tmtrace 走 bundle staging；ASC/BLF 收集所有已决策路径后
            // 一次性 StageSourcesAsync。多个 raw 源合法；MultipleTraceViewerBundles
            // Unsupported 只针对 >1 个 bundle。
            var traceGroups = plan.Bindings
                .Where(b => b.Binding.Domain == WorkspaceSourceDomain.TraceViewer
                         && b.Binding.ResourceId is not null
                         && !skippedResources.Contains(b.Binding.ResourceId))
                .GroupBy(b => b.Binding.ResourceId!, StringComparer.Ordinal)
                .ToList();

            if (traceGroups.Count > 0)
            {
                var rawPaths = new List<(string ResourceId, string Path)>();
                string? bundleResourceId = null;
                string? bundlePath = null;
                foreach (var group in traceGroups)
                {
                    var kind = inspection.KindOf(group.Key);
                    if (kind is WorkspaceResourceKind.Asc or WorkspaceResourceKind.Blf)
                    {
                        if (effectivePaths.TryGetValue(group.Key, out var rawPath))
                            rawPaths.Add((group.Key, rawPath));
                        else
                            warnings.Add($"ResourcePathMissing:{group.Key}");
                        continue;
                    }

                    if (bundleResourceId is null)
                    {
                        bundleResourceId = group.Key;
                        if (!effectivePaths.TryGetValue(group.Key, out bundlePath))
                        {
                            warnings.Add($"BundleMissing:{group.Key}");
                            bundlePath = null;
                        }
                    }
                    else
                    {
                        warnings.Add($"MultipleTraceViewerBundlesUnsupported:{group.Key}");
                    }
                }

                if (bundlePath is not null)
                {
                    var bundleGroup = traceGroups.First(g => g.Key == bundleResourceId);
                    traceStaging = await _trace.StageSessionAsync(bundlePath, ct).ConfigureAwait(true);
                    stagedTraceBundleResourceId = bundleResourceId;
                    // 源缺失由 staging 自己产出唯一的 BundleSourceMissing:<path> 告警。
                    warnings.AddRange(traceStaging.Warnings);
                    if (traceStaging.Registry.Sources.Count > 0)
                    {
                        restoredResourceIds.Add(bundleResourceId!);
                        var dto = inspection.BundlesByResourceId.GetValueOrDefault(bundleResourceId!);
                        foreach (var status in bundleGroup)
                        {
                            var bundleSourceId =
                                chosenSources.GetValueOrDefault(status.Binding.Key)
                                ?? status.Binding.BundleSourceId;
                            if (bundleSourceId is not null
                                && BundleSourceLoaded(traceStaging, dto, bundleSourceId))
                            {
                                restoredBindingKeys.Add(status.Binding.Key);
                            }
                        }
                    }

                    // bundle 源的 runtime id 来自 staging 的 BundleToRuntimeSourceIds；
                    // 缺失源（未加载成功）不映射，由 unresolved 显式表达。
                    foreach (var status in bundleGroup)
                    {
                        var bundleSourceId =
                            chosenSources.GetValueOrDefault(status.Binding.Key)
                            ?? status.Binding.BundleSourceId;
                        if (bundleSourceId is not null
                            && traceStaging.BundleToRuntimeSourceIds.TryGetValue(
                                bundleSourceId, out var runtime))
                        {
                            bindingRuntime[status.Binding.Key] = runtime;
                        }
                        else if (!restoredBindingKeys.Contains(status.Binding.Key))
                        {
                            unresolved.Add(status.Binding.Key);
                        }
                    }

                    // 同一 TraceViewer 会话不可能同时由 bundle 与 raw 文件描述；
                    // 已 stage bundle 时 raw 资源不加载，但不能静默丢弃。
                    foreach (var (resourceId, _) in rawPaths)
                        warnings.Add($"MixedTraceViewerSourcesUnsupported:{resourceId}");
                }
                else if (rawPaths.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    traceStaging = await _trace.StageSourcesAsync(
                        rawPaths.Select(p => p.Path).ToList(), ct).ConfigureAwait(true);
                    warnings.AddRange(traceStaging.Warnings);
                    foreach (var (resourceId, path) in rawPaths)
                    {
                        if (traceStaging.MissingPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
                            continue;
                        restoredResourceIds.Add(resourceId);
                        foreach (var status in traceGroups.First(g => g.Key == resourceId))
                            restoredBindingKeys.Add(status.Binding.Key);
                    }

                    // raw 源按最终有效路径 + 输入顺序（occurrence）与 staging 结果配对：
                    // 同路径多实例从该路径的队列中依次消费，不得按文件名或首项兜底。
                    var pools = traceStaging.RawSourceResults
                        .GroupBy(r => Path.GetFullPath(r.Path), StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(g => g.Key, g => new Queue<TraceSourceStagingResult>(g),
                            StringComparer.OrdinalIgnoreCase);
                    foreach (var (resourceId, path) in rawPaths)
                    {
                        var group = traceGroups.First(g => g.Key == resourceId);
                        TraceSourceStagingResult? match = null;
                        if (pools.TryGetValue(Path.GetFullPath(path), out var queue)
                            && queue.Count > 0)
                        {
                            match = queue.Dequeue();
                        }

                        if (match?.RuntimeSourceId is { } runtime)
                        {
                            foreach (var status in group)
                                bindingRuntime[status.Binding.Key] = runtime;
                        }
                        else
                        {
                            foreach (var status in group)
                                unresolved.Add(status.Binding.Key);
                        }
                    }
                }
            }

            var replayGroups = plan.Bindings
                .Where(b => b.Binding.Domain == WorkspaceSourceDomain.Replay
                         && b.Binding.ResourceId is not null
                         && !skippedResources.Contains(b.Binding.ResourceId))
                .GroupBy(b => b.Binding.ResourceId!, StringComparer.Ordinal)
                .ToList();
            if (replayGroups.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var supported = replayGroups[0];
                if (effectivePaths.TryGetValue(supported.Key, out var replayPath))
                {
                    var kind = inspection.KindOf(supported.Key);
                    var isRawFile = kind is WorkspaceResourceKind.Asc or WorkspaceResourceKind.Blf;
                    replayStaging = isRawFile
                        ? await _replay.StageFileAsync(replayPath, ct).ConfigureAwait(true)
                        : await _replay.StageReplayAsync(replayPath, ct).ConfigureAwait(true);
                    if (!isRawFile) stagedReplayBundleResourceId = supported.Key;
                    warnings.AddRange(replayStaging.Warnings);
                    restoredResourceIds.Add(supported.Key);
                    stagedReplayResourceId = supported.Key;
                    // Replay 会话只有一个 live 源，运行时 id 固定为 "replay"。
                    foreach (var status in supported)
                    {
                        restoredBindingKeys.Add(status.Binding.Key);
                        bindingRuntime[status.Binding.Key] = "replay";
                    }
                }
                else
                {
                    warnings.Add($"ReplayBundleMissing:{supported.Key}");
                }

                foreach (var skipped in replayGroups.Skip(1))
                    warnings.Add($"MultipleReplayBundlesUnsupported:{skipped.Key}");
            }

            // 9e：UdsOffline 不加载文件，只确认资源可定位并登记运行时身份。
            var udsGroups = plan.Bindings
                .Where(b => b.Binding.Domain == WorkspaceSourceDomain.UdsOffline
                         && b.Binding.ResourceId is not null
                         && !skippedResources.Contains(b.Binding.ResourceId))
                .GroupBy(b => b.Binding.ResourceId!, StringComparer.Ordinal)
                .ToList();
            foreach (var group in udsGroups)
            {
                var resourceId = group.Key;
                var status = plan.Resources.FirstOrDefault(
                    r => string.Equals(r.ResourceId, resourceId, StringComparison.Ordinal));
                var decided = decisions.Resources.Any(d =>
                    string.Equals(d.ResourceId, resourceId, StringComparison.Ordinal)
                    && d.Kind is WorkspaceDecisionKind.Relocate or WorkspaceDecisionKind.UseNew);

                // Ok：指纹未变；Changed/Missing + 用户决策：按用户指到的新文件重新取指纹。
                // Changed/Missing 且未决策一律 unresolved——不得静默采用新内容或凭空恢复。
                var restorable = status?.State == WorkspaceResourceState.Ok
                    || (status?.State is WorkspaceResourceState.Changed
                            or WorkspaceResourceState.Missing
                        && decided);
                if (restorable && effectivePaths.TryGetValue(resourceId, out var udsPath))
                {
                    string? actual = null;
                    var unreadable = false;
                    try
                    {
                        actual = await _hasher.ComputeAsync(udsPath, ct).ConfigureAwait(true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // 可选证据文件读不了不得让整个工作区打开失败：结构化告警 + unresolved。
                        unreadable = true;
                        warnings.Add($"UdsOfflineResourceUnreadable:{resourceId}:{ex.Message}");
                    }

                    if (actual is null)
                    {
                        if (!unreadable)
                            warnings.Add($"UdsOfflineResourceMissing:{resourceId}");
                        foreach (var item in group)
                            unresolved.Add(item.Binding.Key);
                        continue;
                    }

                    restoredResourceIds.Add(resourceId);
                    actualFingerprints[resourceId] = actual;
                    foreach (var item in group)
                    {
                        restoredBindingKeys.Add(item.Binding.Key);
                        bindingRuntime[item.Binding.Key] = actual;
                    }
                }
                else
                {
                    foreach (var item in group)
                        unresolved.Add(item.Binding.Key);
                }
            }

            // 资源只有在它的全部 staged binding 都恢复成功时才归 live 所有。
            // 部分 bundle（某源缺失）时资源必须留在 Original：否则之后卸载唯一
            // 成功源会写出“binding 指向不存在资源”的悬空文档。
            var fullyRestoredResourceIds = new HashSet<string>(
                restoredResourceIds, StringComparer.Ordinal);
            var restoredKeySet = new HashSet<string>(
                restoredBindingKeys, StringComparer.Ordinal);
            foreach (var group in traceGroups.Concat(replayGroups).Concat(udsGroups))
            {
                if (group.Any(status => !restoredKeySet.Contains(status.Binding.Key)))
                    fullyRestoredResourceIds.Remove(group.Key);
            }

            // Bindings 供 Task 7 的保存投影复用；staging 只按计划生效，不做身份迁移
            // （UseAsNew 的迁移由协调器的 WorkspaceDecisionPlanner 负责）。
            var bindings = plan.Bindings
                .Where(b => b.Binding.ResourceId is null
                            || !skippedResources.Contains(b.Binding.ResourceId))
                .Select(b => chosenSources.TryGetValue(b.Binding.Key, out var chosen)
                    ? b.Binding with { BundleSourceId = chosen }
                    : b.Binding)
                .ToList();

            // 已进入 staging 口径（TraceViewer/Replay）但最终没有运行时映射的
            // binding 一律显式 unresolved；包括资源路径缺失与 unsupported 多实例。
            foreach (var binding in bindings)
            {
                if (binding.Domain is WorkspaceSourceDomain.TraceViewer
                        or WorkspaceSourceDomain.Replay
                    && !bindingRuntime.ContainsKey(binding.Key))
                {
                    unresolved.Add(binding.Key);
                }
            }

            if (traceStaging is not null)
            {
                var resourceIdByRuntimeSource = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var binding in bindings)
                {
                    if (binding.Domain == WorkspaceSourceDomain.TraceViewer
                        && binding.ResourceId is { } resourceId
                        && bindingRuntime.TryGetValue(binding.Key, out var runtimeSourceId))
                    {
                        resourceIdByRuntimeSource[runtimeSourceId] = resourceId;
                        if (binding.Raw["channelDbcs"] is { } channelDbcs)
                            await TraceChannelDbcs.RestoreWorkspaceAsync(traceStaging, runtimeSourceId,
                                channelDbcs, warnings, ct).ConfigureAwait(true);
                    }
                }

                traceStaging.ResourceIdByRuntimeSourceId = resourceIdByRuntimeSource;
            }

            if (resourceTransaction is not null)
            {
                foreach (var status in plan.Resources)
                {
                    if (!fullyRestoredResourceIds.Contains(status.ResourceId)) continue;
                    var resolvedPath = effectivePaths.TryGetValue(status.ResourceId, out var effectivePath)
                        && !string.IsNullOrWhiteSpace(effectivePath)
                            ? effectivePath
                            : status.ResolvedPath;
                    if (string.IsNullOrWhiteSpace(resolvedPath)) continue;

                    var fingerprint = actualFingerprints.TryGetValue(status.ResourceId, out var actual)
                        ? actual
                        : status.ActualFingerprint;
                    var pathChanged = !string.Equals(
                        resolvedPath, status.ResolvedPath, StringComparison.OrdinalIgnoreCase);
                    if (pathChanged || string.IsNullOrEmpty(fingerprint))
                    {
                        try
                        {
                            fingerprint = await _hasher.ComputeAsync(resolvedPath, ct)
                                .ConfigureAwait(true);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            // 资源文件不可读时沿用计划指纹（可能为空），不伪造。
                        }
                    }

                    var kind = inspection.KindOf(status.ResourceId);
                    resourceTransaction.Stage(
                        MapResourceKind(kind),
                        status.ResourceId,
                        resolvedPath,
                        fingerprint,
                        persistedKind: inspection.RawKindOf(status.ResourceId));
                }
            }

            return new WorkspaceStagedSession(
                traceStaging, replayStaging, warnings, bindings,
                fullyRestoredResourceIds.ToList(), restoredBindingKeys,
                bindingRuntime, unresolved.Distinct().ToList())
            {
                TraceBundleResourceId = stagedTraceBundleResourceId,
                ReplayBundleResourceId = stagedReplayBundleResourceId,
                ReplayResourceId = stagedReplayResourceId,
                ResourceTransaction = resourceTransaction,
            };
        }
        catch
        {
            // 任一域 staging 失败：已 stage 的另一个域必须当场释放，不能等 GC 或
            // 交给未返回的 WorkspaceStagedSession。
            resourceTransaction?.Dispose();
            traceStaging?.Dispose();
            replayStaging?.Dispose();
            throw;
        }
    }

    private static PeakCan.Host.Core.Resources.ResourceKind MapResourceKind(
        WorkspaceResourceKind kind)
        => kind switch
        {
            WorkspaceResourceKind.Dbc => PeakCan.Host.Core.Resources.ResourceKind.Dbc,
            WorkspaceResourceKind.Odx => PeakCan.Host.Core.Resources.ResourceKind.Odx,
            WorkspaceResourceKind.A2l => PeakCan.Host.Core.Resources.ResourceKind.A2l,
            WorkspaceResourceKind.Asc or WorkspaceResourceKind.Blf
                or WorkspaceResourceKind.Mf4 or WorkspaceResourceKind.Tmtrace
                => PeakCan.Host.Core.Resources.ResourceKind.Log,
            WorkspaceResourceKind.ParameterSet
                => PeakCan.Host.Core.Resources.ResourceKind.ChannelConfig,
            _ => PeakCan.Host.Core.Resources.ResourceKind.Other,
        };

    /// <summary>
    /// bundle 内某个 source 是否真的加载成功：映射存在，且（若 DTO 可查）其记录
    /// 路径不在 <see cref="TraceSessionStaging.MissingPaths"/> 中。
    /// </summary>
    private static bool BundleSourceLoaded(
        TraceSessionStaging staging, TraceSessionBundleDto? dto, string bundleSourceId)
    {
        if (!staging.BundleToRuntimeSourceIds.ContainsKey(bundleSourceId)) return false;
        if (dto is null) return true;
        var source = dto.Sources.FirstOrDefault(s =>
            string.Equals(s.SourceId, bundleSourceId, StringComparison.Ordinal));
        return source is null
               || !staging.MissingPaths.Contains(source.Path, StringComparer.OrdinalIgnoreCase);
    }

    public void Commit(WorkspaceStagedSession staged)
    {
        ArgumentNullException.ThrowIfNull(staged);
        // 资源事务必须先提交：trace/replay 的 swap 会发布来源并按路径查询台账里的
        // 资源 id，未提交时查不到工作区资源，会把来源关联到路径派生的临时 id。
        staged.ResourceTransaction?.Commit();

        try
        {
            if (staged.Trace is not null)
            {
                _trace.CommitStaged(staged.Trace);
                // 成功 swap 后才更新资源身份：raw staging（id 为 null）会清空旧 bundle 映射。
                _traceResourceIdByRuntimeSource.Clear();
                if (staged.TraceBundleResourceId is { } traceResourceId)
                {
                    foreach (var runtimeSourceId in staged.Trace.BundleToRuntimeSourceIds.Values)
                        _traceResourceIdByRuntimeSource[runtimeSourceId] = traceResourceId;
                }
            }

            if (staged.Replay is not null)
            {
                _replay.CommitStaged(staged.Replay, staged.ReplayResourceId);
                _replayBundleResourceId = staged.ReplayBundleResourceId;
                _replayBundleLoadPath = staged.Replay.LoadPath;
            }
        }
        catch
        {
            // swap 失败：live 会话由 TraceSessionService 自身回滚；资源台账必须同步
            // 回滚，否则会留下本次恢复已提交的资源。
            staged.ResourceTransaction?.Rollback();
            throw;
        }
    }

    public void Discard(WorkspaceStagedSession staged)
    {
        ArgumentNullException.ThrowIfNull(staged);
        staged.Dispose();
    }

    public async Task<IReadOnlyList<WorkspaceLiveSource>> CaptureLiveSourcesAsync(
        CancellationToken ct)
    {
        var result = new List<WorkspaceLiveSource>();
        var index = 0;
        foreach (var source in _trace.Sources)
        {
            ct.ThrowIfCancellationRequested();
            string? fingerprint = null;
            if (!string.IsNullOrEmpty(source.Path) && File.Exists(source.Path))
                fingerprint = await _hasher.ComputeAsync(source.Path, ct).ConfigureAwait(false);
            result.Add(new WorkspaceLiveSource(
                WorkspaceSourceDomain.TraceViewer, "traceviewer",
                source.SourceId, _trace.GetBundleSourceId(source.SourceId), fingerprint,
                index++, source.DisplayName, null, source.Path,
                _traceResourceIdByRuntimeSource.GetValueOrDefault(source.SourceId))
            {
                ChannelDbcs = _trace.CaptureChannelDbcs(source),
            });
        }
        if (_replay.LoadedFilePath is { } replayPath)
        {
            ct.ThrowIfCancellationRequested();
            string? fingerprint = File.Exists(replayPath)
                ? await _hasher.ComputeAsync(replayPath, ct).ConfigureAwait(false)
                : null;
            result.Add(new WorkspaceLiveSource(
                WorkspaceSourceDomain.Replay, "replay", "replay",
                null, fingerprint, index, Path.GetFileNameWithoutExtension(replayPath), null,
                replayPath, ReplaySourceResourceId(replayPath)));
        }
        if (_udsOffline?.CreateLiveSource() is { } udsSource)
            result.Add(udsSource);
        return result;
    }

    /// <summary>
    /// live Replay 载荷仍是本次 workspace bundle 恢复出的文件时返回 bundle 资源 id；
    /// 用户随后直接打开别的 raw 文件时返回 null，让它按 raw 路径资源保存。
    /// 路径按规范化全路径、忽略大小写比较。
    /// </summary>
    private string? ReplaySourceResourceId(string loadedPath)
    {
        if (_replayBundleResourceId is null || _replayBundleLoadPath is null) return null;
        try
        {
            return string.Equals(
                Path.GetFullPath(loadedPath), Path.GetFullPath(_replayBundleLoadPath),
                StringComparison.OrdinalIgnoreCase)
                ? _replayBundleResourceId
                : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
            or PathTooLongException)
        {
            return null;
        }
    }
}
