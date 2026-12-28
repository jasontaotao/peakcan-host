using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL.Regression;

namespace PeakCan.Host.App.Services.HilHistory;

// 导入后仅在内存中按所选轮次构造现有离线复盘页面，不查找本机历史、DBC 或原始日志。
internal sealed record HilCiDocument(HilCiEvidence Evidence) : HilImportedEvidence
{
    internal HilCiDiagnosis Report => Evidence.Diagnosis;

    private string Label(Guid id)
    {
        var baseline = Array.IndexOf(Report.BaselineRunIds, id);
        var round = Array.IndexOf(Report.Periods[^1].RunIds, id);
        return baseline >= 0 ? $"基线第 {baseline + 1} 轮" : $"CI 第 {round + 1} 轮";
    }

    internal bool Available(HilCiFinding item, int round) =>
        !item.Current!.Timing || Evidence.Find(item, round).Window is not null;

    internal string Describe(HilCiFinding item, int round)
    {
        var step = Evidence.Find(item, round);
        var frames = item.Current!.Timing && step.Window is null ? "本轮无可核验的接收窗口，仅展示耗时" :
            step.Failure is { } failure ? $"已核对 {step.Frames.Length}/{failure.Requested} 帧" :
            step.Window is not null ? $"窗口内 {step.Frames.Length} 帧" : "未附报文";
        var reference = Evidence.Prior(step) is { } prior ? $"对照为{Label(prior.Run)} · {prior.ElapsedMs} ms" : "未附对照";
        return $"离线证据 · {(Evidence.Payloads ? "含原始 HEX" : "HEX 已隐藏")} · {frames} · {reference}";
    }

    internal HilImportedEvidence Review(HilCiFinding item, int round, string location, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var current = Evidence.Find(item, round);
        var previous = Evidence.Prior(current);
        HilCiRunInfo Run(Guid id) => Evidence.Runs.Single(r => r.Id == id);

        HilReviewStep? Step(HilCiStepEvidence sample, StepStatus status)
        {
            if (item.Step is not { } p) return null;
            var frames = status != StepStatus.Failed ? [] : sample.Frames.Select((f, n) =>
                new HilReviewFrame(n + 1, f.Us, f.Handle, f.Id, f.Extended, f.Flags.ToString(),
                    f.Hex ?? HilReportText.Hidden)).ToArray();
            return new(p.Index, p.Path, p.Iteration, p.Kind, p.Label, status, p.Channel, p.Port,
                sample.ElapsedMs!.Value, null, null, sample.Failure?.Describe(frames.Length), frames,
                sample.Failure?.Excluded == true, sample.FaultAction);
        }

        if (item.Current!.Timing)
        {
            HilTimingSide Side(HilCiStepEvidence sample)
            {
                var bounds = sample.Window!;
                var frames = sample.Frames.Select(f => new HilTimingSample((long)(f.Us - bounds.StartUs), f.Id,
                    f.Extended, f.Flags, f.Hex)).ToArray();
                return new(Label(sample.Run), new(item.CaseId, "CI", Run(sample.Run).CompletedUtc),
                    Step(sample, StepStatus.Passed)!, bounds, frames);
            }
            var timing = new HilTimingEvidence(HilTimingEvidence.CurrentVersion, item.CaseId, location,
                Report.Policy.MinMs, Report.Policy.MinPercent, Evidence.Payloads, Side(current),
                previous is null ? null : Side(previous), null, null, null);
            return timing.Review(ct, selectFirst: true);
        }

        var run = Run(current.Run);
        var info = new HilEvidenceRun(Label(run.Id), run.CompletedUtc, "CI 证据包", run.Total,
            run.Passed, run.Total - run.Passed, 0, run.ElapsedMs, false,
            previous is null ? null : Run(previous.Run).CompletedUtc, null);
        var failure = new HilEvidenceFailure(item.CaseId, item.CaseId,
            item.Step is null ? "用例级失败，未记录失败步骤" : "CI 快照未附失败消息",
            Step(current, StepStatus.Failed), previous is null ? null : Step(previous, StepStatus.Passed),
            previous is null ? "证据包未附可比较的通过步骤" : null, null);
        return new HilEvidenceSession(HilEvidenceSession.CurrentVersion, info, [failure], 0, null, Evidence.Payloads, null)
            .Review(ct);
    }
}
