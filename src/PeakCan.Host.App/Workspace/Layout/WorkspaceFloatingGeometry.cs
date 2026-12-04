namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>屏幕矩形（DIP）：Left/Top 是虚拟屏幕坐标，Width/Height 是尺寸。</summary>
public sealed record WorkspaceScreenRect(double Left, double Top, double Width, double Height);

/// <summary>
/// 屏幕几何来源：各显示器 WorkArea（DIP）与主显示器 WorkArea（DIP）。
/// 抽成接口是为了让夹取纯逻辑可在测试中注入显示器布局，不依赖真实多屏环境。
/// </summary>
public interface IWorkspaceScreenGeometry
{
    IReadOnlyList<WorkspaceScreenRect> WorkAreasDip { get; }

    WorkspaceScreenRect PrimaryWorkAreaDip { get; }
}

/// <summary>
/// 浮动窗口几何纯逻辑。文件按 DIP 保存；恢复时按各显示器 WorkArea 做可见面积校验，
/// 而不是只看 <c>SystemParameters.VirtualScreen*</c>（多显示器断开/DPI 变化后
/// 窗口可能完全落在屏幕外）。真实 DPI 变化/显示器断开属于人工验收，不在自动测试内。
/// </summary>
public static class WorkspaceFloatingGeometry
{
    /// <summary>
    /// 几何是否可用于恢复：四个值都必须有限，宽高必须为正。
    /// 不满足时宿主跳过该浮动窗口并上报 FailedWindows（设计 §5.3）。
    /// </summary>
    public static bool IsUsable(double left, double top, double width, double height)
        => double.IsFinite(left) && double.IsFinite(top)
           && double.IsFinite(width) && double.IsFinite(height)
           && width > 0 && height > 0;

    /// <summary>物理像素 WorkArea → DIP。scale 是显示器 DPI 相对 96 的倍数。</summary>
    public static WorkspaceScreenRect ToDip(WorkspaceScreenRect physical, double scale)
        => new(physical.Left / scale, physical.Top / scale,
            physical.Width / scale, physical.Height / scale);

    /// <summary>
    /// 把窗口几何夹取到与它重叠面积最大的显示器 WorkArea。
    /// 完全不可见（显示器断开）时回落到主显示器原点并置
    /// <paramref name="fellBackToPrimary"/>，由调用方记录 warning。
    /// </summary>
    public static WorkspaceScreenRect Clamp(
        double left, double top, double width, double height,
        IWorkspaceScreenGeometry screens, out bool fellBackToPrimary)
    {
        ArgumentNullException.ThrowIfNull(screens);

        fellBackToPrimary = false;
        var work = screens.WorkAreasDip
            .Select(r => (Rect: r, Area: IntersectionArea(left, top, width, height, r)))
            .OrderByDescending(x => x.Area)
            .FirstOrDefault();

        if (work.Area <= 0)
        {
            // 完全不可见：回到主显示器可视区域的左上角，保证窗口一定在屏内。
            // 不沿用原坐标，否则显示器断开后窗口会被“夹”到主屏边缘之外的位置。
            fellBackToPrimary = true;
            var primary = screens.PrimaryWorkAreaDip;
            return new WorkspaceScreenRect(
                primary.Left,
                primary.Top,
                Math.Min(width, primary.Width),
                Math.Min(height, primary.Height));
        }

        var w = Math.Min(width, work.Rect.Width);
        var h = Math.Min(height, work.Rect.Height);
        var x = Math.Max(work.Rect.Left, Math.Min(left, work.Rect.Left + work.Rect.Width - w));
        var y = Math.Max(work.Rect.Top, Math.Min(top, work.Rect.Top + work.Rect.Height - h));
        return new WorkspaceScreenRect(x, y, w, h);
    }

    /// <summary>窗口矩形与显示器 WorkArea 的相交面积；不相交时为 0。</summary>
    private static double IntersectionArea(
        double left, double top, double width, double height, WorkspaceScreenRect rect)
    {
        var x1 = Math.Max(left, rect.Left);
        var y1 = Math.Max(top, rect.Top);
        var x2 = Math.Min(left + width, rect.Left + rect.Width);
        var y2 = Math.Min(top + height, rect.Top + rect.Height);
        return Math.Max(0, x2 - x1) * Math.Max(0, y2 - y1);
    }
}
