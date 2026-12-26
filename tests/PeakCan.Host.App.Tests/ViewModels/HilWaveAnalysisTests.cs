using FluentAssertions;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.App.Services.HilHistory;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class HilWaveAnalysisTests
{
    private static HilWavePair Pair(HilSample[] failed, HilSample[] passed, long anchor = 0)
        => new("Speed", anchor, new(failed), new(passed));

    [Fact]
    public void Shared_boundaries_list_both_steps_and_keep_the_held_sample_timestamp()
    {
        var step = new HilReviewStep(1, null, null, TestCaseStepKind.AssertSignal, "speed",
            StepStatus.Passed, "bus-b", null, 5, null, "0", null, [], false);
        var pair = Pair([new(0, 0), new(30, 0)], [new(0, 0), new(10, 1), new(30, 0)]);
        pair = pair with
        {
            Failed = pair.Failed with
            {
                Steps = [new(step, 0, 10, false, false), new(step with { Index = 2 }, 10, 30, true, false)]
            }
        };
        var result = pair.Compare(HilWaveAlignment.Case, 0, 0, default);
        var evidence = new PeakCan.Host.App.ViewModels.HilWaveEvidence(result, result.Differences.Single().StartUs, "rpm");
        evidence.StepText.Should().Contain("2 个步骤共用边界").And.Contain("断言 1").And.Contain("断言 2");
        evidence.FailedUs.Should().Be(0);
        evidence.PassedUs.Should().Be(10);
    }

    [Theory]
    [InlineData(TestCaseStepKind.WaitForFrame, "timeout waiting for frame 0x100 (500ms)", "超时")]
    [InlineData(TestCaseStepKind.AssertResponseTime, "No response from 0x123 within 50ms", "超时")]
    [InlineData(TestCaseStepKind.AssertSignal, "TimeoutCounter=4", "断言")]
    [InlineData(TestCaseStepKind.SendFrame, "Send failed", "发送")]
    [InlineData(TestCaseStepKind.AssertResponseTime, "Response too slow: 40ms > 25ms", "响应")]
    [InlineData(TestCaseStepKind.ReadDid, "ReadDID 0x1234 failed: UDS response timeout", "超时")]
    public void Step_markers_distinguish_timeouts_from_assertions_and_late_responses(
        TestCaseStepKind kind, string message, string expected)
    {
        var step = new HilReviewStep(2, null, null, kind, "check", StepStatus.Failed,
            null, null, 42, null, "40", message, [], false);
        new HilWaveStep(step, 0, 100, true, false).Event.Should().Be(expected);
    }

    [Fact]
    public void Merges_unequal_sampling_times_and_compares_only_inside_shared_coverage()
    {
        var pair = Pair([new(0, 20), new(10, 10), new(20, 11), new(30, 10), new(60, 99)],
            [new(5, 20), new(15, 20), new(22, 10), new(40, 10)], 10);
        var result = pair.Compare(HilWaveAlignment.Case, 0, 1, default);
        result.MaxDelta.Should().Be(10);
        result.Differences.Should().Equal(new HilDifference(0, 12, 10));
        result.Failed.ValueAt(0).Should().Be(10);
        result.Passed.ValueAt(0).Should().Be(20);
        result.Passed.ValueAt(-6).Should().BeNull();
        result.Passed.ValueAt(31).Should().BeNull();
        pair.Compare(HilWaveAlignment.Case, 0, 10, default).Differences.Should().BeEmpty();
    }

    [Fact]
    public void Aligning_same_message_or_applying_a_signed_offset_never_changes_source_timestamps()
    {
        var pair = Pair([new(10, 1), new(20, 2), new(30, 3)], [new(90, 1), new(100, 2), new(110, 3)], 20);
        pair.Compare(HilWaveAlignment.Case, 0, 0, default).MaxDelta.Should().BeNull();
        var aligned = pair.Compare(HilWaveAlignment.Message, 0, 0, default);
        aligned.BaselineShiftUs.Should().Be(-80);
        aligned.MaxDelta.Should().Be(0);
        aligned.Differences.Should().BeEmpty();
        pair.Compare(HilWaveAlignment.Case, -80, 0, default).MaxDelta.Should().Be(0);
        pair.Compare(HilWaveAlignment.Message, 5, 0, default).Passed.ValueAt(0).Should().Be(1);
        pair.Passed.First.Should().Be(90);
    }

    [Fact]
    public void Missing_samples_and_conflicting_duplicates_split_the_highlight_instead_of_creating_values()
    {
        var series = HilWaveReader.Normalize([new(0, 10), new(1000, 10), new(1000, 11),
            new(2000, 10), new(7000, 9), new(8000, 0)], 1, default);
        series.ValueAt(1000).Should().BeNull();
        series.ValueAt(5000).Should().BeNull();
        var result = new HilWavePair("A", 0, series, new([new(0, 0), new(8000, 0)]))
            .Compare(HilWaveAlignment.Case, 0, 0, default);
        result.Differences.Should().Equal(new HilDifference(0, 1000, 10),
            new HilDifference(2000, 5000, 10), new HilDifference(7000, 8000, 9));
    }

    [Fact]
    public void Difference_on_last_sample_is_an_instant_not_an_invented_duration()
    {
        var result = Pair([new(0, 5), new(20, 9)], [new(0, 5), new(30, 5)])
            .Compare(HilWaveAlignment.Case, 0, 0, default);
        result.Differences.Should().Equal(new HilDifference(20, 20, 4));
    }
}
