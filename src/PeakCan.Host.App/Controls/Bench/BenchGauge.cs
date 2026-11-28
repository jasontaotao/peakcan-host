using System.Globalization;
using System.Windows;
using System.Windows.Media;
using PeakCan.Host.App.Models.Bench;

namespace PeakCan.Host.App.Controls.Bench;

/// <summary>
/// 半圆表盘。只读：不处理任何鼠标手势，拖拽不会改值（spec §4.2）。
/// 图形下方的大号读数与时延行由卡片模板负责，不在本控件内。
/// 控件不自带定时器，靠 DP 失效重绘。
/// </summary>
public sealed class BenchGauge : FrameworkElement
{
    private const int TickCount = 6;
    private const double TickLength = 6;

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(BenchGauge),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(double), typeof(BenchGauge),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(BenchGauge),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DisplayStateProperty = DependencyProperty.Register(
        nameof(DisplayState), typeof(BenchDisplayState), typeof(BenchGauge),
        new FrameworkPropertyMetadata(BenchDisplayState.NoData,
            FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AxisBrushProperty = DependencyProperty.Register(
        nameof(AxisBrush), typeof(Brush), typeof(BenchGauge),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GridBrushProperty = DependencyProperty.Register(
        nameof(GridBrush), typeof(Brush), typeof(BenchGauge),
        new FrameworkPropertyMetadata(Brushes.DarkGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontSizeProperty = DependencyProperty.Register(
        nameof(FontSize), typeof(double), typeof(BenchGauge),
        new FrameworkPropertyMetadata(9.0, FrameworkPropertyMetadataOptions.AffectsRender));

    // 指针与停更弧色也必须是 DP：Global Constraints 要求颜色一律走 Themes/Colors.xaml 令牌。
    public static readonly DependencyProperty NeedleBrushProperty = DependencyProperty.Register(
        nameof(NeedleBrush), typeof(Brush), typeof(BenchGauge),
        new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StaleArcBrushProperty = DependencyProperty.Register(
        nameof(StaleArcBrush), typeof(Brush), typeof(BenchGauge),
        new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StaleNeedleBrushProperty = DependencyProperty.Register(
        nameof(StaleNeedleBrush), typeof(Brush), typeof(BenchGauge),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush NeedleBrush
    {
        get => (Brush)GetValue(NeedleBrushProperty);
        set => SetValue(NeedleBrushProperty, value);
    }

    public Brush StaleArcBrush
    {
        get => (Brush)GetValue(StaleArcBrushProperty);
        set => SetValue(StaleArcBrushProperty, value);
    }

    public Brush StaleNeedleBrush
    {
        get => (Brush)GetValue(StaleNeedleBrushProperty);
        set => SetValue(StaleNeedleBrushProperty, value);
    }

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public double Minimum
    {
        get => (double)GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public BenchDisplayState DisplayState
    {
        get => (BenchDisplayState)GetValue(DisplayStateProperty);
        set => SetValue(DisplayStateProperty, value);
    }

    public Brush AxisBrush
    {
        get => (Brush)GetValue(AxisBrushProperty);
        set => SetValue(AxisBrushProperty, value);
    }

    public Brush GridBrush
    {
        get => (Brush)GetValue(GridBrushProperty);
        set => SetValue(GridBrushProperty, value);
    }

    public double FontSize
    {
        get => (double)GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    /// <summary>测试钩子：完成一次实际绘制后自增。</summary>
    internal int RenderCount { get; private set; }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (!(width > 0) || !(height > 0)) return;

        // 量程无效：不绘制任何图形（spec §3.3）。
        if (!double.IsFinite(Minimum) || !double.IsFinite(Maximum) || !(Maximum > Minimum)) return;

        // 半圆直径受宽度与高度双重约束：直径 ≤ min(可用宽, 2 × 高)。
        var available = width - 60;   // 左右各留 30px 放量程端点文字
        var diameter = Math.Min(available, height * 2);
        if (!(diameter > 0)) return;
        var radius = diameter / 2;
        var center = new Point(width / 2, height);

        // 停更 / 无数据 / 不可解码都用淡色轨道；只有正常态用 AxisBrush。
        var stale = DisplayState is BenchDisplayState.Stale
            or BenchDisplayState.NoData
            or BenchDisplayState.Undecodable;
        var arcBrush = stale ? StaleArcBrush : AxisBrush;

        // 1. 半圆弧（从左端扫到右端）
        var arc = new StreamGeometry();
        using (var ctx = arc.Open())
        {
            ctx.BeginFigure(BenchPlotGeometry.PointOnArc(center, radius, 180), false, false);
            ctx.ArcTo(BenchPlotGeometry.PointOnArc(center, radius, 0), new Size(radius, radius),
                0, false, SweepDirection.Clockwise, true, false);
        }
        arc.Freeze();
        drawingContext.DrawGeometry(null, new Pen(arcBrush, 1), arc);

        // 2. 刻度线
        for (var i = 0; i <= TickCount; i++)
        {
            var angle = 180 - i * 180.0 / TickCount;
            var outer = BenchPlotGeometry.PointOnArc(center, radius, angle);
            var inner = BenchPlotGeometry.PointOnArc(center, radius - TickLength, angle);
            drawingContext.DrawLine(new Pen(GridBrush, 1), outer, inner);
        }

        // 3. 指针：只有正常 / 停更态且值有限才画。无数据与不可解码一律空轨道（spec §4.4）。
        if ((DisplayState is BenchDisplayState.Normal or BenchDisplayState.Stale) && double.IsFinite(Value))
        {
            var angle = BenchPlotGeometry.AngleFor(Value, Minimum, Maximum);
            var tip = BenchPlotGeometry.PointOnArc(center, radius * 0.8, angle);
            var needleBrush = DisplayState == BenchDisplayState.Stale ? StaleNeedleBrush : NeedleBrush;
            drawingContext.DrawLine(new Pen(needleBrush, 2), center, tip);
        }

        // 4. 量程端点文字（9px，最多 30px 宽，超长压缩）
        DrawRangeLabel(drawingContext, Minimum,
            new Point(center.X - radius - 28, center.Y - 10));
        DrawRangeLabel(drawingContext, Maximum,
            new Point(center.X + radius + 2, center.Y - 10));

        RenderCount++;
    }

    private void DrawRangeLabel(DrawingContext dc, double value, Point origin)
    {
        // 0.###G 短格式：把 -1000000 压成 -1E+06，避免撑破 30px。
        var text = value.ToString("0.###G", CultureInfo.CurrentCulture);
        var formatted = new FormattedText(text, CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), FontSize,
            GridBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            MaxTextWidth = 30,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
        };
        dc.DrawText(formatted, origin);
    }
}
