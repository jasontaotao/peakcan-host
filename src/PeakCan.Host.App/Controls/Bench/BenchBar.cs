using System.Globalization;
using System.Windows;
using System.Windows.Media;
using PeakCan.Host.App.Models.Bench;

namespace PeakCan.Host.App.Controls.Bench;

/// <summary>
/// 水平填充条。只读：不处理任何鼠标手势，拖拽不会改值（spec §4.2）。
/// 图形下方的大号读数与时延行由卡片模板负责，不在本控件内。
/// 控件不自带定时器，靠 DP 失效重绘。
/// </summary>
public sealed class BenchBar : FrameworkElement
{
    private const double TrackHeight = 8;
    private const double LabelHeight = 12;

    // 两端刻度文字属静态层：量程/字号/DPI/主题不变时逐帧相同（spec §9.3）。
    private readonly BenchTextCache _labelCache = new();
    private static readonly Typeface LabelTypeface = new("Segoe UI");

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(BenchBar),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(double), typeof(BenchBar),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(BenchBar),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DisplayStateProperty = DependencyProperty.Register(
        nameof(DisplayState), typeof(BenchDisplayState), typeof(BenchBar),
        new FrameworkPropertyMetadata(BenchDisplayState.NoData,
            FrameworkPropertyMetadataOptions.AffectsRender));

    // 与 BenchGauge 同名同类型，便于卡片模板统一绑定；本控件的轨道按四态契约用 GridBrush。
    public static readonly DependencyProperty AxisBrushProperty = DependencyProperty.Register(
        nameof(AxisBrush), typeof(Brush), typeof(BenchBar),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GridBrushProperty = DependencyProperty.Register(
        nameof(GridBrush), typeof(Brush), typeof(BenchBar),
        new FrameworkPropertyMetadata(Brushes.DarkGray, FrameworkPropertyMetadataOptions.AffectsRender));

    // 量程端点文字专用画刷。与轨道底色分开：轨道可以很淡，但读数文字要能看清。
    public static readonly DependencyProperty TextBrushProperty = DependencyProperty.Register(
        nameof(TextBrush), typeof(Brush), typeof(BenchBar),
        new FrameworkPropertyMetadata(Brushes.Black, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontSizeProperty = DependencyProperty.Register(
        nameof(FontSize), typeof(double), typeof(BenchBar),
        new FrameworkPropertyMetadata(9.0, FrameworkPropertyMetadataOptions.AffectsRender),
        IsValidFontSize);

    // 填充色也必须是 DP：Global Constraints 要求颜色一律走 Themes/Colors.xaml 令牌。
    public static readonly DependencyProperty FillBrushProperty = DependencyProperty.Register(
        nameof(FillBrush), typeof(Brush), typeof(BenchBar),
        new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StaleFillBrushProperty = DependencyProperty.Register(
        nameof(StaleFillBrush), typeof(Brush), typeof(BenchBar),
        new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));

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

    public Brush TextBrush
    {
        get => (Brush)GetValue(TextBrushProperty);
        set => SetValue(TextBrushProperty, value);
    }

    public double FontSize
    {
        get => (double)GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public Brush FillBrush
    {
        get => (Brush)GetValue(FillBrushProperty);
        set => SetValue(FillBrushProperty, value);
    }

    public Brush StaleFillBrush
    {
        get => (Brush)GetValue(StaleFillBrushProperty);
        set => SetValue(StaleFillBrushProperty, value);
    }

    /// <summary>测试钩子：完成一次实际绘制后自增。</summary>
    internal int RenderCount { get; private set; }

    /// <summary>测试钩子：累计文本布局次数，用于断言静态层确实命中缓存（spec §9.3）。</summary>
    internal int LabelLayoutCountForTests => _labelCache.LayoutCount;

    /// <summary>
    /// 量程端点文字的短格式：4 位有效数字，大数自动转科学计数（-1000000 → -1E+06）。
    /// .NET 的 "0.###G" 是<b>自定义</b>格式串，以 0 开头时 G 被当成字面字符输出
    /// （实测 100 → "100G"），必须用标准格式说明符 "G4"。
    /// 注意 G4 是 4 位有效数字而非 4 位小数：0.1234 原样保留，12.34567 → 12.35。
    /// </summary>
    internal static string FormatRangeLabel(double value)
        => value.ToString("G4", CultureInfo.CurrentCulture);

    /// <summary>
    /// 填充是否绘制。只有正常/停更态且有有限值才画——无数据与不可解码一律空轨道
    /// （spec §4.4：不可解码不保留旧值；NoData 态 Value 为 NaN）。
    /// </summary>
    internal static bool ShouldDrawFill(BenchDisplayState state, double value)
        => state is BenchDisplayState.Normal or BenchDisplayState.Stale
           && double.IsFinite(value);

    /// <summary>填充画刷：停更态转灰，正常态用强调色。</summary>
    internal Brush FillBrushFor(BenchDisplayState state)
        => state == BenchDisplayState.Stale ? StaleFillBrush : FillBrush;

    private static bool IsValidFontSize(object value)
        => value is double size && double.IsFinite(size) && size > 0;

    /// <summary>
    /// 一次绘制所需的全部决策结果。把「要不要画、用什么色、画多宽」从绘制动作里
    /// 剥离出来，让测试能直接断言决策，而不必做像素比对（spec §8.4 禁止像素比对）。
    /// <para>
    /// <see cref="FillWidth"/> 为 0 或 <see cref="FillBrush"/> 为 null 都表示不画填充，
    /// 两者由 <see cref="BuildRenderPlan"/> 单一来源保持一致。
    /// </para>
    /// </summary>
    internal readonly record struct BarRenderPlan(
        Rect Track,
        double FillWidth,
        Brush? FillBrush,
        double LabelTop,
        Brush LabelBrush);

    /// <summary>
    /// 由尺寸与四态算出渲染计划。量程无效或尺寸非正时返回 null（不绘制任何图形）。
    /// </summary>
    internal BarRenderPlan? BuildRenderPlan(double width, double height)
    {
        if (!(width > 0) || !(height > 0)) return null;
        if (!double.IsFinite(Minimum) || !double.IsFinite(Maximum) || !(Maximum > Minimum))
            return null;

        // 轨道贴在文字行上方；控件太矮时至少保留轨道本身。
        var trackTop = Math.Max(0, height - LabelHeight - TrackHeight);
        var track = new Rect(0, trackTop, width, TrackHeight);

        var fillWidth = 0.0;
        Brush? fillBrush = null;
        if (ShouldDrawFill(DisplayState, Value))
        {
            var fraction = Math.Clamp((Value - Minimum) / (Maximum - Minimum), 0, 1);
            fillWidth = width * fraction;
            if (fillWidth > 0) fillBrush = FillBrushFor(DisplayState);
        }

        return new BarRenderPlan(track, fillWidth, fillBrush,
            height - LabelHeight, TextBrush);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        // 先铺一层透明矩形覆盖整个布局区域：WPF 对自绘 FrameworkElement 的命中测试
        // 只认实际绘制出的像素，轨道上方的空白是死区，ToolTip 在那里弹不出来
        // （spec §4.2 允许的唯一鼠标交互就是 ToolTip，死区等于功能失效）。
        drawingContext.DrawRectangle(Brushes.Transparent, null,
            new Rect(0, 0, ActualWidth, ActualHeight));

        var plan = BuildRenderPlan(ActualWidth, ActualHeight);
        if (plan is not { } p) return;

        // 1. 轨道底色（四态共用 GridBrush）
        drawingContext.DrawRoundedRectangle(GridBrush, null, p.Track,
            TrackHeight / 2, TrackHeight / 2);

        // 2. 填充：决策全部来自 plan，此处只执行
        if (p.FillBrush is { } brush && p.FillWidth > 0)
        {
            // 裁剪到轨道形状：填充宽度小于轨道圆角直径时，填充的圆角半径会小于轨道，
            // 近最小值处会露出轨道轮廓外的像素。裁到轨道上即可闭合。
            drawingContext.PushClip(new RectangleGeometry(p.Track, TrackHeight / 2, TrackHeight / 2));
            try
            {
                var fill = new Rect(0, p.Track.Top, p.FillWidth, TrackHeight);
                drawingContext.DrawRoundedRectangle(brush, null, fill,
                    TrackHeight / 2, TrackHeight / 2);
            }
            finally
            {
                drawingContext.Pop();
            }
        }

        // 3. 两端刻度标签：最小值靠左，最大值靠右
        var labelOrigin = new Point(0, p.LabelTop);
        DrawLabel(drawingContext, Minimum, labelOrigin, ActualWidth, alignRight: false, p.LabelBrush);
        DrawLabel(drawingContext, Maximum, labelOrigin, ActualWidth, alignRight: true, p.LabelBrush);

        RenderCount++;
    }

    private void DrawLabel(DrawingContext dc, double value, Point origin,
        double width, bool alignRight, Brush brush)
    {
        // 文本布局走缓存：量程/字号/DPI/主题不变时直接复用上一帧的 FormattedText（spec §9.3）。
        var formatted = _labelCache.Get(
            FormatRangeLabel(value), FontSize, VisualTreeHelper.GetDpi(this).PixelsPerDip,
            maxWidth: width / 2, brush, LabelTypeface, CultureInfo.CurrentCulture);
        var x = alignRight ? origin.X + width - formatted.Width : origin.X;
        dc.DrawText(formatted, new Point(x, origin.Y));
    }
}
