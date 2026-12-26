namespace PeakCan.Host.Core.HIL.Regression;

internal sealed record HilRegressionPolicy(int MinMs = 10, int MinPercent = 20, int MaxNewFailures = 0,
    int MaxSlower = 0, int MaxReview = 0, int? MaxStillFailing = null, bool AllowInputChanges = false)
{
    internal static HilRegressionPolicy Default { get; } = new();

    internal HilRegressionDecision Evaluate(HilRegressionResult diff)
        => Evaluate(diff.Counts, diff.ChangedInputs, diff.Rows.Length);

    internal HilRegressionDecision Evaluate(HilRegressionSummary summary, bool changedInputs, int totalRows)
    {
        var blocked = new List<string>();
        if (changedInputs && !AllowInputChanges) blocked.Add("inputsChanged");
        // 即使放宽待核对上限，完全没有可对照的结果时也不能判为通过。
        if (summary.Review == totalRows) blocked.Add("noComparableResults");
        if (summary.NewFailures > MaxNewFailures) blocked.Add("newFailures");
        if (summary.Slower > MaxSlower) blocked.Add("slower");
        if (summary.Review > MaxReview) blocked.Add("review");
        if (MaxStillFailing is { } limit && summary.StillFailing > limit) blocked.Add("stillFailing");
        return new(summary, blocked.ToArray());
    }
}

internal sealed record HilRegressionSummary(int NewFailures, int Slower, int StillFailing, int Fixed,
    int Changed, int Unmatched, int Unchanged)
{
    public int Review => Changed + Unmatched;

    internal static HilRegressionSummary From(IEnumerable<HilRegressionKind> kinds)
    {
        var counts = kinds.CountBy(kind => kind).ToDictionary();
        return new(counts.GetValueOrDefault(HilRegressionKind.NewFailure),
            counts.GetValueOrDefault(HilRegressionKind.Slower), counts.GetValueOrDefault(HilRegressionKind.StillFailing),
            counts.GetValueOrDefault(HilRegressionKind.Fixed), counts.GetValueOrDefault(HilRegressionKind.Changed),
            counts.GetValueOrDefault(HilRegressionKind.Unmatched), counts.GetValueOrDefault(HilRegressionKind.Unchanged));
    }
}

internal sealed record HilRegressionDecision(HilRegressionSummary Summary, string[] BlockedBy)
{
    internal bool Passed => BlockedBy.Length == 0;
}
