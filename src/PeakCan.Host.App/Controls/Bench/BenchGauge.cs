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

    /// <summary>半圆直径硬上限（spec §4.3：64px 高内直径上限 128px，即半径 64px）。</summary>
    private const double MaxDiameter = 128;

    // 刻度 Pen 每帧复用；画刷令牌换了才重建。其余 Pen 每帧各一条，开销可忽略。
    private Pen? _tickPen;
    private Brush? _tickPenBrush;

    // 量程端点文字属静态层：量程/字号/DPI/主题不变时逐帧相同（spec §9.3）。
    private readonly BenchTextCache _labelCache = new();
    private static readonly Typeface LabelTypeface = new("Segoe UI");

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
        new FrameworkPropertyMetadata(9.0, FrameworkPropertyMetadataOptions.AffectsRender),
        IsValidFontSize);

    // 量程端点文字专用画刷。与刻度色分开：刻度可以很淡，但读数文字要能看清。
    public static readonly DependencyProperty TextBrushProperty = DependencyProperty.Register(
        nameof(TextBrush), typeof(Brush), typeof(BenchGauge),
        new FrameworkPropertyMetadata(Brushes.Black, FrameworkPropertyMetadataOptions.AffectsRender));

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

    public Brush TextBrush
    {
        get => (Brush)GetValue(TextBrushProperty);
        set => SetValue(TextBrushProperty, value);
    }

    /// <summary>测试钩子：完成一次实际绘制后自增。</summary>
    internal int RenderCount { get; private set; }

    /// <summary>测试钩子：累计文本布局次数，用于断言静态层确实命中缓存（spec §9.3）。</summary>
    internal int LabelLayoutCountForTests => _labelCache.LayoutCount;

    /// <summary>
    /// 量程端点文字的短格式：4 位有效数字，大数自动转科学计数（-1000000 → -1E+06）。
    /// spec §4.3 要求「按 0.###G 短格式压缩」，但 .NET 的 "0.###G" 是<b>自定义</b>格式串，
    /// 以 0 开头时 G 被当成字面字符输出（实测 100 → "100G"），必须用标准格式说明符 "G4"。
    /// 注意 G4 是 4 位有效数字而非 4 位小数：0.1234 原样保留，12.34567 → 12.35。
    /// </summary>
    internal static string FormatRangeLabel(double value)
        => value.ToString("G4", CultureInfo.CurrentCulture);

    /// <summary>
    /// 指针是否绘制。只有正常/停更态且有有限值才画——无数据与不可解码一律空轨道
    /// （spec §4.4：不可解码不保留旧值；NoData 态 Value 为 NaN）。
    /// </summary>
    internal static bool ShouldDrawNeedle(BenchDisplayState state, double value)
        => (state is BenchDisplayState.Normal or BenchDisplayState.Stale) && double.IsFinite(value);

    /// <summary>弧/轨道的画刷：只有正常态用强调色，其余三态转灰（spec §4.4「整体转灰」）。</summary>
    internal Brush ArcBrushFor(BenchDisplayState state)
        => state == BenchDisplayState.Normal ? AxisBrush : StaleArcBrush;

    /// <summary>指针画刷：停更态转灰，正常态用强调色。</summary>
    internal Brush NeedleBrushFor(BenchDisplayState state)
        => state == BenchDisplayState.Stale ? StaleNeedleBrush : NeedleBrush;

    private static bool IsValidFontSize(object value)
        => value is double size && double.IsFinite(size) && size > 0;

    /// <summary>
    /// 一次绘制所需的全部决策结果。把「要不要画、用什么色、画在哪」从绘制动作里
    /// 剥离出来，让测试能直接断言决策（spec §8.4 禁止像素比对，只能这样守契约）。
    /// <para>
    /// <see cref="DrawNeedle"/> 为 false 时 <see cref="NeedleBrush"/> 必为 null，
    /// 两者由 <see cref="BuildGaugePlan"/> 单一来源保持一致。指针起点恒为
    /// <see cref="Center"/>，故不单独存起点。
    /// </para>
    /// </summary>
    internal readonly record struct GaugeRenderPlan(
        StreamGeometry Arc,
        Brush ArcBrush,
        bool DrawNeedle,
        Point NeedleEnd,
        Brush? NeedleBrush,
        Point Center,
        double Radius,
        Point MinLabelOrigin,
        Point MaxLabelOrigin,
        Brush LabelBrush);

    /// <summary>
    /// 由尺寸与四态算出渲染计划。尺寸非正、半圆直径非正或量程无效时返回 null
    /// （不绘制任何图形）。
    /// </summary>
    internal GaugeRenderPlan? BuildGaugePlan(double width, double height)
    {
        if (!(width > 0) || !(height > 0)) return null;

        // 量程无效：不绘制任何图形（spec §3.3）。
        if (!double.IsFinite(Minimum) || !double.IsFinite(Maximum) || !(Maximum > Minimum))
            return null;

        // 半圆直径受三重约束（spec §4.3）：≤ 可用宽、≤ 2 × 高、且不超过硬上限 128px。
        // 上限不能省：卡片 188×64 时 min(128, 128) 恰好命中，但那是尺寸巧合；
        // 容器一旦变宽变高，表盘会被拉成一个大半圆，与「64px 高绘图区」的视觉口径不符。
        var available = width - 60;   // 左右各留 30px 放量程端点文字
        var diameter = Math.Min(Math.Min(available, height * 2), MaxDiameter);
        if (!(diameter > 0)) return null;
        var radius = diameter / 2;
        var center = new Point(width / 2, height);

        // 半圆弧（从左端扫到右端），冻结后交给绘制层直接使用。
        var arc = new StreamGeometry();
        using (var ctx = arc.Open())
        {
            ctx.BeginFigure(BenchPlotGeometry.PointOnArc(center, radius, 180), false, false);
            ctx.ArcTo(BenchPlotGeometry.PointOnArc(center, radius, 0), new Size(radius, radius),
                0, false, SweepDirection.Clockwise, true, false);
        }
        arc.Freeze();

        // 指针：只有正常 / 停更态且值有限才画。无数据与不可解码一律空轨道（spec §4.4）。
        var drawNeedle = ShouldDrawNeedle(DisplayState, Value);
        var needleEnd = center;
        Brush? needleBrush = null;
        if (drawNeedle)
        {
            var angle = BenchPlotGeometry.AngleFor(Value, Minimum, Maximum);
            needleEnd = BenchPlotGeometry.PointOnArc(center, radius * 0.8, angle);
            needleBrush = NeedleBrushFor(DisplayState);
        }

        return new GaugeRenderPlan(
            arc, ArcBrushFor(DisplayState), drawNeedle, needleEnd, needleBrush,
            center, radius,
            MinLabelOrigin: new Point(center.X - radius - 30, center.Y - 10),
            MaxLabelOrigin: new Point(center.X + radius, center.Y - 10),
            LabelBrush: TextBrush);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        // 先铺一层透明矩形覆盖整个布局区域：WPF 对自绘 FrameworkElement 的命中测试
        // 只认实际绘制出的像素，表盘中央与四角都是死区，ToolTip 在那里弹不出来
        // （spec §4.2 允许的唯一鼠标交互就是 ToolTip，死区等于功能失效）。
        // Transparent 画刷参与命中测试但不可见。
        drawingContext.DrawRectangle(Brushes.Transparent, null,
            new Rect(0, 0, ActualWidth, ActualHeight));

        var plan = BuildGaugePlan(ActualWidth, ActualHeight);
        if (plan is not { } p) return;

        // 1. 半圆弧（决策来自 plan，此处只执行）
        drawingContext.DrawGeometry(null, new Pen(p.ArcBrush, 1), p.Arc);

        // 2. 刻度线（Pen 复用，避免每帧 7 次分配）
        var tickPen = TickPen();
        for (var i = 0; i <= TickCount; i++)
        {
            var angle = 180 - i * 180.0 / TickCount;
            var outer = BenchPlotGeometry.PointOnArc(p.Center, p.Radius, angle);
            var inner = BenchPlotGeometry.PointOnArc(p.Center, p.Radius - TickLength, angle);
            drawingContext.DrawLine(tickPen, outer, inner);
        }

        // 3. 指针：是否绘制与颜色全部来自 plan；起点恒为圆心
        if (p.DrawNeedle && p.NeedleBrush is { } needleBrush)
            drawingContext.DrawLine(new Pen(needleBrush, 2), p.Center, p.NeedleEnd);

        // 4. 量程端点文字（9px，最多 30px 宽，超长压缩；位置与颜色全部来自 plan）
        DrawRangeLabel(drawingContext, Minimum, p.MinLabelOrigin, p.LabelBrush);
        DrawRangeLabel(drawingContext, Maximum, p.MaxLabelOrigin, p.LabelBrush);

        RenderCount++;
    }

    /// <summary>刻度 Pen：画刷未变时复用上一帧的实例；可冻结则冻结。</summary>
    private Pen TickPen()
    {
        var brush = GridBrush;
        if (_tickPen is not null && ReferenceEquals(_tickPenBrush, brush)) return _tickPen;

        var pen = new Pen(brush, 1);
        if (pen.CanFreeze) pen.Freeze();
        _tickPen = pen;
        _tickPenBrush = brush;
        return pen;
    }

    private void DrawRangeLabel(DrawingContext dc, double value, Point origin, Brush brush)
    {
        // G4 短格式：把 -1000000 压成 -1E+06，避免撑破 30px。
        // 文本布局走缓存：量程/字号/DPI/主题不变时直接复用上一帧的 FormattedText（spec §9.3）。
        var formatted = _labelCache.Get(
            FormatRangeLabel(value), FontSize, VisualTreeHelper.GetDpi(this).PixelsPerDip,
            maxWidth: 30, brush, LabelTypeface, CultureInfo.CurrentCulture);
        dc.DrawText(formatted, origin);
    }
}
