using System.IO;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Regression;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.Services.HilHistory;

internal enum HilFindingKind { Timeout, Sustained, Interval }

internal sealed record HilBatchHit(int Round, long ValueUs, long? BeforeUs = null, int Reference = 0,
    bool IsBaseline = false)
{
    internal long ImpactUs => ValueUs - (BeforeUs ?? 0);
}

internal sealed record HilBatchFinding(HilFindingKind Kind, HilStabilityRow Row, HilMessageKey? Message, ushort? Handle,
    int Samples, HilBatchHit[] Hits)
{
    internal HilBatchHit Worst { get; } = Hits.MaxBy(h => h.ImpactUs)!;
}

internal sealed record HilBatchDiagnosisResult(HilStabilityResult Analysis, HilBatchFinding[] Findings,
    int Details, int CheckedFailures, int IntermittentFailures, int VerifiedWindows, int PassedSteps,
    int ComparedGroups, int UnreadableLogs);

/// <summary>逐轮处理已核对的历史。快照只提供耗时和状态，超时原因与报文间隔另外取证。</summary>
internal sealed class HilBatchDiagnosis(HilStabilityResult analysis, HilRunHistoryStore? store,
    IReadOnlyList<HilRunHistoryDto> history, ReplayOptions limits)
{
    private readonly Dictionary<(string Case, HilStepPosition Step), HilStabilityRow> _rows = analysis.Rows
        .Where(r => r.Step.HasValue && r.Issue is null).ToDictionary(r => (r.CaseId, r.Step!.Value));

    private readonly record struct Key(HilStabilityRow Row, HilFindingKind Kind, HilMessageKey? Message = null, ushort? Handle = null);
    private readonly Dictionary<Key, List<HilBatchHit>> _hits = [];
    private readonly Dictionary<Key, int> _comparisons = [];
    private sealed record Prior(int Round, bool Baseline, bool Slow, long Maximum);
    private readonly Dictionary<Key, Prior> _prior = [];
    private int _details, _checkedFailures, _verifiedWindows, _comparedGroups, _unreadable;

    internal async Task<HilBatchDiagnosisResult> RunAsync(IProgress<string>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (analysis.Baseline is { } baseline && !analysis.ChangedInputs && store is not null)
            await ScanAsync(baseline, true, progress, ct).ConfigureAwait(false);
        await ScanAsync(analysis.Target, false, progress, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        // 优先检查确实导致失败的超时，再检查持续退化和单个报文组。组内按命中比例和最大影响排序。
        var findings = _hits.Select(pair => new HilBatchFinding(pair.Key.Kind, pair.Key.Row, pair.Key.Message, pair.Key.Handle,
                pair.Key.Kind == HilFindingKind.Interval ? _comparisons[pair.Key] : pair.Key.Row.Target.Executed,
                pair.Value.ToArray()))
            .OrderBy(f => f.Kind).ThenByDescending(f => (decimal)f.Hits.Length / f.Samples)
            .ThenByDescending(f => f.Worst.ImpactUs).ThenBy(f => f.Row.CaseId, StringComparer.Ordinal)
            .ThenBy(f => f.Row.Step!.Value.Index).ThenBy(f => f.Message?.Id).ToArray();
        return new(analysis, findings, _details, _checkedFailures,
            _rows.Values.Where(r => r.Target.Intermittent).Sum(r => r.Target.Failed),
            _verifiedWindows, _rows.Values.Sum(r => r.Target.Passed), _comparedGroups, _unreadable);
    }

    private async Task ScanAsync(HilRegressionBatch batch, bool baseline, IProgress<string>? progress, CancellationToken ct)
    {
        for (var i = 0; i < batch.Runs.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var run = batch.Runs[i];
            progress?.Report($"正在核对{(baseline ? "基线" : "本批")}第 {i + 1}/{batch.Runs.Length} 轮…");
            if (!baseline && !analysis.ChangedInputs) CollectDurations(run, i + 1, ct);
            if (store is null || baseline && run.Cases.Any(c => !c.Passed)) continue;
            var records = history.Where(r => r.DetailId == run.Id).Take(2).ToArray();
            if (records.Length != 1 || !HilRunHistoryStore.MatchesRun(records[0], batch.Scope, run) ||
                store.ReadMatchingDetail(records[0], run) is not { } detail) continue;
            if (!baseline) _details++;
            foreach (var test in detail.Cases)
            {
                ct.ThrowIfCancellationRequested();
                await ScanCaseAsync(records[0], test, i + 1, baseline, ct).ConfigureAwait(false);
            }
        }
    }

    private void CollectDurations(HilRegressionSnapshot run, int number, CancellationToken ct)
    {
        foreach (var test in run.Cases)
        foreach (var step in test.Steps)
        {
            ct.ThrowIfCancellationRequested();
            if (_rows.TryGetValue((test.Id, step.Position), out var row) && row.Kind == HilRegressionKind.Slower &&
                IsSlow(row, step.ElapsedMs))
                Add(new(row, HilFindingKind.Sustained), new(number, step.ElapsedMs * 1000L, row.Baseline!.Timing!.P50Ms * 1000L));
        }
    }

    private bool IsSlow(HilStabilityRow row, int elapsed) => !analysis.ChangedInputs && row.SlowerRuns.HasValue &&
        row.Baseline?.Timing is { } timing &&
        HilRegressionResult.ExceedsThreshold(timing.P50Ms, elapsed, analysis.Policy.MinMs, analysis.Policy.MinPercent);

    private async Task ScanCaseAsync(HilRunHistoryDto run, HilReviewCase test, int round, bool baseline, CancellationToken ct)
    {
        var file = !string.IsNullOrWhiteSpace(run.CaseLogDirectory) && test.Log is { } log
            ? new HilTraceFile(run.CaseLogDirectory, log) : null;
        var windows = new List<(HilBatchWindow Window, bool Slow)>();
        for (var i = 0; i < test.Steps.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var step = test.Steps[i];
            if (test.IsContainerSummary(i) || !_rows.TryGetValue((test.Id, step.Position), out var row) ||
                HilReportText.Safe(step.Actual) == HilReportText.Hidden) continue;
            if (!baseline && row.Target.Intermittent && step.Status == StepStatus.Failed)
            {
                _checkedFailures++;
                if (HilWaveStep.IsTimeout(step)) Add(new(row, HilFindingKind.Timeout), new(round, step.ElapsedMs * 1000L));
            }
            if (step.Status != StepStatus.Passed || file is null || HilWaveStep.ForStep(test, i) is null) continue;
            var bounds = file.Log.Steps![i];
            try
            {
                var channel = file.RequireChannel(bounds.Handle);
                windows.Add((new(row, bounds, channel), !baseline && IsSlow(row, step.ElapsedMs)));
            }
            catch (InvalidDataException) { _unreadable++; }
        }
        if (file is null || windows.Count == 0) return;
        try
        {
            await HilBatchWindow.ScanAsync(file, windows.Select(w => w.Window), limits, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _unreadable++;
            return;
        }

        foreach (var (window, slow) in windows)
        {
            ct.ThrowIfCancellationRequested();
            if (!window.Verified) { _unreadable++; continue; }
            if (!baseline) _verifiedWindows++;
            foreach (var (message, maximum) in window.Maxima())
            {
                var key = new Key(window.Row, HilFindingKind.Interval, message, window.Bounds.Handle);
                _prior.TryGetValue(key, out var prior);
                if (!baseline && prior is not null)
                {
                    _comparedGroups++;
                    _comparisons[key] = _comparisons.GetValueOrDefault(key) + 1;
                    if (HilTimingAnalysis.Increased(prior.Maximum, maximum, analysis.Policy))
                        Add(key, new(round, maximum, prior.Maximum, prior.Round, prior.Baseline));
                }
                // 同一报文组优先沿用最近的未超阈完整通过轮，避免连续慢样本掩盖退化。
                if (run.Passed && (!slow || prior is null || prior.Slow))
                    _prior[key] = new(round, baseline, slow, maximum);
            }
        }
    }

    private void Add(Key key, HilBatchHit hit)
    {
        if (!_hits.TryGetValue(key, out var hits)) _hits.Add(key, hits = []);
        hits.Add(hit);
    }
}
