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
public sealed class BenchEditableBar : BenchEditableControlBase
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
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender,
            OnRangeChanged));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(BenchEditableBar),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender,
            OnRangeChanged));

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

    /// <summary>
    /// 一次绘制所需的决策结果。轨道与填充宽度来自
    /// <see cref="BenchPlotGeometry.TryGetBarGeometry"/>（与只读填充条同一份，spec §7.1）；
    /// 解锁描边是编辑态专属，不下沉到共享层。
    /// </summary>
    internal readonly record struct EditableBarPlan(
        Rect Track,
        double FillWidth,
        Brush FillBrush,
        Brush TrackBrush,
        bool DrawUnlockBorder,
        Brush LockBrush);

    /// <summary>
    /// 由尺寸与当前值算出渲染计划。量程无效或尺寸非正时返回 null（不绘制任何图形）。
    /// </summary>
    internal EditableBarPlan? BuildRenderPlan(double width, double height)
    {
        if (!BenchPlotGeometry.TryGetBarGeometry(width, height, out var track, out _))
            return null;

        var lo = Math.Min(Minimum, Maximum);
        var hi = Math.Max(Minimum, Maximum);
        if (!double.IsFinite(lo) || !double.IsFinite(hi) || !(hi > lo)) return null;

        var fraction = Math.Clamp((Value - lo) / (hi - lo), 0, 1);
        return new EditableBarPlan(
            track, width * fraction, FillBrush, TrackBrush,
            DrawUnlockBorder: IsUnlocked, LockBrush: LockBrush);
    }

    /// <summary>
    /// 量程变化后重新夹取当前值，否则改范围会让值停在界外
    /// （指针视觉上被夹住，但 VM 里的值越界，下一次武装启动会按越界值编码）。
    /// </summary>
    private static void OnRangeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is BenchEditableBar bar) bar.CoerceValue(ValueProperty);
    }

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

    /// <summary>把坐标换算成值并写入。锁定判定在基类 <see cref="BenchEditableControlBase.ApplyPointer"/>。</summary>
    private protected override void ApplyPointerCore(Point point)
        => Value = ValueAtPoint(point);

    protected override void OnRender(DrawingContext drawingContext)
    {
        // 透明底：保证整条都可命中（自绘元素只对已绘制像素命中）。
        drawingContext.DrawRectangle(Brushes.Transparent, null,
            new Rect(0, 0, ActualWidth, ActualHeight));

        if (BuildRenderPlan(ActualWidth, ActualHeight) is not { } p) return;

        // 轨道
        drawingContext.DrawRectangle(p.TrackBrush, null, p.Track);

        // 填充
        if (p.FillWidth > 0)
        {
            drawingContext.DrawRectangle(p.FillBrush, null,
                new Rect(0, p.Track.Top, p.FillWidth, p.Track.Height));
        }

        // 解锁态描边：一眼看出「现在能改值」。
        if (p.DrawUnlockBorder)
            drawingContext.DrawRectangle(null, new Pen(p.LockBrush, 2), p.Track);

        RenderCount++;
    }

}
