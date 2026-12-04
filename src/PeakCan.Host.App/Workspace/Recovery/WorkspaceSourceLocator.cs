namespace PeakCan.Host.App.Workspace.Recovery;

public sealed record WorkspaceLocatorCandidate(
    string RuntimeSourceId, string? BundleSourceId, string? Fingerprint, int Index);

public enum WorkspaceLocatorOutcome { Matched, Choice, Unresolved }

public sealed record WorkspaceLocatorResult(
    WorkspaceLocatorOutcome Outcome, string? RuntimeSourceId, IReadOnlyList<string> CandidateIds);

public static class WorkspaceSourceLocator
{
    public static WorkspaceLocatorResult Locate(
        WorkspaceSessionBinding binding, IReadOnlyList<WorkspaceLocatorCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(candidates);

        if (!string.IsNullOrEmpty(binding.BundleSourceId))
        {
            var byId = candidates
                .Where(c => string.Equals(c.BundleSourceId, binding.BundleSourceId, StringComparison.Ordinal))
                .ToList();
            if (byId.Count > 0)
            {
                var compatible = byId
                    .Where(c => string.IsNullOrEmpty(binding.SourceFingerprint)
                                || string.Equals(c.Fingerprint, binding.SourceFingerprint, StringComparison.Ordinal))
                    .ToList();
                if (compatible.Count == 1)
                    return Matched(compatible[0]);
                // ID 命中但指纹冲突/多候选：一律用户选择，禁止 fallback 到指纹匹配的其它源。
                return Choice((compatible.Count > 1 ? compatible : byId).Select(c => c.RuntimeSourceId).ToList());
            }
        }

        if (!string.IsNullOrEmpty(binding.SourceFingerprint))
        {
            var byFp = candidates
                .Where(c => string.Equals(c.Fingerprint, binding.SourceFingerprint, StringComparison.Ordinal))
                .ToList();
            if (byFp.Count == 1) return Matched(byFp[0]);
            if (byFp.Count > 1) return Choice(byFp.Select(c => c.RuntimeSourceId).ToList());
        }

        if (binding.SourceIndexHint is { } hint && !string.IsNullOrEmpty(binding.SourceFingerprint))
        {
            var atIndex = candidates.FirstOrDefault(c => c.Index == hint
                && string.Equals(c.Fingerprint, binding.SourceFingerprint, StringComparison.Ordinal));
            if (atIndex is not null) return Matched(atIndex);
        }

        return new WorkspaceLocatorResult(WorkspaceLocatorOutcome.Unresolved, null, []);
    }

    private static WorkspaceLocatorResult Matched(WorkspaceLocatorCandidate candidate)
        => new(WorkspaceLocatorOutcome.Matched, candidate.RuntimeSourceId, [candidate.RuntimeSourceId]);

    private static WorkspaceLocatorResult Choice(IReadOnlyList<string> ids)
        => new(WorkspaceLocatorOutcome.Choice, null, ids);
}
