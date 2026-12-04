using PeakCan.Host.App.Workspace.Layout;

namespace PeakCan.Host.App.Workspace.Recovery;

public sealed record WorkspaceLiveSource(
    WorkspaceSourceDomain Domain, string ViewInstance, string RuntimeSourceId,
    string? BundleSourceId, string? Fingerprint, int Index, string? DisplayName,
    string? SignalKey, string? Path);

public sealed record WorkspaceBindingAssignment(
    IReadOnlyList<WorkspaceSessionBinding> Bindings,
    IReadOnlyDictionary<string, string> RuntimeSourceIds,
    IReadOnlyList<string> Warnings);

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

            var persistedId = match?.PersistedSourceId ?? allocateId();
            claimed.Add($"binding:{DomainName(source.Domain)}:{persistedId}");

            result.Add(new WorkspaceSessionBinding(
                match?.ResourceId,
                source.ViewInstance,
                source.Domain,
                DomainName(source.Domain),
                persistedId,
                source.BundleSourceId ?? match?.BundleSourceId,
                source.Fingerprint ?? match?.SourceFingerprint,
                source.Index,
                source.SignalKey ?? match?.SignalKey,
                source.DisplayName ?? match?.DisplayName,
                match?.Role,
                match?.Raw ?? new()));
        }

        if (result.Select(b => b.Key).Distinct(StringComparer.Ordinal).Count() != result.Count)
            warnings.Add("DuplicatePersistedSourceKey");

        var runtime = result.Zip(live)
            .ToDictionary(p => p.First.Key, p => p.Second.RuntimeSourceId, StringComparer.Ordinal);
        return new WorkspaceBindingAssignment(result, runtime, warnings);
    }

    private static bool Matches(WorkspaceSessionBinding binding, WorkspaceLiveSource source)
    {
        if (!string.IsNullOrEmpty(binding.BundleSourceId)
            && string.Equals(binding.BundleSourceId, source.BundleSourceId, StringComparison.Ordinal))
            return true;

        if (!string.IsNullOrEmpty(binding.SourceFingerprint)
            && string.Equals(binding.SourceFingerprint, source.Fingerprint, StringComparison.Ordinal))
            return true;

        return binding.SourceIndexHint == source.Index
               && !string.IsNullOrEmpty(binding.SourceFingerprint)
               && string.Equals(binding.SourceFingerprint, source.Fingerprint, StringComparison.Ordinal);
    }

    private static string DomainName(WorkspaceSourceDomain domain) => domain.ToString();
}
