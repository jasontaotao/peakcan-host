using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DockingProbe;

/// <summary>
/// 只读的 Win32 DPI/显示器查询。用于记录实测环境，不修改系统设置。
/// </summary>
internal static class NativeDpi
{
    private const int MdtEffectiveDpi = 0;

    public static string DescribeProcessDpiAwareness()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            var hr = GetProcessDpiAwareness(process.Handle, out var awareness);
            if (hr != 0)
            {
                return $"hr=0x{hr:X8}";
            }

            return awareness switch
            {
                0 => "Unaware",
                1 => "SystemAware",
                2 => "PerMonitorAware",
                _ => awareness.ToString(),
            };
        }
        catch (Exception ex)
        {
            return $"unknown: {ex.GetType().Name}";
        }
    }

    public static uint WindowDpi(IntPtr hwnd)
        => hwnd == IntPtr.Zero ? 96u : GetDpiForWindow(hwnd);

    public static bool IsWindowVisibleSafe(IntPtr hwnd)
        => hwnd != IntPtr.Zero && IsWindowVisible(hwnd);

    public static IReadOnlyList<MonitorEntry> EnumerateMonitors()
    {
        var monitors = new List<MonitorEntry>();

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMonitor, IntPtr hdc, ref Rect rect, IntPtr data) =>
        {
            uint dpiX = 96;
            uint dpiY = 96;
            var hr = GetDpiForMonitor(hMonitor, MdtEffectiveDpi, out dpiX, out dpiY);
            if (hr != 0)
            {
                dpiX = 96;
                dpiY = 96;
            }

            var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
            GetMonitorInfo(hMonitor, ref info);

            monitors.Add(new MonitorEntry(
                hMonitor,
                dpiX,
                dpiY,
                info.WorkRect.Right - info.WorkRect.Left,
                info.WorkRect.Bottom - info.WorkRect.Top));

            return true;
        }, IntPtr.Zero);

        return monitors;
    }

    public sealed record MonitorEntry(IntPtr Handle, uint DpiX, uint DpiY, int WorkWidth, int WorkHeight);

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref Rect rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint Size;
        public Rect MonitorRect;
        public Rect WorkRect;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clipRect, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo info);

    [DllImport("Shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("Shcore.dll")]
    private static extern int GetProcessDpiAwareness(IntPtr hProcess, out int awareness);
}
