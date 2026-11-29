using System.Globalization;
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

    /// <summary>单条线的绘制决策：颜色、分段、点数。</summary>
    internal readonly record struct TrendLinePlan(
        Brush Brush,
        IReadOnlyList<TrendSegment> Segments,
        int PointCount);

    /// <summary>
    /// 图例的一行。常驻显示（spec §5.4）：无游标时 <see cref="Value"/> 是最近样本值，
    /// 有游标时是游标时刻的值；行数与位置恒定，只有值在变。
    /// </summary>
    internal readonly record struct LegendRow(
        string Name, string Value, Brush Brush, double Top);

    /// <summary>
    /// 一次绘制所需的全部决策结果。把「画几段、用什么色、图例写什么」从绘制动作里剥离，
    /// 让测试能直接断言决策（spec §8.4 禁止像素比对）。
    /// <para>
    /// <see cref="Lines"/> 里每条线的 <c>Segments</c> 为空表示该线当前没有可绘制的样本，
    /// 但量程虚线仍要画——这一点由 <see cref="BuildTrendPlan"/> 返回非 null 表达。
    /// </para>
    /// </summary>
    internal readonly record struct TrendRenderPlan(
        IReadOnlyList<TrendLinePlan> Lines,
        IReadOnlyList<LegendRow> Legend,
        int TotalPointCount);

    /// <summary>
    /// 每条线的复用数组，按需扩到对应 <see cref="BenchTrendBuffer.Capacity"/>（默认 1024）。
    /// 稳态下不再分配；只有换绑到容量更大的缓冲时才会再分配一次。
    /// <para>
    /// 不能按 Count 增长：缓冲每拍 Append 会让 Count 从 0 涨到 Capacity，按 Count 分配
    /// 等于在预热期逐帧重分配 + 整表拷贝（峰值约 24 KB/帧，10 张卡约 5–7 MB/s Gen0），
    /// 违反「零逐拍分配」约束。
    /// </para>
    /// </summary>
    private BenchTrendSample[][] _reused = Array.Empty<BenchTrendSample[]>();

    // 量程上下限虚线属静态层：网格色不变时逐帧相同（spec §9.3）。
    private Pen? _rangePen;
    private Brush? _rangePenBrush;

    // phase2 §5.1：一卡 N 信号 N 缓冲。Buffers[0] 恒为主信号。
    public static readonly DependencyProperty BuffersProperty = DependencyProperty.Register(
        nameof(Buffers), typeof(IReadOnlyList<BenchTrendBuffer>), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    // 与 Buffers 同序的显示名，只用于图例。
    public static readonly DependencyProperty SignalNamesProperty = DependencyProperty.Register(
        nameof(SignalNames), typeof(IReadOnlyList<string>), typeof(BenchTrendPlot),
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

    // phase2 §6.2：四条线各一个画笔 DP（不是列表 DP——DynamicResource 只能绑单个 DP 值）。
    // 默认值仅作无资源环境兜底；生产由 XAML 绑调色板令牌。
    public static readonly DependencyProperty OverlayBrush2Property = DependencyProperty.Register(
        nameof(OverlayBrush2), typeof(Brush), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty OverlayBrush3Property = DependencyProperty.Register(
        nameof(OverlayBrush3), typeof(Brush), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty OverlayBrush4Property = DependencyProperty.Register(
        nameof(OverlayBrush4), typeof(Brush), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    // 本控件不绘制文字；FontSize 保留是为让卡片模板对三个图形控件用同一套绑定。
    public static readonly DependencyProperty FontSizeProperty = DependencyProperty.Register(
        nameof(FontSize), typeof(double), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(9.0, FrameworkPropertyMetadataOptions.AffectsRender),
        IsValidFontSize);

    public IReadOnlyList<BenchTrendBuffer>? Buffers
    {
        get => (IReadOnlyList<BenchTrendBuffer>?)GetValue(BuffersProperty);
        set => SetValue(BuffersProperty, value);
    }

    public IReadOnlyList<string>? SignalNames
    {
        get => (IReadOnlyList<string>?)GetValue(SignalNamesProperty);
        set => SetValue(SignalNamesProperty, value);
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

    public Brush OverlayBrush2
    {
        get => (Brush)GetValue(OverlayBrush2Property);
        set => SetValue(OverlayBrush2Property, value);
    }

    public Brush OverlayBrush3
    {
        get => (Brush)GetValue(OverlayBrush3Property);
        set => SetValue(OverlayBrush3Property, value);
    }

    public Brush OverlayBrush4
    {
        get => (Brush)GetValue(OverlayBrush4Property);
        set => SetValue(OverlayBrush4Property, value);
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

    /// <summary>测试钩子：主信号那条复用数组的当前容量（验证按 Capacity 而非 Count 分配）。</summary>
    internal int ReusedArrayLengthForTests => _reused.Length > 0 ? _reused[0].Length : 0;

    /// <summary>
    /// 折线画刷：只有正常态用强调色；停更、无数据、不可解码一律转灰。
    /// 与 Gauge/Bar 不同，趋势显示的是历史，非正常态不隐藏已有曲线，只换色。
    /// </summary>
    internal Brush LineBrushFor(BenchDisplayState state)
        => state == BenchDisplayState.Normal ? LineBrush : StaleLineBrush;

    private static bool IsValidFontSize(object value)
        => value is double size && double.IsFinite(size) && size > 0;

    /// <summary>
    /// 由尺寸、量程与全部线的缓冲算出渲染计划。尺寸非正或量程无效时返回 null（不绘制任何图形）；
    /// 缓冲为空时返回非 null 但各线 <c>Segments</c> 为空（量程虚线仍要画）。
    /// </summary>
    internal TrendRenderPlan? BuildTrendPlan(double width, double height)
    {
        if (!(width > 0) || !(height > 0)) return null;
        if (!double.IsFinite(Minimum) || !double.IsFinite(Maximum) || !(Maximum > Minimum))
            return null;

        var buffers = Buffers;
        if (buffers is null || buffers.Count == 0)
            return new TrendRenderPlan(
                Array.Empty<TrendLinePlan>(), Array.Empty<LegendRow>(), 0);

        if (_reused.Length < buffers.Count)
            Array.Resize(ref _reused, buffers.Count);

        // 时间窗右端取「最新样本的时间戳」而非当前时间。这依赖采样契约：
        // RefreshFeedback 必须在每一拍（含无 DBC / 无通道 / 快照缺失三条提前返回路径）
        // 都 Append 一个缺口样本，使 latest ≈ now。若漏采样，停更期间 latest 会停在旧值，
        // 重开面板后旧曲线会被完整画出，违反 spec §5.4「>30 s 重开为空」。
        // 多线共用同一右端：各线采样时刻相同（同一次 RefreshFeedback），取主信号即可。
        var mainSpan = CopyLine(buffers[0], 0);
        var latest = mainSpan.Length > 0 ? mainSpan[^1].TimestampMs : 0L;
        var windowStart = latest - WindowMs;
        var windowSpan = (double)WindowMs;
        if (!(windowSpan > 0)) windowSpan = 1;

        var lines = new List<TrendLinePlan>(buffers.Count);
        var legendSource = new List<(string Name, double? Value, Brush Brush)>(buffers.Count);
        var totalPointCount = 0;

        for (var lineIndex = 0; lineIndex < buffers.Count; lineIndex++)
        {
            var span = lineIndex == 0 ? mainSpan : CopyLine(buffers[lineIndex], lineIndex);
            var brush = LineBrushAt(lineIndex);
            var segments = BuildSegments(span, windowStart, windowSpan, width, height,
                out var pointCount);
            totalPointCount += pointCount;
            lines.Add(new TrendLinePlan(brush, segments, pointCount));

            // 图例值取「窗内最后一个有效样本」：无游标时这就是用户要看的最近读数。
            legendSource.Add((NameAt(lineIndex), LastValue(span, windowStart), brush));
        }

        var legend = BuildLegend(legendSource, height);
        return new TrendRenderPlan(lines, legend, totalPointCount);
    }

    /// <summary>把第 <paramref name="lineIndex"/> 条线的样本拷进该线的复用数组，返回有效切片。</summary>
    private ReadOnlySpan<BenchTrendSample> CopyLine(BenchTrendBuffer buffer, int lineIndex)
    {
        if (buffer.Count == 0) return ReadOnlySpan<BenchTrendSample>.Empty;
        // Array.Resize 补的是 null 元素，首次访问某条线时必须先分配。
        var reused = _reused[lineIndex];
        if (reused is null || reused.Length < buffer.Count)
        {
            reused = new BenchTrendSample[buffer.Capacity];
            _reused[lineIndex] = reused;
        }

        var span = reused.AsSpan(0, buffer.Count);
        buffer.CopyTo(span);
        return span;
    }

    /// <summary>单条线分段：缺口（HasValue 为 false 或值非有限）处断开，绝不插值补点。</summary>
    private List<TrendSegment> BuildSegments(
        ReadOnlySpan<BenchTrendSample> span, long windowStart, double windowSpan,
        double width, double height, out int pointCount)
    {
        var segments = new List<TrendSegment>();
        var points = new List<Point>();
        var count = 0;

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

            // x 夹取是最后防线：正常契约下缓冲按时间顺序追加，被窗包含的样本
            // 必满足 ts >= windowStart，x 天然落在 [0, width]。只有时间戳乱序
            // （不在契约内）才会触发下界。fraction 的 clamp 则是 spec 明确要求。
            var x = Math.Clamp((sample.TimestampMs - windowStart) / windowSpan * width, 0, width);
            var fraction = Math.Clamp((sample.Value - Minimum) / (Maximum - Minimum), 0, 1);
            var y = height - fraction * height;
            points.Add(new Point(x, y));
            count++;
        }

        FlushSegment();
        pointCount = count;
        return segments;
    }

    /// <summary>窗内最后一个有效样本的值；没有则 null（图例显示「—」）。</summary>
    private static double? LastValue(ReadOnlySpan<BenchTrendSample> span, long windowStart)
    {
        for (var i = span.Length - 1; i >= 0; i--)
        {
            var sample = span[i];
            if (sample.TimestampMs < windowStart) break;
            if (sample.HasValue && double.IsFinite(sample.Value)) return sample.Value;
        }
        return null;
    }

    /// <summary>图例行高。spec §5.4 要求用实测高度判断，这里取 9px 字号下的保守值。</summary>
    private const double LegendRowHeight = 12;

    /// <summary>
    /// 图例：常驻显示（spec §5.4）。放不下时固定退化为「只留主信号一行」，
    /// 不退化成彩色短标记——188×56 下后者会与曲线重叠且无法读出数值。
    /// </summary>
    private static List<LegendRow> BuildLegend(
        List<(string Name, double? Value, Brush Brush)> lines, double height)
    {
        var maxRows = Math.Max(1, (int)(height / LegendRowHeight));
        var count = Math.Min(lines.Count, maxRows);
        var rows = new List<LegendRow>(count);

        for (var i = 0; i < count; i++)
        {
            var (name, value, brush) = lines[i];
            rows.Add(new LegendRow(
                name,
                value is { } v ? v.ToString("G4", CultureInfo.CurrentCulture) : "—",
                brush,
                Top: i * LegendRowHeight));
        }
        return rows;
    }

    /// <summary>第 <paramref name="index"/> 条线在正常态用哪个画刷（phase2 §6.2）。</summary>
    private Brush BrushForLine(int index)
        => index switch
        {
            0 => LineBrush,
            1 => OverlayBrush2,
            2 => OverlayBrush3,
            _ => OverlayBrush4,
        };

    /// <summary>非正常态一律转灰：趋势显示历史，不隐藏已有曲线，只换色。</summary>
    private Brush LineBrushAt(int index)
        => DisplayState == BenchDisplayState.Normal ? BrushForLine(index) : StaleLineBrush;

    /// <summary>图例里显示的名字；缺名字时退回序号，不让整行空白。</summary>
    private string NameAt(int index)
    {
        var names = SignalNames;
        if (names is not null && index < names.Count && !string.IsNullOrWhiteSpace(names[index]))
            return names[index];
        return index == 0 ? "主信号" : $"#{index + 1}";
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
        // 每条线一个 Pen（颜色不同），不跨线复用。
        var segmentCount = 0;
        foreach (var line in p.Lines)
        {
            if (line.Segments.Count == 0) continue;
            var linePen = new Pen(line.Brush, 1.5);
            if (linePen.CanFreeze) linePen.Freeze();
            foreach (var segment in line.Segments)
                drawingContext.DrawGeometry(null, linePen, segment.Geometry);
            segmentCount += line.Segments.Count;
        }

        // 图例：常驻（spec §5.4）。左侧小色块用行色，文字统一用 GridBrush，
        // 避免为图例文字再加一个 DP。
        DrawLegend(drawingContext, p.Legend);

        LastSegmentCount = segmentCount;
        LastPointCount = p.TotalPointCount;
        RenderCount++;
    }

    /// <summary>画常驻图例：每行左侧 6×6 色块，右侧「名字 值」。</summary>
    private void DrawLegend(DrawingContext dc, IReadOnlyList<LegendRow> rows)
    {
        if (rows.Count == 0) return;

        var textBrush = GridBrush;
        var typeface = new Typeface("Segoe UI");
        var size = FontSize;

        foreach (var row in rows)
        {
            var swatch = new Rect(0, row.Top + 3, 6, 6);
            dc.DrawRectangle(row.Brush, null, swatch);

            var text = new FormattedText(
                $"{row.Name} {row.Value}",
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                typeface, size, textBrush,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(text, new Point(9, row.Top));
        }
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
