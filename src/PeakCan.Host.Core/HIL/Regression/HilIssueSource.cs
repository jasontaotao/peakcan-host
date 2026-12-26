namespace PeakCan.Host.Core.HIL.Regression;

internal enum HilIssueOutcome { Reopened, Persisting, Recovered, StillClear, New, Blocked }

internal sealed record HilIssueChange(HilIssue? Before, HilIssue? After, string? Reason = null)
{
    internal HilIssueOutcome Outcome => (Before, After) switch
    {
        (_, null) => HilIssueOutcome.Blocked,
        (null, _) => HilIssueOutcome.New,
        ({ State: HilIssueState.Verified }, { State: HilIssueState.Verified }) => HilIssueOutcome.StillClear,
        ({ State: HilIssueState.Verified }, _) => HilIssueOutcome.Reopened,
        (_, { State: HilIssueState.Verified }) => HilIssueOutcome.Recovered,
        _ => HilIssueOutcome.Persisting
    };
}

// 一次预览只读取一批数据。快照用于逐轮核对，诊断还可提供此前没有跟踪的异常。
internal sealed class HilIssueSource
{
    private readonly Dictionary<HilRegressionKey, HilCiFinding>? _findings;
    private readonly HilRegressionRoundIndex[]? _rounds;
    private HilIssueKey[] _localCandidates = [];
    internal HilCiDiagnosis? Report { get; }
    internal HilRegressionBatch? Snapshot { get; }
    internal string Version => Snapshot?.Version ?? Report!.Periods[^1].Version;
    internal DateTime CompletedUtc => Snapshot?.Runs[^1].CompletedUtc ?? Report!.Periods[^1].CompletedUtc;
    internal Guid[] RunIds { get; }

    internal HilIssueSource(HilCiDiagnosis report)
    {
        Report = report;
        RunIds = report.Periods[^1].RunIds;
        _findings = report.Findings.ToDictionary(f => new HilRegressionKey(f.CaseId, f.Step));
    }

    internal HilIssueSource(HilRegressionBatch snapshot, HilCiDiagnosis? report = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        snapshot.Validate();
        Snapshot = snapshot;
        RunIds = snapshot.Runs.Select(r => r.Id).ToArray();
        if (report is not null)
        {
            Report = report;
            _findings = report.Findings.ToDictionary(f => new HilRegressionKey(f.CaseId, f.Step));
        }
        _rounds = new HilRegressionRoundIndex[snapshot.Runs.Length];
        for (var i = 0; i < _rounds.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            _rounds[i] = new(snapshot.Runs[i]);
        }
        if (report is not null) HilCiTarget.Verify(snapshot, report, _rounds, ct);
    }

    internal static HilIssueSource FromStability(HilStabilityResult result, CancellationToken ct) =>
        FromAnalysis(result.Target, HilCiScan.Batch(result), result.Policy, ct);

    internal static HilIssueSource FromComparison(string scope, HilRegressionResult result, CancellationToken ct) =>
        FromAnalysis(new(scope, [result.Target]), HilCiScan.Single(result),
            new(result.MinimumMs, result.MinimumPercent), ct);

    private static HilIssueSource FromAnalysis(HilRegressionBatch batch, HilCiScan scan, HilRegressionPolicy policy,
        CancellationToken ct)
    {
        var source = new HilIssueSource(batch, ct: ct);
        var candidates = new List<HilIssueKey>();
        // 复用诊断中的分类。跳过、定位冲突、输入变更引起的耗时差异不会成为新异常。
        foreach (var (position, sample) in scan.Samples)
        {
            ct.ThrowIfCancellationRequested();
            if (!sample.Active || sample.Issue is not null) continue;
            HilIssueTiming? timing = null;
            if (sample.Timing)
            {
                if (position.Step is null || sample.BaselineP50Ms is not { } baseline) continue;
                timing = new(baseline, policy.MinMs, policy.MinPercent);
            }
            candidates.Add(new(batch.Scope, batch.Fingerprint, position.CaseId, position.Step, timing));
        }
        source._localCandidates = candidates.ToArray();
        return source;
    }

    internal HilCiFinding? Find(string id, HilStepPosition? step) => _findings?.GetValueOrDefault(new(id, step));

    internal HilStabilitySample Sample(int round, HilIssueKey key) => _rounds![round].Get(key.CaseId, key.Step);

    internal HilIssueChange[] Preview(IEnumerable<HilIssue> tracked, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var rows = new List<HilIssueChange>();
        var existing = new HashSet<HilIssueKey>();
        foreach (var issue in tracked)
        {
            ct.ThrowIfCancellationRequested();
            existing.Add(issue.Key);
            try { rows.Add(new(issue, issue.Verify(this))); }
            catch (InvalidDataException ex) { rows.Add(new(issue, null, ex.Message)); }
        }

        if (Report is not null)
        {
            foreach (var finding in Report.Findings)
            {
                ct.ThrowIfCancellationRequested();
                if (finding.Current is not { Active: true, Issue: null } || finding.Hits.Length == 0 ||
                    HilIssueKey.For(Report, finding) is not { } key || existing.Contains(key)) continue;
                rows.Add(new(null, HilIssue.Track(this, key)));
            }
        }
        foreach (var key in _localCandidates)
        {
            ct.ThrowIfCancellationRequested();
            if (!existing.Contains(key)) rows.Add(new(null, HilIssue.Track(this, key)));
        }
        return rows.ToArray();
    }
}
