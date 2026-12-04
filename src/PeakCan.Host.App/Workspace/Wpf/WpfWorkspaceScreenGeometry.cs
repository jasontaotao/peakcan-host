using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using PeakCan.Host.App.Workspace.Layout;

namespace PeakCan.Host.App.Workspace.Wpf;

/// <summary>
/// 每显示器 WorkArea（DIP）的 WPF/Win32 实现。用 <c>EnumDisplayMonitors</c> +
/// <c>GetMonitorInfo</c> 枚举物理像素 WorkArea，再用 <c>GetDpiForMonitor</c>
/// 换算成 DIP（9a 允许该 P/Invoke；<c>VisualTreeHelper.GetDpi</c> 只适用于
/// 已有视觉树的元素，不能查询任意显示器）。
/// <para>
/// 每次读取都重新枚举，不缓存构造时快照：应用运行期间断开/新增显示器后，
/// 下一次恢复必须按当前 WorkArea 夹取，而不是用旧坐标把窗口放到不存在的屏幕。
/// </para>
/// <para>
/// P/Invoke 不可用（非 Windows / 缺少 Shcore.dll 等）时回退
/// <see cref="SystemParameters.WorkArea"/>（单屏、scale 1.0）并写 Trace warning；
/// 不做空 catch。真实多显示器 / DPI 变化只作为人工验收，不作自动测试通过依据。
/// </para>
/// </summary>
public sealed class WpfWorkspaceScreenGeometry : IWorkspaceScreenGeometry
{
    private const uint MonitorInfoPrimary = 0x00000001;
    private const int EffectiveDpi = 0; // MDT_EFFECTIVE_DPI

    public IReadOnlyList<WorkspaceScreenRect> WorkAreasDip => LoadOrFallback().Areas;

    public WorkspaceScreenRect PrimaryWorkAreaDip => LoadOrFallback().Primary;

    private static (IReadOnlyList<WorkspaceScreenRect> Areas, WorkspaceScreenRect Primary)
        LoadOrFallback()
    {
        try
        {
            return LoadMonitors();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException
                                       or MarshalDirectiveException or PlatformNotSupportedException
                                       or InvalidOperationException)
        {
            // 回退不是静默降级：调用方能看到 warning，且单屏几何仍是合法值。
            Trace.TraceWarning(
                "WpfWorkspaceScreenGeometry: monitor enumeration failed " +
                $"({ex.GetType().Name}: {ex.Message}); falling back to SystemParameters.WorkArea at scale 1.0");

            var fallback = SystemParameters.WorkArea;
            var rect = new WorkspaceScreenRect(
                fallback.Left, fallback.Top, fallback.Width, fallback.Height);
            return ([rect], rect);
        }
    }

    private static (IReadOnlyList<WorkspaceScreenRect> Areas, WorkspaceScreenRect Primary) LoadMonitors()
    {
        var areas = new List<(WorkspaceScreenRect Rect, bool IsPrimary)>();

        // 委托必须在 EnumDisplayMonitors 调用期间保持存活（局部变量即可）。
        bool Collect(IntPtr monitor, IntPtr hdc, IntPtr monitorRect, IntPtr data)
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(monitor, ref info))
            {
                // 单个显示器查询失败不应中断其余显示器；跳过并留下诊断。
                Trace.TraceWarning(
                    $"WpfWorkspaceScreenGeometry: GetMonitorInfo failed for monitor 0x{monitor.ToInt64():X}; skipping it");
                return true;
            }

            var scale = GetScale(monitor);
            var physical = new WorkspaceScreenRect(
                info.Work.Left,
                info.Work.Top,
                info.Work.Right - info.Work.Left,
                info.Work.Bottom - info.Work.Top);
            areas.Add((
                WorkspaceFloatingGeometry.ToDip(physical, scale),
                (info.Flags & MonitorInfoPrimary) != 0));
            return true;
        }

        if (!EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, Collect, IntPtr.Zero) || areas.Count == 0)
            throw new InvalidOperationException("EnumDisplayMonitors returned no monitors");

        var primaryIndex = areas.FindIndex(a => a.IsPrimary);
        if (primaryIndex < 0) primaryIndex = 0;

        return (
            areas.Select(a => a.Rect).ToList(),
            areas[primaryIndex].Rect);
    }

    /// <summary>显示器 DPI 相对 96 的倍数；查询失败时按 1.0 处理并记录 warning。</summary>
    private static double GetScale(IntPtr monitor)
    {
        if (GetDpiForMonitor(monitor, EffectiveDpi, out var dpiX, out _) == 0 && dpiX > 0)
            return dpiX / 96.0;

        Trace.TraceWarning(
            $"WpfWorkspaceScreenGeometry: GetDpiForMonitor failed for monitor 0x{monitor.ToInt64():X}; assuming 96 DPI");
        return 1.0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    private delegate bool MonitorEnumProc(
        IntPtr monitor, IntPtr hdc, IntPtr monitorRect, IntPtr data);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(
        IntPtr hdc, IntPtr clipRect, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);
}
