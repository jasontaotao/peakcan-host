using FluentAssertions;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Tests.TestKit;
using PeakCan.Host.App.ViewModels;
using System.IO;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// <see cref="SignalChartViewModel"/> owns the real-time OxyPlot chart
/// for the Signal tab. Tests exercise AddSignal / RemoveSignal /
/// AppendSample / DrainBufferForTest / Reset — all run inline (no
/// <c>Application</c>, no <c>DispatcherTimer</c>).
/// </summary>
public class SignalChartViewModelTests
{
    private static SignalRowKey K(string message, string signal) => TestSignalKeys.Key(message, signal);

    [Fact]
    public void Default_PlotModel_Has_TimeAxis_And_ValueAxis()
    {
        var vm = new SignalChartViewModel();

        vm.PlotModel.Should().NotBeNull();
        vm.PlotModel.Axes.Should().HaveCount(2);
        vm.PlotModel.Axes[0].Should().BeOfType<LinearAxis>()
            .Which.Position.Should().Be(AxisPosition.Bottom);
        vm.PlotModel.Axes[1].Should().BeOfType<LinearAxis>()
            .Which.Position.Should().Be(AxisPosition.Left);
    }

    [Fact]
    public void Default_HasSignals_Is_False()
    {
        var vm = new SignalChartViewModel();
        vm.HasSignals.Should().BeFalse();
        vm.SignalCount.Should().Be(0);
    }

    [Fact]
    public void AddSignal_Creates_LineSeries_With_Palette_Color()
    {
        var vm = new SignalChartViewModel();

        vm.AddSignal(K("M1", "Speed"), "Speed");

        vm.PlotModel.Series.Should().HaveCount(1);
        vm.PlotModel.Series[0].Should().BeAssignableTo<LineSeries>();
        ((LineSeries)vm.PlotModel.Series[0]).Title.Should().Be("Speed");
    }

    [Fact]
    public void AddSignal_Series_Added_To_PlotModel()
    {
        var vm = new SignalChartViewModel();

        vm.AddSignal(K("M1", "Speed"), "Speed");
        vm.AddSignal(K("M1", "Rpm"), "Rpm");

        vm.PlotModel.Series.Should().HaveCount(2);
        vm.HasSignals.Should().BeTrue();
        vm.SignalCount.Should().Be(2);
    }

    [Fact]
    public void AddSignal_Duplicate_Key_Is_NoOp()
    {
        var vm = new SignalChartViewModel();

        vm.AddSignal(K("M1", "Speed"), "Speed");
        vm.AddSignal(K("M1", "Speed"), "Speed");

        vm.PlotModel.Series.Should().HaveCount(1);
        vm.SignalCount.Should().Be(1);
    }

    [Fact]
    public void AddSignal_Distinct_Keys_Get_Different_Colors()
    {
        var vm = new SignalChartViewModel();

        vm.AddSignal(K("M1", "Speed"), "Speed");
        vm.AddSignal(K("M1", "Rpm"), "Rpm");

        var c0 = ((LineSeries)vm.PlotModel.Series[0]).Color;
        var c1 = ((LineSeries)vm.PlotModel.Series[1]).Color;
        c0.Should().NotBe(c1);
    }

    [Fact]
    public void RemoveSignal_Removes_LineSeries_From_PlotModel()
    {
        var vm = new SignalChartViewModel();
        vm.AddSignal(K("M1", "Speed"), "Speed");
        vm.AddSignal(K("M1", "Rpm"), "Rpm");

        vm.RemoveSignal(K("M1", "Speed"));

        vm.PlotModel.Series.Should().HaveCount(1);
        vm.SignalCount.Should().Be(1);
        ((LineSeries)vm.PlotModel.Series[0]).Title.Should().Be("Rpm");
    }

    [Fact]
    public void RemoveSignal_Unknown_Key_Does_Not_Throw()
    {
        var vm = new SignalChartViewModel();

        var act = () => vm.RemoveSignal(K("NoSuch", "Signal"));

        act.Should().NotThrow();
        vm.PlotModel.Series.Should().BeEmpty();
    }

    [Fact]
    public void RemoveSignal_Last_Signal_Resets_HasSignals()
    {
        var vm = new SignalChartViewModel();
        vm.AddSignal(K("M1", "Speed"), "Speed");

        vm.RemoveSignal(K("M1", "Speed"));

        vm.HasSignals.Should().BeFalse();
        vm.SignalCount.Should().Be(0);
    }

    [Fact]
    public void AppendSample_For_Selected_Signal_Buffers_Point()
    {
        var vm = new SignalChartViewModel();
        vm.AddSignal(K("M1", "Speed"), "Speed");

        vm.AppendSample(K("M1", "Speed"), 42.0, 1_000_000UL);
        vm.DrainBufferForTest();

        var series = (LineSeries)vm.PlotModel.Series[0];
        series.Points.Should().HaveCount(1);
        series.Points[0].Y.Should().Be(42.0);
    }

    [Fact]
    public void AppendSample_For_Unselected_Signal_Is_NoOp()
    {
        var vm = new SignalChartViewModel();
        vm.AddSignal(K("M1", "Speed"), "Speed");

        vm.AppendSample(K("M1", "Rpm"), 3000.0, 1_000_000UL);
        vm.DrainBufferForTest();

        var series = (LineSeries)vm.PlotModel.Series[0];
        series.Points.Should().BeEmpty("Rpm is not charted");
    }

    [Fact]
    public void AppendSample_Multiple_Signals_Independent_Buffers()
    {
        var vm = new SignalChartViewModel();
        vm.AddSignal(K("M1", "Speed"), "Speed");
        vm.AddSignal(K("M1", "Rpm"), "Rpm");

        vm.AppendSample(K("M1", "Speed"), 100.0, 1_000_000UL);
        vm.AppendSample(K("M1", "Rpm"), 3000.0, 1_000_000UL);
        vm.DrainBufferForTest();

        var speed = (LineSeries)vm.PlotModel.Series[0];
        var rpm = (LineSeries)vm.PlotModel.Series[1];
        speed.Points.Should().HaveCount(1);
        rpm.Points.Should().HaveCount(1);
        speed.Points[0].Y.Should().Be(100.0);
        rpm.Points[0].Y.Should().Be(3000.0);
    }

    [Fact]
    public void AppendSample_Relative_Time_Uses_First_Sample_As_T0()
    {
        var vm = new SignalChartViewModel();
        vm.AddSignal(K("M1", "Speed"), "Speed");

        vm.AppendSample(K("M1", "Speed"), 10.0, 1_000_000UL);   // t0 = 1s
        vm.AppendSample(K("M1", "Speed"), 20.0, 2_000_000UL);   // t = 2s → relative 1s
        vm.DrainBufferForTest();

        var series = (LineSeries)vm.PlotModel.Series[0];
        series.Points.Should().HaveCount(2);
        series.Points[0].X.Should().Be(0.0);
        series.Points[1].X.Should().Be(1.0, "relative to t0=1s");
        series.Points[1].Y.Should().Be(20.0);
    }

    [Fact]
    public void Chart_Keeps_Filled_Circles_For_Single_And_Multiple_Samples()
    {
        var vm = new SignalChartViewModel();
        var key = K("M1", "Speed");
        vm.AddSignal(key, "Speed");
        var series = (LineSeries)vm.PlotModel.Series.Single();
        vm.PlotModel.Legends.Should().ContainSingle();
        vm.AppendSample(key, 5, 0);
        vm.DrainBufferForTest();
        series.MarkerType.Should().Be(MarkerType.Circle);
        vm.AppendSample(key, 5, 1_000_000);
        vm.AppendSample(key, 9, 2_000_000);
        vm.AppendSample(key, 9, 3_000_000);
        vm.DrainBufferForTest();
        series.MarkerType.Should().Be(MarkerType.Circle);
        series.MarkerSize.Should().Be(3);
        series.MarkerFill.Should().Be(series.Color);
        series.StrokeThickness.Should().Be(1.5);
        series.InterpolationAlgorithm.Should().BeNull();
        series.Decimator.Should().BeNull();
        series.Points.Should().Equal(new DataPoint(0, 5), new DataPoint(1, 5),
            new DataPoint(2, 9), new DataPoint(3, 9));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(4, 2)]
    [InlineData(9, 3)]
    public void Redraw_Is_Bounded_And_Flushes_Final_Batch_When_Idle(int count, int interval)
    {
        var vm = new SignalChartViewModel();
        for (int i = 0; i < count; i++) vm.AddSignal(K("M1", $"S{i}"), $"S{i}");
        vm.ShouldRedraw(true, false).Should().BeFalse();
        vm.ShouldRedraw(false, true).Should().BeFalse();
        for (int i = 0; i < 12; i++)
            vm.ShouldRedraw(true, true).Should().Be(i % interval == 0);
        vm.ShouldRedraw(false, true).Should().Be(interval > 1, "末批必须在冷却结束后补画一次");
        for (int i = 0; i < 5; i++)
            vm.ShouldRedraw(false, true).Should().BeFalse();
        vm.Reset();
    }

    [Fact]
    public void Slow_Render_Delays_Only_Redraw_And_Flushes_Last_Batch()
    {
        var vm = new SignalChartViewModel();
        vm.AddSignal(K("M1", "Speed"), "Speed");
        vm.ShouldRedraw(true, true, 70).Should().BeTrue();
        vm.ShouldRedraw(true, true, 70).Should().BeFalse();
        for (var i = 0; i < 4; i++) vm.ShouldRedraw(false, true).Should().BeFalse();
        vm.ShouldRedraw(false, true, 2).Should().BeTrue();
        vm.ShouldRedraw(true, true, 2).Should().BeTrue();
        vm.ShouldRedraw(false, true).Should().BeFalse();
    }

    [Fact]
    public void Chart_Uses_Earliest_Time_Across_Signals_And_Ignores_Late_Frames()
    {
        var vm = new SignalChartViewModel();
        var a = K("M1", "Speed");
        var b = K("M2", "Rpm");
        vm.AddSignal(a, "Speed");
        vm.AddSignal(b, "Rpm");
        vm.AppendSample(a, 5, 36_000_000);
        vm.AppendSample(b, 1, 1_000_000);
        vm.DrainBufferForTest();
        vm.AppendSample(a, 9, 999_999);
        vm.AppendSample(b, 2, 2_000_000);
        vm.DrainBufferForTest();
        ((LineSeries)vm.PlotModel.Series[0]).Points.Should().ContainSingle().Which.X.Should().Be(35);
        ((LineSeries)vm.PlotModel.Series[1]).Points.Select(p => p.X).Should().Equal(0, 1);
        vm.PlotModel.Axes[0].Minimum.Should().Be(5);
        vm.PlotModel.Axes[0].Maximum.Should().Be(35);
    }

    [Fact]
    public void Chart_Preserves_Trough_Then_Peak_And_Discards_Pending_On_Deselect()
    {
        var vm = new SignalChartViewModel();
        var key = K("M1", "Speed");
        vm.AddSignal(key, "Speed");
        vm.AppendSample(key, 100, 1);
        vm.RemoveSignal(key);
        vm.AddSignal(key, "Speed");
        vm.AppendSample(key, 4, 10);
        vm.AppendSample(key, 1, 11);
        vm.AppendSample(key, 3, 12);
        vm.AppendSample(key, 8, 13);
        vm.AppendSample(key, 2, 14);
        vm.DrainBufferForTest();
        var series = (LineSeries)vm.PlotModel.Series.Single();
        series.Points.Select(p => p.Y).Should().Equal(4, 1, 8, 2);
        series.Points[0].X.Should().Be(0);
    }

    [Fact]
    public void DrainBuffer_Clears_Buffer()
    {
        var vm = new SignalChartViewModel();
        vm.AddSignal(K("M1", "Speed"), "Speed");

        vm.AppendSample(K("M1", "Speed"), 10.0, 1_000_000UL);
        vm.DrainBufferForTest();

        // Second drain with no new samples should not add points.
        vm.DrainBufferForTest();

        var series = (LineSeries)vm.PlotModel.Series[0];
        series.Points.Should().HaveCount(1);
    }

    [Fact]
    public void DrainBuffer_Multiple_Ticks_Accumulate_Points()
    {
        var vm = new SignalChartViewModel();
        vm.AddSignal(K("M1", "Speed"), "Speed");

        vm.AppendSample(K("M1", "Speed"), 10.0, 1_000_000UL);
        vm.DrainBufferForTest();

        vm.AppendSample(K("M1", "Speed"), 20.0, 2_000_000UL);
        vm.DrainBufferForTest();

        var series = (LineSeries)vm.PlotModel.Series[0];
        series.Points.Should().HaveCount(2);
        series.Points[0].Y.Should().Be(10.0);
        series.Points[1].Y.Should().Be(20.0);
    }

    [Fact]
    public void DrainBuffer_Trims_Series_To_MaxPoints()
    {
        var vm = new SignalChartViewModel();
        vm.AddSignal(K("M1", "Speed"), "Speed");

        for (ulong i = 0; i < (ulong)(SignalChartViewModel.MaxPointsPerSeries + 1); i++)
        {
            vm.AppendSample(K("M1", "Speed"), i, i * 1000UL);
            vm.DrainBufferForTest();
        }

        var series = (LineSeries)vm.PlotModel.Series[0];
        series.Points.Should().HaveCount(SignalChartViewModel.MaxPointsPerSeries);
        // Oldest point removed; newest retained.
        series.Points[^1].Y.Should().Be(SignalChartViewModel.MaxPointsPerSeries);
    }

    [Fact]
    public void Reset_Clears_All_Series_And_Buffers()
    {
        var vm = new SignalChartViewModel();
        vm.AddSignal(K("M1", "Speed"), "Speed");
        vm.AddSignal(K("M1", "Rpm"), "Rpm");
        vm.AppendSample(K("M1", "Speed"), 10.0, 1_000_000UL);
        vm.AppendSample(K("M1", "Rpm"), 3000.0, 1_000_000UL);

        vm.Reset();

        vm.PlotModel.Series.Should().BeEmpty();
        vm.HasSignals.Should().BeFalse();
        vm.SignalCount.Should().Be(0);
    }

    [Fact]
    public void Reset_Allows_ReAdding_Signal()
    {
        var vm = new SignalChartViewModel();
        vm.AddSignal(K("M1", "Speed"), "Speed");
        vm.AppendSample(K("M1", "Speed"), 10.0, 1_000_000UL);
        vm.DrainBufferForTest();

        vm.Reset();
        vm.AddSignal(K("M1", "Speed"), "Speed");
        vm.AppendSample(K("M1", "Speed"), 99.0, 5_000_000UL);
        vm.DrainBufferForTest();

        var series = (LineSeries)vm.PlotModel.Series[0];
        series.Points.Should().HaveCount(1);
        series.Points[0].Y.Should().Be(99.0);
    }

    [Fact]
    public void RemoveSignal_Then_Append_Is_NoOp()
    {
        var vm = new SignalChartViewModel();
        vm.AddSignal(K("M1", "Speed"), "Speed");
        vm.RemoveSignal(K("M1", "Speed"));

        vm.AppendSample(K("M1", "Speed"), 10.0, 1_000_000UL);
        vm.DrainBufferForTest();

        vm.PlotModel.Series.Should().BeEmpty();
    }

    // --- v0.8.1: statistics and export tests ---

    [Fact]
    public void GetStatistics_Empty_Chart_Returns_Empty()
    {
        var vm = new SignalChartViewModel();
        vm.GetStatistics().Should().BeEmpty();
    }

    [Fact]
    public void GetStatistics_Returns_Min_Max_Avg_Count()
    {
        var vm = new SignalChartViewModel();
        vm.AddSignal(K("M1", "Speed"), "Speed");

        vm.AppendSample(K("M1", "Speed"), 10.0, 1_000_000UL);
        vm.DrainBufferForTest();
        vm.AppendSample(K("M1", "Speed"), 20.0, 2_000_000UL);
        vm.DrainBufferForTest();
        vm.AppendSample(K("M1", "Speed"), 30.0, 3_000_000UL);
        vm.DrainBufferForTest();

        var stats = vm.GetStatistics();
        stats.Should().HaveCount(1);
        stats[0].Key.Should().Be(K("M1", "Speed"));
        stats[0].DisplayName.Should().Be("Speed");
        stats[0].Min.Should().Be(10.0);
        stats[0].Max.Should().Be(30.0);
        stats[0].Average.Should().Be(20.0);
        stats[0].SampleCount.Should().Be(3);
    }

    [Fact]
    public void GetStatistics_Multiple_Signals_Independent()
    {
        var vm = new SignalChartViewModel();
        vm.AddSignal(K("M1", "Speed"), "Speed");
        vm.AddSignal(K("M1", "Rpm"), "Rpm");

        vm.AppendSample(K("M1", "Speed"), 100.0, 1_000_000UL);
        vm.AppendSample(K("M1", "Rpm"), 3000.0, 1_000_000UL);
        vm.DrainBufferForTest();

        var stats = vm.GetStatistics();
        stats.Should().HaveCount(2);
        stats.Should().Contain(s => s.Key == K("M1", "Speed") && s.Min == 100.0);
        stats.Should().Contain(s => s.Key == K("M1", "Rpm") && s.Min == 3000.0);
    }

    [Fact]
    public void ExportToCsv_Creates_File_With_Header_And_Data()
    {
        var vm = new SignalChartViewModel();
        vm.AddSignal(K("M1", "Speed"), "Speed");

        vm.AppendSample(K("M1", "Speed"), 10.0, 1_000_000UL);
        vm.DrainBufferForTest();
        vm.AppendSample(K("M1", "Speed"), 20.0, 2_000_000UL);
        vm.DrainBufferForTest();

        var path = Path.Combine(Path.GetTempPath(), $"peakcan_test_{Guid.NewGuid():N}.csv");
        try
        {
            vm.ExportToCsv(path);

            File.Exists(path).Should().BeTrue();
            var lines = File.ReadAllLines(path);
            lines.Should().HaveCount(3); // header + 2 data rows
            lines[0].Should().StartWith("Time (s),Speed");
            lines[1].Should().Contain("10");
            lines[2].Should().Contain("20");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ExportToCsv_Empty_Chart_Creates_Nothing()
    {
        var vm = new SignalChartViewModel();
        var path = Path.Combine(Path.GetTempPath(), $"peakcan_test_{Guid.NewGuid():N}.csv");

        vm.ExportToCsv(path);

        File.Exists(path).Should().BeFalse("no signals = no file written");
    }

    [Fact]
    public void Two_Channels_Same_Signal_Are_Independent_Series()
    {
        var vm = new SignalChartViewModel();
        var a = new SignalRowKey(new ChannelId(0x51), "M1", "Speed", false);
        var b = new SignalRowKey(new ChannelId(0x52), "M1", "Speed", false);

        vm.AddSignal(a, "Speed (USB1)");
        vm.AddSignal(b, "Speed (USB2)");
        vm.AppendSample(a, 16, 1_000_000UL);
        vm.AppendSample(b, 32, 1_000_000UL);
        vm.DrainBufferForTest();

        vm.SignalCount.Should().Be(2);
        var stats = vm.GetStatistics();
        stats.Should().ContainSingle(s => s.Key == a && s.DisplayName == "Speed (USB1)" && s.Min == 16);
        stats.Should().ContainSingle(s => s.Key == b && s.DisplayName == "Speed (USB2)" && s.Min == 32);
    }

    [Fact]
    public void ExportToCsv_Writes_One_Column_Per_Channel_Series()
    {
        var vm = new SignalChartViewModel();
        var a = new SignalRowKey(new ChannelId(0x51), "M1", "Speed", false);
        var b = new SignalRowKey(new ChannelId(0x52), "M1", "Speed", false);
        vm.AddSignal(a, "Speed (USB1)");
        vm.AddSignal(b, "Speed (USB2)");
        vm.AppendSample(a, 16, 1_000_000UL);
        vm.AppendSample(b, 32, 1_000_000UL);
        vm.DrainBufferForTest();
        var path = Path.Combine(Path.GetTempPath(), $"chart-{Guid.NewGuid():N}.csv");
        try
        {
            vm.ExportToCsv(path);
            var header = File.ReadAllLines(path)[0];
            header.Should().Contain("Speed (USB1)").And.Contain("Speed (USB2)");
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }
}
