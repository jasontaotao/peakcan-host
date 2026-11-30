using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using AvalonDock;
using AvalonDock.Layout;

namespace DockingProbe;

/// <summary>
/// 真实鼠标拖拽诊断：在交互探针里挂 Win32 消息钩子和库内部状态采样，
/// 用来定位"副屏浮动窗拖不回主窗、无合并图标"断在哪一环。
/// <para>
/// 三类证据：
/// 1) Win32 移动消息是否按序到达（WM_ENTERSIZEMOVE → WM_MOVING… → WM_EXITSIZEMOVE）；
///    库源码注释（issue #587）声称跨不同 DPI 显示器拖拽会让该模态循环异常结束。
/// 2) 库 <c>DragService</c> 的 host/overlay/dropTarget 状态（反射，诊断专用）。
/// 3) 浮动窗与主窗的物理坐标、DPI。
/// </para>
/// <para>
/// 只写诊断输出，不改变任何行为；消息一律交还库处理（handled 恒为 false）。
/// </para>
/// </summary>
internal sealed class DragDiagnostics : IDisposable
{
    private const int WmMoving = 0x0216;
    private const int WmEnterSizeMove = 0x0231;
    private const int WmExitSizeMove = 0x0232;
    private const int WmDpiChanged = 0x02E0;

    private readonly DockingManager _manager;
    private readonly Action<string> _sink;
    private readonly StringBuilder _log = new();
    private readonly string _logPath;

    private readonly List<HwndSource> _hookedSources = [];
    private readonly Dictionary<IntPtr, Window> _windowByHandle = [];

    // WM_MOVING 每帧都来；只在状态签名变化时落一行，避免刷屏。
    private string _lastSignature = string.Empty;

    public DragDiagnostics(DockingManager manager, Action<string> sink, string logPath)
    {
        _manager = manager;
        _sink = sink;
        _logPath = logPath;

        _manager.LayoutFloatingWindowControlCreated += OnFloatingWindowCreated;
        Write($"diagnostics armed; log -> {logPath}");
    }

    public void Dispose()
    {
        _manager.LayoutFloatingWindowControlCreated -= OnFloatingWindowCreated;
        foreach (var source in _hookedSources)
        {
            source.RemoveHook(OnMessage);
        }

        _hookedSources.Clear();
        Flush();
    }

    /// <summary>把内存日志刷到文件；窗口关闭或用户点"保存日志"时调用。</summary>
    public void Flush()
    {
        try
        {
            var directory = Path.GetDirectoryName(_logPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(_logPath, _log.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception ex)
        {
            // 诊断失败不得影响被测行为，但必须可见地上报，不静默吞掉。
            _sink($"[log write failed] {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void OnFloatingWindowCreated(object? sender, LayoutFloatingWindowControlCreatedEventArgs e)
    {
        var floating = e.LayoutFloatingWindowControl;
        Write($"floating-window-created: {DescribeWindow(floating)}");

        if (PresentationSource.FromVisual(floating) is HwndSource existing)
        {
            Hook(existing, floating);
            return;
        }

        floating.SourceInitialized += (_, _) =>
        {
            if (PresentationSource.FromVisual(floating) is HwndSource source)
            {
                Hook(source, floating);
            }
        };
    }

    private void Hook(HwndSource source, Window floating)
    {
        if (_hookedSources.Contains(source)) return;

        _hookedSources.Add(source);
        _windowByHandle[source.Handle] = floating;
        source.AddHook(OnMessage);
        Write($"hook installed on floating hwnd=0x{source.Handle.ToInt64():X}; {DescribeWindow(floating)}");
    }

    private IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // 诊断只观察，不拦截：库必须照常收到全部消息。
        handled = false;

        var floating = _windowByHandle.TryGetValue(hwnd, out var w) ? w : null;

        switch (msg)
        {
            case WmEnterSizeMove:
                _lastSignature = string.Empty;
                Write($"WM_ENTERSIZEMOVE hwnd=0x{hwnd.ToInt64():X} floating={DescribeWindow(floating)}");
                break;

            case WmMoving:
                LogMovingIfChanged(floating);
                break;

            case WmExitSizeMove:
                Write($"WM_EXITSIZEMOVE hwnd=0x{hwnd.ToInt64():X} floating={DescribeWindow(floating)} " +
                      $"dragService={DescribeDragService(floating)}");
                _lastSignature = string.Empty;
                break;

            case WmDpiChanged:
                Write($"WM_DPICHANGED hwnd=0x{hwnd.ToInt64():X} newDpi={wParam.ToInt32() & 0xFFFF} " +
                      $"floating={DescribeWindow(floating)}");
                break;
        }

        return IntPtr.Zero;
    }

    private void LogMovingIfChanged(Window? floating)
    {
        var drag = DescribeDragService(floating);
        var hit = DescribeHitTest(floating);
        var signature = $"{DescribeWindow(floating)}|{drag}|{hit}";
        if (signature == _lastSignature) return;

        _lastSignature = signature;
        Write($"WM_MOVING hwnd=0x{(floating is null ? 0 : new WindowInteropHelper(floating).Handle.ToInt64()):X} " +
              $"floating={DescribeWindow(floating)} dragService={drag} {hit}");
    }

    /// <summary>
    /// 把库的命中判定链完整展开：鼠标物理坐标、库用它算出的 DIP 点、库算出的主窗矩形。
    /// 这三者决定了"合并图标"出不出现；只看窗口位置无法定性。
    /// </summary>
    private string DescribeHitTest(Window? floating)
    {
        try
        {
            GetCursorPos(out var cursor);
            var cursorPhysical = new Point(cursor.X, cursor.Y);

            var mainWindow = Window.GetWindow(_manager);
            var mainHandle = mainWindow is null ? IntPtr.Zero : new WindowInteropHelper(mainWindow).Handle;
            var mainRectPhysical = GetWindowRectPhysical(mainHandle);

            var managerRectDip = TryComputeLibraryRect(_manager);
            var pointDip = TryTransformToDeviceDpi(_manager, cursorPhysical);
            var hitManager = TryExplicitHitTest(_manager, cursorPhysical);

            var floatingRectPhysical = floating is null
                ? "(none)"
                : Fmt(GetWindowRectPhysical(new WindowInteropHelper(floating).Handle));

            return $"cursorPhys=({cursor.X},{cursor.Y}) mainWin={Fmt(mainRectPhysical)} " +
                   $"cursorDip={pointDip} managerRectDip={managerRectDip} hitManager={hitManager} " +
                   $"floatingRect={floatingRectPhysical}";
        }
        catch (Exception ex)
        {
            return $"hitError:{ex.GetType().Name}:{ex.Message}";
        }
    }

    private static string TryComputeLibraryRect(DockingManager manager)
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

            var origin = (Point)pointToScreenDpi.Invoke(null, new object[] { manager, new Point(0, 0) })!;
            var size = (Size)sizeToAncestor.Invoke(null, new object[] { manager })!;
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

    private static string TryExplicitHitTest(object target, Point physicalPoint)
    {
        const string name = "AvalonDock.Controls.IOverlayWindowHost.HitTestScreen";
        try
        {
            for (var type = target.GetType(); type is not null; type = type.BaseType)
            {
                var method = type.GetMethod(
                    name,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (method is null) continue;

                var result = method.Invoke(target, new object[] { physicalPoint });
                return result is bool b ? b.ToString() : "(null)";
            }

            return "method-missing";
        }
        catch (Exception ex)
        {
            return $"error:{ex.GetType().Name}";
        }
    }

    /// <summary>
    /// 反射读取库 <c>LayoutFloatingWindowControl._dragService</c> 及其内部 host/overlay/target。
    /// 这是诊断专用，不是生产契约；字段缺失时返回显式错误串而非静默空值。
    /// </summary>
    private static string DescribeDragService(Window? floating)
    {
        if (floating is null) return "(no-floating)";

        try
        {
            var serviceField = FindField(floating.GetType(), "_dragService");
            if (serviceField is null) return "field-missing:_dragService";

            var service = serviceField.GetValue(floating);
            if (service is null) return "null";

            var type = service.GetType();
            var host = FindField(type, "_currentHost")?.GetValue(service);
            var window = FindField(type, "_currentWindow")?.GetValue(service) as Window;
            var target = FindField(type, "_currentDropTarget")?.GetValue(service);
            var isDrag = FindField(type, "_isDrag")?.GetValue(service);
            var areas = FindField(type, "_currentWindowAreas")?.GetValue(service) as System.Collections.ICollection;

            var overlayText = window is null
                ? "(none)"
                : $"visible={window.IsVisible} rect={Fmt(GetWindowRectPhysical(new WindowInteropHelper(window).Handle))}";

            return $"isDrag={isDrag} host={(host?.GetType().Name ?? "(null)")} " +
                   $"overlay={overlayText} areas={areas?.Count ?? -1} " +
                   $"dropTarget={(target?.GetType().Name ?? "(null)")}";
        }
        catch (Exception ex)
        {
            return $"error:{ex.GetType().Name}:{ex.Message}";
        }
    }

    private static FieldInfo? FindField(Type? type, string name)
    {
        for (var t = type; t is not null; t = t.BaseType)
        {
            var field = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (field is not null) return field;
        }

        return null;
    }

    private static string DescribeWindow(Window? window)
    {
        if (window is null) return "(none)";

        var handle = new WindowInteropHelper(window).Handle;
        var dpi = handle == IntPtr.Zero ? 0 : GetDpiForWindow(handle);
        var wpfScale = PresentationSource.FromVisual(window) is null
            ? 0
            : VisualTreeHelper.GetDpi(window).DpiScaleX;

        return $"rect={Fmt(GetWindowRectPhysical(handle))} dpi={dpi} wpfScale={wpfScale:F2}";
    }

    private void Write(string line)
    {
        var entry = $"{DateTime.Now:HH:mm:ss.fff} {line}";
        _log.AppendLine(entry);
        _sink(entry);
    }

    // ---------------- Win32 ----------------

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    private static Rect GetWindowRectPhysical(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var r)) return Rect.Empty;
        return new Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
    }

    private static string Fmt(Rect r)
        => r.IsEmpty ? "(empty)" : $"({r.Left:F0},{r.Top:F0},{r.Width:F0}x{r.Height:F0})";

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
