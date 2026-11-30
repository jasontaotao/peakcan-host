using System.Windows;
using System.Windows.Controls;
using AvalonDock;
using AvalonDock.Layout;
using PeakCan.Host.App.Workspace.Docking;

namespace PeakCan.Host.App.Workspace.Wpf;

/// <summary>
/// 从 AvalonDock 的<b>真实布局树</b>捕获快照（§5.3）。
/// <para>
/// 承载库当前树是运行时真相；<see cref="DockModel"/> 只是快照。
/// 保存前必须调用本类回写，否则用户的拖动会在重启后消失——这是静默数据丢失。
/// </para>
/// </summary>
/// <remarks>
/// <para>
/// <b>浮动窗整体不在本批范围（§8.3a）。</b>跨显示器 / DPI 的浮动窗位置与尺寸尚未实现
/// 持久化，因此本类只遍历停靠树（<see cref="LayoutRoot.RootPanel"/>）。处于浮动状态的
/// 视图<b>完全不会出现在快照里</b>——不只是几何不保存，连视图项本身都不在；捕获结果的
/// <see cref="DockModel.FloatingWindows"/> 也始终为空。不要据此认为浮动窗已被保存。
/// </para>
/// <para>
/// <b>单子容器折叠。</b><see cref="AvalonDockWorkspaceHost.ApplyModel"/> 会在
/// <see cref="LayoutRoot.RootPanel"/> 里再包一层水平 <see cref="LayoutPanel"/>。
/// 若按原样转换，每往返一次就会多出一层 <see cref="DockSplit"/>。这里把只有一个
/// 有效子节点的面板/分组直接折叠成该子节点，保证 <c>ApplyModel → Capture</c> 形状稳定。
/// </para>
/// <para>
/// <b>无法表达的元素显式失败。</b><see cref="DockModel"/> 只描述可停靠视图；文档窗格等
/// 无法无损映射的元素抛 <see cref="NotSupportedException"/>，不静默丢弃（丢弃就是布局丢失）。
/// </para>
/// <para>线程：必须在 WPF UI 线程调用（布局模型有线程亲和性）。</para>
/// </remarks>
public static class AvalonDockLayoutSnapshot
{
    /// <summary>
    /// 捕获当前停靠树。空工作区返回 <see cref="DockModel.Root"/> 为 null 的模型；
    /// 浮动窗不作为停靠树的一部分（§8.3a）。
    /// </summary>
    public static DockModel Capture(DockingManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);

        var model = new DockModel();
        var rootPanel = manager.Layout?.RootPanel;
        if (rootPanel is null) return model;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var node = ConvertContainer(rootPanel.Children, rootPanel.Orientation, seen);
        if (node is not null) model.ReplaceRoot(node);

        // §8.3a 批边界：浮动窗几何（跨显示器 / DPI）本批不捕获，_floating 保持为空。
        return model;
    }

    private static DockNode? Convert(ILayoutElement element, HashSet<string> seen) => element switch
    {
        LayoutAnchorablePane pane => ConvertAnchorablePane(pane, seen),
        LayoutAnchorablePaneGroup group => ConvertContainer(
            group.Children.Cast<ILayoutPanelElement>(),
            group.Orientation,
            seen),
        LayoutPanel panel => ConvertContainer(
            panel.Children,
            panel.Orientation,
            seen),
        LayoutDocumentPane or LayoutDocumentPaneGroup => throw new NotSupportedException(
            $"layout element '{element.GetType().Name}' cannot be represented by DockModel " +
            "(it models dockable anchorable views only); refusing to drop it silently"),
        _ => throw new InvalidOperationException(
            $"layout element kind '{element.GetType().Name}' cannot be converted into a dock node"),
    };

    private static DockNode? ConvertAnchorablePane(LayoutAnchorablePane pane, HashSet<string> seen)
    {
        // 空窗格不承载任何视图；丢弃空容器不属于布局丢失。
        if (pane.Children.Count == 0) return null;

        var ids = new List<string>(pane.Children.Count);
        foreach (var anchorable in pane.Children)
        {
            var id = anchorable.ContentId;
            if (string.IsNullOrEmpty(id))
                throw new InvalidOperationException(
                    "a docked anchorable has no ContentId; it cannot be mapped to a view instance");

            // model 的实例身份在整棵树内必须唯一（§5.1）；重复说明布局已损坏。
            if (!seen.Add(id))
                throw new InvalidOperationException(
                    $"view instance '{id}' appears more than once in the live dock tree");

            ids.Add(id);
        }

        if (ids.Count == 1) return new DockLeaf(ids[0]);

        // SelectedContentIndex 在真实树里应始终有效；-1 时退回首项，避免把无效索引写进快照。
        var active = pane.SelectedContentIndex;
        if (active < 0 || active >= ids.Count) active = 0;
        return new DockTabs(ids, active);
    }

    /// <summary>
    /// 把面板 / 分组转成分屏树。空子容器被过滤；只有一个有效子容器时折叠。
    /// <see cref="LayoutPanel"/> 可含 N 个直接子元素，而 <see cref="DockSplit"/> 是二叉的，
    /// 因此从右向左折叠成嵌套 split，并按星号权重累计出相对比例。
    /// </summary>
    private static DockNode? ConvertContainer(
        IEnumerable<ILayoutPanelElement> children,
        Orientation orientation,
        HashSet<string> seen)
    {
        var present = new List<(ILayoutPanelElement Element, DockNode Node)>();
        foreach (var child in children)
        {
            if (Convert(child, seen) is { } converted)
                present.Add((child, converted));
        }

        switch (present.Count)
        {
            case 0:
                return null;
            case 1:
                return present[0].Node;
        }

        var dockOrientation = orientation == Orientation.Horizontal
            ? DockOrientation.Horizontal
            : DockOrientation.Vertical;

        var accumulator = present[^1].Node;
        var restWeight = Weight(present[^1].Element, orientation);

        for (var i = present.Count - 2; i >= 0; i--)
        {
            var weight = Weight(present[i].Element, orientation);
            var ratio = weight / (weight + restWeight);
            accumulator = new DockSplit(dockOrientation, ratio, present[i].Node, accumulator);
            restWeight += weight;
        }

        return accumulator;
    }

    /// <summary>
    /// 读取元素在主分隔方向上的权重。正常布局里 <c>DockWidth</c> / <c>DockHeight</c>
    /// 以星号表达比例；像素值也可换算为相对权重。Auto / 未设置时没有可靠信息，按均分处理
    /// （不会丢元素，只影响初始比例）。
    /// </summary>
    private static double Weight(ILayoutPanelElement element, Orientation orientation)
    {
        var length = DockLength(element, horizontal: orientation == Orientation.Horizontal);

        return length.GridUnitType switch
        {
            GridUnitType.Star when length.Value > 0 => length.Value,
            GridUnitType.Pixel when length.Value > 0 => length.Value,
            _ => 1.0,
        };
    }

    /// <summary>
    /// 取主分隔方向的停靠长度。<c>ILayoutPositionableElement</c> 是 internal，
    /// 因此按本宿主可能遇到的公开具体类型分发。
    /// </summary>
    private static GridLength DockLength(ILayoutPanelElement element, bool horizontal) => element switch
    {
        LayoutPanel panel => horizontal ? panel.DockWidth : panel.DockHeight,
        LayoutAnchorablePane pane => horizontal ? pane.DockWidth : pane.DockHeight,
        LayoutAnchorablePaneGroup group => horizontal ? group.DockWidth : group.DockHeight,
        _ => throw new InvalidOperationException(
            $"layout element '{element.GetType().Name}' has no dock size; cannot derive a split ratio"),
    };
}
