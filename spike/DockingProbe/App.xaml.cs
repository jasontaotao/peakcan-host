using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace DockingProbe;

public partial class App : Application
{
    private string? _crashReportPath;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        if (e.Args.Any(a => string.Equals(a, "--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            // 自检模式：跑完自动化指标后写 JSON 并以退出码报告结果。
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var outputPath = GetArgValue(e.Args, "--out")
                ?? Path.Combine(AppContext.BaseDirectory, "selftest-report.json");
            _crashReportPath = outputPath;

            Console.WriteLine($"[DockingProbe] selftest starting; report -> {outputPath}");
            _ = SelfTestRunner.RunAsync(outputPath);
            return;
        }

        if (e.Args.Any(a => string.Equals(a, "--trace-identity", StringComparison.OrdinalIgnoreCase)))
        {
            // Task 5：真实 TraceView + TraceViewModel 的停靠实例保活验证。
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var outputPath = GetArgValue(e.Args, "--out")
                ?? Path.Combine(AppContext.BaseDirectory, "trace-identity-report.json");
            _crashReportPath = outputPath;

            Console.WriteLine($"[DockingProbe] trace-identity starting; report -> {outputPath}");
            _ = TraceDockIdentityRunner.RunAsync(outputPath);
            return;
        }

        if (e.Args.Any(a => string.Equals(a, "--control-remount", StringComparison.OrdinalIgnoreCase)))
        {
            // Task 6：ScriptView（WebView2）与 TraceViewer ScottPlot 图表的停靠状态保活验证。
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var outputPath = GetArgValue(e.Args, "--out")
                ?? Path.Combine(AppContext.BaseDirectory, "control-remount-report.json");
            _crashReportPath = outputPath;

            Console.WriteLine($"[DockingProbe] control-remount starting; report -> {outputPath}");
            _ = ControlRemountRunner.RunAsync(outputPath);
            return;
        }

        if (e.Args.Any(a => string.Equals(a, "--mixed-dpi-drag", StringComparison.OrdinalIgnoreCase)))
        {
            // H4 诊断：浮动窗在 100% 副屏时，库的拖拽命中判定为何不命中主屏宿主。
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var outputPath = GetArgValue(e.Args, "--out")
                ?? Path.Combine(AppContext.BaseDirectory, "mixed-dpi-drag-report.json");
            _crashReportPath = outputPath;

            Console.WriteLine($"[DockingProbe] mixed-dpi-drag starting; report -> {outputPath}");
            _ = MixedDpiDragRunner.RunAsync(outputPath);
            return;
        }

        // 交互模式：用于人工验证 150% 缩放和副屏拖出/拖回。
        var window = new ProbeWindow(interactive: true);
        MainWindow = window;
        window.Show();
    }

    /// <summary>
    /// 探针的 Dispatcher 异常兜底：库的 HwndSource 消息钩子抛 NRE 时不能让进程
    /// 无报告退出。写一条 fail 结果并以退出码 2 结束；交互模式保持默认行为。
    /// </summary>
    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var path = _crashReportPath;
        if (path is null) return;

        _crashReportPath = null;
        try
        {
            var report = new ProbeReport();
            report.AddTest("dispatcher-unhandled", "fail", e.Exception.ToString());
            report.Write(path);
            Console.Error.WriteLine($"[DockingProbe] dispatcher-unhandled; report -> {path}");
            Console.Error.WriteLine(e.Exception);
        }
        finally
        {
            e.Handled = true;
            Shutdown(2);
        }
    }

    private static string? GetArgValue(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }
}
