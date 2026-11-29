using System.Windows;

namespace PeakCan.Host.App.Controls.Bench;

/// <summary>
/// 三个仪表控件共用的坐标换算。纯静态数学，无 WPF 依赖（除 Point）。
/// 角度约定：0° = 右侧（3 点钟），180° = 左侧（9 点钟），逆时针为正。
/// WPF 的 Y 轴向下，因此 <see cref="PointOnArc"/> 用减号。
/// </summary>
public static class BenchPlotGeometry
{
    /// <summary>
    /// 把值映射到半圆角度：最小值 → 180°，最大值 → 0°。超范围夹取。
    /// 量程无效（<paramref name="max"/> ≤ <paramref name="min"/>）时返回 180°；
    /// <paramref name="value"/> 为 NaN 时结果也为 NaN（由调用方决定是否绘制）。
    /// </summary>
    public static double AngleFor(double value, double min, double max)
    {
        if (!(max > min)) return 180;
        var fraction = (value - min) / (max - min);
        fraction = Math.Clamp(fraction, 0, 1);
        return 180 - fraction * 180;
    }

    /// <summary>半圆上指定角度的点。</summary>
    public static Point PointOnArc(Point center, double radius, double angleDegrees)
    {
        var radians = angleDegrees * Math.PI / 180.0;
        return new Point(
            center.X + radius * Math.Cos(radians),
            center.Y - radius * Math.Sin(radians));
    }

    /// <summary>半圆直径硬上限（spec §4.3：64px 高内直径上限 128px，即半径 64px）。</summary>
    public const double MaxGaugeDiameter = 128;

    /// <summary>半圆左右各留的空白，放量程端点文字。</summary>
    public const double GaugeSidePadding = 30;

    /// <summary>
    /// 表盘的圆心与半径。<b>只读表盘与可编辑表盘共用这一份</b>（spec §7.1）：
    /// 若两边各算一套，「拖到的位置」与「只读形态画出的指针位置」就会不一致。
    /// <para>
    /// 尺寸非正、或可用宽度扣掉两侧留白后直径 ≤ 0 时返回 false。
    /// 量程有效性不在这里检查——那是调用方的语义，不是几何问题。
    /// </para>
    /// </summary>
    public static bool TryGetGaugeGeometry(
        double width, double height, out Point center, out double radius)
    {
        center = default;
        radius = 0;
        if (!(width > 0) || !(height > 0)) return false;

        // 三重约束：≤ 可用宽、≤ 2 × 高、≤ 硬上限。上限不能省——容器变宽变高时
        // 只靠前两者会把表盘拉成一个大半圆，与「64px 高绘图区」的视觉口径不符。
        var available = width - GaugeSidePadding * 2;
        var diameter = Math.Min(Math.Min(available, height * 2), MaxGaugeDiameter);
        if (!(diameter > 0)) return false;

        radius = diameter / 2;
        center = new Point(width / 2, height);
        return true;
    }

    /// <summary>填充条轨道高度。</summary>
    public const double BarTrackHeight = 8;

    /// <summary>
    /// 表盘的「静态骨架」：圆心、半径、刻度数与两端量程文字及位置。
    /// 只读与可编辑表盘共用这一份（spec §7.1），指针/描边等各自状态相关的部分
    /// 由调用方在这之上叠加。
    /// </summary>
    public readonly record struct GaugeFrame(
        Point Center,
        double Radius,
        int TickCount,
        string MinLabel,
        string MaxLabel,
        Point MinLabelOrigin,
        Point MaxLabelOrigin);

    /// <summary>
    /// 由尺寸与量程算出表盘骨架。尺寸非正、几何不可行或量程无效时返回 null。
    /// 刻度数与端点文字也在这里定，避免「只读有刻度、可编辑没有」的视觉分叉。
    /// </summary>
    public static GaugeFrame? BuildGaugeFrame(
        double width, double height, double minimum, double maximum)
    {
        if (!double.IsFinite(minimum) || !double.IsFinite(maximum) || !(maximum > minimum))
            return null;
        if (!TryGetGaugeGeometry(width, height, out var center, out var radius))
            return null;

        return new GaugeFrame(
            center, radius,
            // 刻度数 = 段数 + 1：与只读表盘 TickCount=6 → 7 条线一致。
            TickCount: GaugeTickSegments + 1,
            MinLabel: FormatRangeLabel(minimum),
            MaxLabel: FormatRangeLabel(maximum),
            MinLabelOrigin: new Point(center.X - radius - GaugeSidePadding, center.Y - 10),
            MaxLabelOrigin: new Point(center.X + radius, center.Y - 10));
    }

    /// <summary>刻度段数（相邻两条刻度之间的间隔数）。</summary>
    public const int GaugeTickSegments = 6;

    /// <summary>
    /// 量程端点文字的短格式：4 位有效数字，大数自动转科学计数（-1000000 → -1E+06）。
    /// .NET 的 "0.###G" 是<b>自定义</b>格式串，以 0 开头时 G 被当成字面字符输出
    /// （实测 100 → "100G"），必须用标准格式说明符 "G4"。
    /// 注意 G4 是 4 位有效数字而非 4 位小数：0.1234 原样保留，12.34567 → 12.35。
    /// </summary>
    public static string FormatRangeLabel(double value)
        => value.ToString("G4", System.Globalization.CultureInfo.CurrentCulture);

    /// <summary>填充条下方刻度文字行高。</summary>
    public const double BarLabelHeight = 12;

    /// <summary>
    /// 填充条的轨道矩形与刻度文字顶边。<b>只读与可编辑共用</b>（spec §7.1）。
    /// 尺寸非正时返回 false。
    /// </summary>
    public static bool TryGetBarGeometry(
        double width, double height, out Rect track, out double labelTop)
    {
        track = default;
        labelTop = 0;
        if (!(width > 0) || !(height > 0)) return false;

        // 轨道贴在文字行上方；控件太矮时至少保留轨道本身。
        var trackTop = Math.Max(0, height - BarLabelHeight - BarTrackHeight);
        track = new Rect(0, trackTop, width, BarTrackHeight);
        labelTop = height - BarLabelHeight;
        return true;
    }
}
