using PeakCan.HIL.Core.HIL;

namespace PeakCan.Host.Core.HIL.Regression;

internal sealed record HilTiming(double MeanMs, int P50Ms, int P95Ms, int MinMs, int MaxMs)
{
    public int RangeMs => MaxMs - MinMs;

    internal static HilTiming? From(int[] times)
    {
        if (times.Length == 0) return null;
        Array.Sort(times);
        // 最近秩百分位。少于 20 条样本时 P95 等于最大值，仅供观察尖峰。
        return new(Math.Round(times.Average(), 3), times[(times.Length - 1) / 2],
            times[(times.Length * 95 - 1) / 100], times[0], times[^1]);
    }
}

internal sealed record HilStabilityStats(int Runs, int Passed, int Failed, HilTiming? Timing)
{
    public int Executed => Passed + Failed;
    public int Missing => Runs - Executed;
    public decimal? FailureRatePercent => Executed == 0 ? null : Math.Round(100m * Failed / Executed, 3);
    public bool Intermittent => Failed > 0 && Passed > 0;

    internal static HilStabilityStats ForRuns(HilRegressionSnapshot[] runs)
    {
        var passed = runs.Where(r => r.Cases.All(c => c.Passed)).Select(r => r.ElapsedMs).ToArray();
        return new(runs.Length, passed.Length, runs.Length - passed.Length, HilTiming.From(passed));
    }
}

internal enum HilStabilityIssue { MissingOrSkipped, Ambiguous, Hidden, ChangedExpectation, ZeroBaseline }

internal sealed record HilStabilityRow(string CaseId, HilStepPosition? Step, HilRegressionKind Kind,
    HilStabilityStats? Baseline, HilStabilityStats Target, int? SlowerRuns, HilStabilityIssue? Issue)
{
    public bool Worsened => Kind == HilRegressionKind.StillFailing && Baseline is { } before &&
        Target.Failed * before.Executed > before.Failed * Target.Executed;
}

internal sealed record HilStabilityResult(HilRegressionBatch? Baseline, HilRegressionBatch Target,
    HilStabilityRow[] Rows, HilRegressionPolicy Policy)
{
    internal HilRegressionSummary Counts { get; } = HilRegressionSummary.From(Rows.Select(r => r.Kind));
    internal int Intermittent => Rows.Count(r => r.Target.Intermittent);
    internal int Worsened => Rows.Count(r => r.Worsened);
    internal bool ChangedInputs => Baseline is not null && Baseline.Fingerprint != Target.Fingerprint;

    // 每轮只按用例 ID 和完整步骤位置匹配。重复、缺失、跳过或期望变化都不能推断为修复。
    internal static HilStabilityResult Analyze(HilRegressionBatch? baseline, HilRegressionBatch target,
        HilRegressionPolicy policy, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        target.Validate();
        if (target.Runs.Length < 2) throw new InvalidDataException("稳定性分析需要至少两轮目标运行。");
        if (baseline is not null)
        {
            baseline.Validate();
            if (baseline.Scope != target.Scope)
                throw new InvalidDataException("基线与本批次的套件或模式不同。");
            if (baseline.Runs[^1].CompletedUtc > target.Runs[0].CompletedUtc ||
                baseline.Runs.Select(r => r.Id).Intersect(target.Runs.Select(r => r.Id)).Any())
                throw new InvalidDataException("基线必须早于目标批次，且不能包含相同运行。");
        }
        var split = baseline?.Runs.Length ?? 0;
        var runs = (baseline?.Runs ?? []).Concat(target.Runs).Select(r => r.Cases.ToLookup(c => c.Id)).ToArray();
        var rows = new List<HilStabilityRow>();
        foreach (var id in runs.SelectMany(run => run.Select(g => g.Key)).Distinct())
        {
            ct.ThrowIfCancellationRequested();
            var ambiguous = string.IsNullOrWhiteSpace(id) || id == HilReportText.Hidden ||
                runs.Any(run => run[id].Skip(1).Any());
            var cases = runs.Select(run => run[id].FirstOrDefault()).ToArray();
            if (ambiguous || cases.Any(c => c is null))
            {
                rows.Add(Evaluate(id, null, cases.Select(c => HilStabilitySample.ForCase(c, ambiguous, true)).ToArray(),
                    split, policy, ambiguous ? HilStabilityIssue.Ambiguous : HilStabilityIssue.MissingOrSkipped));
                continue;
            }

            var indexes = cases.Select(c => c!.Steps.ToLookup(s => s.Position)).ToArray();
            if (cases.All(c => c!.Steps.Length == 0) ||
                cases.Any(c => !c!.Passed && !c.Steps.Any(s => s.Status == StepStatus.Failed)))
            {
                // 用例级错误与步骤错误分别统计。没有执行过的空用例不算通过样本。
                rows.Add(Evaluate(id, null, cases.Select(c => HilStabilitySample.ForCase(c, false, false)).ToArray(),
                    split, policy, null));
            }

            foreach (var key in indexes.SelectMany(x => x.Select(g => g.Key)).Distinct())
            {
                ct.ThrowIfCancellationRequested();
                var steps = indexes.Select(x => x[key].Take(2).ToArray()).ToArray();
                var samples = steps.Select(HilStabilitySample.ForStep).ToArray();
                var present = samples.Select(s => s.Step).OfType<HilRegressionStep>().ToArray();
                HilStabilityIssue? issue = steps.Any(x => x.Length > 1) ? HilStabilityIssue.Ambiguous :
                    present.Any(s => s.IsRedacted) ? HilStabilityIssue.Hidden :
                    present.Select(s => s.Expected).Distinct().Skip(1).Any() ? HilStabilityIssue.ChangedExpectation : null;
                rows.Add(Evaluate(id, key, samples, split, policy, issue));
            }
        }
        return new(baseline, target, rows.OrderBy(r => r.Kind).ToArray(), policy);
    }

    // 只展开所选行，避免为每个缺失步骤常驻分配多达 100 轮明细。
    internal HilStabilityRound[] Inspect(HilStabilityRow row)
    {
        var missingCase = row.Step is null && Target.Runs.Concat(Baseline?.Runs ?? [])
            .Any(r => !r.Cases.Any(c => c.Id == row.CaseId));
        HilStabilityRound Point(HilRegressionSnapshot run, int index, bool baseline)
        {
            var test = run.Cases.FirstOrDefault(c => c.Id == row.CaseId);
            var sample = row.Step is { } position
                ? HilStabilitySample.ForStep(test!.Steps.Where(s => s.Position == position).Take(2).ToArray())
                : HilStabilitySample.ForCase(test, row.Issue == HilStabilityIssue.Ambiguous,
                    missingCase);
            var slow = !baseline && row.SlowerRuns.HasValue && row.Baseline?.Timing is { } timing &&
                sample.Step is { Status: StepStatus.Passed } step &&
                HilRegressionResult.ExceedsThreshold(timing.P50Ms, step.ElapsedMs, Policy.MinMs, Policy.MinPercent);
            return new(run, index + 1, baseline, sample, slow);
        }

        return Target.Runs.Select((run, i) => Point(run, i, false))
            .Concat((Baseline?.Runs ?? []).Select((run, i) => Point(run, i, true))).ToArray();
    }

    private static HilStabilityStats Summarize(HilStabilitySample[] values)
    {
        var passed = values.Where(v => v.State == HilRoundState.Passed).ToArray();
        var times = passed.Where(v => v.Step is not null).Select(v => v.Step!.ElapsedMs).ToArray();
        return new(values.Length, passed.Length, values.Count(v => v.State == HilRoundState.Failed), HilTiming.From(times));
    }

    private static HilStabilityRow Evaluate(string id, HilStepPosition? step, HilStabilitySample[] values, int split,
        HilRegressionPolicy policy, HilStabilityIssue? issue)
    {
        var before = split == 0 ? null : Summarize(values[..split]);
        var current = values[split..];
        var after = Summarize(current);
        if (values.Any(v => !v.Executed)) issue ??= HilStabilityIssue.MissingOrSkipped;
        if (issue is not null)
            return new(id, step, issue == HilStabilityIssue.ChangedExpectation ? HilRegressionKind.Changed :
                HilRegressionKind.Unmatched, before, after, null, issue);

        if (after.Failed > 0 || before is { Failed: > 0 })
        {
            var kind = after.Failed == 0 ? HilRegressionKind.Fixed :
                before is { Failed: 0 } ? HilRegressionKind.NewFailure : HilRegressionKind.StillFailing;
            return new(id, step, kind, before, after, null, null);
        }

        if (before?.Timing is not { } reference)
            return new(id, step, HilRegressionKind.Unchanged, before, after, null, null);

        // 只有两侧每轮都通过且严格过半的目标样本越过双阈值才报告持续退化。
        var slower = current.Count(v => v.Step?.ElapsedMs is { } elapsed &&
            HilRegressionResult.ExceedsThreshold(reference.P50Ms, elapsed, policy.MinMs, policy.MinPercent));
        var sustained = slower * 2 > after.Runs;
        if (sustained && reference.P50Ms == 0 && policy.MinPercent > 0)
            return new(id, step, HilRegressionKind.Unmatched, before, after, null, HilStabilityIssue.ZeroBaseline);
        return new(id, step, sustained ? HilRegressionKind.Slower : HilRegressionKind.Unchanged,
            before, after, slower, null);
    }
}

internal sealed record HilStabilityPolicy(int? MaxIntermittent = null, decimal? MaxFailureRate = null, int MaxWorsened = 0)
{
    internal HilRegressionDecision Evaluate(HilStabilityResult result, HilRegressionPolicy policy) =>
        Evaluate(policy.Evaluate(result.Counts, result.ChangedInputs, result.Rows.Length), result.Worsened,
            result.Intermittent, result.Rows.Select(r => (r.Target.Failed, r.Target.Executed)));

    internal HilRegressionDecision Evaluate(HilRegressionDecision decision, int worsened, int intermittent,
        IEnumerable<(int Failed, int Executed)> rows)
    {
        var blocked = decision.BlockedBy.ToList();
        if (worsened > MaxWorsened) blocked.Add("worsened");
        if (intermittent > MaxIntermittent) blocked.Add("intermittent");
        if (MaxFailureRate is { } max && rows.Any(row => row.Failed * 100m > max * row.Executed))
            blocked.Add("failureRate");
        return new(decision.Summary, blocked.ToArray());
    }
}
