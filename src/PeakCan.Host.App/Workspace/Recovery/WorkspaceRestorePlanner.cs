using System.IO;

namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>恢复前的资源状态（spec §5.1）。</summary>
public enum WorkspaceResourceState { Ok, Missing, Changed, Unresolved, Unsupported }

/// <summary>单个资源在恢复计划中的状态；<see cref="ActualFingerprint"/> 只在可读文件上计算。</summary>
public sealed record WorkspaceResourceStatus(
    string ResourceId, WorkspaceResourceState State, string? ResolvedPath,
    string? ActualFingerprint, string? Detail);

/// <summary>单个 session binding 的定位结果；<see cref="CandidateIds"/> 仅在 Choice 时非空。</summary>
public sealed record WorkspaceBindingStatus(
    WorkspaceSessionBinding Binding, WorkspaceLocatorOutcome Outcome,
    string? RuntimeSourceId, IReadOnlyList<string> CandidateIds);

/// <summary>依赖图的影响面：某个视图实例依赖哪些资源与绑定（spec §5.3）。</summary>
public sealed record WorkspaceAffectedView(
    string ViewInstance, IReadOnlyList<string> ResourceIds, IReadOnlyList<string> BindingKeys);

/// <summary>
/// 只读恢复计划。<see cref="NeedsDecisions"/> 为 true 表示存在缺失/变化/未解析
/// 的资源或未自动命中的 binding，调用方必须让用户决策，不得静默替换或自动换主源。
/// </summary>
public sealed record WorkspaceRestorePlan(
    IReadOnlyList<WorkspaceResourceStatus> Resources,
    IReadOnlyList<WorkspaceBindingStatus> Bindings,
    IReadOnlyList<WorkspaceAffectedView> AffectedViews,
    IReadOnlyList<string> Warnings)
{
    public bool NeedsDecisions =>
        Resources.Any(r => r.State is WorkspaceResourceState.Missing or WorkspaceResourceState.Changed
                              or WorkspaceResourceState.Unresolved)
        || Bindings.Any(b => b.Outcome != WorkspaceLocatorOutcome.Matched);
}

/// <summary>
/// 恢复计划器：PlanAsync 执行真实文件检查与内容哈希；Plan 是不做文件 I/O 的
/// 纯内存重载（调用方已掌握指纹/测试场景）。两者都不加载、不卸载任何源。
/// </summary>
public static class WorkspaceRestorePlanner
{
    public static async Task<WorkspaceRestorePlan> PlanAsync(
        WorkspaceResourceParseResult parsed, string workspacePath,
        IWorkspaceContentHasher hasher,
        IReadOnlyDictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>> candidatesByBindingKey,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(parsed);
        ArgumentNullException.ThrowIfNull(hasher);
        ArgumentNullException.ThrowIfNull(candidatesByBindingKey);

        var workspaceDir = Path.GetDirectoryName(Path.GetFullPath(workspacePath)) ?? ".";
        var statuses = new Dictionary<string, WorkspaceResourceStatus>(StringComparer.Ordinal);
        var warnings = new List<string>(parsed.Warnings);

        foreach (var resource in parsed.Resources)
        {
            ct.ThrowIfCancellationRequested();
            if (resource.Kind == WorkspaceResourceKind.Unknown)
            {
                statuses[resource.Id] = new(resource.Id, WorkspaceResourceState.Unsupported,
                    null, null, "unknown kind");
                continue;
            }

            if (string.IsNullOrWhiteSpace(resource.Path))
            {
                statuses[resource.Id] = new(resource.Id, WorkspaceResourceState.Unresolved,
                    null, null, "path missing");
                warnings.Add($"ResourcePathMissing:{resource.Id}");
                continue;
            }

            var resolved = resource.PathKind == "absolute"
                ? resource.Path
                : Path.GetFullPath(Path.Combine(workspaceDir, resource.Path));

            if (!File.Exists(resolved))
            {
                statuses[resource.Id] = new(resource.Id, WorkspaceResourceState.Missing,
                    resolved, null, "file not found");
                continue;
            }

            if (resource.Fingerprint is null)
            {
                statuses[resource.Id] = new(resource.Id, WorkspaceResourceState.Unresolved,
                    resolved, null, "fingerprint missing");
                continue;
            }

            string? actual = null;
            try { actual = await hasher.ComputeAsync(resolved, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                statuses[resource.Id] = new(resource.Id, WorkspaceResourceState.Missing,
                    resolved, null, ex.Message);
                continue;
            }

            if (actual is null)
            {
                statuses[resource.Id] = new(resource.Id, WorkspaceResourceState.Missing,
                    resolved, null, "unreadable");
                continue;
            }

            statuses[resource.Id] = string.Equals(actual, resource.Fingerprint, StringComparison.Ordinal)
                ? new(resource.Id, WorkspaceResourceState.Ok, resolved, actual, null)
                : new(resource.Id, WorkspaceResourceState.Changed, resolved, actual, "content changed");
        }

        var bindingStatuses = new List<WorkspaceBindingStatus>(parsed.Bindings.Count);
        foreach (var binding in parsed.Bindings)
        {
            ct.ThrowIfCancellationRequested();
            // 实时源没有可重放输入；未知域保留原文但无法匹配到运行时源（spec §3.2/§4.3）。
            if (binding.Domain is WorkspaceSourceDomain.TraceLive or WorkspaceSourceDomain.Unknown)
            {
                bindingStatuses.Add(new(binding, WorkspaceLocatorOutcome.Unresolved, null, []));
                warnings.Add(ForcedUnresolvedWarning(binding));
                continue;
            }

            var candidates = candidatesByBindingKey.TryGetValue(binding.Key, out var list)
                ? list : [];
            var located = WorkspaceSourceLocator.Locate(binding, candidates);
            bindingStatuses.Add(new(binding, located.Outcome, located.RuntimeSourceId, located.CandidateIds));
        }

        var affected = parsed.Bindings
            .GroupBy(b => b.ViewInstance, StringComparer.Ordinal)
            .Select(g => new WorkspaceAffectedView(
                g.Key,
                g.Where(b => b.ResourceId is not null).Select(b => b.ResourceId!).Distinct(StringComparer.Ordinal).ToList(),
                g.Select(b => b.Key).ToList()))
            .ToList();

        return new WorkspaceRestorePlan(statuses.Values.ToList(), bindingStatuses, affected, warnings);
    }

    /// <summary>同步重载：调用方已拿到实际指纹（测试/内存场景），不做文件 I/O。</summary>
    public static WorkspaceRestorePlan Plan(
        WorkspaceResourceParseResult parsed, string workspaceDir,
        IReadOnlyDictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>> candidatesByBindingKey)
    {
        ArgumentNullException.ThrowIfNull(parsed);
        ArgumentNullException.ThrowIfNull(candidatesByBindingKey);

        var statuses = parsed.Resources.Select(r => r.Kind == WorkspaceResourceKind.Unknown
            ? new WorkspaceResourceStatus(r.Id, WorkspaceResourceState.Unsupported, null, null, "unknown kind")
            : new WorkspaceResourceStatus(r.Id, r.Fingerprint is null
                ? WorkspaceResourceState.Unresolved
                : WorkspaceResourceState.Ok,
                null, null, null)).ToList();

        var bindings = parsed.Bindings.Select(b =>
        {
            var candidates = candidatesByBindingKey.TryGetValue(b.Key, out var list) ? list : [];
            var located = b.Domain is WorkspaceSourceDomain.TraceLive or WorkspaceSourceDomain.Unknown
                ? new WorkspaceLocatorResult(WorkspaceLocatorOutcome.Unresolved, null, [])
                : WorkspaceSourceLocator.Locate(b, candidates);
            return new WorkspaceBindingStatus(b, located.Outcome, located.RuntimeSourceId, located.CandidateIds);
        }).ToList();

        return new WorkspaceRestorePlan(statuses, bindings, [], parsed.Warnings.ToList());
    }

    /// <summary>强制 unresolved 的域对应的 warning；未知域不参与自动匹配。</summary>
    private static string ForcedUnresolvedWarning(WorkspaceSessionBinding binding) =>
        binding.Domain == WorkspaceSourceDomain.TraceLive
            ? $"LiveSourceHasNoReplayInput:{binding.PersistedSourceId}"
            : $"UnknownSourceDomain:{binding.PersistedSourceId}";
}
