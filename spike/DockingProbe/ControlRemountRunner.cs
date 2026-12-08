using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AvalonDock;
using AvalonDock.Layout;
using AvalonDock.Themes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Web.WebView2.Core;
using NSubstitute;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Analysis.ViewModels;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Scripting;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using PeakCan.Host.App.Workspace.Wpf;
using ScottPlot;
using ScottPlot.Plottables;
using AppTraceSource = PeakCan.Host.App.Services.Trace.TraceSource;
using DbcSignal = PeakCan.HIL.Core.Dbc.Signal;
using WpfWebView2 = Microsoft.Web.WebView2.Wpf.WebView2;

namespace DockingProbe;

/// <summary>
/// Task 6：验证两类“带外部状态的控件”在 AvalonDock 停靠/浮动往返后是否保留状态。
/// <para>
/// 1. <see cref="ScriptView"/>（WebView2）：编辑器内容、光标位置、CoreWebView2 身份。
/// 2. TraceViewer 使用的 ScottPlot <see cref="ScottPlot.WPF.WpfPlot"/>：Plot 对象、
///    数据点、缩放范围与实际渲染。
/// </para>
/// <para>
/// 结论按“移动后是否重建”判定；页面重新导航或控件重新创建都算失败。WebView2 Runtime
/// 缺失等无法真机验证的情况写 <c>unverified</c>，不伪造通过。
/// </para>
/// </summary>
internal static class ControlRemountRunner
{
    private const string ScriptViewId = "script-a";
    private const string ChartViewId = "chart-a";

    public static async Task RunAsync(string outputPath)
    {
        try
        {
            // 报告里的失败原因含中文；控制台默认代码页会把它们显示成乱码。
            Console.OutputEncoding = System.Text.Encoding.UTF8;
        }
        catch
        {
            // 某些宿主不允许改编码；不影响报告文件本身（UTF-8 写入）。
        }

        var report = new ProbeReport();
        report.Environment["probe"] = "control-remount";
        report.Environment["osDescription"] = Environment.OSVersion.VersionString;
        report.Environment["processArchitecture"] = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString();
        report.Environment["is64BitProcess"] = Environment.Is64BitProcess.ToString();

        using var watchdog = new Timer(
            _ =>
            {
                report.AddTest("watchdog", "fail", "180 秒内未完成控件重挂载验证，疑似 Dispatcher 死锁或 WebView2 未响应。");
                report.Write(outputPath);
                Console.Out.Flush();
                Environment.Exit(3);
            },
            null,
            TimeSpan.FromSeconds(180),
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
        Console.WriteLine($"[DockingProbe] control-remount report written: {outputPath}");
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
        var manager = new DockingManager
        {
            Theme = new GenericTheme(),
            AllowFloatingWindows = true,
        };

        var host = new AvalonDockWorkspaceHost(manager);
        var window = new Window
        {
            Title = "DockingProbe - control remount",
            Width = 1100,
            Height = 760,
            Left = 80,
            Top = 80,
            Content = manager,
        };

        try
        {
            window.Show();
            await PumpAsync(4);
            var mainSource = PresentationSource.FromVisual(window);
            var visibleWindowsBaseline = CountVisibleWindows();

            await RunScriptViewAsync(report, manager, host, mainSource, visibleWindowsBaseline);
            await RunScottPlotAsync(report, manager, host, mainSource, visibleWindowsBaseline);
        }
        finally
        {
            window.Close();
            await PumpAsync(2);
        }
    }

    // =====================================================================
    // 1. ScriptView / WebView2
    // =====================================================================

    private static async Task RunScriptViewAsync(
        ProbeReport report,
        DockingManager manager,
        AvalonDockWorkspaceHost host,
        PresentationSource? mainSource,
        int visibleWindowsBaseline)
    {
        var scriptVm = new ScriptViewModel(
            NullLogger<ScriptViewModel>.Instance,
            new ScriptEngine(NullLogger<ScriptEngine>.Instance, null, null, null));
        scriptVm.ScriptText = "// docking-probe baseline\nconst value = 42;\n";

        var scriptView = new ScriptView { DataContext = scriptVm };
        host.Attach(ScriptViewId, scriptView, scriptVm);

        var attached = await WaitUntilAsync(
            () => scriptView.IsLoaded && ReferenceEquals(PresentationSource.FromVisual(scriptView), mainSource),
            TimeSpan.FromSeconds(10));
        await PumpAsync(6);

        var webView = FindVisualChildren<WpfWebView2>(scriptView).FirstOrDefault();
        if (webView is null)
        {
            report.AddTest(
                "scriptview-remount-state",
                "unverified",
                $"attached={attached}; 视觉树中找不到 WebView2 控件，无法验证编辑器状态。");
            host.Close(ScriptViewId);
            scriptVm.Dispose();
            return;
        }

        // 等 WebView2 初始化完成；Runtime 缺失时视图会把异常写进 EditorError。
        var initialized = await WaitUntilAsync(
            () => webView.CoreWebView2 is not null || scriptVm.EditorError is not null,
            TimeSpan.FromSeconds(25));
        await PumpAsync(6);

        if (webView.CoreWebView2 is null)
        {
            report.AddTest(
                "scriptview-remount-state",
                "unverified",
                $"attached={attached}; initialized={initialized}; WebView2 未初始化。" +
                $"editorReady={scriptVm.IsEditorReady}; editorError={scriptVm.EditorError ?? "(null)"}。" +
                "原因：WebView2 Runtime 缺失或初始化失败，未做状态断言。");

            // 仍然走完生命周期，确保不留浮动窗。
            if (manager.Layout is not null && LayoutContainsContentId(manager.Layout, ScriptViewId))
            {
                host.Close(ScriptViewId);
            }

            scriptVm.Dispose();
            return;
        }

        var coreBefore = webView.CoreWebView2;
        // Environment 是 COM 包装：先确认同一 CoreWebView2 上连续两次读取是否引用相同，
        // 再拿它做“是否重建”的判据；否则会把包装对象差异误判成环境重建。
        var environmentFirstRead = coreBefore.Environment;
        var environmentSecondRead = coreBefore.Environment;
        var environmentStableWithinCore = ReferenceEquals(environmentFirstRead, environmentSecondRead);
        var environmentBefore = environmentFirstRead;
        var documentLoaded = await WaitUntilAsync(
            () => EvaluateBoolAsync(webView, "document.readyState === 'complete' && !!document.querySelector('textarea')"),
            TimeSpan.FromSeconds(15));

        // 基线导航与初始化事件计数：从“已经加载完成”这一刻开始，只看移动过程中是否再次发生。
        var navigationCount = 0;
        var initializationCount = 0;
        void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e) => navigationCount++;
        void OnInitializationCompleted(object? sender, CoreWebView2InitializationCompletedEventArgs e)
        {
            if (e.IsSuccess) initializationCount++;
        }

        webView.NavigationCompleted += OnNavigationCompleted;
        webView.CoreWebView2InitializationCompleted += OnInitializationCompleted;

        var injectedText = "PROBE-CONTENT-12345\nline2\nline3";
        var setStateScript = $$"""
            (() => {
                const t = document.querySelector('textarea');
                if (!t) return JSON.stringify({ error: 'textarea-missing' });
                t.focus();
                t.value = {{JsonSerializer.Serialize(injectedText)}};
                t.setSelectionRange(5, 9);
                window.__dockingProbeMarker = 'marker-abc';
                // 模拟真实用户输入：input 事件会经 postMessage + ScriptEditorBridge
                // 回写 ScriptViewModel.ScriptText。这样移动后的页面重建才有 VM 兜底文本，
                // 测的是生产行为，而不是绕过桥接直接改 DOM。
                t.dispatchEvent(new Event('input', { bubbles: true }));
                return JSON.stringify({
                    value: t.value,
                    selStart: t.selectionStart,
                    selEnd: t.selectionEnd,
                    marker: window.__dockingProbeMarker || null,
                    ready: document.readyState
                });
            })()
            """;

        var baselineRaw = await EvaluateStringAsync(webView, setStateScript);
        // 等桥接把文本写回 VM：证明“内容保活”走的是生产通道。
        var scriptTextCapturedByVm = await WaitUntilAsync(
            () => string.Equals(scriptVm.ScriptText, injectedText, StringComparison.Ordinal),
            TimeSpan.FromSeconds(5));
        await PumpAsync(4);
        var baseline = EditorState.Parse(baselineRaw);

        var navBaseline = navigationCount;
        var initBaseline = initializationCount;
        var navBeforeFloat = navigationCount;
        var visibleWindowsBeforeFloat = CountVisibleWindows();

        // ---------- Detach → Float ----------
        Console.WriteLine("[phase] script-detach-float");
        var floatWatch = Stopwatch.StartNew();
        host.Detach(ScriptViewId);
        var floated = await WaitUntilAsync(
            () =>
            {
                var source = PresentationSource.FromVisual(scriptView);
                return manager.Layout.FloatingWindows.Count > 0
                       && manager.FloatingWindows.Any(control => control.IsVisible && control.IsLoaded)
                       && source is not null
                       && !ReferenceEquals(source, mainSource);
            },
            TimeSpan.FromSeconds(15));
        var floatSettleMs = floatWatch.ElapsedMilliseconds;

        await WaitForScriptDocumentAsync(webView, () => navigationCount, navBeforeFloat, TimeSpan.FromSeconds(10));
        var floatStateRaw = await EvaluateStringAsync(webView, ReadScriptStateScript);
        var floatState = EditorState.Parse(floatStateRaw);
        var floatElapsed = floatWatch.ElapsedMilliseconds; // 含最多 2 秒“观察是否重新导航”窗口
        var sourceWhileFloating = PresentationSource.FromVisual(scriptView);
        await PumpAsync(8);

        // ---------- Reattach → DockAll ----------
        Console.WriteLine("[phase] script-reattach-dock");
        var navBeforeDock = navigationCount;
        var dockWatch = Stopwatch.StartNew();
        host.Reattach(ScriptViewId);
        var docked = await WaitUntilAsync(
            () =>
            {
                var source = PresentationSource.FromVisual(scriptView);
                return manager.Layout.FloatingWindows.Count == 0
                       && source is not null
                       && ReferenceEquals(source, mainSource)
                       && scriptView.IsLoaded;
            },
            TimeSpan.FromSeconds(15));
        var dockSettleMs = dockWatch.ElapsedMilliseconds;

        await WaitForScriptDocumentAsync(webView, () => navigationCount, navBeforeDock, TimeSpan.FromSeconds(10));
        var dockStateRaw = await EvaluateStringAsync(webView, ReadScriptStateScript);
        var dockState = EditorState.Parse(dockStateRaw);
        var dockElapsed = dockWatch.ElapsedMilliseconds; // 含最多 2 秒“观察是否重新导航”窗口

        var coreAfter = webView.CoreWebView2;
        var environmentAfter = coreAfter?.Environment;
        var coreSame = ReferenceEquals(coreBefore, coreAfter);
        var environmentSame = ReferenceEquals(environmentBefore, environmentAfter);
        var environmentRebuilt = environmentStableWithinCore && !environmentSame;
        var navigationDuringMove = navigationCount - navBaseline;
        var initializationDuringMove = initializationCount - initBaseline;

        // 真实用户输入已经把文本写进 VM。页面被 NavigateToString 重建后内容能由
        // ScriptText 兜底恢复；但选区/光标与页面内状态（marker、撤销历史）不会被恢复。
        var contentPreserved = string.Equals(baseline.Value, floatState.Value, StringComparison.Ordinal)
                               && string.Equals(baseline.Value, dockState.Value, StringComparison.Ordinal);
        var cursorPreserved = baseline.SelectionStart == floatState.SelectionStart
                              && baseline.SelectionStart == dockState.SelectionStart
                              && baseline.SelectionEnd == floatState.SelectionEnd
                              && baseline.SelectionEnd == dockState.SelectionEnd;
        var markerPreserved = string.Equals(baseline.Marker, floatState.Marker, StringComparison.Ordinal)
                              && string.Equals(baseline.Marker, dockState.Marker, StringComparison.Ordinal);
        var pageRebuilt = navigationDuringMove > 0 || !markerPreserved;

        var failureReasons = new List<string>();
        if (!contentPreserved) failureReasons.Add("编辑器内容丢失");
        if (!cursorPreserved) failureReasons.Add("光标/选区位置丢失");
        if (!coreSame) failureReasons.Add("CoreWebView2 重新创建");
        if (environmentRebuilt) failureReasons.Add("CoreWebView2Environment 变化");
        if (initializationDuringMove > 0) failureReasons.Add("CoreWebView2 初始化事件再次触发");
        if (pageRebuilt) failureReasons.Add($"页面被重新导航（移动中 NavigationCompleted={navigationDuringMove}，页面标记保留={markerPreserved}）");

        var passed = contentPreserved && cursorPreserved && coreSame && !environmentRebuilt
                     && initializationDuringMove == 0 && navigationDuringMove == 0;

        report.Environment["scriptCoreSame"] = coreSame.ToString();
        report.Environment["scriptEnvironmentStableWithinCore"] = environmentStableWithinCore.ToString();
        report.Environment["scriptEnvironmentSame"] = environmentSame.ToString();
        report.Environment["scriptNavigationDuringMove"] = navigationDuringMove.ToString();
        report.Environment["scriptInitializationDuringMove"] = initializationDuringMove.ToString();
        report.Environment["scriptTextCapturedByVm"] = scriptTextCapturedByVm.ToString();
        report.Environment["scriptFloatSettleMs"] = floatSettleMs.ToString();
        report.Environment["scriptDockSettleMs"] = dockSettleMs.ToString();
        report.Environment["scriptFloatMs"] = floatElapsed.ToString();
        report.Environment["scriptDockMs"] = dockElapsed.ToString();

        report.AddTest(
            "scriptview-remount-state",
            passed ? "pass" : "fail",
            $"attached={attached}; documentLoaded={documentLoaded}; floated={floated}; docked={docked}; " +
            $"scriptTextCapturedByVm={scriptTextCapturedByVm}; " +
            $"CoreWebView2Same={coreSame}; EnvironmentSame={environmentSame}; " +
            $"EnvironmentStableWithinCore={environmentStableWithinCore}; " +
            $"navigationDuringMove={navigationDuringMove}; initializationDuringMove={initializationDuringMove}; " +
            $"contentPreserved={contentPreserved}; cursorPreserved={cursorPreserved}; markerPreserved={markerPreserved}; " +
            $"pageRebuilt={pageRebuilt}; floatSettleMs={floatSettleMs}; dockSettleMs={dockSettleMs}; " +
            $"floatStateStableMs={floatElapsed}; dockStateStableMs={dockElapsed}; " +
            $"baseline=[{baseline.Describe()}]; float=[{floatState.Describe()}]; dock=[{dockState.Describe()}]; " +
            $"SourceWhileFloatingIsMain={ReferenceEquals(sourceWhileFloating, mainSource)}; " +
            $"visibleWindows whileFloating={visibleWindowsBeforeFloat} afterDock={CountVisibleWindows()} baseline={visibleWindowsBaseline}; " +
            $"failureReasons={(failureReasons.Count == 0 ? "(none)" : string.Join(" / ", failureReasons))}");

        // ---------- M1：导航失败后必须能被下一次 Loaded 重试 ----------
        // 触发一次确定性的真实导航失败（localhost:1 连接被拒），断言：
        // 失败时不再显示“就绪”，且 Detach/Reattach 会重新建页并恢复文本。
        Console.WriteLine("[phase] script-navigation-failure-retry");
        var navBeforeFailure = navigationCount;
        webView.CoreWebView2.Navigate("http://127.0.0.1:1/");
        var failureObserved = await WaitUntilAsync(
            () => scriptVm.EditorError is not null && !scriptVm.IsEditorReady,
            TimeSpan.FromSeconds(15));
        var readyAfterFailure = scriptVm.IsEditorReady;
        var errorAfterFailure = scriptVm.EditorError ?? "(null)";

        host.Detach(ScriptViewId);
        var floatedForRetry = await WaitUntilAsync(
            () =>
            {
                var source = PresentationSource.FromVisual(scriptView);
                return manager.Layout.FloatingWindows.Count > 0
                       && source is not null
                       && !ReferenceEquals(source, mainSource);
            },
            TimeSpan.FromSeconds(15));
        host.Reattach(ScriptViewId);
        var dockedForRetry = await WaitUntilAsync(
            () =>
            {
                var source = PresentationSource.FromVisual(scriptView);
                return manager.Layout.FloatingWindows.Count == 0
                       && source is not null
                       && ReferenceEquals(source, mainSource)
                       && scriptView.IsLoaded;
            },
            TimeSpan.FromSeconds(15));

        var recovered = await WaitUntilAsync(
            async () => scriptVm.IsEditorReady
                        && scriptVm.EditorError is null
                        && await EvaluateBoolAsync(webView, "document.readyState === 'complete' && !!document.querySelector('textarea')"),
            TimeSpan.FromSeconds(20));
        var retryNavigationCount = navigationCount - navBeforeFailure;
        var recoveredState = EditorState.Parse(await EvaluateStringAsync(webView, ReadScriptStateScript));
        var retryTextRestored = string.Equals(recoveredState.Value, injectedText, StringComparison.Ordinal);
        var retryPassed = failureObserved && !readyAfterFailure && recovered && retryTextRestored;

        report.AddTest(
            "scriptview-navigation-failure-retry",
            retryPassed ? "pass" : "fail",
            $"failureObserved={failureObserved}; readyAfterFailure={readyAfterFailure}; " +
            $"errorAfterFailure={errorAfterFailure}; floatedForRetry={floatedForRetry}; dockedForRetry={dockedForRetry}; " +
            $"recovered={recovered}; retryNavigationCount={retryNavigationCount}; retryTextRestored={retryTextRestored}; " +
            $"recoveredState=[{recoveredState.Describe()}]");

        webView.NavigationCompleted -= OnNavigationCompleted;
        webView.CoreWebView2InitializationCompleted -= OnInitializationCompleted;

        host.Close(ScriptViewId);
        await WaitUntilAsync(
            () => !LayoutContainsContentId(manager.Layout, ScriptViewId)
                  && manager.Layout.FloatingWindows.Count == 0,
            TimeSpan.FromSeconds(8));
        scriptVm.Dispose();
    }

    private const string ReadScriptStateScript = """
        (() => {
            const t = document.querySelector('textarea');
            if (!t) return JSON.stringify({ error: 'textarea-missing' });
            return JSON.stringify({
                value: t.value,
                selStart: t.selectionStart,
                selEnd: t.selectionEnd,
                marker: window.__dockingProbeMarker || null,
                ready: document.readyState
            });
        })()
        """;

    /// <summary>
    /// 浮动/停回会触发视图的 Loaded → OnLoaded → NavigateToString。这里给新页面
    /// 足够时间完成导航，避免在导航中途读到空 textarea 而误判。
    /// 若在超时内没有新导航，直接返回（调用方读当前状态即可）。
    /// </summary>
    private static async Task WaitForScriptDocumentAsync(
        WpfWebView2 webView,
        Func<int> navigationCount,
        int baselineNavigationCount,
        TimeSpan timeout)
    {
        // 浮动/停回会触发视图的 Loaded → OnLoaded → NavigateToString。先等这一阶段
        // 的新导航出现（最多 2 秒）；没有新导航说明页面没有被重建，直接读当前状态。
        var navigationStarted = await WaitUntilAsync(
            () => navigationCount() > baselineNavigationCount,
            TimeSpan.FromSeconds(2));
        if (!navigationStarted) return;

        await WaitUntilAsync(
            () => EvaluateBoolAsync(webView, "document.readyState === 'complete' && !!document.querySelector('textarea')"),
            timeout);
        await PumpAsync(4);
    }

    private sealed record EditorState(
        bool HasTextarea,
        string Value,
        int SelectionStart,
        int SelectionEnd,
        string? Marker,
        string Ready)
    {
        public static EditorState Parse(string json)
        {
            if (string.IsNullOrEmpty(json)) return new(false, "", -1, -1, null, "missing");

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var error))
            {
                return new(false, "", -1, -1, null, error.GetString() ?? "error");
            }

            return new(
                true,
                root.TryGetProperty("value", out var value) ? value.GetString() ?? "" : "",
                root.TryGetProperty("selStart", out var start) ? start.GetInt32() : -1,
                root.TryGetProperty("selEnd", out var end) ? end.GetInt32() : -1,
                root.TryGetProperty("marker", out var marker) && marker.ValueKind == JsonValueKind.String
                    ? marker.GetString()
                    : null,
                root.TryGetProperty("ready", out var ready) ? ready.GetString() ?? "" : "");
        }

        public string Describe()
            => $"value={Escape(Value)}; sel={SelectionStart}-{SelectionEnd}; marker={Marker ?? "null"}; ready={Ready}";

        private static string Escape(string? value)
            => (value ?? "").Replace("\r", "\\r").Replace("\n", "\\n");
    }

    // =====================================================================
    // 2. ScottPlot WpfPlot（TraceViewer 使用的图表控件）
    // =====================================================================

    private static async Task RunScottPlotAsync(
        ProbeReport report,
        DockingManager manager,
        AvalonDockWorkspaceHost host,
        PresentationSource? mainSource,
        int visibleWindowsBaseline)
    {
        TraceViewerViewModel? chartVm = null;
        var progressive = new ProgressiveScatterSource();
        var xValues = new List<double>();
        var yValues = new List<double>();
        for (var i = 0; i < 200; i++)
        {
            var x = i * 0.01;
            var y = Math.Sin(i * 0.05) * 10.0;
            xValues.Add(x);
            yValues.Add(y);
            progressive.AddPoint(x, y);
        }

        progressive.MaxRenderIndex = 200;
        progressive.MarkCompleted();

        TraceChartSeries? series = null;
        try
        {
            chartVm = CreateChartViewModel();
            var source = new AppTraceSource(
                sourceId: "src-probe",
                displayName: "probe.asc",
                path: @"C:\probe\probe.asc",
                color: new ScottPlot.Color(0, 120, 215),
                strokeStyle: new LineStyle(1));
            var signal = new DbcSignal(
                Name: "EngineRPM",
                StartBit: 0,
                Length: 8,
                Order: ByteOrder.LittleEndian,
                ValueType: PeakCan.HIL.Core.Dbc.ValueType.Unsigned,
                Factor: 1.0,
                Offset: 0.0,
                Min: -12.0,
                Max: 12.0,
                Unit: "RPM",
                Receivers: Array.Empty<string>());

            series = new TraceChartSeries(
                SignalKey: "0x100.EngineRPM",
                DisplayName: "EngineRPM",
                Unit: "RPM",
                Color: new ScottPlot.Color(0, 120, 215),
                Plot: null,
                XValues: xValues,
                YValues: yValues,
                MinValue: -10.0,
                MaxValue: 10.0,
                IsFocused: false,
                IsCollapsed: false,
                SourceId: source.SourceId,
                Source: source,
                Signal: signal,
                ProgressiveSource: progressive,
                MessageName: "EngineMessage");

            chartVm.ChartViewModel.AddSeries(series);
        }
        catch (Exception ex)
        {
            report.AddTest(
                "scottplot-remount-state",
                "unverified",
                $"无法构造生产图表路径（TraceViewerViewModel / TraceChartSeries）：{ex.GetType().Name}: {ex.Message}。" +
                "未做控件重挂载断言。");
            chartVm?.Dispose();
            return;
        }

        // 真实 WpfPlot 控件；用生产 PopulatePlot 建立 Scatter + 轴格式化器。
        var plot = new ScottPlot.WPF.WpfPlot
        {
            Height = 240,
            MinWidth = 400,
            DataContext = series,
        };

        try
        {
            chartVm!.PopulatePlot(plot.Plot, series!);
        }
        catch (Exception ex)
        {
            report.AddTest(
                "scottplot-remount-state",
                "unverified",
                $"生产 PopulatePlot 失败：{ex.GetType().Name}: {ex.Message}。未做控件重挂载断言。");
            chartVm.Dispose();
            return;
        }

        // 模拟用户缩放：固定一个小窗口，移动后必须原样保留。
        plot.Plot.Axes.SetLimits(0.05, 1.25, -8, 8);
        plot.Refresh();

        host.Attach(ChartViewId, plot, series!);
        var attached = await WaitUntilAsync(
            () =>
            {
                var source = PresentationSource.FromVisual(plot);
                return plot.IsLoaded
                       && plot.ActualWidth > 0
                       && plot.ActualHeight > 0
                       && ReferenceEquals(source, mainSource);
            },
            TimeSpan.FromSeconds(10));
        await PumpAsync(8);

        var baseline = ChartSnapshot.Capture(plot, series!, progressive);

        // 评审要求：探针通过不能外推为 TraceViewer 可用。单独验证生产 PopulatePlot
        // 在重复 Loaded 下幂等（不叠曲线、不重置用户缩放）。
        var populateIdempotent = VerifyPopulateIdempotency(report, chartVm, series!);
        report.Environment["scottplotPopulateIdempotent"] = populateIdempotent.ToString();

        var visibleWindowsBeforeFloat = CountVisibleWindows();

        // ---------- Detach → Float ----------
        Console.WriteLine("[phase] chart-detach-float");
        var floatWatch = Stopwatch.StartNew();
        host.Detach(ChartViewId);
        var floated = await WaitUntilAsync(
            () =>
            {
                var source = PresentationSource.FromVisual(plot);
                return manager.Layout.FloatingWindows.Count > 0
                       && manager.FloatingWindows.Any(control => control.IsVisible && control.IsLoaded)
                       && source is not null
                       && !ReferenceEquals(source, mainSource)
                       && plot.IsLoaded;
            },
            TimeSpan.FromSeconds(15));
        await PumpAsync(12);
        var floatElapsed = floatWatch.ElapsedMilliseconds;
        var floatSnapshot = ChartSnapshot.Capture(plot, series!, progressive);
        var sourceWhileFloating = PresentationSource.FromVisual(plot);

        // ---------- Reattach → DockAll ----------
        Console.WriteLine("[phase] chart-reattach-dock");
        var dockWatch = Stopwatch.StartNew();
        host.Reattach(ChartViewId);
        var docked = await WaitUntilAsync(
            () =>
            {
                var source = PresentationSource.FromVisual(plot);
                return manager.Layout.FloatingWindows.Count == 0
                       && source is not null
                       && ReferenceEquals(source, mainSource)
                       && plot.IsLoaded
                       && plot.ActualWidth > 0;
            },
            TimeSpan.FromSeconds(12));
        await PumpAsync(12);
        var dockElapsed = dockWatch.ElapsedMilliseconds;
        var dockSnapshot = ChartSnapshot.Capture(plot, series!, progressive);
        var plotsInMain = FindVisualChildren<ScottPlot.WPF.WpfPlot>(manager).Count();

        var failures = new List<string>();
        if (!ReferenceEquals(baseline.PlotRef, floatSnapshot.PlotRef)
            || !ReferenceEquals(baseline.PlotRef, dockSnapshot.PlotRef))
            failures.Add("WpfPlot 控件实例被重建");
        if (!ReferenceEquals(baseline.PlotObjectRef, floatSnapshot.PlotObjectRef)
            || !ReferenceEquals(baseline.PlotObjectRef, dockSnapshot.PlotObjectRef))
            failures.Add("ScottPlot Plot 对象被重建");
        if (baseline.ScatterCount != floatSnapshot.ScatterCount
            || baseline.ScatterCount != dockSnapshot.ScatterCount)
            failures.Add($"Scatter 数量变化（{baseline.ScatterCount}→{floatSnapshot.ScatterCount}→{dockSnapshot.ScatterCount}）");
        if (baseline.PointCount != progressive.Count
            || floatSnapshot.PointCount != baseline.PointCount
            || dockSnapshot.PointCount != baseline.PointCount)
            failures.Add("数据点数量变化");
        if (!baseline.AxisLimitsNear(floatSnapshot.AxisLimits)
            || !baseline.AxisLimitsNear(dockSnapshot.AxisLimits))
            failures.Add("轴缩放范围变化");
        if (!string.Equals(baseline.ImageHash, floatSnapshot.ImageHash, StringComparison.Ordinal)
            || !string.Equals(baseline.ImageHash, dockSnapshot.ImageHash, StringComparison.Ordinal))
            failures.Add("渲染位图变化（数据/缩放未保持）");
        if (!floatSnapshot.ControlPainted || !dockSnapshot.ControlPainted)
            failures.Add("控件渲染白屏（WPF 位图缺少彩色数据像素）");
        if (!floatSnapshot.PlotObjectPresent || !dockSnapshot.PlotObjectPresent)
            failures.Add("Plot 对象丢失");

        var passed = failures.Count == 0 && attached && floated && docked;

        report.Environment["scottplotFloatMs"] = floatElapsed.ToString();
        report.Environment["scottplotDockMs"] = dockElapsed.ToString();

        report.AddTest(
            "scottplot-remount-state",
            passed ? "pass" : "fail",
            $"attached={attached}; floated={floated}; docked={docked}; " +
            $"plotControlSame={ReferenceEquals(baseline.PlotRef, dockSnapshot.PlotRef)}; " +
            $"plotObjectSame={ReferenceEquals(baseline.PlotObjectRef, dockSnapshot.PlotObjectRef)}; " +
            $"scatterCount baseline/float/dock={baseline.ScatterCount}/{floatSnapshot.ScatterCount}/{dockSnapshot.ScatterCount}; " +
            $"pointCount={baseline.PointCount}/{floatSnapshot.PointCount}/{dockSnapshot.PointCount}; " +
            $"axisLimits baseline=[{baseline.AxisLimits.ToString(4)}] float=[{floatSnapshot.AxisLimits.ToString(4)}] dock=[{dockSnapshot.AxisLimits.ToString(4)}]; " +
            $"imageHashEqual={string.Equals(baseline.ImageHash, dockSnapshot.ImageHash, StringComparison.Ordinal)}; " +
            $"controlPainted float/dock={floatSnapshot.ControlPainted}/{dockSnapshot.ControlPainted}; " +
            $"coloredPixels baseline/float/dock={baseline.ColoredPixels}/{floatSnapshot.ColoredPixels}/{dockSnapshot.ColoredPixels}; " +
            $"plotObjectsPresent float/dock={floatSnapshot.PlotObjectPresent}/{dockSnapshot.PlotObjectPresent}; " +
            $"wpfPlotsInMainWindow={plotsInMain}; " +
            $"SourceWhileFloatingIsMain={ReferenceEquals(sourceWhileFloating, mainSource)}; " +
            $"floatMs={floatElapsed}; dockMs={dockElapsed}; " +
            $"populateIdempotent={populateIdempotent}; " +
            $"visibleWindows whileFloating={visibleWindowsBeforeFloat} afterDock={CountVisibleWindows()} baseline={visibleWindowsBaseline}; " +
            $"failureReasons={(failures.Count == 0 ? "(none)" : string.Join(" / ", failures))}");

        host.Close(ChartViewId);
        await WaitUntilAsync(
            () => !LayoutContainsContentId(manager.Layout, ChartViewId)
                  && manager.Layout.FloatingWindows.Count == 0,
            TimeSpan.FromSeconds(8));
        chartVm.Dispose();
    }

    private static TraceViewerViewModel CreateChartViewModel()
    {
        // 与 ChatFlowTests.BuildVm 同形的测试装配：只满足 VM ctor 的最小服务面。
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(Array.Empty<AppTraceSource>());
        var dbcService = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        var library = new TraceSessionLibrary(NullLogger<TraceSessionLibrary>.Instance);
        return new TraceViewerViewModel(
            session,
            registry,
            dbcService,
            NullLogger<TraceViewerViewModel>.Instance,
            library);
    }

    /// <summary>
    /// 验证生产 <see cref="TraceViewerViewModel.PopulatePlot"/> 在重复 Loaded 下幂等：
    /// Scatter 不增加，且不调用 AutoScale 重置用户缩放。
    /// 用一个临时 Plot 验证后丢弃，不能污染被测控件的 Plot。
    /// </summary>
    private static bool VerifyPopulateIdempotency(ProbeReport report, TraceViewerViewModel vm, TraceChartSeries series)
    {
        var scratch = new Plot();
        var firstAdded = vm.PopulatePlot(scratch, series);
        var scatterAfterFirst = scratch.GetPlottables().OfType<Scatter>().Count();

        // 模拟用户缩放；第二次 PopulatePlot 必须保留它。
        scratch.Axes.SetLimits(2.0, 3.0, -1.0, 1.0);
        var limitsBeforeSecond = scratch.Axes.GetLimits();

        var secondAdded = vm.PopulatePlot(scratch, series);
        var scatterAfterSecond = scratch.GetPlottables().OfType<Scatter>().Count();
        var limitsAfterSecond = scratch.Axes.GetLimits();

        static bool Near(double a, double b) => Math.Abs(a - b) < 1e-9;
        var axisPreserved = Near(limitsBeforeSecond.Left, limitsAfterSecond.Left)
                            && Near(limitsBeforeSecond.Right, limitsAfterSecond.Right)
                            && Near(limitsBeforeSecond.Bottom, limitsAfterSecond.Bottom)
                            && Near(limitsBeforeSecond.Top, limitsAfterSecond.Top);
        var passed = firstAdded
                     && !secondAdded
                     && scatterAfterFirst == 1
                     && scatterAfterSecond == 1
                     && axisPreserved;

        report.AddTest(
            "scottplot-populate-idempotent",
            passed ? "pass" : "fail",
            $"firstAdded={firstAdded}; secondAdded={secondAdded}; " +
            $"scatterAfterFirst={scatterAfterFirst}; scatterAfterSecond={scatterAfterSecond}; " +
            $"axisBeforeSecond=[{limitsBeforeSecond.ToString(4)}]; axisAfterSecond=[{limitsAfterSecond.ToString(4)}]; " +
            $"axisPreserved={axisPreserved}");
        return passed;
    }

    private sealed record ChartSnapshot(
        object PlotRef,
        object? PlotObjectRef,
        bool PlotObjectPresent,
        int ScatterCount,
        int PointCount,
        AxisLimits AxisLimits,
        string ImageHash,
        int ColoredPixels,
        bool ControlPainted)
    {
        public static ChartSnapshot Capture(ScottPlot.WPF.WpfPlot plot, TraceChartSeries series, ProgressiveScatterSource progressive)
        {
#pragma warning disable CS8602 // WpfPlot.Plot 在库的参考程序集里带可空标注，但构造后恒非空。
            var scottPlot = plot.Plot;
            var plottables = scottPlot.GetPlottables();
            var scatterCount = plottables.OfType<Scatter>().Count();
            var plotObjectPresent = scottPlot is not null;
            var limits = scottPlot.Axes.GetLimits();
#pragma warning restore CS8602

            var (hash, colored, painted) = RenderProbe(plot);
            return new(
                PlotRef: plot,
                PlotObjectRef: scottPlot,
                PlotObjectPresent: plotObjectPresent,
                ScatterCount: scatterCount,
                PointCount: progressive.Count,
                AxisLimits: limits,
                ImageHash: hash,
                ColoredPixels: colored,
                ControlPainted: painted);
        }

        public bool AxisLimitsNear(AxisLimits other)
            => Math.Abs(AxisLimits.Left - other.Left) < 1e-9
               && Math.Abs(AxisLimits.Right - other.Right) < 1e-9
               && Math.Abs(AxisLimits.Bottom - other.Bottom) < 1e-9
               && Math.Abs(AxisLimits.Top - other.Top) < 1e-9;

        private static (string Hash, int ColoredPixels, bool Painted) RenderProbe(ScottPlot.WPF.WpfPlot plot)
        {
            // 1) Plot 自身的渲染结果：固定尺寸，保证跨阶段可比；数据或缩放变化会改变哈希。
            var image = plot.Plot!.GetImage(640, 240);
            var bytes = image.GetImageBytes(ScottPlot.ImageFormat.Png, 100);
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            var colored = CountSaturatedPixels(image.GetArrayRGB());

            // 2) WPF 控件自身的绘制结果：捕获 SKElement 的实际呈现，用于“白屏”判定。
            var painted = CountColoredPixelsInVisual(plot) > 0;
            return (hash, colored, painted);
        }

        private static int CountSaturatedPixels(byte[,,] rgb)
        {
            var colored = 0;
            var height = rgb.GetLength(0);
            var width = rgb.GetLength(1);
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var r = rgb[y, x, 0];
                    var g = rgb[y, x, 1];
                    var b = rgb[y, x, 2];
                    var max = Math.Max(r, Math.Max(g, b));
                    var min = Math.Min(r, Math.Min(g, b));
                    if (max - min > 40) colored++;
                }
            }

            return colored;
        }

        private static int CountColoredPixelsInVisual(FrameworkElement element)
        {
            var width = (int)Math.Ceiling(element.ActualWidth);
            var height = (int)Math.Ceiling(element.ActualHeight);
            if (width <= 0 || height <= 0) return 0;

            try
            {
                var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(element);
                var stride = width * 4;
                var pixels = new byte[height * stride];
                bitmap.CopyPixels(pixels, stride, 0);

                var colored = 0;
                for (var i = 0; i < pixels.Length; i += 4)
                {
                    var b = pixels[i];
                    var g = pixels[i + 1];
                    var r = pixels[i + 2];
                    var max = Math.Max(r, Math.Max(g, b));
                    var min = Math.Min(r, Math.Min(g, b));
                    if (max - min > 40) colored++;
                }

                return colored;
            }
            catch
            {
                return 0;
            }
        }
    }

    // =====================================================================
    // 通用辅助
    // =====================================================================

    private static async Task<bool> EvaluateBoolAsync(WpfWebView2 webView, string script)
    {
        try
        {
            var raw = await webView.ExecuteScriptAsync(script);
            return string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static async Task<string> EvaluateStringAsync(WpfWebView2 webView, string script)
    {
        var raw = await webView.ExecuteScriptAsync(script);
        // 脚本返回 string 时 ExecuteScriptAsync 会把结果再 JSON 序列化一次。
        return JsonSerializer.Deserialize<string>(raw) ?? "";
    }

    private static int CountVisibleWindows()
        => Application.Current?.Windows.Cast<Window>().Count(window => window.IsVisible) ?? 0;

    private static bool LayoutContainsContentId(ILayoutContainer? container, string contentId)
    {
        if (container is null) return false;

        foreach (var child in container.Children)
        {
            if (child is AvalonDock.Layout.LayoutContent content
                && string.Equals(content.ContentId, contentId, StringComparison.Ordinal))
                return true;
            if (child is ILayoutContainer nested && LayoutContainsContentId(nested, contentId))
                return true;
        }

        return false;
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
            if (condition()) return true;
            await Task.Delay(25);
        }

        return condition();
    }

    private static async Task<bool> WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (await condition()) return true;
            await Task.Delay(50);
        }

        return await condition();
    }
}
