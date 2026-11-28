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
}
