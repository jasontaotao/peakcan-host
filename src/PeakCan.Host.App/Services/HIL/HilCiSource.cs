using System.IO;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Regression;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.Services.HilHistory;

internal sealed record HilCiRun(HilRunHistoryDto Record, HilRunDetail Detail, string Label);
internal sealed record HilCiReview(HilCiRun Current, HilCiRun? Reference, HilTimingAnalysis? Timing);

// 只有显式选择目标快照后才允许读取本机历史或配套 ASC。报告中没有可执行命令或可跟随的文件路径。
internal sealed class HilCiSource
{
    private readonly HilRegressionBatch _target;
    internal HilRegressionBatch Target => _target;
    private readonly HilCiCapture? _capture;
    private readonly string _folder;
    private readonly HilRunHistoryDto?[] _local;
    private readonly HilRunHistoryStore? _store;

    private HilCiSource(HilRegressionBatch target, HilCiCapture? capture, string folder,
        HilRunHistoryDto?[] local, HilRunHistoryStore? store)
        => (_target, _capture, _folder, _local, _store) = (target, capture, folder, local, store);

    internal string Coverage => $"已关联 {_target.Runs.Length} 轮 · 本机明细 {_local.Count(r => r is not null)} 轮" +
        (_capture is null ? " · 未附 CI 日志" : $" · 附 ASC 的用例 {_capture.Runs.Sum(r => r.Count(l => l is not null))} 个");

    internal static HilCiSource Link(string path, HilCiDiagnosis report, IReadOnlyList<HilRunHistoryDto> history,
        HilRunHistoryStore? store, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (batch, folder, capture) = HilCiInput.Load(path, withLogs: true);
        HilCiTarget.Verify(batch, report, null, ct);

        var local = new HilRunHistoryDto?[batch.Runs.Length];
        for (var i = 0; i < batch.Runs.Length; i++)
        {
            var run = batch.Runs[i];
            var candidates = history.Where(r => r.DetailId == run.Id).Take(2).ToArray();
            if (candidates.Length == 1 && HilRunHistoryStore.MatchesRun(candidates[0], batch.Scope, run))
                local[i] = candidates[0];
        }
        return new(batch, capture, folder, local, store);
    }

    internal bool Available(HilCiFinding item, int round)
    {
        var i = round - 1;
        var test = Array.FindIndex(_target.Runs[i].Cases, c => c.Id == item.CaseId);
        if (test < 0) return false;
        var steps = _target.Runs[i].Cases[test].Steps;
        var step = Array.FindIndex(steps, s => s.Position == item.Step);
        if (item.Step is not null && (step < 0 || steps[step].Actual == HilReportText.Hidden)) return false;
        if (_local[i] is { } local) return !item.Current!.Timing || !string.IsNullOrEmpty(local.CaseLogDirectory);
        if (_capture is null || item.Step is null || _capture.Runs[i][test] is not { } log) return false;
        return item.Current!.Timing ? log.Steps?.ContainsKey(step) == true :
            _capture.Failures[i].Any(f => f.Case == test && f.Step == step);
    }

    internal async Task<HilCiReview> ReviewAsync(HilCiFinding item, int round, HilRegressionPolicy policy,
        ReplayOptions limits, CancellationToken ct)
    {
        var i = round - 1;
        var current = Resolve(i, item.CaseId) ?? throw new InvalidDataException("本轮明细已过期或与快照不符。");
        HilCiRun? prior = null;
        // 只在目标内挑选之前整轮通过的样本，优先未超阈轮。历史统计不是原始对照。
        if (item.Step is not null)
        {
            foreach (var n in Enumerable.Range(0, i).Reverse().OrderBy(n => item.Hits.Any(h => h.Round == n + 1)))
            {
                ct.ThrowIfCancellationRequested();
                if (_target.Runs[n].Cases.Any(c => !c.Passed) || Resolve(n, item.CaseId) is not { } candidate) continue;
                prior = candidate;
                break;
            }
        }
        if (item.Current!.Timing)
        {
            var analysis = await HilTimingAnalysis.ReadAsync(new(item.CaseId, item.Step), policy, current.Label,
                current.Record, current.Detail, prior?.Label, prior?.Record, prior?.Detail, limits, ct).ConfigureAwait(false);
            return new(current, prior, analysis);
        }

        if (_local[i] is null)
            await LoadFailureFramesAsync(current, i, item, limits, ct).ConfigureAwait(false);
        return new(current, prior, null);
    }

    private HilCiRun? Resolve(int i, string caseId)
    {
        var run = _target.Runs[i];
        var label = $"CI 第 {i + 1} 轮";
        if (_local[i] is { } record)
            return _store?.ReadMatchingDetail(record, run) is { } detail ? new(record, detail, label) : null;
        if (_capture is null) return null;
        var caseIndex = Array.FindIndex(run.Cases, test => test.Id == caseId);
        if (_capture.Runs[i][caseIndex] is { } selectedLog)
            HilCiInput.CheckLog(_folder, selectedLog);
        var cases = run.Cases.Select((c, j) => new HilReviewCase(c.Id, c.Name, c.Passed, null, c.Steps.Select(step =>
        {
            var p = step.Position;
            return new HilReviewStep(p.Index, p.Path, p.Iteration, p.Kind, p.Label, step.Status, p.Channel, p.Port,
                step.ElapsedMs, step.Expected, step.Actual, null, [], false, step.FaultAction);
        }).ToArray(), _capture.Runs[i][j])).ToArray();
        var pass = cases.Count(c => c.Passed);
        var info = new HilRunHistoryDto(run.CompletedUtc, "CI 目标快照", "CI", pass == cases.Length, cases.Length,
            pass, cases.Length - pass, 0, run.ElapsedMs, false, null, null, _folder) { DetailId = run.Id };
        return new(info, new(run.Id, new(run.Fingerprint, null), cases), label);
    }

    private async Task LoadFailureFramesAsync(HilCiRun run, int i, HilCiFinding finding,
        ReplayOptions limits, CancellationToken ct)
    {
        var testIndex = Array.FindIndex(run.Detail.Cases, c => c.Id == finding.CaseId);
        var test = run.Detail.Cases[testIndex];
        var stepIndex = Array.FindIndex(test.Steps, s => s.Position == finding.Step);
        var step = test.Steps[stepIndex];
        var failure = _capture!.Failures[i].Single(f => f.Case == testIndex && f.Step == stepIndex);
        var file = new HilTraceFile(_folder, test.Log!);
        var match = new HilCiFailureMatch(failure, step.Port);
        await file.ScanAsync(match.Windows(file, payloads: true), limits, ct).ConfigureAwait(false);
        var frames = match.Frames().Select((f, n) =>
            new HilReviewFrame(n + 1, f.Us, f.Handle, f.Id, f.Extended, f.Flags.ToString(), f.Hex!)).ToArray();
        test.Steps[stepIndex] = step with
        {
            Frames = frames, FramesExcluded = match.Info.Excluded, Message = match.Info.Describe(frames.Length)
        };
    }
}
