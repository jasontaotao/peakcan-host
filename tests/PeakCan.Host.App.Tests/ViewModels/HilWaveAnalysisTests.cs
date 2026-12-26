using FluentAssertions;
using PeakCan.Host.App.Services.HilHistory;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class HilWaveAnalysisTests
{
    private static HilWavePair Pair(HilSample[] failed, HilSample[] passed, long anchor = 0)
        => new("Speed", anchor, new(failed), new(passed));

    [Fact]
    public void Merges_unequal_sampling_times_and_compares_only_inside_shared_coverage()
    {
        var pair = Pair([new(0, 20), new(10, 10), new(20, 11), new(30, 10), new(60, 99)],
            [new(5, 20), new(15, 20), new(22, 10), new(40, 10)], 10);
        var result = pair.Compare(false, 0, 1, default);
        result.MaxDelta.Should().Be(10);
        result.Differences.Should().Equal(new HilDifference(0, 12, 10));
        result.Failed.ValueAt(0).Should().Be(10);
        result.Passed.ValueAt(0).Should().Be(20);
        result.Passed.ValueAt(-6).Should().BeNull();
        result.Passed.ValueAt(31).Should().BeNull();
        pair.Compare(false, 0, 10, default).Differences.Should().BeEmpty();
    }

    [Fact]
    public void Aligning_same_message_or_applying_a_signed_offset_never_changes_source_timestamps()
    {
        var pair = Pair([new(10, 1), new(20, 2), new(30, 3)], [new(90, 1), new(100, 2), new(110, 3)], 20);
        pair.Compare(false, 0, 0, default).MaxDelta.Should().BeNull();
        var aligned = pair.Compare(true, 0, 0, default);
        aligned.BaselineShiftUs.Should().Be(-80);
        aligned.MaxDelta.Should().Be(0);
        aligned.Differences.Should().BeEmpty();
        pair.Compare(false, -80, 0, default).MaxDelta.Should().Be(0);
        pair.Compare(true, 5, 0, default).Passed.ValueAt(0).Should().Be(1);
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
            .Compare(false, 0, 0, default);
        result.Differences.Should().Equal(new HilDifference(0, 1000, 10),
            new HilDifference(2000, 5000, 10), new HilDifference(7000, 8000, 9));
    }

    [Fact]
    public void Difference_on_last_sample_is_an_instant_not_an_invented_duration()
    {
        var result = Pair([new(0, 5), new(20, 9)], [new(0, 5), new(30, 5)])
            .Compare(false, 0, 0, default);
        result.Differences.Should().Equal(new HilDifference(20, 20, 4));
    }
}
