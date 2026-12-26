using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AvalonDock;
using AvalonDock.Controls;
using AvalonDock.Layout;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// Task 14：真实 <see cref="AppShell"/> 的 offscreen 生命周期测试。
/// 所有用例不把窗口弹到桌面：主窗移到屏幕外，浮动窗创建时设为不抢焦点；
/// 被测浮动窗的 DIP 几何只由停靠库/布局写入，测试不额外改写。
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class WorkspaceFileOffscreenTests
{
    private static readonly string[] SkeletonViewIds = ["trace", "traceviewer", "dbc"];
    private static readonly string[] RefloatViewIds = ["trace", "dbc", "replay", "script"];

    // ---------- STA / dispatcher helpers ----------

    /// <summary>在 STA 线程上跑测试体，并提供带生产令牌资源的替身 Application。</summary>
    internal static void RunSta(Action body)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            RunWithDispatcherContext(body);
            return;
        }

        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try { RunWithDispatcherContext(body); }
            catch (Exception ex) { caught = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        LeakedApplicationReset.CleanupLeakedApplication();
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(90)))
        {
            throw new TimeoutException("STA thread did not complete within 90 s — likely a WPF dispatcher deadlock");
        }
        LeakedApplicationReset.CleanupLeakedApplication();
        if (caught is not null) ExceptionDispatchInfo.Capture(caught).Throw();
    }

    /// <summary>
    /// 当前 STA 线程创建的测试壳。测试体无论断言失败还是异常退出，都必须由
    /// <see cref="RunWithDispatcherContext"/> 的 finally 关闭；把已显示的 STA 窗口
    /// 留在 dispatcher 上会让 testhost 以 CLR 线程状态断言崩溃，掩盖真正的失败。
    /// </summary>
    [ThreadStatic]
    private static List<AppShell>? _shellsForCleanup;

    /// <summary>
    /// 安装 DispatcherSynchronizationContext 再跑测试体：协调器的
    /// <c>ConfigureAwait(true)</c> 必须回到 STA 线程，否则续体会在线程池上
    /// 触碰 WPF 对象（跨线程访问异常）。
    /// <para>
    /// 测试体结束后统一关闭本线程创建且仍可见的测试壳（Discard，绝不弹真实对话框），
    /// 清理异常在测试体成功时上抛、在测试体已失败时只记诊断，避免掩盖原始断言。
    /// </para>
    /// </summary>
    private static void RunWithDispatcherContext(Action body)
    {
        LeakedApplicationReset.RunWithTokenResources(() =>
        {
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(
                new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            var shells = new List<AppShell>();
            _shellsForCleanup = shells;
            Exception? bodyFailure = null;
            try
            {
                body();
            }
            catch (Exception ex)
            {
                bodyFailure = ex;
                throw;
            }
            finally
            {
                _shellsForCleanup = null;
                var cleanupFailure = CloseCleanupShells(shells);
                try
                {
                    if (bodyFailure is null && cleanupFailure is not null)
                        ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(previous);
                }
            }
        });
    }

    /// <summary>
    /// 关闭清理列表里仍可见的壳。单个壳关闭失败不阻断其它壳的清理；返回第一个
    /// 清理异常供测试体成功时上抛（测试体已失败时由调用方只记诊断）。
    /// </summary>
    private static Exception? CloseCleanupShells(List<AppShell> shells)
    {
        Exception? cleanupFailure = null;
        foreach (var shell in shells)
        {
            try
            {
                // 失败用例可能把协调器留在非 Idle（例如“非 Idle 拒绝关闭”），
                // 正常关闭会被拒绝；清理路径先把测试状态复位再走 scripted Discard。
                shell.WorkspaceCoordinator?.SetStateForTest(WorkspaceOperation.Idle);
                if (shell.IsVisible)
                    CloseWithPromptForTest(shell, WorkspaceCloseChoice.Discard);
            }
            catch (Exception ex)
            {
                Trace.TraceError($"offscreen test shell cleanup failed: {ex}");
                cleanupFailure ??= ex;
                try
                {
                    // 最后手段：至少把窗口从 dispatcher 可见集合里移除，
                    // 避免清理失败再次触发 testhost 的线程状态断言。
                    shell.Hide();
                }
                catch (Exception hideEx)
                {
                    Trace.TraceError($"offscreen test shell hide fallback failed: {hideEx}");
                }
            }
        }

        return cleanupFailure;
    }

    /// <summary>真实 <see cref="App"/> 实例的 STA 宿主（用例 10 走真实 OnExit）。</summary>
    private static void RunStaWithRealApp(Action<App> body)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            LeakedApplicationReset.CleanupLeakedApplication();
            var app = new App();
            var shells = new List<AppShell>();
            _shellsForCleanup = shells;
            try
            {
                // 加载生产 App.xaml 资源（令牌字典/转换器），与真实启动一致。
                app.InitializeComponent();
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                body(app);
            }
            catch (Exception ex) { caught = ex; }
            finally
            {
                _shellsForCleanup = null;
                var cleanupFailure = CloseCleanupShells(shells);
                if (caught is null && cleanupFailure is not null) caught = cleanupFailure;
                LeakedApplicationReset.CleanupLeakedApplication();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        LeakedApplicationReset.CleanupLeakedApplication();
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(90)))
        {
            throw new TimeoutException("STA thread did not complete within 90 s — likely a WPF dispatcher deadlock");
        }
        LeakedApplicationReset.CleanupLeakedApplication();
        if (caught is not null) ExceptionDispatchInfo.Capture(caught).Throw();
    }

    internal static void PumpForTest()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    /// <summary>在 STA 线程上泵消息直到 <paramref name="task"/> 完成。</summary>
    private static void PumpUntil(Task task)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        task.ContinueWith(
            _ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)),
            TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    /// <summary>显示壳但不打扰桌面；浮动窗创建时设为不抢焦点。</summary>
    /// <param name="shell">测试壳。</param>
    /// <param name="pump">
    /// true = 处理一轮 dispatcher 消息（触发 host Loaded 与浮动窗显示）。
    /// false = 保留 SourceInitialized 之后的同步状态，供断言“显示前写入的几何”。
    /// </param>
    internal static void ShowShellForTest(AppShell shell, bool pump = true)
    {
        // 安全网：带工作区运行时的测试壳绝不允许落到真实 WpfWorkspaceClosePrompt /
        // WpfWorkspaceImportPrompt（那会在用户桌面上弹「保存 / 放弃 / 取消」或导入询问）。
        // 需要三向选择/导入询问的用例必须显式注入 scripted prompt。
        if (shell.WorkspaceRuntime is not null)
        {
            if (shell.WorkspaceClosePromptForTest is null)
            {
                throw new InvalidOperationException(
                    "workspace test shell must install a scripted close prompt before Show");
            }

            if (shell.WorkspaceImportPromptForTest is null)
            {
                throw new InvalidOperationException(
                    "workspace test shell must install a scripted import prompt before Show");
            }
        }

        shell.ShowActivated = false;
        shell.ShowInTaskbar = false;
        shell.WindowStartupLocation = WindowStartupLocation.Manual;
        shell.Left = -32000;
        shell.Top = -32000;
        shell.MainDock.LayoutFloatingWindowControlCreated -= HideTestFloatingWindow;
        shell.MainDock.LayoutFloatingWindowControlCreated += HideTestFloatingWindow;
        Application.Current!.MainWindow = shell;
        shell.Show();
        if (pump)
            PumpForTest();
    }

    private static void HideTestFloatingWindow(
        object? sender, LayoutFloatingWindowControlCreatedEventArgs e)
    {
        e.LayoutFloatingWindowControl.ShowActivated = false;
        e.LayoutFloatingWindowControl.ShowInTaskbar = false;
        e.LayoutFloatingWindowControl.WindowStartupLocation = WindowStartupLocation.Manual;
    }

    // ---------- shell / document helpers ----------

    internal static WorkspacePaths NewPaths()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        return new WorkspacePaths(
            Path.Combine(dir, "default.pcworkspace.json"),
            Path.Combine(dir, "recent.json"),
            Path.Combine(dir, "import.json"),
            Path.Combine(dir, "layout.json"),
            Path.Combine(dir, "window-state.json"));
    }

    /// <summary>
    /// 构造带工作区运行时的壳。返回后调用方负责 <see cref="ShowShellForTest"/>、
    /// 生命周期结束前 <see cref="CloseShellForTest"/>。
    /// </summary>
    internal static AppShell NewShell(
        out WorkspacePaths paths,
        string? startupPath = null,
        AppShellViewModel? vm = null,
        ILogger<WorkspaceCoordinator>? coordinatorLogger = null,
        PeakCan.Host.App.Workspace.Recovery.IWorkspaceRecoveryHost? recoveryHost = null,
        PeakCan.Host.App.Workspace.Layout.IWorkspaceResourceChoicePrompt? choicePrompt = null,
        PeakCan.Host.App.Workspace.Recovery.IWorkspaceContentHasher? contentHasher = null,
        ITraceSessionRegistry? traceSessionRegistry = null)
    {
        paths = NewPaths();
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var recent = new WorkspaceRecentStore(paths.Recent);
        var prompt = Substitute.For<IMessageBoxPrompt>();
        prompt.Confirm(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>()).Returns(true);
        var shellVm = vm ?? AppShellViewModelTests.NewVm(
            // 生产目录只有注入 LogAnalysis 才能构造 uds.logAnalysis 视图；
            // 默认骨架保存后重开会物化全部可见条目，测试 VM 必须同生产形状。
            udsVm: AppShellViewModelTests.NewUdsVmWithLogAnalysisForTests());
        var domains = AppShellViewModelTests.DomainsOf(shellVm);
        var shell = new AppShell
        {
            DataContext = shellVm,
            DomainServices = domains,
            TestViewRegistry = TestViewCatalog.Build(shellVm, domains: domains),
            WorkspaceRuntime = new WorkspaceRuntimeServices(
                store, paths, recent, new WorkspaceViewStateCodecRegistry(),
                coordinatorLogger ?? NullLogger<WorkspaceCoordinator>.Instance,
                recoveryHost, choicePrompt, contentHasher),
            WorkspaceStartupPath = startupPath,
            Prompt = prompt,
            TraceSessionRegistry = traceSessionRegistry,
            // 默认绝不弹真实三向/导入对话框：任何遗漏注入的 Close()/启动导入都按非交互走。
            WorkspaceClosePromptForTest =
                new ScriptedClosePrompt(WorkspaceCloseChoice.Discard),
            WorkspaceImportPromptForTest =
                new ScriptedImportPrompt(WorkspaceImportPromptChoice.Skip),
        };
        // 测试夹具统一兜底关闭：断言失败时也不把已显示的 STA 壳泄漏给 testhost。
        _shellsForCleanup?.Add(shell);
        return shell;
    }

    /// <summary>用指定三向选择关闭测试壳（绝不使用真实 WPF MessageBox）。</summary>
    internal static void CloseWithPromptForTest(
        AppShell shell, WorkspaceCloseChoice choice = WorkspaceCloseChoice.Discard)
        => CloseWithPromptForTest(shell, new ScriptedClosePrompt(choice));

    private static void CloseWithPromptForTest(AppShell shell, IWorkspaceClosePrompt prompt)
    {
        // 协调器构造时已经捕获 prompt；必须走壳的接缝同时替换协调器里的实例。
        shell.SetWorkspaceClosePromptForTest(prompt);
        shell.Close();
        PumpForTest();
    }

    /// <summary>关闭测试壳：未保存的布局选择 Discard，绝不弹出真实三向对话框。</summary>
    internal static void CloseShellForTest(AppShell shell)
        => CloseWithPromptForTest(shell, WorkspaceCloseChoice.Discard);

    /// <summary>
    /// 在 <c>finally</c> 中兜底关闭测试壳。断言失败时若把已显示的 STA 窗口留在
    /// dispatcher 上，testhost 会在运行结束时以 CLR 线程状态断言崩溃，吞掉真正的
    /// 失败信息；已关闭（不可见）的壳直接跳过，避免重复关闭。
    /// </summary>
    internal static void EnsureShellClosedForTest(AppShell shell)
    {
        if (shell.IsVisible)
            CloseShellForTest(shell);
    }

    private static WorkspaceDocument Doc(
        string name, WorkspaceDockTree tree, params WorkspaceViewEntry[] views)
        => new(
            1, name, null, views, tree, null,
            new JsonArray(), new JsonArray(), null, null,
            new JsonArray(), new JsonObject(), null, null);

    private static WorkspaceViewEntry Visible(string typeId, JsonNode? state = null)
        => new(typeId, typeId, WorkspaceLifecycle.Visible, state ?? new JsonObject(), null);

    private static WorkspaceDockTree Tree(JsonObject? root, params WorkspaceFloatingWindow[] floating)
        => new(root, null, floating, null);

    private static WorkspaceDockTree LeafTree(string id)
        => Tree(DockNodeJson.Write(new DockLeaf(id)));

    private static void SaveDocument(string path, WorkspaceDocument document)
    {
        var saved = new WorkspaceStore(new WorkspaceFileStore()).Save(document, path);
        saved.Ok.Should().BeTrue(saved.Message);
    }

    private static IReadOnlyList<string> FloatingIds(LayoutFloatingWindowControl control)
        => control.Model!.Descendents()
            .OfType<LayoutAnchorable>()
            .Select(a => a.ContentId!)
            .ToList();

    /// <summary>
    /// 停靠宿主挂在一个**未显示**的 Window 上：生产路径会把浮动窗的 Show 推迟到
    /// 宿主 Loaded（ADR §5.8），控件 DIP 几何因此不会被显示器 DPI 取整改写。
    /// 直接 new DockingManager() 会让宿主立即 Show 浮动窗，高 DPI 下 137.5 会被
    /// 量化成 137.333，无法做精确几何断言。
    /// </summary>
    private static (Window HostWindow, AvalonDockWorkspaceHost Host) NewUnshownDockHost(
        IWorkspaceScreenGeometry? screenGeometry = null)
    {
        var manager = new DockingManager();
        var window = new Window
        {
            Content = manager,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000,
            Top = -32000,
        };
        return (window, new AvalonDockWorkspaceHost(manager, screenGeometry));
    }

    private static LayoutFloatingWindowControl FloatingControlContaining(
        DockingManager manager, string id)
        => manager.FloatingWindows.Single(w => FloatingIds(w).Contains(id));

    // ---------- 1. 保存/重开完整往返 ----------

    [Fact]
    public void Save_Then_Open_RoundTrips_Name_Instances_Split_Tab_And_Floating()
    {
        RunSta(() =>
        {
            var dir = Directory.CreateTempSubdirectory().FullName;
            var path = Path.Combine(dir, "roundtrip.pcworkspace.json");

            var first = NewShell(out _);
            ShowShellForTest(first);
            var coordinator = first.WorkspaceCoordinator!;

            // 浮动一个已挂载视图：先物化（控制器建视图），再走宿主真实 Detach。
            first.ViewController!.Activate("dbc");
            var host = (AvalonDockWorkspaceHost)first.DockHost!;
            host.Detach("dbc");
            PumpForTest();

            var saved = coordinator.SaveAsCore(path);
            saved.Ok.Should().BeTrue(saved.Message);

            var disk = new WorkspaceStore(new WorkspaceFileStore()).Load(path);
            disk.Document.Should().NotBeNull($"load failed: {disk.Error} {disk.Message}");

            CloseShellForTest(first);

            var secondLogger = new RecordingLogger<WorkspaceCoordinator>();
            var second = NewShell(out _, startupPath: path, coordinatorLogger: secondLogger);
            ShowShellForTest(second);
            var restored = second.WorkspaceCoordinator!;
            restored.Session.CurrentPath.Should().Be(path,
                "startup warnings: " + string.Join(
                    "|", secondLogger.Entries.Select(e => e.Message)));

            var reopened = restored.CurrentDocument;
            reopened.Should().NotBeNull();
            reopened!.Name.Should().Be(disk.Document!.Name);
            reopened.Views.Select(v => v.InstanceId)
                .Should().BeEquivalentTo(disk.Document.Views.Select(v => v.InstanceId));

            // 从磁盘重新解析的布局必须与重开后的真实布局逐项一致：
            // 根 split ratio、tab 顺序/activeIndex、浮动组归属与几何。
            var live = ((AvalonDockWorkspaceHost)second.DockHost!).CaptureLayout();
            JsonNode.DeepEquals(
                    JsonNode.Parse(live.Root!.ToJsonString()),
                    JsonNode.Parse(disk.Document.DockTree.Root!.ToJsonString()))
                .Should().BeTrue("恢复后的根停靠树必须与磁盘一致（含比例与 tab 顺序）");

            live.FloatingWindows.Should().HaveCount(disk.Document.DockTree.FloatingWindows.Count);
            for (var i = 0; i < live.FloatingWindows.Count; i++)
            {
                var expected = disk.Document.DockTree.FloatingWindows[i];
                var actual = live.FloatingWindows[i];
                actual.Left.Should().Be(expected.Left);
                actual.Top.Should().Be(expected.Top);
                actual.Width.Should().Be(expected.Width);
                actual.Height.Should().Be(expected.Height);
                JsonNode.DeepEquals(
                        JsonNode.Parse(actual.Layout.ToJsonString()),
                        JsonNode.Parse(expected.Layout.ToJsonString()))
                    .Should().BeTrue("浮动组归属与 tab 顺序必须一致");
            }

            CloseShellForTest(second);
        });
    }

    // ---------- 2. 精确非对称 DIP 几何 ----------

    [Fact]
    public void Capture_Restore_Exact_Asymmetric_Geometry()
    {
        RunSta(() =>
        {
            var layout = new WorkspaceDockTree(
                DockNodeJson.Write(new DockLeaf("trace")),
                "trace",
                [
                    new WorkspaceFloatingWindow(137.5, 83.25, 913.5, 557.25,
                        DockNodeJson.Write(new DockLeaf("traceviewer")), null),
                ],
                null);

            var (firstWindow, first) = NewUnshownDockHost();
            _ = firstWindow;
            first.ApplyLayout(layout);
            var control = first.Manager.FloatingWindows.Single();
            control.Left = 137.5;
            control.Top = 83.25;
            control.Width = 913.5;
            control.Height = 557.25;

            var captured = first.CaptureLayout();
            var (secondWindow, second) = NewUnshownDockHost();
            _ = secondWindow;
            second.ApplyLayout(captured);

            var restored = second.Manager.FloatingWindows.Single();
            restored.Left.Should().Be(137.5);
            restored.Top.Should().Be(83.25);
            restored.Width.Should().Be(913.5);
            restored.Height.Should().Be(557.25);
        });
    }

    // ---------- 3. 两个浮动窗口 + 多视图 tab 组 ----------

    [Fact]
    public void TwoFloatingWindows_MultiViewTabGroup_Preserved()
    {
        RunSta(() =>
        {
            var layout = new WorkspaceDockTree(
                DockNodeJson.Write(new DockLeaf("trace")),
                "trace",
                [
                    new WorkspaceFloatingWindow(100, 120, 900, 600,
                        DockNodeJson.Write(new DockTabs(["dbc", "replay"], 1)), null),
                    new WorkspaceFloatingWindow(1100, 150, 800, 500,
                        DockNodeJson.Write(new DockLeaf("script")), null),
                ],
                null);

            var (firstWindow, first) = NewUnshownDockHost();
            _ = firstWindow;
            first.ApplyLayout(layout);
            var captured = first.CaptureLayout();

            var (secondWindow, second) = NewUnshownDockHost();
            _ = secondWindow;
            second.ApplyLayout(captured);

            second.Manager.FloatingWindows.Should().HaveCount(2);

            var tabsWindow = FloatingControlContaining(second.Manager, "replay");
            FloatingIds(tabsWindow).Should().Equal("dbc", "replay");
            var pane = tabsWindow.Model!.Descendents().OfType<LayoutAnchorablePane>().Single();
            pane.SelectedContentIndex.Should().Be(1);
            tabsWindow.Left.Should().Be(100);
            tabsWindow.Top.Should().Be(120);
            tabsWindow.Width.Should().Be(900);
            tabsWindow.Height.Should().Be(600);

            var singleWindow = FloatingControlContaining(second.Manager, "script");
            FloatingIds(singleWindow).Should().Equal("script");
            singleWindow.Left.Should().Be(1100);
            singleWindow.Top.Should().Be(150);
            singleWindow.Width.Should().Be(800);
            singleWindow.Height.Should().Be(500);
        });
    }

    // ---------- 4. 已保存的浮动骨架不再触发 Detach ----------

    [Fact]
    public void SavedFloatingSkeleton_DetachCount_Zero()
    {
        RunSta(() =>
        {
            var (dockWindow, host) = NewUnshownDockHost();
            _ = dockWindow;
            var layout = new WorkspaceDockTree(
                DockNodeJson.Write(new DockLeaf("trace")),
                "trace",
                [
                    new WorkspaceFloatingWindow(100, 100, 900, 600,
                        DockNodeJson.Write(new DockTabs(["traceviewer", "dbc"], 0)), null),
                ],
                null);
            host.ApplyLayout(layout);
            // ApplyLayout 内部用 CreateFloatingWindow 建骨架，不计入 Detach 探针；
            // 这里记录基线，证明 Materialize 不会再走 Detach/重建。
            var created = host.FloatingWindowCreateCount;
            created.Should().Be(0, "ApplyLayout 不属于 Detach 探针的计数范围");

            var registry = new WorkspaceViewRegistry();
            foreach (var id in SkeletonViewIds)
            {
                registry.Register(new ViewDescriptor(
                    id, id, WorkspaceDockLayoutBuilder.MainCategory,
                    ViewCapability.ReadOnly, ViewInstancePolicy.Single,
                    DefaultPlacement.Docked,
                    _ => new ViewInstance(new System.Windows.Controls.Border(), new object())));
            }

            var controller = new WorkspaceViewController(
                registry, host, _ => ViewClosePolicy.Remove(), _ => { });

            controller.Materialize("traceviewer");
            controller.Materialize("dbc");

            host.IsAttached("traceviewer").Should().BeTrue(
                "骨架已浮动的视图必须在 Materialize 时就地挂载");
            host.IsAttached("dbc").Should().BeTrue();
            host.FloatingWindowCreateCount.Should().Be(created,
                "已保存的浮动骨架在物化视图时不得再次 Detach/重建窗口");
            host.RefloatCount.Should().Be(0);
        });
    }

    // ---------- 5. 浮动恢复失败回退默认 placement ----------

    [Fact]
    public void Floating_Restore_Failure_Falls_Back_To_Default_Placement_And_Warns()
    {
        RunSta(() =>
        {
            var dir = Directory.CreateTempSubdirectory().FullName;
            var docPath = Path.Combine(dir, "bad-floating.pcworkspace.json");
            var layout = new WorkspaceDockTree(
                DockNodeJson.Write(new DockLeaf("trace")),
                "trace",
                [
                    new WorkspaceFloatingWindow(100, 100, -1, 600,
                        DockNodeJson.Write(new DockLeaf("script")), null),
                ],
                null);
            SaveDocument(docPath, Doc("bad-floating", layout,
                Visible("trace"), Visible("script")));
            var originalBytes = File.ReadAllBytes(docPath);

            var logger = new RecordingLogger<WorkspaceCoordinator>();
            var shell = NewShell(out _, startupPath: docPath, coordinatorLogger: logger);
            ShowShellForTest(shell);
            var coordinator = shell.WorkspaceCoordinator!;

            coordinator.Session.CurrentPath.Should().BeNull(
                "浮动窗口恢复失败必须进入未命名（部分恢复）状态");
            coordinator.Session.IsDirty.Should().BeTrue();
            File.ReadAllBytes(docPath).Should().Equal(originalBytes,
                "恢复失败不得改写原工作区文件");
            logger.Entries.Should().Contain(
                e => e.Message.Contains("FloatingWindowRestoreFailed", StringComparison.Ordinal),
                "失败必须降级为可诊断 warning，不得静默丢失浮动窗口");

            // 失败窗口的视图按目录默认 placement 回退：script 默认浮动 → 弹出并浮动。
            var host = (AvalonDockWorkspaceHost)shell.DockHost!;
            host.Manager.FloatingWindows
                .Should().ContainSingle(w => FloatingIds(w).Contains("script"));

            // 回退后的 live 布局可以成功保存并重新加载。
            var savedPath = Path.Combine(dir, "fallback-saved.pcworkspace.json");
            var saved = coordinator.SaveAsCore(savedPath);
            saved.Ok.Should().BeTrue(saved.Message);
            new WorkspaceStore(new WorkspaceFileStore()).Load(savedPath)
                .Document.Should().NotBeNull();

            CloseShellForTest(shell);
        });
    }

    // ---------- 6. 单视图关闭重浮未受影响的浮动窗口 ----------

    [Fact]
    public void Single_View_Close_Refloats_Unaffected_Floating_Windows()
    {
        RunSta(() =>
        {
            var (dockWindow, host) = NewUnshownDockHost();
            _ = dockWindow;
            var layout = new WorkspaceDockTree(
                DockNodeJson.Write(new DockLeaf("trace")),
                "trace",
                [
                    new WorkspaceFloatingWindow(100, 120, 900, 600,
                        DockNodeJson.Write(new DockTabs(["dbc", "replay"], 1)), null),
                    new WorkspaceFloatingWindow(1100, 150, 800, 500,
                        DockNodeJson.Write(new DockLeaf("script")), null),
                ],
                null);
            host.ApplyLayout(layout);

            var registry = new WorkspaceViewRegistry();
            foreach (var id in RefloatViewIds)
            {
                registry.Register(new ViewDescriptor(
                    id, id, WorkspaceDockLayoutBuilder.MainCategory,
                    ViewCapability.ReadOnly, ViewInstancePolicy.Single,
                    DefaultPlacement.Docked,
                    _ => new ViewInstance(new System.Windows.Controls.Border(), new object())));
            }

            var domainStops = 0;
            var controller = new WorkspaceViewController(
                registry, host, _ => ViewClosePolicy.Remove(), _ => domainStops++);
            controller.Materialize("dbc");
            controller.Materialize("replay");
            controller.Materialize("script");

            // 真实库的 DockAll 需要浮动窗已显示才回收旧窗口；先以不抢焦点方式
            // 显示，再捕获“关闭前”的实际 DIP 几何作为保留断言基准。
            foreach (var window in host.Manager.FloatingWindows.ToList())
            {
                window.ShowActivated = false;
                window.ShowInTaskbar = false;
                window.Show();
            }
            PumpForTest();

            var tabsBefore = FloatingControlContaining(host.Manager, "replay");
            var scriptBefore = FloatingControlContaining(host.Manager, "script");
            var tabsGeometry = (tabsBefore.Left, tabsBefore.Top, tabsBefore.Width, tabsBefore.Height);
            var scriptGeometry = (scriptBefore.Left, scriptBefore.Top, scriptBefore.Width, scriptBefore.Height);

            controller.TryClose("dbc", (_, _) => true, ViewClosePolicy.Remove())
                .Should().BeTrue();

            host.RefloatCount.Should().BeGreaterThanOrEqualTo(1,
                "关闭单个浮动视图后必须重新浮起未受影响的窗口组");
            domainStops.Should().Be(0, "Remove 策略不带 DomainStop");

            host.Manager.FloatingWindows.Should().HaveCount(2);
            var replayWindow = FloatingControlContaining(host.Manager, "replay");
            FloatingIds(replayWindow).Should().Equal("replay");
            replayWindow.Left.Should().BeApproximately(tabsGeometry.Left, 0.01, "组几何必须保留");
            replayWindow.Top.Should().BeApproximately(tabsGeometry.Top, 0.01);
            replayWindow.Width.Should().BeApproximately(tabsGeometry.Width, 0.01);
            replayWindow.Height.Should().BeApproximately(tabsGeometry.Height, 0.01);

            var scriptWindow = FloatingControlContaining(host.Manager, "script");
            FloatingIds(scriptWindow).Should().Equal("script");
            scriptWindow.Left.Should().BeApproximately(scriptGeometry.Left, 0.01);
            scriptWindow.Top.Should().BeApproximately(scriptGeometry.Top, 0.01);
            scriptWindow.Width.Should().BeApproximately(scriptGeometry.Width, 0.01);
            scriptWindow.Height.Should().BeApproximately(scriptGeometry.Height, 0.01);
        });
    }

    // ---------- 7. 批量 teardown 不重浮/不重建浮动窗口 ----------

    [Fact]
    public void Bulk_Teardown_Does_Not_Refloat_Or_Recreate_Floating_Windows()
    {
        RunSta(() =>
        {
            var targetPath = Path.Combine(
                Directory.CreateTempSubdirectory().FullName, "target.pcworkspace.json");
            SaveDocument(targetPath, Doc("target", LeafTree("trace"), Visible("trace")));

            var shell = NewShell(out _);
            ShowShellForTest(shell);
            var host = (AvalonDockWorkspaceHost)shell.DockHost!;
            var controller = shell.ViewController!;

            controller.Activate("dbc");
            host.Detach("dbc");
            PumpForTest();
            controller.Activate("replay");
            host.Detach("replay");
            PumpForTest();

            var createdBefore = host.FloatingWindowCreateCount;
            createdBefore.Should().Be(2);

            var result = shell.WorkspaceCoordinator!.OpenAsync(targetPath, shell);
            PumpUntil(result);
            result.Result.Ok.Should().BeTrue(
                $"{result.Result.Message}; warnings={string.Join("|", result.Result.Warnings)}; " +
                $"attachments={string.Join(",", host.AttachmentIdsForTest)}");

            host.RefloatCount.Should().Be(0,
                "批量 teardown 期间不得为每个关闭的视图重建浮动窗口");
            host.FloatingWindowCreateCount.Should().Be(createdBefore,
                "切换工作区的拆除/恢复不得新建浮动窗口");

            CloseShellForTest(shell);
        });
    }

    // ---------- 8. 恢复激活文档里的活动视图实例 ----------

    [Fact]
    public void Restore_Activates_ActiveViewInstance()
    {
        RunSta(() =>
        {
            var docPath = Path.Combine(
                Directory.CreateTempSubdirectory().FullName, "active-floating.pcworkspace.json");
            var layout = new WorkspaceDockTree(
                DockNodeJson.Write(new DockLeaf("trace")),
                "script",
                [
                    new WorkspaceFloatingWindow(100, 100, 900, 600,
                        DockNodeJson.Write(new DockLeaf("script")), null),
                ],
                null);
            SaveDocument(docPath, Doc("active-floating", layout,
                Visible("trace"), Visible("script")));

            var shell = NewShell(out _, startupPath: docPath);
            ShowShellForTest(shell);
            PumpForTest();

            shell.DockHost!.ActiveViewInstanceId.Should().Be("script",
                "文档 activeViewInstanceId 指向浮动视图时必须在恢复后成为真实活动实例");
            FloatingControlContaining(((AvalonDockWorkspaceHost)shell.DockHost).Manager, "script")
                .Model!.Descendents().OfType<LayoutAnchorable>()
                .Single(a => a.ContentId == "script").IsActive.Should().BeTrue();

            CloseShellForTest(shell);
        });
    }

    // ---------- 9. 真实停靠模型变化 → dirty ----------

    [Fact]
    public void Drag_RealDockModel_MarksDirty()
    {
        RunSta(() =>
        {
            var shell = NewShell(out _);
            ShowShellForTest(shell);
            var coordinator = shell.WorkspaceCoordinator!;
            var baseline = coordinator.Session.Revision;

            var panes = shell.MainDock.Layout!.Descendents()
                .OfType<LayoutAnchorablePane>()
                .Where(p => p.ChildrenCount > 0)
                .ToList();
            panes.Should().HaveCountGreaterThanOrEqualTo(2);

            var moving = panes[0].Children[0];
            panes[0].RemoveChild(moving);
            panes[1].Children.Add(moving);
            PumpForTest();

            coordinator.Session.Revision.Should().BeGreaterThan(baseline,
                "真实移动 anchorable 必须经 LayoutChanged 置 dirty");

            var stable = coordinator.Session.Revision;
            PumpForTest();
            coordinator.Session.Revision.Should().Be(stable, "无布局变化时不得继续推进修订号");

            CloseShellForTest(shell);
        });
    }

    // ---------- 9b. 三条脏源接线（spec §8.1 WorkspaceDirtyExitTests 的真实宿主部分） ----------

    [Fact]
    public void Tab_Selection_MarksDirty()
    {
        RunSta(() =>
        {
            var shell = NewShell(out _);
            ShowShellForTest(shell);
            var coordinator = shell.WorkspaceCoordinator!;
            var controller = shell.ViewController!;

            controller.Activate("dbc");
            controller.Activate("replay");
            PumpForTest();

            var pane = shell.MainDock.Layout!.Descendents()
                .OfType<LayoutAnchorablePane>()
                .Single(p => p.Children.Any(c => c.ContentId == "trace")
                             && p.Children.Any(c => c.ContentId == "dbc"));
            var baseline = coordinator.Session.Revision;

            var traceIndex = pane.Children.ToList()
                .FindIndex(c => string.Equals(c.ContentId, "trace", StringComparison.Ordinal));
            pane.SelectedContentIndex = traceIndex;
            PumpForTest();

            coordinator.Session.Revision.Should().BeGreaterThan(baseline,
                "真实 tab 选择变化必须置 dirty");

            CloseShellForTest(shell);
        });
    }

    [Fact]
    public void Floating_Geometry_MarksDirty()
    {
        RunSta(() =>
        {
            var shell = NewShell(out _);
            ShowShellForTest(shell);
            var coordinator = shell.WorkspaceCoordinator!;
            var host = (AvalonDockWorkspaceHost)shell.DockHost!;

            shell.ViewController!.Activate("dbc");
            host.Detach("dbc");
            PumpForTest();

            var control = host.Manager.FloatingWindows.Single();
            var baseline = coordinator.Session.Revision;
            control.Left += 50;
            PumpForTest();

            coordinator.Session.Revision.Should().BeGreaterThan(baseline,
                "浮动窗几何变化必须置 dirty");

            CloseShellForTest(shell);
        });
    }

    [Fact]
    public void CompactTables_MarksDirty()
    {
        RunSta(() =>
        {
            var shell = NewShell(out _);
            ShowShellForTest(shell);
            var coordinator = shell.WorkspaceCoordinator!;
            var vm = (AppShellViewModel)shell.DataContext!;

            var baseline = coordinator.Session.Revision;
            vm.IsCompactTables = !vm.IsCompactTables;

            coordinator.Session.Revision.Should().BeGreaterThan(baseline,
                "layoutPreferences 变化必须置 dirty");

            CloseShellForTest(shell);
        });
    }

    // ---------- 10. 真实 OnClosing → App.OnExit 的收尾顺序 ----------

    [Fact]
    public void Real_OnClosing_CleanExit_Runs_FinalWrites_And_AppExitAutoSaver()
    {
        RunStaWithRealApp(app =>
        {
            var dir = Directory.CreateTempSubdirectory().FullName;
            var hilPath = Path.Combine(dir, "hil-panel.json");
            var windowPath = Path.Combine(dir, "window-state.json");
            var workspacePath = Path.Combine(dir, "clean-exit.pcworkspace.json");

            var hilStore = new PeakCan.Host.App.Services.HilPanel.HilPanelStateStore(
                NullLogger<PeakCan.Host.App.Services.HilPanel.HilPanelStateStore>.Instance, hilPath);
            var vm = AppShellViewModelTests.NewVm(hilPanelStateStore: hilStore);
            var shell = NewShell(out _, vm: vm);
            shell.WindowStateStore = new WindowStateStore(
                NullLogger<WindowStateStore>.Instance, windowPath);
            ShowShellForTest(shell);

            shell.ViewController!.Materialize("hil");
            PumpForTest();

            var coordinator = shell.WorkspaceCoordinator!;
            coordinator.SaveAsCore(workspacePath).Ok.Should().BeTrue();

            var log = new List<string>();
            shell.Closing += (_, _) =>
            {
                File.Exists(hilPath).Should().BeTrue(
                    "退出收尾必须先把 HIL 面板状态写入磁盘");
                File.Exists(windowPath).Should().BeTrue(
                    "退出收尾必须先把主窗口几何写入磁盘");
                log.Add("final-writes");
            };

            // 收尾写入后关闭壳；scripted Discard 保证即使重标脏也不会弹真实对话框。
            CloseShellForTest(shell);

            // App.OnExit 阶段：Trace AutoSaver → Replay AutoSaver → host stop。
            var recording = new RecordingLoggerFactory(log);
            var traceSession = Substitute.For<ITraceSessionService>();
            traceSession.HasContent.Returns(true);
            traceSession.BuildSnapshot().Returns(_ => new TraceSessionBundleDto());
            var traceSaver = new TraceSessionAutoSaver(
                traceSession,
                new TraceSessionLibrary(Path.Combine(dir, "trace-auto.tmtrace"),
                    NullLogger<TraceSessionLibrary>.Instance),
                Substitute.For<IAutoSavePrefsStore>(),
                Substitute.For<IMessageBoxPrompt>(),
                recording.CreateLogger<TraceSessionAutoSaver>(),
                Path.Combine(dir, "trace-auto.tmtrace"));
            var replaySaver = new ReplaySessionAutoSaver(
                Substitute.For<IReplayViewModelProvider>(),
                new TraceSessionLibrary(Path.Combine(dir, "replay-auto.tmtrace"),
                    NullLogger<TraceSessionLibrary>.Instance),
                Substitute.For<IAutoSavePrefsStore>(),
                Substitute.For<IMessageBoxPrompt>(),
                recording.CreateLogger<ReplaySessionAutoSaver>(),
                Path.Combine(dir, "replay-auto.tmtrace"));

            var services = new ServiceCollection();
            services.AddSingleton(traceSaver);
            services.AddSingleton(replaySaver);
            var provider = services.BuildServiceProvider();

            var host = Substitute.For<IHost>();
            host.Services.Returns(provider);
            host.StopAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            {
                log.Add("host-stop");
                return Task.CompletedTask;
            });

            app.SetHostForTest(host);
            // ExitEventArgs 的构造函数是 internal；OnExit 只把它转交给 base.OnExit，
            // 这里用未初始化实例触发真实 OnExit 即可。
            var exitArgs = (ExitEventArgs)RuntimeHelpers.GetUninitializedObject(typeof(ExitEventArgs));
            app.InvokeOnExitForTest(exitArgs);
            PumpUntil(app.ShutdownCompletionForTest!);

            log.Should().Equal(
                ["final-writes", "trace", "replay", "host-stop"],
                "真实退出顺序必须是 OnClosing 收尾 → Trace → Replay → host stop");
        });
    }

    // ---------- 10b. App.OnExit：host Dispose 失败也必须触发 Exit ----------

    [Fact]
    public void App_OnExit_DisposeFailure_Still_Raises_Exit()
    {
        RunStaWithRealApp(app =>
        {
            var exited = false;
            app.Exit += (_, _) => exited = true;

            var services = new ServiceCollection().BuildServiceProvider();
            var host = Substitute.For<IHost>();
            host.Services.Returns(services);
            host.StopAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            host.When(h => h.Dispose()).Do(_ =>
                throw new InvalidOperationException("dispose boom"));

            app.SetHostForTest(host);
            app.InvokeOnExitForTest(
                (ExitEventArgs)RuntimeHelpers.GetUninitializedObject(typeof(ExitEventArgs)));
            PumpUntil(app.ShutdownCompletionForTest!);

            exited.Should().BeTrue(
                "host Dispose 抛异常时 WPF Exit 事件仍必须触发，否则应用可能停在半退出状态");
        });
    }

    // ---------- 11. 非 Idle 的 OnClosing 在提示前被拒 ----------

    [Fact]
    public void Real_OnClosing_NonIdle_Rejects_Before_Prompts()
    {
        RunSta(() =>
        {
            var shell = NewShell(out _);
            ShowShellForTest(shell);
            var coordinator = shell.WorkspaceCoordinator!;
            var prompt = Substitute.For<IMessageBoxPrompt>();
            prompt.Confirm(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>()).Returns(true);
            shell.Prompt = prompt;

            coordinator.SetStateForTest(WorkspaceOperation.Preparing);

            // 非 Idle 关闭：helper 的 scripted prompt 保证不会弹真实对话框。
            CloseShellForTest(shell);

            shell.IsVisible.Should().BeTrue("非 Idle 关闭必须在任何提示之前被拒绝");
            prompt.DidNotReceiveWithAnyArgs().Confirm(default!, default!, default);
            coordinator.State.Should().Be(WorkspaceOperation.Preparing,
                "被拒绝的关闭不得释放/改写进行中的操作状态");

            coordinator.SetStateForTest(WorkspaceOperation.Idle);
            CloseShellForTest(shell);
        });
    }

    // ---------- 13. 退出保存失败：结构化错误进状态栏、窗口保持打开 ----------

    [Fact]
    public void Exit_Save_Failure_Shows_Structured_Error_In_StatusBar()
    {
        RunSta(() =>
        {
            var shell = NewShell(out _);
            ShowShellForTest(shell);
            var coordinator = shell.WorkspaceCoordinator!;
            var vm = (AppShellViewModel)shell.DataContext!;

            var blockedDirectory = Directory.CreateTempSubdirectory().FullName;
            coordinator.SetCurrentDocumentForTest(
                Doc("blocked", LeafTree("trace"), Visible("trace")), blockedDirectory);
            coordinator.MarkLayoutDirty();
            // 三向选择 Save：显式 scripted prompt，绝不走真实 WPF 对话框。
            CloseWithPromptForTest(shell, WorkspaceCloseChoice.Save);

            shell.IsVisible.Should().BeTrue("保存失败时退出必须被取消，窗口保持打开");
            vm.StatusMessage.Should().Contain("InvalidPath")
                .And.Contain("directory",
                    "状态栏必须同时给出结构化错误码与 store 诊断");
            coordinator.State.Should().Be(WorkspaceOperation.Idle);
            coordinator.Session.IsDirty.Should().BeTrue();

            CloseShellForTest(shell);
        });
    }

    // ---------- 14. 工作区启用后旧 layout.json 不参与启动 ----------

    [Fact]
    public void WorkspaceStartup_Does_Not_Restore_Legacy_Layout_When_No_Import()
    {
        RunSta(() =>
        {
            var shell = NewShell(out var paths);
            Directory.CreateDirectory(Path.GetDirectoryName(paths.LegacyLayout)!);
            File.WriteAllText(paths.LegacyLayout,
                """{"schema":"layout/v1","layout":{"compactTables":true}}""");
            File.WriteAllText(paths.LegacyWindowState,
                """{"schema":"window-state/v1","windows":{"AppShell":{"left":1}}}""");
            File.WriteAllText(paths.ImportMarker,
                """{"schemaVersion":1,"skipped":true}""");
            var legacyLayoutBytes = File.ReadAllBytes(paths.LegacyLayout);
            var legacyWindowBytes = File.ReadAllBytes(paths.LegacyWindowState);

            var legacyModel = new DockModel();
            legacyModel.AddView("dbc", target: null, DockSide.Center);
            var legacyStore = new LayoutStateStore(
                NullLogger<LayoutStateStore>.Instance,
                Path.Combine(Path.GetDirectoryName(paths.LegacyLayout)!, "layout-store.json"));
            legacyStore.Set(new LayoutStateDto(
                RightPanelWidth: 420,
                SelectedMainTabIndex: 2,
                SelectedRightTabIndex: 1,
                CompactTables: true,
                VisibleMainTabs: "D",
                DockLayoutJson: legacyModel.Serialize(),
                InstanceTypes: null));
            var legacyDockJson = legacyStore.Get()!.DockLayoutJson;
            shell.LayoutStateStore = legacyStore;

            ShowShellForTest(shell);
            var vm = (AppShellViewModel)shell.DataContext!;

            vm.SelectedMainTabIndex.Should().Be(0,
                "工作区路径不得恢复旧 layout.json 的选中 tab");
            vm.IsCompactTables.Should().BeFalse(
                "工作区路径不得恢复旧 layout.json 的紧凑表偏好");
            vm.MainTabs.Should().OnlyContain(t => t.IsVisible,
                "工作区路径不得应用旧 layout.json 的可见子集");
            legacyStore.Get()!.DockLayoutJson.Should().Be(legacyDockJson,
                "启动不得回写/清空旧布局快照");

            File.ReadAllBytes(paths.LegacyLayout).Should().Equal(legacyLayoutBytes);
            File.ReadAllBytes(paths.LegacyWindowState).Should().Equal(legacyWindowBytes);

            CloseShellForTest(shell);
        });
    }

    // ---------- 15. 旧布局导入询问必须走 scripted 注入、最多一次 ----------

    [Fact]
    public void WorkspaceStartup_LegacyImportPrompt_Is_Scripted_And_Called_At_Most_Once()
    {
        RunSta(() =>
        {
            var shell = NewShell(out var paths);
            Directory.CreateDirectory(Path.GetDirectoryName(paths.LegacyLayout)!);
            // 合法 JSON、版本不匹配：导入器以结构化错误进入 Retry/Skip 询问分支。
            File.WriteAllText(paths.LegacyLayout, "{}");
            File.WriteAllText(paths.LegacyWindowState, "{}");
            var importPrompt = new ScriptedImportPrompt(WorkspaceImportPromptChoice.Skip);
            shell.WorkspaceImportPromptForTest = importPrompt;

            ShowShellForTest(shell);

            importPrompt.Calls.Should().Be(1,
                "每次启动最多询问一次；测试必须走 scripted prompt，绝不能弹真实 MessageBox");
            shell.IsVisible.Should().BeTrue();
            shell.WorkspaceCoordinator!.Session.CurrentPath.Should().BeNull(
                "Skip 后保持未命名空工作区");

            CloseShellForTest(shell);
        });
    }

    // ---------- 15b. 启动成功但带兼容 warning：状态栏必须可见 ----------

    [Fact]
    public void WorkspaceStartup_LegacyDockNormalization_Warning_Is_Surfaced_In_StatusBar()
    {
        RunSta(() =>
        {
            var shell = NewShell(out var paths);
            Directory.CreateDirectory(Path.GetDirectoryName(paths.LegacyLayout)!);
            File.WriteAllText(paths.LegacyLayout, LegacyLayoutWithOutOfRangeDockRatio());
            File.WriteAllText(paths.LegacyWindowState,
                """{"version":"window-state/v1","windows":{}}""");

            ShowShellForTest(shell);
            var vm = (AppShellViewModel)shell.DataContext!;

            vm.WorkspacePath.Should().Be(paths.DefaultWorkspace,
                "越界 ratio 应经宽松归一化后成功导入为默认工作区");
            vm.StatusMessage.Should().Contain("工作区已恢复")
                .And.Contain("LegacyDockLayoutNormalized",
                    "归一化兼容必须出现在用户可见状态栏，不能只存在于返回值/日志");

            CloseShellForTest(shell);
        });
    }

    /// <summary>
    /// 合法 layout.json，但 dockLayout 的 split ratio 越界：严格解析失败、宽松归一化成功。
    /// </summary>
    private static string LegacyLayoutWithOutOfRangeDockRatio()
    {
        const string dockLayout = """
        {"root":{"kind":"split","orientation":"Horizontal","ratio":1.5,
          "first":{"kind":"leaf","viewInstanceId":"trace"},
          "second":{"kind":"leaf","viewInstanceId":"dbc"}},"floating":[]}
        """;
        const string instanceTypes = """
        [{"id":"trace","type":"trace","ordinal":1},{"id":"dbc","type":"dbc","ordinal":1}]
        """;

        return new JsonObject
        {
            ["version"] = "layout/v1",
            ["layout"] = new JsonObject
            {
                ["rightPanelWidth"] = 300,
                ["selectedMainTab"] = 0,
                ["selectedRightTab"] = 0,
                ["compactTables"] = false,
                ["visibleMainTabs"] = null,
                ["dockLayout"] = dockLayout,
                ["instanceTypes"] = instanceTypes,
            },
        }.ToJsonString();
    }

    // ---------- 16. 浮动几何按 WorkArea 夹取（真实宿主接线） ----------

    private static AvalonDockWorkspaceHost HostWithScreens(
        out Window hostWindow, params WorkspaceScreenRect[] areas)
    {
        var (window, host) = NewUnshownDockHost(new FixedScreens(areas));
        hostWindow = window;
        return host;
    }

    [Fact]
    public void ApplyLayout_Clamps_Partially_Visible_Floating_Window_Into_WorkArea()
    {
        RunSta(() =>
        {
            var host = HostWithScreens(out var hostWindow,
                new WorkspaceScreenRect(0, 0, 1000, 700));
            try
            {
                var layout = new WorkspaceDockTree(
                    DockNodeJson.Write(new DockLeaf("trace")),
                    "trace",
                    [
                        new WorkspaceFloatingWindow(900, 600, 400, 300,
                            DockNodeJson.Write(new DockLeaf("traceviewer")), null),
                    ],
                    null);

                var result = host.ApplyLayout(layout);

                var control = host.Manager.FloatingWindows.Single();
                control.Left.Should().Be(600, "窗口必须被夹到 WorkArea 右边界内");
                control.Top.Should().Be(400, "窗口必须被夹到 WorkArea 下边界内");
                control.Width.Should().Be(400);
                control.Height.Should().Be(300);
                result.Warnings.Should().BeEmpty("部分可见被夹回不需要 warning");
            }
            finally
            {
                hostWindow.Close();
            }
        });
    }

    [Fact]
    public void ApplyLayout_Fully_Offscreen_Floating_Window_Falls_Back_To_Primary_And_Warns()
    {
        RunSta(() =>
        {
            var host = HostWithScreens(out var hostWindow,
                new WorkspaceScreenRect(0, 0, 1000, 700));
            try
            {
                var layout = new WorkspaceDockTree(
                    DockNodeJson.Write(new DockLeaf("trace")),
                    "trace",
                    [
                        new WorkspaceFloatingWindow(5000, 5000, 400, 300,
                            DockNodeJson.Write(new DockLeaf("traceviewer")), null),
                    ],
                    null);

                var result = host.ApplyLayout(layout);

                var control = host.Manager.FloatingWindows.Single();
                control.Left.Should().Be(0);
                control.Top.Should().Be(0);
                control.Width.Should().Be(400);
                control.Height.Should().Be(300);
                result.Warnings.Should().Contain(
                    w => w.StartsWith("FloatingWindowRestoredToPrimary", StringComparison.Ordinal),
                    "完全不可见回退主屏必须是可诊断 warning，不能静默");
            }
            finally
            {
                hostWindow.Close();
            }
        });
    }

    [Fact]
    public void RebuildLayout_Clamps_Floating_Window_And_Returns_Warnings()
    {
        RunSta(() =>
        {
            var host = HostWithScreens(out var hostWindow,
                new WorkspaceScreenRect(0, 0, 1000, 700));
            try
            {
                host.ApplyLayout(new WorkspaceDockTree(
                    DockNodeJson.Write(new DockLeaf("trace")), "trace", [], null));
                var registry = MiniRegistry("trace", "traceviewer");
                var controller = new WorkspaceViewController(
                    registry, host, _ => ViewClosePolicy.Remove(), _ => { });
                controller.Materialize("trace");

                var target = new WorkspaceDockTree(
                    DockNodeJson.Write(new DockLeaf("trace")),
                    "trace",
                    [
                        new WorkspaceFloatingWindow(5000, 5000, 400, 300,
                            DockNodeJson.Write(new DockLeaf("traceviewer")), null),
                    ],
                    null);

                var warnings = host.RebuildLayoutWithWarnings(target);

                warnings.Should().Contain(
                    w => w.StartsWith("FloatingWindowRestoredToPrimary", StringComparison.Ordinal));
                var control = FloatingControlContaining(host.Manager, "traceviewer");
                control.Left.Should().Be(0);
                control.Top.Should().Be(0);
                control.Width.Should().Be(400);
                control.Height.Should().Be(300);
            }
            finally
            {
                hostWindow.Close();
            }
        });
    }

    [Fact]
    public void Startup_Restores_Offscreen_Floating_Window_To_Primary_And_Logs_Warning()
    {
        RunSta(() =>
        {
            var dir = Directory.CreateTempSubdirectory().FullName;
            var docPath = Path.Combine(dir, "offscreen-floating.pcworkspace.json");
            var layout = new WorkspaceDockTree(
                DockNodeJson.Write(new DockLeaf("trace")),
                "trace",
                [
                    new WorkspaceFloatingWindow(5000, 5000, 320, 200,
                        DockNodeJson.Write(new DockLeaf("script")), null),
                ],
                null);
            SaveDocument(docPath, Doc("offscreen-floating", layout,
                Visible("trace"), Visible("script")));

            var logger = new RecordingLogger<WorkspaceCoordinator>();
            var shell = NewShell(out _, startupPath: docPath, coordinatorLogger: logger);
            // 主屏放在桌面外，测试既验证真实 AppShell 接线，也不把浮动窗弹到用户桌面。
            shell.WorkspaceScreenGeometry = new FixedScreens(
                new WorkspaceScreenRect(-32000, -32000, 1000, 700));
            try
            {
                // 不泵消息：浮动窗显示会把 DIP 坐标按显示器 DPI 换算，断言应针对
                // “恢复时写入控件的几何”；显示行为另由宿主级测试覆盖。
                ShowShellForTest(shell, pump: false);

                var control = FloatingControlContaining(
                    ((AvalonDockWorkspaceHost)shell.DockHost!).Manager, "script");
                // 浮动窗显示后 WPF 会按显示器 DPI 重新表达 Left/Top（本机实测
                // 140% 缩放），所以这里断言“已不再是保存的 5000,5000 且远在桌面外”；
                // 精确的 WorkArea 夹取数值由宿主级测试（未显示窗口）逐项断言。
                control.Left.Should().BeLessThan(-1000,
                    "恢复坐标必须已被夹回桌面外的主屏工作区，而不是保留 5000");
                control.Left.Should().NotBe(5000);
                control.Top.Should().BeLessThan(-1000);
                logger.Entries.Should().Contain(
                    e => e.Message.Contains(
                        "FloatingWindowRestoredToPrimary", StringComparison.Ordinal),
                    "主屏回退必须进入协调器可见 warning");
                shell.WorkspaceCoordinator!.Session.CurrentPath.Should().Be(docPath,
                    "夹取回主屏是成功恢复，不得误判成部分恢复");
            }
            finally
            {
                EnsureShellClosedForTest(shell);
            }
        });
    }

    // ---------- 17. 恢复失败视图：真实壳占位且不被立即重试 ----------

    [Fact]
    public void Restore_Failed_View_Shows_Placeholder_And_Is_Not_Retried_By_Activation()
    {
        RunSta(() =>
        {
            var dir = Directory.CreateTempSubdirectory().FullName;
            var docPath = Path.Combine(dir, "failed-view.pcworkspace.json");
            var layout = new WorkspaceDockTree(
                DockNodeJson.Write(new DockTabs(["trace", "dbc"], 0)),
                "trace", [], null);
            SaveDocument(docPath, Doc("failed-view", layout,
                Visible("trace"), Visible("dbc")));

            var factoryCalls = 0;
            var registry = new WorkspaceViewRegistry();
            registry.Register(new ViewDescriptor(
                "trace", "追踪", WorkspaceDockLayoutBuilder.MainCategory,
                ViewCapability.Online | ViewCapability.ReadOnly,
                ViewInstancePolicy.Single, DefaultPlacement.Docked,
                _ => new ViewInstance(new Border(), new object()), MenuOrder: 10));
            registry.Register(new ViewDescriptor(
                "dbc", "DBC", WorkspaceDockLayoutBuilder.MainCategory,
                ViewCapability.Offline | ViewCapability.ReadOnly,
                ViewInstancePolicy.Single, DefaultPlacement.Docked,
                _ =>
                {
                    factoryCalls++;
                    throw new InvalidOperationException("dbc 工厂失败");
                },
                MenuOrder: 20));

            var shell = NewShell(out _, startupPath: docPath);
            shell.TestViewRegistry = registry;
            try
            {
                ShowShellForTest(shell);

                shell.WorkspaceCoordinator!.Session.CurrentPath.Should().BeNull(
                    "视图物化失败必须进入部分恢复");
                shell.WorkspaceCoordinator.Session.IsDirty.Should().BeTrue();

                var anchorable = shell.MainDock.Layout!.Descendents()
                    .OfType<LayoutAnchorable>()
                    .Single(a => a.ContentId == "dbc");
                var placeholder = anchorable.Content.Should().BeOfType<TextBlock>().Subject;
                placeholder.Tag.Should().Be(AvalonDockWorkspaceHost.ViewFailurePlaceholderTag);
                placeholder.Text.Should().Contain("dbc 工厂失败",
                    "占位必须显示控制器记录的真实原因");

                factoryCalls.Should().Be(1,
                    "恢复失败后激活候选必须跳过该实例，不得立即重试工厂");
            }
            finally
            {
                EnsureShellClosedForTest(shell);
            }
        });
    }

    // ---------- 18. 工作区切换先停任务再拆除（真实壳） ----------

    [Fact]
    public void WorkspaceSwitch_Stops_MeasurementParticipants_Before_Teardown()
    {
        RunSta(() =>
        {
            var targetPath = Path.Combine(
                Directory.CreateTempSubdirectory().FullName, "stop-target.pcworkspace.json");
            SaveDocument(targetPath, Doc("stop-target", LeafTree("trace"), Visible("trace")));

            AppShell? shellRef = null;
            ViewInstanceState stateAtStop = ViewInstanceState.NotCreated;
            var participant = new FakeStopParticipant("send.cyclic", "裸帧周期发送")
            {
                OnStop = () => stateAtStop = shellRef!.ViewController!.StateOf("dbc"),
            };
            var measurement = new GlobalMeasurementCoordinator([participant], null, null);
            var vm = AppShellViewModelTests.NewVm(measurementCoordinator: measurement);
            var shell = NewShell(out _, vm: vm);
            shellRef = shell;
            try
            {
                ShowShellForTest(shell);
                shell.ViewController!.Activate("dbc");
                PumpForTest();

                var result = shell.WorkspaceCoordinator!.OpenAsync(targetPath, shell);
                PumpUntil(result);

                result.Result.Ok.Should().BeTrue(result.Result.Message);
                participant.StopCalls.Should().Be(1,
                    "切换必须走全局参与者清单，而不是旧的局部停止序列");
                stateAtStop.Should().Be(ViewInstanceState.Visible,
                    "停止必须先于任何破坏性拆除（拆除时 dbc 仍可见）");
                shell.ViewController.StateOf("dbc").Should().NotBe(ViewInstanceState.Visible);
            }
            finally
            {
                EnsureShellClosedForTest(shell);
            }
        });
    }

    [Fact]
    public void WorkspaceSwitch_PartiallyStopped_Aborts_Before_Teardown()
    {
        RunSta(() =>
        {
            var targetPath = Path.Combine(
                Directory.CreateTempSubdirectory().FullName, "stop-abort-target.pcworkspace.json");
            SaveDocument(targetPath, Doc("stop-abort-target", LeafTree("trace"), Visible("trace")));

            var participant = new FakeStopParticipant("hil.run", "HIL 运行")
            {
                Status = StopStatus.PartiallyStopped,
            };
            var measurement = new GlobalMeasurementCoordinator([participant], null, null);
            var vm = AppShellViewModelTests.NewVm(measurementCoordinator: measurement);
            var shell = NewShell(out _, vm: vm);
            try
            {
                ShowShellForTest(shell);
                shell.ViewController!.Activate("dbc");
                PumpForTest();

                var result = shell.WorkspaceCoordinator!.OpenAsync(targetPath, shell);
                PumpUntil(result);

                result.Result.Ok.Should().BeFalse("部分停止不得被当成可安全切换");
                result.Result.Message.Should().Contain("停止当前任务失败");
                participant.StopCalls.Should().Be(1);
                shell.ViewController.StateOf("dbc").Should().Be(
                    ViewInstanceState.Visible, "停止失败时不得进入拆除");
            }
            finally
            {
                EnsureShellClosedForTest(shell);
            }
        });
    }

    private static WorkspaceViewRegistry MiniRegistry(params string[] ids)
    {
        var registry = new WorkspaceViewRegistry();
        foreach (var id in ids)
        {
            registry.Register(new ViewDescriptor(
                id, id, WorkspaceDockLayoutBuilder.MainCategory,
                ViewCapability.ReadOnly, ViewInstancePolicy.Single,
                DefaultPlacement.Docked,
                _ => new ViewInstance(new Border(), new object())));
        }

        return registry;
    }

    private sealed class FixedScreens(params WorkspaceScreenRect[] areas) : IWorkspaceScreenGeometry
    {
        public IReadOnlyList<WorkspaceScreenRect> WorkAreasDip { get; } = areas;

        public WorkspaceScreenRect PrimaryWorkAreaDip { get; } = areas[0];
    }

    private sealed class FakeStopParticipant(string id, string name) : IMeasurementParticipant
    {
        public string ParticipantId { get; } = id;

        public string DisplayName { get; } = name;

        public int StopOrder => 1;

        public bool IsActive { get; private set; } = true;

        public bool HasResidualAfterStop => false;

        public string? StopConfirmation => null;

        public StopStatus Status { get; init; } = StopStatus.Stopped;

        public int StopCalls { get; private set; }

        public Action? OnStop { get; init; }

        public event EventHandler? ActiveChanged;

        public Task<StopOutcome> StopAsync(CancellationToken ct)
        {
            StopCalls++;
            OnStop?.Invoke();
            IsActive = false;
            ActiveChanged?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(new StopOutcome(
                ParticipantId, DisplayName, Status, Status == StopStatus.Stopped ? null : "测试残余"));
        }

        public Task<StartOutcome?> StartAsync(CancellationToken ct)
            => Task.FromResult<StartOutcome?>(null);
    }

    // ---------- test doubles ----------

    private sealed class ScriptedClosePrompt(WorkspaceCloseChoice choice) : IWorkspaceClosePrompt
    {
        public WorkspaceCloseChoice Ask(string title, string message, Window? owner) => choice;
    }

    /// <summary>非交互旧布局导入询问；记录调用次数，用于证明每次启动最多询问一次。</summary>
    private sealed class ScriptedImportPrompt(WorkspaceImportPromptChoice choice)
        : IWorkspaceImportPrompt
    {
        public int Calls { get; private set; }

        public WorkspaceImportPromptChoice Ask(string title, string message, Window? owner)
        {
            Calls++;
            return choice;
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
                Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    /// <summary>把 Trace/Replay AutoSaver 的日志翻译成事件日志（每类只记一次）。</summary>
    private sealed class RecordingLoggerFactory(List<string> log) : ILoggerFactory
    {
        private readonly HashSet<string> _recorded = new(StringComparer.Ordinal);

        public ILogger CreateLogger(string categoryName)
            => new CategoryLogger(this, categoryName);

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }

        private void Record(string categoryName)
        {
            var name = categoryName.Contains("ReplaySessionAutoSaver", StringComparison.Ordinal)
                ? "replay"
                : categoryName.Contains("TraceSessionAutoSaver", StringComparison.Ordinal)
                    ? "trace"
                    : null;
            if (name is null) return;
            lock (_recorded)
                if (_recorded.Add(name)) log.Add(name);
        }

        private sealed class CategoryLogger(RecordingLoggerFactory owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
                => owner.Record(category);
        }
    }
}
