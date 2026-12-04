using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Registry;

namespace PeakCan.Host.App.Workspace.Wpf;

/// <summary>
/// 旧布局字段到停靠树的映射（§8.4）。本批只做右栏宽度→分隔比例。
/// <para>
/// 旧 <c>RightPanelColumn.Width</c> 是 GridSplitter 的像素列宽；换壳后该列消失，
/// 必须映射为初始分隔比例，否则用户调过的宽度每次重启都丢。
/// </para>
/// <para>
/// 本类只处理纯内存的 <see cref="DockModel"/>，不引用停靠库类型——比例如何落到
/// 真实承载树由 WPF 层负责（架构边界同 <c>AvalonDockWorkspaceHost</c>）。
/// </para>
/// </summary>
public static class LegacyLayoutMigration
{
    private const double MinRatio = 0.15;
    private const double MaxRatio = 0.75;

    /// <summary>旧右栏像素宽度 → 右栏占整条分屏的比例（限定在可用的合理区间）。</summary>
    public static double RightPanelWidthToRatio(double rightWidth, double totalWidth)
    {
        if (totalWidth <= 0) return 0.3;
        var ratio = rightWidth / totalWidth;
        if (double.IsNaN(ratio) || ratio <= 0) return MinRatio;
        return Math.Clamp(ratio, MinRatio, MaxRatio);
    }

    /// <summary>
    /// 把比例写进默认骨架里“主区域 | 右栏”的那条水平分屏。
    /// 只接受根节点恰好是这条分屏的默认骨架；返回是否写入。
    /// <para>
    /// 参数 <paramref name="ratio"/> 是**右栏占比**（与旧字段 <c>RightPanelWidth</c> 同义）。
    /// <see cref="DockSplit.Ratio"/> 是 **First（主区域/左侧）占比**
    /// （见 <c>AvalonDockWorkspaceHost.BuildSplit</c> 与 <c>AvalonDockLayoutSnapshot</c> 的
    /// 权重换算），所以这里必须在边界处换算成 <c>1 - ratio</c>。
    /// </para>
    /// </summary>
    public static bool ApplyRightPanelRatio(
        DockModel model, WorkspaceViewRegistry registry, double ratio)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(registry);

        if (!IsUsableRatio(ratio) || model.Root is not DockSplit split) return false;
        if (!IsMainRightSplit(split, registry)) return false;

        model.ReplaceRoot(split with { Ratio = 1 - ratio });
        return true;
    }

    /// <summary>
    /// 从停靠树读回“主区域 | 右栏”的分屏比例（右栏占比）。找不到返回 false——
    /// 用户把右栏拆散/并进主区域后结构不再是这条分屏，调用方应保留旧值而不是写 0。
    /// <para>
    /// 与 <see cref="ApplyRightPanelRatio"/> 对称：<see cref="DockSplit.Ratio"/> 是
    /// First 占比，这里换算回右栏占比（<c>1 - split.Ratio</c>）。
    /// </para>
    /// </summary>
    public static bool TryGetRightPanelRatio(
        DockNode? root, WorkspaceViewRegistry registry, out double ratio)
    {
        ArgumentNullException.ThrowIfNull(registry);

        ratio = 0;
        return root is not null && TryFindMainRightSplit(root, registry, out ratio);
    }

    /// <summary>只匹配整窗根分屏；不使用递归 TryGetRightPanelRatio（那会误选后代分屏）。</summary>
    public static bool TryGetRootRightPanelRatio(
        DockNode? root, WorkspaceViewRegistry registry, out double ratio)
    {
        ArgumentNullException.ThrowIfNull(registry);

        ratio = 0;
        if (root is not DockSplit split || !IsMainRightSplit(split, registry)) return false;
        ratio = 1 - split.Ratio;
        return true;
    }

    private static bool TryFindMainRightSplit(
        DockNode node, WorkspaceViewRegistry registry, out double ratio)
    {
        ratio = 0;
        if (node is not DockSplit split) return false;

        if (IsMainRightSplit(split, registry))
        {
            // DockSplit.Ratio 是 First（主区）占比；对外语义是右栏占比。
            ratio = 1 - split.Ratio;
            return true;
        }

        return TryFindMainRightSplit(split.First, registry, out ratio)
               || TryFindMainRightSplit(split.Second, registry, out ratio);
    }

    /// <summary>
    /// 这条分屏是否就是“左主区域 / 右栏”：Second 里有右栏视图、First 里有主区域视图。
    /// 两个条件都要，避免把主区域内部的水平分屏误认成右栏边界。
    /// </summary>
    private static bool IsMainRightSplit(DockSplit split, WorkspaceViewRegistry registry)
        => split.Orientation == DockOrientation.Horizontal
           && ContainsCategory(split.Second, registry, WorkspaceDockLayoutBuilder.RightCategory)
           && ContainsCategory(split.First, registry, WorkspaceDockLayoutBuilder.MainCategory);

    private static bool ContainsCategory(
        DockNode node, WorkspaceViewRegistry registry, string category) => node switch
    {
        DockLeaf leaf => IsCategory(registry, leaf.ViewInstanceId, category),
        DockTabs tabs => tabs.ViewInstanceIds.Any(id => IsCategory(registry, id, category)),
        DockSplit split => ContainsCategory(split.First, registry, category)
                           || ContainsCategory(split.Second, registry, category),
        _ => false,
    };

    private static bool IsCategory(
        WorkspaceViewRegistry registry, string viewInstanceId, string category)
        => registry.TryGet(viewInstanceId, out var descriptor)
           && descriptor is not null
           && descriptor.Category == category;

    private static bool IsUsableRatio(double ratio)
        => double.IsFinite(ratio) && ratio > 0 && ratio < 1;
}
