using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core.Analysis;
using ScottPlot;
using ScottPlot.Plottables;
using ScottPlot.TickGenerators;
using Media = System.Windows.Media;

namespace PeakCan.Host.App.Views;

/// <summary>叠图复用各分图已解码的坐标。独立量程只变换屏幕纵坐标，不修改原始值。</summary>
internal sealed class TraceOverlay
{
    internal sealed record Curve(TraceChartSeries Series, Scatter Line)
    {
        public string Label => string.IsNullOrWhiteSpace(Series.Unit)
            ? Series.DisplayName : $"{Series.DisplayName} [{Series.Unit}]";
        public Media.Brush Stroke { get; } = new Media.SolidColorBrush(
            Media.Color.FromRgb(Line.LineColor.R, Line.LineColor.G, Line.LineColor.B));
    }

    private readonly Plot _plot;
    private readonly AxisLimits _bounds;
    private readonly VerticalLine _current;
    private readonly VerticalLine _comparison;
    public IReadOnlyList<Curve> Curves { get; }

    public TraceOverlay(Plot plot, IEnumerable<TraceChartSeries> series, bool independent)
    {
        _plot = plot;
        plot.Clear();
        var curves = new List<Curve>();
        var palette = new ScottPlot.Palettes.Category10();
        double xMin = double.PositiveInfinity, xMax = double.NegativeInfinity;
        double yMin = double.PositiveInfinity, yMax = double.NegativeInfinity;
        foreach (var item in series)
        {
            if (item.IsPlotPending || item.ProgressiveSource is not { IsCompleted: true } source) continue;
            var points = source.GetScatterPoints();
            if (points.Count == 0) continue;

            var line = plot.Add.Scatter(source);
            TraceViewerViewModel.ConfigureWaveform(line, palette.GetColor(curves.Count));
            var (min, max) = source.GetActualYRange();
            if (independent)
            {
                line.ScaleY = max > min ? 100 / (max - min) : 1;
                line.OffsetY = max > min ? -min * line.ScaleY : 50 - min;
            }
            xMin = Math.Min(xMin, points[0].X);
            xMax = Math.Max(xMax, points[^1].X);
            yMin = Math.Min(yMin, min);
            yMax = Math.Max(yMax, max);
            curves.Add(new Curve(item, line));
        }
        Curves = curves;

        // 不同追踪的绝对起点不一致时，统一显示相对秒数。
        var origin = curves.FirstOrDefault()?.Series.Source?.WallClockOrigin;
        if (curves.Any(c => c.Series.Source?.WallClockOrigin != origin)) origin = null;
        plot.Axes.Bottom.TickGenerator = new NumericAutomatic
        {
            LabelFormatter = x => TraceTimeFormatter.Format(x, origin),
        };
        plot.Axes.Left.Label.Text = independent ? "%" : "";
        _bounds = GetBounds(xMin, xMax, yMin, yMax, independent);
        _current = plot.Add.VerticalLine(0, 2, Colors.Green);
        _comparison = plot.Add.VerticalLine(0, 2, Colors.Blue);
        _current.IsVisible = _comparison.IsVisible = false;
        Fit();
    }

    private static AxisLimits GetBounds(double left, double right, double bottom, double top, bool independent)
    {
        if (left > right) return new AxisLimits(0, 1, 0, 1);
        var dx = right > left ? (right - left) * 0.02 : 0.5;
        var dy = top > bottom ? (top - bottom) * 0.07 : Math.Max(1, Math.Abs(top) * 0.05);
        return new AxisLimits(left - dx, right + dx,
            independent ? -5 : bottom - dy, independent ? 105 : top + dy);
    }

    public void Fit() => _plot.Axes.SetLimits(_bounds);

    // 用户缩放后再加一条曲线，或后台解码完成时，保留正在检查的时间段。
    public (double Min, double Max)? ZoomedTimeRange()
    {
        var axis = _plot.Axes.Bottom;
        return Curves.Count > 0 && axis.Max > axis.Min && (axis.Min != _bounds.Left || axis.Max != _bounds.Right)
            ? (axis.Min, axis.Max) : null;
    }

    public void UpdateAnchors(TraceViewerViewModel vm)
    {
        _current.IsVisible = vm.IsGreenLineVisible && vm.IsGreenLineAnchorActive;
        _comparison.IsVisible = vm.IsBlueLineVisible && vm.IsBlueLineAnchorActive;
        if (_current.IsVisible) _current.X = vm.AnchorTimestampSeconds;
        if (_comparison.IsVisible) _comparison.X = vm.BlueAnchorTimestampSeconds;
    }

    // 按显示量程拾取最近的实心圆，提示使用原始样本值。
    public (TraceChartSeries Series, Coordinates Sample)? HitTest(Pixel cursor)
    {
        (TraceChartSeries, Coordinates)? hit = null;
        var best = PickRadius * PickRadius;
        foreach (var curve in Curves)
        {
            var candidate = FindMarker(_plot, curve.Series, cursor, curve.Line.ScaleY, curve.Line.OffsetY, ref best);
            if (candidate.HasValue) hit = candidate;
        }
        return hit;
    }

    private const float PickRadius = 10;

    internal static (TraceChartSeries Series, Coordinates Sample)? HitTest(Plot plot, TraceChartSeries series, Pixel cursor)
    {
        var best = PickRadius * PickRadius;
        return FindMarker(plot, series, cursor, 1, 0, ref best);
    }

    private static (TraceChartSeries, Coordinates)? FindMarker(Plot plot, TraceChartSeries series,
        Pixel cursor, double scale, double offset, ref float best)
    {
        if (series.ProgressiveSource is not { IsCompleted: true } source) return null;
        var points = source.GetScatterPoints();
        var left = plot.GetCoordinates(new Pixel(cursor.X - PickRadius, cursor.Y)).X;
        var right = plot.GetCoordinates(new Pixel(cursor.X + PickRadius, cursor.Y)).X;
        if (left > right) (left, right) = (right, left);
        // 二分定位光标附近的时间段。同一时刻可能有多个不同纵坐标。
        int lo = 0, hi = points.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (points[mid].X < left) lo = mid + 1;
            else hi = mid;
        }
        (TraceChartSeries, Coordinates)? hit = null;
        for (int i = lo; i < points.Count && points[i].X <= right; i++)
        {
            var point = points[i];
            if (!double.IsFinite(point.Y)) continue;
            var pixel = plot.GetPixel(new Coordinates(point.X, point.Y * scale + offset));
            var dx = pixel.X - cursor.X;
            var dy = pixel.Y - cursor.Y;
            var distance = dx * dx + dy * dy;
            if (distance >= best) continue;
            best = distance;
            hit = (series, point);
        }
        return hit;
    }
}
