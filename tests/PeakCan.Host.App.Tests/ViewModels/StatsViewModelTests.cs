using FluentAssertions;
using OxyPlot;
using OxyPlot.Legends;
using PeakCan.HIL.Core;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.Infrastructure.Statistics;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// Task 17: <see cref="StatsViewModel"/> owns the rolling-window chart
/// for the Stats tab. The constructor pre-fills the empty rolling
/// windows with zeros so the chart renders a stable axis range on
/// first render, and <see cref="StatsViewModel.Push"/> appends a new
/// <see cref="BusStatistics"/> sample, refreshing the totals and
/// trimming the window to <c>MaxPoints</c>.
/// <para>
/// <b>Concurrency model:</b> <see cref="StatsViewModel.Push"/> decodes
/// on the calling thread (the timer thread of <see cref="Services.StatisticsService"/>)
/// and marshals the <c>ObservableCollection</c> mutations to the WPF UI
/// thread via <c>Dispatcher.InvokeAsync</c>. The non-STA tests below
/// run on xunit's MTA thread with no <c>Application</c> instance, so
/// the dispatcher is null and the mutations run inline — the test
/// observes the post-state directly. The full dispatcher hop is
/// exercised in production by the WPF smoke run (Task 20).
/// </para>
/// <para>
/// <b>v1.2.1 PATCH (Task 5):</b> the ctor calls
/// <see cref="LeakedApplicationReset.CleanupLeakedApplication"/> to null
/// out any leaked <see cref="System.Windows.Application.Current"/> from a
/// sibling test class. Without this, the inline path inside
/// <see cref="StatsViewModel.Push"/> would route through
/// <c>Dispatcher.InvokeAsync</c> on a dead dispatcher and
/// <c>TotalFrames</c> would stay 0.
/// </para>
/// </summary>
public class StatsViewModelTests
{
    // v1.2.1 PATCH Task 5: defensive cleanup of leaked Application.Current
    // before each test (ctor runs once per test instance in xUnit).
    public StatsViewModelTests() => LeakedApplicationReset.CleanupLeakedApplication();

    private static BusStatistics MakeSnap(long total = 0, long errors = 0,
                                          double fps = 0.0, long bytes = 0,
                                          double bps = 0.0, double load = 0.0)
        => new(total, errors, fps, bytes, bps, load);

    [Fact]
    public void Default_State_Has_PreFilled_Empty_Series_And_Zero_Totals()
    {
        // The rolling window is pre-filled with 60 zeros so the chart
        // has a stable X axis (0..60) before the first 1 Hz tick. This
        // is an MVP shortcut — without it, the chart shows no axis
        // until the first tick arrives 1 s after start.
        var vm = new StatsViewModel();
        vm.FpsSeries.Should().HaveCount(60, "the rolling window is pre-filled to MaxPoints=60");
        vm.LoadSeries.Should().HaveCount(60);
        vm.FpsSeries.Should().AllBeEquivalentTo(0.0);
        vm.LoadSeries.Should().AllBeEquivalentTo(0.0);
        vm.TotalFrames.Should().Be(0);
        vm.ErrorFrames.Should().Be(0);
    }

    [Fact]
    public void Default_PlotModel_Has_Two_LineSeries_And_Two_Axes()
    {
        // The chart wiring must include both series (FPS, load) so
        // the legend and Y axis values are populated on first render.
        var vm = new StatsViewModel();
        vm.PlotModel.Should().NotBeNull();
        vm.PlotModel.Series.Should().HaveCount(2,
            "two LineSeries are constructed: frames/sec + bus load %");
        vm.PlotModel.Axes.Should().HaveCount(2,
            "two LinearAxis: bottom sample index + left value scale");
    }

    [Fact]
    public void Push_Updates_TotalFrames_And_ErrorFrames()
    {
        var vm = new StatsViewModel();
        vm.Push(MakeSnap(total: 12345, errors: 42, fps: 100, load: 25));

        vm.TotalFrames.Should().Be(12345);
        vm.ErrorFrames.Should().Be(42);
    }

    [Fact]
    public void Push_Appends_New_Sample_To_FpsSeries_And_LoadSeries()
    {
        var vm = new StatsViewModel();
        vm.Push(MakeSnap(fps: 250, load: 12.5));

        // Series was 60 zeros; after one push it should be 60 zeros
        // with the latest value at the tail.
        vm.FpsSeries.Should().HaveCount(60);
        vm.FpsSeries[^1].Should().Be(250.0);
        vm.LoadSeries[^1].Should().Be(12.5);
    }

    [Fact]
    public void Push_Trims_Series_To_MaxPoints_After_Many_Samples()
    {
        // 65 pushes should keep the rolling window at exactly 60
        // samples; the oldest 5 samples are dropped from the head.
        var vm = new StatsViewModel();
        for (var i = 0; i < 65; i++)
        {
            vm.Push(MakeSnap(fps: i, load: i));
        }

        vm.FpsSeries.Should().HaveCount(60);
        vm.LoadSeries.Should().HaveCount(60);
        // The latest sample is the 65th (i=64).
        vm.FpsSeries[^1].Should().Be(64.0);
        // The oldest retained sample is the 5th (i=5).
        vm.FpsSeries[0].Should().Be(5.0);
    }

    [Fact]
    public void Push_Does_Not_Throw_When_Series_Empty()
    {
        // Edge case: the pre-filled series keeps count at 60; Push
        // must not assume any minimum size. Already covered by the
        // 65-push trim test, but added here as a contract for future
        // refactors that may drop the pre-fill.
        var vm = new StatsViewModel();
        var act = () => vm.Push(MakeSnap(fps: 1, load: 1));
        act.Should().NotThrow();
    }

    [Fact]
    public void Push_Without_Application_Dispatcher_Runs_Inline()
    {
        // The dispatcher-marshalled production path is not testable
        // here (no Application), but the inline fallback must work
        // for xunit to observe the post-state.
        var vm = new StatsViewModel();
        vm.Push(MakeSnap(total: 100, fps: 50, load: 10));
        // No exception + totals updated = inline path worked.
        vm.TotalFrames.Should().Be(100);
        vm.FpsSeries[^1].Should().Be(50.0);
    }

    [Fact]
    public void Apply_Increments_InvalidatePlotCallCount()
    {
        // v1.2.10 PATCH: v1.2.9 fixed the X-index collapse but missed
        // PlotModel.InvalidatePlot(updateData: true) at the end of
        // Apply. OxyPlot 2.2.0 WPF does NOT auto-redraw on a manual
        // LineSeries.Points.Clear+Add, so the chart stays frozen on
        // the first render even though new samples stream in. The
        // Updated event is a no-op from InvalidatePlot without an
        // attached IPlotView, so we use a deterministic internal
        // counter — mirrors the project's existing test-hook pattern
        // (SignalViewModel.FilterRebuildCount / DrainCount).
        var vm = new StatsViewModel();
        Assert.Equal(0, vm.InvalidatePlotCallCount);

        // Inline Apply path: test context has no Application, so
        // RunOnUiPost falls through to the synchronous Action invoke.
        vm.Push(MakeSnap(total: 1, errors: 0, fps: 100.0, bytes: 0, bps: 0, load: 5.0));

        Assert.True(vm.InvalidatePlotCallCount >= 1,
            $"Expected Apply to call InvalidatePlot at least once; got {vm.InvalidatePlotCallCount}.");
    }

    [Fact]
    public void Constructor_Adds_Legend_To_PlotModel()
    {
        // Arrange + Act
        var vm = new StatsViewModel();

        // Assert
        Assert.NotEmpty(vm.PlotModel.Legends);
        var legend = vm.PlotModel.Legends[0];
        Assert.Equal(LegendPlacement.Outside, legend.LegendPlacement);
    }

    private static ChannelStatsSample Sample(
        ushort handle,
        string? label = null,
        long generation = 1,
        long total = 0,
        long errors = 0,
        double fps = 0.0,
        double load = 0.0)
        => new(
            new ChannelId(handle),
            label ?? new ChannelId(handle).ToString(),
            generation,
            MakeSnap(total: total, errors: errors, fps: fps, load: load));

    [Fact]
    public void PushChannels_Creates_PerChannel_Rows_Sorted_And_Selects_First()
    {
        var vm = new StatsViewModel();

        vm.PushChannels(
        [
            Sample(0x52, "bus-b", total: 20, errors: 2, fps: 30, load: 4.5),
            Sample(0x51, "bus-a", total: 10, errors: 1, fps: 20, load: 3.0),
        ]);

        vm.Channels.Select(c => c.Channel.Handle).Should().Equal((ushort)0x51, (ushort)0x52);
        vm.SelectedChannel.Should().BeSameAs(vm.Channels[0]);
        vm.Channels[0].Label.Should().Be("bus-a");
        vm.Channels[0].TotalFrames.Should().Be(10);
        vm.Channels[0].ErrorFrames.Should().Be(1);
        vm.Channels[0].FramesPerSecond.Should().Be(20.0);
        vm.Channels[0].BusLoadPercent.Should().Be(3.0);
        vm.Channels[1].Label.Should().Be("bus-b");
        vm.Channels[1].TotalFrames.Should().Be(20);
        vm.Channels[1].ErrorFrames.Should().Be(2);
        vm.Channels[1].BusLoadPercent.Should().Be(4.5);
        vm.TotalFrames.Should().Be(10, "兼容属性反映当前选中通道");
        vm.ErrorFrames.Should().Be(1);
        vm.FpsSeries.Should().HaveCount(60);
        vm.FpsSeries[^1].Should().Be(20.0);
        vm.LoadSeries[^1].Should().Be(3.0);
    }

    [Fact]
    public void Selecting_Channel_Shows_That_Channels_History_And_Live_Values()
    {
        var vm = new StatsViewModel();
        vm.PushChannels(
        [
            Sample(0x51, "bus-a", total: 10, fps: 10, load: 1.0),
            Sample(0x52, "bus-b", total: 20, fps: 20, load: 2.0),
        ]);
        vm.PushChannels(
        [
            Sample(0x51, "bus-a", total: 11, fps: 11, load: 1.1),
            Sample(0x52, "bus-b", total: 22, fps: 22, load: 2.2),
        ]);

        vm.SelectedChannel = vm.Channels[1];

        vm.FpsSeries[^1].Should().Be(22.0);
        vm.FpsSeries[^2].Should().Be(20.0);
        vm.LoadSeries[^1].Should().BeApproximately(2.2, 1e-9);
        vm.TotalFrames.Should().Be(22);

        vm.SelectedChannel = vm.Channels[0];

        vm.FpsSeries[^1].Should().Be(11.0, "未选中期间第一通道的历史仍持续累积");
        vm.FpsSeries[^2].Should().Be(10.0);
        vm.TotalFrames.Should().Be(11);
        vm.LoadSeries[^1].Should().BeApproximately(1.1, 1e-9);
    }

    [Fact]
    public void PushChannels_Removes_Disconnected_Channel_And_Reselects()
    {
        var vm = new StatsViewModel();
        vm.PushChannels([Sample(0x51, "bus-a", fps: 10), Sample(0x52, "bus-b", fps: 20)]);
        vm.SelectedChannel = vm.Channels[0];

        vm.PushChannels([Sample(0x52, "bus-b", fps: 5, total: 3)]);

        vm.Channels.Should().ContainSingle();
        vm.Channels[0].Channel.Handle.Should().Be((ushort)0x52);
        vm.SelectedChannel.Should().BeSameAs(vm.Channels[0]);
        vm.FpsSeries[^1].Should().Be(5.0);
        vm.TotalFrames.Should().Be(3);
    }

    [Fact]
    public void PushChannels_When_All_Channels_Gone_Returns_To_Empty_State()
    {
        var vm = new StatsViewModel();
        vm.PushChannels([Sample(0x51, "bus-a", total: 7, errors: 2, fps: 10, load: 5)]);

        vm.PushChannels(Array.Empty<ChannelStatsSample>());

        vm.Channels.Should().BeEmpty();
        vm.SelectedChannel.Should().BeNull();
        vm.TotalFrames.Should().Be(0);
        vm.ErrorFrames.Should().Be(0);
        vm.FpsSeries.Should().HaveCount(60).And.AllBeEquivalentTo(0.0);
        vm.LoadSeries.Should().HaveCount(60).And.AllBeEquivalentTo(0.0);
    }

    [Fact]
    public void PushChannels_Clears_History_When_Channel_Generation_Changes()
    {
        var vm = new StatsViewModel();
        vm.PushChannels([Sample(0x51, "bus-a", generation: 1, total: 9, fps: 100, load: 50)]);

        vm.PushChannels([Sample(0x51, "bus-a", generation: 2, total: 1, fps: 7, load: 1)]);

        vm.Channels.Should().ContainSingle();
        vm.Channels[0].TotalFrames.Should().Be(1);
        vm.FpsSeries[^1].Should().Be(7.0);
        vm.FpsSeries[^2].Should().Be(0.0, "重连后的新代际不得残留上一轮连接的曲线");
        vm.LoadSeries[^1].Should().Be(1.0);
        vm.LoadSeries[^2].Should().Be(0.0);
    }
}
