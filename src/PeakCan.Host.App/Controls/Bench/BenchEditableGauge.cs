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
public sealed class BenchEditableGauge : FrameworkElement
{
    /// <summary>半圆直径硬上限，与 <see cref="BenchGauge"/> 一致（spec §4.3）。</summary>
    private const double MaxDiameter = 128;

    /// <summary>左右各留的空白，放量程端点文字。</summary>
    private const double SidePadding = 30;

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(BenchEditableGauge),
        new FrameworkPropertyMetadata(0.0,
            FrameworkPropertyMetadataOptions.AffectsRender
            | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            propertyChangedCallback: null,
            coerceValueCallback: OnValueCoerce));

    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(double), typeof(BenchEditableGauge),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(BenchEditableGauge),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsUnlockedProperty = DependencyProperty.Register(
        nameof(IsUnlocked), typeof(bool), typeof(BenchEditableGauge),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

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

    /// <summary>解锁态。默认 false——锁定是唯一安全的初始状态。</summary>
    public bool IsUnlocked
    {
        get => (bool)GetValue(IsUnlockedProperty);
        set => SetValue(IsUnlockedProperty, value);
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
        if (!TryGetGeometry(out var center, out var radius)) return Value;

        // 屏幕坐标 y 向下，数学角度向上：用 center.Y - point.Y 得到正确的符号。
        var angle = Math.Atan2(center.Y - point.Y, point.X - center.X) * 180 / Math.PI;
        // 半圆：180° = 最小值端，0° = 最大值端。下方（angle < 0）夹到 0。
        var fraction = Math.Clamp((180 - angle) / 180, 0, 1);
        var lo = Math.Min(Minimum, Maximum);
        var hi = Math.Max(Minimum, Maximum);
        return lo + fraction * (hi - lo);
    }

    /// <summary>
    /// 在给定位置应用一次指针移动（拖拽路径的唯一入口）。
    /// 锁定态直接返回——这是防误触的唯一守卫，删掉它整组锁定测试都会变红。
    /// </summary>
    internal void ApplyPointer(Point point)
    {
        if (!IsUnlocked) return;
        Value = ValueAtPoint(point);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        // 透明底：自绘 FrameworkElement 只对实际绘制的像素做命中测试，
        // 不铺这层的话表盘中央是死区，鼠标事件根本到不了控件。
        drawingContext.DrawRectangle(Brushes.Transparent, null,
            new Rect(0, 0, ActualWidth, ActualHeight));

        if (!TryGetGeometry(out var center, out var radius)) return;

        // 半圆弧
        var arc = new StreamGeometry();
        using (var ctx = arc.Open())
        {
            ctx.BeginFigure(BenchPlotGeometry.PointOnArc(center, radius, 180), false, false);
            ctx.ArcTo(BenchPlotGeometry.PointOnArc(center, radius, 0), new Size(radius, radius),
                0, false, SweepDirection.Clockwise, true, false);
        }
        arc.Freeze();
        drawingContext.DrawGeometry(null, new Pen(ArcBrush, 1), arc);

        // 指针
        var angleForValue = BenchPlotGeometry.AngleFor(Value, Minimum, Maximum);
        if (double.IsFinite(angleForValue))
        {
            var tip = BenchPlotGeometry.PointOnArc(center, radius * 0.8, angleForValue);
            drawingContext.DrawLine(new Pen(NeedleBrush, 2), center, tip);
        }

        // 解锁态：画一圈醒目描边，让用户一眼看出「现在能改值」。
        // 锁定态什么都不画——锁定的视觉提示由卡头文字承担（spec §7.2）。
        if (IsUnlocked)
            drawingContext.DrawRectangle(null, new Pen(LockBrush, 2),
                new Rect(0, 0, ActualWidth, ActualHeight));

        RenderCount++;
    }

    /// <summary>圆心与半径；尺寸不足或量程无效时返回 false（不绘制、不换算）。</summary>
    private bool TryGetGeometry(out Point center, out double radius)
    {
        center = default;
        radius = 0;

        if (!(ActualWidth > 0) || !(ActualHeight > 0)) return false;
        if (!double.IsFinite(Minimum) || !double.IsFinite(Maximum) || !(Maximum > Minimum))
            return false;

        // 与 BenchGauge 同款三重约束：≤ 可用宽、≤ 2 × 高、≤ 硬上限。
        var available = ActualWidth - SidePadding * 2;
        var diameter = Math.Min(Math.Min(available, ActualHeight * 2), MaxDiameter);
        if (!(diameter > 0)) return false;

        radius = diameter / 2;
        center = new Point(ActualWidth / 2, ActualHeight);
        return true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        // 锁定：不捕获、不改值、不标记已处理——让事件继续冒泡给卡片（选中卡仍要工作）。
        if (!IsUnlocked) return;

        CaptureMouse();
        ApplyPointer(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!IsUnlocked || !IsMouseCaptured) return;
        ApplyPointer(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (IsMouseCaptured) ReleaseMouseCapture();
    }
}
