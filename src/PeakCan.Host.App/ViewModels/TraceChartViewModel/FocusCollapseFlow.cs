namespace PeakCan.Host.App.ViewModels;

public sealed partial class TraceChartViewModel
{
    // Flow D: FocusCollapse (v3.2.0 MINOR + earlier).
    // Methods moved verbatim from TraceChartViewModel.cs.
    //
    // Cross-flow callers (stay as plain calls via partial-class visibility):
    //   - ToggleCollapse -> RecomputeHeights (Flow A, partial file)
    //   - SetFocus -> RecomputeHeights (Flow A, partial file)

    public void ToggleCollapse(TraceChartSeries s)
    {
        // 按 EffectiveKey（[SourceId.][MessageName|]SignalKey）匹配：既区分
        // 多 trace 的同名信号，也区分标准/扩展同数值的同名信号；两个前缀都
        // 为空时退化为 SignalKey（兼容 v3.0 测试）。
        for (int i = 0; i < Series.Count; i++)
        {
            if (Series[i].EffectiveKey == s.EffectiveKey)
            {
                var current = Series[i];
                Series[i] = current with { IsCollapsed = !current.IsCollapsed };
                RecomputeHeights();
                return;
            }
        }
    }

    public void SetFocus(TraceChartSeries s)
    {
        // 聚焦目标是一 (source, 报文, 信号) 组合：用 EffectiveKey，
        // 同名的其它 trace / 其它格式 series 不会被一起点亮。
        var changed = false;
        for (int i = 0; i < Series.Count; i++)
        {
            var cur = Series[i];
            var isFocused = cur.EffectiveKey == s.EffectiveKey;
            if (cur.IsFocused != isFocused)
            {
                Series[i] = cur with { IsFocused = isFocused };
                changed = true;
            }
        }
        if (changed) RecomputeHeights();
    }
}