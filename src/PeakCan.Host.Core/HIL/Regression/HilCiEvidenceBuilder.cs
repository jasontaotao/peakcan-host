using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.Core.HIL.Regression;

internal static class HilCiEvidenceBuilder
{
    private sealed class Source
    {
        internal HilCiInput Input { get; }
        internal int Index { get; }
        internal HilRegressionSnapshot Run => Input.Batch.Runs[Index];
        internal HilCiRunInfo Info { get; }
        private readonly Dictionary<HilRegressionKey, (int Case, int Step)> _positions = [];
        private readonly Dictionary<(int, int), HilCiFailure> _failures;

        internal Source(HilCiInput input, int index, HashSet<HilRegressionKey> wanted)
        {
            Input = input;
            Index = index;
            Info = new(Run.Id, Run.CompletedUtc, Run.Cases.Length, Run.Cases.Count(c => c.Passed), Run.ElapsedMs);
            _failures = (input.Capture?.Failures[index] ?? []).ToDictionary(f => (f.Case, f.Step));

            // 每轮只索引一次所需的叶子步骤。重复的用例或步骤不能用来定位。
            var counts = Run.Cases.CountBy(c => c.Id).ToDictionary();
            foreach (var (test, item) in Run.Cases.Index())
            {
                if (counts[item.Id] != 1) continue;
                if (!item.Passed && !item.Steps.Any(s => s.Status == StepStatus.Failed))
                    _positions.Add(new(item.Id, null), (test, -1));
                foreach (var (ordinal, step) in item.Steps.Index())
                {
                    var key = new HilRegressionKey(item.Id, step.Position);
                    if (wanted.Contains(key) && !_positions.TryAdd(key, (test, ordinal))) _positions[key] = (-1, -1);
                }
            }
        }

        internal Sample? Resolve(HilRegressionKey key, bool timing)
        {
            if (!_positions.TryGetValue(key, out var position) || position.Case < 0) return null;
            var (test, ordinal) = position;
            if (key.Step is null) return new(this, test, key, null, null, null);
            var steps = Run.Cases[test].Steps;
            var step = steps[ordinal];
            if (step.IsRedacted || step.Position.Kind == TestCaseStepKind.SecurityAccess) return null;
            var log = Input.Capture?.Runs[Index][test];
            HilStepTiming? bounds = null;
            HilCiFailureMatch? match = null;
            if (log is not null && step.Actual != HilReportText.Hidden)
            {
                if (timing && log.Steps?.TryGetValue(ordinal, out var window) == true &&
                    step.Position.Kind is not (TestCaseStepKind.If or TestCaseStepKind.Repeat or TestCaseStepKind.Loop))
                    bounds = window;
                if (!timing && step.Status == StepStatus.Failed &&
                    _failures.TryGetValue((test, ordinal), out var failure))
                    match = new(failure, step.Position.Port);
            }
            return new(this, test, key, step, bounds, match);
        }
    }

    private sealed class Sample(Source source, int test, HilRegressionKey key, HilRegressionStep? step,
        HilStepTiming? bounds, HilCiFailureMatch? failure)
    {
        internal Source Source { get; } = source;
        internal int Case { get; } = test;
        internal HilRegressionStep? Step { get; } = step;
        internal HilStepTiming? Bounds { get; } = bounds;
        internal bool NeedsLog => Bounds is not null || failure is not null;
        internal bool Verified => Bounds is null || _starts == 1 && _ends == 1;
        internal Sample? Reference { get; set; }
        private readonly List<HilCiFrame> _frames = [];
        private int _starts, _ends;

        internal IEnumerable<HilTraceWindow> Windows(HilTraceFile file, bool payloads, Action reserve)
        {
            if (failure is not null) return failure.Windows(file, payloads);
            if (Bounds is not { } span) return [];
            return [new(file.RequireChannel(span.Handle), span.StartUs, span.EndUs, (frame, us) =>
            {
                if (us == span.StartUs) _starts++;
                if (us == span.EndUs) _ends++;
                if (!HilTraceFile.InWindow(span, frame, us)) return;
                if (_frames.Count == HilTraceFile.MaxWindowFrames)
                    throw new InvalidDataException("单侧窗口超过 50,000 帧，未进行截断对比。");
                reserve();
                _frames.Add(HilCiFrame.From(frame, us, span.Handle, payloads));
            })];
        }

        internal HilCiStepEvidence Capture()
        {
            // 同一时刻有多个边界候选时，保留步骤结果，不把歧义窗口当成有效对照。
            var window = Verified ? Bounds : null;
            return new(key, Source.Run.Id, Step?.ElapsedMs, Reference?.Source.Run.Id, failure?.Info, window,
                failure?.Frames() ?? (window is null ? [] : _frames.ToArray()), Step?.FaultAction);
        }
    }

    internal static async Task<HilCiEvidence> BuildAsync(HilCiDiagnosis report, HilCiInput baseline, HilCiInput target,
        bool payloads, CancellationToken ct = default)
    {
        var active = report.Findings.Where(f => f.Hits.Length > 0).ToArray();
        var wanted = active.Select(f => new HilRegressionKey(f.CaseId, f.Step)).ToHashSet();
        IEnumerable<Source> Sources(HilCiInput input) =>
            Enumerable.Range(0, input.Batch.Runs.Length).Select(i => new Source(input, i, wanted));
        var runs = Sources(baseline).Concat(Sources(target)).ToArray();
        var offset = baseline.Batch.Runs.Length;
        var current = new List<Sample>();
        foreach (var item in active)
        {
            ct.ThrowIfCancellationRequested();
            var key = new HilRegressionKey(item.CaseId, item.Step);
            var timing = item.Current!.Timing;
            // 从早到晚只保留最近的完整通过轮。命中轮不能反过来当对照。
            var hits = item.Hits.ToDictionary(h => offset + h.Round - 1);
            Sample? prior = null;
            var byPort = new Dictionary<ushort, Sample>();
            for (var i = report.InputsChanged ? offset : 0; i <= offset + item.Hits[^1].Round - 1; i++)
            {
                var source = runs[i];
                if (!hits.TryGetValue(i, out var hit))
                {
                    if (item.Step is null || source.Info.Total != source.Info.Passed ||
                        source.Resolve(key, timing) is not { Step.Status: StepStatus.Passed } pass) continue;
                    prior = pass;
                    if (pass.Bounds is { } bounds) byPort[bounds.Handle] = pass;
                    continue;
                }
                var sample = source.Resolve(key, timing);
                if (sample is null || sample.Step?.ElapsedMs != hit.ElapsedMs ||
                    sample.Step is { } step && step.Status != (timing ? StepStatus.Passed : StepStatus.Failed))
                    throw new InvalidDataException("命中项与目标运行的用例、步骤或耗时不符。");
                current.Add(sample);
                var candidate = timing ? sample.Bounds is { } span ? byPort.GetValueOrDefault(span.Handle) : null : prior;
                if (candidate is not null && candidate.Step!.Expected == sample.Step?.Expected)
                    sample.Reference = candidate;
            }
        }

        IEnumerable<Sample> Included() => current.Concat(current.Select(s => s.Reference).OfType<Sample>()).Distinct();

        var count = 0;
        void Reserve()
        {
            if (++count > 150_000) throw new InvalidDataException("证据包报文超出容量，请减少轮次。");
        }

        // 同一用例可能同时有多个耗时窗口和失败记录，按日志一次校验、一次扫描。
        foreach (var group in Included().Where(s => s.NeedsLog).GroupBy(s => (s.Source, s.Case)))
        {
            var (source, test) = group.Key;
            var log = source.Input.Capture!.Runs[source.Index][test]!;
            HilCiInput.CheckLog(source.Input.Folder, log);
            var file = new HilTraceFile(source.Input.Folder, log);
            await file.ScanAsync(group.SelectMany(s => s.Windows(file, payloads, Reserve)), ReplayOptions.Default, ct)
                .ConfigureAwait(false);
        }
        foreach (var hit in current)
            if (!hit.Verified || hit.Reference is { Verified: false }) hit.Reference = null;

        var evidence = new HilCiEvidence(report, payloads, runs.Select(s => s.Info).ToArray(),
            Included().Select(s => s.Capture()).ToArray());
        evidence.Validate(ct);
        return evidence;
    }
}
