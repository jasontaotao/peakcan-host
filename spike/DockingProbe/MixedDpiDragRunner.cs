using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AvalonDock;
using AvalonDock.Controls;
using AvalonDock.Layout;
using AvalonDock.Themes;

namespace DockingProbe;

/// <summary>
/// 混合 DPI 拖回诊断：把浮动窗搬到 100% 副屏，再用"主屏上的物理坐标"驱动库的拖拽命中判定，
/// 记录每一步的实际数值，定位"副屏浮动窗拖不回主窗、无合并图标"断在哪一环。
/// <para>
/// 这不是产品代码。它反射调用 AvalonDock 内部 <c>DragService.UpdateMouseLocation</c>，
/// 因为真实鼠标拖拽无法脚本化；被调的正是真实拖拽时走的同一条判定路径。
/// </para>
/// <para>
/// 结论只在"确实存在两台不同 DPI 显示器"时有效；否则报 unverified，不得当作通过。
/// </para>
/// </summary>
internal static class MixedDpiDragRunner
{
    public static async Task RunAsync(string outputPath)
    {
        var report = new ProbeReport();
        report.Environment["probe"] = "mixed-dpi-drag";

        using var watchdog = new Timer(
            _ =>
            {
                report.AddTest("watchdog", "fail", "90 秒内未完成混合 DPI 拖回诊断，疑似 Dispatcher 死锁。");
                report.Write(outputPath);
                Console.Out.Flush();
                Environment.Exit(3);
            },
            null,
            TimeSpan.FromSeconds(90),
            Timeout.InfiniteTimeSpan);

        try
        {
            await RunCoreAsync(report);
        }
        catch (Exception ex)
        {
            report.AddTest("unhandled", "fail", ex.ToString());
        }

        report.Write(outputPath);
        Console.WriteLine($"[DockingProbe] mixed-dpi-drag report written: {outputPath}");
        Console.WriteLine($"[DockingProbe] verdict={report.Verdict}; tests={report.Tests.Count}; exit={report.ExitCode}");
        foreach (var test in report.Tests)
        {
            Console.WriteLine($"[DockingProbe] {test.Status.ToUpperInvariant()} {test.Id}: {test.Detail}");
        }

        Console.Out.Flush();
        Application.Current.Shutdown(report.ExitCode);
    }

    private static async Task RunCoreAsync(ProbeReport report)
    {
        var monitors = EnumerateMonitors();
        report.Environment["monitorCount"] = monitors.Count.ToString();
        report.Environment["monitorInfo"] = string.Join(
            "; ",
            monitors.Select(m => $"rect=({m.Rect.Left},{m.Rect.Top},{m.Rect.Right},{m.Rect.Bottom}) dpi={m.DpiX}x{m.DpiY}"));

        var mixed = monitors.Count >= 2 && monitors.Select(m => m.DpiX).Distinct().Count() >= 2;
        if (!mixed)
        {
            report.AddTest(
                "mixed-dpi-environment",
                "unverified",
                $"需要两台不同 DPI 的显示器；实测 {monitors.Count} 台，DPI={string.Join("/", monitors.Select(m => m.DpiX))}。");
            return;
        }

        report.AddTest("mixed-dpi-environment", "pass", report.Environment["monitorInfo"]);

        // ---------- 主窗口（落在主屏 = 高 DPI） ----------
        var viewModel = new ProbeViewModel();
        var view = new ProbeView { DataContext = viewModel };
        var anchorable = new LayoutAnchorable
        {
            Title = "Trace Probe",
            ContentId = "trace-probe",
            Content = view,
            CanFloat = true,
            CanClose = false,
        };
        var pane = new LayoutAnchorablePane();
        pane.Children.Add(anchorable);
        var panel = new LayoutPanel();
        panel.Children.Add(pane);

        var manager = new DockingManager
        {
            Layout = new LayoutRoot { RootPanel = panel },
            Theme = new GenericTheme(),
            AllowFloatingWindows = true,
        };

        var mainWindow = new Window
        {
            Title = "DockingProbe - mixed DPI drag",
            Width = 900,
            Height = 600,
            Left = 60,
            Top = 60,
            Content = manager,
        };

        mainWindow.Show();
        await PumpAsync(8);

        var mainHandle = new WindowInteropHelper(mainWindow).Handle;
        var mainRect = GetWindowRectPhysical(mainHandle);
        var mainDpi = GetDpiForWindow(mainHandle);
        var mainWpf = VisualTreeHelper.GetDpi(manager);
        report.Environment["mainWindow"] =
            $"rect={Fmt(mainRect)} dpi={mainDpi} wpfScale={mainWpf.DpiScaleX:F2}";

        // ---------- 浮动 ----------
        anchorable.Float();
        var floated = await WaitUntilAsync(() => manager.FloatingWindows.Any(), TimeSpan.FromSeconds(8));
        if (!floated)
        {
            report.AddTest("float", "fail", "LayoutContent.Float() 后没有产生浮动窗。");
            return;
        }

        await PumpAsync(8);
        var floating = manager.FloatingWindows.First();
        var floatingHandle = new WindowInteropHelper(floating).Handle;
        report.AddTest(
            "float",
            "pass",
            $"floatingHandle=0x{floatingHandle.ToInt64():X} dpi={GetDpiForWindow(floatingHandle)} " +
            $"rect={Fmt(GetWindowRectPhysical(floatingHandle))}");

        // 先把浮动窗钉在主屏一个不与取样点重叠的位置，做基线。
        var primary = monitors.First(m => m.DpiX == monitors.Max(x => x.DpiX));
        var secondary = monitors.First(m => m.DpiX != primary.DpiX);

        SetWindowPosPhysical(floatingHandle,
            (int)(mainRect.Right - 380), (int)(mainRect.Top + 40),
            320, 220);
        await PumpAsync(8);

        // 取样点：主屏左下角内侧，保证不落在浮动窗里。
        var primarySample = new Point(mainRect.Left + 80, mainRect.Bottom - 80);

        var baseline = await ProbeDragAsync(manager, floating, primarySample, "baseline");
        report.AddTest(
            "drag-on-primary-with-floating-on-primary",
            baseline.HostIsManager && baseline.OverlayVisible ? "pass" : "fail",
            baseline.Describe());

        // ---------- 把浮动窗搬到 100% 副屏 ----------
        var sec = secondary.Rect;
        var secW = sec.Right - sec.Left;
        var secH = sec.Bottom - sec.Top;
        var floatW = (int)(400 * secondary.DpiX / 96.0);
        var floatH = (int)(300 * secondary.DpiX / 96.0);
        SetWindowPosPhysical(floatingHandle,
            (int)(sec.Left + (secW - floatW) / 2.0),
            (int)(sec.Top + (secH - floatH) / 2.0),
            floatW, floatH);
        await PumpAsync(16);

        var floatingRectOnSecondary = GetWindowRectPhysical(floatingHandle);
        var floatingDpiOnSecondary = GetDpiForWindow(floatingHandle);
        var floatingWpfOnSecondary = VisualTreeHelper.GetDpi(floating);
        report.Environment["floatingOnSecondary"] =
            $"rect={Fmt(floatingRectOnSecondary)} dpi={floatingDpiOnSecondary} wpfScale={floatingWpfOnSecondary.DpiScaleX:F2}";
        report.AddTest(
            "floating-window-moved-to-secondary",
            floatingDpiOnSecondary == secondary.DpiX ? "pass" : "fail",
            $"dpi={floatingDpiOnSecondary} (expected {secondary.DpiX}) rect={Fmt(floatingRectOnSecondary)} " +
            $"wpfScale={floatingWpfOnSecondary.DpiScaleX:F2}");

        // ---------- 关键：浮动窗在副屏，鼠标在主屏，库能否命中主屏宿主 ----------
        var mixedProbe = await ProbeDragAsync(manager, floating, primarySample, "mixed");
        report.AddTest(
            "drag-on-primary-with-floating-on-secondary",
            mixedProbe.HostIsManager && mixedProbe.OverlayVisible && mixedProbe.OverlayCoversMainWindow
                ? "pass"
                : "fail",
            mixedProbe.Describe());

        // ---------- 决定性：把鼠标直接送到图标中心，看能否命中 drop target ----------
        // target 矩形是库的 DIP 坐标；物理 = DIP × 主窗缩放（1.50）。
        var iconCenters = ExtractTargetCenters(mixedProbe.TargetInfo, mainWpf.DpiScaleX);
        if (iconCenters.Count == 0)
        {
            report.AddTest("hit-icon-centers", "fail", $"没有解析出任何 target 矩形: {mixedProbe.TargetInfo}");
        }
        else
        {
            var hits = new List<string>();
            var anyHit = false;
            foreach (var (label2, physical) in iconCenters)
            {
                var probe = await ProbeDragAsync(manager, floating, physical, $"icon:{label2}");
                if (probe.HasDropTarget) anyHit = true;
                hits.Add($"{label2}@phys({physical.X:F0},{physical.Y:F0})->target={probe.HasDropTarget}");
            }

            report.AddTest(
                "hit-icon-centers",
                anyHit ? "pass" : "fail",
                $"浮动窗在副屏时，鼠标落在主屏图标中心能否命中 target: {string.Join("; ", hits)}");
        }

        // ---------- 对照：鼠标在副屏浮动窗自身范围 ----------
        // 库按设计从 overlay host 列表里排除正在拖拽的浮动窗自身（GetOverlayWindowHostsByZOrder），
        // 因此这里命中 null host 是预期行为，不是缺陷。
        var secondarySample = new Point(
            floatingRectOnSecondary.Left + floatingRectOnSecondary.Width / 2.0,
            floatingRectOnSecondary.Top + 40);
        var selfProbe = await ProbeDragAsync(manager, floating, secondarySample, "self");
        report.AddTest(
            "drag-on-secondary-over-floating-window-expects-null-host",
            selfProbe.HostIsFloating ? "fail" : "pass",
            selfProbe.Describe() + " （预期 host=null：库排除拖拽中的浮动窗自身）");

        // ---------- 收尾：停回主窗，确认内容仍在 ----------
        manager.DockAllFloatingWindows();
        var dockedBack = await WaitUntilAsync(
            () => manager.FloatingWindows.Count() == 0 && view.IsLoaded,
            TimeSpan.FromSeconds(10));
        report.AddTest(
            "dock-back-after-diagnosis",
            dockedBack ? "pass" : "fail",
            $"floatingWindows={manager.FloatingWindows.Count()} viewLoaded={view.IsLoaded} " +
            $"sameContent={ReferenceEquals(anchorable.Content, view)}");

        mainWindow.Close();
    }

    private sealed record DragProbeResult(
        string Label,
        string HostType,
        bool HostIsManager,
        bool HostIsFloating,
        bool OverlayVisible,
        bool OverlayCoversMainWindow,
        string OverlayRect,
        int AreaCount,
        bool HasDropTarget,
        string TargetInfo,
        string ManagerHit,
        string FloatingHit,
        string LibraryRect,
        string LibraryPoint,
        string ScreenPointPhysical,
        double ManagerScale,
        double FloatingScale)
    {
        public string Describe()
            => $"label={Label}; host={HostType}; managerHit={ManagerHit}; floatingHit={FloatingHit}; " +
               $"overlayVisible={OverlayVisible}; overlayRect={OverlayRect}; overlayCoversMain={OverlayCoversMainWindow}; " +
               $"areas={AreaCount}; dropTarget={HasDropTarget}; targets=[{TargetInfo}]; " +
               $"physicalPoint={ScreenPointPhysical}; libraryPoint={LibraryPoint}; " +
               $"libraryManagerRect={LibraryRect}; managerScale={ManagerScale:F2}; floatingScale={FloatingScale:F2}";
    }

    private static async Task<DragProbeResult> ProbeDragAsync(
        DockingManager manager,
        LayoutFloatingWindowControl floating,
        Point physicalPoint,
        string label)
    {
        var asm = typeof(DockingManager).Assembly;
        var dragServiceType = asm.GetType("AvalonDock.Controls.DragService", throwOnError: true)!;

        var ctor = dragServiceType.GetConstructor(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            new[] { typeof(LayoutFloatingWindowControl) },
            modifiers: null)!;
        var service = ctor.Invoke(new object[] { floating });

        var update = dragServiceType.GetMethod(
            "UpdateMouseLocation",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;

        // 真实拖拽是"鼠标每移动一次就调一次"，overlay 先 Show 再布局，之后才可能算出 drop target。
        // 只调一次会在 overlay 尚未完成布局时查 target，得到假阴性（baseline 也会 dropTarget=False）。
        for (var i = 0; i < 6; i++)
        {
            update.Invoke(service, new object[] { physicalPoint });
            await PumpAsync(3);
        }

        await PumpAsync(6);

        object? Field(string name) => dragServiceType
            .GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .GetValue(service);

        var currentHost = Field("_currentHost");
        var currentWindow = Field("_currentWindow") as Window;
        var areas = (System.Collections.ICollection)Field("_currentWindowAreas")!;
        var dropTarget = Field("_currentDropTarget");

        // 枚举 overlay 自己给出的所有 drop target 及其检测矩形（库算出来的，不是我们猜的采样点）。
        var targetInfo = DescribeTargets(currentWindow);

        // 库内部判定：显式接口实现 HitTestScreen（私有方法，名字带接口前缀）。
        var managerHit = TryExplicitHitTest(manager, physicalPoint, out var mHit) ? mHit.ToString() : "n/a";
        var floatingHit = TryExplicitHitTest(floating, physicalPoint, out var fHit) ? fHit.ToString() : "n/a";

        // 库自己算出的主窗口矩形（DIP）与转换后的拖拽点（DIP）。
        var managerRect = TryComputeLibraryRect(manager);
        var libraryPoint = TryTransformToDeviceDpi(manager, physicalPoint);

        var overlayRect = currentWindow is null ? "(none)" : Fmt(GetWindowRectPhysical(new WindowInteropHelper(currentWindow).Handle));

        // overlay 对齐的是 DockingManager 客户区，不是外层 Window——比较对象必须一致。
        var coversManager = false;
        if (currentWindow is not null)
        {
            var o = GetWindowRectPhysical(new WindowInteropHelper(currentWindow).Handle);
            var mgr = GetWindowRectPhysical(new WindowInteropHelper(Window.GetWindow(manager)!).Handle);
            var mgrDpi = GetDpiForWindow(new WindowInteropHelper(Window.GetWindow(manager)!).Handle);
            var scale = mgrDpi / 96.0;
            var expectedW = manager.ActualWidth * scale;
            var expectedH = manager.ActualHeight * scale;
            coversManager = Math.Abs(o.Width - expectedW) <= 6 && Math.Abs(o.Height - expectedH) <= 6;
        }

        var hostType = currentHost?.GetType().Name ?? "(null)";

        return new DragProbeResult(
            label,
            hostType,
            HostIsManager: currentHost is DockingManager,
            HostIsFloating: currentHost is LayoutFloatingWindowControl,
            OverlayVisible: currentWindow?.IsVisible == true,
            OverlayCoversMainWindow: coversManager,
            OverlayRect: overlayRect,
            AreaCount: areas.Count,
            HasDropTarget: dropTarget is not null,
            TargetInfo: targetInfo,
            ManagerHit: managerHit,
            FloatingHit: floatingHit,
            LibraryRect: managerRect,
            LibraryPoint: libraryPoint,
            ScreenPointPhysical: $"({physicalPoint.X:F0},{physicalPoint.Y:F0})",
            ManagerScale: VisualTreeHelper.GetDpi(manager).DpiScaleX,
            FloatingScale: VisualTreeHelper.GetDpi(floating).DpiScaleX);
    }

    /// <summary>
    /// 从 DescribeTargets 的文本里解析出每个 target 的矩形中心，并换算成物理像素。
    /// 形如 "DockingManagerDropTarget/DockingManagerDockLeft@(67,357,32x29); ..."。
    /// </summary>
    private static List<(string Label, Point Physical)> ExtractTargetCenters(string targetInfo, double scale)
    {
        var result = new List<(string, Point)>();
        foreach (var part in targetInfo.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var at = part.IndexOf('@');
            if (at < 0) continue;

            var label = part[..at];
            var rectText = part[(at + 1)..].Trim();
            if (!rectText.StartsWith('(')) continue;

            var inner = rectText.Trim('(', ')').Split(',');
            if (inner.Length != 3) continue;

            if (!double.TryParse(inner[0], out var x)
                || !double.TryParse(inner[1], out var y)
                || !double.TryParse(inner[2].Split('x')[0], out var w)
                || !double.TryParse(inner[2].Split('x')[1], out var h))
            {
                continue;
            }

            // DIP 中心 → 物理像素
            var cx = (x + w / 2.0) * scale;
            var cy = (y + h / 2.0) * scale;
            result.Add((label, new Point(cx, cy)));
        }

        return result;
    }

    /// <summary>
    /// 枚举 overlay 的 GetTargets()，把每个 target 的检测矩形和是否命中当前物理点记下来。
    /// 这是库自己的坐标系，避免用我们猜的采样点得出假阴性。
    /// </summary>
    private static string DescribeTargets(Window? overlay)
    {
        if (overlay is null) return "no-overlay";

        try
        {
            var getTargets = overlay.GetType().GetMethod(
                "AvalonDock.Controls.IOverlayWindow.GetTargets",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (getTargets is null) return "no-GetTargets";

            var enumerable = (System.Collections.IEnumerable)getTargets.Invoke(overlay, null)!;
            var builder = new StringBuilder();
            foreach (var target in enumerable)
            {
                if (target is null) continue;

                var type = target.GetType();
                var rects = type.GetProperty("DetectionRects")?.GetValue(target) as Rect[];
                var kind = type.GetProperty("Type")?.GetValue(target);
                var rectText = rects is null || rects.Length == 0
                    ? "(none)"
                    : string.Join("|", rects.Select(r => $"({r.Left:F0},{r.Top:F0},{r.Width:F0}x{r.Height:F0})"));
                builder.Append($"{type.Name}/{kind}@{rectText}; ");
            }

            return builder.Length == 0 ? "empty" : builder.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return $"error:{ex.GetType().Name}";
        }
    }

    private static bool TryExplicitHitTest(object target, Point physicalPoint, out bool result)
    {
        result = false;
        const string name = "AvalonDock.Controls.IOverlayWindowHost.HitTestScreen";
        for (var type = target.GetType(); type is not null; type = type.BaseType)
        {
            var method = type.GetMethod(
                name,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (method is null) continue;

            result = (bool)method.Invoke(target, new object[] { physicalPoint })!;
            return true;
        }

        return false;
    }

    private static string TryComputeLibraryRect(Visual visual)
    {
        try
        {
            var asm = typeof(DockingManager).Assembly;
            var te = asm.GetType("AvalonDock.Controls.TransformExtensions", throwOnError: true)!;
            var pointToScreenDpi = te.GetMethod(
                "PointToScreenDPI",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
            var sizeToAncestor = te.GetMethod(
                "TransformActualSizeToAncestor",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;

            var origin = (Point)pointToScreenDpi.Invoke(null, new object[] { visual, new Point(0, 0) })!;
            var size = (Size)sizeToAncestor.Invoke(null, new object[] { visual })!;
            return $"({origin.X:F0},{origin.Y:F0},{size.Width:F0}x{size.Height:F0})";
        }
        catch (Exception ex)
        {
            return $"error:{ex.GetType().Name}";
        }
    }

    private static string TryTransformToDeviceDpi(Visual visual, Point physicalPoint)
    {
        try
        {
            var asm = typeof(DockingManager).Assembly;
            var te = asm.GetType("AvalonDock.Controls.TransformExtensions", throwOnError: true)!;
            var transform = te.GetMethod(
                "TransformToDeviceDPI",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                types: new[] { typeof(Visual), typeof(Point) },
                modifiers: null)!;
            var point = (Point)transform.Invoke(null, new object[] { visual, physicalPoint })!;
            return $"({point.X:F0},{point.Y:F0})";
        }
        catch (Exception ex)
        {
            return $"error:{ex.GetType().Name}";
        }
    }

    // ---------------- Win32 ----------------

    private sealed record MonitorEntry(Rect Rect, uint DpiX, uint DpiY);

    private static List<MonitorEntry> EnumerateMonitors()
    {
        var result = new List<MonitorEntry>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data) =>
        {
            var info = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            GetMonitorInfo(hMonitor, ref info);
            GetDpiForMonitor(hMonitor, 0, out var dpiX, out var dpiY);
            var r = info.rcMonitor;
            result.Add(new MonitorEntry(
                new Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top),
                dpiX,
                dpiY));
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private static Rect GetWindowRectPhysical(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var r)) return Rect.Empty;
        return new Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
    }

    private static void SetWindowPosPhysical(IntPtr hwnd, int x, int y, int width, int height)
        => SetWindowPos(hwnd, IntPtr.Zero, x, y, width, height,
            SwpNoZOrder | SwpNoActivate | SwpShowWindow);

    private static string Fmt(Rect r) => $"({r.Left:F0},{r.Top:F0},{r.Width:F0}x{r.Height:F0})";

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    // ---------------- Dispatcher ----------------

    private static async Task PumpAsync(int rounds)
    {
        for (var i = 0; i < rounds; i++)
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(25);
        }

        return condition();
    }
}
