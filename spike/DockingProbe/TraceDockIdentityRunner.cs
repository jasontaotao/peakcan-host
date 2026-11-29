using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using AvalonDock;
using AvalonDock.Layout;
using AvalonDock.Themes;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using PeakCan.Host.App.Workspace.Wpf;

namespace DockingProbe;

/// <summary>
/// Task 5：用真实 <see cref="TraceView"/> + <see cref="TraceViewModel"/> 验证
/// <see cref="AvalonDockWorkspaceHost"/> 在“停靠 → 浮动 → 停回”往返中是否复用同一实例。
/// <para>
/// 这不是内存宿主的字典测试：窗口、DockingManager、布局模型和真实控件全部参与，
/// 结果才可作为停靠方案在该路径上的证据。多显示器 / 真实鼠标拖拽仍不在本模式范围。
/// </para>
/// </summary>
internal static class TraceDockIdentityRunner
{
    public static async Task RunAsync(string outputPath)
    {
        var report = new ProbeReport();
        report.Environment["probe"] = "trace-identity";
        report.Environment["osDescription"] = Environment.OSVersion.VersionString;

        using var watchdog = new Timer(
            _ =>
            {
                report.AddTest("watchdog", "fail", "90 秒内未完成真实 TraceView 停靠验证，疑似 Dispatcher 死锁。");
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
        Console.WriteLine($"[DockingProbe] trace-identity report written: {outputPath}");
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
        var viewModel = new TraceViewModel();
        var view = new TraceView { DataContext = viewModel };

        var manager = new DockingManager
        {
            Theme = new GenericTheme(),
            AllowFloatingWindows = true,
        };

        var host = new AvalonDockWorkspaceHost(manager);
        var window = new Window
        {
            Title = "DockingProbe - real TraceView identity",
            Width = 1000,
            Height = 700,
            Left = 80,
            Top = 80,
            Content = manager,
        };

        try
        {
            window.Show();
            var mainSource = PresentationSource.FromVisual(window);

            host.Attach("trace-a", view, viewModel);

            var attached = await WaitUntilAsync(
                () => view.IsLoaded
                      && ReferenceEquals(PresentationSource.FromVisual(view), mainSource)
                      && manager.Layout is not null,
                TimeSpan.FromSeconds(8));

            await PumpAsync(6);
            var baselineSubscribers = CountBatchAppendedSubscribers(viewModel);
            var attachSame = SameInstances(host, view, viewModel)
                             && ReferenceEquals(view.DataContext, viewModel);
            report.Environment["baselineSubscribers"] = baselineSubscribers.ToString();
            report.AddTest(
                "trace-attach-referenceidentity",
                attached && attachSame ? "pass" : "fail",
                $"attached={attached}; GetViewSame={ReferenceEquals(host.GetView("trace-a"), view)}; " +
                $"GetViewModelSame={ReferenceEquals(host.GetViewModel("trace-a"), viewModel)}; " +
                $"DataContextSame={ReferenceEquals(view.DataContext, viewModel)}; " +
                $"BatchAppendedSubscribers={baselineSubscribers}; ViewLoaded={view.IsLoaded}; " +
                $"layoutTreeAtAttach={DescribeLayout(manager.Layout.RootPanel)}");

            // ---------- Detach：真实浮动 ----------
            host.Detach("trace-a");
            var floated = await WaitUntilAsync(
                () =>
                {
                    var source = PresentationSource.FromVisual(view);
                    return manager.Layout.FloatingWindows.Count > 0
                           && source is not null
                           && !ReferenceEquals(source, mainSource);
                },
                TimeSpan.FromSeconds(10));

            await PumpAsync(8);
            var sourceWhileFloating = PresentationSource.FromVisual(view);
            var floatSame = SameInstances(host, view, viewModel)
                            && ReferenceEquals(view.DataContext, viewModel);
            var subscribersWhileFloating = CountBatchAppendedSubscribers(viewModel);
            var floatingControlVisible = manager.FloatingWindows.Any(control => control.IsVisible);

            // 浮动内容的视觉树在嵌套 HwndSource 里：用 PresentationSource 判定宿主，
            // 不用 Window.GetWindow（ADR §5.4）。
            report.AddTest(
                "trace-float-referenceidentity",
                floated && floatSame ? "pass" : "fail",
                $"floated={floated}; floatingControlVisible={floatingControlVisible}; " +
                $"floatingModelCount={manager.Layout.FloatingWindows.Count}; " +
                $"GetViewSame={ReferenceEquals(host.GetView("trace-a"), view)}; " +
                $"GetViewModelSame={ReferenceEquals(host.GetViewModel("trace-a"), viewModel)}; " +
                $"DataContextSame={ReferenceEquals(view.DataContext, viewModel)}; " +
                $"SourceIsMain={ReferenceEquals(sourceWhileFloating, mainSource)}; " +
                $"SourceType={sourceWhileFloating?.GetType().Name ?? "null"}; " +
                $"BatchAppendedSubscribers={subscribersWhileFloating}");

            // ---------- Reattach：DockAllFloatingWindows 停回 ----------
            host.Reattach("trace-a");
            var docked = await WaitUntilAsync(
                () =>
                {
                    var source = PresentationSource.FromVisual(view);
                    return manager.Layout.FloatingWindows.Count == 0
                           && source is not null
                           && ReferenceEquals(source, mainSource)
                           && FindVisualChildren<TraceView>(window).Any(candidate => ReferenceEquals(candidate, view));
                },
                TimeSpan.FromSeconds(12));

            await PumpAsync(8);
            var sourceAfterDock = PresentationSource.FromVisual(view);
            var traceViewsInMain = FindVisualChildren<TraceView>(window).Count();
            var sameViewInMain = FindVisualChildren<TraceView>(window).Any(candidate => ReferenceEquals(candidate, view));
            var dockSame = SameInstances(host, view, viewModel)
                           && ReferenceEquals(view.DataContext, viewModel);
            var subscribersAfterDock = CountBatchAppendedSubscribers(viewModel);
            var subscriptionStable = baselineSubscribers > 0 && subscribersAfterDock == baselineSubscribers;

            report.AddTest(
                "trace-dock-referenceidentity",
                docked && dockSame && sameViewInMain ? "pass" : "fail",
                $"docked={docked}; sameViewInMain={sameViewInMain}; traceViewsInMainWindow={traceViewsInMain}; " +
                $"floatingModelCount={manager.Layout.FloatingWindows.Count}; floatingControlCount={manager.FloatingWindows.Count()}; " +
                $"rootPanelChildren={manager.Layout.RootPanel?.ChildrenCount.ToString() ?? "null"}; " +
                $"layoutTree={DescribeLayout(manager.Layout.RootPanel)}; " +
                $"GetViewSame={ReferenceEquals(host.GetView("trace-a"), view)}; " +
                $"GetViewModelSame={ReferenceEquals(host.GetViewModel("trace-a"), viewModel)}; " +
                $"DataContextSame={ReferenceEquals(view.DataContext, viewModel)}; " +
                $"SourceIsMain={ReferenceEquals(sourceAfterDock, mainSource)}; " +
                $"BatchAppendedSubscribers={subscribersAfterDock}");

            report.AddTest(
                "trace-batchappended-subscriptions",
                subscriptionStable ? "pass" : "fail",
                $"baseline={baselineSubscribers}; whileFloating={subscribersWhileFloating}; afterDock={subscribersAfterDock}; " +
                "要求：afterDock 与 baseline 相同且非 0（浮动/停回不得叠加订阅）。");

            // ---------- Close：宿主释放视图，不销毁调用方实例 ----------
            host.Close("trace-a");
            await PumpAsync(8);

            var viewStillMounted = FindVisualChildren<TraceView>(window).Any(candidate => ReferenceEquals(candidate, view));
            var lookupThrew = false;
            try
            {
                _ = host.GetView("trace-a");
            }
            catch (InvalidOperationException)
            {
                lookupThrew = true;
            }

            report.AddTest(
                "trace-close-releases-host",
                !viewStillMounted && lookupThrew ? "pass" : "fail",
                $"viewStillMounted={viewStillMounted}; lookupThrewAfterClose={lookupThrew}; " +
                $"ViewLoaded={view.IsLoaded}; floatingModelCount={manager.Layout.FloatingWindows.Count}; " +
                $"rootPanelChildren={manager.Layout.RootPanel?.ChildrenCount.ToString() ?? "null"}; " +
                $"layoutTree={DescribeLayout(manager.Layout.RootPanel)}");
        }
        finally
        {
            window.Close();
            await PumpAsync(2);
        }
    }

    private static bool SameInstances(IWorkspaceDockHost host, object view, object viewModel)
        => ReferenceEquals(host.GetView("trace-a"), view)
           && ReferenceEquals(host.GetViewModel("trace-a"), viewModel);

    /// <summary>诊断用：把布局模型展开成可读树，确认空窗格/幽灵窗口是否残留。</summary>
    private static string DescribeLayout(ILayoutContainer? container)
    {
        if (container is null) return "(null)";

        var builder = new StringBuilder();
        Append(container, 0);
        return builder.ToString().TrimEnd();

        void Append(ILayoutContainer node, int depth)
        {
            foreach (var child in node.Children)
            {
                var indent = new string(' ', depth * 2);
                switch (child)
                {
                    case LayoutAnchorable anchorable:
                        builder.AppendLine($"{indent}anchorable({anchorable.ContentId}, floating={anchorable.IsFloating})");
                        break;
                    case LayoutPanel panel:
                        builder.AppendLine($"{indent}panel(children={panel.ChildrenCount}, {panel.Orientation})");
                        Append(panel, depth + 1);
                        break;
                    case LayoutAnchorablePane pane:
                        builder.AppendLine($"{indent}anchorablePane(children={pane.ChildrenCount})");
                        Append(pane, depth + 1);
                        break;
                    case ILayoutContainer nested:
                        builder.AppendLine($"{indent}{child.GetType().Name}(children={nested.ChildrenCount})");
                        Append(nested, depth + 1);
                        break;
                    default:
                        builder.AppendLine($"{indent}{child.GetType().Name}");
                        break;
                }
            }
        }
    }

    /// <summary>
    /// 读取编译器为 field-like event 生成的私有委托字段，统计订阅者数量。
    /// <para>
    /// 这是探针诊断代码，不是生产契约；C# 事件没有公开的订阅者计数 API。
    /// 找不到字段时返回 -1（让报告显式失败），不静默当成 0。
    /// </para>
    /// </summary>
    private static int CountBatchAppendedSubscribers(TraceViewModel viewModel)
    {
        var field = typeof(TraceViewModel).GetField(
            "BatchAppended",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (field?.GetValue(viewModel) is not Delegate handler) return field is null ? -1 : 0;
        return handler.GetInvocationList().Length;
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
