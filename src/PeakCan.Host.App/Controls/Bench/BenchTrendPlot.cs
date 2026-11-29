using System.Globalization;
using System.Windows;
using System.Windows.Input;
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
    /// <para>
    /// <see cref="IsMerged"/> 为 true 表示这是退化分支里的「其余线合并行」：
    /// 此时 <see cref="Name"/> 是合并说明、<see cref="Value"/> 为空、
    /// <see cref="MergedBrushes"/> 是要并排画出的色块（spec §5.4 的退化形态）。
    /// </para>
    /// </summary>
    internal readonly record struct LegendRow(
        string Name, string Value, Brush Brush, double Top,
        bool IsMerged = false, IReadOnlyList<Brush>? MergedBrushes = null,
        string Unit = "", string MergedSummary = "");

    /// <summary>
    /// 一次绘制所需的全部决策结果。把「画几段、用什么色、图例写什么」从绘制动作里剥离，
    /// 让测试能直接断言决策（spec §8.4 禁止像素比对）。
    /// <para>
    /// <see cref="Lines"/> 里每条线的 <c>Segments</c> 为空表示该线当前没有可绘制的样本，
    /// 但量程虚线仍要画——这一点由 <see cref="BuildTrendPlan"/> 返回非 null 表达。
    /// </para>
    /// <para>
    /// <see cref="LegendNameMaxWidth"/> 与 <see cref="LegendValueColumnWidth"/> 是图例的
    /// 列布局（spec §5.4）：名字按前者截断，值在后者里右对齐。两者由实测文字宽度算出，
    /// 不用硬编码常量——DPI 与字体回退都会改变它们。
    /// </para>
    /// </summary>
    internal readonly record struct TrendRenderPlan(
        IReadOnlyList<TrendLinePlan> Lines,
        IReadOnlyList<LegendRow> Legend,
        int TotalPointCount,
        double? CursorLineX,
        double LegendNameMaxWidth = 0,
        double LegendValueColumnWidth = 0,
        double LegendRowHeight = 0);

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

    // 与 Buffers 同序的单位，只用于图例行悬停提示。
    // 图例本身放不下单位（spec §5.4），而叠加线的单位没有别处可看——
    // 大号读回值与卡片 ToolTip 都只显示主信号。
    public static readonly DependencyProperty SignalUnitsProperty = DependencyProperty.Register(
        nameof(SignalUnits), typeof(IReadOnlyList<string>), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RevisionProperty = DependencyProperty.Register(
        nameof(Revision), typeof(int), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    // TwoWay：滚轮缩放改的窗口大小要写回 VM 并落盘（spec §10 第 6 条）。
    public static readonly DependencyProperty WindowMsProperty = DependencyProperty.Register(
        nameof(WindowMs), typeof(long), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(30_000L,
            FrameworkPropertyMetadataOptions.AffectsRender
            | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    // phase2 §5.2：视窗右端。null = 跟随最新样本；滚轮缩放后置为具体时刻以退出跟随。
    public static readonly DependencyProperty ViewEndMsProperty = DependencyProperty.Register(
        nameof(ViewEndMs), typeof(long?), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    // phase2 §5.3：游标横坐标。NaN = 没有游标。
    public static readonly DependencyProperty CursorXProperty = DependencyProperty.Register(
        nameof(CursorX), typeof(double), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));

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

    /// <summary>与 <see cref="Buffers"/> 同序的单位，仅用于图例行悬停提示。</summary>
    public IReadOnlyList<string>? SignalUnits
    {
        get => (IReadOnlyList<string>?)GetValue(SignalUnitsProperty);
        set => SetValue(SignalUnitsProperty, value);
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

    public long? ViewEndMs
    {
        get => (long?)GetValue(ViewEndMsProperty);
        set => SetValue(ViewEndMsProperty, value);
    }

    public double CursorX
    {
        get => (double)GetValue(CursorXProperty);
        set => SetValue(CursorXProperty, value);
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

    /// <summary>测试钩子：累计新建的图例文本条数（名字 + 值分开计）。</summary>
    internal int LegendTextBuildCount { get; private set; }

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
                Array.Empty<TrendLinePlan>(), Array.Empty<LegendRow>(), 0, null);

        if (_reused.Length < buffers.Count)
            Array.Resize(ref _reused, buffers.Count);

        // 时间窗右端：ViewEndMs 为 null 时跟随最新样本，否则用用户缩放/平移后的位置。
        // 跟随模式下取「最新样本的时间戳」而非当前时间——这依赖采样契约：
        // RefreshFeedback 必须在每一拍（含无 DBC / 无通道 / 快照缺失三条提前返回路径）
        // 都 Append 一个缺口样本，使 latest ≈ now。若漏采样，停更期间 latest 会停在旧值，
        // 重开面板后旧曲线会被完整画出，违反 spec §5.4「>30 s 重开为空」。
        var mainSpan = CopyLine(buffers[0], 0);
        var windowEnd = ViewEndMs ?? (mainSpan.Length > 0 ? mainSpan[^1].TimestampMs : 0L);
        var windowStart = windowEnd - WindowMs;
        var windowSpan = (double)WindowMs;
        if (!(windowSpan > 0)) windowSpan = 1;

        // 有游标时图例显示游标时刻的值；无游标时显示窗内最后一个有效样本。
        // 只有「值」变，行数与布局恒定（spec §5.4）。
        var cursorX = CursorX;
        var hasCursor = double.IsFinite(cursorX);
        var cursorTime = hasCursor ? TimeAtX(cursorX) : 0L;

        var lines = new List<TrendLinePlan>(buffers.Count);
        var legendSource = new List<(string Name, double? Value, Brush Brush, string Unit)>(buffers.Count);
        var totalPointCount = 0;

        for (var lineIndex = 0; lineIndex < buffers.Count; lineIndex++)
        {
            var span = lineIndex == 0 ? mainSpan : CopyLine(buffers[lineIndex], lineIndex);
            var brush = LineBrushAt(lineIndex);
            var segments = BuildSegments(span, windowStart, windowEnd, windowSpan, width, height,
                out var pointCount);
            totalPointCount += pointCount;
            lines.Add(new TrendLinePlan(brush, segments, pointCount));

            var legendValue = hasCursor
                ? ValueAt(lineIndex, cursorTime)
                : LastValue(span, windowStart);
            legendSource.Add((NameAt(lineIndex), legendValue, brush, UnitAt(lineIndex)));
        }

        var legend = BuildLegend(legendSource, width, height,
            out var legendNameMaxWidth, out var legendValueColumnWidth, out var legendRowHeight);
        // 游标竖线：夹进绘图区，不能画到邻居卡片上。
        var cursorLineX = hasCursor ? Math.Clamp(cursorX, 0, width) : (double?)null;
        return new TrendRenderPlan(lines, legend, totalPointCount, cursorLineX,
            legendNameMaxWidth, legendValueColumnWidth, legendRowHeight);
    }

    private const long MinWindowMs = 2_000;
    private const long MaxWindowMs = 600_000;

    /// <summary>
    /// 视窗右端。<see cref="ViewEndMs"/> 为 null 时跟随最新样本。
    /// 与 <see cref="BuildTrendPlan"/> 共用同一份计算，否则「按 x 换算的时刻」与
    /// 「实际画出的位置」会不一致，游标读数会偏。
    /// </summary>
    private long ResolveWindowEnd()
    {
        var buffers = Buffers;
        if (buffers is null || buffers.Count == 0) return ViewEndMs ?? 0;
        if (ViewEndMs is { } fixedEnd) return fixedEnd;

        // 各线采样时刻相同（同一次 RefreshFeedback），取主信号即可；
        // 主信号为空时退回任意非空线，避免退化成 0。
        var main = LatestTimestamp(buffers[0]);
        if (main > 0 || buffers[0].Count > 0) return main;
        for (var i = 1; i < buffers.Count; i++)
        {
            var ts = LatestTimestamp(buffers[i]);
            if (buffers[i].Count > 0) return ts;
        }
        return 0;
    }

    private static long LatestTimestamp(BenchTrendBuffer buffer) => buffer.LatestTimestampMs;

    /// <summary>
    /// 换算用的宽度。<see cref="ActualWidth"/> 只在完成布局后才有值；
    /// 测试直接构造控件（未入视觉树）时退回显式 <see cref="FrameworkElement.Width"/>，
    /// 两者在生产中相等（XAML 设了固定宽）。
    /// </summary>
    private double PlotWidth => ActualWidth > 0 ? ActualWidth : Width;

    /// <summary>横坐标 → 绝对时间戳。与绘制用同一份窗口换算。</summary>
    internal long TimeAtX(double x)
    {
        var width = PlotWidth;
        if (!(width > 0)) return 0;
        var end = ResolveWindowEnd();
        var start = end - WindowMs;
        // 四舍五入而非截断：缩放要 round-trip 一次（TimeAtX → ViewEndMs → TimeAtX），
        // 每次截断都会单向丢不到 1ms，累积起来锚点会漂。
        return start + (long)Math.Round(x / width * WindowMs);
    }

    /// <summary>绝对时间戳 → 横坐标。游标读数与刻度都要用它。</summary>
    internal double XAtTime(long timestampMs)
    {
        var width = PlotWidth;
        if (!(width > 0)) return 0;
        if (WindowMs <= 0) return 0;
        var end = ResolveWindowEnd();
        var start = end - WindowMs;
        return (double)(timestampMs - start) / WindowMs * width;
    }

    /// <summary>
    /// 在横坐标 <paramref name="x"/> 处应用一次滚轮缩放。
    /// 测试直接调它：STA 离屏窗口没有真实鼠标位置，构造 MouseWheelEventArgs 也拿不到坐标。
    /// </summary>
    internal void ApplyWheelAt(double x, int delta)
    {
        // 1. 先记下光标处的绝对时间：缩放后它必须仍落在同一个 x 上。
        //    必须在改 WindowMs 之前算——否则 TimeAtX 已用新窗口，锚点就漂了。
        var anchoredTime = TimeAtX(x);

        // 2. 改窗口大小（每格 4/5 或 5/4，夹到 2s..10min）。
        var next = delta > 0 ? WindowMs * 4 / 5 : WindowMs * 5 / 4;
        WindowMs = Math.Clamp(next, MinWindowMs, MaxWindowMs);

        // 3. 退出跟随，并按锚点反推新右端：x 占宽度的比例 r，右端 = t + (1 - r) * WindowMs。
        var width = PlotWidth;
        var ratio = width > 0 ? x / width : 0.5;
        var candidate = anchoredTime + (long)Math.Round((1 - ratio) * WindowMs);

        // 4. 与 PanBy 共用同一套数据边界夹取。不夹的话，数据只有 5 秒而窗口 30 秒时，
        //    在最左端放大会把整个窗口推到数据之外，用户看到一片空白，无法判断是没数据还是坏了。
        ViewEndMs = ClampViewEnd(candidate);
    }

    /// <summary>
    /// 把视窗右端夹进 [oldest + min(WindowMs, available), latest]。
    /// 缩放与平移必须共用这一份，否则两条路径的边界语义会分叉。
    /// </summary>
    private long ClampViewEnd(long candidate)
    {
        var buffers = Buffers;
        if (buffers is null || buffers.Count == 0) return candidate;

        var oldest = long.MaxValue;
        var latest = long.MinValue;
        for (var i = 0; i < buffers.Count; i++)
        {
            var buffer = buffers[i];
            if (buffer.Count == 0) continue;
            var earliest = EarliestTimestamp(buffer);
            var last = LatestTimestamp(buffer);
            if (earliest < oldest) oldest = earliest;
            if (last > latest) latest = last;
        }
        if (oldest == long.MaxValue) return candidate;   // 全部为空，无边界可夹

        var available = latest - oldest;
        var lower = oldest + Math.Min(WindowMs, available);
        return Math.Clamp(candidate, Math.Min(lower, latest), latest);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        ApplyWheelAt(e.GetPosition(this).X, e.Delta);
        e.Handled = true;
    }

    /// <summary>可见窗口 [start, end]。数据不足时左侧留白，窗口大小不压缩。</summary>
    internal (long Start, long End) VisibleWindow()
    {
        var end = ResolveWindowEnd();
        return (end - WindowMs, end);
    }

    /// <summary>
    /// 按像素平移。右端夹到 [oldest + min(WindowMs, available), latest]：
    /// 左边界保证窗口至少还压着一段数据（不是整窗落在数据之前），
    /// 右边界保证不越过最新样本（那里没有数据，拖过去只有空白）。
    /// </summary>
    internal void PanBy(double deltaX)
    {
        var width = PlotWidth;
        if (!(width > 0)) return;
        var buffers = Buffers;
        if (buffers is null || buffers.Count == 0) return;

        // 起点：已退出跟随时用 ViewEndMs，否则用最新样本（即当前可见右端）。
        var current = ResolveWindowEnd();
        var end = current - (long)Math.Round(deltaX / width * WindowMs);
        ViewEndMs = ClampViewEnd(end);
    }

    private static long EarliestTimestamp(BenchTrendBuffer buffer) => buffer.OldestTimestampMs;

    /// <summary>回到跟随最新（双击左键）。</summary>
    internal void ResetView() => ViewEndMs = null;

    /// <summary>
    /// 指定时间戳处某条线的值。取时间戳<b>最接近</b>的样本——不是「最近一个样本」：
    /// 缩放后光标落在两个样本之间时，两者会读出不同的值。
    /// 窗外、缓冲为空、缺口样本都返回 null（图例显示「—」）。
    /// </summary>
    internal double? ValueAt(int lineIndex, long timestampMs)
    {
        var buffers = Buffers;
        if (buffers is null || lineIndex < 0 || lineIndex >= buffers.Count) return null;
        var buffer = buffers[lineIndex];
        if (buffer.Count == 0) return null;

        var (start, end) = VisibleWindow();
        if (timestampMs < start || timestampMs > end) return null;

        // 索引访问而非整表拷贝：游标每帧对每条线调一次，拷贝会每次分配整条缓冲。
        var best = -1;
        var bestDelta = long.MaxValue;
        for (var i = 0; i < buffer.Count; i++)
        {
            var delta = Math.Abs(buffer[i].TimestampMs - timestampMs);
            if (delta < bestDelta) { bestDelta = delta; best = i; }
        }
        return best < 0 || !buffer[best].HasValue ? null : buffer[best].Value;
    }

    // 右键拖拽平移。用右键是因为左键留给将来的选点/游标；在趋势控件上右键让位给平移，
    // 卡片菜单仍可从卡头/读数行右键打开。
    private Point? _panOrigin;

    /// <summary>本次右键按下后是否真的移动过。区分「右键单击」与「右键拖拽」。</summary>
    private bool _hasPanned;

    /// <summary>像素阈值：小于它的位移视为手抖，不算拖拽。</summary>
    private const double PanThresholdPx = 3;

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        _panOrigin = e.GetPosition(this);
        _hasPanned = false;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        var position = e.GetPosition(this);
        if (_panOrigin is { } origin && e.RightButton == MouseButtonState.Pressed)
        {
            var dx = position.X - origin.X;
            if (!_hasPanned && Math.Abs(dx) < PanThresholdPx) return;

            _hasPanned = true;
            PanBy(dx);
            _panOrigin = position;
            return;
        }

        // 非平移时更新游标：图例读数跟着走（spec §5.4）。
        CursorX = position.X;

        // 悬停到图例某行时给出该信号的完整名与单位（图例本身放不下单位）。
        UpdateLegendToolTip(position.Y);

    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        CursorX = double.NaN;
        ToolTip = null;
    }

    /// <summary>
    /// 测试钩子：模拟「右键按下后鼠标移动了 dx 像素」。
    /// 走与 <see cref="OnMouseMove"/> 相同的 <c>_hasPanned</c> 判定——
    /// 离屏窗口的合成 MouseMove 事件拿不到真实坐标，直接调 PanBy 又会绕过这个标志。
    /// </summary>
    internal void ApplyPanForTests(double dx)
    {
        if (_panOrigin is not { } origin) return;
        _hasPanned = true;
        PanBy(dx);
        _panOrigin = new Point(origin.X + dx, origin.Y);
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        // 只有真的拖过才吃掉 up：ContextMenuService 在 MouseRightButtonUp 上打开菜单，
        // 不吃掉的话拖完立刻弹菜单盖住结果；但没拖的单击必须放行，否则卡片菜单打不开。
        var wasPanning = _hasPanned;
        _panOrigin = null;
        _hasPanned = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (wasPanning) e.Handled = true;
    }

    // FrameworkElement 没有 OnMouseDoubleClick（那是 Control 的成员），
    // 双击要自己从 MouseLeftButtonDown 的 ClickCount 判断。
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.ClickCount != 2) return;
        ResetView();
        e.Handled = true;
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
        ReadOnlySpan<BenchTrendSample> span, long windowStart, long windowEnd,
        double windowSpan, double width, double height, out int pointCount)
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
            // 上界必须显式过滤：缩放/平移冻结右端后，晚于 windowEnd 的样本会映射成
            // x > width，再被下面的 Clamp 夹到 x == width，在右边缘堆成一条竖线。
            if (sample.TimestampMs > windowEnd) continue;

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

    /// <summary>
    /// 图例字体。构造一次复用：<see cref="Typeface"/> 是不可变的，每帧 new 两个纯属浪费
    /// （spec §5.4 接受图例文字每帧重建，但没接受连字体对象也重建）。
    /// </summary>
    private static readonly Typeface LegendTypeface = new("Segoe UI");

    /// <summary>
    /// 图例名字的文本缓存。名字是固定短串（信号名），布局只在字号/DPI/列宽/画刷变化时失效；
    /// 值每帧在变，不进缓存（spec §5.4 的「每帧最多重建 4 条」正好留给值）。
    /// </summary>
    private readonly BenchTextCache _legendNameCache = new();

    /// <summary>
    /// 图例左侧色块宽度与色块到文字的间距。
    /// </summary>
    private const double LegendSwatchWidth = 6;
    private const double LegendTextLeft = 9;

    /// <summary>
    /// 图例值列占可用宽度的比例。spec §5.4 要求「右侧值右对齐、固定列宽」：
    /// 值最多 4 位有效数字（如 <c>6553.5</c>），约 34px；取 30% 在 188px 宽下约 53px，
    /// 留出余量给 125%/150% DPI 与字体回退。
    /// </summary>
    private const double LegendValueColumnRatio = 0.30;

    /// <summary>
    /// 图例：常驻显示（spec §5.4）。
    /// <para>
    /// 布局规则（全部由实测文字高度/宽度驱动，不硬编码行高）：
    /// </para>
    /// <list type="number">
    /// <item>正常：每线一行，左侧短名截断、右侧值右对齐。</item>
    /// <item>放不下全部行但放得下 2 行：退化为「主信号完整一行 + 其余线合并成一行彩色短标记」。</item>
    /// <item>连 2 行都放不下：只留主信号一行，不画到卡片外面。</item>
    /// </list>
    /// </summary>
    private List<LegendRow> BuildLegend(
        List<(string Name, double? Value, Brush Brush, string Unit)> lines,
        double width, double height,
        out double nameMaxWidth, out double valueColumnWidth, out double rowHeightOut)
    {
        nameMaxWidth = 0;
        valueColumnWidth = 0;
        rowHeightOut = 0;
        if (lines.Count == 0) return new List<LegendRow>(0);

        var typeface = LegendTypeface;
        var size = FontSize;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // 行高用实测值：DPI、字体回退、字号都会改变它，硬编码 12px 在 150% 缩放下会溢出。
        var lineHeight = Measure("Ag", typeface, size, dpi).Height;
        var rowHeight = Math.Max(1, lineHeight + 1);   // +1 给行间留一点呼吸
        rowHeightOut = rowHeight;
        var maxRows = Math.Max(1, (int)(height / rowHeight));

        // 值列宽度按最宽的期望值实测，而不是拍一个常量。
        valueColumnWidth = Math.Max(
            Measure("-6553.5", typeface, size, dpi).WidthIncludingTrailingWhitespace,
            width * LegendValueColumnRatio);
        valueColumnWidth = Math.Min(valueColumnWidth, width * 0.6);
        nameMaxWidth = Math.Max(0, width - LegendTextLeft - valueColumnWidth - 2);

        var rows = new List<LegendRow>(Math.Min(lines.Count, maxRows));

        if (lines.Count <= maxRows)
        {
            for (var i = 0; i < lines.Count; i++)
            {
                var (name, value, brush, unit) = lines[i];
                rows.Add(new LegendRow(name, FormatLegendValue(value), brush, Top: i * rowHeight,
                    Unit: unit));
            }
            return rows;
        }

        // 退化分支（spec §5.4 明文规定，不是暗开关）：
        // 主信号完整一行 + 其余线合并成一行彩色短标记。
        var (mainName, mainValue, mainBrush, mainUnit) = lines[0];
        rows.Add(new LegendRow(mainName, FormatLegendValue(mainValue), mainBrush, Top: 0,
            Unit: mainUnit));

        if (maxRows >= 2)
        {
            var merged = new Brush[lines.Count - 1];
            for (var i = 1; i < lines.Count; i++) merged[i - 1] = lines[i].Brush;

            // 合并行只画色块、不写名字（188px 放不下），所以要把被合并的信号名与单位
            // 记进 MergedSummary，由悬停提示列出来——否则退化形态下用户完全无从得知
            // 另外几条线是什么。ToolTip 不受宽度限制。
            var summary = string.Join(" · ", lines.Skip(1).Select(l =>
                string.IsNullOrWhiteSpace(l.Unit) ? l.Name : $"{l.Name} ({l.Unit})"));

            rows.Add(new LegendRow(
                Name: $"+{merged.Length}",
                Value: string.Empty,
                Brush: mainBrush,
                Top: rowHeight,
                IsMerged: true,
                MergedBrushes: merged,
                MergedSummary: summary));
        }
        return rows;
    }

    private static string FormatLegendValue(double? value)
        => value is { } v ? v.ToString("G4", CultureInfo.CurrentCulture) : "—";

    /// <summary>用真实 DPI 与字体实测一段文字，供图例布局算行高与列宽。</summary>
    private static FormattedText Measure(
        string text, Typeface typeface, double fontSize, double pixelsPerDip)
        => new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            typeface, fontSize, Brushes.Black, pixelsPerDip);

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

    /// <summary>第 <paramref name="index"/> 条线的单位；没绑定或缺项时为空串。</summary>
    private string UnitAt(int index)
    {
        var units = SignalUnits;
        if (units is null || index >= units.Count) return string.Empty;
        return units[index] ?? string.Empty;
    }

    /// <summary>
    /// 悬停到图例某一行时，把该行的「完整名 + 单位」设成控件 ToolTip。
    /// <para>
    /// 为什么用控件自身的 ToolTip 而不是每行一个：图例是 <c>OnRender</c> 里画出来的，
    /// 没有子元素，挂不上逐行 ToolTip。悬停判定按 y 落在哪一行算。
    /// </para>
    /// <para>
    /// 为什么不带当前值：游标跟着鼠标走，值每秒变几十次，ToolTip 会不停重建并闪烁；
    /// 值本来就在图例行里显示着，这里只补图例放不下的信息（单位）。
    /// </para>
    /// </summary>
    private void UpdateLegendToolTip(double y)
    {
        var plan = _lastLegendPlan;
        if (plan is null) return;

        var rows = plan.Value.Legend;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            // 行高 = 下一行的 Top - 本行 Top；最后一行用实测行高兜底。
            var bottom = i + 1 < rows.Count ? rows[i + 1].Top : row.Top + plan.Value.LegendRowHeight;
            if (y < row.Top || y >= bottom) continue;

            if (row.IsMerged)
            {
                // 合并行在图上只有色块，名字与单位全靠这里补出来。
                var mergedText = string.IsNullOrWhiteSpace(row.MergedSummary)
                    ? row.Name
                    : row.MergedSummary;
                if (!Equals(ToolTip, mergedText)) ToolTip = mergedText;
                return;
            }

            // 先比较再赋值：鼠标移动每秒几十次，内容没变时不该反复写 DP。
            var text = string.IsNullOrWhiteSpace(row.Unit)
                ? row.Name
                : $"{row.Name} ({row.Unit})";
            if (!Equals(ToolTip, text)) ToolTip = text;
            return;
        }

        ToolTip = null;
    }

    /// <summary>最近一次绘制的 plan，供悬停判定用（不参与渲染决策）。</summary>
    private TrendRenderPlan? _lastLegendPlan;

    /// <summary>测试钩子：模拟鼠标在控件内 y 坐标处的悬停。</summary>
    internal void ApplyLegendHoverForTests(double y) => UpdateLegendToolTip(y);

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
        if (plan is not { } p)
        {
            _lastLegendPlan = null;
            return;
        }

        // 悬停判定需要知道每行的 Top 与行高。行高直接取 plan 里的实测值——
        // 不靠「相邻两行 Top 之差」推算：只有 1 行时推不出来，大字号下最后一行
        // 会留一段看得见却弹不出提示的死带。
        _lastLegendPlan = p;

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

        // 游标竖线（验收 #18 的判据「竖线跟随鼠标」）：画在折线之上、图例之下，
        // 让用户知道图例里那串读数对应哪一刻。
        if (p.CursorLineX is { } cursorLineX)
        {
            var cursorPen = new Pen(GridBrush, 1) { DashStyle = DashStyles.Dash };
            if (cursorPen.CanFreeze) cursorPen.Freeze();
            drawingContext.DrawLine(cursorPen,
                new Point(cursorLineX, 0), new Point(cursorLineX, ActualHeight));
        }

        // 图例：常驻（spec §5.4）。左侧小色块用行色，文字统一用 GridBrush，
        // 避免为图例文字再加一个 DP。
        DrawLegend(drawingContext, p);

        LastSegmentCount = segmentCount;
        LastPointCount = p.TotalPointCount;
        RenderCount++;
    }

    /// <summary>
    /// 画常驻图例（spec §5.4）：每行左侧色块，名字按剩余宽度截断，
    /// 值在右侧固定列里右对齐。合并行画多个并排色块，不写值。
    /// </summary>
    private void DrawLegend(DrawingContext dc, TrendRenderPlan plan)
    {
        var rows = plan.Legend;
        if (rows.Count == 0) return;

        var textBrush = GridBrush;
        var typeface = LegendTypeface;
        var size = FontSize;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        // 列宽从 plan 取，不读实例字段：BuildTrendPlan 被当作纯函数（spec §8.4），
        // 不该顺手改控件状态再让绘制层依赖调用顺序。
        var valueColumnWidth = plan.LegendValueColumnWidth;
        var nameMaxWidth = plan.LegendNameMaxWidth;

        foreach (var row in rows)
        {
            var swatch = new Rect(0, row.Top + 3, LegendSwatchWidth, LegendSwatchWidth);
            dc.DrawRectangle(row.Brush, null, swatch);

            if (row.IsMerged && row.MergedBrushes is { Count: > 0 } merged)
            {
                // 合并行：色块并排，每个之间留 2px；不画值。
                var x = LegendTextLeft;
                foreach (var brush in merged)
                {
                    dc.DrawRectangle(brush, null,
                        new Rect(x, row.Top + 3, LegendSwatchWidth, LegendSwatchWidth));
                    x += LegendSwatchWidth + 2;
                }
                continue;
            }

            // 名字：按 nameMaxWidth 截断（CharacterEllipsis），不换行。
            // 名字是固定短串，走缓存——spec §5.4 的预算是「每帧最多重建 4 条」，
            // 名字若每帧重建会让 4 行变成 8 条。缓存键含 nameMaxWidth 与字号，
            // 缩放/DPI 变化时自然失效，不会像「按像素取整」那样爆条目。
            if (nameMaxWidth > 0)
            {
                var name = _legendNameCache.Get(
                    row.Name, size, dpi, nameMaxWidth, textBrush, typeface,
                    CultureInfo.CurrentCulture);
                dc.DrawText(name, new Point(LegendTextLeft, row.Top));
            }

            // 值：右对齐在固定列里。列右缘 = 控件宽度，左缘 = 宽度 - 列宽。
            if (!string.IsNullOrEmpty(row.Value) && valueColumnWidth > 0)
            {
                var value = new FormattedText(
                    row.Value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    typeface, size, textBrush, dpi);
                LegendTextBuildCount++;
                var columnRight = ActualWidth > 0 ? ActualWidth : Width;
                var x = columnRight - value.WidthIncludingTrailingWhitespace;
                dc.DrawText(value, new Point(Math.Max(LegendTextLeft, x), row.Top));
            }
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
