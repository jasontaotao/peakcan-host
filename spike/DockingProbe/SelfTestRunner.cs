using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AvalonDock;
using AvalonDock.Layout;
using AvalonDock.Themes;

namespace DockingProbe;

internal static class SelfTestRunner
{
    public static async Task RunAsync(string outputPath)
    {
        var report = new ProbeReport();

        // 看门狗：任何 Dispatcher 等待卡住都不会让探针永久挂起。
        using var watchdog = new Timer(
            _ =>
            {
                report.AddTest("watchdog", "fail", "60 秒内未完成自检，疑似 Dispatcher 死锁或模态等待。");
                report.Write(outputPath);
                Console.Out.Flush();
                Environment.Exit(3);
            },
            null,
            TimeSpan.FromSeconds(60),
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
        Console.WriteLine($"[DockingProbe] report written: {outputPath}");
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
        var assembly = typeof(DockingManager).Assembly;

        report.Environment["osDescription"] = RuntimeInformation.OSDescription;
        report.Environment["osArchitecture"] = RuntimeInformation.OSArchitecture.ToString();
        report.Environment["frameworkDescription"] = RuntimeInformation.FrameworkDescription;
        report.Environment["processArchitecture"] = RuntimeInformation.ProcessArchitecture.ToString();
        report.Environment["is64BitProcess"] = Environment.Is64BitProcess.ToString();
        report.Environment["pointerSize"] = IntPtr.Size.ToString();
        report.Environment["processDpiAwareness"] = NativeDpi.DescribeProcessDpiAwareness();
        report.Environment["avalonDockAssemblyVersion"] = assembly.GetName().Version?.ToString() ?? "(unknown)";
        report.Environment["avalonDockFileVersion"] = assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version ?? "(unknown)";
        report.Environment["avalonDockTargetFramework"] = assembly.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName ?? "(unknown)";
        report.Environment["avalonDockLocation"] = assembly.Location;
        report.Environment["entryAssembly"] = Assembly.GetEntryAssembly()?.Location ?? "(unknown)";

        // 指标 1：x86。进程位宽比构建日志更直接。
        var isX86 = !Environment.Is64BitProcess
                    && RuntimeInformation.ProcessArchitecture == Architecture.X86
                    && IntPtr.Size == 4;
        report.AddTest(
            "x86-process",
            isX86 ? "pass" : "fail",
            $"Is64BitProcess={Environment.Is64BitProcess}; ProcessArchitecture={RuntimeInformation.ProcessArchitecture}; PointerSize={IntPtr.Size}");

        // 指标 2a：.NET 10 下程序集可加载、类型可解析、核心类型可构造。
        var loadDetail = new StringBuilder();
        var loadOk = true;
        try
        {
            var types = assembly.GetTypes();
            loadDetail.Append($"types={types.Length}");
            _ = new DockingManager();
            _ = new LayoutRoot();
            _ = new GenericTheme();
            loadDetail.Append("; constructed DockingManager/LayoutRoot/GenericTheme");
        }
        catch (ReflectionTypeLoadException ex)
        {
            loadOk = false;
            loadDetail.Append("ReflectionTypeLoadException: ");
            foreach (var loaderException in ex.LoaderExceptions.Where(e => e is not null).Take(5))
            {
                loadDetail.Append(loaderException!.Message).Append(" | ");
            }
        }
        catch (Exception ex)
        {
            loadOk = false;
            loadDetail.Append($"{ex.GetType().Name}: {ex.Message}");
        }

        report.AddTest("net10-assembly-load", loadOk ? "pass" : "fail", loadDetail.ToString());

        // 指标 2b：窗口真实出现（有 HWND 且 IsWindowVisible）。
        ProbeWindow window;
        try
        {
            window = new ProbeWindow(interactive: false);
            window.Show();
            await PumpAsync(8);
        }
        catch (Exception ex)
        {
            report.AddTest("net10-window-shown", "fail", $"{ex.GetType().Name}: {ex}");
            return;
        }

        var hwnd = new WindowInteropHelper(window).Handle;
        var windowVisible = window.IsVisible
                            && PresentationSource.FromVisual(window) is not null
                            && NativeDpi.IsWindowVisibleSafe(hwnd);
        report.AddTest(
            "net10-window-shown",
            windowVisible ? "pass" : "fail",
            $"IsVisible={window.IsVisible}; PresentationSource={(PresentationSource.FromVisual(window) is null ? "null" : "ok")}; hwnd=0x{hwnd.ToInt64():X}; IsWindowVisible={NativeDpi.IsWindowVisibleSafe(hwnd)}; Loaded={window.View.IsLoaded}");

        var vm = window.ViewModel;
        var view = window.View;
        vm.Counter = 42;
        vm.Note = "state-preserved";
        var marker = vm.Marker;
        await PumpAsync(4);

        var initialMount = ReferenceEquals(Window.GetWindow(view), window)
                           && ReferenceEquals(window.Anchorable.Content, view)
                           && ReferenceEquals(view.DataContext, vm)
                           && view.IsLoaded;
        report.AddTest(
            "dock-initial-mount",
            initialMount ? "pass" : "fail",
            $"Window.GetWindow(view)={(Window.GetWindow(view) is null ? "null" : "main")}; SameContent={ReferenceEquals(window.Anchorable.Content, view)}; SameViewModel={ReferenceEquals(view.DataContext, vm)}; ViewLoaded={view.IsLoaded}; LoadedCount={view.LoadedCount}");

        // 指标 4（部分）：记录真实 DPI/显示器环境。只有确实在 150% 下才标 pass。
        var windowDpi = NativeDpi.WindowDpi(hwnd);
        var wpfDpi = VisualTreeHelper.GetDpi(window.Manager);
        var monitors = NativeDpi.EnumerateMonitors();
        report.Environment["monitorCount"] = monitors.Count.ToString();
        report.Environment["monitorInfo"] = string.Join(
            "; ",
            monitors.Select(m => $"0x{m.Handle.ToInt64():X} dpi={m.DpiX}x{m.DpiY} work={m.WorkWidth}x{m.WorkHeight}"));
        report.Environment["windowDpi"] = $"{windowDpi} ({windowDpi / 96.0:P0})";
        report.Environment["wpfDpiScale"] = $"{wpfDpi.DpiScaleX:F2}x{wpfDpi.DpiScaleY:F2}";

        var layoutOk = window.Manager.ActualWidth > 0
                       && window.Manager.ActualHeight > 0
                       && view.ActualWidth > 0
                       && view.ActualHeight > 0;
        var dpi150 = windowDpi is >= 143 and <= 145;
        report.AddTest(
            "dpi-150-single-monitor",
            dpi150 && layoutOk ? "pass" : "unverified",
            dpi150
                ? $"实测窗口 DPI={windowDpi}（{windowDpi / 96.0:P0}），WPF DpiScale={wpfDpi.DpiScaleX:F2}；DockingManager={window.Manager.ActualWidth:F1}x{window.Manager.ActualHeight:F1}；View={view.ActualWidth:F1}x{view.ActualHeight:F1}；布局完成且无异常。"
                : $"当前窗口 DPI={windowDpi}（{windowDpi / 96.0:P0}），不是 150%，无法在此环境验证 150% 缩放；布局尺寸={window.Manager.ActualWidth:F1}x{window.Manager.ActualHeight:F1}。");

        report.AddTest(
            "multi-monitor-drag",
            "unverified",
            monitors.Count >= 2
                ? $"检测到 {monitors.Count} 台显示器，但本工具未执行人工拖出/拖回与跨屏 DPI 切换验证。"
                : $"仅检测到 {monitors.Count} 台显示器，无法验证拖出/拖回副屏；需人工在双屏 + 150% 环境补验。");

        // 指标 3a：直接搬到轻量外壳 Window 再搬回（对应总 spec §4.2 的浮动外壳）。
        var directDetail = new StringBuilder();
        var directOk = false;
        Window? shell = null;
        try
        {
            window.Anchorable.Content = null;
            await WaitUntilAsync(() => !view.IsLoaded, TimeSpan.FromSeconds(3));
            directDetail.Append($"viewLoadedAfterDetach={view.IsLoaded}; ");

            shell = new Window
            {
                Title = "Probe floating shell (direct)",
                Width = 420,
                Height = 300,
                Left = 200,
                Top = 120,
            };
            shell.Content = view;
            shell.Show();
            await WaitUntilAsync(() => ReferenceEquals(Window.GetWindow(view), shell), TimeSpan.FromSeconds(3));

            var inShell = ReferenceEquals(Window.GetWindow(view), shell)
                          && ReferenceEquals(view.DataContext, vm)
                          && vm.Counter == 42;
            directDetail.Append(
                $"inShell={inShell}; shellDpi={VisualTreeHelper.GetDpi(shell).DpiScaleX:F2}; shellVisible={shell.IsVisible}; ");

            shell.Content = null;
            shell.Close();
            await WaitUntilAsync(() => !view.IsLoaded, TimeSpan.FromSeconds(3));

            window.Anchorable.Content = view;
            await WaitUntilAsync(
                () => ReferenceEquals(Window.GetWindow(view), window) && ReferenceEquals(window.Anchorable.Content, view),
                TimeSpan.FromSeconds(3));

            var backInDock = ReferenceEquals(Window.GetWindow(view), window)
                             && ReferenceEquals(window.Anchorable.Content, view);
            var statePreserved = ReferenceEquals(view.DataContext, vm)
                                 && vm.Counter == 42
                                 && ReferenceEquals(vm.Marker, marker)
                                 && vm.Frames.Count == 3
                                 && string.Equals(vm.Note, "state-preserved", StringComparison.Ordinal);

            directDetail.Append(
                $"backInDock={backInDock}; SameViewModel={ReferenceEquals(view.DataContext, vm)}; Counter={vm.Counter}; MarkerSame={ReferenceEquals(vm.Marker, marker)}; Frames={vm.Frames.Count}; Note={vm.Note}; " +
                $"LoadedCount={view.LoadedCount}; UnloadedCount={view.UnloadedCount}");

            directOk = inShell && backInDock && statePreserved;
        }
        catch (Exception ex)
        {
            directDetail.Append($"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (shell is not null)
            {
                shell.Content = null;
                shell.Close();
            }
        }

        report.AddTest(
            "remount-direct-window-referenceequals",
            directOk ? "pass" : "fail",
            directDetail.ToString());

        // 指标 3b：AvalonDock 自己的 Float()/Dock()，验证停靠面板 ↔ 浮动窗口往返。
        var floatDetail = new StringBuilder();
        var floatOk = false;
        var dockBackOk = false;
        try
        {
            if (!ReferenceEquals(window.Anchorable.Content, view))
            {
                window.Anchorable.Content = view;
            }

            await WaitUntilAsync(
                () => ReferenceEquals(Window.GetWindow(view), window),
                TimeSpan.FromSeconds(3));

            // AvalonDock 把浮动内容挂在 FloatingWindowContentHost（HwndHost）内部的
            // 嵌套 HwndSource 里，Window.GetWindow(view) 看不到它；只能从宿主
            // Content DP 的根视觉树里找同一个实例。
            static UIElement? GetHostContent(DockingManager manager)
            {
                var host = manager.FloatingWindows.FirstOrDefault()?.Content;
                if (host is not DependencyObject dependencyObject)
                {
                    return null;
                }

                var field = dependencyObject.GetType().GetField(
                    "ContentProperty",
                    BindingFlags.Public | BindingFlags.Static);
                return field?.GetValue(null) is DependencyProperty contentProperty
                    ? dependencyObject.GetValue(contentProperty) as UIElement
                    : null;
            }

            floatDetail.Append(
                $"AllowFloatingWindows={window.Manager.AllowFloatingWindows}; CanFloat={window.Anchorable.CanFloat}; " +
                $"Parent={window.Anchorable.Parent?.GetType().Name ?? "null"}; ParentChildren={window.Anchorable.Parent?.ChildrenCount.ToString() ?? "n/a"}; " +
                $"FloatingWindowsBefore={window.Manager.Layout.FloatingWindows.Count}; " +
                $"RootManagerSame={ReferenceEquals(window.Anchorable.Root.Manager, window.Manager)}; ");

            var floatedEvents = 0;
            window.Manager.ContentFloated += (_, _) => floatedEvents++;

            window.Anchorable.Float();
            var floated = await WaitUntilAsync(
                () =>
                {
                    var hostContent = GetHostContent(window.Manager);
                    return window.Anchorable.IsFloating
                           && window.Manager.FloatingWindows.FirstOrDefault() is { IsVisible: true }
                           && hostContent is not null
                           && FindVisualChildren<ProbeView>(hostContent).Any(hosted => ReferenceEquals(hosted, view));
                },
                TimeSpan.FromSeconds(8));

            if (GetHostContent(window.Manager) is { } hostContent)
            {
                hostContent.UpdateLayout();
            }

            var floatingControl = window.Manager.FloatingWindows.FirstOrDefault();
            var hostRoot = GetHostContent(window.Manager);
            var viewsInHostRoot = hostRoot is null ? -1 : FindVisualChildren<ProbeView>(hostRoot).Count();
            var sameViewInHostRoot = hostRoot is not null
                                     && FindVisualChildren<ProbeView>(hostRoot).Any(hosted => ReferenceEquals(hosted, view));
            var mainSource = PresentationSource.FromVisual(window);
            var viewSourceAfterFloat = PresentationSource.FromVisual(view);
            var floatStatePreserved = ReferenceEquals(window.Anchorable.Content, view)
                                      && ReferenceEquals(view.DataContext, vm)
                                      && vm.Counter == 42
                                      && ReferenceEquals(vm.Marker, marker);

            floatDetail.Append(
                $"floated={floated}; IsFloating={window.Anchorable.IsFloating}; " +
                $"FloatingWindowsAfter={window.Manager.Layout.FloatingWindows.Count}; ApplicationWindows={Application.Current.Windows.Count}; ContentFloatedEvents={floatedEvents}; " +
                $"fwcType={floatingControl?.GetType().Name ?? "null"}; fwcIsVisible={floatingControl?.IsVisible.ToString() ?? "n/a"}; " +
                $"fwcIsLoaded={floatingControl?.IsLoaded.ToString() ?? "n/a"}; " +
                $"hostRootType={hostRoot?.GetType().Name ?? "null"}; probeViewsInHostRoot={viewsInHostRoot}; sameViewInHostRoot={sameViewInHostRoot}; " +
                $"viewSourceAfterFloat={(viewSourceAfterFloat is null ? "null" : viewSourceAfterFloat.GetType().Name)}; " +
                $"viewSourceChanged={!ReferenceEquals(viewSourceAfterFloat, mainSource)}; " +
                $"mainAncestorOfView={window.IsAncestorOf(view)}; " +
                $"SameContent={ReferenceEquals(window.Anchorable.Content, view)}; " +
                $"SameViewModel={ReferenceEquals(view.DataContext, vm)}; Counter={vm.Counter}; MarkerSame={ReferenceEquals(vm.Marker, marker)}; " +
                $"FloatingDpiScale={(floatingControl is null ? "n/a" : VisualTreeHelper.GetDpi(floatingControl).DpiScaleX.ToString("F2"))}; ");

            floatOk = floated && floatStatePreserved && sameViewInHostRoot;

            // 5.1.0 的 LayoutContent.Dock() 在"单窗格浮动后原窗格被回收"时会把内容
            // 放回浮动窗格本身（源码 DockAllFloatingWindows 注释已承认）。先测它，
            // 失败再走官方替代 DockAllFloatingWindows()。
            window.Anchorable.Dock();
            await PumpAsync(4);
            var perContentDockWorked = !window.Anchorable.IsFloating;
            if (!perContentDockWorked)
            {
                window.Manager.DockAllFloatingWindows();
            }

            window.Manager.UpdateLayout();
            window.UpdateLayout();
            await PumpAsync(6);
            var dockedBack = await WaitUntilAsync(
                () =>
                {
                    var sameViewBack = FindVisualChildren<ProbeView>(window).Any(hosted => ReferenceEquals(hosted, view));
                    return !window.Anchorable.IsFloating
                           && sameViewBack
                           && ReferenceEquals(PresentationSource.FromVisual(view), mainSource);
                },
                TimeSpan.FromSeconds(8));

            var backHost = Window.GetWindow(view);
            var viewsInMainAfterDock = FindVisualChildren<ProbeView>(window).Count();
            var sameViewInMainAfterDock = FindVisualChildren<ProbeView>(window).Any(hosted => ReferenceEquals(hosted, view));
            var viewSourceAfterDock = PresentationSource.FromVisual(view);
            dockBackOk = dockedBack
                         && sameViewInMainAfterDock
                         && ReferenceEquals(viewSourceAfterDock, mainSource)
                         && ReferenceEquals(window.Anchorable.Content, view)
                         && ReferenceEquals(view.DataContext, vm)
                         && vm.Counter == 42
                         && ReferenceEquals(vm.Marker, marker);

            // 等浮动窗口关闭与模型回收落定，记录是否有残留浮动模型。
            await Task.Delay(800);
            window.Manager.Layout.CollectGarbage();
            await PumpAsync(4);
            var floatingModelsAfterSettle = window.Manager.Layout.FloatingWindows.Count;
            var floatingControlsAfterSettle = window.Manager.FloatingWindows.Count();
            var remainingModel = window.Manager.Layout.FloatingWindows.FirstOrDefault();
            var remainingControl = window.Manager.FloatingWindows.FirstOrDefault();

            floatDetail.Append(
                $"perContentDockWorked={perContentDockWorked}; dockedBack={dockedBack}; probeViewsInMainAfterDock={viewsInMainAfterDock}; sameViewInMainAfterDock={sameViewInMainAfterDock}; " +
                $"floatingModelsAfterSettle={floatingModelsAfterSettle}; floatingControlsAfterSettle={floatingControlsAfterSettle}; " +
                $"remainingModelType={remainingModel?.GetType().Name ?? "null"}; remainingControlType={remainingControl?.GetType().Name ?? "null"}; " +
                $"remainingControlIsVisible={remainingControl?.IsVisible.ToString() ?? "n/a"}; remainingControlIsLoaded={remainingControl?.IsLoaded.ToString() ?? "n/a"}; " +
                $"remainingControlInAppWindows={(remainingControl is null ? "n/a" : Application.Current.Windows.Cast<Window>().Contains(remainingControl).ToString())}; " +
                $"IsFloatingAfterDock={window.Anchorable.IsFloating}; ParentAfterDock={window.Anchorable.Parent?.GetType().Name ?? "null"}; " +
                $"ParentRootIsMain={(window.Anchorable.Parent?.Root == window.Manager.Layout)}; FloatingWindowsAfterDock={window.Manager.Layout.FloatingWindows.Count}; " +
                $"paneControlsInMainAfterDock={FindVisualChildren<AvalonDock.Controls.LayoutAnchorablePaneControl>(window).Count()}; " +
                $"backWindow={(backHost is null ? "null" : backHost.GetType().FullName)}; " +
                $"viewSourceAfterDock={(viewSourceAfterDock is null ? "null" : viewSourceAfterDock.GetType().Name)}; sourceBackToMain={ReferenceEquals(viewSourceAfterDock, mainSource)}; " +
                $"StillSameContent={ReferenceEquals(window.Anchorable.Content, view)}; StillSameViewModel={ReferenceEquals(view.DataContext, vm)}; Counter={vm.Counter}; MarkerSame={ReferenceEquals(vm.Marker, marker)}; " +
                $"LoadedCount={view.LoadedCount}; UnloadedCount={view.UnloadedCount}");
        }
        catch (Exception ex)
        {
            floatDetail.Append($"{ex.GetType().Name}: {ex.Message}");
        }

        report.AddTest(
            "float-dock-referenceequals",
            floatOk && dockBackOk ? "pass" : "fail",
            floatDetail.ToString());

        // 指标 5：许可。读取实际消费包内的 LICENSE，并明确记录它不是 MIT。
        var assemblyVersion = assembly.GetName().Version;
        if (assemblyVersion is null)
        {
            // 不静默兜底成某个版本：版本拿不到就无法证明读的是实际消费包的 LICENSE。
            report.AddTest(
                "license",
                "fail",
                "AvalonDock assembly version is null; 无法定位实际消费包的 LICENSE，拒绝猜测版本。");
            window.Close();
            await PumpAsync(2);
            return;
        }

        var version = assemblyVersion.ToString(3);
        var mainLicense = LicenseProbe.Inspect("Dirkster.AvalonDock", version);
        var coreLicense = LicenseProbe.Inspect("Dirkster.AvalonDock.Core", version);
        var licenseOk = mainLicense.Found
                        && mainLicense.IsMsPl == true
                        && coreLicense.Found
                        && coreLicense.IsMsPl == true;

        report.AddTest(
            "license",
            licenseOk ? "pass" : "fail",
            $"包内许可=Ms-PL（不是 MIT）；允许闭源商用、无运行时费用；义务：保留版权/专利/署名通知，二进制分发须遵守 Ms-PL。" +
            $" main: found={mainLicense.Found}; msPl={mainLicense.IsMsPl}; path={mainLicense.Path}; sha256={mainLicense.Sha256}" +
            $" | core: found={coreLicense.Found}; msPl={coreLicense.IsMsPl}; path={coreLicense.Path}; sha256={coreLicense.Sha256}");

        window.Close();
        await PumpAsync(2);
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root)
        where T : DependencyObject
    {
        var childCount = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < childCount; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var descendant in FindVisualChildren<T>(child))
            {
                yield return descendant;
            }
        }
    }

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
