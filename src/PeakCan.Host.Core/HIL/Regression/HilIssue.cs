using PeakCan.HIL.Core.HIL;

namespace PeakCan.Host.Core.HIL.Regression;

internal enum HilIssueState { Open, InProgress, Pending, Verified }

internal sealed record HilIssueTiming(int BaselineMs, int MinMs, int MinPercent)
{
    internal bool Exceeded(int elapsedMs) =>
        HilRegressionResult.ExceedsThreshold(BaselineMs, elapsedMs, MinMs, MinPercent);
}

// 故障和耗时分别跟踪。版本变化不会切断跟踪，切换套件、输入或耗时判据则不能沿用结论。
internal sealed record HilIssueKey(string Scope, string Fingerprint, string CaseId, HilStepPosition? Step,
    HilIssueTiming? Timing)
{
    internal static HilIssueKey? For(HilCiDiagnosis report, HilCiFinding finding)
    {
        var sample = finding.Current is { Active: true } ? finding.Current : finding.Previous;
        if (sample is not { Active: true }) return null;
        HilIssueTiming? timing = null;
        if (sample.Timing)
        {
            if (finding.Step is null || report.InputsChanged || sample.BaselineP50Ms is not { } baseline) return null;
            timing = new(baseline, report.Policy.MinMs, report.Policy.MinPercent);
        }
        return new(report.Scope, report.TargetFingerprint, finding.CaseId, finding.Step, timing);
    }
}

internal sealed record HilIssueCheck(string Version, DateTime CompletedUtc, Guid[] RunIds, int[] Hits, bool FromSnapshot);

internal sealed record HilIssue(HilIssueKey Key, HilIssueState State, bool Known, bool Archived,
    string Note, HilIssueCheck[] History)
{
    internal const int MaxNote = 1000;
    internal HilIssueCheck Latest => History[^1];

    internal static HilIssue Track(HilCiDiagnosis report, HilCiFinding finding)
    {
        if (finding.Current is not { Active: true, Issue: null } || finding.Hits.Length == 0 ||
            !report.Findings.Contains(finding) || HilIssueKey.For(report, finding) is not { } key)
            throw new InvalidDataException("只能跟踪本批有明确命中轮次的异常。");
        var issue = new HilIssue(key, HilIssueState.Open, false, false, "", [FromReport(report, finding)]);
        issue.Validate();
        return issue;
    }

    private static HilIssueCheck FromReport(HilCiDiagnosis report, HilCiFinding item)
    {
        var batch = report.Periods[^1];
        return new(batch.Version, batch.CompletedUtc, batch.RunIds, item.Hits.Select(h => h.Round).ToArray(), false);
    }

    internal HilIssue Verify(HilCiDiagnosis report)
    {
        CheckScope(report.Scope, report.TargetFingerprint);
        var item = report.Findings.SingleOrDefault(f => f.CaseId == Key.CaseId && f.Step == Key.Step);
        // 常规通过项可能没有写入精简报告。只有明示恢复且所有轮次均执行过，才能验证通过。
        if (item?.Current is not { Issue: null } current || current.Signal == HilCiSignal.Review ||
            current.Executed != report.Periods[^1].Rounds)
            throw new InvalidDataException("报告缺少可比较的完整结果，请选择后续目标快照。");
        if (HilIssueKey.For(report, item) != Key || Key.Timing is { } rule && current.BaselineP50Ms != rule.BaselineMs)
            throw new InvalidDataException("异常类型、基线耗时或阈值已变化，请改用目标快照复核。");
        if (current.Active)
        {
            if (item.Hits.Length == 0 || item.Hits.Length != (current.Timing ? current.SlowerRuns : current.Failed))
                throw new InvalidDataException("本次命中记录不完整。");
        }
        else if (item.Trend != HilCiTrend.Recovered || current.Kind is not (HilRegressionKind.Unchanged or HilRegressionKind.Fixed)
            || current.Failed != 0 || current.SlowerRuns > 0 || item.Hits.Length != 0 ||
            Key.Timing is { } timing && (current.P50Ms is not { } ms || timing.Exceeded(ms) ||
                current.Executed > 1 && current.SlowerRuns is null))
            throw new InvalidDataException("未能确认本项恢复，请选择后续目标快照。");
        return Append(FromReport(report, item));
    }

    internal HilIssue Verify(HilRegressionBatch batch)
    {
        batch.Validate();
        CheckScope(batch.Scope, batch.Fingerprint);
        var hits = new List<int>();
        string? expected = null;
        foreach (var (index, run) in batch.Runs.Index())
        {
            var cases = run.Cases.Where(c => c.Id == Key.CaseId).Take(2).ToArray();
            if (cases.Length != 1) throw Mismatch(index);
            var test = cases[0];
            var sample = Key.Step is null ? HilStabilitySample.ForCase(test, false, false) :
                HilStabilitySample.ForStep(test.Steps.Where(s => s.Position == Key.Step).Take(2).ToArray());
            if (!sample.Executed) throw Mismatch(index);
            if (sample.Step is { } step)
            {
                if (step.IsRedacted || index > 0 && expected != step.Expected) throw Mismatch(index);
                expected = step.Expected;
                if (Key.Timing is { } timing)
                {
                    if (sample.State != HilRoundState.Passed) throw Mismatch(index);
                    if (timing.Exceeded(step.ElapsedMs)) hits.Add(index + 1);
                    continue;
                }
            }
            if (sample.State == HilRoundState.Failed) hits.Add(index + 1);
        }
        return Append(new(batch.Version, batch.Runs[^1].CompletedUtc, batch.Runs.Select(r => r.Id).ToArray(),
            hits.ToArray(), true), batch.Runs[0].CompletedUtc);

        static InvalidDataException Mismatch(int i) =>
            new($"第 {i + 1} 轮缺少唯一、已执行且可比较的用例或步骤，未记录验证结果。");
    }

    private void CheckScope(string scope, string fingerprint)
    {
        if (scope != Key.Scope || fingerprint != Key.Fingerprint)
            throw new InvalidDataException("套件、模式或目标输入指纹与跟踪记录不一致。");
    }

    private HilIssue Append(HilIssueCheck check, DateTime? firstRunUtc = null)
    {
        if (History.SelectMany(h => h.RunIds).Intersect(check.RunIds).Any())
            throw new InvalidDataException("该批次含已记录的运行，请选择新的验证结果。");
        if (firstRunUtc < Latest.CompletedUtc)
            throw new InvalidDataException("验证快照早于已有记录或与已有批次交叉。");
        if (check.CompletedUtc <= Latest.CompletedUtc)
            throw new InvalidDataException("验证结果必须晚于最近一次记录。");
        var state = check.Hits.Length == 0 ? HilIssueState.Verified : State switch
        {
            HilIssueState.Verified => HilIssueState.Open,
            HilIssueState.Pending => HilIssueState.InProgress,
            _ => State
        };
        return this with
        {
            State = state, Archived = Archived && !(State == HilIssueState.Verified && check.Hits.Length > 0),
            History = [.. History, check]
        };
    }

    internal void Validate()
    {
        static bool Digest(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);
        static bool Safe(string? value) => value != HilReportText.Hidden && value == HilReportText.Safe(value);
        if (!Digest(Key.Scope) || !Digest(Key.Fingerprint) || !Safe(Key.CaseId) || string.IsNullOrWhiteSpace(Key.CaseId) ||
            Key.Step is { } p && (!Enum.IsDefined(p.Kind) || p.Kind == TestCaseStepKind.SecurityAccess ||
                !Safe(p.Label) || !Safe(p.Path) || !Safe(p.Channel) || !Safe(p.Port)) ||
            Key.Timing is { } rule && (Key.Step is null || rule.BaselineMs < 0 || rule.MinMs < 0 || rule.MinPercent < 0) ||
            !Enum.IsDefined(State) || Note.Length > MaxNote || History.Length == 0)
            throw Invalid();
        var ids = new HashSet<Guid> { Guid.Empty };
        var last = DateTime.MinValue;
        foreach (var check in History)
        {
            if (check is null || check.CompletedUtc.Kind != DateTimeKind.Utc || check.CompletedUtc <= last ||
                check.Version.Length > 64 || check.Version != HilReportText.Safe(check.Version) ||
                check.RunIds.Length is < 1 or > HilRegressionBatch.MaxRuns || check.RunIds.Any(id => !ids.Add(id)) ||
                check.Hits.Length > check.RunIds.Length || check.Hits.Where((n, i) =>
                    n < 1 || n > check.RunIds.Length || i > 0 && n <= check.Hits[i - 1]).Any()) throw Invalid();
            last = check.CompletedUtc;
        }
        if (History[0].FromSnapshot || History[0].Hits.Length == 0 ||
            (State == HilIssueState.Verified) != (Latest.Hits.Length == 0)) throw Invalid();
        static InvalidDataException Invalid() => new("异常记录的定位、处理状态或验证历史无效。");
    }
}
