using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL.Regression;

namespace PeakCan.Host.Core.Tests.HIL;

public sealed class HilStabilityTests
{
    private static readonly DateTime Start = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

    private static HilRegressionBatch Batch(int offset, params int[] values)
    {
        var position = new HilStepPosition(0, "0", null, TestCaseStepKind.SendFrame, "rpm", "can-a", "0x51");
        return new(new string('A', 64), values.Select((value, i) =>
            new HilRegressionSnapshot(Guid.NewGuid(), Start.AddSeconds(offset + i), "v1", new string('B', 64),
                Math.Abs(value), [new("case-1", "speed", value >= 0,
                    [new(position, "20", "measurement", value < 0 ? StepStatus.Failed : StepStatus.Passed, Math.Abs(value))])]))
            .ToArray());
    }

    private static HilStabilityResult Analyze(HilRegressionBatch baseline, HilRegressionBatch target)
        => HilStabilityResult.Analyze(baseline, target, HilRegressionPolicy.Default);

    [Fact]
    public void Timing_uses_successes_and_nearest_rank_with_the_full_failure_denominator()
    {
        var sample = Batch(30, [.. Enumerable.Range(1, 20).Reverse(), -6000]);
        var row = Assert.Single(Analyze(Batch(0, 5, 5), sample).Rows);
        Assert.Equal(HilRegressionKind.NewFailure, row.Kind);
        Assert.True(row.Target.Intermittent);
        Assert.Equal(1, row.Target.Failed);
        Assert.Equal(21, row.Target.Executed);
        Assert.Equal(4.762m, row.Target.FailureRatePercent);
        Assert.Equal(new HilTiming(10.5, 10, 19, 1, 20), row.Target.Timing);
        Assert.Equal(19, row.Target.Timing!.RangeMs);
    }

    [Theory]
    [InlineData(60, 59, 500, 50, false)]
    [InlineData(60, 60, 500, 50, true)]
    [InlineData(50, 50, 500, 50, false)]
    public void Strict_majority_over_both_thresholds_ignores_isolated_spikes(int a, int b, int c, int d, bool slower)
    {
        var diff = Analyze(Batch(0, 50, 500, 50), Batch(10, a, b, c, d));
        Assert.Equal(slower ? 1 : 0, diff.Counts.Slower);
        Assert.Equal(500, diff.Rows[0].Target.Timing!.P95Ms);
        Assert.Equal(!slower, new HilStabilityPolicy().Evaluate(diff, HilRegressionPolicy.Default).Passed);
    }

    [Fact]
    public void Increased_failure_rate_and_intermittent_limits_use_counts_before_rounding()
    {
        var diff = Analyze(Batch(0, 10, 10, 10, -5), Batch(10, 10, 10, -5));
        var policy = new HilStabilityPolicy(MaxIntermittent: 0, MaxFailureRate: 33.333m);
        var decision = policy.Evaluate(diff, HilRegressionPolicy.Default);
        Assert.Equal(["worsened", "intermittent", "failureRate"], decision.BlockedBy);
        Assert.True(new HilStabilityPolicy(1, 33.334m, 1).Evaluate(diff, HilRegressionPolicy.Default).Passed);
        var failed = Analyze(Batch(0, -5, -5), Batch(10, -5, -10, -5));
        Assert.Null(failed.Rows[0].Target.Timing);
        Assert.Equal(0, failed.Intermittent);
        Assert.Equal(0, failed.Worsened);
        Assert.Equal(1, Analyze(Batch(0, -1, 10), Batch(10, 10, 10)).Counts.Fixed);
    }

    [Fact]
    public void Skips_ambiguity_and_changed_conditions_are_not_fixes()
    {
        var baseline = Batch(0, -1);
        var target = Batch(10, 50, 51);
        var first = target.Runs[0].Cases[0];
        var step = first.Steps[0];
        first.Steps[0] = step with { Status = StepStatus.Skipped };
        var row = Assert.Single(Analyze(baseline, target).Rows);
        Assert.Equal(1, row.Target.Executed);
        Assert.Equal(1, row.Target.Missing);
        Assert.Equal(HilRegressionKind.Unmatched, row.Kind);
        first.Steps[0] = step with { Expected = "other" };
        Assert.Equal(1, Analyze(baseline, target).Counts.Changed);
        target.Runs[0].Cases[0] = first with { Steps = [step, step] };
        Assert.Equal(HilStabilityIssue.Ambiguous, Analyze(baseline, target).Rows[0].Issue);
        target.Runs[0].Cases[0] = first with { Steps = [] };
        Assert.Equal(1, Analyze(baseline, target).Counts.Unmatched);
    }

    [Fact]
    public void Inspection_uses_the_same_samples_and_custom_limits_as_the_summary()
    {
        var baseline = Batch(0, 50, 50, 120);
        var target = Batch(10, 60, 80, 75, 51);
        var diff = HilStabilityResult.Analyze(baseline, target, new(MinMs: 25, MinPercent: 50));
        var row = Assert.Single(diff.Rows);
        var rounds = diff.Inspect(row);
        Assert.Equal([1, 2, 3, 4, 1, 2, 3], rounds.Select(p => p.Number));
        Assert.Equal(target.Runs.Concat(baseline.Runs), rounds.Select(p => p.Run));
        Assert.Equal([2, 3], rounds.Where(p => p.Slower).Select(p => p.Number));
        Assert.Equal(row.SlowerRuns, rounds.Count(p => p.Slower));
        Assert.All(rounds.Skip(4), p => Assert.True(p.IsBaseline));
    }

    [Fact]
    public void Inspection_never_guesses_a_step_or_counts_skips_as_measurements()
    {
        var target = Batch(0, -3, 4, 5, 6, 7);
        var test = target.Runs[1].Cases[0];
        var step = test.Steps[0];
        target.Runs[1].Cases[0] = test with { Steps = [step, step] };
        target.Runs[2].Cases[0] = test with { Steps = [step with { Status = StepStatus.Skipped }] };
        target.Runs[3].Cases[0] = test with { Steps = [] };
        var diff = HilStabilityResult.Analyze(null, target, HilRegressionPolicy.Default);
        var row = Assert.Single(diff.Rows);
        var rounds = diff.Inspect(row);
        Assert.Equal([HilRoundState.Failed, HilRoundState.Ambiguous, HilRoundState.Skipped,
            HilRoundState.MissingStep, HilRoundState.Passed], rounds.Select(p => p.Sample.State));
        Assert.Null(rounds[1].Sample.Step);
        Assert.Equal(row.Target.Executed, rounds.Count(p => p.Sample.Executed));
        Assert.DoesNotContain(rounds, p => p.Slower);
    }

    [Fact]
    public void Case_level_issues_distinguish_an_unexecuted_case_from_a_failure_in_another_step()
    {
        var target = Batch(0, -3, -4, 5, 6);
        foreach (var i in new[] { 0, 2 })
            target.Runs[i].Cases[0] = target.Runs[i].Cases[0] with { Steps = [] };
        var diff = HilStabilityResult.Analyze(null, target, HilRegressionPolicy.Default);
        var row = diff.Rows.Single(r => r.Step is null);
        var rounds = diff.Inspect(row);
        Assert.Equal([HilRoundState.Failed, HilRoundState.StepFailure, HilRoundState.NotExecuted, HilRoundState.Passed],
            rounds.Select(p => p.Sample.State));
        Assert.Equal(row.Target.Executed, rounds.Count(p => p.Sample.Executed));
    }

    [Fact]
    public void Zero_baseline_requires_an_absolute_only_policy()
    {
        var baseline = Batch(0, 0, 0);
        var target = Batch(10, 15, 20);
        Assert.Equal(HilStabilityIssue.ZeroBaseline, Analyze(baseline, target).Rows[0].Issue);
        Assert.Equal(1, HilStabilityResult.Analyze(baseline, target, new(MinPercent: 0)).Counts.Slower);
    }

    [Fact]
    public void Round_trip_rejects_mixed_versions_inputs_duplicates_and_overlapping_batches()
    {
        var batch = Batch(0, 40, 50);
        using var stream = new MemoryStream();
        batch.Write(stream);
        stream.Position = 0;
        var copy = HilRegressionBatch.Read(stream);
        Assert.Equal(batch.Runs[1].Id, copy.Runs[1].Id);
        Assert.Throws<InvalidDataException>(() => Analyze(batch, copy));
        Assert.Throws<InvalidDataException>(() => Analyze(Batch(0, 10, 10, 10), Batch(1, 20, 20)));
        var first = batch.Runs[0];
        foreach (var bad in new[] { first, first with { Id = Guid.NewGuid(), Fingerprint = new string('C', 64) },
                     first with { Id = Guid.NewGuid(), Version = "v2" } })
        {
            batch.Runs[1] = bad;
            Assert.Throws<InvalidDataException>(batch.Validate);
        }
    }
}
