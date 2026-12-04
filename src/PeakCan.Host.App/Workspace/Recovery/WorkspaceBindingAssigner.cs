namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>恢复/绑定过程中由视图上报的一个运行时源；稳定身份匹配只使用 Domain、BundleSourceId 与 Fingerprint。</summary>
public sealed record WorkspaceLiveSource(
    WorkspaceSourceDomain Domain, string ViewInstance, string RuntimeSourceId,
    string? BundleSourceId, string? Fingerprint, int Index, string? DisplayName,
    string? SignalKey, string? Path);

/// <summary>
/// 分配结果。<see cref="RuntimeSourceIds"/> 的键是
/// <see cref="WorkspaceSessionBinding.Key"/>，值为对应 live 源的运行时 source id；
/// <see cref="Warnings"/> 不阻断调用方。
/// </summary>
public sealed record WorkspaceBindingAssignment(
    IReadOnlyList<WorkspaceSessionBinding> Bindings,
    IReadOnlyDictionary<string, string> RuntimeSourceIds,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 按 (Domain, BundleSourceId → SourceFingerprint) 复用已有稳定源身份；
/// 无法复用或 <c>preferExisting=false</c> 时为每个 live 源分配新 id。
/// DisplayName 不参与匹配；index 只是提示，不能单独决定匹配（spec §3.2/§4.1）。
/// </summary>
public static class WorkspaceBindingAssigner
{
    public static WorkspaceBindingAssignment Assign(
        IReadOnlyList<WorkspaceSessionBinding> existing,
        IReadOnlyList<WorkspaceLiveSource> live,
        Func<string> allocateId,
        bool preferExisting = true)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(live);
        ArgumentNullException.ThrowIfNull(allocateId);

        var warnings = new List<string>();
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        var assignedKeys = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<WorkspaceSessionBinding>(live.Count);

        foreach (var source in live)
        {
            WorkspaceSessionBinding? match = null;
            if (preferExisting)
            {
                match = existing.FirstOrDefault(b =>
                    b.Domain == source.Domain
                    && !claimed.Contains(b.Key)
                    && Matches(b, source));
            }

            var domainName = DomainName(source.Domain);
            var persistedId = match?.PersistedSourceId ?? allocateId();
            var key = $"binding:{domainName}:{persistedId}";

            // 同一份分配结果内 Key 必须唯一。重复时重分配一次并记录告警；
            // 若仍重复，说明 allocateId 无法提供稳定身份，必须让调用方看到具体 Key。
            if (!assignedKeys.Add(key))
            {
                persistedId = allocateId();
                key = $"binding:{domainName}:{persistedId}";
                warnings.Add("DuplicatePersistedSourceKey");
                if (!assignedKeys.Add(key))
                    throw new InvalidOperationException($"DuplicatePersistedSourceKey: {key}");
            }

            // 已知域下 match.Key 与 canonical key 相同；未知 raw 域保留旧 Key，
            // 避免同一旧 binding 被两个 live 源重复认领。
            claimed.Add(match is null ? key : match.Key);

            result.Add(new WorkspaceSessionBinding(
                match?.ResourceId,
                source.ViewInstance,
                source.Domain,
                domainName,
                persistedId,
                source.BundleSourceId ?? match?.BundleSourceId,
                source.Fingerprint ?? match?.SourceFingerprint,
                source.Index,
                source.SignalKey ?? match?.SignalKey,
                source.DisplayName ?? match?.DisplayName,
                match?.Role,
                match?.Raw ?? new()));
        }

        var runtime = new Dictionary<string, string>(live.Count, StringComparer.Ordinal);
        for (var i = 0; i < result.Count; i++)
        {
            if (!runtime.TryAdd(result[i].Key, live[i].RuntimeSourceId))
                throw new InvalidOperationException($"DuplicatePersistedSourceKey: {result[i].Key}");
        }

        return new WorkspaceBindingAssignment(result, runtime, warnings);
    }

    private static bool Matches(WorkspaceSessionBinding binding, WorkspaceLiveSource source)
    {
        if (!string.IsNullOrEmpty(binding.BundleSourceId)
            && string.Equals(binding.BundleSourceId, source.BundleSourceId, StringComparison.Ordinal))
            return true;

        return !string.IsNullOrEmpty(binding.SourceFingerprint)
               && string.Equals(binding.SourceFingerprint, source.Fingerprint, StringComparison.Ordinal);
    }

    private static string DomainName(WorkspaceSourceDomain domain) => domain.ToString();
}
