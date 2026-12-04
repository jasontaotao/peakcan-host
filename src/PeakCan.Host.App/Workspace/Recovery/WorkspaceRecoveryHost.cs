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

        // 约束：一次恢复只有一个 Trace 会话槽（WorkspaceStagedSession.Trace 是单值）。
        // 同一工作区出现多个 TraceViewer bundle 资源时，后一个 staging 会覆盖前一个；
        // 这是当前契约的明确边界，Task 7 若需要多 bundle 必须扩展 staging 容器。
        // TraceViewer 绑定：同一资源的多个 binding 共享一个 bundle staging。
        foreach (var group in plan.Bindings
                     .Where(b => b.Binding.Domain == WorkspaceSourceDomain.TraceViewer
                              && b.Binding.ResourceId is not null)
                     .GroupBy(b => b.Binding.ResourceId!, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (!inspection.BundlePathsByResourceId.TryGetValue(group.Key, out var bundlePath))
            {
                warnings.Add($"BundleMissing:{group.Key}");
                continue;
            }
            traceStaging = await _trace.StageSessionAsync(bundlePath, ct).ConfigureAwait(true);
            warnings.AddRange(traceStaging.Warnings);
            if (traceStaging.MissingPaths.Count > 0)
                warnings.AddRange(traceStaging.MissingPaths.Select(p => $"SourceMissing:{p}"));
        }

        // Replay 绑定：单源 bundle。
        var replayBinding = plan.Bindings.FirstOrDefault(
            b => b.Binding.Domain == WorkspaceSourceDomain.Replay
                 && b.Binding.ResourceId is not null);
        if (replayBinding?.Binding.ResourceId is { } replayResourceId
            && inspection.BundlePathsByResourceId.TryGetValue(replayResourceId, out var replayPath))
        {
            replayStaging = await _replay.StageReplayAsync(replayPath, ct).ConfigureAwait(true);
            warnings.AddRange(replayStaging.Warnings);
        }

        // Bindings 供 Task 7 的保存投影复用；staging 只按计划生效，不做身份迁移
        // （UseAsNew 的迁移由协调器的 WorkspaceDecisionPlanner 负责）。
        var bindings = plan.Bindings.Select(b => b.Binding).ToList();
        return new WorkspaceStagedSession(traceStaging, replayStaging, warnings, bindings);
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
