using System.IO;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>
/// 一次恢复预检的只读结果：每个 binding key 的定位候选、每个 tmtrace 资源
/// 解析出的 bundle DTO 与其绝对路径。
/// </summary>
public sealed record WorkspaceRecoveryInspection(
    IReadOnlyDictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>> CandidatesByBindingKey,
    IReadOnlyDictionary<string, TraceSessionBundleDto> BundlesByResourceId,
    IReadOnlyDictionary<string, string> BundlePathsByResourceId);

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
    private readonly ITraceSessionService _trace;
    private readonly ReplayViewModel _replay;
    private readonly TraceSessionLibrary _library;
    private readonly IWorkspaceContentHasher _hasher;

    public WorkspaceRecoveryHost(
        ITraceSessionService trace, ReplayViewModel replay,
        TraceSessionLibrary library, IWorkspaceContentHasher hasher)
    {
        _trace = trace ?? throw new ArgumentNullException(nameof(trace));
        _replay = replay ?? throw new ArgumentNullException(nameof(replay));
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _hasher = hasher ?? throw new ArgumentNullException(nameof(hasher));
    }

    public async Task<WorkspaceRecoveryInspection> InspectAsync(
        WorkspaceResourceParseResult parsed, string workspacePath, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(parsed);
        ArgumentException.ThrowIfNullOrEmpty(workspacePath);
        var candidates = new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>(StringComparer.Ordinal);
        var bundles = new Dictionary<string, TraceSessionBundleDto>(StringComparer.Ordinal);
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        var dir = Path.GetDirectoryName(Path.GetFullPath(workspacePath)) ?? ".";

        foreach (var resource in parsed.Resources
                     .Where(r => r.Kind == WorkspaceResourceKind.Tmtrace))
        {
            ct.ThrowIfCancellationRequested();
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

        return new WorkspaceRecoveryInspection(candidates, bundles, paths);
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

        try
        {
            ct.ThrowIfCancellationRequested();

            // 资源级决策在选组之前生效：Skip 的资源不参与 staging；Relocate/UseNew
            // 覆盖 bundle 路径（原路径缺失时也必须以新路径为准）。UseAsNew 不改加载
            // 文件，只改变 binding 身份（由协调器迁移）。
            var skippedResources = new HashSet<string>(StringComparer.Ordinal);
            var effectivePaths = new Dictionary<string, string>(
                inspection.BundlePathsByResourceId, StringComparer.Ordinal);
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

            // 约束（9b）：一次恢复只支持一个 TraceViewer bundle 和一个 Replay 源。
            // 多余资源一律不 stage（不加载、不泄漏），只发结构化 warning 并命名
            // 被跳过的资源，便于用户/日志定位。
            var traceGroups = plan.Bindings
                .Where(b => b.Binding.Domain == WorkspaceSourceDomain.TraceViewer
                         && b.Binding.ResourceId is not null
                         && !skippedResources.Contains(b.Binding.ResourceId))
                .GroupBy(b => b.Binding.ResourceId!, StringComparer.Ordinal)
                .ToList();

            if (traceGroups.Count > 0)
            {
                var supported = traceGroups[0];
                if (effectivePaths.TryGetValue(supported.Key, out var bundlePath))
                {
                    traceStaging = await _trace.StageSessionAsync(bundlePath, ct).ConfigureAwait(true);
                    // 源缺失由 staging 自己产出唯一的 BundleSourceMissing:<path> 告警。
                    warnings.AddRange(traceStaging.Warnings);
                }
                else
                {
                    warnings.Add($"BundleMissing:{supported.Key}");
                }

                foreach (var skipped in traceGroups.Skip(1))
                    warnings.Add($"MultipleTraceViewerBundlesUnsupported:{skipped.Key}");
            }

            var replayBindings = plan.Bindings
                .Where(b => b.Binding.Domain == WorkspaceSourceDomain.Replay
                         && b.Binding.ResourceId is not null
                         && !skippedResources.Contains(b.Binding.ResourceId))
                .ToList();
            if (replayBindings.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var supported = replayBindings[0].Binding.ResourceId!;
                if (effectivePaths.TryGetValue(supported, out var replayPath))
                {
                    replayStaging = await _replay.StageReplayAsync(replayPath, ct).ConfigureAwait(true);
                    warnings.AddRange(replayStaging.Warnings);
                }
                else
                {
                    warnings.Add($"ReplayBundleMissing:{supported}");
                }

                foreach (var skipped in replayBindings.Skip(1))
                    warnings.Add($"MultipleReplayBundlesUnsupported:{skipped.Binding.ResourceId}");
            }

            // Bindings 供 Task 7 的保存投影复用；staging 只按计划生效，不做身份迁移
            // （UseAsNew 的迁移由协调器的 WorkspaceDecisionPlanner 负责）。用户为某个
            // binding 选定的运行时源按 bundle 源 id 记账，使后续保存投影能看到它。
            var chosenSources = decisions.Bindings
                .Where(d => !string.IsNullOrWhiteSpace(d.RuntimeSourceId))
                .ToDictionary(d => d.BindingKey, d => d.RuntimeSourceId!, StringComparer.Ordinal);
            var bindings = plan.Bindings
                .Where(b => b.Binding.ResourceId is null
                            || !skippedResources.Contains(b.Binding.ResourceId))
                .Select(b => chosenSources.TryGetValue(b.Binding.Key, out var chosen)
                    ? b.Binding with { BundleSourceId = chosen }
                    : b.Binding)
                .ToList();
            return new WorkspaceStagedSession(traceStaging, replayStaging, warnings, bindings);
        }
        catch
        {
            // 任一域 staging 失败：已 stage 的另一个域必须当场释放，不能等 GC 或
            // 交给未返回的 WorkspaceStagedSession。
            traceStaging?.Dispose();
            replayStaging?.Dispose();
            throw;
        }
    }

    public void Commit(WorkspaceStagedSession staged)
    {
        ArgumentNullException.ThrowIfNull(staged);
        if (staged.Trace is not null) _trace.CommitStaged(staged.Trace);
        if (staged.Replay is not null) _replay.CommitStaged(staged.Replay);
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
                source.SourceId, null, fingerprint, index++, source.DisplayName, null, source.Path));
        }
        if (_replay.LoadedFilePath is { } replayPath)
        {
            ct.ThrowIfCancellationRequested();
            string? fingerprint = File.Exists(replayPath)
                ? await _hasher.ComputeAsync(replayPath, ct).ConfigureAwait(false)
                : null;
            result.Add(new WorkspaceLiveSource(
                WorkspaceSourceDomain.Replay, "replay", "replay",
                null, fingerprint, index, Path.GetFileNameWithoutExtension(replayPath), null, replayPath));
        }
        return result;
    }
}
