using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace PeakCan.Host.App.Controls.Bench;

/// <summary>
/// 控制卡的可编辑填充条（phase2 §7.1）。与只读 <see cref="BenchBar"/> 物理分离，
/// 锁定逻辑与 <see cref="BenchEditableGauge"/> 同构：锁定态不捕获鼠标、不处理按下。
/// <para>
/// 换算比表盘简单：值沿 x 轴线性映射，左端 = 最小值，右端 = 最大值。
/// </para>
/// </summary>
public sealed class BenchEditableBar : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(BenchEditableBar),
        new FrameworkPropertyMetadata(0.0,
            FrameworkPropertyMetadataOptions.AffectsRender
            | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            propertyChangedCallback: null,
            coerceValueCallback: OnValueCoerce));

    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(double), typeof(BenchEditableBar),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(BenchEditableBar),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsUnlockedProperty = DependencyProperty.Register(
        nameof(IsUnlocked), typeof(bool), typeof(BenchEditableBar),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillBrushProperty = DependencyProperty.Register(
        nameof(FillBrush), typeof(Brush), typeof(BenchEditableBar),
        new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush), typeof(Brush), typeof(BenchEditableBar),
        new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LockBrushProperty = DependencyProperty.Register(
        nameof(LockBrush), typeof(Brush), typeof(BenchEditableBar),
        new FrameworkPropertyMetadata(Brushes.DarkGoldenrod, FrameworkPropertyMetadataOptions.AffectsRender));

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

    public bool IsUnlocked
    {
        get => (bool)GetValue(IsUnlockedProperty);
        set => SetValue(IsUnlockedProperty, value);
    }

    public Brush FillBrush
    {
        get => (Brush)GetValue(FillBrushProperty);
        set => SetValue(FillBrushProperty, value);
    }

    public Brush TrackBrush
    {
        get => (Brush)GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public Brush LockBrush
    {
        get => (Brush)GetValue(LockBrushProperty);
        set => SetValue(LockBrushProperty, value);
    }

    /// <summary>测试钩子：完成一次实际绘制后自增。</summary>
    internal int RenderCount { get; private set; }

    private static object OnValueCoerce(DependencyObject d, object baseValue)
    {
        if (d is not BenchEditableBar bar) return baseValue;
        if (baseValue is not double value || !double.IsFinite(value)) return baseValue;
        var lo = bar.Minimum;
        var hi = bar.Maximum;
        if (!double.IsFinite(lo) || !double.IsFinite(hi) || !(hi > lo)) return baseValue;
        return Math.Clamp(value, lo, hi);
    }

    /// <summary>把控件内 x 坐标换算成值，夹到 [Min, Max]。</summary>
    internal double ValueAtPoint(Point point)
    {
        if (!(ActualWidth > 0)) return Value;
        var lo = Math.Min(Minimum, Maximum);
        var hi = Math.Max(Minimum, Maximum);
        if (!double.IsFinite(lo) || !double.IsFinite(hi) || !(hi > lo)) return Value;

        var fraction = Math.Clamp(point.X / ActualWidth, 0, 1);
        return lo + fraction * (hi - lo);
    }

    /// <summary>指针移动的唯一入口。锁定态直接返回——防误触的唯一守卫。</summary>
    internal void ApplyPointer(Point point)
    {
        if (!IsUnlocked) return;
        Value = ValueAtPoint(point);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        // 透明底：保证整条都可命中（自绘元素只对已绘制像素命中）。
        drawingContext.DrawRectangle(Brushes.Transparent, null,
            new Rect(0, 0, ActualWidth, ActualHeight));

        if (!(ActualWidth > 0) || !(ActualHeight > 0)) return;

        var lo = Math.Min(Minimum, Maximum);
        var hi = Math.Max(Minimum, Maximum);
        if (!double.IsFinite(lo) || !double.IsFinite(hi) || !(hi > lo)) return;

        // 轨道
        var track = new Rect(0, 0, ActualWidth, ActualHeight);
        drawingContext.DrawRectangle(TrackBrush, null, track);

        // 填充
        var fraction = Math.Clamp((Value - lo) / (hi - lo), 0, 1);
        if (fraction > 0)
        {
            drawingContext.DrawRectangle(FillBrush, null,
                new Rect(0, 0, ActualWidth * fraction, ActualHeight));
        }

        // 解锁态描边：一眼看出「现在能改值」。
        if (IsUnlocked)
            drawingContext.DrawRectangle(null, new Pen(LockBrush, 2), track);

        RenderCount++;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        // 锁定：不捕获、不改值、不标记已处理——让事件继续冒泡给卡片。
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
