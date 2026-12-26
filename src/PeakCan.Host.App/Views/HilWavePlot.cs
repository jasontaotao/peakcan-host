using System.Globalization;
using System.Windows;
using System.Windows.Media;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Views;

public sealed partial class HilWavePlot : FrameworkElement
{
    public static readonly DependencyProperty ChartProperty = DependencyProperty.Register(
        nameof(Chart), typeof(HilWaveChart), typeof(HilWavePlot),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public HilWaveChart? Chart
    {
        get => (HilWaveChart?)GetValue(ChartProperty);
        set => SetValue(ChartProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        PlotArea = Rect.Empty;
        _markers.Clear();
        if (Chart is not { } chart || ActualWidth < 170 || ActualHeight < 70) return;

        var lanes = ActualHeight > 130 && (chart.Result.Failed.Steps.Count > 0 || chart.Result.Passed.Steps.Count > 0)
            ? 44 : 0;
        var plot = new Rect(68, 16 + lanes, ActualWidth - 104, ActualHeight - 42 - lanes);
        var labels = TryFindResource("TextSecondary") as Brush ?? Brushes.DimGray;
        var grid = new Pen(TryFindResource("Divider") as Brush ?? Brushes.LightGray, 1);
        var font = new Typeface("Segoe UI");
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        void Label(string s, double x, double y, TextAlignment align)
        {
            var text = new FormattedText(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                font, 11, labels, dpi) { TextAlignment = align };
            drawingContext.DrawText(text, new Point(x, y));
        }

        var data = chart.Result;
        var left = chart.LeftUs;
        var right = chart.RightUs;
        var low = double.PositiveInfinity;
        var high = double.NegativeInfinity;
        foreach (var series in new[] { data.Failed, data.Passed })
        {
            if (series.Last < left || series.First > right) continue;
            for (var i = FirstIndex(series, left); i < series.Points.Count && series.Time(i) <= right; i++)
            {
                var value = series.Points[i].Value;
                if (!double.IsFinite(value)) continue;
                low = Math.Min(low, value);
                high = Math.Max(high, value);
            }
        }
        if (!double.IsFinite(high - low)) return;
        var pad = high > low ? (high - low) * 0.12 : Math.Max(1, Math.Abs(high) * 0.1);
        low -= pad;
        high += pad;
        if (!double.IsFinite(high - low) || high <= low) return;
        double X(double us) => plot.Left + (us - left) / (right - left) * plot.Width;
        double Y(double v) => plot.Bottom - (v - low) / (high - low) * plot.Height;

        PlotArea = plot;
        var orange = Color.FromRgb(191, 74, 22);
        var blue = Color.FromRgb(24, 108, 193);
        drawingContext.DrawRectangle(Brushes.Transparent, null, plot);
        if (lanes > 0)
        {
            DrawLane(drawingContext, data.Failed, 0, orange, X, Label, "本次步骤");
            DrawLane(drawingContext, data.Passed, 22, blue, X, Label, "对照步骤");
        }

        foreach (var value in Ticks(low, high, plot.Height / 36))
        {
            var y = Y(value);
            drawingContext.DrawLine(grid, new(plot.Left, y), new(plot.Right, y));
            Label(value.ToString("G5", CultureInfo.CurrentCulture), plot.Left - 8, y - 8, TextAlignment.Right);
        }
        foreach (var time in Ticks(left, right, plot.Width / 75, 1))
        {
            var x = X(time);
            drawingContext.DrawLine(grid, new(x, plot.Top), new(x, plot.Bottom));
            Label($"{time / 1000:0.###}", x, plot.Bottom + 5, TextAlignment.Center);
        }
        Label("ms", ActualWidth, plot.Bottom + 5, TextAlignment.Right);
        if (left <= 0 && right >= 0) Label("0 ms", X(0), lanes, TextAlignment.Center);

        drawingContext.PushClip(new RectangleGeometry(plot));
        var shade = new SolidColorBrush(Color.FromArgb(95, 255, 198, 98));
        var edge = double.NegativeInfinity;
        foreach (var span in data.Differences)
        {
            if (span.StartUs > right) break;
            if (span.EndUs < left) continue;
            // 短于两像素的超差仍需可见，相邻色块不要反复叠色。
            var x = X(Math.Max(left, span.StartUs));
            var end = Math.Max(x + 2, X(Math.Min(right, span.EndUs)));
            x = Math.Max(edge, x);
            if (end <= x) continue;
            drawingContext.DrawRectangle(shade, null, new Rect(x, plot.Top, end - x, plot.Height));
            edge = end;
        }
        if (left <= 0 && right >= 0)
            drawingContext.DrawLine(new Pen(labels, 1) { DashStyle = DashStyles.Dot }, new(X(0), plot.Top), new(X(0), plot.Bottom));
        DrawSeries(data.Failed, new Pen(new SolidColorBrush(orange), 2.4));
        DrawSeries(data.Passed, new Pen(new SolidColorBrush(blue), 2) { DashStyle = DashStyles.Dash });
        drawingContext.Pop();

        void DrawSeries(HilWaveSeries series, Pen pen)
        {
            if (series.Last < left || series.First > right) return;
            var geometry = new StreamGeometry();
            using (var path = geometry.Open())
            {
                var active = false;
                var lastY = 0.0;
                var i = FirstIndex(series, left);
                while (i < series.Points.Count)
                {
                    var x = X(Math.Clamp(series.Time(i), left, right));
                    if (active) path.LineTo(new(x, lastY), true, false);
                    if (series.Time(i) > right) break;

                    var value = series.Points[i++].Value;
                    if (!double.IsFinite(value))
                    {
                        active = false;
                        continue;
                    }
                    var y = Y(value);
                    if (active) path.LineTo(new(x, y), true, false);
                    else path.BeginFigure(new(x, y), false, false);
                    active = true;
                    // 同列的采样保留极值及末值，窄脉冲不能被等间隔抽点吞掉。
                    var min = y;
                    var max = y;
                    lastY = y;
                    while (i < series.Points.Count && series.Time(i) <= right &&
                           Math.Floor(X(series.Time(i))) == Math.Floor(x) && double.IsFinite(series.Points[i].Value))
                    {
                        lastY = Y(series.Points[i++].Value);
                        min = Math.Min(min, lastY);
                        max = Math.Max(max, lastY);
                    }
                    if (min != max)
                    {
                        path.LineTo(new(x, min), true, false);
                        path.LineTo(new(x, max), true, false);
                        path.LineTo(new(x, lastY), true, false);
                    }
                    if (i == series.Points.Count) drawingContext.DrawEllipse(pen.Brush, null, new(x, lastY), 2.6, 2.6);
                }
            }
            geometry.Freeze();
            drawingContext.DrawGeometry(null, pen, geometry);
        }
    }

    // 以 1、2、5 的整倍数划分刻度。ASC 时间轴最小刻度为 1 微秒。
    private static IEnumerable<double> Ticks(double min, double max, double count, double minimum = 0)
    {
        var interval = (max - min) / Math.Clamp(count, 1, 14);
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(interval)));
        var step = Math.Max(minimum, magnitude * ((interval / magnitude) switch
        {
            <= 1 => 1,
            <= 2 => 2,
            <= 5 => 5,
            _ => 10
        }));
        var start = Math.Ceiling(min / step);
        for (var i = 0; i <= 15; i++)
        {
            var value = (start + i) * step;
            if (!double.IsFinite(value) || value > max) yield break;
            yield return value;
        }
    }

    private static int FirstIndex(HilWaveSeries series, double left) =>
        Math.Max(0, series.AtOrBefore((long)Math.Floor(left)));
}
