using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL.Regression;
using Xunit;

namespace PeakCan.Host.Core.Tests.HIL;

public sealed class HilIssueTests
{
    private static readonly HilStepPosition Pump = new(2, "2.1", 3, TestCaseStepKind.WaitForFrame, "泵响应", "B", "0x52");
    private static readonly HilRegressionBatch Baseline = Batch(1, 50);

    private static HilRegressionBatch Batch(int day, params int[] times) =>
        new(new string('A', 64), times.Select((ms, i) =>
            new HilRegressionSnapshot(Guid.NewGuid(), new DateTime(2026, 12, day, 0, i, 0, DateTimeKind.Utc),
                $"v{day}", new string('B', 64), 200, [new("pump", "泵", ms >= 0,
                    [new(Pump, "100", "value", ms < 0 ? StepStatus.Failed : StepStatus.Passed, Math.Abs(ms))])])).ToArray());

    private static HilCiDiagnosis Diagnose(HilRegressionBatch target, params HilRegressionBatch[] history)
    {
        var policy = HilRegressionPolicy.Default;
        var diff = HilRegressionResult.Compare(Baseline.Runs[0], target.Runs.Single(), policy.MinMs, policy.MinPercent, default);
        return HilCiDiagnosis.Create(Baseline, target, policy, null, policy.Evaluate(diff), HilCiScan.Single(diff), history);
    }

    private static HilIssue Track(HilRegressionBatch target)
    {
        var report = Diagnose(target);
        return HilIssue.Track(report, report.Findings.Single());
    }

    [Fact]
    public void Known_failure_still_requires_proof_and_reopens_on_any_failed_round()
    {
        var first = Batch(2, -81);
        var issue = Track(first) with { State = HilIssueState.Pending, Known = true, Note = "检查端口" };
        var still = issue.Verify(Batch(3, 49, -50));
        Assert.Equal(HilIssueState.InProgress, still.State);
        Assert.Equal([2], still.History[^1].Hits);
        var clear = still.Verify(Batch(4, 55, 56));
        Assert.Equal(HilIssueState.Verified, clear.State);
        var again = (clear with { Archived = true }).Verify(Diagnose(Batch(5, -95)));
        Assert.Equal(HilIssueState.Open, again.State);
        Assert.False(again.Archived);
        Assert.True(again.Known);
        Assert.Equal("检查端口", again.Note);
        Assert.Equal(4, again.History.Length);
        Assert.Single(issue.History);
    }

    [Fact]
    public void Only_explicit_comparable_recovery_is_evidence_in_a_sparse_report()
    {
        var first = Batch(2, -51);
        var issue = Track(first);
        var clean = Batch(3, 53);
        Assert.Throws<InvalidDataException>(() => issue.Verify(Diagnose(clean)));
        var recovered = Diagnose(clean, first);
        Assert.Equal(HilIssueState.Verified, issue.Verify(recovered).State);
        Assert.Throws<InvalidDataException>(() => HilIssue.Track(recovered, recovered.Findings.Single()));
        var row = recovered.Findings.Single();
        foreach (var sample in new[] { row.Current! with { Failed = 1 }, row.Current! with { Executed = 0 },
            row.Current! with { Signal = HilCiSignal.Review }, null })
            Assert.Throws<InvalidDataException>(() => issue.Verify(recovered with { Findings = [row with { Current = sample }] }));
        Assert.Throws<InvalidDataException>(() => issue.Verify(Diagnose(Batch(3, 88), first)));
    }

    [Fact]
    public void Timing_uses_original_threshold_for_every_round_and_rejects_failed_steps_and_policy_drift()
    {
        var first = Batch(2, 72);
        var issue = Track(first);
        Assert.Throws<InvalidDataException>(() => issue.Verify(Batch(3, -42)));
        var retest = Diagnose(Batch(3, 51), first);
        Assert.Equal(HilIssueState.Verified, issue.Verify(retest).State);
        Assert.Throws<InvalidDataException>(() => issue.Verify(retest with { Policy = retest.Policy with { MinMs = 30 } }));
        var spike = issue.Verify(Batch(4, 50, 59, 60));
        Assert.Equal([3], spike.History[^1].Hits);
        Assert.NotEqual(HilIssueState.Verified, spike.State);
        Assert.Equal(HilIssueState.Verified, spike.Verify(Batch(5, 59, 58)).State);
    }

    [Fact]
    public void Case_failure_needs_a_real_case_result_in_every_retest_round()
    {
        var first = Batch(2, 51);
        first.Runs[0].Cases[0] = first.Runs[0].Cases[0] with { Passed = false };
        var issue = Track(first);
        Assert.Null(issue.Key.Step);
        Assert.Throws<InvalidDataException>(() => issue.Verify(Batch(3, -49)));
        var missing = Batch(3, 45, 49);
        missing.Runs[1].Cases[0] = missing.Runs[1].Cases[0] with { Steps = [] };
        Assert.Throws<InvalidDataException>(() => issue.Verify(missing));
        var still = Batch(3, 45, 49);
        still.Runs[1].Cases[0] = still.Runs[1].Cases[0] with { Passed = false };
        Assert.Equal([2], issue.Verify(still).Latest.Hits);
        Assert.Equal(HilIssueState.Verified, issue.Verify(Batch(4, 48, 50)).State);
    }

    [Fact]
    public void A_batch_median_cannot_substitute_for_the_number_of_slow_rounds()
    {
        var baseline = Batch(1, 50, 50);
        var first = Batch(2, 50, 72);
        var next = Batch(3, 51, 52);
        var policy = HilRegressionPolicy.Default;
        var gate = new HilStabilityPolicy();
        var diff = HilStabilityResult.Analyze(baseline, next, policy);
        var report = HilCiDiagnosis.Create(baseline, next, policy, gate, gate.Evaluate(diff, policy),
            HilCiScan.Batch(diff), [first]);
        var issue = Track(Batch(2, 72));
        Assert.Equal(HilIssueState.Verified, issue.Verify(report).State);
        var row = report.Findings.Single();
        Assert.Throws<InvalidDataException>(() => issue.Verify(report with
        {
            Findings = [row with { Current = row.Current! with { SlowerRuns = null } }]
        }));
    }

    [Fact]
    public void A_single_preview_separates_relapse_recovery_unresolved_and_incomparable_items()
    {
        var early = Batch(2, -50);
        var open = Track(early) with { State = HilIssueState.Pending };
        var port = Pump with { Port = "0x53" };
        var second = Pump with { Index = 3, Path = "3" };
        var third = Pump with { Index = 4, Path = "4" };
        var old = open.Verify(Batch(3, 50)) with { Known = true, Archived = true, Note = "复查供电" };
        var recovery = open with { Key = open.Key with { Step = second } };
        var persists = open with { Key = open.Key with { Step = third } };
        var missing = open with { Key = open.Key with { Step = port } };
        var other = open with { Key = open.Key with { Fingerprint = new string('C', 64) } };
        var next = Batch(4, -52, 50);
        foreach (var run in next.Runs)
        {
            var test = run.Cases.Single();
            var step = test.Steps.Single();
            run.Cases[0] = test with
            {
                Passed = false,
                Steps = [step, step with { Position = second, Status = StepStatus.Passed },
                    step with { Position = third, Status = StepStatus.Failed }]
            };
        }
        var source = new HilIssueSource(next);
        var rows = source.Preview([old, recovery, persists, missing, other], default);
        Assert.Equal([HilIssueOutcome.Reopened, HilIssueOutcome.Recovered, HilIssueOutcome.Persisting,
            HilIssueOutcome.Blocked, HilIssueOutcome.Blocked], rows.Select(r => r.Outcome));
        var reopened = rows[0].After!;
        Assert.True(reopened.Known);
        Assert.False(reopened.Archived);
        Assert.Equal("复查供电", reopened.Note);
        Assert.Equal([1], reopened.Latest.Hits);
        Assert.Equal(HilIssueState.InProgress, rows[2].After!.State);
        Assert.Equal([1, 2], rows[2].After!.Latest.Hits);
        Assert.Contains("第 1 轮", rows[3].Reason);
        Assert.Contains("指纹", rows[4].Reason);
        Assert.All(rows.Skip(3), row => Assert.Null(row.After));
        Assert.True(old.Archived);
        Assert.Single(recovery.History);
        Assert.Throws<OperationCanceledException>(() => source.Preview([old], new(true)));
    }

    [Fact]
    public void Report_candidates_are_unique_and_a_linked_snapshot_can_fill_in_omitted_results()
    {
        var first = Batch(2, -55);
        var issue = Track(first);
        var initial = new HilIssueSource(Diagnose(first));
        var added = Assert.Single(initial.Preview([], default));
        Assert.Equal(HilIssueOutcome.New, added.Outcome);
        Assert.Equal(issue.Key, added.After!.Key);
        Assert.Null(added.Before);
        var same = Assert.Single(initial.Preview([issue], default));
        Assert.Equal(HilIssueOutcome.Blocked, same.Outcome);
        Assert.Contains("已记录的运行", same.Reason);

        var next = Batch(3, 51);
        var sparse = Diagnose(next);
        Assert.Empty(sparse.Findings);
        Assert.Equal(HilIssueOutcome.Blocked, Assert.Single(new HilIssueSource(sparse).Preview([issue], default)).Outcome);
        var withTarget = new HilIssueSource(next, sparse);
        var verified = Assert.Single(withTarget.Preview([issue], default)).After!;
        Assert.True(verified.Latest.FromSnapshot);
        Assert.Equal(HilIssueState.Verified, verified.State);
        var again = Assert.Single(new HilIssueSource(Batch(4, 49)).Preview([verified], default));
        Assert.Equal(HilIssueOutcome.StillClear, again.Outcome);
        Assert.Throws<InvalidDataException>(() => new HilIssueSource(Batch(3, 51), sparse));
        var falseHit = Batch(2, 51);
        falseHit.Runs[0] = falseHit.Runs[0] with { Id = first.Runs[0].Id };
        Assert.Throws<InvalidDataException>(() => new HilIssueSource(falseHit, initial.Report));
    }

    [Fact]
    public void Batch_rejects_ambiguous_cases_even_when_only_one_contains_the_expected_step()
    {
        var issue = Track(Batch(2, -40));
        var next = Batch(3, 51);
        var run = next.Runs[0];
        next.Runs[0] = run with { Cases = [.. run.Cases, run.Cases[0] with { Steps = [] }] };
        var row = Assert.Single(new HilIssueSource(next).Preview([issue], default));
        Assert.Equal(HilIssueOutcome.Blocked, row.Outcome);
        Assert.Null(row.After);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("overlap")]
    [InlineData("older")]
    [InlineData("scope")]
    [InlineData("inputs")]
    [InlineData("duplicate")]
    [InlineData("step")]
    [InlineData("port")]
    [InlineData("skipped")]
    [InlineData("missing")]
    [InlineData("hidden")]
    [InlineData("expected")]
    public void Rejects_stale_or_ambiguous_samples_without_altering_history(string problem)
    {
        var first = Batch(2, -45);
        var issue = Track(first);
        var next = Batch(3, 45, 46);
        var run = next.Runs[0];
        var test = run.Cases[0];
        var step = test.Steps[0];
        switch (problem)
        {
            case "id": next.Runs[1] = next.Runs[1] with { Id = first.Runs[0].Id }; break;
            case "overlap": next.Runs[0] = run with { CompletedUtc = Baseline.Runs[0].CompletedUtc }; break;
            case "older": next = Batch(1, 44); break;
            case "scope": next = next with { Scope = new string('E', 64) }; break;
            case "inputs": next.Runs[0] = run with { Fingerprint = new string('C', 64) }; break;
            case "duplicate": run.Cases[0] = test with { Steps = [step, step] }; break;
            case "step": test.Steps[0] = step with { Position = Pump with { Iteration = 5 } }; break;
            case "port": test.Steps[0] = step with { Position = Pump with { Port = "0x53" } }; break;
            case "skipped": test.Steps[0] = step with { Status = StepStatus.Skipped }; break;
            case "missing": run.Cases[0] = test with { Steps = [] }; break;
            case "hidden": test.Steps[0] = step with { Expected = HilReportText.Hidden }; break;
            case "expected": test.Steps[0] = step with { Expected = "different" }; break;
        }
        Assert.Throws<InvalidDataException>(() => issue.Verify(next));
        Assert.Single(issue.History);
    }
}
