using PeakCan.HIL.Core.HIL;

namespace PeakCan.Host.Core.HIL.Regression;

// 用例和步骤的重复定位都必须保留。按轮建立索引，避免为每一条跟踪记录重新扫描快照。
internal sealed class HilRegressionRoundIndex(HilRegressionSnapshot run)
{
    private readonly ILookup<string, HilRegressionCase> _cases = run.Cases.ToLookup(c => c.Id);
    private readonly ILookup<HilRegressionKey, HilRegressionStep> _steps = run.Cases
        .SelectMany(c => c.Steps.Select(s => (c.Id, Step: s))).ToLookup(x => new HilRegressionKey(x.Id, x.Step.Position), x => x.Step);

    internal HilStabilitySample Get(string id, HilStepPosition? step)
    {
        var cases = _cases[id];
        if (!cases.Any()) return new(HilRoundState.MissingCase);
        if (cases.Skip(1).Any()) return new(HilRoundState.Ambiguous);
        return step is null ? HilStabilitySample.ForCase(cases.First(), false, false) :
            HilStabilitySample.ForStep(_steps[new(id, step)].Take(2).ToArray());
    }
}

internal static class HilCiTarget
{
    // 报文复盘和补充验证使用相同的关联规则。只核对用户选择的目标，不依赖本机历史。
    internal static void Verify(HilRegressionBatch batch, HilCiDiagnosis report, HilRegressionRoundIndex[]? indexes, CancellationToken ct)
    {
        var target = report.Periods[^1];
        if (batch.Scope != report.Scope || batch.Version != target.Version || batch.Fingerprint != report.TargetFingerprint ||
            batch.Runs[^1].CompletedUtc != target.CompletedUtc || !batch.Runs.Select(r => r.Id).SequenceEqual(target.RunIds) ||
            report.Periods.Length > 1 && batch.Runs[0].CompletedUtc < report.Periods[^2].CompletedUtc)
            throw new InvalidDataException("请选择生成本报告的目标快照，套件、版本、输入或运行顺序不一致。");
        var active = report.Findings.Where(f => f.Hits.Length > 0).ToArray();
        var expected = new Dictionary<HilCiFinding, string?>();
        for (var i = 0; i < batch.Runs.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var index = indexes?[i] ?? new HilRegressionRoundIndex(batch.Runs[i]);
            foreach (var item in active)
            {
                var hit = item.Hits.FirstOrDefault(h => h.Round == i + 1);
                var sample = index.Get(item.CaseId, item.Step);
                if (!sample.Executed) throw Mismatch();
                if (sample.Step is not { } step)
                {
                    if ((sample.State == HilRoundState.Failed) != (hit is not null)) throw Mismatch();
                    continue;
                }
                if (step.IsRedacted) throw Mismatch();
                if (!expected.TryAdd(item, step.Expected) && expected[item] != step.Expected) throw Mismatch();
                bool triggered;
                if (item.Current!.Timing)
                {
                    if (step.Status != StepStatus.Passed || report.InputsChanged) throw Mismatch();
                    triggered = HilRegressionResult.ExceedsThreshold(item.Current.BaselineP50Ms!.Value,
                        step.ElapsedMs, report.Policy.MinMs, report.Policy.MinPercent);
                }
                else triggered = step.Status == StepStatus.Failed;
                if (triggered != (hit is not null) || hit is not null && hit.ElapsedMs != step.ElapsedMs) throw Mismatch();
            }
        }
        static InvalidDataException Mismatch() => new("目标快照的用例、步骤、状态或命中耗时与诊断不一致。");
    }
}
