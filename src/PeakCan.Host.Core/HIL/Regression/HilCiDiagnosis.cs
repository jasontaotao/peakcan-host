using PeakCan.HIL.Core.HIL;

namespace PeakCan.Host.Core.HIL.Regression;

internal enum HilCiSignal { Intermittent, Failure, Sustained, Slower, Spike, Review, Clear }
internal enum HilCiTrend { New, Returned, Changed, Ongoing, Observed, Unverified, Recovered }
internal readonly record struct HilRegressionKey(string CaseId, HilStepPosition? Step);
internal sealed record HilCiHit(int Round, int? ElapsedMs, int? DeltaMs);
internal sealed record HilCiSample(HilCiSignal Signal, HilRegressionKind Kind, int? Executed, int? Failed,
    int? BaselineP50Ms, int? P50Ms, int? SlowerRuns, bool Worsened = false, HilStabilityIssue? Issue = null)
{
    internal bool Active => Signal is not (HilCiSignal.Clear or HilCiSignal.Review);
    internal bool Timing => Signal is HilCiSignal.Slower or HilCiSignal.Sustained or HilCiSignal.Spike;
}

internal sealed record HilCiFinding(string CaseId, HilStepPosition? Step, HilCiTrend Trend,
    HilCiSample? Previous, HilCiSample? Current, HilCiHit[] Hits);

internal sealed record HilCiPeriod(string Version, DateTime CompletedUtc, Guid[] RunIds, HilRegressionSummary Summary,
    int Intermittent, int Worsened, int Spikes)
{
    public int Rounds => RunIds.Length;
}

// 逐批复用准入结果，只保留定位、计数和耗时。禁止把含期望值或实测值的原始行写进报告。
internal sealed record HilCiScan(HilCiPeriod Period, Dictionary<HilRegressionKey, HilCiSample> Samples)
{
    internal static HilCiScan Single(HilRegressionResult diff)
    {
        var samples = new Dictionary<HilRegressionKey, HilCiSample>();
        foreach (var row in diff.Rows)
        {
            var signal = row.Kind switch
            {
                HilRegressionKind.Changed or HilRegressionKind.Unmatched => HilCiSignal.Review,
                HilRegressionKind.NewFailure or HilRegressionKind.StillFailing => HilCiSignal.Failure,
                HilRegressionKind.Slower => diff.ChangedInputs ? HilCiSignal.Review : HilCiSignal.Slower,
                _ => HilCiSignal.Clear
            };
            var review = signal == HilCiSignal.Review;
            samples.Add(new(row.CaseId, row.Position), new(signal, row.Kind,
                review ? null : 1, review ? null : signal == HilCiSignal.Failure ? 1 : 0,
                row.BaselineStep is { Status: StepStatus.Passed } a ? a.ElapsedMs : null,
                row.TargetStep is { Status: StepStatus.Passed } b ? b.ElapsedMs : null,
                signal == HilCiSignal.Slower ? 1 : null));
        }
        return new(new(diff.Target.Version, diff.Target.CompletedUtc, [diff.Target.Id], diff.Counts, 0, 0, 0), samples);
    }

    internal static HilCiScan Batch(HilStabilityResult diff)
    {
        var samples = new Dictionary<HilRegressionKey, HilCiSample>();
        foreach (var row in diff.Rows)
        {
            var signal = row switch
            {
                { Issue: not null } => HilCiSignal.Review,
                { Target.Intermittent: true } => HilCiSignal.Intermittent,
                { Target.Failed: > 0 } => HilCiSignal.Failure,
                { SlowerRuns: > 0 } when diff.ChangedInputs => HilCiSignal.Review,
                { Kind: HilRegressionKind.Slower } => HilCiSignal.Sustained,
                { SlowerRuns: > 0 } => HilCiSignal.Spike,
                _ => HilCiSignal.Clear
            };
            samples.Add(new(row.CaseId, row.Step), new(signal, row.Kind, row.Target.Executed, row.Target.Failed,
                row.Baseline?.Timing?.P50Ms, row.Target.Timing?.P50Ms, row.SlowerRuns, row.Worsened, row.Issue));
        }
        var runs = diff.Target.Runs;
        return new(new(diff.Target.Version, runs[^1].CompletedUtc, runs.Select(r => r.Id).ToArray(), diff.Counts,
            diff.Intermittent, diff.Worsened, samples.Values.Count(s => s.Signal == HilCiSignal.Spike)), samples);
    }
}

internal sealed record HilCiDiagnosis(string Scope, string BaselineVersion, Guid[] BaselineRunIds,
    string BaselineFingerprint, string TargetFingerprint, HilRegressionPolicy Policy, HilStabilityPolicy? Stability,
    bool Passed, string[] BlockedBy, HilCiPeriod[] Periods, HilCiFinding[] Findings)
{
    public int Schema => 1;
    public bool InputsChanged => TargetFingerprint != BaselineFingerprint;
    public Dictionary<HilCiTrend, int> Trends => Findings.CountBy(f => f.Trend).ToDictionary();

    internal static HilCiDiagnosis Create(HilRegressionBatch baseline, HilRegressionBatch target,
        HilRegressionPolicy policy, HilStabilityPolicy? stability, HilRegressionDecision decision,
        HilCiScan current, IEnumerable<HilRegressionBatch> history)
    {
        var ids = baseline.Runs.Select(r => r.Id).ToHashSet();
        var last = baseline.Runs[^1].CompletedUtc;
        void CheckOrder(HilRegressionBatch batch)
        {
            if (batch.Scope != target.Scope || batch.Fingerprint != target.Fingerprint ||
                (batch.Runs.Length == 1) != (target.Runs.Length == 1))
                throw new InvalidDataException("历史快照须与目标的套件、模式、输入指纹和单轮或多轮类型一致。");
            if (batch.Runs[0].CompletedUtc < last || batch.Runs.Any(run => !ids.Add(run.Id)))
                throw new InvalidDataException("请按时间先后提供基线、历史和目标快照，运行不能重复或交叉。");
            last = batch.Runs[^1].CompletedUtc;
        }

        // 全部使用本次基线与阈值。历史逐份释放，保留上一批和本次关注项的既往命中情况。
        var periods = new List<HilCiPeriod>();
        var seen = new HashSet<HilRegressionKey>();
        HilCiScan? previous = null;
        foreach (var batch in history)
        {
            CheckOrder(batch);
            previous = batch.Runs.Length == 1
                ? HilCiScan.Single(HilRegressionResult.Compare(baseline.Runs[0], batch.Runs[0],
                    policy.MinMs, policy.MinPercent, default))
                : HilCiScan.Batch(HilStabilityResult.Analyze(baseline, batch, policy));
            periods.Add(previous.Period);
            foreach (var (key, sample) in previous.Samples)
                if (sample.Active && current.Samples.GetValueOrDefault(key)?.Signal == sample.Signal)
                    seen.Add(key);
        }
        CheckOrder(target);
        periods.Add(current.Period);

        var hits = CollectHits(target, current, policy);
        var findings = new List<HilCiFinding>();
        foreach (var key in current.Samples.Keys.Union(previous?.Samples.Keys.AsEnumerable() ?? []))
        {
            var now = current.Samples.GetValueOrDefault(key);
            var prior = previous?.Samples.GetValueOrDefault(key);
            if ((now?.Signal is null or HilCiSignal.Clear) && prior?.Active != true) continue;
            var trend = Classify(prior, now, previous is not null, seen.Contains(key));
            findings.Add(new(key.CaseId, key.Step, trend, prior, now, hits.GetValueOrDefault(key)?.ToArray() ?? []));
        }
        return new(target.Scope, baseline.Version, baseline.Runs.Select(r => r.Id).ToArray(), baseline.Fingerprint,
            target.Fingerprint, policy, stability, decision.Passed, decision.BlockedBy, periods.ToArray(),
            findings.OrderBy(f => f.Current?.Signal ?? HilCiSignal.Review).ThenBy(f => f.Trend)
                .ThenBy(f => f.CaseId, StringComparer.Ordinal).ThenBy(f => f.Step?.Index).ToArray());
    }

    private static HilCiTrend Classify(HilCiSample? prior, HilCiSample? now, bool hasPrevious, bool seen)
    {
        if (now is null || now.Signal == HilCiSignal.Review) return HilCiTrend.Unverified;
        if (!hasPrevious) return HilCiTrend.Observed;
        if (prior is null || prior.Signal == HilCiSignal.Review) return HilCiTrend.Unverified;
        if (!now.Active) return HilCiTrend.Recovered;
        if (!prior.Active) return seen ? HilCiTrend.Returned : HilCiTrend.New;
        return prior.Signal == now.Signal ? HilCiTrend.Ongoing : HilCiTrend.Changed;
    }

    // 按轮扫描一次。用例级失败没有可核对的步骤耗时，不能用整轮耗时代替。
    private static Dictionary<HilRegressionKey, List<HilCiHit>> CollectHits(HilRegressionBatch target, HilCiScan current,
        HilRegressionPolicy policy)
    {
        var hits = new Dictionary<HilRegressionKey, List<HilCiHit>>();
        void Add(HilRegressionKey key, HilCiHit hit)
        {
            if (!hits.TryGetValue(key, out var list)) hits.Add(key, list = []);
            list.Add(hit);
        }
        for (var i = 0; i < target.Runs.Length; i++)
        foreach (var test in target.Runs[i].Cases)
        {
            var caseKey = new HilRegressionKey(test.Id, null);
            if (!test.Passed && current.Samples.GetValueOrDefault(caseKey)?.Active == true &&
                !test.Steps.Any(s => s.Status == StepStatus.Failed))
                Add(caseKey, new(i + 1, null, null));
            foreach (var step in test.Steps)
            {
                var key = new HilRegressionKey(test.Id, step.Position);
                if (!current.Samples.TryGetValue(key, out var sample) || !sample.Active) continue;
                if (step.Status == StepStatus.Failed)
                    Add(key, new(i + 1, step.ElapsedMs, null));
                else if (sample.Timing && sample.BaselineP50Ms is { } before &&
                    HilRegressionResult.ExceedsThreshold(before, step.ElapsedMs, policy.MinMs, policy.MinPercent))
                    Add(key, new(i + 1, step.ElapsedMs, step.ElapsedMs - before));
            }
        }
        return hits;
    }
}
