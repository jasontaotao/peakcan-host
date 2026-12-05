using System.Windows;
using System.Windows.Controls;
using AvalonDock;
using AvalonDock.Layout;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;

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
/// <b>浮动窗按窗口组捕获。</b>每个真实浮动窗口对应一个 <see cref="FloatingWindowGroup"/>
/// （DIP 几何 + 组内 leaf/tabs/split 布局）；浮动视图不再出现在停靠树里，避免同一实例
/// 被两处同时保存。多浮动窗的 z-order 与停靠组结构不保证逐字节一致（设计 §2.2），
/// 但窗口组、实例、tab 顺序/活动项与几何必须恢复。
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
    /// 捕获当前停靠树与浮动窗口组。空工作区返回 <see cref="DockModel.Root"/> 为 null 的模型。
    /// </summary>
    public static DockModel Capture(DockingManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);

        var model = new DockModel();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var rootPanel = manager.Layout?.RootPanel;
        if (rootPanel is not null)
        {
            var node = ConvertContainer(rootPanel.Children, rootPanel.Orientation, seen);
            if (node is not null) model.ReplaceRoot(node);
        }

        // §5.3：浮动窗口按窗口组捕获；seen 与停靠树共用，保证实例 id 整份布局唯一。
        foreach (var control in manager.FloatingWindows)
        {
            if (control.Model is not { } windowModel) continue;

            var node = ConvertFloatingModel(windowModel, seen);
            if (node is null) continue;

            model.AddFloatingWindowGroup(new FloatingWindowGroup(
                control.Left, control.Top, control.Width, control.Height, node));
        }

        return model;
    }

    /// <summary>
    /// 捕获为工作区投影（<see cref="WorkspaceDockTree"/>）：停靠树节点保留原始 JSON，
    /// 浮动窗口组逐一转成 <see cref="WorkspaceFloatingWindow"/>。
    /// </summary>
    public static WorkspaceDockTree CaptureWorkspaceLayout(
        DockingManager manager, string? activeViewInstanceId)
    {
        var dock = Capture(manager);
        return new WorkspaceDockTree(
            dock.Root is null ? null : DockNodeJson.Write(dock.Root),
            activeViewInstanceId,
            dock.FloatingWindowGroups.Select(g => new WorkspaceFloatingWindow(
                g.Left, g.Top, g.Width, g.Height, DockNodeJson.Write(g.Layout), g.Raw)).ToList(),
            Raw: null);
    }

    /// <summary>
    /// 把浮动窗口模型转成组内布局。单子容器折叠；多子按水平分屏折叠。
    /// 文档浮动窗（AvalonDock 的文档窗格）无法用 <see cref="DockModel"/> 表达，
    /// 必须显式失败——静默丢弃就是布局丢失。
    /// </summary>
    internal static DockNode? ConvertFloatingModel(ILayoutElement model, HashSet<string> seen)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(seen);

        if (model is LayoutDocumentFloatingWindow)
            throw new NotSupportedException(
                "document floating windows cannot be represented by DockModel " +
                "(it models dockable anchorable views only); refusing to drop them silently");

        if (model is not LayoutAnchorableFloatingWindow anchorableWindow)
            throw new NotSupportedException(
                $"floating window model '{model.GetType().Name}' cannot be converted into a dock group");

        // 已关闭/正在关闭的浮动窗仍留在 manager.FloatingWindows 里，但其模型
        // 已没有 RootPanel；此时没有可捕获的内容，跳过该窗口不属于布局丢失。
        if (anchorableWindow.RootPanel is null)
            return null;

        return ConvertContainer(
            anchorableWindow.RootPanel.Children.Cast<ILayoutPanelElement>(),
            Orientation.Horizontal,
            seen);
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
