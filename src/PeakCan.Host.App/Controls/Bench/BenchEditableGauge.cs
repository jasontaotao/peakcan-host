using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace PeakCan.Host.App.Controls.Bench;

/// <summary>
/// 控制卡的可编辑半圆表盘（phase2 §7.1）。
/// <para>
/// <b>与只读 <see cref="BenchGauge"/> 物理分离</b>，不是给它加一个可编辑开关：
/// 只读控件永远没有写路径，是台架上「误发」风险的唯一可靠防线；一旦同一个类既能写
/// 又能读，将来任何一处改错都可能让监视卡变成可写的。
/// </para>
/// <para>
/// <b>锁定是默认态</b>（<see cref="IsUnlocked"/> = false）。锁定态下不安装鼠标捕获、
/// 不处理按下事件，连拖拽的第一步都不会发生。解锁由外部显式触发（Task 16）。
/// </para>
/// <para>
/// 绘制几何复用 <see cref="BenchPlotGeometry"/>，与只读表盘同一套换算，
/// 保证「拖到某个位置」与「画出的指针位置」严格对应。
/// </para>
/// </summary>
public sealed class BenchEditableGauge : BenchEditableControlBase
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(BenchEditableGauge),
        new FrameworkPropertyMetadata(0.0,
            FrameworkPropertyMetadataOptions.AffectsRender
            | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            propertyChangedCallback: null,
            coerceValueCallback: OnValueCoerce));

    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(double), typeof(BenchEditableGauge),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender,
            OnRangeChanged));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(BenchEditableGauge),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender,
            OnRangeChanged));

    public static readonly DependencyProperty NeedleBrushProperty = DependencyProperty.Register(
        nameof(NeedleBrush), typeof(Brush), typeof(BenchEditableGauge),
        new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ArcBrushProperty = DependencyProperty.Register(
        nameof(ArcBrush), typeof(Brush), typeof(BenchEditableGauge),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LockBrushProperty = DependencyProperty.Register(
        nameof(LockBrush), typeof(Brush), typeof(BenchEditableGauge),
        new FrameworkPropertyMetadata(Brushes.DarkGoldenrod, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TextBrushProperty = DependencyProperty.Register(
        nameof(TextBrush), typeof(Brush), typeof(BenchEditableGauge),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontSizeProperty = DependencyProperty.Register(
        nameof(FontSize), typeof(double), typeof(BenchEditableGauge),
        new FrameworkPropertyMetadata(9.0, FrameworkPropertyMetadataOptions.AffectsRender),
        value => value is double size && double.IsFinite(size) && size > 0);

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

    public Brush NeedleBrush
    {
        get => (Brush)GetValue(NeedleBrushProperty);
        set => SetValue(NeedleBrushProperty, value);
    }

    public Brush ArcBrush
    {
        get => (Brush)GetValue(ArcBrushProperty);
        set => SetValue(ArcBrushProperty, value);
    }

    public Brush LockBrush
    {
        get => (Brush)GetValue(LockBrushProperty);
        set => SetValue(LockBrushProperty, value);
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

    /// <summary>测试钩子：完成一次实际绘制后自增。</summary>
    internal int RenderCount { get; private set; }

    /// <summary>测试钩子：上一帧实际画出的刻度线条数。</summary>
    internal int LastTickLineCount { get; private set; }

    /// <summary>测试钩子：上一帧实际画出的量程文字条数。</summary>
    internal int LastLabelCount { get; private set; }

    // 刻度 Pen 与量程文字缓存：静态层，量程/字号/DPI/主题不变时逐帧相同（spec §9.3）。
    private Pen? _tickPen;
    private Brush? _tickPenBrush;
    private readonly BenchTextCache _labelCache = new();
    private static readonly Typeface LabelTypeface = new("Segoe UI");

    /// <summary>
    /// 一次绘制所需的决策结果。骨架（圆心/半径/刻度/两端文字）来自
    /// <see cref="BenchPlotGeometry.BuildGaugeFrame"/>，与只读表盘同一份（spec §7.1）；
    /// 指针颜色、解锁描边这些编辑态专属的东西留在这里，不下沉到共享层。
    /// </summary>
    internal readonly record struct EditableGaugePlan(
        BenchPlotGeometry.GaugeFrame Frame,
        Brush ArcBrush,
        bool DrawNeedle,
        Point NeedleEnd,
        Brush? NeedleBrush,
        bool DrawUnlockBorder,
        Brush LockBrush,
        Brush LabelBrush,
        int TickCount,
        string MinLabel,
        string MaxLabel,
        Point MinLabelOrigin,
        Point MaxLabelOrigin,
        Point Center,
        double Radius);

    /// <summary>
    /// 由尺寸与当前值算出渲染计划。量程无效或几何不可行时返回 null（不绘制任何图形）。
    /// </summary>
    internal EditableGaugePlan? BuildGaugePlan(double width, double height)
    {
        if (BenchPlotGeometry.BuildGaugeFrame(width, height, Minimum, Maximum) is not { } frame)
            return null;

        var drawNeedle = double.IsFinite(Value);
        var needleEnd = frame.Center;
        if (drawNeedle)
        {
            var angle = BenchPlotGeometry.AngleFor(Value, Minimum, Maximum);
            needleEnd = BenchPlotGeometry.PointOnArc(frame.Center, frame.Radius * 0.8, angle);
        }

        return new EditableGaugePlan(
            frame, ArcBrush, drawNeedle, needleEnd, drawNeedle ? NeedleBrush : null,
            DrawUnlockBorder: IsUnlocked, LockBrush: LockBrush, LabelBrush: TextBrush,
            TickCount: frame.TickCount, MinLabel: frame.MinLabel, MaxLabel: frame.MaxLabel,
            MinLabelOrigin: frame.MinLabelOrigin, MaxLabelOrigin: frame.MaxLabelOrigin,
            Center: frame.Center, Radius: frame.Radius);
    }

    /// <summary>
    /// 外部写入越界值时夹到 [Min, Max]。拖拽路径自己也夹，但绑定或代码写入不走拖拽。
    /// 量程无效时不夹取（此时没有可信的上下界，夹哪边都是猜）。
    /// </summary>
    private static object OnValueCoerce(DependencyObject d, object baseValue)
    {
        if (d is not BenchEditableGauge gauge) return baseValue;
        if (baseValue is not double value || !double.IsFinite(value)) return baseValue;
        var lo = gauge.Minimum;
        var hi = gauge.Maximum;
        if (!double.IsFinite(lo) || !double.IsFinite(hi) || !(hi > lo)) return baseValue;
        return Math.Clamp(value, lo, hi);
    }

    /// <summary>量程变化后重新夹取当前值，否则改范围会让值停在界外。</summary>
    private static void OnRangeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is BenchEditableGauge gauge) gauge.CoerceValue(ValueProperty);
    }

    /// <summary>
    /// 把控件内坐标换算成值，夹到 [Min, Max]。
    /// 与绘制共用 <see cref="BenchPlotGeometry"/> 的圆心/半径/角度约定，
    /// 因此「鼠标在指针上」与「指针指到该值」严格等价。
    /// </summary>
    internal double ValueAtPoint(Point point)
    {
        if (BenchPlotGeometry.BuildGaugeFrame(ActualWidth, ActualHeight, Minimum, Maximum)
            is not { } frame) return Value;
        var center = frame.Center;

        // 屏幕坐标 y 向下，数学角度向上：用 center.Y - point.Y 得到正确的符号。
        var angle = Math.Atan2(center.Y - point.Y, point.X - center.X) * 180 / Math.PI;
        // 半圆：180° = 最小值端，0° = 最大值端。下方（angle < 0）夹到 0。
        var fraction = Math.Clamp((180 - angle) / 180, 0, 1);
        var lo = Math.Min(Minimum, Maximum);
        var hi = Math.Max(Minimum, Maximum);
        return lo + fraction * (hi - lo);
    }

    /// <summary>把坐标换算成值并写入。锁定判定在基类 <see cref="BenchEditableControlBase.ApplyPointer"/>。</summary>
    private protected override void ApplyPointerCore(Point point)
        => Value = ValueAtPoint(point);

    protected override void OnRender(DrawingContext drawingContext)
    {
        // 透明底：自绘 FrameworkElement 只对实际绘制的像素做命中测试，
        // 不铺这层的话表盘中央是死区，鼠标事件根本到不了控件。
        drawingContext.DrawRectangle(Brushes.Transparent, null,
            new Rect(0, 0, ActualWidth, ActualHeight));

        LastTickLineCount = 0;
        LastLabelCount = 0;
        if (BuildGaugePlan(ActualWidth, ActualHeight) is not { } p) return;

        // 1. 半圆弧（骨架与只读表盘同一份几何，spec §7.1）
        var arc = new StreamGeometry();
        using (var ctx = arc.Open())
        {
            ctx.BeginFigure(BenchPlotGeometry.PointOnArc(p.Center, p.Radius, 180), false, false);
            ctx.ArcTo(BenchPlotGeometry.PointOnArc(p.Center, p.Radius, 0), new Size(p.Radius, p.Radius),
                0, false, SweepDirection.Clockwise, true, false);
        }
        arc.Freeze();
        drawingContext.DrawGeometry(null, new Pen(p.ArcBrush, 1), arc);

        // 2. 刻度线（与只读表盘同一份 TickCount，Pen 复用）
        var tickPen = TickPen();
        var segments = p.TickCount - 1;
        for (var i = 0; i < p.TickCount; i++)
        {
            var angle = segments > 0 ? 180 - i * 180.0 / segments : 180;
            var outer = BenchPlotGeometry.PointOnArc(p.Center, p.Radius, angle);
            var inner = BenchPlotGeometry.PointOnArc(
                p.Center, p.Radius - BenchGauge.TickLength, angle);
            drawingContext.DrawLine(tickPen, outer, inner);
            LastTickLineCount++;
        }

        // 3. 指针
        if (p.DrawNeedle && p.NeedleBrush is { } needleBrush)
            drawingContext.DrawLine(new Pen(needleBrush, 2), p.Center, p.NeedleEnd);

        // 4. 量程端点文字（与只读表盘同一份位置，走缓存）
        DrawRangeLabel(drawingContext, p.MinLabel, p.MinLabelOrigin, p.LabelBrush);
        DrawRangeLabel(drawingContext, p.MaxLabel, p.MaxLabelOrigin, p.LabelBrush);
        LastLabelCount = 2;

        // 5. 解锁态：画一圈醒目描边，让用户一眼看出「现在能改值」。
        // 锁定态什么都不画——锁定的视觉提示由卡头文字承担（spec §7.2）。
        if (p.DrawUnlockBorder)
            drawingContext.DrawRectangle(null, new Pen(p.LockBrush, 2),
                new Rect(0, 0, ActualWidth, ActualHeight));

        RenderCount++;
    }

    /// <summary>刻度 Pen：画刷未变时复用上一帧的实例；可冻结则冻结。</summary>
    private Pen TickPen()
    {
        var brush = ArcBrush;
        if (_tickPen is not null && ReferenceEquals(_tickPenBrush, brush)) return _tickPen;

        var pen = new Pen(brush, 1);
        if (pen.CanFreeze) pen.Freeze();
        _tickPen = pen;
        _tickPenBrush = brush;
        return pen;
    }

    private void DrawRangeLabel(DrawingContext dc, string text, Point origin, Brush brush)
    {
        // 文本布局走缓存：量程/字号/DPI/主题不变时直接复用上一帧的 FormattedText（spec §9.3）。
        var formatted = _labelCache.Get(
            text, FontSize, VisualTreeHelper.GetDpi(this).PixelsPerDip,
            maxWidth: 30, brush, LabelTypeface, CultureInfo.CurrentCulture);
        dc.DrawText(formatted, origin);
    }

}
