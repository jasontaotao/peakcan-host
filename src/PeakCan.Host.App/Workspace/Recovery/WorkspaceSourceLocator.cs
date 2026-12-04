namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>恢复时可参与匹配的一个运行时源；<see cref="Index"/> 仅作提示，不能单独决定匹配。</summary>
public sealed record WorkspaceLocatorCandidate(
    string RuntimeSourceId, string? BundleSourceId, string? Fingerprint, int Index);

/// <summary>定位结果：唯一命中、需要用户选择、或无法解析。</summary>
public enum WorkspaceLocatorOutcome { Matched, Choice, Unresolved }

/// <summary>定位结果。<see cref="CandidateIds"/> 在 <see cref="WorkspaceLocatorOutcome.Choice"/> 时非空。</summary>
public sealed record WorkspaceLocatorResult(
    WorkspaceLocatorOutcome Outcome, string? RuntimeSourceId, IReadOnlyList<string> CandidateIds);

public static class WorkspaceSourceLocator
{
    /// <summary>
    /// 按 bundleSourceId → sourceFingerprint → sourceIndexHint 的顺序定位运行时源。
    /// index 仅是提示，不能单独决定匹配；bundleSourceId 命中但指纹冲突时不回退到其它源。
    /// </summary>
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

        // 对应 spec §4.2 step 3。该分支在结构上不可达：绑定指纹非空时，
        // step 2 已穷尽所有同指纹候选并在命中/歧义处返回；绑定指纹为空时，
        // index 单独不足以确认匹配。保留此分支以维持 spec 的可追溯性。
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
