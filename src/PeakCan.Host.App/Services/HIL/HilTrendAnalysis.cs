using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL.Regression;

namespace PeakCan.Host.App.Services.HilHistory;

internal readonly record struct HilFaultKey(string CaseId, HilStepPosition? Position, string? Expected);

internal sealed record HilObservation(HilRunHistoryDto Record, int CaseIndex, int StepIndex, bool Passed,
    string? Actual, int? ElapsedMs, string? Reason);

internal enum HilFaultState { Persistent, New, Intermittent, Unconfirmed, Recovered }

internal sealed record HilFaultSeries(HilFaultKey Key, string CaseName, HilObservation[] Samples)
{
    // Samples 只含实际执行的结果。跳过、缺测和未选中该用例的运行不计入分母。
    internal int FailureCount { get; } = Samples.Count(s => !s.Passed);
    internal int ConsecutiveFailures { get; } = Samples.Reverse().TakeWhile(s => !s.Passed).Count();
    internal HilFaultState State => ConsecutiveFailures switch
    {
        0 => HilFaultState.Recovered,
        >= 2 => HilFaultState.Persistent,
        _ when FailureCount > 1 => HilFaultState.Intermittent,
        _ when Samples.Length > 1 => HilFaultState.New,
        _ => HilFaultState.Unconfirmed
    };
}

internal sealed record HilTrendGroup(string Fingerprint, HilRunHistoryDto[] Runs, HilFaultSeries[] Faults);

/// <summary>按本地历史的追加顺序聚合。保留定位信息和标量，不让报文数组与日志随趋势常驻内存。</summary>
internal sealed record HilTrendAnalysis(HilTrendGroup[] Groups, int Incomplete, int Unavailable, int Ambiguous)
{
    internal static HilTrendAnalysis Build(IReadOnlyList<HilRunHistoryDto> newestFirst,
        Func<HilRunHistoryDto, HilRunDetail?> read, CancellationToken ct)
    {
        var groups = new Dictionary<(string Path, string Mode, string? Version, string Fingerprint), GroupBuilder>();
        var incomplete = 0;
        var unavailable = 0;
        var ambiguous = 0;
        var seen = new HashSet<Guid>();
        for (var i = newestFirst.Count - 1; i >= 0; i--)
        {
            ct.ThrowIfCancellationRequested();
            var run = newestFirst[i];
            if (run.Cancelled || run.ErrorMessage is not null || run.TotalCases <= 0)
            {
                incomplete++;
                continue;
            }
            var detail = read(run);
            if (detail is null || detail.Inputs.Issue is not null || string.IsNullOrWhiteSpace(detail.Inputs.Fingerprint) ||
                string.IsNullOrWhiteSpace(run.SuitePath) || string.IsNullOrWhiteSpace(run.Mode) ||
                run.PassedCases + run.FailedCases + run.SkippedCases != run.TotalCases ||
                detail.Cases.Length != run.PassedCases + run.FailedCases ||
                detail.Cases.Count(c => c.Passed) != run.PassedCases || !seen.Add(detail.Id))
            {
                unavailable++;
                continue;
            }
            var key = (run.SuitePath.ToUpperInvariant(), run.Mode, run.SoftwareVersion, detail.Inputs.Fingerprint);
            if (!groups.TryGetValue(key, out var group))
                groups.Add(key, group = new GroupBuilder(detail.Inputs.Fingerprint));
            ambiguous += group.Add(run, detail.Cases, ct);
        }
        ct.ThrowIfCancellationRequested();
        return new(groups.Values.Select(g => g.Finish()).OrderByDescending(g => g.Runs[^1].CompletedAtUtc).ToArray(),
            incomplete, unavailable, ambiguous);
    }

    private sealed class GroupBuilder(string fingerprint)
    {
        private readonly List<HilRunHistoryDto> _runs = [];
        private readonly Dictionary<HilFaultKey, (string CaseName, List<HilObservation> Samples)> _series = [];

        internal int Add(HilRunHistoryDto run, HilReviewCase[] cases, CancellationToken ct)
        {
            _runs.Add(run);
            var ambiguous = 0;
            var counts = cases.CountBy(c => c.Id ?? "", StringComparer.Ordinal).ToDictionary();
            for (var i = 0; i < cases.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var test = cases[i];
                if (string.IsNullOrWhiteSpace(test.Id) || counts[test.Id] != 1)
                {
                    ambiguous++;
                    continue;
                }
                var failures = test.FailureOrdinals().ToHashSet();
                // 用例级失败只和同 ID 的通过用例比较。未执行某一步骤不表示该步骤已恢复。
                if ((test.Passed && test.Steps.Any(s => s.Status == StepStatus.Passed)) || failures.Contains(-1))
                    Observe(new(test.Id, null, null), test.Name, new(run, i, -1, test.Passed, null, null, test.Reason));

                var positions = test.Steps.CountBy(s => s.Position).ToDictionary();
                for (var j = 0; j < test.Steps.Length; j++)
                {
                    var step = test.Steps[j];
                    if (step.Status != StepStatus.Passed && !failures.Contains(j)) continue;
                    if (positions[step.Position] != 1)
                    {
                        ambiguous++;
                        continue;
                    }
                    Observe(new(test.Id, step.Position, step.Expected), test.Name,
                        new(run, i, j, step.Status == StepStatus.Passed, step.Actual, step.ElapsedMs, step.Message));
                }
            }
            return ambiguous;
        }

        private void Observe(HilFaultKey key, string name, HilObservation sample)
        {
            if (!_series.TryGetValue(key, out var entry))
                _series.Add(key, entry = (name, []));
            entry.Samples.Add(sample);
        }

        internal HilTrendGroup Finish() => new(fingerprint, _runs.ToArray(), _series
            .Where(p => p.Value.Samples.Any(s => !s.Passed))
            .Select(p => new HilFaultSeries(p.Key, p.Value.CaseName, p.Value.Samples.ToArray())).ToArray());
    }
}
