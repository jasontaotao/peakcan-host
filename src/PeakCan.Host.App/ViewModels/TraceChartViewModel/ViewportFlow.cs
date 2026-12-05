using PeakCan.Host.App.Services.Trace;
using ScottPlot;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class TraceChartViewModel
{
    // Flow F: ViewportBundle (v3.5.0 MINOR).
    // v3.62.0 MINOR: migrated from OxyPlot LinearAxis → ScottPlot IAxis.Min/Max.

    public IReadOnlyList<BundleViewportDto> CaptureViewports()
    {
        var result = new List<BundleViewportDto>(Series.Count);
        foreach (var s in Series)
        {
            // v12 fix: Plot is null until the View creates its own Plot
            // (common during AI chat before the chart tab is visited).
            // spec §4.4：统一走 PlotResolver（View 登记的按 effectiveKey 的映射），
            // 只有没有 resolver 时才退回 series.Plot。
            var plot = PlotResolver?.Invoke(s.EffectiveKey) ?? s.Plot;
            if (plot is null) continue;
            // v3.62.0 MINOR: IAxis.Min/Max replaces
            // xAxis.ActualMinimum/ActualMaximum
            var xMin = plot.Axes.Bottom.Min;
            var xMax = plot.Axes.Bottom.Max;
            if (double.IsNaN(xMin) || double.IsNaN(xMax)) continue;
            result.Add(new BundleViewportDto
            {
                EffectiveKey = s.EffectiveKey,
                XMin = xMin,
                XMax = xMax,
                IsFocused = s.IsFocused,
                IsCollapsed = s.IsCollapsed,
            });
        }
        return result;
    }

    public void ApplyViewports(IEnumerable<BundleViewportDto> viewports)
    {
        ArgumentNullException.ThrowIfNull(viewports);
        var byKey = viewports
            .Where(v => !string.IsNullOrEmpty(v.EffectiveKey))
            .GroupBy(v => v.EffectiveKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        var anyFocused = byKey.Values.Any(v => v.IsFocused);
        var anyCollapsed = byKey.Values.Any(v => v.IsCollapsed);
        var changed = false;
        for (int i = 0; i < Series.Count; i++)
        {
            var cur = Series[i];
            if (!byKey.TryGetValue(cur.EffectiveKey, out var vp)) continue;
            // v3.62.0 MINOR: SetLimitsX replaces xAxis.Minimum/Maximum.
            // spec §4.4：Plot 读取统一走 PlotResolver，退回 series.Plot。
            var plot = PlotResolver?.Invoke(cur.EffectiveKey) ?? cur.Plot;
            if (!double.IsNaN(vp.XMin) && !double.IsNaN(vp.XMax) && plot is not null)
            {
                plot.Axes.SetLimitsX(vp.XMin, vp.XMax);
                cur.RefreshCallback?.Invoke();
            }
            var focusOrCollapseChanged = cur.IsFocused != vp.IsFocused || cur.IsCollapsed != vp.IsCollapsed;
            if (focusOrCollapseChanged)
            {
                Series[i] = cur with { IsFocused = vp.IsFocused, IsCollapsed = vp.IsCollapsed };
                changed = true;
            }
        }
        if (changed && (anyFocused || anyCollapsed)) RecomputeHeights();
    }

    /// <summary>
    /// 应用单个恢复项的保存 viewport（spec §4.4 延迟 Apply）：Plot 未就绪返回 false，
    /// 调用方保持 PlotReady 等待下一次 Loaded；返回 true 时轴与标志已落定。
    /// 重复调用是幂等重放：只改轴与标志，不重建 series。
    /// </summary>
    public bool ApplyViewportTo(
        string effectiveKey, double xMin, double xMax, bool isFocused, bool isCollapsed)
    {
        ArgumentException.ThrowIfNullOrEmpty(effectiveKey);
        var plot = PlotResolver?.Invoke(effectiveKey);
        if (plot is null) return false;

        plot.Axes.SetLimitsX(xMin, xMax);
        for (int i = 0; i < Series.Count; i++)
        {
            var current = Series[i];
            if (!string.Equals(current.EffectiveKey, effectiveKey, StringComparison.Ordinal))
                continue;
            if (current.IsFocused != isFocused || current.IsCollapsed != isCollapsed)
            {
                Series[i] = current with { IsFocused = isFocused, IsCollapsed = isCollapsed };
                RecomputeHeights();
            }
            current.RefreshCallback?.Invoke();
            break;
        }
        return true;
    }
}
