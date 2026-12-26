using System.Windows;
using System.Windows.Threading;
using FluentAssertions;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using ScottPlot;
using ScottPlot.Plottables;

namespace PeakCan.Host.App.Tests.Views;

[Collection(WpfAppTestCollection.Name)]
public sealed class TraceOverlayTests
{
    private static TraceChartSeries MakeSeries(string name, double[] xs, double[] ys, bool complete = true)
    {
        var source = new ProgressiveScatterSource();
        for (var i = 0; i < xs.Length; i++) source.AddPoint(xs[i], ys[i]);
        if (complete) source.MarkCompleted();
        return new TraceChartSeries(name, name, "V", Colors.Red, null, xs, [],
            double.NaN, double.NaN, false, false, ProgressiveSource: source);
    }

    [Fact]
    public void Common_Range_Shows_Both_Original_Sources_And_Ignores_Pending_Rows()
    {
        using var plot = new Plot();
        var a = MakeSeries("A", [1, 3], [-20, 8]);
        var b = MakeSeries("B", [2, 5], [30, 60]);
        var pending = MakeSeries("C", [0], [400], false);
        var overlay = new TraceOverlay(plot, [a, b, pending, b with { IsPlotPending = true }], false);
        plot.RenderInMemory();

        overlay.Curves.Should().HaveCount(2);
        overlay.Curves[0].Label.Should().Be("A [V]");
        var lines = plot.GetPlottables().OfType<Scatter>().ToList();
        lines[0].Data.Should().BeSameAs(a.ProgressiveSource);
        lines[1].Data.Should().BeSameAs(b.ProgressiveSource);
        lines[0].LineColor.Should().NotBe(lines[1].LineColor);
        foreach (var line in lines)
        {
            line.MarkerShape.Should().Be(MarkerShape.FilledCircle);
            line.MarkerSize.Should().Be(6);
            line.MarkerStyle.IsVisible.Should().BeTrue();
            line.MarkerColor.Should().Be(line.LineColor);
            line.LineWidth.Should().Be(1.5f);
            line.ConnectStyle.Should().Be(ConnectStyle.Straight);
        }
        lines[0].ScaleY.Should().Be(1);
        plot.Axes.Bottom.Min.Should().BeLessThan(1);
        plot.Axes.Bottom.Max.Should().BeGreaterThan(5);
        plot.Axes.Left.Min.Should().BeLessThan(-20);
        plot.Axes.Left.Max.Should().BeGreaterThan(60);
        plot.Axes.SetLimitsX(2, 3);
        overlay.Fit();
        plot.Axes.Bottom.Max.Should().BeGreaterThan(5);
    }

    [Fact]
    public void Independent_Ranges_Keep_Original_Values_For_Hover_And_Center_Constants()
    {
        using var plot = new Plot();
        var a = MakeSeries("A", [0, 1, 1, 2], [-7, 0, 3, 33]);
        var b = MakeSeries("B", [0, 2], [1000, 1000]);
        var overlay = new TraceOverlay(plot, [a, b], true);
        plot.RenderInMemory();
        var hit = overlay.HitTest(plot.GetPixel(new Coordinates(1, 25)));
        hit?.Series.Should().BeSameAs(a);
        hit!.Value.Sample.Should().Be(new Coordinates(1, 3));
        overlay.HitTest(plot.GetPixel(new Coordinates(1, 17.5)))!.Value.Sample.Should().Be(new Coordinates(1, 0));
        overlay.HitTest(plot.GetPixel(new Coordinates(2, 50)))!.Value.Series.Should().BeSameAs(b);
        overlay.HitTest(plot.GetPixel(new Coordinates(1.5, 62.5))).Should().BeNull("连线中间没有真实样本");
    }

    [Fact]
    public void Nearby_Timestamps_Pick_The_Circle_Under_The_Cursor()
    {
        using var plot = new Plot();
        var a = MakeSeries("A", [0, 5], [0, 20]);
        var b = MakeSeries("B", [5.02, 10], [80, 100]);
        var overlay = new TraceOverlay(plot, [a, b], false);
        plot.RenderInMemory();
        var cursor = plot.GetPixel(new Coordinates(5.02, 20));
        var hit = overlay.HitTest(cursor);
        hit!.Value.Series.Should().BeSameAs(a);
        hit.Value.Sample.X.Should().Be(5);
    }

    [Fact]
    public void Isolated_Point_Can_Be_Picked_Within_Six_Pixels()
    {
        using var plot = new Plot();
        var series = MakeSeries("A", [3.0], [25]);
        var overlay = new TraceOverlay(plot, [series], false);
        plot.RenderInMemory();
        var point = plot.GetPixel(new Coordinates(3, 25));
        var cursor = new Pixel(point.X + 4, point.Y);
        overlay.HitTest(cursor)!.Value.Series.Should().BeSameAs(series);
        TraceOverlay.HitTest(plot, series, new Pixel(point.X + 12, point.Y)).Should().BeNull();
    }

    [Fact]
    public void View_Toggle_Follows_Fill_Remove_And_Anchors_Without_Replacing_Subplots()
    {
        TraceViewerViewLifecycleTests.RunSta(() =>
        {
            using var vm = TraceViewerViewLifecycleTests.NewVm();
            var view = new TraceViewerView(vm);
            var a = MakeSeries("A", [0, 4], [1, 2]);
            var b = MakeSeries("B", [1, 3], [10, 40], false);
            vm.ChartViewModel.Series.Add(a);
            vm.ChartViewModel.Series.Add(b);
            using var subplot = new Plot();
            vm.RegisterPlot(a.EffectiveKey, subplot);
            subplot.Axes.SetLimitsX(1, 2);
            view.OverlayToggle.IsChecked = true;
            view.ChartScroll.Visibility.Should().Be(Visibility.Collapsed);
            view.OverlayLegend.Items.Count.Should().Be(1);
            view.OverlayPlot.Plot.Axes.SetLimitsX(2, 3);
            b.ProgressiveSource!.MarkCompleted();
            FlushUi();
            view.OverlayLegend.Items.Count.Should().Be(2);
            var plot = view.OverlayPlot.Plot;
            plot.Axes.Bottom.Min.Should().Be(2);
            plot.Axes.Bottom.Max.Should().Be(3);
            vm.RefreshAtAnchor(2);
            vm.RefreshAtAnchorBlue(3);
            var lines = plot.GetPlottables().OfType<VerticalLine>().ToList();
            lines.Where(l => l.IsVisible).Select(l => l.X).Should().BeEquivalentTo([2.0, 3.0]);
            vm.IsGreenLineVisible = false;
            lines.Single(l => l.LineColor == Colors.Green).IsVisible.Should().BeFalse();
            vm.ChartViewModel.Series.Remove(b);
            FlushUi();
            view.OverlayLegend.Items.Count.Should().Be(1);
            view.OverlayToggle.IsChecked = false;
            plot.GetPlottables().Should().BeEmpty();
            view.ChartScroll.Visibility.Should().Be(Visibility.Visible);
            vm.TryGetPlot(a.EffectiveKey, out var original).Should().BeTrue();
            original.Should().BeSameAs(subplot);
            original.Axes.Bottom.Min.Should().Be(1);
            original.Axes.Bottom.Max.Should().Be(2);
        });
    }

    private static void FlushUi() => Dispatcher.CurrentDispatcher.Invoke(
        () => { }, DispatcherPriority.Background);
}
