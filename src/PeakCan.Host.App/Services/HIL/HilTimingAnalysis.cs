using System.IO;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL.Regression;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.Services.HilHistory;

internal sealed record HilIntervalStats(HilTimedFrame[] Frames)
{
    internal long? MaxUs { get; } = Frames.Max(f => f.IntervalUs);
    internal bool Comparable { get; } = Frames.Length >= 3 && !Frames.Any(f => f.IntervalUs == 0);
}

internal sealed record HilTimingMessage(HilMessageKey Key, HilIntervalStats Current, HilIntervalStats Reference,
    bool Increased, bool IsTarget);

internal sealed record HilTimingAnalysis(HilTimingWindow Current, HilTimingWindow? Reference,
    HilTimingMessage[] Messages, string? ReferenceIssue, bool SameRequest, bool SendIncreased, bool WaitIncreased)
{
    internal static async Task<HilTimingAnalysis> ReadAsync(HilRegressionKey row, HilRegressionPolicy policy,
        string label, HilRunHistoryDto record, HilRunDetail detail, string? priorLabel,
        HilRunHistoryDto? previous, HilRunDetail? earlier, ReplayOptions limits, CancellationToken ct)
    {
        var current = await HilTimingWindowReader.ReadAsync(label, record, detail, row, limits, ct).ConfigureAwait(false);
        HilTimingWindow? reference = null;
        string? issue = priorLabel is null ? "没有更早的完整通过轮" : "对照轮明细缺失或与快照不符";
        if (previous is not null && earlier is not null && priorLabel is not null)
        {
            try
            {
                var window = await HilTimingWindowReader.ReadAsync(priorLabel, previous, earlier, row, limits, ct)
                    .ConfigureAwait(false);
                if (!previous.Passed || previous.CompletedAtUtc > record.CompletedAtUtc || earlier.Id == detail.Id ||
                    detail.Inputs.Fingerprint != earlier.Inputs.Fingerprint || window.Step.Expected != current.Step.Expected ||
                    window.Bounds.Handle != current.Bounds.Handle)
                    throw new InvalidDataException("运行条件、期望值或端口不同。");
                reference = window;
                issue = null;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                issue = $"{priorLabel}不能对照 · {ex.Message}";
            }
        }
        ct.ThrowIfCancellationRequested();
        return Compare(current, reference, policy, issue);
    }

    // 统一用微秒比较，避免四舍五入让临界值跨过阈值。
    internal static bool Increased(long? before, long? after, HilRegressionPolicy policy) =>
            before is { } a && after is { } b && b > a && (a > 0 || policy.MinPercent == 0) &&
            b - a >= policy.MinMs * 1000L && (b - a) * 100m >= a * (decimal)policy.MinPercent;

    internal static HilTimingAnalysis Compare(HilTimingWindow current, HilTimingWindow? prior, HilRegressionPolicy policy,
        string? issue)
    {
        var target = current.Traffic;
        var baseline = prior?.Traffic;
        var same = target is not null && baseline is not null && target.Id == baseline.Id &&
            target.Extended == baseline.Extended && (current.Step.Kind != TestCaseStepKind.AssertResponseTime ||
                target.Response is { } x && baseline.Response is { } y && x.RequestId == y.RequestId &&
                x.RequestExtended == y.RequestExtended);
        var a = current.Frames.ToLookup(f => f.Key);
        var b = (prior?.Frames ?? []).ToLookup(f => f.Key);
        var messages = a.Select(g => g.Key).Union(b.Select(g => g.Key)).Select(key =>
        {
            var now = new HilIntervalStats(a[key].ToArray());
            var previous = new HilIntervalStats(b[key].ToArray());
            return new HilTimingMessage(key, now, previous,
                now.Comparable && previous.Comparable && Increased(previous.MaxUs, now.MaxUs, policy),
                target is not null && target.Id == key.Id && target.Extended == key.Extended);
        }).OrderByDescending(m => m.Key == current.ResponseFrame?.Key)
          .ThenByDescending(m => m.IsTarget).ThenByDescending(m => m.Increased)
          .ThenByDescending(m => m.Current.MaxUs - m.Reference.MaxUs)
          .ThenByDescending(m => m.Current.Frames.Length).ThenBy(m => m.Key.Id).ToArray();

        return new(current, prior, messages, issue, same,
            same && Increased(prior?.SendUs, current.SendUs, policy), same && Increased(prior?.WaitUs, current.WaitUs, policy));
    }
}
