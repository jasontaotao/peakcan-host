using System.IO;
using System.Windows;

namespace DockingProbe;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => string.Equals(a, "--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            // 自检模式：跑完自动化指标后写 JSON 并以退出码报告结果。
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var outputPath = GetArgValue(e.Args, "--out")
                ?? Path.Combine(AppContext.BaseDirectory, "selftest-report.json");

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

            Console.WriteLine($"[DockingProbe] trace-identity starting; report -> {outputPath}");
            _ = TraceDockIdentityRunner.RunAsync(outputPath);
            return;
        }

        // 交互模式：用于人工验证 150% 缩放和副屏拖出/拖回。
        var window = new ProbeWindow(interactive: true);
        MainWindow = window;
        window.Show();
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
