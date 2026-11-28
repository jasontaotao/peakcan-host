using System.Windows;
using System.Windows.Media;
using PeakCan.Host.App.Models.Bench;

namespace PeakCan.Host.App.Controls.Bench;

/// <summary>
/// 迷你趋势折线。只读：不处理任何鼠标手势（spec §4.2）。
/// <para>
/// <b>零逐拍分配</b>：<see cref="Buffer"/> 是引用类型且引用恒定；控件在 OnRender 内
/// <c>CopyTo</c> 到自有复用数组，VM 只推进 <see cref="Revision"/> 触发失效。
/// 禁止改成每拍从 VM 拿新列表。
/// </para>
/// <para>
/// <b>缺口不连线</b>：<c>HasValue == false</c>（或值非有限）的样本处折线断开，
/// 绝不插值补点。
/// </para>
/// <para>
/// <b>四态只影响笔色，不影响分段</b>：趋势显示的是历史，停更 / 无数据 / 不可解码时
/// 仍要画出缓冲里已有的历史段，只是整体转灰（spec §4.4 对趋势的特殊处理）。
/// 分段只由样本本身的可绘制性决定。
/// </para>
/// </summary>
public sealed class BenchTrendPlot : FrameworkElement
{
    /// <summary>
    /// 折线的一段。缺口（<c>HasValue == false</c>）会把折线切成多段，每段一条
    /// <see cref="StreamGeometry"/>，并记录该段的点数与 x 区间。
    /// <para>
    /// <see cref="MinX"/>/<see cref="MaxX"/> 用于测试断言「缺口两侧的段不重叠」——
    /// 只数段数无法区分「真的断开」与「段数对但点跨了缺口」。
    /// </para>
    /// </summary>
    internal readonly record struct TrendSegment(
        StreamGeometry Geometry,
        int PointCount,
        double MinX,
        double MaxX);

    /// <summary>
    /// 一次绘制所需的全部决策结果。把「画几段、用什么色」从绘制动作里剥离，
    /// 让测试能直接断言决策（spec §8.4 禁止像素比对）。
    /// <para>
    /// <see cref="Segments"/> 为空表示当前没有可绘制的样本（缓冲为空），
    /// 但量程虚线仍要画——这一点由 <see cref="BuildTrendPlan"/> 返回非 null 表达。
    /// </para>
    /// </summary>
    internal readonly record struct TrendRenderPlan(
        Brush LineBrush,
        IReadOnlyList<TrendSegment> Segments,
        int TotalPointCount);

    // 复用数组一次预分配到 Buffer.Capacity（默认 1024）。稳态下不再分配；
    // 只有换绑到容量更大的 Buffer 时才会再分配一次。
    // 不能按 Count 增长：Buffer 每拍 Append 会让 Count 从 0 涨到 Capacity，
    // 按 Count 分配等于在预热期逐帧重分配 + 整表拷贝（峰值约 24 KB/帧，
    // 10 张卡约 5–7 MB/s Gen0），违反「零逐拍分配」约束。
    private BenchTrendSample[] _reused = new BenchTrendSample[256];

    // 量程上下限虚线属静态层：网格色不变时逐帧相同（spec §9.3）。
    private Pen? _rangePen;
    private Brush? _rangePenBrush;

    public static readonly DependencyProperty BufferProperty = DependencyProperty.Register(
        nameof(Buffer), typeof(BenchTrendBuffer), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RevisionProperty = DependencyProperty.Register(
        nameof(Revision), typeof(int), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty WindowMsProperty = DependencyProperty.Register(
        nameof(WindowMs), typeof(long), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(30_000L, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(double), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DisplayStateProperty = DependencyProperty.Register(
        nameof(DisplayState), typeof(BenchDisplayState), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(BenchDisplayState.NoData,
            FrameworkPropertyMetadataOptions.AffectsRender));

    // 与 BenchGauge/BenchBar 同名同类型，便于卡片模板统一绑定；本控件只用量程虚线，
    // 不用坐标轴/刻度，保留 AxisBrush 仅为模板绑定一致。
    public static readonly DependencyProperty AxisBrushProperty = DependencyProperty.Register(
        nameof(AxisBrush), typeof(Brush), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GridBrushProperty = DependencyProperty.Register(
        nameof(GridBrush), typeof(Brush), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(Brushes.DarkGray, FrameworkPropertyMetadataOptions.AffectsRender));

    // 折线颜色必须是 DP：Global Constraints 要求颜色一律走 Themes/Colors.xaml 令牌，
    // 控件内硬编码 Brushes.SteelBlue 会让主题切换失效。默认值仅作无资源环境兜底。
    public static readonly DependencyProperty LineBrushProperty = DependencyProperty.Register(
        nameof(LineBrush), typeof(Brush), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StaleLineBrushProperty = DependencyProperty.Register(
        nameof(StaleLineBrush), typeof(Brush), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));

    // 本控件不绘制文字；FontSize 保留是为让卡片模板对三个图形控件用同一套绑定。
    public static readonly DependencyProperty FontSizeProperty = DependencyProperty.Register(
        nameof(FontSize), typeof(double), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(9.0, FrameworkPropertyMetadataOptions.AffectsRender),
        IsValidFontSize);

    public BenchTrendBuffer? Buffer
    {
        get => (BenchTrendBuffer?)GetValue(BufferProperty);
        set => SetValue(BufferProperty, value);
    }

    public int Revision
    {
        get => (int)GetValue(RevisionProperty);
        set => SetValue(RevisionProperty, value);
    }

    public long WindowMs
    {
        get => (long)GetValue(WindowMsProperty);
        set => SetValue(WindowMsProperty, value);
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

    public Brush LineBrush
    {
        get => (Brush)GetValue(LineBrushProperty);
        set => SetValue(LineBrushProperty, value);
    }

    public Brush StaleLineBrush
    {
        get => (Brush)GetValue(StaleLineBrushProperty);
        set => SetValue(StaleLineBrushProperty, value);
    }

    public double FontSize
    {
        get => (double)GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    /// <summary>测试钩子：完成一次实际绘制后自增。</summary>
    internal int RenderCount { get; private set; }

    /// <summary>测试钩子：最近一次绘制产生的折线段数。</summary>
    internal int LastSegmentCount { get; private set; }

    /// <summary>测试钩子：最近一次绘制实际画出的点数。</summary>
    internal int LastPointCount { get; private set; }

    /// <summary>测试钩子：复用数组的当前容量（验证按 Capacity 而非 Count 分配）。</summary>
    internal int ReusedArrayLengthForTests => _reused.Length;

    /// <summary>
    /// 折线画刷：只有正常态用强调色；停更、无数据、不可解码一律转灰。
    /// 与 Gauge/Bar 不同，趋势显示的是历史，非正常态不隐藏已有曲线，只换色。
    /// </summary>
    internal Brush LineBrushFor(BenchDisplayState state)
        => state == BenchDisplayState.Normal ? LineBrush : StaleLineBrush;

    private static bool IsValidFontSize(object value)
        => value is double size && double.IsFinite(size) && size > 0;

    /// <summary>
    /// 由尺寸、量程与缓冲算出渲染计划。尺寸非正或量程无效时返回 null（不绘制任何图形）；
    /// 缓冲为空时返回非 null 但 <see cref="TrendRenderPlan.Segments"/> 为空
    /// （量程虚线仍要画）。
    /// </summary>
    internal TrendRenderPlan? BuildTrendPlan(double width, double height)
    {
        if (!(width > 0) || !(height > 0)) return null;
        if (!double.IsFinite(Minimum) || !double.IsFinite(Maximum) || !(Maximum > Minimum))
            return null;

        var lineBrush = LineBrushFor(DisplayState);

        var buffer = Buffer;
        if (buffer is null || buffer.Count == 0)
            return new TrendRenderPlan(lineBrush, Array.Empty<TrendSegment>(), 0);

        if (_reused.Length < buffer.Count)
            _reused = new BenchTrendSample[buffer.Capacity];
        var span = _reused.AsSpan(0, buffer.Count);
        buffer.CopyTo(span);

        // 时间窗右端取「最新样本的时间戳」而非当前时间。这依赖 Task 10 的采样契约：
        // RefreshFeedback 必须在每一拍（含无 DBC / 无通道 / 快照缺失三条提前返回路径）
        // 都 Append 一个缺口样本，使 latest ≈ now。若漏采样，停更期间 latest 会停在旧值，
        // 重开面板后旧曲线会被完整画出，违反 spec §5.4「>30 s 重开为空」。
        var latest = span[^1].TimestampMs;
        var windowStart = latest - WindowMs;
        var windowSpan = (double)WindowMs;
        if (!(windowSpan > 0)) windowSpan = 1;

        var segments = new List<TrendSegment>();
        var points = new List<Point>();
        var totalPointCount = 0;

        void FlushSegment()
        {
            if (points.Count == 0) return;

            // 段的 x 区间在清空 points 之前统计，供测试断言缺口两侧互不重叠。
            var minX = points[0].X;
            var maxX = points[0].X;
            for (var k = 1; k < points.Count; k++)
            {
                var px = points[k].X;
                if (px < minX) minX = px;
                if (px > maxX) maxX = px;
            }

            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                ctx.BeginFigure(points[0], isFilled: false, isClosed: false);
                for (var k = 1; k < points.Count; k++)
                    ctx.LineTo(points[k], isStroked: true, isSmoothJoin: false);
            }
            geometry.Freeze();
            segments.Add(new TrendSegment(geometry, points.Count, minX, maxX));
            points.Clear();
        }

        for (var i = 0; i < span.Length; i++)
        {
            var sample = span[i];
            if (sample.TimestampMs < windowStart) continue;

            // 分段只由样本可绘制性决定；DisplayState 不参与（它只决定笔色）。
            if (!sample.HasValue || !double.IsFinite(sample.Value))
            {
                FlushSegment();
                continue;
            }

            // x 夹取是最后防线：正常契约下 Buffer 按时间顺序追加，被窗包含的样本
            // 必满足 ts >= windowStart，x 天然落在 [0, width]。只有时间戳乱序
            // （不在契约内）才会触发下界。fraction 的 clamp 则是 spec 明确要求。
            var x = Math.Clamp((sample.TimestampMs - windowStart) / windowSpan * width, 0, width);
            var fraction = Math.Clamp((sample.Value - Minimum) / (Maximum - Minimum), 0, 1);
            var y = height - fraction * height;
            points.Add(new Point(x, y));
            totalPointCount++;
        }

        FlushSegment();
        return new TrendRenderPlan(lineBrush, segments, totalPointCount);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        LastSegmentCount = 0;
        LastPointCount = 0;

        // 先铺一层透明矩形覆盖整个布局区域：WPF 对自绘 FrameworkElement 的命中测试
        // 只认实际绘制出的像素，两条虚线之间的大片空白是死区，ToolTip 在那里弹不出来
        // （spec §4.2 允许的唯一鼠标交互就是 ToolTip，死区等于功能失效）。
        drawingContext.DrawRectangle(Brushes.Transparent, null,
            new Rect(0, 0, ActualWidth, ActualHeight));

        var plan = BuildTrendPlan(ActualWidth, ActualHeight);
        if (plan is not { } p) return;

        // 量程上下限虚线：四态都画，颜色走 GridBrush；Pen 复用，避免每帧分配（spec §9.3）。
        var rangePen = RangePen();
        drawingContext.DrawLine(rangePen, new Point(0, 0), new Point(ActualWidth, 0));
        drawingContext.DrawLine(rangePen, new Point(0, ActualHeight),
            new Point(ActualWidth, ActualHeight));

        // 折线：分段与颜色全部来自 plan，此处只执行。
        var linePen = new Pen(p.LineBrush, 1.5);
        foreach (var segment in p.Segments)
            drawingContext.DrawGeometry(null, linePen, segment.Geometry);

        LastSegmentCount = p.Segments.Count;
        LastPointCount = p.TotalPointCount;
        RenderCount++;
    }

    /// <summary>量程虚线 Pen：画刷未变时复用上一帧的实例；可冻结则冻结。</summary>
    private Pen RangePen()
    {
        var brush = GridBrush;
        if (_rangePen is not null && ReferenceEquals(_rangePenBrush, brush)) return _rangePen;

        var pen = new Pen(brush, 1) { DashStyle = DashStyles.Dot };
        if (pen.CanFreeze) pen.Freeze();
        _rangePen = pen;
        _rangePenBrush = brush;
        return pen;
    }
}
