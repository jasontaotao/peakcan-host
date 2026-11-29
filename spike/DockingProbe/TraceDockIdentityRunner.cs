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
/// <see cref="AvalonDockWorkspaceHost"/> 在“停靠 → 浮动 → 停回 → 关闭”往返中是否复用同一实例。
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
            await PumpAsync(4);
            Console.WriteLine("[phase] baseline");

            var mainSource = PresentationSource.FromVisual(window);
            var visibleWindowsBaseline = CountVisibleWindows();
            var anchorablePanesBaseline = CountAnchorablePanes(manager.Layout);
            report.Environment["visibleWindowsBaseline"] = visibleWindowsBaseline.ToString();
            report.Environment["anchorablePanesBaseline"] = anchorablePanesBaseline.ToString();

            host.Attach("trace-a", view, viewModel);

            var attached = await WaitUntilAsync(
                () => view.IsLoaded
                      && ReferenceEquals(PresentationSource.FromVisual(view), mainSource)
                      && manager.Layout is not null,
                TimeSpan.FromSeconds(8));

            await PumpAsync(6);
            var baselineSubscribers = CountBatchAppendedSubscribers(viewModel);
            var attachSame = SameInstances(host, "trace-a", view, viewModel)
                             && ReferenceEquals(view.DataContext, viewModel);
            report.Environment["baselineSubscribers"] = baselineSubscribers.ToString();
            report.AddTest(
                "trace-attach-referenceidentity",
                attached && attachSame && baselineSubscribers == 1 ? "pass" : "fail",
                $"attached={attached}; GetViewSame={ReferenceEquals(host.GetView("trace-a"), view)}; " +
                $"GetViewModelSame={ReferenceEquals(host.GetViewModel("trace-a"), viewModel)}; " +
                $"DataContextSame={ReferenceEquals(view.DataContext, viewModel)}; " +
                $"BatchAppendedSubscribers={baselineSubscribers}; ViewLoaded={view.IsLoaded}; " +
                $"layoutTreeAtAttach={DescribeLayout(manager.Layout)}");

            // ---------- Detach：真实浮动 ----------
            Console.WriteLine("[phase] detach-float");
            host.Detach("trace-a");
            var floated = await WaitUntilAsync(
                () =>
                {
                    var source = PresentationSource.FromVisual(view);
                    return manager.Layout.FloatingWindows.Count > 0
                           && manager.FloatingWindows.Any(control => control.IsVisible && control.IsLoaded)
                           && source is not null
                           && !ReferenceEquals(source, mainSource);
                },
                TimeSpan.FromSeconds(10));

            await PumpAsync(8);
            var sourceWhileFloating = PresentationSource.FromVisual(view);
            var floatSame = SameInstances(host, "trace-a", view, viewModel)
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
            Console.WriteLine("[phase] reattach-dock");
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
            var dockSame = SameInstances(host, "trace-a", view, viewModel)
                           && ReferenceEquals(view.DataContext, viewModel);
            var subscribersAfterDock = CountBatchAppendedSubscribers(viewModel);

            // I-2：多一个 new TraceView 也必须判失败；只 Any(ReferenceEquals) 不够。
            report.AddTest(
                "trace-dock-referenceidentity",
                docked && dockSame && sameViewInMain && traceViewsInMain == 1 ? "pass" : "fail",
                $"docked={docked}; sameViewInMain={sameViewInMain}; traceViewsInMainWindow={traceViewsInMain}; " +
                $"floatingModelCount={manager.Layout.FloatingWindows.Count}; floatingControlCount={manager.FloatingWindows.Count()}; " +
                $"rootPanelChildren={manager.Layout.RootPanel?.ChildrenCount.ToString() ?? "null"}; " +
                $"layoutTree={DescribeLayout(manager.Layout)}; " +
                $"GetViewSame={ReferenceEquals(host.GetView("trace-a"), view)}; " +
                $"GetViewModelSame={ReferenceEquals(host.GetViewModel("trace-a"), viewModel)}; " +
                $"DataContextSame={ReferenceEquals(view.DataContext, viewModel)}; " +
                $"SourceIsMain={ReferenceEquals(sourceAfterDock, mainSource)}; " +
                $"BatchAppendedSubscribers={subscribersAfterDock}");

            // I-2：必须同时比较浮动阶段。旧门槛只比 afterDock，
            // “浮动中 2、停回后 1”这种移动一次订阅翻倍的情况会被漏掉。
            var subscriptionStable = baselineSubscribers > 0
                                     && subscribersWhileFloating == baselineSubscribers
                                     && subscribersAfterDock == baselineSubscribers;
            report.AddTest(
                "trace-batchappended-subscriptions",
                subscriptionStable ? "pass" : "fail",
                $"baseline={baselineSubscribers}; whileFloating={subscribersWhileFloating}; afterDock={subscribersAfterDock}; " +
                "要求：baseline == whileFloating == afterDock 且非 0（浮动/停回全程不得叠加订阅）。");

            // ---------- I-3：浮动状态下 Close ----------
            Console.WriteLine("[phase] detach-for-floating-close");
            host.Detach("trace-a");
            var floatedForClose = await WaitUntilAsync(
                () => view.IsLoaded
                      && !ReferenceEquals(PresentationSource.FromVisual(view), mainSource)
                      && manager.Layout.FloatingWindows.Count > 0
                      && manager.FloatingWindows.Any(control => control.IsVisible && control.IsLoaded),
                TimeSpan.FromSeconds(10));
            await PumpAsync(8);
            var visibleWindowsWhileFloating = CountVisibleWindows();

            Console.WriteLine("[phase] close-while-floating");
            host.Close("trace-a");
            var floatingCloseClean = await WaitUntilAsync(
                () => !LayoutContainsContentId(manager.Layout, "trace-a")
                      && manager.Layout.FloatingWindows.Count == 0
                      && CountVisibleWindows() == visibleWindowsBaseline
                      && CountAnchorablePanes(manager.Layout) == anchorablePanesBaseline,
                TimeSpan.FromSeconds(12));
            await PumpAsync(6);
            var floatingLookupThrew = ThrowsInvalidOperation(() => { _ = host.GetView("trace-a"); });

            report.AddTest(
                "trace-close-while-floating",
                floatedForClose && floatingCloseClean && floatingLookupThrew ? "pass" : "fail",
                $"floatedForClose={floatedForClose}; visibleWindowsWhileFloating={visibleWindowsWhileFloating}; " +
                $"visibleWindowsAfterClose={CountVisibleWindows()}; visibleWindowsBaseline={visibleWindowsBaseline}; " +
                $"floatingModelsAfterClose={manager.Layout.FloatingWindows.Count}; floatingControlsAfterClose={manager.FloatingWindows.Count()}; " +
                $"anchorablePanesAfterClose={CountAnchorablePanes(manager.Layout)}; anchorablePanesBaseline={anchorablePanesBaseline}; " +
                $"containsTraceA={LayoutContainsContentId(manager.Layout, "trace-a")}; lookupThrew={floatingLookupThrew}; " +
                $"layoutTree={DescribeLayout(manager.Layout)}");

            // ---------- 停靠状态下 Close（非浮动路径回归） ----------
            Console.WriteLine("[phase] attach-docked-close");
            host.Attach("trace-b", view, viewModel);
            var attachedForDockedClose = await WaitUntilAsync(
                () => view.IsLoaded && ReferenceEquals(PresentationSource.FromVisual(view), mainSource),
                TimeSpan.FromSeconds(8));

            host.Close("trace-b");
            var dockedCloseClean = await WaitUntilAsync(
                () => !LayoutContainsContentId(manager.Layout, "trace-b")
                      && CountVisibleWindows() == visibleWindowsBaseline
                      && CountAnchorablePanes(manager.Layout) == anchorablePanesBaseline,
                TimeSpan.FromSeconds(8));

            var dockedLookupThrew = ThrowsInvalidOperation(() => { _ = host.GetView("trace-b"); });

            report.AddTest(
                "trace-close-while-docked",
                attachedForDockedClose && dockedCloseClean && dockedLookupThrew ? "pass" : "fail",
                $"attachedForDockedClose={attachedForDockedClose}; dockedCloseClean={dockedCloseClean}; " +
                $"visibleWindowsAfterClose={CountVisibleWindows()}; visibleWindowsBaseline={visibleWindowsBaseline}; " +
                $"anchorablePanesAfterClose={CountAnchorablePanes(manager.Layout)}; anchorablePanesBaseline={anchorablePanesBaseline}; " +
                $"containsTraceB={LayoutContainsContentId(manager.Layout, "trace-b")}; lookupThrew={dockedLookupThrew}; " +
                $"layoutTree={DescribeLayout(manager.Layout)}");

            // ---------- Minor-1：同一个 View 对象挂两个 id 必须被拒绝 ----------
            host.Attach("trace-c", view, viewModel);
            var duplicateViewRejected = false;
            try
            {
                host.Attach("trace-d", view, viewModel);
            }
            catch (InvalidOperationException)
            {
                duplicateViewRejected = true;
            }

            host.Close("trace-c");
            report.AddTest(
                "trace-duplicate-view-rejected",
                duplicateViewRejected ? "pass" : "fail",
                $"duplicateViewRejected={duplicateViewRejected}; " +
                $"traceDRegistered={LayoutContainsContentId(manager.Layout, "trace-d")}; " +
                $"layoutTree={DescribeLayout(manager.Layout)}");

            // ---------- 多浮动窗回归：关闭 A 不得漏剪 B 的幽灵浮动窗 ----------
            Console.WriteLine("[phase] dual-floating");
            var dualViewModelA = new TraceViewModel();
            var dualViewA = new TraceView { DataContext = dualViewModelA };
            var dualViewModelB = new TraceViewModel();
            var dualViewB = new TraceView { DataContext = dualViewModelB };

            host.Attach("dual-a", dualViewA, dualViewModelA);
            host.Attach("dual-b", dualViewB, dualViewModelB);
            host.Detach("dual-a");
            host.Detach("dual-b");

            var bothFloating = await WaitUntilAsync(
                () => manager.Layout.FloatingWindows.Count == 2
                      && manager.FloatingWindows.Count(control => control.IsVisible && control.IsLoaded) == 2
                      && !ReferenceEquals(PresentationSource.FromVisual(dualViewA), mainSource)
                      && !ReferenceEquals(PresentationSource.FromVisual(dualViewB), mainSource),
                TimeSpan.FromSeconds(15));
            await PumpAsync(8);

            host.Close("dual-a");
            var dualCloseClean = await WaitUntilAsync(
                () => !LayoutContainsContentId(manager.Layout, "dual-a")
                      && LayoutContainsContentId(manager.Layout, "dual-b")
                      && manager.Layout.FloatingWindows.Count == 0
                      && CountVisibleWindows() == visibleWindowsBaseline,
                TimeSpan.FromSeconds(12));
            await PumpAsync(6);

            // B 被全局 DockAll 顺带停回，detached 标记必须同步清掉：
            // 若仍标记为“已 Detach 但未浮动”，这里会抛 I-5 异常。
            var reattachBThrew = false;
            try
            {
                host.Reattach("dual-b");
            }
            catch (InvalidOperationException)
            {
                reattachBThrew = true;
            }

            var bSame = ReferenceEquals(host.GetView("dual-b"), dualViewB)
                        && ReferenceEquals(host.GetViewModel("dual-b"), dualViewModelB);
            var residualFloatingModels = manager.Layout.FloatingWindows.Count;
            var residualFloatingControls = manager.FloatingWindows.Count();

            report.AddTest(
                "trace-dual-floating-close",
                bothFloating && dualCloseClean && !reattachBThrew && bSame
                    && residualFloatingModels == 0 ? "pass" : "fail",
                $"bothFloating={bothFloating}; dualCloseClean={dualCloseClean}; " +
                $"aInLayout={LayoutContainsContentId(manager.Layout, "dual-a")}; " +
                $"bInLayout={LayoutContainsContentId(manager.Layout, "dual-b")}; " +
                $"residualFloatingModels={residualFloatingModels}; residualFloatingControls={residualFloatingControls}; " +
                $"reattachBThrew={reattachBThrew}; bSame={bSame}; " +
                $"visibleWindows={CountVisibleWindows()}; visibleWindowsBaseline={visibleWindowsBaseline}; " +
                $"layoutTree={DescribeLayout(manager.Layout)}");

            host.Close("dual-b");
            await WaitUntilAsync(
                () => !LayoutContainsContentId(manager.Layout, "dual-b")
                      && manager.Layout.FloatingWindows.Count == 0,
                TimeSpan.FromSeconds(8));
        }
        finally
        {
            window.Close();
            await PumpAsync(2);
        }
    }

    private static bool SameInstances(IWorkspaceDockHost host, string viewInstanceId, object view, object viewModel)
        => ReferenceEquals(host.GetView(viewInstanceId), view)
           && ReferenceEquals(host.GetViewModel(viewInstanceId), viewModel);

    private static bool ThrowsInvalidOperation(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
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

    private static int CountVisibleWindows()
        => Application.Current?.Windows.Cast<Window>().Count(window => window.IsVisible) ?? 0;

    /// <summary>统计布局树中所有 <see cref="LayoutAnchorablePane"/>，用于 Close 前后对账。</summary>
    private static int CountAnchorablePanes(ILayoutContainer? container)
    {
        if (container is null) return 0;

        var count = 0;
        foreach (var child in container.Children)
        {
            if (child is LayoutAnchorablePane) count++;
            if (child is ILayoutContainer nested) count += CountAnchorablePanes(nested);
        }

        return count;
    }

    private static bool LayoutContainsContentId(ILayoutContainer? container, string contentId)
    {
        if (container is null) return false;

        foreach (var child in container.Children)
        {
            if (child is LayoutContent content && string.Equals(content.ContentId, contentId, StringComparison.Ordinal))
                return true;
            if (child is ILayoutContainer nested && LayoutContainsContentId(nested, contentId))
                return true;
        }

        return false;
    }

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
