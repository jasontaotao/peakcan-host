using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using AvalonDock;
using AvalonDock.Layout;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.HilPanel;
using PeakCan.Host.App.Services.MultiFrame;
using PeakCan.Host.App.Services.Scripting;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.App.Services.Nm;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Services.Uds;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.Tests.Workspace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Tests.ViewModels.Bench;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.ViewModels.Xcp;
using PeakCan.Host.App.Views;
using PeakCan.Host.App.Views.Bench;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.Host.Core.Analysis.Uds;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Analysis;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Infrastructure.HIL.Reporting;
using PeakCan.Host.Core.Uds.Database;
using Xunit;
using DbcValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// Task 8：主区域换停靠壳后，<c>AppShell.xaml</c> 的结构不再是「主/右两个 TabControl」。
/// <para>
/// 结构类用例只读 XAML 文本；行为类用例在 STA 上构造 WPF 控件与真实 <see cref="AppShell"/>。
/// 整个类加入独占的 <see cref="WpfAppTestCollection"/>，避免与其它创建
/// <c>Application</c> 的测试并行竞态。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class AppShellDockShellTests
{
    private static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    // "TRS" 持久化子集对应的主视图（隐藏 DBC）。
    private static readonly string[] ExpectedVisibleMainViews = { "trace", "replay" };

    // 默认布局下全部主视图（本批无 XCP 注入）。
    private static readonly string[] AllMainViews = { "trace", "dbc", "replay" };

    // Task 10：右栏并入同一停靠树，默认骨架与恢复并集都必须覆盖它们。
    // 2a：Signal 拆成 data/graphics 两项（子 spec §4.2.1）。
    private static readonly string[] RightViews = { "send", "signal.data", "signal.graphics", "stats", "record" };

    // 4b：UDS 六项全部停靠在主区域（MenuOrder 80..85），且**不在 MainTabs 里**——
    // 它们没有「主标签可见性开关」，所以不受 VisibleMainTabs 影响，始终计入可见集合。
    private static readonly string[] UdsViews =
        ["uds.session", "uds.did", "uds.routine", "uds.dtc", "uds.flash", "uds.logAnalysis"];

    private static readonly string[] AllDockedViews = [.. AllMainViews, .. UdsViews, .. RightViews];

    private static readonly string[] VisibleDockedViews =
        [.. ExpectedVisibleMainViews, .. UdsViews, .. RightViews];

    private static XDocument Shell()
        => XDocument.Load(Path.Combine(FindRepoRoot(), "src", "PeakCan.Host.App", "AppShell.xaml"));

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("找不到 PeakCan.Host.slnx");
    }

    [Fact]
    public void Main_Area_Uses_DockingManager()
    {
        var doc = Shell();

        doc.Descendants()
            .Should().Contain(e => e.Name.LocalName == "DockingManager",
                "主区域已换成停靠壳；找不到说明换壳没落地");
    }

    [Fact]
    public void Main_Area_No_Longer_Binds_MainTabs_To_A_TabControl()
    {
        var doc = Shell();

        doc.Descendants(P + "TabControl")
            .Where(tc => ((string?)tc.Attribute("ItemsSource"))?.Contains("MainTabs", StringComparison.Ordinal) == true)
            .Should().BeEmpty("主区域的 TabControl 已由 DockingManager 取代");
    }

    [Fact]
    public void Right_Panel_Is_No_Longer_A_Separate_TabControl()
    {
        // Task 10：右栏并入同一停靠树；左右两个宿主会让布局保存出现两份真相。
        var doc = Shell();

        doc.Descendants(P + "TabControl")
            .Where(tc => ((string?)tc.Attribute("ItemsSource"))?.Contains("RightTabs", StringComparison.Ordinal) == true)
            .Should().BeEmpty("右栏已并入同一停靠树；左右两个宿主会让布局保存出现两份真相");
    }

    [Fact]
    public void Right_Panel_Column_Is_Gone()
    {
        // 列宽持久化改由停靠树承担；旧列留着就是无人读写的死配置。
        var doc = Shell();

        doc.Descendants(P + "ColumnDefinition")
            .Should().NotContain(cd => ((string?)cd.Attribute(X + "Name")) == "RightPanelColumn",
                "列宽持久化改由停靠树承担，旧列必须移除否则会留下无人读写的死配置");
    }

    [Fact]
    public void Toolbar_Has_Global_Start_And_Stop_With_Status_Text()
    {
        var doc = Shell();

        var toolbar = doc.Descendants(P + "ToolBar").Single();
        var commands = toolbar.Descendants(P + "Button")
            .Select(b => (string?)b.Attribute("Command"))
            .Where(c => c is not null)
            .ToArray();

        commands.Should().Contain("{Binding StartMeasurementCommand}",
            "工具栏必须有全局开始采集入口（总 spec §6.4 / 子 spec §11.8）");
        commands.Should().Contain("{Binding StopMeasurementCommand}",
            "工具栏必须有全局停止采集入口");

        toolbar.Descendants(P + "TextBlock")
            .Select(t => (string?)t.Attribute("Text"))
            .Should().Contain("{Binding MeasurementStatusText}",
                "顶部状态文字必须绑到协调器的状态，不能是静态文案");
    }

    [Fact]
    public void Dock_Tab_Header_Template_Sources_Dirty_From_The_Anchorable_Itself()
    {
        // 评审 HIGH-1：GenericTheme 的标签条用 AnchorableHeaderTemplate
        // （AnchorableTitleTemplate 只影响浮动窗标题），且脏标记不能来自懒创建的视图。
        var doc = Shell();

        var header = doc.Descendants()
            .SingleOrDefault(e => e.Name.LocalName == "DockingManager.AnchorableHeaderTemplate");

        header.Should().NotBeNull(
            "标签条标题必须由 AnchorableHeaderTemplate 渲染；用 AnchorableTitleTemplate 时圆点不会出现在标签上");

        var text = header!.ToString();
        text.Should().Contain("AnchorableDirtyState.IsDirty",
            "圆点必须绑定 anchorable 自己的属性——恢复草稿的脚本在首次激活前没有视图");
        text.Should().NotContain("Content.Tag.IsDirty",
            "不能依赖 Content/Tag：视图尚未创建时圆点会消失");
        text.Should().Contain("●", "圆点本身不能在换壳时丢掉");
    }

    [Fact]
    public void Dirty_Flag_Reaches_Skeleton_Anchorable_Before_View_Is_Created()
    {
        RunSta(() =>
        {
            var manager = new DockingManager();
            var host = new AvalonDockWorkspaceHost(manager);
            var model = new DockModel();
            model.AddView("script", target: null, DockSide.Center);
            host.ApplyModel(model);

            var factoryCalls = 0;
            var tab = new TabSpec(
                "脚本",
                () => { factoryCalls++; return new object(); },
                key: "S",
                viewTypeId: "script");

            var bridge = new AnchorableDirtyBridge(manager, new[] { tab });

            try
            {
                var anchorable = FindAnchorable(manager, "script");
                AnchorableDirtyState.GetIsDirty(anchorable).Should().BeFalse(
                    "初始 TabSpec.IsDirty 为 false");

                tab.IsDirty = true;

                AnchorableDirtyState.GetIsDirty(anchorable).Should().BeTrue(
                    "评审 HIGH-1：恢复草稿在视图创建前就要点亮圆点");
                factoryCalls.Should().Be(0, "脏标记桥接不得触发视图工厂");
                host.IsAttached("script").Should().BeFalse("桥接不创建视图");
            }
            finally
            {
                bridge.Detach();
            }
        });
    }

    [Fact]
    public void Persisted_Hidden_Main_Tab_Is_Not_In_The_Dock_Skeleton()
    {
        // 评审 HIGH-2：持久化隐藏的主标签不得在启动时复活。
        RunSta(() =>
        {
            var storePath = Path.Combine(
                Path.GetTempPath(), $"dock-visibility-{Guid.NewGuid():N}.json");
            var store = new LayoutStateStore(NullLogger<LayoutStateStore>.Instance, storePath);
            // "TRS" = 只显示 追踪/回放/脚本，隐藏 DBC（key "D"）。
            store.Set(new LayoutStateDto(300, 0, 0, CompactTables: false, VisibleMainTabs: "TRS"));

            var shell = new AppShell
            {
                WindowStateStore = null,
                LayoutStateStore = store,
                DataContext = AppShellViewModelTests.NewVm(),
            };

            try
            {
                Application.Current!.MainWindow = shell;
                shell.Show();
                Pump();

                var ids = shell.MainDock.Layout!.Descendents()
                    .OfType<LayoutAnchorable>()
                    .Select(a => a.ContentId)
                    .ToList();

                ids.Should().BeEquivalentTo(VisibleDockedViews,
                    "持久化隐藏的 DBC 不得在启动时出现在停靠树里；右栏视图仍应在同一棵树里");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    // ---- Task 9：停靠布局回写后的恢复路径 ----

    /// <summary>
    /// 默认布局是“左主区域 / 右栏”的水平分屏，两侧各自叠标签；
    /// 这个分屏模型用于证明恢复真的换了骨架。
    /// </summary>
    private static string FourViewSplitJson()
    {
        var model = new DockModel();
        model.AddView("trace", target: null, DockSide.Center);
        model.AddView("dbc", target: "trace", DockSide.Right);
        model.AddView("replay", target: "dbc", DockSide.Right);
        model.AddView("script", target: "replay", DockSide.Bottom);
        // Task 10：右栏视图也在这棵树里。快照若缺了它们，恢复并集会把它们补进来，
        // 下面的“原样应用”断言就不再是在验证快照本身。
        // 插入顺序让 ActiveIndex 落在 "send"（= VM 默认的右侧选中项），
        // 这样启动时 EnsureRightViewActivated 激活 send 不会改变活动索引。
        // 2a：Signal 拆成 data/graphics，两者都必须在快照里（否则并集会把 graphics 补到末尾）。
        model.AddView("stats", target: "trace", DockSide.Right);
        model.MoveToTab("signal.data", "stats");
        model.MoveToTab("signal.graphics", "stats");
        // 6b：record 也是右栏 docked 视图；快照必须含它，否则并集会在末尾补一项，
        // 「原样应用」断言就不再是在验证快照本身。send 最后并入以保持活动项不变。
        model.MoveToTab("record", "stats");
        model.MoveToTab("send", "stats");
        // 4b：UDS 六项也必须在快照里，否则并集会把它们补进 trace 标签组，
        // 「原样应用」断言就不再是在验证快照本身。并入 trace 组与默认骨架一致。
        // MoveToTab 会把新项设为活动项，末尾把 trace 切回活动（与默认骨架的
        // activeIndex=0 一致），否则「原样应用」会因为活动项不同而失败。
        foreach (var udsId in UdsViews) model.MoveToTab(udsId, "trace");
        return model.Serialize().Replace("\"activeIndex\":6", "\"activeIndex\":0");
    }

    /// <summary>
    /// Task 9 时代的快照形状：只有主区域 Docked 视图，没有任何右栏视图。
    /// 第 7 批起 script 是 Floating，不再属于该旧快照形状。
    /// 用于证明升级后并集会在根级补出右列（MEDIUM-1）。
    /// </summary>
    private static string MainOnlySplitJson()
    {
        var model = new DockModel();
        model.AddView("trace", target: null, DockSide.Center);
        model.AddView("dbc", target: "trace", DockSide.Right);
        model.AddView("replay", target: "dbc", DockSide.Right);
        return model.Serialize();
    }

    internal static LayoutStateStore NewStore() => new(
        NullLogger<LayoutStateStore>.Instance,
        Path.Combine(Path.GetTempPath(), $"dock-restore-{Guid.NewGuid():N}.json"));

    /// <summary>
    /// 2c：多实例测试必须给真实工厂与扇出中枢；不给就退回只服务主实例的退化工厂，
    /// 第二条 trace 会在目录工厂里显式抛错（那正是退化工厂的设计意图）。
    /// </summary>
    internal static AppShell NewShell(LayoutStateStore store, AppShellViewModel? vm = null,
        bool withAiView = false, UdsLogAnalysisViewModel? udsLogAnalysis = null,
        XcpViewModel? xcpVm = null, HilViewModel? hilVm = null,
        HilPanelStateStore? hilPanelStateStore = null,
        WorkspaceRuntimeServices? workspaceRuntime = null)
    {
        var shellVm = vm ?? AppShellViewModelTests.NewVm(
            xcpVm: xcpVm, hilVm: hilVm, hilPanelStateStore: hilPanelStateStore);
        var hub = new PeakCan.Host.App.Services.Trace.TraceInstanceHub();
        hub.Register(shellVm.TraceViewModel);
        return new AppShell
        {
            WindowStateStore = null,
            LayoutStateStore = store,
            DataContext = shellVm,
            TraceInstanceHub = hub,
            // 4e-2：默认不注入（既有测试的目录是 15 项，断言依赖它）。
            // 需要验证 Hidden 恢复语义的用例显式传 true。
            AiConversationViewModel = withAiView
                ? AppShellViewModelTests.NewAiConversationVm()
                : null,
            TraceInstanceFactory = new PeakCan.Host.App.Services.Trace.TraceInstanceFactory(
                new PeakCan.Host.App.Services.DbcService(NullLogger<PeakCan.Host.App.Services.DbcService>.Instance),
                secOcJoiner: null, hub, shellVm.TraceViewModel),
            // 4e-4：离线报告源生命周期测试需要壳与目录拿到同一个 LogAnalysis。
            UdsLogAnalysis = udsLogAnalysis,
            WorkspaceRuntime = workspaceRuntime,
            // 带工作区运行时时，Close/启动导入会走真实三向/导入提示；统一注入
            // 脚本化替身，绝不弹真实对话框。
            WorkspaceClosePromptForTest = workspaceRuntime is null
                ? null
                : new ScriptedClosePrompt(WorkspaceCloseChoice.Discard),
            WorkspaceImportPromptForTest = workspaceRuntime is null
                ? null
                : new SkipImportPrompt(),
        };
    }

    /// <summary>
    /// 第 8 批：真实 TraceViewer 用例的壳。默认 <c>Substitute.For&lt;TraceViewerViewModel&gt;()</c>
    /// 是 sealed，目录工厂一执行就抛 <c>TypeLoadException</c>，所以这里注入真实 VM 工厂。
    /// Task 7/8/10 复用本 helper。
    /// </summary>
    internal static AppShell NewShellWithRealTraceViewer(
        LayoutStateStore store, IFileDialogService? shellDialogs = null,
        Func<TraceViewerViewModel>? traceViewerFactory = null,
        ITraceSessionService? session = null,
        ITraceSessionRegistry? registry = null,
        DbcService? dbc = null,
        TraceChatToolContext? toolContext = null)
    {
        session ??= Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        registry ??= Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(Array.Empty<TraceSource>());
        dbc ??= Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        var vm = AppShellViewModelTests.NewVm(
            shellDialogs: shellDialogs,
            traceViewerFactory: traceViewerFactory ?? (() =>
                new TraceViewerViewModel(
                    session, registry, dbc, NullLogger<TraceViewerViewModel>.Instance,
                    new TraceSessionLibrary(
                        Path.Combine(Path.GetTempPath(), $"tv-{Guid.NewGuid():N}.tmtrace"),
                        NullLogger<TraceSessionLibrary>.Instance),
                    // Task 10 fix round 1：重开用例要证明窗口仍是 AI 工具宿主；
                    // 不传时 VM 自建私有上下文，测试无法观察。
                    chatToolContext: toolContext)));
        return NewShell(store, vm);
    }

    // ---- 第 8 批：TraceViewer 工作区视图生命周期 ----

    [Fact]
    public void TraceViewer_First_Open_Floats_With_The_Catalog_Title()
    {
        RunSta(() =>
        {
            var shell = NewShellWithRealTraceViewer(NewStore());
            try
            {
                ShowShell(shell);
                var vm = shell.DataContext as AppShellViewModel;
                vm!.ShowTraceViewerCommand.Execute(null);
                Pump();

                shell.ViewController!.StateOf("traceviewer").Should().Be(ViewInstanceState.Visible);
                var anchorable = FindAnchorable(shell.MainDock, "traceviewer");
                anchorable.Title.Should().Be("追踪查看器");
                anchorable.IsFloating.Should().BeTrue("首次菜单打开默认浮动");
                shell.DockHost!.GetViewModel("traceviewer").Should().BeSameAs(vm.TraceViewer);
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void TraceViewer_Remove_Disposes_The_Vm_And_Detaches_The_Ai_Host()
    {
        RunSta(() =>
        {
            var ai = AppShellViewModelTests.NewAiConversationVm();
            var session = Substitute.For<ITraceSessionService>();
            session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
            session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
            var registry = Substitute.For<ITraceSessionRegistry>();
            registry.Sources.Returns(Array.Empty<TraceSource>());
            var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
            var nm = new NmAnalysisService(registry, session, dbc);
            var toolContext = new TraceChatToolContext(session, registry, dbc, nm);
            TraceViewerViewModel? created = null;
            var shellVm = AppShellViewModelTests.NewVm(traceViewerFactory: () =>
            {
                created = new TraceViewerViewModel(
                    session, registry, dbc, NullLogger<TraceViewerViewModel>.Instance,
                    new TraceSessionLibrary(Path.Combine(Path.GetTempPath(), $"tv-{Guid.NewGuid():N}.tmtrace"),
                        NullLogger<TraceSessionLibrary>.Instance),
                    aiConversation: ai, chatToolContext: toolContext);
                return created;
            });
            var shell = NewShell(NewStore(), shellVm);
            try
            {
                ShowShell(shell);
                shellVm.ShowTraceViewerCommand.Execute(null);
                Pump();
                created.Should().NotBeNull();
                toolContext.CurrentTraceViewHost.Should().BeSameAs(created);

                shell.ViewController!.TryClose("traceviewer", _ => true).Should().BeTrue();
                Pump();

                shell.ViewController.StateOf("traceviewer").Should().Be(ViewInstanceState.Removed);
                shellVm.TraceViewer.Should().BeNull();
                created!.IsDisposedForTest.Should().BeTrue();
                toolContext.CurrentTraceViewHost.Should().BeNull();
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void TraceViewer_AppShell_Dispose_Disposes_The_Vm()
    {
        RunSta(() =>
        {
            var shell = NewShellWithRealTraceViewer(NewStore());
            try
            {
                ShowShell(shell);
                var vm = (AppShellViewModel)shell.DataContext;
                vm.ShowTraceViewerCommand.Execute(null);
                Pump();
                var traceViewer = vm.TraceViewer;
                traceViewer.Should().NotBeNull();

                shell.Dispose();

                traceViewer!.IsDisposedForTest.Should().BeTrue(
                    "迁移后不再有窗口 Closed 兜底，应用退出必须释放 transient VM");
                vm.TraceViewer.Should().BeNull();
                shell.Invoking(s => s.Dispose()).Should().NotThrow("Dispose 必须幂等");
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void TraceViewer_Reports_OfflineReadOnly_At_The_Top()
    {
        RunSta(() =>
        {
            var shell = NewShellWithRealTraceViewer(NewStore());
            try
            {
                ShowShell(shell);
                var vm = (AppShellViewModel)shell.DataContext;
                vm.ShowTraceViewerCommand.Execute(null);
                Pump();

                vm.ActiveDataSource.Should().Be(ViewDataSource.OfflineReadOnly);
                vm.MeasurementStatusText.Should().Contain("离线只读");
            }
            finally { shell.Close(); }
        });
    }

    // ---- Task 10：真实壳移动 / 重开 / 失败保留 / 保存 ----

    /// <summary>与 <see cref="TraceViewerViewSeriesChangeTests"/> 同形的工厂。</summary>
    private static TraceChartSeries MakeSeries(string signalKey) => new(
        SignalKey: signalKey,
        DisplayName: signalKey,
        Unit: "",
        Color: new ScottPlot.Color(0, 120, 215),
        Plot: null,
        XValues: Array.Empty<double>(),
        YValues: Array.Empty<double>(),
        MinValue: 0.0,
        MaxValue: 1.0,
        IsFocused: false,
        IsCollapsed: false);

    [Fact]
    public void TraceViewer_Move_Keeps_The_Same_View_And_Chart_State()
    {
        RunSta(() =>
        {
            var shell = NewShellWithRealTraceViewer(NewStore());
            try
            {
                ShowShell(shell);
                var vm = (AppShellViewModel)shell.DataContext;
                vm.ShowTraceViewerCommand.Execute(null);
                Pump();

                var view = shell.DockHost!.GetView("traceviewer");
                var series = vm.TraceViewer!.ChartViewModel.Series;
                var seriesRef = series;

                // 放一条曲线让 WpfPlot 物化，OnChartPlotLoaded 会把它的 Plot
                // 注册到 VM；移动前后必须还是同一个 Plot（缩放/锚线/已绘数据都在其上）。
                series.Add(MakeSeries("sig"));
                WaitUntil(() => vm.TraceViewer.TryGetPlot("sig", out _), 5000);
                vm.TraceViewer.TryGetPlot("sig", out var plotBefore).Should().BeTrue(
                    "前置：曲线加载后视图必须已把 WpfPlot.Plot 注册给 VM");

                shell.DockHost.Detach("traceviewer");
                shell.DockHost.Reattach("traceviewer");
                Pump();

                shell.DockHost.GetView("traceviewer").Should().BeSameAs(view);
                shell.DockHost.GetViewModel("traceviewer").Should().BeSameAs(vm.TraceViewer);
                vm.TraceViewer!.ChartViewModel.Series.Should().BeSameAs(seriesRef,
                    "移动不得重建 Series 集合");

                vm.TraceViewer.TryGetPlot("sig", out var plotAfter).Should().BeTrue(
                    "移动后曲线仍必须登记在 VM 上");
                plotAfter.Should().BeSameAs(plotBefore,
                    "移动不得重建 WpfPlot 的 Plot（会丢用户缩放与已绘数据）");
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void TraceViewer_Remove_Unsubscribes_Series_CollectionChanged()
    {
        RunSta(() =>
        {
            var shell = NewShellWithRealTraceViewer(NewStore());
            try
            {
                ShowShell(shell);
                var vm = (AppShellViewModel)shell.DataContext;
                vm.ShowTraceViewerCommand.Execute(null);
                Pump();

                var view = (TraceViewerView)shell.DockHost!.GetView("traceviewer");
                var series = vm.TraceViewer!.ChartViewModel.Series;

                series.Add(MakeSeries("sig"));
                var baseline = view.SeriesChangedInvocationCountForTest;
                baseline.Should().BeGreaterThan(0, "先证明订阅真的在计数，否则后面的冻结是空转");

                shell.ViewController!.TryClose("traceviewer", _ => true).Should().BeTrue();
                Pump();

                series.Add(MakeSeries("sig2"));
                series.RemoveAt(0);
                series.Clear();

                view.SeriesChangedInvocationCountForTest.Should().Be(baseline,
                    "Remove 后视图不得再收到 Series 变更");
                view.CompletedHandlerCountForTest.Should().Be(0);
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void TraceViewer_Remove_During_Chart_Fill_Stops_Callbacks()
    {
        RunSta(() =>
        {
            var shell = NewShellWithRealTraceViewer(NewStore());
            try
            {
                ShowShell(shell);
                var vm = (AppShellViewModel)shell.DataContext;
                vm.ShowTraceViewerCommand.Execute(null);
                Pump();
                var traceViewer = vm.TraceViewer!;

                var queue = new Queue<Action>();
                traceViewer.FillEngineForTest.DispatchForTest = action =>
                {
                    queue.Enqueue(action);
                    return Task.CompletedTask;
                };
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                traceViewer.FillEngineForTest.BetweenBatchesForTest = () => gate.Task;
                var refresh = 0;
                var frames = Enumerable.Range(0, 2000)
                    .Select(i => new ReplayFrame(
                        Timestamp: i, Id: 0x100, Dlc: 1, Data: new byte[] { 0x01 },
                        Flags: FrameFlags.None))
                    .ToList();
                var signal = new Signal(
                    "S", 0, 8, ByteOrder.LittleEndian, DbcValueType.Unsigned,
                    1.0, 0.0, 0, 255, "", Array.Empty<string>());
                var source = new ProgressiveScatterSource();
                var request = new FillRequest(
                    "sig", frames, signal, source, 1.0)
                {
                    RefreshCallback = () => refresh++,
                };
                traceViewer.StartFillForTest("sig", request);

                // 先证明 Remove 前回调真的会执行一次。
                var deadline = Environment.TickCount64 + 2000;
                while (queue.Count == 0 && Environment.TickCount64 < deadline)
                    Pump();
                queue.Count.Should().BeGreaterThan(0);
                queue.Dequeue().Invoke();
                refresh.Should().Be(1);

                var pointsBeforeRemove = source.Count;
                pointsBeforeRemove.Should().BeGreaterThan(0);

                shell.ViewController!.TryClose("traceviewer", _ => true).Should().BeTrue();
                while (queue.Count > 0) queue.Dequeue().Invoke();
                refresh.Should().Be(1, "Remove 后已排队的刷新不得再回调已移除视图");

                // 放行被 gate 挡住的填充循环；若引擎未被取消，它会继续向已移除
                // 视图的数据源追加点（RefreshCallback 此刻已被置空，只能看数据源）。
                gate.SetResult();
                var settle = Environment.TickCount64 + 500;
                while (Environment.TickCount64 < settle)
                {
                    Pump();
                    Thread.Sleep(5);
                }

                refresh.Should().Be(1);
                source.Count.Should().Be(pointsBeforeRemove,
                    "Remove 后填充引擎必须停止向已移除视图的数据源追加点");
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void TraceViewer_Reopen_Creates_A_Fresh_Vm()
    {
        RunSta(() =>
        {
            // spec §4.2.2：重开必须是新 transient VM，但会话状态（master/filter/
            // watch 列表）仍在单例 session 上，且新 VM 重新注册为 AI 工具宿主。
            var session = Substitute.For<ITraceSessionService>();
            // NSubstitute 的属性 setter 默认不回读；用可变后备字段模拟 service 的
            // 真实状态，才能证明新 VM 读到的是同一份会话状态。
            string? masterSourceId = null;
            var canIdFilter = "";
            session.MasterSourceId.Returns(_ => masterSourceId);
            session.MasterSourceId = Arg.Do<string?>(v => masterSourceId = v);
            session.GlobalCanIdFilter.Returns(_ => canIdFilter);
            session.GlobalCanIdFilter = Arg.Do<string>(v => canIdFilter = v);
            var registry = Substitute.For<ITraceSessionRegistry>();
            var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
            var toolContext = new TraceChatToolContext(
                session, registry, dbc, new NmAnalysisService(registry, session, dbc));
            var shell = NewShellWithRealTraceViewer(
                NewStore(), session: session, registry: registry, dbc: dbc,
                toolContext: toolContext);
            // 会话里必须真有源，MasterSourceId 才会在 RebindMasterFromRegistry 中被保留；
            // 空 registry 的既定行为是把 master 清空。
            registry.Sources.Returns(new[]
            {
                new TraceSource("src-master", "Master", "master.asc",
                    new ScottPlot.Color(), new ScottPlot.LineStyle()),
            });
            registry.GetService("src-master").Returns(Substitute.For<ITraceViewerService>());
            try
            {
                ShowShell(shell);
                var vm = (AppShellViewModel)shell.DataContext;
                vm.ShowTraceViewerCommand.Execute(null);
                Pump();
                var first = vm.TraceViewer!;

                first.MasterSourceId = "src-master";
                first.CanIdFilter = "0x1AB";
                first.WatchedSignals.Add(
                    new WatchedSignalRow("0x100", "Engine", "Rpm", "rpm"));
                toolContext.CurrentTraceViewHost.Should().BeSameAs(first);

                shell.ViewController!.TryClose("traceviewer", _ => true).Should().BeTrue();
                Pump();
                first.IsDisposedForTest.Should().BeTrue();
                toolContext.CurrentTraceViewHost.Should().BeNull(
                    "关闭后必须注销旧 VM 的宿主身份");

                vm.ShowTraceViewerCommand.Execute(null);
                Pump();

                vm.TraceViewer.Should().NotBeSameAs(first, "重开必须得到新 transient VM");
                vm.TraceViewer!.IsDisposedForTest.Should().BeFalse();

                // 会话状态属于单例 service：新 VM 必须看到同一份，而不是全新空会话。
                vm.TraceViewer.MasterSourceId.Should().Be("src-master");
                vm.TraceViewer.CanIdFilter.Should().Be("0x1AB");
                vm.TraceViewer.WatchedSignals.Should().BeSameAs(session.WatchedSignals,
                    "watch 列表必须来自同一 session 实例");
                vm.TraceViewer.WatchedSignals.Should().ContainSingle(
                    r => r.SignalName == "Rpm" && r.CanIdHex == "0x100");

                toolContext.CurrentTraceViewHost.Should().BeSameAs(vm.TraceViewer,
                    "新 VM 必须重新 Attach 为 AI 工具宿主");
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void TraceViewer_Remove_Drops_Queued_Fit_Callback()
    {
        RunSta(() =>
        {
            var shell = NewShellWithRealTraceViewer(NewStore());
            try
            {
                ShowShell(shell);
                var vm = (AppShellViewModel)shell.DataContext;
                vm.ShowTraceViewerCommand.Execute(null);
                Pump();
                var view = (TraceViewerView)shell.DockHost!.GetView("traceviewer");

                var queue = new Queue<Action>();
                view.UiDispatchForTest = action =>
                {
                    queue.Enqueue(action);
                    return Task.CompletedTask;
                };
                var fitCalls = 0;
                view.QueueGuardedActionForTest(() => fitCalls++);
                queue.Count.Should().Be(1);

                // 正面对照：Remove 之前入队的动作必须真的能执行，否则后面的
                // 「不执行」只是调度器没跑，不是 _disposed 守卫生效。
                queue.Dequeue().Invoke();
                fitCalls.Should().Be(1, "正面对照：Remove 前入队的拟合动作必须执行");

                view.QueueGuardedActionForTest(() => fitCalls++);
                queue.Count.Should().Be(1);

                shell.ViewController!.TryClose("traceviewer", _ => true).Should().BeTrue();
                while (queue.Count > 0) queue.Dequeue().Invoke();

                fitCalls.Should().Be(1, "Remove 后已排队的拟合回调必须被 _disposed 守卫拦下");
            }
            finally { shell.Close(); }
        });
    }

    // ---- Task 10：双失败保留真实内容与关闭失败上报 ----

    [Fact]
    public void TraceViewer_Double_Failure_Keeps_Real_Content()
    {
        RunSta(() =>
        {
            var session = Substitute.For<ITraceSessionService>();
            session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
            session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
            var registry = Substitute.For<ITraceSessionRegistry>();
            registry.Sources.Returns(Array.Empty<TraceSource>());
            var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
            // 工厂调用计数：重试路径只允许做「清理性关闭」，不得再建第二个 VM。
            var factoryCalls = 0;
            var shell = NewShellWithRealTraceViewer(
                NewStore(), session: session, registry: registry, dbc: dbc,
                traceViewerFactory: () =>
                {
                    factoryCalls++;
                    return new TraceViewerViewModel(
                        session, registry, dbc, NullLogger<TraceViewerViewModel>.Instance,
                        new TraceSessionLibrary(
                            Path.Combine(Path.GetTempPath(), $"tv-{Guid.NewGuid():N}.tmtrace"),
                            NullLogger<TraceSessionLibrary>.Instance));
                });
            try
            {
                ShowShell(shell);
                var vm = (AppShellViewModel)shell.DataContext;
                var host = (AvalonDockWorkspaceHost)shell.DockHost!;

                // 首次物化：Detach 失败；回滚 Close 也失败 → ContentRetained。
                host.FloatFailureForTest = _ => throw new InvalidOperationException("float boom");
                host.DetachContentFailureForTest = _ => throw new InvalidOperationException("close boom");

                vm.ShowTraceViewerCommand.Execute(null);
                Pump();
                factoryCalls.Should().Be(1, "首次物化只允许调用一次工厂");

                shell.ViewController!.StateOf("traceviewer").Should().Be(ViewInstanceState.Failed);
                shell.ViewController.FailureLeavesContentAttached("traceviewer").Should().BeTrue();
                vm.StatusMessage.Should().Contain("加载失败");

                var anchorable = FindAnchorable(shell.MainDock, "traceviewer");
                anchorable!.Content.Should().BeOfType<TraceViewerView>(
                    "内容仍存活时不得替换成失败占位，否则重试也无法恢复真实视图");
                vm.TraceViewer.Should().NotBeNull("ContentRetained 时不得释放当前 VM");

                // 重试只做清理性关闭：不得再调工厂/Attach。
                var factoryVm = vm.TraceViewer;
                vm.ShowTraceViewerCommand.Execute(null);
                Pump();
                factoryCalls.Should().Be(1, "重试只做清理性关闭：不得再次调用视图工厂");
                vm.TraceViewer.Should().BeSameAs(factoryVm);
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void TraceViewer_Close_ContentRetained_Reports_Failure()
    {
        RunSta(() =>
        {
            var shell = NewShellWithRealTraceViewer(NewStore());
            try
            {
                ShowShell(shell);
                var vm = (AppShellViewModel)shell.DataContext;
                vm.ShowTraceViewerCommand.Execute(null);
                Pump();

                var host = (AvalonDockWorkspaceHost)shell.DockHost!;
                host.DetachContentFailureForTest = _ => throw new InvalidOperationException("close boom");
                host.PaneCleanupFailureForTest = _ => throw new InvalidOperationException("close boom");

                vm.CloseActiveViewCommand.Execute(null);
                Pump();

                vm.StatusMessage.Should().Contain("关闭视图失败");
                var anchorable = FindAnchorable(shell.MainDock, "traceviewer");
                anchorable.Content.Should().BeOfType<TraceViewerView>();
                vm.TraceViewer.Should().NotBeNull("内容仍保留时 VM 不得被释放");
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void Close_False_Does_Not_Run_Success_Path()
    {
        RunSta(() =>
        {
            var shell = NewShellWithRealTraceViewer(NewStore());
            try
            {
                ShowShell(shell);
                var vm = (AppShellViewModel)shell.DataContext;

                // 1) 关闭当前视图：失败时不得清骨架/写成功镜像，只写状态栏。
                vm.ShowTraceViewerCommand.Execute(null);
                Pump();
                var host = (AvalonDockWorkspaceHost)shell.DockHost!;
                host.DetachContentFailureForTest = _ => throw new InvalidOperationException("boom");
                vm.CloseActiveViewCommand.Execute(null);
                Pump();
                vm.StatusMessage.Should().Contain("关闭视图失败");
                vm.TraceViewer.Should().NotBeNull();

                // 2) 浮动窗 X：同一失败路径走 RaiseFloatingCloseForTest，仍不得释放 VM。
                shell.RaiseFloatingCloseForTest("traceviewer");
                Pump();
                vm.StatusMessage.Should().Contain("关闭浮动视图失败");
                vm.TraceViewer.Should().NotBeNull();

                // 3) 移除 Trace 实例：Close 失败时不得清 ActiveTraceInstanceId。
                var activeTraceId = "trace";
                var traceVm = (TraceViewModel)shell.DockHost!.GetViewModel(activeTraceId);
                shell.SetActiveTraceInstanceForTest(activeTraceId, traceVm);
                host.DetachContentFailureForTest = _ => throw new InvalidOperationException("boom");
                shell.RemoveActiveTraceInstance();
                Pump();
                vm.ActiveTraceInstanceId.Should().Be(activeTraceId,
                    "关闭失败不是成功移除，不得清空活动实例");
                vm.StatusMessage.Should().Contain("移除追踪实例失败");
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void TraceViewer_SaveSession_Uses_The_Materialized_View_Vm()
    {
        RunSta(() =>
        {
            var savePath = Path.Combine(Path.GetTempPath(), $"tv-save-{Guid.NewGuid():N}.tmtrace");
            var dialogs = Substitute.For<IFileDialogService>();
            dialogs.ShowSaveDialog(default!, default, default).ReturnsForAnyArgs(savePath);
            var shell = NewShellWithRealTraceViewer(NewStore(), dialogs);
            var shellVm = (AppShellViewModel)shell.DataContext;

            // 真实壳的菜单绑定了 SaveSessionCommand；命令完成时 Toolkit 会从
            // 完成线程直接 RaiseCanExecuteChanged，WPF MenuItem 校验线程归属。
            // 必须安装 DispatcherSynchronizationContext，让 ConfigureAwait(true)
            // 的续体回到这条 STA/Dispatcher 线程（生产环境的 WPF 消息循环等价物）。
            void SaveOnDispatcher()
            {
                var previousContext = SynchronizationContext.Current;
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                try
                {
                    var save = shellVm.SaveSessionCommand.ExecuteAsync(null);
                    var frame = new DispatcherFrame();
                    save.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
                    Dispatcher.PushFrame(frame);
                    save.GetAwaiter().GetResult();
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(previousContext);
                }
            }

            try
            {
                ShowShell(shell);
                shellVm.ShowTraceViewerCommand.Execute(null);
                Pump();

                SaveOnDispatcher();
                File.Exists(savePath).Should().BeTrue("视图已物化时保存必须写出 .tmtrace");

                // spec §4.2.2：隐藏态同样可保存。删掉第一次产物，隐藏后必须重新写出。
                File.Delete(savePath);
                shell.ViewController!.SetVisible("traceviewer", visible: false);
                Pump();
                shell.ViewController.StateOf("traceviewer").Should().Be(ViewInstanceState.Hidden);
                shellVm.TraceViewerUsable.Should().BeTrue("Hidden 是可用状态，必须允许保存");

                SaveOnDispatcher();
                File.Exists(savePath).Should().BeTrue("隐藏态保存也必须写出 .tmtrace");
            }
            finally
            {
                shell.Close();
                try { File.Delete(savePath); } catch { }
            }
        });
    }

    // ---- 第 8 批：启动恢复的活动 anchor（Task 8 候选循环）----

    /// <summary>
    /// 保存的停靠快照：traceviewer 在主区域标签组里且是活动项，DBC 同组排第二。
    /// 活动锚点必须在 DBC 之前被恢复，否则「先按 SelectedMainTabIndex 激活」的
    /// 旧路径会抢走主区域。
    /// </summary>
    private static string TraceViewerActiveAnchorJson()
    {
        var model = new DockModel();
        model.ReplaceRoot(new DockTabs(["traceviewer", "dbc"], ActiveIndex: 0));
        return model.Serialize();
    }

    [Fact]
    public void TraceViewer_Restore_With_Active_Docked_View_Materializes_It()
    {
        RunSta(() =>
        {
            var store = NewStore();
            store.Set(new LayoutStateDto(
                RightPanelWidth: 300,
                SelectedMainTabIndex: 1, // 指向 DBC：不得先物化它
                SelectedRightTabIndex: 0,
                DockLayoutJson: TraceViewerActiveAnchorJson()));
            var shell = NewShellWithRealTraceViewer(store);
            // 宿主 Activate 开头会无条件回调该接缝（本身不抛错），用它记录真实激活顺序。
            var activated = new List<string>();
            shell.DockHostInitializedForTest = host => host.ActivateFailureForTest = activated.Add;
            try
            {
                ShowShell(shell);

                activated.Should().NotBeEmpty("前置：恢复过程中必须有视图被激活");
                activated[0].Should().Be("traceviewer",
                    "活动 anchor 必须是恢复后第一个被激活的视图，不能被 SelectedMainTabIndex 抢占");

                var vm = (AppShellViewModel)shell.DataContext;
                shell.ViewController!.StateOf("traceviewer").Should().Be(ViewInstanceState.Visible,
                    "活动 anchor 必须真正物化，不能只因为它 Visible/Hidden 就『保持』");
                vm.TraceViewer.Should().NotBeNull();
                shell.ViewController.StateOf("dbc").Should().Be(ViewInstanceState.NotCreated,
                    "活动 anchor 成功后不得再物化 SelectedMainTabIndex 指向的视图");
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void TraceViewer_Restore_With_Unrecoverable_Active_Skeleton_Falls_Back()
    {
        RunSta(() =>
        {
            var registry = new WorkspaceViewRegistry();
            registry.Register(new ViewDescriptor(
                "traceviewer", "追踪查看器", WorkspaceDockLayoutBuilder.MainCategory,
                ViewCapability.Offline | ViewCapability.ReadOnly,
                ViewInstancePolicy.Single, DefaultPlacement.Floating,
                _ => throw new InvalidOperationException("boom"), MenuOrder: 48));
            registry.Register(new ViewDescriptor(
                "dbc", "DBC", WorkspaceDockLayoutBuilder.MainCategory,
                ViewCapability.Offline | ViewCapability.ReadOnly,
                ViewInstancePolicy.Single, DefaultPlacement.Docked,
                _ => new ViewInstance(new Border(), new object()), MenuOrder: 20));

            var store = NewStore();
            store.Set(new LayoutStateDto(
                RightPanelWidth: 300,
                SelectedMainTabIndex: 1,
                SelectedRightTabIndex: 0,
                DockLayoutJson: TraceViewerActiveAnchorJson()));
            var shell = NewShell(store);
            shell.TestViewRegistry = registry;
            try
            {
                ShowShell(shell);

                shell.ViewController!.FailureReasonOf("traceviewer").Should().NotBeNull(
                    "失败原因必须可读，不能只停在一个空状态上");
                shell.ViewController.StateOf("dbc").Should().Be(ViewInstanceState.Visible,
                    "活动骨架失败后必须落到下一个可物化主视图，主区域不得空白");
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void TraceViewer_Restore_When_Activate_Throws_Falls_Back()
    {
        RunSta(() =>
        {
            var store = NewStore();
            store.Set(new LayoutStateDto(
                RightPanelWidth: 300,
                SelectedMainTabIndex: 1, // 第二候选：DBC
                SelectedRightTabIndex: 0,
                DockLayoutJson: TraceViewerActiveAnchorJson()));
            var shell = NewShellWithRealTraceViewer(store);
            var calls = new List<string>();
            shell.DockHostInitializedForTest = host =>
            {
                host.ActivateFailureForTest = id =>
                {
                    calls.Add(id);
                    host.ActivateFailureForTest = null;
                    throw new InvalidOperationException("activate boom");
                };
            };
            try
            {
                ShowShell(shell);

                calls.Should().StartWith(["traceviewer"],
                    "第一候选必须真的 Materialize/Attach 并尝试 Activate 一次");
                shell.DockHost!.GetView("traceviewer").Should().BeOfType<TraceViewerView>(
                    "第一候选必须真的被挂载后才尝试 Activate；激活抛错不得回滚已挂载的真实视图");
                shell.ViewController!.StateOf("traceviewer").Should().Be(ViewInstanceState.Visible,
                    "Activate 抛错不改控制器状态；正因如此不能用 Visible 短路");
                shell.ViewController.StateOf("dbc").Should().Be(ViewInstanceState.Visible,
                    "Activate 抛错后必须继续候选，不得因状态仍是 Visible 而提前返回");
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void TraceViewer_Restore_With_Active_Skeleton_Does_Not_Reuse_Failed_Candidate()
    {
        RunSta(() =>
        {
            var factoryCalls = 0;
            var store = NewStore();
            store.Set(new LayoutStateDto(
                RightPanelWidth: 300,
                SelectedMainTabIndex: 1,
                SelectedRightTabIndex: 0,
                DockLayoutJson: TraceViewerActiveAnchorJson()));
            var shell = NewShellWithRealTraceViewer(store, traceViewerFactory: () =>
            {
                factoryCalls++;
                throw new InvalidOperationException("factory boom");
            });
            try
            {
                ShowShell(shell);

                factoryCalls.Should().Be(1, "Failed 候选只允许尝试一次");
                shell.ViewController!.StateOf("traceviewer").Should().Be(ViewInstanceState.Failed);
                shell.ViewController.StateOf("dbc").Should().Be(ViewInstanceState.Visible,
                    "FirstVisibleMainViewId/候选查询必须跳过 Failed，落到下一个可物化主视图");
            }
            finally { shell.Close(); }
        });
    }

    /// <summary>
    /// 多实例恢复夹具：快照里只有 <c>trace#2</c>（用户移除过基础实例），
    /// 且它是活动 anchor。类型 ID <c>trace</c> 会解析回同一个 trace#2，
    /// 用来验证候选去重必须按解析后的实例 ID 而不是原始候选字符串。
    /// </summary>
    private static string SecondaryTraceActiveAnchorJson()
    {
        var model = new DockModel();
        model.ReplaceRoot(new DockTabs(["trace#2", "dbc"], ActiveIndex: 0));
        return model.Serialize();
    }

    private static string SecondaryTraceOnlyTypeMap() => InstanceTypeMap.Serialize(new[]
    {
        new InstanceAllocation("trace#2", "trace", 2),
        new InstanceAllocation("dbc", "dbc", 1),
    });

    [Fact]
    public void TraceViewer_Restore_With_Failed_Multi_Instance_Anchor_Does_Not_Retry_Via_Type()
    {
        RunSta(() =>
        {
            var factoryCalls = new List<string>();
            var registry = new WorkspaceViewRegistry();
            registry.Register(new ViewDescriptor(
                "trace", "追踪", WorkspaceDockLayoutBuilder.MainCategory,
                ViewCapability.Online | ViewCapability.ReadOnly,
                ViewInstancePolicy.Multiple, DefaultPlacement.Docked,
                id =>
                {
                    factoryCalls.Add(id);
                    if (id == "trace#2") throw new InvalidOperationException("trace#2 boom");
                    return new ViewInstance(new Border(), new object());
                },
                MenuOrder: 10));
            registry.Register(new ViewDescriptor(
                "dbc", "DBC", WorkspaceDockLayoutBuilder.MainCategory,
                ViewCapability.Offline | ViewCapability.ReadOnly,
                ViewInstancePolicy.Single, DefaultPlacement.Docked,
                _ => new ViewInstance(new Border(), new object()), MenuOrder: 20));

            var store = NewStore();
            store.Set(new LayoutStateDto(
                RightPanelWidth: 300,
                SelectedMainTabIndex: 0, // 类型 ID "trace"：解析后仍是 trace#2，不得重试
                SelectedRightTabIndex: 0,
                DockLayoutJson: SecondaryTraceActiveAnchorJson(),
                InstanceTypes: SecondaryTraceOnlyTypeMap()));
            var shell = NewShell(store);
            shell.TestViewRegistry = registry;
            try
            {
                ShowShell(shell);

                factoryCalls.Should().Equal(["trace#2"],
                    "类型候选 trace 解析回 trace#2 后必须被排除集挡住，不得二次调用工厂");
                shell.ViewController!.StateOf("trace#2").Should().Be(ViewInstanceState.Failed);
                shell.ViewController.StateOf("trace").Should().Be(ViewInstanceState.NotCreated,
                    "没有基础 trace 实例时不得凭空物化一个");
                shell.ViewController.StateOf("dbc").Should().Be(ViewInstanceState.Visible,
                    "被拒绝的多实例 anchor 之后必须落到下一个可物化主视图");
            }
            finally { shell.Close(); }
        });
    }

    // ---- 4e-4：UDS 离线报告的源生命周期 ----
    private static UdsLogAnalysisViewModel NewLogAnalysis()
        => new(
            Substitute.For<IUdsOfflineTraceLoader>(),
            new UdsOfflineAnalyzer(),
            AppShellViewModelTests.NewAiConversationVm(),
            Substitute.For<IFileDialogService>(),
            Substitute.For<IUdsExportPrompt>(),
            new DidDatabase(userJsonPath: null),
            new RoutineDatabase(userJsonPath: null),
            new OdxImportViewModel(Substitute.For<IOdxImportService>()));

    private static PeakCan.Host.Core.Analysis.Uds.UdsOfflineReport Report(string sourceId)
        => UdsOfflineFixtures.Report() with { SourceId = sourceId };

    [Fact]
    public void Replacing_The_Offline_Report_Marks_The_Old_Source_Unresolved()
    {
        RunSta(() =>
        {
            var logAnalysis = NewLogAnalysis();
            // 初始已有报告：壳初始化时只记录，不得无条件标失效。
            logAnalysis.Report = Report(UdsOfflineFixtures.FingerprintA);
            var shellVm = AppShellViewModelTests.NewVm(
                udsVm: AppShellViewModelTests.NewUdsVmForTests(logAnalysis));
            var shell = NewShell(NewStore(), shellVm, udsLogAnalysis: logAnalysis);
            try
            {
                ShowShell(shell);
                shell.WorkspaceContext!.Unresolved.Should().BeEmpty(
                    "初始已有报告不是「刚被替换」");

                logAnalysis.Report = Report(UdsOfflineFixtures.FingerprintB);

                shell.WorkspaceContext.Unresolved.Should().Contain(UdsOfflineFixtures.FingerprintA);
                shell.WorkspaceContext.Unresolved.Should().NotContain(UdsOfflineFixtures.FingerprintB);
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void Dispose_Stops_Tracking_Offline_Sources()
    {
        RunSta(() =>
        {
            var logAnalysis = NewLogAnalysis();
            var shellVm = AppShellViewModelTests.NewVm(
                udsVm: AppShellViewModelTests.NewUdsVmForTests(logAnalysis));
            var shell = NewShell(NewStore(), shellVm, udsLogAnalysis: logAnalysis);
            try
            {
                ShowShell(shell);
                logAnalysis.Report = Report(UdsOfflineFixtures.FingerprintA);

                var oldContext = shell.WorkspaceContext!;
                var events = new List<string>();
                oldContext.UnresolvedChanged += events.Add;

                shell.Dispose();
                // 漏退订时，tracker 会把旧 context 的 A 标成 unresolved——断言必须看集合，
                // 不能只看「不抛」。
                logAnalysis.Report = Report(UdsOfflineFixtures.FingerprintB);

                oldContext.Unresolved.Should().NotContain(UdsOfflineFixtures.FingerprintA);
                events.Should().BeEmpty();
                shell.Invoking(s => s.Dispose()).Should().NotThrow("Dispose 必须幂等");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void Closing_A_Non_Last_Uds_View_Does_Not_Mark_The_Offline_Source_Unresolved()
    {
        RunSta(() =>
        {
            var logAnalysis = NewLogAnalysis();
            var shellVm = AppShellViewModelTests.NewVm(
                udsVm: AppShellViewModelTests.NewUdsVmForTests(logAnalysis));
            var shell = NewShell(NewStore(), shellVm, udsLogAnalysis: logAnalysis);
            try
            {
                ShowShell(shell);
                logAnalysis.Report = Report(UdsOfflineFixtures.FingerprintA);
                ((IViewPresenter)shell).TryPresent("uds.did").Should().BeTrue();
                ((IViewPresenter)shell).TryPresent("uds.logAnalysis").Should().BeTrue();

                shell.ViewController!.TryClose("uds.did", _ => true).Should().BeTrue();

                shell.WorkspaceContext!.Unresolved.Should().NotContain(UdsOfflineFixtures.FingerprintA,
                    "还有别的 UDS 视图存活，报告源没有卸载");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void Closing_The_Last_Uds_View_Marks_The_Offline_Source_Unresolved()
    {
        RunSta(() =>
        {
            var logAnalysis = NewLogAnalysis();
            var shellVm = AppShellViewModelTests.NewVm(
                udsVm: AppShellViewModelTests.NewUdsVmForTests(logAnalysis));
            var shell = NewShell(NewStore(), shellVm, udsLogAnalysis: logAnalysis);
            try
            {
                ShowShell(shell);
                logAnalysis.Report = Report(UdsOfflineFixtures.FingerprintA);
                ((IViewPresenter)shell).TryPresent("uds.did").Should().BeTrue();
                ((IViewPresenter)shell).TryPresent("uds.logAnalysis").Should().BeTrue();

                shell.ViewController!.TryClose("uds.did", _ => true).Should().BeTrue();
                shell.ViewController.TryClose("uds.logAnalysis", _ => true).Should().BeTrue();

                shell.WorkspaceContext!.Unresolved.Should().Contain(UdsOfflineFixtures.FingerprintA,
                    "最后一个 UDS 视图移除才是真正的关闭");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    // ---- 9d：组合根接线（发布器 + 定位器）----
    // CA1861：证据索引数组在多次构造中参数相同，用静态字段避免重复分配。
    private static readonly int[] RequestEvidenceIndexes = { 0 };
    private static readonly int[] ResponseEvidenceIndexes = { 1 };

    private static UdsOfflineReport OfflineReportWithOneTransaction()
    {
        var request = new UdsOfflinePdu(UdsDirectionRole.Request, new byte[] { 0x10, 0x01 },
            0.1, 0.1, 0, 0, RequestEvidenceIndexes, false, true, Array.Empty<string>());
        var response = new UdsOfflinePdu(UdsDirectionRole.Response, new byte[] { 0x50, 0x01 },
            0.2, 0.2, 1, 1, ResponseEvidenceIndexes, false, true, Array.Empty<string>());
        var transaction = new UdsOfflineTransaction(request, new[] { response },
            UdsFinalKind.Positive, 0, null, false, false, false, Array.Empty<string>()) { Index = 1 };

        return UdsOfflineFixtures.Report() with
        {
            SourceId = UdsOfflineFixtures.FingerprintA,
            Transactions = new[] { transaction },
            Evidence = new[]
            {
                new UdsFrameEvidence(0, 0.1, 1, 0x7E0, false, true,
                    UdsFrameClass.MatchedDiagnostic, null, "SingleFrame", 3, new byte[] { 0x02, 0x10, 0x01 }),
                new UdsFrameEvidence(1, 0.2, 1, 0x7E8, false, false,
                    UdsFrameClass.MatchedDiagnostic, null, "SingleFrame", 3, new byte[] { 0x02, 0x50, 0x01 }),
            },
        };
    }

    private static EvidenceRef OfflineEvidenceFor(UdsOfflineReport report, UdsOfflineTransaction tx)
    {
        var c = UdsOfflineEvidence.CoordinateOf(report, tx)!.Value;
        return new EvidenceRef(report.SourceId, c.ChannelHandle, c.TimestampMicroseconds,
            UdsOfflineEvidence.ViewInstanceId,
            FrameIdRaw: c.FrameIdRaw, FrameIsExtended: c.IsExtended,
            Origin: EvidenceOrigin.UdsOffline, TransactionIndex: tx.Index);
    }

    [Fact]
    public void Shell_Publishes_And_Locates_Offline_Selection_Through_Production_Wiring()
    {
        RunSta(() =>
        {
            var logAnalysis = NewLogAnalysis();
            var report = OfflineReportWithOneTransaction();
            logAnalysis.Report = report;
            var shellVm = AppShellViewModelTests.NewVm(
                udsVm: AppShellViewModelTests.NewUdsVmForTests(logAnalysis));
            var shell = NewShell(NewStore(), shellVm, udsLogAnalysis: logAnalysis);
            try
            {
                ShowShell(shell);
                logAnalysis.Presenter = shell;   // 生产组合根在构造期回设；测试壳没有该流程
                var context = shell.WorkspaceContext!;
                var tx = report.Transactions[0];

                logAnalysis.SelectedTransaction = tx;
                context.SelectedEvidence.Should().NotBeNull("选中必须经生产接线发布");
                context.SelectedEvidence!.Origin.Should().Be(EvidenceOrigin.UdsOffline);
                context.SelectedEvidence.TransactionIndex.Should().Be(tx.Index);

                context.ClearSelectedEvidence();
                logAnalysis.SelectedTransaction.Should().BeNull("清空联动：离线页不得残留高亮");

                context.PublishUdsEvidence(OfflineEvidenceFor(report, tx));
                logAnalysis.SelectedTransaction.Should().BeSameAs(tx,
                    "定位器必须经壳把事务选回来并激活 uds.logAnalysis");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void Shell_Disposed_OfflinePublisher_Stops_Publishing()
    {
        RunSta(() =>
        {
            var logAnalysis = NewLogAnalysis();
            var report = OfflineReportWithOneTransaction();
            logAnalysis.Report = report;
            var shellVm = AppShellViewModelTests.NewVm(
                udsVm: AppShellViewModelTests.NewUdsVmForTests(logAnalysis));
            var shell = NewShell(NewStore(), shellVm, udsLogAnalysis: logAnalysis);
            ShowShell(shell);
            var context = shell.WorkspaceContext!;

            shell.Close();
            logAnalysis.SelectedTransaction = report.Transactions[0];

            context.SelectedEvidence.Should().BeNull("壳释放后发布者必须退订");
        });
    }

    [Fact]
    public void View_Menu_Groups_Are_Populated_After_Dock_Init()
    {
        RunSta(() =>
        {
            var shell = NewShell(NewStore());
            try
            {
                ShowShell(shell);
                var vm = (AppShellViewModel)shell.DataContext;

                vm.ViewMenuGroups.Should().NotBeEmpty(
                    "目录在 dock 初始化后必须写入菜单分组，否则「视图」菜单静默为空");
                vm.ViewMenuGroups.SelectMany(g => g.Views)
                    .Select(d => d.ViewTypeId)
                    .Should().Contain("trace");
            }
            finally { shell.Close(); }
        });
    }

    internal static void ShowShell(AppShell shell)
    {
        // 测试窗口一律移出屏幕且不抢焦点：这些用例只需要 WPF 的 Loaded/布局生命周期，
        // 真实窗口弹到桌面上会打断用户的其他工作。
        shell.ShowActivated = false;
        shell.ShowInTaskbar = false;
        shell.WindowStartupLocation = WindowStartupLocation.Manual;
        shell.Left = -32000;
        shell.Top = -32000;
        // 浮动窗是独立顶层窗口，单独移出屏幕；否则测试期间会弹到用户桌面。
        shell.MainDock.LayoutFloatingWindowControlCreated -= HideTestFloatingWindow;
        shell.MainDock.LayoutFloatingWindowControlCreated += HideTestFloatingWindow;
        Application.Current!.MainWindow = shell;
        shell.Show();
        Pump();
    }

    private static void HideTestFloatingWindow(
        object? sender, LayoutFloatingWindowControlCreatedEventArgs e)
    {
        e.LayoutFloatingWindowControl.ShowActivated = false;
        e.LayoutFloatingWindowControl.ShowInTaskbar = false;
        e.LayoutFloatingWindowControl.WindowStartupLocation = WindowStartupLocation.Manual;
        e.LayoutFloatingWindowControl.Left = -32000;
        e.LayoutFloatingWindowControl.Top = -32000;
    }

    private static IReadOnlyList<string> DockedIds(AppShell shell)
        => shell.MainDock.Layout!.Descendents()
            .OfType<LayoutAnchorable>()
            .Select(a => a.ContentId!)
            .ToList();

    // ---- 2c：新建 / 移除入口（§3.1 / §3.6 / §9.1#19）----

    private static CanFrame Frame(uint id)
        => new(new CanId(id, FrameFormat.Standard), new byte[] { 0x01 },
               FrameFlags.None, new ChannelId(0x51),
               Timestamp.FromMicroseconds(1_000_000UL));

    private static List<string> TraceIds(AppShell shell)
        => DockedIds(shell)
            .Where(id => id == "trace" || id.StartsWith("trace#", StringComparison.Ordinal))
            .ToList();

    /// <summary>
    /// 2c §3.1 / §9.2#5：可以从菜单再开一个 Trace；第 5 个被拒绝并给出可读原因。
    /// </summary>
    [Fact]
    public void Adding_Trace_Instances_Stops_At_The_Limit_With_A_Readable_Reason()
    {
        RunSta(() =>
        {
            var shell = NewShell(NewStore());
            try
            {
                ShowShell(shell);

                for (var i = 0; i < 3; i++) shell.AddTraceInstanceForTest();

                TraceIds(shell).Should().HaveCount(4,
                    "默认骨架里已有一个 trace，再加三个正好到上限");

                shell.AddTraceInstanceForTest();

                TraceIds(shell).Should().HaveCount(4, "第 5 个必须被拒绝");
                (shell.DataContext as AppShellViewModel)!.StatusMessage
                    .Should().Contain("4", "拒绝原因必须能直接显示给用户（§3.1 不得静默忽略）");
            }
            finally { shell.Close(); }
        });
    }

    /// <summary>2c §9.1#19：两个实例的过滤互不影响。</summary>
    [Fact]
    public void Two_Instances_Keep_Independent_Filters()
    {
        RunSta(() =>
        {
            var shell = NewShell(NewStore());
            try
            {
                ShowShell(shell);
                shell.AddTraceInstanceForTest();

                var a = (TraceViewModel)shell.DockHost!.GetViewModel("trace");
                var b = (TraceViewModel)shell.DockHost!.GetViewModel("trace#2");
                a.Should().NotBeSameAs(b, "每个实例必须有自己的 VM 与行缓冲");

                a.AppendBatchCore(new[] { Frame(0x100), Frame(0x200) });
                b.AppendBatchCore(new[] { Frame(0x100), Frame(0x200) });

                // ShowOnlyThisId → TryRebuildSpec → ApplyActiveSpec 内同步 Refresh()，
                // 断言前无需 pump（2b 已用探针证明 Refresh 是同步的）。
                a.ShowOnlyThisIdCommand.Execute(a.Entries[0]);

                a.EntriesView.Count.Should().Be(1);
                b.EntriesView.Count.Should().Be(2, "实例 B 的过滤不得被 A 影响（§9.1#19）");
            }
            finally { shell.Close(); }
        });
    }

    /// <summary>
    /// 2c §9.2#5 的进程内版本：移除其中一个实例后，另一个的行缓冲与过滤原封不动。
    /// </summary>
    [Fact]
    public void Removing_One_Instance_Leaves_The_Other_Untouched()
    {
        RunSta(() =>
        {
            var shell = NewShell(NewStore());
            try
            {
                ShowShell(shell);
                shell.AddTraceInstanceForTest();

                var a = (TraceViewModel)shell.DockHost!.GetViewModel("trace");
                var b = (TraceViewModel)shell.DockHost!.GetViewModel("trace#2");
                a.AppendBatchCore(new[] { Frame(0x100), Frame(0x200) });
                b.AppendBatchCore(new[] { Frame(0x100), Frame(0x200) });
                b.ShowOnlyThisIdCommand.Execute(b.Entries[0]);
                b.EntriesView.Count.Should().Be(1);

                shell.SetActiveTraceInstanceForTest("trace#2", b);
                shell.RemoveActiveTraceInstance();

                TraceIds(shell).Should().Equal("trace");
                a.Entries.Should().HaveCount(2, "另一个实例的行缓冲不得被清空");
                a.EntriesView.Count.Should().Be(2, "另一个实例的过滤不得被重置");
            }
            finally { shell.Close(); }
        });
    }

    /// <summary>
    /// §9.1#24：移除 <c>trace#2</c> 后必须从扇出中枢注销。
    /// <para>
    /// 上面那条「另一个实例不受影响」只断言幸存者，看不出被移除的实例还在不在收帧——
    /// 实测就漏了：<c>CompleteRemoval</c> 先 <c>_allocator.Release</c> 再发
    /// <c>ViewInstanceRemoved</c>，壳里的 <c>ResolveTypeId("trace#2")</c> 因此返回 null，
    /// 整个清理分支被跳过。旧实例继续每 200 ms 收一批帧，直到会话结束。
    /// </para>
    /// </summary>
    [Fact]
    public void Removing_An_Instance_Unregisters_It_From_The_FanOut()
    {
        RunSta(() =>
        {
            var shell = NewShell(NewStore());
            try
            {
                ShowShell(shell);
                shell.AddTraceInstanceForTest();

                var b = (TraceViewModel)shell.DockHost!.GetViewModel("trace#2");
                shell.TraceInstanceHub!.Instances.Should().Contain(b,
                    "前置：新建后 trace#2 必须在扇出中枢里");

                shell.SetActiveTraceInstanceForTest("trace#2", b);
                shell.RemoveActiveTraceInstance();

                shell.TraceInstanceHub!.Instances.Should().NotContain(b,
                    "移除后必须注销帧接收，否则旧实例继续收帧、继续占内存（§3.6）");
            }
            finally { shell.Close(); }
        });
    }

    /// <summary>
    /// 2c §3.9：恢复出来的 <c>trace#2</c> 首次点开时也要接上发布者。
    /// <para>
    /// 恢复路径只登记「实例 → 类型」映射，不建 VM；VM 是在首次激活时由工厂建的。
    /// 而 <c>EnsureInstanceWiring</c> 原先只挂在「新建」路径上，恢复出来的实例点开后
    /// 没有发布者——在 <c>trace#2</c> 里选中一帧不会向共享上下文广播，
    /// 2b 的 Trace→Signal 定位对这个实例静默不存在。
    /// </para>
    /// </summary>
    // ---- 4e-2：Hidden 视图的恢复路径 ----

    /// <summary>
    /// 子 spec `2026-12-02-workspace-ai-hidden-restore-design.md` §2.1：
    /// 快照里**没有** <c>ai</c> 时，恢复并集不得把它补进骨架。
    /// <para>
    /// 这是升级用户的首启动场景：他们从未打开过 AI 视图，存档里没有它。
    /// 若不跳过 <c>Hidden</c>，<c>IsViewVisible</c> 会因「ai 不在 MainTabs 里」返回 true，
    /// 于是 AI 面板凭空出现在骨架里——违背「默认收起」。
    /// </para>
    /// </summary>
    [Fact]
    public void Hidden_Ai_View_Is_Not_Added_By_Restore_Union()
    {
        RunSta(() =>
        {
            var storePath = Path.Combine(
                Path.GetTempPath(), $"dock-hidden-{Guid.NewGuid():N}.json");
            var store = new LayoutStateStore(NullLogger<LayoutStateStore>.Instance, storePath);
            // 存档是「四视图分屏」，不含 ai。
            store.Set(new LayoutStateDto(300, 0, 0, CompactTables: false,
                VisibleMainTabs: null, DockLayoutJson: FourViewSplitJson()));

            var shell = NewShell(store, withAiView: true);
            try
            {
                ShowShell(shell);

                DockedIds(shell).Should().NotContain("ai",
                    "Hidden 视图不得被恢复并集补回骨架（默认收起）");
                DockedIds(shell).Should().Contain("trace", "既有视图仍要正常恢复");
            }
            finally { shell.Close(); }
        });
    }

    /// <summary>
    /// 主场景（审查补）：存档带 `InstanceTypes` → `authoritative = true`。
    /// 这才是真实用户的常态（2c 之后的版本都会写这个字段）。
    /// 前一条用旧文件路径（InstanceTypes: null），覆盖不到这条分支。
    /// </summary>
    [Fact]
    public void Hidden_Ai_View_Is_Not_Added_When_Snapshot_Is_Authoritative()
    {
        RunSta(() =>
        {
            var storePath = Path.Combine(
                Path.GetTempPath(), $"dock-hidden-auth-{Guid.NewGuid():N}.json");
            var store = new LayoutStateStore(NullLogger<LayoutStateStore>.Instance, storePath);

            // 构造权威快照：InstanceTypes 里**没有 ai**，模拟「用户从未打开过 ai」。
            var instanceTypes = PeakCan.Host.App.Workspace.Registry.InstanceTypeMap.Serialize(
                new[]
                {
                    new PeakCan.Host.App.Workspace.Docking.InstanceAllocation("trace", "trace", 1),
                    new PeakCan.Host.App.Workspace.Docking.InstanceAllocation("dbc", "dbc", 1),
                    new PeakCan.Host.App.Workspace.Docking.InstanceAllocation("replay", "replay", 1),
                    new PeakCan.Host.App.Workspace.Docking.InstanceAllocation("script", "script", 1),
                });
            store.Set(new LayoutStateDto(300, 0, 0, CompactTables: false,
                VisibleMainTabs: null, DockLayoutJson: FourViewSplitJson(),
                InstanceTypes: instanceTypes));

            var shell = NewShell(store, withAiView: true);
            try
            {
                ShowShell(shell);

                DockedIds(shell).Should().NotContain("ai",
                    "authoritative 路径下 Hidden 视图同样不得被补回");
            }
            finally { shell.Close(); }
        });
    }

    /// <summary>
    /// 反向面：用户**打开过** ai 并保存，恢复后它必须还在。
    /// 若给 Hidden 加无条件剪枝（而不是只跳过并集），这条会红。
    /// </summary>
    [Fact]
    public void Opened_Ai_View_Survives_Restore()
    {
        RunSta(() =>
        {
            var storePath = Path.Combine(
                Path.GetTempPath(), $"dock-hidden-open-{Guid.NewGuid():N}.json");
            var store = new LayoutStateStore(NullLogger<LayoutStateStore>.Instance, storePath);

            // 构造一个**含 ai** 的快照：在四视图基础上把 ai 并进 trace 标签组。
            var model = DockModel.Deserialize(FourViewSplitJson());
            model.MoveToTab("ai", "trace");
            model.MoveToTab("trace", "ai"); // 恢复活动项为 trace，与默认骨架一致
            store.Set(new LayoutStateDto(300, 0, 0, CompactTables: false,
                VisibleMainTabs: null, DockLayoutJson: model.Serialize()));

            var shell = NewShell(store, withAiView: true);
            try
            {
                ShowShell(shell);

                DockedIds(shell).Should().Contain("ai",
                    "用户主动打开过的 ai 属于用户布局，恢复时不得被隐藏");
            }
            finally { shell.Close(); }
        });
    }

    /// <summary>
    /// 子 spec §2.3：旧存档（无 InstanceTypes）的实例兜底分支不得给 Hidden 视图登记实例。
    /// </summary>
    [Fact]
    public void Legacy_Snapshot_Does_Not_Register_Instance_For_Hidden_View()
    {
        RunSta(() =>
        {
            var storePath = Path.Combine(
                Path.GetTempPath(), $"dock-legacy-{Guid.NewGuid():N}.json");
            var store = new LayoutStateStore(NullLogger<LayoutStateStore>.Instance, storePath);
            // InstanceTypes 留空 = 2c 之前的旧文件。
            store.Set(new LayoutStateDto(300, 0, 0, CompactTables: false,
                VisibleMainTabs: null, DockLayoutJson: FourViewSplitJson()));

            var shell = NewShell(store, withAiView: true);
            try
            {
                ShowShell(shell);

                // 保存一次，读回 InstanceTypes 看有没有 ai。
                shell.SaveLayoutForTest();
                var saved = store.Get();

                (saved?.InstanceTypes ?? "").Should().NotContain("ai",
                    "旧文件兜底分支不得给 Hidden 视图登记实例");
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void Restored_Secondary_Instance_Publishes_Selection_After_First_Open()
    {
        RunSta(() =>
        {
            var store = NewStore();
            store.Set(new LayoutStateDto(300, 0, 0,
                DockLayoutJson: TwoTraceJson(), InstanceTypes: TwoTraceTypeMap()));

            var shell = NewShell(store);
            try
            {
                ShowShell(shell);

                // 恢复后 trace#2 还没物化（只有停靠骨架）。点开它 → 工厂建 VM。
                var anchorable = shell.MainDock.Layout!.Descendents()
                    .OfType<LayoutAnchorable>()
                    .Single(a => a.ContentId == "trace#2");
                anchorable.IsSelected = true;
                Pump();

                var vm = (TraceViewModel)shell.DockHost!.GetViewModel("trace#2");
                vm.AppendBatchCore(new[] { Frame(0x321) });
                vm.SelectedEntry = vm.Entries[0];

                shell.WorkspaceContext!.SelectedEvidence.Should().NotBeNull(
                    "恢复出来的实例点开后必须接上发布者，否则选中帧不广播（2b 的定位对它失效）");
                shell.WorkspaceContext.SelectedEvidence!.ViewInstanceId.Should().Be("trace#2",
                    "证据必须带实例 ID，不能冒充基础实例");
            }
            finally { shell.Close(); }
        });
    }

    /// <summary>
    /// 2c：移除基础实例 <c>trace</c> 后再打开，它必须重新回到扇出中枢。
    /// <para>
    /// 移除会 <c>hub.Unregister(primary)</c>。而工厂的 <c>Create("trace")</c> 直接返回
    /// 主 VM、不重新注册——于是重新打开后表格永远停在旧内容：视图正常、无异常、
    /// 就是不再收帧。这正是计划里点名的头号失败形态。
    /// </para>
    /// </summary>
    [Fact]
    public void Reopening_The_Base_Trace_Rejoins_The_FanOut()
    {
        RunSta(() =>
        {
            var shell = NewShell(NewStore());
            try
            {
                ShowShell(shell);

                var primary = (TraceViewModel)shell.DockHost!.GetViewModel("trace");
                shell.SetActiveTraceInstanceForTest("trace", primary);
                shell.RemoveActiveTraceInstance();
                shell.TraceInstanceHub!.Instances.Should().NotContain(primary,
                    "前置：移除后主实例必须已注销");

                // 用户从菜单/快捷键重新打开追踪（按类型 ID 走）。
                shell.DataContext.As<AppShellViewModel>().ShowTraceCommand.Execute(null);
                Pump();

                shell.TraceInstanceHub!.Instances.Should().Contain(primary,
                    "重新打开后必须重新注册，否则视图正常但永远不再收帧");
            }
            finally { shell.Close(); }
        });
    }

    /// <summary>
    /// §3.6「从工作区移除 → 不占布局位置」：把唯一的 Trace 移除后重启，它不得被并集复活。
    /// <para>
    /// 并集规则本意是「快照漏掉可见视图（浮动视图不在快照里）时补回来」。但用户显式移除
    /// 一个视图时，快照里也没有它，两种情形在旧逻辑里长得一样。2c 有了
    /// <c>instanceTypes</c> 映射后可以区分：**映射存在就以映射为准**——映射里没有的类型
    /// 说明用户移除过它，不得补回；映射缺失（旧格式文件）才走原来的并集。
    /// </para>
    /// <para>
    /// 这里走真实往返：移除 → Close 触发 SaveLayout → 用同一份 store 新开壳。
    /// </para>
    /// </summary>
    [Fact]
    public void Removed_Trace_Does_Not_Come_Back_After_Restart()
    {
        var store = NewStore();

        RunSta(() =>
        {
            var shell = NewShell(store);
            try
            {
                ShowShell(shell);
                var primary = (TraceViewModel)shell.DockHost!.GetViewModel("trace");
                shell.SetActiveTraceInstanceForTest("trace", primary);
                shell.RemoveActiveTraceInstance();

                TraceIds(shell).Should().BeEmpty("前置：移除后树里不该再有 trace");
            }
            finally { shell.Close(); }   // Closing → SaveLayout → 映射里没有 trace
        });

        RunSta(() =>
        {
            var restarted = NewShell(store);
            try
            {
                ShowShell(restarted);
                TraceIds(restarted).Should().BeEmpty(
                    "用户移除过 Trace，重启后不得被并集规则复活（§3.6）");
            }
            finally { restarted.Close(); }
        });
    }

    /// <summary>
    /// §9.1#22：启动后主区域显示 Trace 时，快捷键必须立刻可用。
    /// <para>
    /// 启动路径里 <c>EnsureRightViewActivated</c> 会无条件激活一次右栏视图（send 或
    /// 持久化的右侧选中项）。如果「右栏激活」也上报「没有活动 Trace」，
    /// 启动后 Ctrl+P/L/E 会全部失效——主区域明明就停在追踪页。
    /// 同一个问题在每次点右栏菜单（信号 / 发送 / 统计）后复现。
    /// </para>
    /// </summary>
    [Fact]
    public void Trace_Shortcuts_Work_After_Startup_Even_Though_The_Right_Panel_Was_Activated()
    {
        RunSta(() =>
        {
            var shell = NewShell(NewStore());
            try
            {
                ShowShell(shell);

                var shellVm = (AppShellViewModel)shell.DataContext;
                shellVm.SelectedMainTabIndex.Should().Be(0, "前置：主区域停在追踪页");

                // CanClear 还要求缓冲区非空，所以先喂一帧，再断言快捷键对象解析得到。
                var primary = (TraceViewModel)shell.DockHost!.GetViewModel("trace");
                primary.AppendBatchCore(new[] { Frame(0x100) });

                shellVm.ClearTraceFramesCommand.CanExecute(null).Should().BeTrue(
                    "启动后主区域就是 Trace，Ctrl+L 必须可用——右栏的程序化激活不得清掉活动实例");

                // 用户点了右栏菜单（信号），主区域仍是 Trace，快捷键应继续可用。
                shellVm.ShowSignalsCommand.Execute(null);
                Pump();
                shellVm.ClearTraceFramesCommand.CanExecute(null).Should().BeTrue(
                    "打开右栏视图不改变主区域显示，Ctrl+L 仍应作用于 Trace");
            }
            finally { shell.Close(); }
        });
    }

    /// <summary>
    /// 版本降级：<c>instanceTypes</c> 里记着一个当前目录已不存在的类型时，prune 仍必须剪掉它。
    /// <para>
    /// 2c 把 prune 的判据从「按原始 ID 查目录」改成「按映射解析出类型再查目录」。
    /// 而 <c>ResolveTypeId</c> 直接返回分配器里的映射、**不回查目录**——于是映射里
    /// 只要有这个类型，prune 就认为它合法，空白锚点留了下来。旧代码按原始 ID 查目录，
    /// 打不中这个洞。这正是 prune 注释里点名要防的「不可关闭的空白锚点」。
    /// </para>
    /// </summary>
    [Fact]
    public void Restore_Prunes_Persisted_Instances_Whose_Type_Left_The_Catalog()
    {
        RunSta(() =>
        {
            var model = new DockModel();
            model.AddView("trace", target: null, DockSide.Center);
            model.AddView("dbc", target: "trace", DockSide.Right);
            model.AddView("ghost.panel#2", target: "dbc", DockSide.Right);

            var store = NewStore();
            store.Set(new LayoutStateDto(300, 0, 0,
                DockLayoutJson: model.Serialize(),
                // 降级前的构建把 ghost.panel 记进了映射；当前构建已没有这个类型。
                InstanceTypes: InstanceTypeMap.Serialize(new[]
                {
                    new InstanceAllocation("trace", "trace", 1),
                    new InstanceAllocation("dbc", "dbc", 1),
                    new InstanceAllocation("ghost.panel#2", "ghost.panel", 2),
                })));

            var shell = NewShell(store);
            try
            {
                ShowShell(shell);
                DockedIds(shell).Should().NotContain("ghost.panel#2",
                    "映射里的类型已不在目录中，prune 必须剪掉，否则留下不可关闭的空白锚点");
            }
            finally { shell.Close(); }
        });
    }

    // ---- 2c：布局恢复按实例解析（§3.4 / §9.1#21）----

    private static string TwoTraceJson()
    {
        var model = new DockModel();
        model.AddView("trace", target: null, DockSide.Center);
        model.MoveToTab("trace#2", "trace");          // 两个 Trace 叠成标签组
        model.AddView("dbc", target: "trace", DockSide.Right);
        return model.Serialize();
    }

    private static string TwoTraceTypeMap() => InstanceTypeMap.Serialize(new[]
    {
        new InstanceAllocation("trace", "trace", 1),
        new InstanceAllocation("trace#2", "trace", 2),
        new InstanceAllocation("dbc", "dbc", 1),
    });

    /// <summary>
    /// 2c §9.1#21 / §9.2#6：含 trace#2 的快照重启后实例仍在——不得被 prune 删掉。
    /// </summary>
    [Fact]
    public void Restored_Secondary_Instance_Survives_Pruning()
    {
        RunSta(() =>
        {
            var store = NewStore();
            store.Set(new LayoutStateDto(300, 0, 0,
                DockLayoutJson: TwoTraceJson(), InstanceTypes: TwoTraceTypeMap()));

            var shell = NewShell(store);
            try
            {
                ShowShell(shell);

                DockedIds(shell).Should().Contain("trace#2",
                    "恢复链路必须按实例→类型映射解析，不得把 trace#2 当成未知视图删掉");
                DockedIds(shell).Should().Contain("trace");
            }
            finally { shell.Close(); }
        });
    }

    /// <summary>2c：第二个实例的标题带序号，第一个保持原样。</summary>
    [Fact]
    public void Secondary_Instance_Title_Carries_The_Ordinal()
    {
        RunSta(() =>
        {
            var store = NewStore();
            store.Set(new LayoutStateDto(300, 0, 0,
                DockLayoutJson: TwoTraceJson(), InstanceTypes: TwoTraceTypeMap()));

            var shell = NewShell(store);
            try
            {
                ShowShell(shell);
                var titles = shell.MainDock.Layout!.Descendents().OfType<LayoutAnchorable>()
                    .ToDictionary(a => a.ContentId!, a => a.Title);

                titles["trace"].Should().Be("追踪");
                titles["trace#2"].Should().Be("追踪 2",
                    "同类型第二个实例标题带序号，用户才分得清");
            }
            finally { shell.Close(); }
        });
    }

    /// <summary>2c：并集补缺失视图时按类型判断——已有 trace#2 就不该再补一个 trace。</summary>
    [Fact]
    public void Union_Does_Not_Resurrect_The_Base_Trace_When_A_Secondary_Instance_Is_Present()
    {
        RunSta(() =>
        {
            var model = new DockModel();
            model.AddView("trace#2", target: null, DockSide.Center);
            model.AddView("dbc", target: "trace#2", DockSide.Right);

            var store = NewStore();
            store.Set(new LayoutStateDto(300, 0, 0,
                DockLayoutJson: model.Serialize(),
                InstanceTypes: InstanceTypeMap.Serialize(new[]
                {
                    new InstanceAllocation("trace#2", "trace", 2),
                    new InstanceAllocation("dbc", "dbc", 1),
                })));

            var shell = NewShell(store);
            try
            {
                ShowShell(shell);
                var traceIds = DockedIds(shell)
                    .Where(id => id == "trace" || id.StartsWith("trace#", StringComparison.Ordinal))
                    .ToList();

                traceIds.Should().Equal("trace#2")
                    .And.HaveCount(1, "用户移除过基础实例时，并集不得把它复活");
            }
            finally { shell.Close(); }
        });
    }

    // ---- 2a：复合入口与目录外标签的壳侧行为（评审 Critical / Important）----

    [Fact]
    public void Composite_Entry_Actually_Materializes_Both_Signal_Views()
    {
        // 评审 Important-3：VM 侧测试只证明 ViewActivated 被 raise 了两次，
        // 删掉 AppShell 的订阅它们照样全绿。这条走真实壳，断言两个视图真的被挂载。
        RunSta(() =>
        {
            var shell = NewShell(NewStore());

            try
            {
                ShowShell(shell);
                var vm = (AppShellViewModel)shell.DataContext;

                vm.ShowSignalsCommand.Execute(null);
                Pump();

                shell.ViewController!.StateOf("signal.data").Should().Be(
                    ViewInstanceState.Visible, "数据视图必须真的被 Materialize");
                shell.ViewController.StateOf("signal.graphics").Should().Be(
                    ViewInstanceState.Visible, "曲线视图必须真的被 Materialize");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void Clicking_The_Graphics_Tab_Directly_Materializes_It()
    {
        // 评审 Critical：signal.graphics 不在 MainTabs/RightTabs 序列里，
        // 点标签时没有下标可回写。不显式激活的话，骨架的空锚点（Content=null）
        // 永远不会被填充——用户看到一整页空白。
        RunSta(() =>
        {
            var shell = NewShell(NewStore());

            try
            {
                ShowShell(shell);

                var anchorable = shell.MainDock.Layout!.Descendents()
                    .OfType<LayoutAnchorable>()
                    .Single(a => a.ContentId == "signal.graphics");

                // 模拟用户点标签。AvalonDock 对 Content=null 的空锚点只发
                // IsSelectedChanged（IsActive 保持 false），所以这是唯一能触达
                // 「目录里有、Tab 序列里没有」这类视图的入口。
                anchorable.IsSelected = true;
                Pump();

                shell.ViewController!.StateOf("signal.graphics").Should().Be(
                    ViewInstanceState.Visible,
                    "点击目录外的标签必须就地 Materialize，否则是空白页");
                anchorable.Content.Should().NotBeNull(
                    "空骨架锚点必须被真实视图填充");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void Clicking_The_Data_Tab_Does_Not_Open_Graphics()
    {
        // spec §3.7（2a 修正）：righttab:信号 是单目标入口——点「信号数据」标签
        // 表达「我要看数据」，不应把曲线视图也弹出来（两者同属一个标签组，
        // 多开会把 Data 挤到后台）。曲线有独立菜单项与复合入口两条路径。
        RunSta(() =>
        {
            var shell = NewShell(NewStore());

            try
            {
                ShowShell(shell);

                var dataTab = shell.MainDock.Layout!.Descendents()
                    .OfType<LayoutAnchorable>()
                    .Single(a => a.ContentId == "signal.data");

                dataTab.IsSelected = true;
                Pump();

                shell.ViewController!.StateOf("signal.data").Should().Be(
                    ViewInstanceState.Visible, "点数据标签必须激活数据视图");
                shell.ViewController.StateOf("signal.graphics").Should().Be(
                    ViewInstanceState.NotCreated,
                    "点数据标签不得顺带创建曲线视图（§3.7 2a 修正）");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void Send_Command_Still_Switches_After_Graphics_Was_Activated()
    {
        // 评审 Important-2：打开信号曲线后 SelectedRightTabIndex 仍停在「发送」，
        // 此时再按 Ctrl+Shift+1 赋值同值不发 PropertyChanged，界面会卡在曲线上。
        RunSta(() =>
        {
            var shell = NewShell(NewStore());

            try
            {
                ShowShell(shell);
                var vm = (AppShellViewModel)shell.DataContext;

                vm.ShowSignalGraphicsCommand.Execute(null);
                Pump();

                vm.ShowSendCommand.Execute(null);
                Pump();

                shell.ViewController!.StateOf("send").Should().Be(ViewInstanceState.Visible);
                var sendAnchorable = shell.MainDock.Layout!.Descendents()
                    .OfType<LayoutAnchorable>()
                    .Single(a => a.ContentId == "send");
                sendAnchorable.IsActive.Should().BeTrue(
                    "发送必须真的被切到前台，不能因为下标同值而静默失效");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void Restore_Applies_Persisted_Dock_Layout_Instead_Of_Default()
    {
        RunSta(() =>
        {
            var json = FourViewSplitJson();
            var store = NewStore();
            store.Set(new LayoutStateDto(300, 0, 0, DockLayoutJson: json));
            var shell = NewShell(store);

            try
            {
                ShowShell(shell);

                // 默认布局是单窗格四标签（DockTabs）；恢复的分屏模型必须是 DockSplit。
                var captured = AvalonDockLayoutSnapshot.Capture(shell.MainDock);
                captured.Root.Should().BeOfType<DockSplit>(
                    "存档里的分屏骨架必须真正应用到停靠树，而不是继续用目录默认布局");
                captured.Serialize().Should().Be(json,
                    "恢复后的树应与存档快照完全一致（形状 + 比例 + 顺序）");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    /// <summary>
    /// 4b 升级路径：4b 之前保存的快照里没有任何 <c>uds.*</c>。恢复时必须把六个
    /// UDS 视图全部补回，否则 <c>uds.routine</c> / <c>uds.flash</c> / <c>uds.logAnalysis</c>
    /// 在本进程内不可达（复合入口只开 session/did/dtc，且它们没有独立菜单项）。
    /// <para>
    /// 这条同时钉住 <see cref="AppShell.IsMainViewVisible"/> 的判据：UDS 在主区域但
    /// 不在 <c>MainTabs</c> 里，旧判据「找不到 = 不可见」会把它们全部跳过。
    /// </para>
    /// </summary>
    [Fact]
    public void Restore_Adds_Back_Uds_Views_Absent_From_A_Pre_4b_Snapshot()
    {
        RunSta(() =>
        {
            var store = NewStore();
            // MainOnlySplitJson 是 4b 之前的形状：只有主区域四项，没有 UDS、没有右栏。
            store.Set(new LayoutStateDto(300, 0, 0, DockLayoutJson: MainOnlySplitJson()));
            var shell = NewShell(store);

            try
            {
                ShowShell(shell);

                var ids = DockedIds(shell);
                ids.Should().Contain(UdsViews,
                    "升级用户的旧快照不含 uds.*，并集必须把六个视图全部补回，否则其中三个不可达");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void Restore_Adds_Back_Visible_Views_Missing_From_The_Snapshot()
    {
        // 并集规则：快照漏掉可见视图（浮动视图完全不在快照里）时，恢复必须把它加回来。
        RunSta(() =>
        {
            var model = new DockModel();
            model.AddView("trace", target: null, DockSide.Center);
            model.AddView("dbc", target: "trace", DockSide.Right);
            model.AddView("script", target: "dbc", DockSide.Right);
            // replay 缺席 = 快照里没有它，但它仍然可见。
            var store = NewStore();
            store.Set(new LayoutStateDto(300, 0, 0, DockLayoutJson: model.Serialize()));
            var shell = NewShell(store);

            try
            {
                ShowShell(shell);

                DockedIds(shell).Should().BeEquivalentTo(
                    AllDockedViews.Append("script"),
                    "可见但缺席于快照的视图（含右栏）必须被并集规则加回；"
                    + "快照显式含 script 时保留它");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void Restore_Keeps_Hidden_Views_Out_Even_When_The_Snapshot_Contains_Them()
    {
        // 快照可能是在该视图可见时保存的；恢复后仍必须按 VisibleMainTabs 把隐藏项摘掉。
        RunSta(() =>
        {
            var store = NewStore();
            store.Set(new LayoutStateDto(
                300, 0, 0,
                CompactTables: false,
                VisibleMainTabs: "TRS",
                DockLayoutJson: FourViewSplitJson()));
            var shell = NewShell(store);

            try
            {
                ShowShell(shell);

                DockedIds(shell).Should().BeEquivalentTo(
                    VisibleDockedViews.Append("script"),
                    "隐藏的 DBC 即使出现在存档快照里，恢复后也必须再次被摘除；"
                    + "快照显式含 script 时保留它");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void Corrupt_Dock_Layout_Falls_Back_To_Default_Without_Throwing()
    {
        RunSta(() =>
        {
            var store = NewStore();
            store.Set(new LayoutStateDto(300, 0, 0, DockLayoutJson: "{ not json !!!"));
            var shell = NewShell(store);

            try
            {
                ShowShell(shell);

                DockedIds(shell).Should().BeEquivalentTo(
                    AllDockedViews,
                    "坏 dockLayout 必须回退到目录默认布局");
                AvalonDockLayoutSnapshot.Capture(shell.MainDock).Root.Should().BeOfType<DockSplit>(
                    "默认布局是「左侧主区域 | 右侧面板」的水平分屏，不能留下半恢复的骨架");
                shell.DockRestoreFailure.Should().NotBeNull();
                shell.DockRestoreFailure.Should().Contain("停靠布局恢复失败",
                    "坏存档必须显式上报，不能静默假装恢复成功");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void Old_Layout_File_Without_DockLayout_Keeps_The_Default_Tree()
    {
        // LOW-5：旧 layout.json 缺 dockLayout → DTO 该字段为 null，启动走默认布局。
        RunSta(() =>
        {
            var path = Path.Combine(
                Path.GetTempPath(), $"dock-old-layout-{Guid.NewGuid():N}.json");
            File.WriteAllText(path,
                "{\"version\":\"layout/v1\",\"layout\":{\"rightPanelWidth\":300," +
                "\"selectedMainTab\":0,\"selectedRightTab\":0}}");
            var store = new LayoutStateStore(NullLogger<LayoutStateStore>.Instance, path);
            store.LoadAsync(default).GetAwaiter().GetResult();

            store.Get().Should().NotBeNull();
            store.Get()!.DockLayoutJson.Should().BeNull(
                "旧文件没有 dockLayout 键，必须反序列化为 null 而不是抛错或空串");

            var shell = NewShell(store);
            try
            {
                ShowShell(shell);

                AvalonDockLayoutSnapshot.Capture(shell.MainDock).Root.Should()
                    .BeOfType<DockSplit>("没有停靠快照时保持目录默认布局（左右分屏 + 各自标签组）");
                DockedIds(shell).Should().BeEquivalentTo(
                    AllDockedViews);
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void SaveLayout_Persists_The_Live_Dock_Tree_Not_The_Initial_Model()
    {
        // MEDIUM-2：改了真实树再保存，dockLayout 必须反映这次改动。
        RunSta(() =>
        {
            var store = NewStore();
            var shell = NewShell(store);

            try
            {
                ShowShell(shell);

                var dbc = FindAnchorable(shell.MainDock, "dbc");
                ((ILayoutContainer)dbc.Parent).RemoveChild(dbc);
            }
            finally
            {
                shell.Close(); // Closing → SaveLayout → 从真实树回写
            }

            var saved = store.Get();
            saved.Should().NotBeNull("Closing 必须保存布局");
            saved!.DockLayoutJson.Should().NotBeNull("保存必须写出停靠树快照");

            var persisted = DockModel.Deserialize(saved.DockLayoutJson!);
            WorkspaceDockLayoutBuilder.FlattenIds(persisted.Root)
                .Should().Contain("trace").And.NotContain("dbc",
                    "用户把 dbc 移出真实树后，保存的快照必须反映这一改动，而不是初始模型");
        });
    }

    [Fact]
    public void Semantically_Invalid_Dock_Layout_Does_Not_Crash_Startup_And_Clears_The_Bad_Snapshot()
    {
        // ApplyModel 会拒绝 UnknownDockNode（可解析但无法构建）。它若在 try 外，启动必崩；
        // 且窗口从未干净关闭 → SaveLayout 不执行 → 坏文件永远留盘上，形成崩溃循环。
        RunSta(() =>
        {
            var store = NewStore();
            store.Set(new LayoutStateDto(
                300, 0, 0,
                DockLayoutJson: "{\"root\":{\"kind\":\"future-node\",\"payload\":1}}"));
            var shell = NewShell(store);

            try
            {
                ShowShell(shell); // 不得把异常抛到应用级未处理异常处理器

                DockedIds(shell).Should().BeEquivalentTo(
                    AllDockedViews, "语义非法的快照必须回退到目录默认布局");
                AvalonDockLayoutSnapshot.Capture(shell.MainDock).Root.Should().BeOfType<DockSplit>(
                    "默认布局是左右分屏");
                shell.DockRestoreFailure.Should().NotBeNull(
                    "反序列化成功但 ApplyModel 被拒时，也必须走同一条失败上报路径");
                shell.DockRestoreFailure.Should().Contain("停靠布局恢复失败");
                store.Get()!.DockLayoutJson.Should().BeNull(
                    "坏快照必须从持久化状态里清除，否则下次启动会再次崩溃");
            }
            finally
            {
                shell.Close();
            }

            // 第二次启动：坏快照已被清掉 / 被干净默认快照替代，不得再次失败。
            var second = NewShell(store);
            try
            {
                ShowShell(second);
                second.DockRestoreFailure.Should().BeNull("第二次启动不得重复上次的失败");
                DockedIds(second).Should().BeEquivalentTo(AllDockedViews);
            }
            finally
            {
                second.Close();
            }
        });
    }

    [Fact]
    public void Restore_Prunes_Snapshot_Ids_That_Are_No_Longer_In_The_Catalog()
    {
        // 版本降级：快照里可能有当前目录没有的 id。留着会变成不可关闭的空白锚点。
        RunSta(() =>
        {
            var model = new DockModel();
            model.AddView("trace", target: null, DockSide.Center);
            model.AddView("dbc", target: "trace", DockSide.Right);
            model.AddView("ghost.panel", target: "dbc", DockSide.Right);

            var store = NewStore();
            store.Set(new LayoutStateDto(300, 0, 0, DockLayoutJson: model.Serialize()));
            var shell = NewShell(store);

            try
            {
                ShowShell(shell);

                DockedIds(shell).Should().BeEquivalentTo(AllDockedViews,
                    "目录里不存在的快照 id 必须先剪掉，再把可见视图并集加回");
                DockedIds(shell).Should().NotContain("ghost.panel");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void Restore_Recreates_A_Right_Column_For_A_Main_Only_Snapshot()
    {
        // MEDIUM-1：Task 9 的快照只含主视图。升级后并集必须把右栏放回「主 | 右」分屏的
        // Second 一侧，而不是并进主区标签组（后者会让右侧面板整体消失）。
        RunSta(() =>
        {
            var store = NewStore();
            store.Set(new LayoutStateDto(300, 0, 0, DockLayoutJson: MainOnlySplitJson()));
            var shell = NewShell(store);

            try
            {
                ShowShell(shell);

                var captured = AvalonDockLayoutSnapshot.Capture(shell.MainDock);
                captured.Root.Should().BeOfType<DockSplit>(
                    "旧快照没有右栏；并集必须在根级补出右列");
                var split = (DockSplit)captured.Root!;
                WorkspaceDockLayoutBuilder.FlattenIds(split.Second)
                    .Should().BeEquivalentTo(RightViews,
                        "右栏三项必须落在 Second 一侧，不能并进主区标签组");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    // ---- Task 10：可见性桥接（运行时隐藏/唤回）----

    [Fact]
    public void Hiding_A_Not_Yet_Created_Main_Tab_At_Runtime_Removes_Its_Skeleton_Anchorable()
    {
        RunSta(() =>
        {
            var store = NewStore();
            var shell = NewShell(store);

            try
            {
                ShowShell(shell);
                var vm = (AppShellViewModel)shell.DataContext!;

                // 启动只激活 trace；dbc 从未创建（控制器状态 NotCreated）。
                vm.ShowDbcTab = false;
                Pump();

                DockedIds(shell).Should().NotContain("dbc",
                    "运行时隐藏一个尚未创建的视图必须把它从停靠树摘掉，否则标签还在、菜单却显示已隐藏");
                vm.MainTabs.Should().Contain(t => t.ViewTypeId == "dbc",
                    "隐藏只改变可见性，不得从模型移除——否则用户无法通过菜单恢复");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void Hiding_Then_Showing_A_Not_Created_View_Restores_Its_Original_Pane()
    {
        // MEDIUM-2：骨架被摘掉后，重显示若走 Attach 的“找不到骨架 → 新建根级窗格”，
        // 停靠位置就丢了。这里断言 Parent 引用与根面板子数都不变。
        RunSta(() =>
        {
            var store = NewStore();
            var shell = NewShell(store);

            try
            {
                ShowShell(shell);
                var vm = (AppShellViewModel)shell.DataContext!;

                var original = FindAnchorable(shell.MainDock, "dbc");
                var originalPane = original.Parent;
                originalPane.Should().BeOfType<LayoutAnchorablePane>();
                var pane = (LayoutAnchorablePane)originalPane!;
                var paneChildrenBefore = pane.ChildrenCount;
                var rootChildrenBefore = shell.MainDock.Layout!.RootPanel!.Children.Count;

                vm.ShowDbcTab = false;
                Pump();
                DockedIds(shell).Should().NotContain("dbc");

                vm.ShowDbcTab = true;
                Pump();

                var restored = FindAnchorable(shell.MainDock, "dbc");
                restored.Parent.Should().BeSameAs(originalPane,
                    "重新显示必须回到原窗格；新建根级窗格意味着停靠位置丢失");
                pane.ChildrenCount.Should().Be(paneChildrenBefore);
                shell.MainDock.Layout!.RootPanel!.Children.Count.Should().Be(rootChildrenBefore,
                    "位置丢失的典型症状就是根面板多出一个窗格");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void Selecting_A_Right_Tab_Activates_Its_Dock_View()
    {
        // MEDIUM-4：删掉 OnShellPropertyChanged 的右栏分支后，Ctrl+Shift+3 / ShowStats
        // 会静默变成空操作；这条断言真实树的激活状态。
        RunSta(() =>
        {
            var store = NewStore();
            var shell = NewShell(store);

            try
            {
                ShowShell(shell);
                var vm = (AppShellViewModel)shell.DataContext!;

                vm.SelectedRightTabIndex = 2; // stats
                Pump();

                FindAnchorable(shell.MainDock, "stats").IsActive.Should().BeTrue(
                    "右侧选中项必须由停靠树承接，否则右栏导航命令静默失效");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void TestSetLayout_Writes_The_Right_Share_To_The_Second_Dock_Pane()
    {
        // HIGH-1：真实树的 DockWidth 必须与 DockSplit.Ratio 同向——Second（右栏）
        // 拿右栏占比，First（主区）拿 1 - 右栏占比。
        RunSta(() =>
        {
            var store = NewStore();
            var shell = NewShell(store);

            try
            {
                ShowShell(shell);
                var totalWidth = shell.MainDock.ActualWidth;
                totalWidth.Should().BeGreaterThan(0, "Show + Pump 后应有布局宽度");
                var expectedRightShare = 300.0 / totalWidth;

                shell.TestSetLayout(rightPanelWidth: 300.0, mainTab: 0, rightTab: 0);
                Pump();

                var panel = FindTwoChildHorizontalPanel(shell.MainDock.Layout!.RootPanel);
                panel.Should().NotBeNull("默认骨架应有「主区 | 右栏」水平分屏");

                DockWidthOf(panel!.Children[0]).Value.Should().BeApproximately(
                    1 - expectedRightShare, 0.01, "First 是主区，占 1 - 右栏占比");
                DockWidthOf(panel.Children[1]).Value.Should().BeApproximately(
                    expectedRightShare, 0.01, "Second 是右栏，占右栏占比");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    // ---- 终审 F2：失败视图的原位错误占位（§5.2）----

    /// <summary>
    /// 只注册 trace + dbc 的最小目录。trace 的工厂由调用方注入（失败/先失败后成功）；
    /// dbc 用于在重试测试里把选中项切走再切回。
    /// </summary>
    private static WorkspaceViewRegistry RegistryWith(Func<string, ViewInstance> traceFactory)
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "trace", "追踪", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Online | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked, traceFactory, MenuOrder: 10));
        registry.Register(new ViewDescriptor(
            "dbc", "DBC", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new Border(), new object()), MenuOrder: 20));
        return registry;
    }

    [Fact]
    public void Failed_Activation_Shows_An_Inline_Error_Placeholder()
    {
        RunSta(() =>
        {
            var shell = NewShell(NewStore());
            shell.TestViewRegistry = RegistryWith(
                _ => throw new InvalidOperationException("WebView2 运行时缺失"));

            try
            {
                ShowShell(shell);

                shell.ViewController!.StateOf("trace").Should().Be(ViewInstanceState.Failed,
                    "工厂抛异常后控制器必须记为 Failed（下次激活重试）");

                var anchorable = FindAnchorable(shell.MainDock, "trace");
                var placeholder = anchorable.Content.Should().BeOfType<TextBlock>().Subject;
                placeholder.Text.Should().Contain("视图加载失败");
                placeholder.Text.Should().Contain("WebView2 运行时缺失",
                    "占位必须显示控制器记录的真实原因，不能只有空标签");
                placeholder.Text.Should().Contain("重试");
                placeholder.TextWrapping.Should().Be(TextWrapping.Wrap);
                placeholder.Tag.Should().Be(AvalonDockWorkspaceHost.ViewFailurePlaceholderTag);
                anchorable.Title.Should().Be("追踪", "错误占位不得丢掉标签标题");

                ((AppShellViewModel)shell.DataContext!).StatusMessage.Should().Contain("加载失败",
                    "状态栏上报必须保留（占位是增量，不是替换）");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void Retrying_A_Failed_View_Replaces_The_Placeholder_In_The_Same_Anchorable()
    {
        RunSta(() =>
        {
            var attempts = 0;
            var successView = new Border();
            var shell = NewShell(NewStore());
            shell.TestViewRegistry = RegistryWith(_ =>
            {
                if (++attempts == 1)
                    throw new InvalidOperationException("首次构造失败");
                return new ViewInstance(successView, new object());
            });

            try
            {
                ShowShell(shell);

                var anchorable = FindAnchorable(shell.MainDock, "trace");
                var originalPane = anchorable.Parent;
                anchorable.Content.Should().BeOfType<TextBlock>(
                    "启动失败后锚点里是占位，不是 null");

                var vm = (AppShellViewModel)shell.DataContext!;
                vm.SelectedMainTabIndex = 1; // 切到 DBC
                Pump();
                vm.SelectedMainTabIndex = 0; // 切回 Trace = Failed → 重试
                Pump();

                attempts.Should().Be(2, "Failed 状态再次激活必须重新调用工厂");
                shell.ViewController!.StateOf("trace").Should().Be(ViewInstanceState.Visible);

                // 用不抛异常的查询：Attach 若不复用占位骨架，这里会看到两个同 id 锚点。
                var traceAnchors = shell.MainDock.Layout!.Descendents()
                    .OfType<LayoutAnchorable>()
                    .Where(a => a.ContentId == "trace")
                    .ToList();
                traceAnchors.Should().ContainSingle(
                    "重试必须复用原骨架锚点——Attach 只认 Content is null 时会新建第二个标签");
                var restored = traceAnchors[0];
                restored.Should().BeSameAs(anchorable, "必须复用同一个 anchorable 对象");
                restored.Parent.Should().BeSameAs(originalPane, "复用锚点才能保住停靠位置");
                restored.Content.Should().BeSameAs(successView,
                    "重试成功后真实视图必须替换占位");
            }
            finally
            {
                // 回归时树里可能留下两个同 id 锚点；此时 Close → SaveLayout 的捕获
                // 会因重复 id 抛异常，把真正的断言失败掩盖成宿主崩溃。只在树合法时关闭。
                var hasDuplicateTrace = shell.MainDock.Layout?.Descendents()
                    .OfType<LayoutAnchorable>()
                    .Count(a => a.ContentId == "trace") > 1;
                if (!hasDuplicateTrace) shell.Close();
            }
        });
    }

    [Fact]
    public void Activation_Failure_On_An_Already_Visible_View_Does_Not_Replace_Its_Content()
    {
        // 复审 G2：ReportActivationFailure 有三个调用点，只有 Materialize 失败会留下
        // Failed。Activate / SetVisible(false) 抛异常时控制器仍是 Visible、真实视图
        // 仍挂在宿主里——此时若写占位，Materialize 对 Visible 直接返回，占位永不撤销。
        RunSta(() =>
        {
            var realView = new Border();
            var factoryCalls = 0;
            var shell = NewShell(NewStore());
            shell.TestViewRegistry = RegistryWith(_ =>
            {
                if (++factoryCalls > 1)
                    throw new InvalidOperationException("后续构造失败");
                return new ViewInstance(realView, new object());
            });

            try
            {
                ShowShell(shell);
                shell.ViewController!.StateOf("trace").Should().Be(ViewInstanceState.Visible);
                var anchorable = FindAnchorable(shell.MainDock, "trace");
                anchorable.Content.Should().BeSameAs(realView);

                // 直接走失败上报路径，模拟宿主 Activate / SetVisible 抛异常：
                // 控制器状态不变（仍 Visible），真实视图仍应原样显示。
                shell.ReportActivationFailure("trace", new InvalidOperationException("宿主激活失败"));

                shell.ViewController.StateOf("trace").Should().Be(ViewInstanceState.Visible,
                    "Activate/SetVisible 失败不改控制器状态");
                anchorable.Content.Should().BeSameAs(realView,
                    "已挂载的真实视图不得被占位替换——Materialize 对 Visible 直接返回，换掉就永不恢复");
                ((AppShellViewModel)shell.DataContext!).StatusMessage.Should().Contain("加载失败",
                    "状态栏上报对所有失败路径保留");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    // ---- 终审 F3：启动兜底与 Visible→Hidden 桥接必须「删除即红」----

    [Fact]
    public void No_Saved_Layout_Activates_Exactly_The_First_Visible_Main_View()
    {
        // 空 store = 第一次运行（没有 layout.json）。删除 EnsureMainViewActivated()
        // 后主区域不会点亮任何视图，本用例必须变红。
        // 目录用轻量 Border 工厂：本用例守的是 AppShell 的启动兜底，不是真实视图的
        // XAML 资源；真实视图需要 App.xaml 的转换器，测试 Application 只并入了颜色令牌。
        RunSta(() =>
        {
            var shell = NewShell(NewStore());
            shell.TestViewRegistry = RegistryWith(_ => new ViewInstance(new Border(), new object()));

            try
            {
                ShowShell(shell);

                var activeMainViews = shell.MainDock.Layout!.Descendents()
                    .OfType<LayoutAnchorable>()
                    .Where(a => a.IsActive)
                    .Select(a => a.ContentId!)
                    .Where(id => AllMainViews.Contains(id))
                    .ToList();

                activeMainViews.Should().ContainSingle(
                    "没有存档时主区域不能以空白启动，且只能点亮一个主视图");
                activeMainViews[0].Should().Be("trace",
                    "EnsureMainViewActivated 必须点亮第一个可见主视图");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void Hiding_A_Materialized_Main_View_Folds_It_To_The_Hidden_State()
    {
        // 删除 OnMainTabVisibilityChanged 的 case Visible: 分支后，控制器状态会停在
        // Visible（默认分支只摘骨架），本用例必须变红。
        RunSta(() =>
        {
            var shell = NewShell(NewStore());
            shell.TestViewRegistry = RegistryWith(_ => new ViewInstance(new Border(), new object()));

            try
            {
                ShowShell(shell);
                var vm = (AppShellViewModel)shell.DataContext!;

                vm.SelectedMainTabIndex = 1; // DBC
                Pump();
                shell.ViewController!.StateOf("dbc").Should().Be(ViewInstanceState.Visible,
                    "选中 DBC 后它必须已 Materialize");

                vm.ShowDbcTab = false;
                Pump();

                shell.ViewController.StateOf("dbc").Should().Be(ViewInstanceState.Hidden,
                    "隐藏已可见的视图必须走 Visible → Hidden 分支（§5.4 Hide 保留实例）");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    // ---- Task 15 / Ruling P24：hidden 延迟物化的生产事件源 ----

    [Fact]
    public void Hidden_View_Menu_First_Open_Applies_State_Once()
    {
        // 菜单勾选（OnMainTabVisibilityChanged → controller.Materialize）是 hidden
        // 视图真正的重开路径；首次物化必须由生产壳事件驱动一次 Apply。
        RunSta(() =>
        {
            var codec = new RecordingViewStateCodec();
            var shell = NewShell(NewStore(), workspaceRuntime: NewWorkspaceRuntime(codec));
            try
            {
                ShowShell(shell);
                shell.WorkspaceCoordinator!.SetCurrentDocumentForTest(
                    HiddenViewDocument(), @"C:\ws\ws.pcworkspace.json");
                var vm = (AppShellViewModel)shell.DataContext!;

                vm.ShowDbcTab = false; // 先收起默认骨架（dbc 尚未物化）
                vm.ShowDbcTab = true;  // 菜单勾选 = 用户重开 hidden 视图
                Pump();

                codec.AppliedStates.Should().ContainSingle(
                    "首次从菜单物化 hidden 视图必须恰好重放一次 state");
                codec.AppliedStates[0]["saved"]!.GetValue<int>().Should().Be(1);
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void Hidden_View_First_Activation_Applies_State_Once()
    {
        // 激活路径（TryActivateMainView）同样是 hidden 视图的首次物化入口。
        RunSta(() =>
        {
            var codec = new RecordingViewStateCodec();
            var shell = NewShell(NewStore(), workspaceRuntime: NewWorkspaceRuntime(codec));
            try
            {
                ShowShell(shell);
                shell.WorkspaceCoordinator!.SetCurrentDocumentForTest(
                    HiddenViewDocument(), @"C:\ws\ws.pcworkspace.json");

                ((IViewPresenter)shell).TryPresent("dbc").Should().BeTrue();
                Pump();

                codec.AppliedStates.Should().ContainSingle(
                    "首次激活 hidden 视图必须恰好重放一次 state");
                codec.AppliedStates[0]["saved"]!.GetValue<int>().Should().Be(1);
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void Hidden_Then_Shown_Existing_Instance_Does_Not_Reapply()
    {
        // Hidden→Visible 只是唤回已有 VM，不得用文档 state 覆盖用户当前的实时视口。
        RunSta(() =>
        {
            var codec = new RecordingViewStateCodec();
            var shell = NewShell(NewStore(), workspaceRuntime: NewWorkspaceRuntime(codec));
            try
            {
                ShowShell(shell);
                shell.WorkspaceCoordinator!.SetCurrentDocumentForTest(
                    HiddenViewDocument(), @"C:\ws\ws.pcworkspace.json");
                var vm = (AppShellViewModel)shell.DataContext!;

                ((IViewPresenter)shell).TryPresent("dbc").Should().BeTrue();
                codec.AppliedStates.Should().ContainSingle("首次激活先应用一次");

                vm.ShowDbcTab = false; // Visible → Hidden，实例保留
                vm.ShowDbcTab = true;  // Hidden → Visible，唤回已有实例
                Pump();

                codec.AppliedStates.Should().ContainSingle(
                    "唤回已有实例不得再次 Apply，否则会用文档 state 覆盖实时视口");
            }
            finally { shell.Close(); }
        });
    }

    /// <summary>带工作区运行时并注册 dbc codec 的测试壳（codec 注入到协调器）。</summary>
    private static WorkspaceRuntimeServices NewWorkspaceRuntime(RecordingViewStateCodec codec)
    {
        var codecs = new WorkspaceViewStateCodecRegistry();
        codecs.Register("dbc", codec);
        var dir = Directory.CreateTempSubdirectory().FullName;
        var paths = new WorkspacePaths(
            Path.Combine(dir, "default.pcworkspace.json"),
            Path.Combine(dir, "recent.json"),
            Path.Combine(dir, "import.json"),
            Path.Combine(dir, "layout.json"),
            Path.Combine(dir, "window-state.json"));
        return new WorkspaceRuntimeServices(
            new WorkspaceStore(new WorkspaceFileStore()), paths,
            new WorkspaceRecentStore(paths.Recent), codecs,
            NullLogger<WorkspaceCoordinator>.Instance);
    }

    /// <summary>hidden dbc 视图 + 文档 state {"saved":1}；布局不引用任何视图。</summary>
    private static WorkspaceDocument HiddenViewDocument() => new(
        1, "menu-hidden", null,
        [new WorkspaceViewEntry("dbc", "dbc", WorkspaceLifecycle.Hidden,
            JsonNode.Parse("""{"saved":1}""")!, null)],
        new WorkspaceDockTree(null, null, [], null), null,
        new JsonArray(), new JsonArray(), null, null,
        new JsonArray(), new JsonObject(), null, null);

    /// <summary>记录 Apply state 的 codec；Capture 原样返回原 state。</summary>
    private sealed class RecordingViewStateCodec : IWorkspaceViewStateCodec
    {
        public List<JsonNode> AppliedStates { get; } = [];

        public JsonNode Capture(
            string instanceId, JsonNode originalState, WorkspaceViewStateContext context)
            => originalState.DeepClone();

        public void Apply(string instanceId, JsonNode state, WorkspaceViewStateContext context)
            => AppliedStates.Add(state.DeepClone());

        public JsonNode RemapPersistedSourceIds(
            JsonNode state, IReadOnlyDictionary<string, string> persistedSourceIdRemap)
            => state.DeepClone();
    }

    /// <summary>启动导入询问固定 Skip，避免工作区壳弹真实对话框。</summary>
    private sealed class SkipImportPrompt : IWorkspaceImportPrompt
    {
        public WorkspaceImportPromptChoice Ask(string title, string message, Window? owner)
            => WorkspaceImportPromptChoice.Skip;
    }

    private static LayoutPanel? FindTwoChildHorizontalPanel(ILayoutElement? node)
    {
        if (node is LayoutPanel { Orientation: Orientation.Horizontal } panel
            && panel.Children.Count == 2)
        {
            return panel;
        }

        if (node is ILayoutContainer container)
        {
            foreach (var child in container.Children)
            {
                if (FindTwoChildHorizontalPanel(child) is { } found) return found;
            }
        }

        return null;
    }

    private static GridLength DockWidthOf(ILayoutPanelElement element) => element switch
    {
        LayoutPanel panel => panel.DockWidth,
        LayoutAnchorablePane pane => pane.DockWidth,
        _ => throw new InvalidOperationException(
            $"layout element '{element.GetType().Name}' has no dock width"),
    };

    private static LayoutAnchorable FindAnchorable(DockingManager manager, string contentId)
        => manager.Layout!.Descendents()
            .OfType<LayoutAnchorable>()
            .Single(a => string.Equals(a.ContentId, contentId, StringComparison.Ordinal));

    // ---- 2b Task 8：组合根接线 ----

    /// <summary>
    /// 2b Task 8：组合根必须把 context / 发布者 / 定位器接起来。
    /// 只建类型不接线，§9.1#7 的端到端定位走不通。
    /// </summary>
    [Fact]
    public void Shell_Wires_Context_And_Publishers()
    {
        RunSta(() =>
        {
            var shell = NewShell(NewStore());
            try
            {
                ShowShell(shell);
                shell.WorkspaceContext.Should().NotBeNull();
                shell.TraceSelectionPublisher.Should().NotBeNull();
                shell.SignalSelectionPublisher.Should().NotBeNull();
                shell.EvidenceLocator.Should().NotBeNull();
            }
            finally { shell.Close(); }
        });
    }

    /// <summary>
    /// 4d §4.6：UDS 事务选中必须真的发出证据——这是接线的端到端证明。
    /// <para>
    /// 只断言「发布者非 null」是弱证据（构造了却没订阅也绿）。这里直接改
    /// <c>UdsViewModel.SelectedTransaction</c>，看共享上下文是否收到带
    /// <c>Origin: Uds</c> 与完整响应帧身份的证据。
    /// </para>
    /// </summary>
    [Fact]
    public void Selecting_A_Uds_Transaction_Publishes_Evidence_Through_The_Shell()
    {
        RunSta(() =>
        {
            var shell = NewShell(NewStore());
            try
            {
                ShowShell(shell);
                var uds = ((AppShellViewModel)shell.DataContext).Uds;

                uds.SelectedTransaction = new PeakCan.Host.App.Services.Uds.UdsTransaction(
                    Index: 1, RequestSid: 0x22, RequestName: "读取 DID 0xF190",
                    State: PeakCan.Host.App.Services.Uds.UdsTransactionState.Completed,
                    Origin: PeakCan.Host.App.Services.Uds.UdsStackOrigin.Diagnostic,
                    ResponseTimestampMicroseconds: 5_000_000UL,
                    ResponseChannelHandle: 0x51,
                    ResponseFrameIdRaw: 0x7E8,
                    ResponseFrameIsExtended: false);

                var evidence = shell.WorkspaceContext!.SelectedEvidence;
                evidence.Should().NotBeNull("选中已完成的事务必须发出证据（§4.6）");
                evidence!.Origin.Should().Be(PeakCan.Host.App.Workspace.Context.EvidenceOrigin.Uds);
                evidence.FrameIdRaw.Should().Be(0x7E8);
                evidence.ChannelHandle.Should().Be(0x51);
            }
            finally { shell.Close(); }
        });
    }

    /// <summary>
    /// 2b Task 8：**默认关闭策略**仍是 Hide——即使 2c 接上了「移除追踪」命令。
    /// <para>
    /// 2c 之前这条是「缺口断言」：<c>ResolveClosePolicy</c> 给 trace / signal.data 的都是
    /// <c>Hide</c>，Remove 分支不可达。2c 之后缺口已补——但补的方式是**显式命令**
    /// （「移除追踪」传 <c>ViewClosePolicy.Remove()</c> 覆盖），不是改默认策略。
    /// 默认策略保持 Hide 是对的：关标签页应该只隐藏，用户还能唤回。
    /// </para>
    /// <para>
    /// 因此这条断言仍然成立，且现在钉的是「默认策略没被 2c 顺手改坏」。
    /// 真正验 Remove 路径的是 <see cref="Removing_An_Instance_Unregisters_It_From_The_FanOut"/>。
    /// </para>
    /// </summary>
    [Fact]
    public void Publisher_Bearing_Views_Currently_Have_No_Remove_Policy()
    {
        RunSta(() =>
        {
            var shell = NewShell(NewStore());
            try
            {
                ShowShell(shell);
                var vm = (AppShellViewModel)shell.DataContext;
                vm.ShowSignalsCommand.Execute(null);
                Pump();

                // 关闭后两个视图都还在（Hide 语义），发布者也因此都必须活着。
                shell.ViewController!.TryClose("trace", _ => true);
                shell.ViewController.TryClose("signal.data", _ => true);

                shell.TraceSelectionPublisher!.IsDisposed.Should().BeFalse(
                    "trace 当前是 Hide 策略，实例还在");
                shell.SignalSelectionPublisher!.IsDisposed.Should().BeFalse(
                    "signal.data 当前是 Hide 策略，实例还在");
            }
            finally { shell.Close(); }
        });
    }

    /// <summary>
    /// 2b Task 8：Hide 不得释放发布者——实例还能唤回，它的订阅必须保留。
    /// 这条钉住「移除才释放」的边界，防止把 Dispose 挂到 Hide 路径上。
    /// </summary>
    [Fact]
    public void Hiding_A_View_Keeps_Its_Publisher_Alive()
    {
        RunSta(() =>
        {
            var shell = NewShell(NewStore());
            try
            {
                ShowShell(shell);
                var vm = (AppShellViewModel)shell.DataContext;
                vm.ShowSignalsCommand.Execute(null);
                Pump();

                var publisher = shell.SignalSelectionPublisher;
                publisher.Should().NotBeNull("先决条件：接线后发布者存在");
                shell.ViewController!.TryClose("signal.data", _ => true);

                publisher!.IsDisposed.Should().BeFalse("Hide 只是折叠，实例还能唤回");
            }
            finally { shell.Close(); }
        });
    }

    // ---- 第 5 批：XCP 工作区迁移（移动/隐藏/关闭/回放写回守卫）----

    [Fact]
    public void Restore_With_Legacy_Script_Selection_Does_Not_Materialize_The_Floating_Script()
    {
        RunSta(() =>
        {
            var store = NewStore();
            store.Set(new LayoutStateDto(
                RightPanelWidth: 300,
                SelectedMainTabIndex: AppShellViewModel.ScriptTabIndex,
                // 右栏索引非 0：恢复右栏时不得让 EnsureMainViewActivated 误以为
                // 主区域已经点亮（H1）。
                SelectedRightTabIndex: 2));
            var shell = NewShell(store);
            try
            {
                ShowShell(shell);

                shell.ViewController!.StateOf("script").Should()
                    .Be(ViewInstanceState.NotCreated,
                    "旧 SelectedMainTabIndex 指向浮动脚本时，启动不得自动物化");
                shell.DockHost!.IsAttached("script").Should().BeFalse();
                shell.MainDock.FloatingWindows.Should().BeEmpty(
                    "启动阶段不得弹出浮动脚本窗口");
                shell.ViewController.StateOf("trace").Should()
                    .Be(ViewInstanceState.Visible,
                    "主区域必须落到默认骨架内的第一个可见视图，不能空白");
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void Hidden_Docked_Main_Tabs_Do_Not_Fall_Back_To_The_Floating_Script()
    {
        RunSta(() =>
        {
            var store = NewStore();
            store.Set(new LayoutStateDto(
                RightPanelWidth: 300,
                SelectedMainTabIndex: 0,
                SelectedRightTabIndex: 0,
                CompactTables: false,
                VisibleMainTabs: "D"));
            var shell = NewShell(store);
            try
            {
                ShowShell(shell);

                shell.ViewController!.StateOf("dbc").Should()
                    .Be(ViewInstanceState.Visible, "只保留 DBC 时启动应落到 DBC");
                shell.ViewController.StateOf("script").Should()
                    .Be(ViewInstanceState.NotCreated,
                    "不得用浮动脚本兜底");
                shell.MainDock.FloatingWindows.Should().BeEmpty();
            }
            finally { shell.Close(); }
        });
    }

    // ---- 第 7 批：HIL / ECU Editor 工作区语义 ----

    private static void EnsureHilResources()
    {
        Application.Current!.Resources["EmptyStringToVisibilityConverter"] =
            new PeakCan.Host.App.Composition.Converters.EmptyStringToVisibilityConverter();
        Application.Current.Resources["BoolToVis"] =
            new PeakCan.Host.App.Composition.Converters.BooleanToVisibilityConverter();
    }

    private static void WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return;
            Pump();
            Thread.Sleep(10);
        }
        throw new TimeoutException("condition not met in time");
    }

    [Fact]
    public void Script_First_Open_Floats_With_The_Catalog_Title()
    {
        RunSta(() =>
        {
            var shellVm = AppShellViewModelTests.NewVm();
            var shell = NewShell(NewStore(), shellVm);
            try
            {
                ShowShell(shell);
                shellVm.ShowScriptCommand.Execute(null);
                Pump();

                var anchorable = FindAnchorable(shell.MainDock, "script");
                anchorable.IsFloating.Should().BeTrue("脚本默认 Floating");
                anchorable.Title.Should().Be("脚本",
                    "首次物化后必须补目录标题，不能停留在原始实例 ID");
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void Active_View_Change_Feeds_The_Page_Projection_Including_The_Right_Panel()
    {
        RunSta(() =>
        {
            var shellVm = AppShellViewModelTests.NewVm();
            var shell = NewShell(NewStore(), shellVm);
            try
            {
                ShowShell(shell);
                shellVm.ShowScriptCommand.Execute(null);
                Pump();
                shellVm.ActivePageViewInstanceId.Should().Be("script");

                var mainBefore = shellVm.ActiveViewInstanceId;
                shellVm.ShowSendCommand.Execute(null);
                Pump();

                shellVm.ActivePageViewInstanceId.Should().Be("send",
                    "右栏激活也要更新快捷键分派的投影");
                shellVm.ActiveViewInstanceId.Should().Be(mainBefore,
                    "顶部主区域数据来源不得因点右栏跳走");
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void Script_Move_Keeps_The_Same_View_And_Navigation_Count()
    {
        RunSta(() =>
        {
            var shellVm = AppShellViewModelTests.NewVm();
            var shell = NewShell(NewStore(), shellVm);
            try
            {
                ShowShell(shell);
                shellVm.ShowScriptCommand.Execute(null);
                Pump();
                var view = shell.DockHost!.GetView("script")
                    .Should().BeOfType<ScriptView>().Which;
                // 等首次页面导航完成再记录基线；否则会测到“初次加载尚未完成”
                // 而不是“移动导致重新导航”。
                WaitUntil(() => view.NavigationCountForTest > 0, 10_000);
                var navigations = view.NavigationCountForTest;

                shell.DockHost.Detach("script");
                WaitUntilFloating(FindAnchorable(shell.MainDock, "script"));
                shell.DockHost.Reattach("script");
                Pump();

                shell.DockHost.GetView("script").Should().BeSameAs(view,
                    "浮动/停回不得重建脚本视图");
                view.NavigationCountForTest.Should().Be(navigations,
                    "移动不得重新 NavigateToString（会丢光标/选区/撤销历史）");
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void Hil_Hide_Does_Not_Cancel_The_Running_Suite()
    {
        RunSta(() =>
        {
            var runner = Substitute.For<IHilRunnerService>();
            var tcs = new TaskCompletionSource<TestSuiteResult>();
            CancellationToken? runToken = null;
            runner.RunAsync(Arg.Any<HilRunRequest>(), Arg.Any<IProgress<TestProgress>>(),
                    Arg.Do<CancellationToken>(t => runToken = t))
                .Returns(tcs.Task);
            var hil = new HilViewModel(
                runner, NullLogger<HilViewModel>.Instance,
                Substitute.For<IFileDialogService>(),
                Substitute.For<IHilAnalysisService>(),
                Substitute.For<IHilReportService>());
            var shellVm = AppShellViewModelTests.NewVm(hilVm: hil);
            var shell = NewShell(NewStore(), shellVm);
            try
            {
                EnsureHilResources();
                ShowShell(shell);
                shellVm.ShowHilCommand.Execute(null);
                Pump();
                shell.ViewController!.StateOf("hil").Should().Be(ViewInstanceState.Visible);
                FindAnchorable(shell.MainDock, "hil").IsFloating.Should().BeTrue(
                    "HIL 默认 Floating，首次打开必须浮动");
                shell.DockHost!.GetViewModel("hil").Should().BeSameAs(hil);
                FindAnchorable(shell.MainDock, "hil").Title.Should().Be("HIL 测试",
                    "首次物化的浮动视图必须使用目录标题，不能显示原始实例 ID");

                _ = hil.RunAsync();
                WaitUntil(() => hil.IsRunning);

                // 走真实关闭策略（hil=Hide），不是直接 SetVisible——否则把策略
                // 改成 RemoveWithStop 这条用例仍会绿。
                shell.ViewController.TryClose("hil", (_, _) => true).Should().BeTrue();
                Pump();
                shell.ViewController.StateOf("hil").Should().Be(ViewInstanceState.Hidden);

                tcs.Task.IsCompleted.Should().BeFalse("Hide 不是停止，运行任务必须仍在跑");
                hil.IsRunning.Should().BeTrue("视图隐藏后 HIL 仍在运行");
                runToken!.Value.IsCancellationRequested.Should().BeFalse(
                    "隐藏视图不得取消 HIL 运行 token");

                tcs.SetResult(new TestSuiteResult("S", 1, 1, 0, 0, 1, [], []));
                WaitUntil(() => !hil.IsRunning);
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void Hil_Panel_State_Is_Applied_Once_And_Saved_On_Hide()
    {
        RunSta(() =>
        {
            var suitePath = Path.Combine(Path.GetTempPath(), $"hil-{Guid.NewGuid():N}.suite.json");
            File.WriteAllText(suitePath, """{"cases":[{"id":"a","name":"A"}]}""");
            var storePath = Path.Combine(Path.GetTempPath(), $"hil-panel-{Guid.NewGuid():N}.json");
            try
            {
                var store = new HilPanelStateStore(NullLogger<HilPanelStateStore>.Instance, storePath);
                store.Set(new HilPanelStateDto(
                    "TraceReplay", "dbc.dbc", suitePath, "trace.asc", "ecu.ecu.json", "", "",
                    false, true, false, ["a"], null));

                var hil = new HilViewModel(
                    Substitute.For<IHilRunnerService>(), NullLogger<HilViewModel>.Instance,
                    Substitute.For<IFileDialogService>(),
                    Substitute.For<IHilAnalysisService>(),
                    Substitute.For<IHilReportService>());
                var shellVm = AppShellViewModelTests.NewVm(hilVm: hil, hilPanelStateStore: store);
                var shell = NewShell(NewStore(), shellVm, hilPanelStateStore: store);
                try
                {
                    EnsureHilResources();
                    ShowShell(shell);
                    shellVm.ShowHilCommand.Execute(null);
                    WaitUntil(() => hil.SuitePath == suitePath);
                    hil.AvailableCases.Single(c => c.Id == "a").IsSelected.Should().BeTrue();
                    var view = shell.DockHost!.GetView("hil").Should().BeOfType<HilView>().Which;
                    view.PanelStateApplyCountForTest.Should().Be(1,
                        "首次挂载只应用一次面板状态");

                    hil.DbcPath = "changed.dbc";
                    // 移动/停回不得用磁盘旧值覆盖用户刚改的路径。
                    shell.DockHost.Detach("hil");
                    WaitUntilFloating(FindAnchorable(shell.MainDock, "hil"));
                    shell.DockHost.Reattach("hil");
                    Pump();
                    shell.DockHost.GetView("hil").Should().BeSameAs(view,
                        "移动不得重建 HIL 视图");
                    view.PanelStateApplyCountForTest.Should().Be(1,
                        "移动/停回不得重复 Apply 面板状态");
                    hil.DbcPath.Should().Be("changed.dbc",
                        "移动/停回不得用磁盘旧值覆盖用户刚改的路径");

                    shell.ViewController!.SetVisible("hil", visible: false);
                    Pump();
                    store.Get()!.DbcPath.Should().Be("changed.dbc",
                        "隐藏时应写回当前面板状态");
                }
                finally { shell.Close(); }
            }
            finally
            {
                if (File.Exists(suitePath)) File.Delete(suitePath);
                if (File.Exists(storePath)) File.Delete(storePath);
            }
        });
    }

    [Fact]
    public void Hil_Panel_State_Is_Captured_On_Confirmed_Exit_But_Not_On_Cancel()
    {
        RunSta(() =>
        {
            var storePath = Path.Combine(Path.GetTempPath(), $"hil-exit-{Guid.NewGuid():N}.json");
            try
            {
                var store = new HilPanelStateStore(NullLogger<HilPanelStateStore>.Instance, storePath);
                store.Set(new HilPanelStateDto(
                    "TraceReplay", "old.dbc", "", "", "", "", "",
                    false, true, false, [], null));
                var hil = new HilViewModel(
                    Substitute.For<IHilRunnerService>(), NullLogger<HilViewModel>.Instance,
                    Substitute.For<IFileDialogService>(),
                    Substitute.For<IHilAnalysisService>(),
                    Substitute.For<IHilReportService>());
                var prompt = Substitute.For<IMessageBoxPrompt>();
                prompt.Confirm(default!, default!, default).ReturnsForAnyArgs(false);
                var shellVm = AppShellViewModelTests.NewVm(hilVm: hil, hilPanelStateStore: store);
                var shell = NewShell(NewStore(), shellVm, hilPanelStateStore: store);
                shell.Prompt = prompt;
                try
                {
                    EnsureHilResources();
                    ShowShell(shell);
                    shellVm.ShowHilCommand.Execute(null);
                    WaitUntil(() => hil.DbcPath == "old.dbc");
                    hil.DbcPath = "changed.dbc";
                    hil.IsRunning = true; // 制造退出风险，让首次 Close 走到确认

                    shell.Close();
                    Pump();
                    shell.IsVisible.Should().BeTrue();
                    store.Get()!.DbcPath.Should().Be("old.dbc",
                        "取消退出时不得提前写盘");

                    hil.IsRunning = false;
                    prompt.Confirm(default!, default!, default).ReturnsForAnyArgs(true);
                    shell.Close();
                    Pump();
                    store.Get()!.DbcPath.Should().Be("changed.dbc",
                        "确认退出后才捕获 HIL 面板状态");
                }
                finally
                {
                    if (shell.IsVisible) shell.Close();
                }
            }
            finally { if (File.Exists(storePath)) File.Delete(storePath); }
        });
    }

    [Fact]
    public void EcuEditor_Close_Resets_Only_After_Confirmed_Removal()
    {
        RunSta(() =>
        {
            var editor = new EcuScriptEditorViewModel(
                Substitute.For<IFileDialogService>(),
                Substitute.For<IMessageBoxPrompt>(),
                NullLogger<EcuScriptEditorViewModel>.Instance);
            editor.EditorText = "dirty";
            var shellVm = AppShellViewModelTests.NewVm(ecuEditorVm: editor);
            var shell = NewShell(NewStore(), shellVm);
            try
            {
                ShowShell(shell);
                shellVm.ShowEcuScriptEditorCommand.Execute(null);
                Pump();
                shell.ViewController!.StateOf("ecu.editor").Should().Be(ViewInstanceState.Visible);
                FindAnchorable(shell.MainDock, "ecu.editor").Title.Should()
                    .Be("ECU 脚本编辑器");

                shell.ViewController.TryClose("ecu.editor", (_, _) => false)
                    .Should().BeFalse("用户取消确认");
                editor.EditorText.Should().Be("dirty", "取消关闭不得清空内容");

                shell.ViewController.TryClose("ecu.editor", (_, _) => true)
                    .Should().BeTrue();
                editor.EditorText.Should().Be("", "确认并成功移除后才 Reset");
                editor.HasUnsavedChanges.Should().BeFalse();
            }
            finally { shell.Close(); }
        });
    }

    // ---- 第 6 批：MultiFrame 浮动/后台语义、Bench 移动锁回与关闭 ----

    private static void EnsureBoolToVisibilityResource()
    {
        if (!Application.Current!.Resources.Contains("BoolToVis"))
        {
            Application.Current.Resources["BoolToVis"] =
                new PeakCan.Host.App.Composition.Converters.BooleanToVisibilityConverter();
        }
        // DbcView 行详情里的 ByteLayoutView 需要这个调色板转换器；测试不加载 App.xaml。
        if (!Application.Current.Resources.Contains("ByteLayoutPaletteBrush"))
        {
            Application.Current.Resources["ByteLayoutPaletteBrush"] =
                new PeakCan.Host.App.Composition.Converters.ByteLayoutPaletteBrushConverter();
        }
    }

    [Fact]
    public void MultiFrame_First_Open_Floats_And_Hide_Keeps_The_Sequence_Running()
    {
        RunSta(() =>
        {
            var send = new BlockingSendService();
            var multiFrame = new MultiFrameSendViewModel(new SequenceSendService(send));
            var shellVm = AppShellViewModelTests.NewVm(multiFrameVmOverride: multiFrame);
            var shell = NewShell(NewStore(), shellVm);
            try
            {
                ShowShell(shell);
                shellVm.OpenMultiFrameCommand.Execute(null);
                Pump();

                var anchorable = FindAnchorable(shell.MainDock, "multiframe");
                anchorable.IsFloating.Should().BeTrue(
                    "默认 Floating 的视图首次从菜单打开时必须浮动，而不是停靠");
                var view = shell.DockHost!.GetView("multiframe");
                shell.DockHost.GetViewModel("multiframe").Should().BeSameAs(
                    shellVm.MultiFrameSend, "视图必须复用 DI 单例 VM");

                // RunSta 不一定安装 WPF SynchronizationContext；显式装上，
                // 让序列续体回到 STA，而不是在线程池上触发 CanExecuteChanged。
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                multiFrame.SendCommand.Execute(null);
                send.Started.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                multiFrame.IsRunning.Should().BeTrue("前置：真实序列已在跑");

                shell.ViewController!.TryClose("multiframe", _ => true).Should().BeTrue();
                multiFrame.IsRunning.Should().BeTrue(
                    "关闭/隐藏批量发送视图不得停止序列；全局 Stop 才是停止入口");

                send.Release.TrySetResult();
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (multiFrame.IsRunning && DateTime.UtcNow < deadline) Pump();
                multiFrame.IsRunning.Should().BeFalse("放行后序列应正常收尾");

                shellVm.OpenMultiFrameCommand.Execute(null);
                Pump();
                shell.DockHost.GetView("multiframe").Should().BeSameAs(view,
                    "重新打开不得重建视图实例");
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void MultiFrame_Floating_Window_Close_Goes_Through_The_Close_Policy()
    {
        RunSta(() =>
        {
            var shellVm = AppShellViewModelTests.NewVm();
            var shell = NewShell(NewStore(), shellVm);
            try
            {
                ShowShell(shell);
                shellVm.OpenMultiFrameCommand.Execute(null);
                Pump();

                shellVm.MultiFrameSend.IsRunning = true;
                var floating = shell.MainDock.FloatingWindows.Single();

                // 模拟用户点标题栏 X：库因 CanClose/CanHide=false 会取消，
                // 宿主必须翻译成 CloseRequested，由控制器按 Hide 策略处理。
                floating.Close();
                Pump();

                shell.ViewController!.StateOf("multiframe")
                    .Should().Be(ViewInstanceState.Hidden,
                        "浮动窗 X 必须走关闭策略（multiframe=Hide），不能被库静默吞掉");
                floating.IsVisible.Should().BeFalse(
                    "隐藏后不得留下一个空的浮动窗壳");
                shellVm.MultiFrameSend.IsRunning.Should().BeTrue(
                    "隐藏浮动窗不得停止序列");
                shell.DockHost!.IsAttached("multiframe").Should().BeTrue(
                    "Hide 保留实例，可重新唤回");

                shellVm.OpenMultiFrameCommand.Execute(null);
                Pump();
                shell.ViewController.StateOf("multiframe")
                    .Should().Be(ViewInstanceState.Visible, "再次激活必须能唤回");
                shellVm.MultiFrameSend.IsRunning.Should().BeTrue();
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void MultiFrame_First_Materialize_Before_Host_Loaded_Does_Not_Throw()
    {
        RunSta(() =>
        {
            var shellVm = AppShellViewModelTests.NewVm();
            var shell = NewShell(NewStore(), shellVm);
            var exercised = false;
            try
            {
                shell.SourceInitialized += (_, _) =>
                {
                    shell.DockHost.Should().NotBeNull();
                    // 宿主尚未 Loaded：Materialize 会 Attach 后 Detach；Activate 不得
                    // 因「浮动控件还没创建」抛 InvalidOperationException。
                    shell.ViewController!.Activate("multiframe");
                    FindAnchorable(shell.MainDock, "multiframe").IsFloating
                        .Should().BeTrue("Detach 返回即浮动模型成立");
                    exercised = true;
                };

                Application.Current!.MainWindow = shell;
                shell.Show();
                Pump();

                exercised.Should().BeTrue("前置：未 Loaded 的首次物化分支确实走到");
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void Bench_Detach_Reattach_Keeps_Cards_And_Locks_Graphics()
    {
        RunSta(() =>
        {
            using var bench = new BenchPanelHarness();
            var shellVm = AppShellViewModelTests.NewVm(benchVm: bench.Vm);
            var shell = NewShell(NewStore(), shellVm);
            try
            {
                EnsureBoolToVisibilityResource();
                ShowShell(shell);
                bench.Vm.AddSignals(new[] { (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
                var card = bench.Vm.Groups[0].Cards.Single();
                card.Value = 42;
                card.IsGraphicallyUnlocked = true;

                shellVm.ShowBenchPanelCommand.Execute(null);
                Pump();

                var view = shell.DockHost!.GetView("bench");
                shell.DockHost.GetViewModel("bench").Should().BeSameAs(bench.Vm);
                shell.DockHost.Detach("bench");
                WaitUntilFloating(FindAnchorable(shell.MainDock, "bench"));

                card.IsGraphicallyUnlocked.Should().BeFalse(
                    "移出视觉树/切走视图必须锁回图形编辑态");

                shell.DockHost.Reattach("bench");
                Pump();

                shell.DockHost.GetView("bench").Should().BeSameAs(view, "移动不重建视图");
                shell.DockHost.GetViewModel("bench").Should().BeSameAs(bench.Vm);
                card.Value.Should().Be(42, "锁回不得丢卡片值");
                card.IsGraphicallyUnlocked.Should().BeFalse(
                    "停回后仍需保持锁定，除非用户再次显式解锁");
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void Bench_Floating_Window_Close_Removes_And_Stops()
    {
        RunSta(() =>
        {
            using var bench = new BenchPanelHarness();
            var shellVm = AppShellViewModelTests.NewVm(benchVm: bench.Vm);
            var shell = NewShell(NewStore(), shellVm);
            try
            {
                EnsureBoolToVisibilityResource();
                ShowShell(shell);
                bench.Vm.AddSignals(new[] { (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
                var card = bench.Vm.Groups[0].Cards.Single();
                card.IsArmed = true;
                card.IsGraphicallyUnlocked = true;

                shellVm.ShowBenchPanelCommand.Execute(null);
                Pump();
                shell.DockHost!.Detach("bench");
                WaitUntilFloating(FindAnchorable(shell.MainDock, "bench"));

                var floating = shell.MainDock.FloatingWindows.Single();
                floating.Close();
                Pump();

                shell.ViewController!.StateOf("bench")
                    .Should().Be(ViewInstanceState.Removed,
                        "浮动 bench 的 X 必须走 RemoveWithStop，而不是被库吞掉");
                bench.Scheduler.Status.IsRunning.Should().BeFalse();
                card.IsArmed.Should().BeFalse("RemoveWithStop 必须清武装");
                card.IsGraphicallyUnlocked.Should().BeFalse("RemoveWithStop 必须锁回");
                shell.DockHost.IsAttached("bench").Should().BeFalse();
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void Bench_Close_Stops_Disarms_And_Locks_But_Keeps_Cards()
    {
        RunSta(() =>
        {
            using var bench = new BenchPanelHarness();
            var shellVm = AppShellViewModelTests.NewVm(benchVm: bench.Vm);
            var shell = NewShell(NewStore(), shellVm);
            try
            {
                EnsureBoolToVisibilityResource();
                ShowShell(shell);
                bench.Vm.AddSignals(new[] { (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
                var card = bench.Vm.Groups[0].Cards.Single();
                card.Value = 7;
                card.IsArmed = true;
                card.IsGraphicallyUnlocked = true;

                shellVm.ShowBenchPanelCommand.Execute(null);
                Pump();

                shell.ViewController!.TryClose("bench", _ => true).Should().BeTrue();

                shell.DockHost!.IsAttached("bench").Should().BeFalse("关闭策略是 Remove");
                bench.Scheduler.Status.IsRunning.Should().BeFalse();
                card.IsArmed.Should().BeFalse("关闭视图必须清武装");
                card.IsGraphicallyUnlocked.Should().BeFalse("关闭视图必须锁回");
                card.Value.Should().Be(7, "关闭视图不得删除卡片或值");
                bench.Vm.Groups.SelectMany(g => g.Cards).Should().Contain(card);
            }
            finally { shell.Close(); }
        });
    }

    // ---- 第 6b 批：DBC / Stats / Record 移动与关闭语义 ----

    [Fact]
    public void ByteLayout_Popup_Closes_When_The_View_Is_Hidden_Or_Unloaded()
    {
        RunSta(() =>
        {
            // 测试不加载 App.xaml；ByteLayoutView 的调色板转换器由 App 资源提供。
            Application.Current!.Resources["ByteLayoutPaletteBrush"] =
                new PeakCan.Host.App.Composition.Converters.ByteLayoutPaletteBrushConverter();
            var view = new ByteLayoutView();
            var window = new Window
            {
                Content = view,
                Width = 320,
                Height = 240,
                ShowActivated = false,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -32000,
                Top = -32000,
            };
            try
            {
                window.Show();
                Pump();
                var popup = (Popup)view.FindName("CellPopup")!;
                popup.PlacementTarget = view;
                popup.Placement = PlacementMode.Top;

                popup.IsOpen = true;
                window.Hide();
                Pump();
                popup.IsOpen.Should().BeFalse(
                    "DBC 视图隐藏后不得留下脱离父窗口的位布局 Popup");

                window.Show();
                Pump();
                popup.IsOpen = true;
                window.Content = null;
                Pump();
                popup.IsOpen.Should().BeFalse("Unloaded 后 Popup 必须关闭");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Dbc_Detach_Reattach_Keeps_Search_Selection_And_Mux()
    {
        RunSta(() =>
        {
            var dbcService = new DbcService(NullLogger<DbcService>.Instance);
            var dbcVm = new DbcViewModel(
                dbcService, new SignalViewModel(), NullLogger<DbcViewModel>.Instance);
            var shellVm = AppShellViewModelTests.NewVm(dbcVm: dbcVm);
            var shell = NewShell(NewStore(), shellVm);
            try
            {
                EnsureBoolToVisibilityResource();
                ShowShell(shell);
                RaiseDbcLoaded(dbcService, MuxMessage());

                shellVm.ShowDbcCommand.Execute(null);
                Pump();

                dbcVm.SearchText = "Mux";
                var selected = dbcVm.FilteredMessages.Single();
                dbcVm.SelectedMessage = selected;
                dbcVm.SelectedMuxValue = 1;

                shell.DockHost!.Detach("dbc");
                WaitUntilFloating(FindAnchorable(shell.MainDock, "dbc"));
                shell.DockHost.Reattach("dbc");
                Pump();

                shell.DockHost.GetViewModel("dbc").Should().BeSameAs(dbcVm,
                    "移动只换承载位置，不重建 DBC VM");
                dbcVm.SearchText.Should().Be("Mux", "搜索条件不得因移动丢失");
                dbcVm.SelectedMessage.Should().BeSameAs(selected, "选中消息不得因移动丢失");
                dbcVm.SelectedMuxValue.Should().Be((ushort?)1, "mux 分支不得因移动回退");
                dbcVm.LayoutSnapshot!.EffectiveMuxValue.Should().Be((ushort?)1);
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void Stats_Detach_Reattach_Keeps_The_Vm_And_Series_Points()
    {
        RunSta(() =>
        {
            var shellVm = AppShellViewModelTests.NewVm();
            var shell = NewShell(NewStore(), shellVm);
            try
            {
                ShowShell(shell);
                var stats = shellVm.StatsViewModel;
                var pointsBefore = stats.FpsSeries.Count;
                stats.FpsSeries.Add(12.5);
                stats.FpsSeries.Add(13.5);
                var plot = stats.PlotModel;

                shellVm.ShowStatsCommand.Execute(null);
                Pump();

                shell.DockHost!.Detach("stats");
                WaitUntilFloating(FindAnchorable(shell.MainDock, "stats"));
                shell.DockHost.Reattach("stats");
                Pump();

                shell.DockHost.GetViewModel("stats").Should().BeSameAs(stats,
                    "移动不得重建 Stats VM");
                stats.PlotModel.Should().BeSameAs(plot, "PlotModel 引用不得因移动替换");
                stats.FpsSeries.Should().HaveCount(pointsBefore + 2,
                    "移动不得清空 1 Hz 采样窗口");
                stats.FpsSeries[^2].Should().Be(12.5);
                stats.FpsSeries[^1].Should().Be(13.5);
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void Record_Detach_Reattach_And_Close_Keep_The_Recording_Session()
    {
        RunSta(() =>
        {
            var rec = new RecordService(NullLogger<RecordService>.Instance);
            var recordVm = new RecordViewModel(rec, NullLogger<RecordViewModel>.Instance)
            {
                OutputPath = Path.Combine(Path.GetTempPath(), $"pch-rec-{Guid.NewGuid():N}.asc"),
                Format = RecordService.RecordFormat.Asc,
                IsArmed = true,
            };
            var shellVm = AppShellViewModelTests.NewVm(recordVm: recordVm);
            var shell = NewShell(NewStore(), shellVm);
            try
            {
                ShowShell(shell);
                recordVm.StartCommand.Execute(null);
                rec.IsRecording.Should().BeTrue("前置：录制已开始");

                shellVm.ToggleRecordingPanelCommand.Execute(null);
                Pump();
                var view = shell.DockHost!.GetView("record");

                shell.DockHost.Detach("record");
                WaitUntilFloating(FindAnchorable(shell.MainDock, "record"));
                shell.DockHost.Reattach("record");
                Pump();

                shell.DockHost.GetView("record").Should().BeSameAs(view,
                    "移动不得重建 RecordView");
                shell.DockHost.GetViewModel("record").Should().BeSameAs(recordVm,
                    "移动不得重建 RecordViewModel");
                recordVm.OutputPath.Should().NotBeNullOrWhiteSpace();
                recordVm.IsArmed.Should().BeTrue("移动不得丢武装状态");
                rec.IsRecording.Should().BeTrue("移动不得停录");

                shell.ViewController!.TryClose("record", _ => true).Should().BeTrue();
                rec.IsRecording.Should().BeTrue(
                    "关闭录制视图只是隐藏界面；全局 Stop 才是停止入口");

                shellVm.ToggleRecordingPanelCommand.Execute(null);
                Pump();
                shell.DockHost.GetView("record").Should().BeSameAs(view,
                    "隐藏后重新打开不得重建视图");
                rec.IsRecording.Should().BeTrue();

                // 真实参与者：全局 Stop 必须停录。
                Action<Action> marshal = action => action();
                var participant = new PeakCan.Host.App.Services.Measurement.RecordParticipant(
                    rec, recordVm, marshal);
                participant.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
                rec.IsRecording.Should().BeFalse("全局 Stop 停止录制并写 footer");
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void Record_Toolbar_Toggle_Activates_And_Hides_The_View()
    {
        RunSta(() =>
        {
            var shellVm = AppShellViewModelTests.NewVm();
            var shell = NewShell(NewStore(), shellVm);
            try
            {
                ShowShell(shell);
                shell.ViewController!.StateOf("record").Should().Be(
                    ViewInstanceState.NotCreated, "录制视图默认不物化");

                shellVm.ToggleRecordingPanelCommand.Execute(null);
                Pump();

                shell.ViewController.StateOf("record").Should().Be(ViewInstanceState.Visible);
                shellVm.IsRecordingPanelOpen.Should().BeTrue("工具栏镜像随控制器状态更新");
                var view = shell.DockHost!.GetView("record");
                shell.DockHost.GetViewModel("record").Should().BeSameAs(shellVm.RecordingPanel);

                shellVm.ToggleRecordingPanelCommand.Execute(null);
                Pump();
                shell.ViewController.StateOf("record").Should().Be(ViewInstanceState.Hidden);
                shellVm.IsRecordingPanelOpen.Should().BeFalse();

                shellVm.ToggleRecordingPanelCommand.Execute(null);
                Pump();
                shell.ViewController.StateOf("record").Should().Be(ViewInstanceState.Visible);
                shellVm.IsRecordingPanelOpen.Should().BeTrue();
                shell.DockHost.GetView("record").Should().BeSameAs(view,
                    "显示→隐藏→再显示不得重建视图");
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void Record_External_Close_Writeback_Does_Not_Reenter()
    {
        RunSta(() =>
        {
            var shellVm = AppShellViewModelTests.NewVm();
            var shell = NewShell(NewStore(), shellVm);
            try
            {
                ShowShell(shell);
                shellVm.ToggleRecordingPanelCommand.Execute(null);
                Pump();
                shellVm.IsRecordingPanelOpen.Should().BeTrue();

                shell.ViewController!.TryClose("record", _ => true).Should().BeTrue();
                Pump();

                shell.ViewController.StateOf("record").Should().Be(ViewInstanceState.Hidden);
                shellVm.IsRecordingPanelOpen.Should().BeFalse(
                    "外部关闭必须回写镜像，且回写不得再次触发隐藏/激活");
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void Record_Toggle_Recreates_A_Removed_View_With_The_Same_Vm()
    {
        RunSta(() =>
        {
            var shellVm = AppShellViewModelTests.NewVm();
            var shell = NewShell(NewStore(), shellVm);
            try
            {
                ShowShell(shell);
                shellVm.ToggleRecordingPanelCommand.Execute(null);
                Pump();
                var oldView = shell.DockHost!.GetView("record");

                // 显式移除（Remove 策略）后，Toggle 必须重新物化，而不是对着 Removed 空转。
                shell.ViewController!.TryClose(
                    "record", _ => true, ViewClosePolicy.Remove()).Should().BeTrue();
                Pump();
                shell.ViewController.StateOf("record").Should().Be(ViewInstanceState.Removed);
                shellVm.IsRecordingPanelOpen.Should().BeFalse();

                shellVm.ToggleRecordingPanelCommand.Execute(null);
                Pump();

                shell.ViewController.StateOf("record").Should().Be(ViewInstanceState.Visible);
                shell.DockHost.GetViewModel("record").Should().BeSameAs(shellVm.RecordingPanel,
                    "重新物化必须复用同一个 RecordViewModel 单例");
                shell.DockHost.GetView("record").Should().NotBeSameAs(oldView,
                    "Removed 后视图实例已销毁，重新物化会新建控件");
                shellVm.IsRecordingPanelOpen.Should().BeTrue();
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void Record_Visibility_Uses_Controller_State_Not_Lagging_Property()
    {
        RunSta(() =>
        {
            var shellVm = AppShellViewModelTests.NewVm();
            var shell = NewShell(NewStore(), shellVm);
            try
            {
                ShowShell(shell);
                shellVm.ToggleRecordingPanelCommand.Execute(null);
                Pump();
                shell.ViewController!.StateOf("record").Should().Be(ViewInstanceState.Visible);

                // 镜像被外部改坏：控制器说 Visible，Toggle 必须执行 Hide。
                shellVm.IsRecordingPanelOpen = false;
                shellVm.ToggleRecordingPanelCommand.Execute(null);
                Pump();
                shell.ViewController.StateOf("record").Should().Be(ViewInstanceState.Hidden,
                    "Toggle 必须以控制器状态为真值，不能读滞后的镜像");

                // 反向：控制器 Hidden、镜像被改成 true，Toggle 必须重新显示。
                shellVm.IsRecordingPanelOpen = true;
                shellVm.ToggleRecordingPanelCommand.Execute(null);
                Pump();
                shell.ViewController.StateOf("record").Should().Be(ViewInstanceState.Visible);
                shellVm.IsRecordingPanelOpen.Should().BeTrue();
            }
            finally { shell.Close(); }
        });
    }

    // 6b：DBC 移动用例需要主动广播 DbcLoaded；反射调用避免给生产服务开测试专用 API。
    private static void RaiseDbcLoaded(DbcService service, params PeakCan.HIL.Core.Dbc.Message[] messages)
    {
        var doc = new PeakCan.HIL.Core.Dbc.DbcDocument(
            "", new List<PeakCan.HIL.Core.Dbc.Node>(), messages,
            new Dictionary<uint, PeakCan.HIL.Core.Dbc.Message>(),
            new Dictionary<string, PeakCan.HIL.Core.Dbc.ValueTable>());
        typeof(DbcService).GetEvent(nameof(DbcService.DbcLoaded))!.RaiseMethod(service, doc);
    }

    private static PeakCan.HIL.Core.Dbc.Message MuxMessage()
    {
        var sig = (string name, ushort start, bool muxor, bool muxed, ushort? mux) =>
            new PeakCan.HIL.Core.Dbc.Signal(
                name, start, 8, PeakCan.HIL.Core.Dbc.ByteOrder.LittleEndian,
                PeakCan.HIL.Core.Dbc.ValueType.Unsigned, 1, 0, 0, 0,
                "", Array.Empty<string>(), muxor, muxed, mux);
        return new PeakCan.HIL.Core.Dbc.Message(
            0x100, "MuxMsg", 8, "ECU",
            new List<PeakCan.HIL.Core.Dbc.Signal>
            {
                sig("Mode", 0, true, false, null),
                sig("A", 8, false, true, 0),
                sig("B", 16, false, true, 1),
            }, true, 0);
    }

    [Fact]
    public void Xcp_Detach_Reattach_Keeps_Vm_And_Tab_State()
    {
        RunSta(() =>
        {
            var xcp = new XcpViewModel();
            var shellVm = AppShellViewModelTests.NewVm(xcpVm: xcp);
            var shell = NewShell(NewStore(), shellVm);
            try
            {
                ShowShell(shell);
                shellVm.ShowXcpCommand.Execute(null);
                Pump();

                var view = (FrameworkElement)shell.DockHost!.GetView("xcp.realtime");
                var viewModel = shell.DockHost.GetViewModel("xcp.realtime");
                var tab = (TabControl)view.FindName("MainTabControl")!;
                tab.SelectedIndex = XcpViewModel.ReplayTabIndex;
                Pump();
                xcp.SelectedMainTabIndex.Should().Be(XcpViewModel.ReplayTabIndex,
                    "前置：控件切页已同步到 VM");

                xcp.Acquisition.IsAcquiring = true;
                var cardsBefore = xcp.Cards;
                var anchorable = FindAnchorable(shell.MainDock, "xcp.realtime");
                anchorable.IsFloating.Should().BeFalse("前置：Detach 之前不浮动");

                shell.DockHost.Detach("xcp.realtime");
                WaitUntilFloating(anchorable);
                shell.DockHost.Reattach("xcp.realtime");
                Pump();

                shell.DockHost.GetView("xcp.realtime").Should().BeSameAs(view,
                    "移动只换承载位置，不重建 View");
                shell.DockHost.GetViewModel("xcp.realtime").Should().BeSameAs(viewModel,
                    "移动不重建 ViewModel");
                ((TabControl)view.FindName("MainTabControl")).SelectedIndex
                    .Should().Be(XcpViewModel.ReplayTabIndex,
                        "真实 TabControl 的选中页不得在移动后回跳");
                xcp.SelectedMainTabIndex.Should().Be(XcpViewModel.ReplayTabIndex);
                xcp.Cards.Should().BeSameAs(cardsBefore);
                xcp.Acquisition.IsAcquiring.Should().BeTrue("移动不停止采集任务");
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void Xcp_Detach_During_SourceInitialized_Then_Reattach_Does_Not_Show_A_Closed_Floating_Window()
    {
        // 未 Loaded 的宿主：Detach 把 Show 推迟到 Loaded；若此前 Reattach 已把浮窗
        // Close，Loaded 回调不得再对已关闭窗口 Show（否则 UI 线程崩溃）。
        RunSta(() =>
        {
            var xcp = new XcpViewModel();
            var shellVm = AppShellViewModelTests.NewVm(xcpVm: xcp);
            var shell = NewShell(NewStore(), shellVm);
            var exercised = false;
            try
            {
                shell.SourceInitialized += (_, _) =>
                {
                    // 壳自己的 SourceInitialized 已先执行：DockHost/ViewController 就位，
                    // 但窗口尚未 Loaded。
                    shell.DockHost.Should().NotBeNull();
                    shell.ViewController!.Activate("xcp.realtime");
                    var anchorable = FindAnchorable(shell.MainDock, "xcp.realtime");

                    shell.DockHost!.Detach("xcp.realtime");
                    anchorable.IsFloating.Should().BeTrue("Detach 返回即浮动模型成立");

                    shell.DockHost.Reattach("xcp.realtime");
                    anchorable.IsFloating.Should().BeFalse("Reattach 已停回并关闭浮窗");
                    exercised = true;
                };

                Application.Current!.MainWindow = shell;
                shell.Show();
                Pump();

                exercised.Should().BeTrue("前置：未 Loaded 的延迟 Show 分支确实走到");
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void Xcp_Hide_Show_Keeps_Tab_State()
    {
        RunSta(() =>
        {
            var xcp = new XcpViewModel();
            var shellVm = AppShellViewModelTests.NewVm(xcpVm: xcp);
            var shell = NewShell(NewStore(), shellVm);
            try
            {
                ShowShell(shell);
                shellVm.ShowXcpCommand.Execute(null);
                Pump();

                var view = (FrameworkElement)shell.DockHost!.GetView("xcp.realtime");
                var tab = (TabControl)view.FindName("MainTabControl")!;
                tab.SelectedIndex = XcpViewModel.ReplayTabIndex;
                Pump();

                shell.ViewController!.TryClose("xcp.realtime", _ => true);
                Pump();

                shell.ViewController.StateOf("xcp.realtime").Should().Be(ViewInstanceState.Hidden);
                shell.DockHost.IsAttached("xcp.realtime").Should().BeTrue("Hide 不摘锚点");
                xcp.SelectedMainTabIndex.Should().Be(XcpViewModel.ReplayTabIndex,
                    "隐藏期间的视觉树卸载不得把选择推成 -1/0");

                shell.ViewController.SetVisible("xcp.realtime", true);
                Pump();

                shell.DockHost.GetView("xcp.realtime").Should().BeSameAs(view);
                ((TabControl)view.FindName("MainTabControl")).SelectedIndex
                    .Should().Be(XcpViewModel.ReplayTabIndex);
                xcp.SelectedMainTabIndex.Should().Be(XcpViewModel.ReplayTabIndex);
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void Xcp_Close_Policy_Is_Hide_And_Does_Not_Stop_Acquisition()
    {
        var policy = AppShell.ResolveClosePolicyForTest("xcp.realtime", isLastLiveUds: false);
        policy.Destination.Should().Be(CloseDestination.Hide);
        policy.Modifiers.Should().Be(CloseModifier.None, "Hide 不附带 Confirm/DomainStop");

        RunSta(() =>
        {
            var xcp = new XcpViewModel();
            var shellVm = AppShellViewModelTests.NewVm(xcpVm: xcp);
            var shell = NewShell(NewStore(), shellVm);
            try
            {
                ShowShell(shell);
                shellVm.ShowXcpCommand.Execute(null);
                Pump();

                var stops = 0;
                xcp.Acquisition.IsAcquiring = true;
                xcp.Acquisition.BeforeStopAsync = () => { stops++; return Task.CompletedTask; };

                shell.ViewController!.TryClose("xcp.realtime", _ => true);
                Pump();

                shell.ViewController.StateOf("xcp.realtime").Should().Be(ViewInstanceState.Hidden);
                shell.DockHost!.IsAttached("xcp.realtime").Should().BeTrue();
                stops.Should().Be(0, "隐藏 XCP 视图不得停止采集");

                // 对照：探针本身有效。放在 Hide 断言之后，因为 StopAsync 会改状态。
                xcp.Acquisition.StopAsync().GetAwaiter().GetResult();
                stops.Should().Be(1);
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void Xcp_Replay_Rejection_Is_Visible_In_The_Writeback_Band()
    {
        RunSta(() =>
        {
            var cards = new XcpCardPanelViewModel();
            var writeback = new XcpWritebackViewModel(cards) { ParameterSetPath = "dummy.json" };
            var xcp = new XcpViewModel(cards: cards, writeback: writeback);
            var shellVm = AppShellViewModelTests.NewVm(xcpVm: xcp);
            var shell = NewShell(NewStore(), shellVm);
            try
            {
                ShowShell(shell);
                shellVm.ShowXcpCommand.Execute(null);
                Pump();

                var view = (FrameworkElement)shell.DockHost!.GetView("xcp.realtime");
                var tab = (TabControl)view.FindName("MainTabControl")!;
                tab.SelectedIndex = XcpViewModel.ReplayTabIndex;
                Pump();

                writeback.ApplyParameterSetCommand.Execute(null);
                Pump();

                writeback.StatusText.Should().Contain("回放页禁止写回");
                FindText(view, writeback.StatusText!).Should().NotBeNull(
                    "拒绝原因必须在写回带的状态行里可见，而不是只在 VM 里");
            }
            finally { shell.Close(); }
        });
    }

    private static void WaitUntilFloating(LayoutAnchorable anchorable)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!anchorable.IsFloating && DateTime.UtcNow < deadline)
        {
            Pump();
            Thread.Sleep(10);
        }
        anchorable.IsFloating.Should().BeTrue(
            "Detach 返回应已建立浮动模型；未浮动就 Reattach 会抛异常");
    }

    private static string? FindText(DependencyObject root, string expected)
    {
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            if (node is TextBlock block && string.Equals(block.Text, expected, StringComparison.Ordinal))
                return block.Text;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                queue.Enqueue(VisualTreeHelper.GetChild(node, i));
        }
        return null;
    }

    // ---- 9c Task 9：启动 outcome 与 App 的旧 AutoSaver 跳过决策 ----

    [Fact]
    public void Show_RaisesSourceInitializedSynchronously_OutcomeDetermined()
    {
        RunSta(() =>
        {
            var store = NewStore();
            var shell = NewShell(store);
            try
            {
                ShowShell(shell);
                shell.WorkspaceStartupOutcome.Should().BeOneOf(
                    WorkspaceStartupOutcome.None, WorkspaceStartupOutcome.Failed,
                    WorkspaceStartupOutcome.Applied);
            }
            finally { shell.Close(); }
        });
    }

    [Fact]
    public void ShouldSkip_AutoSavers_Only_When_Workspace_Applied()
    {
        App.ShouldSkipStartupAutoSavers(WorkspaceStartupOutcome.Applied).Should().BeTrue();
        App.ShouldSkipStartupAutoSavers(WorkspaceStartupOutcome.Failed).Should().BeFalse();
        App.ShouldSkipStartupAutoSavers(WorkspaceStartupOutcome.None).Should().BeFalse();
    }

    // ---- 9c Finding 5：启动 Partial 必须对用户可见 ----

    [Fact]
    public void CompleteStartup_With_Partial_Result_Writes_StatusBar()
    {
        RunSta(() =>
        {
            var directory = Directory.CreateTempSubdirectory();
            var startupPath = Path.Combine(directory.FullName, "ws.pcworkspace.json");
            var sourcePath = Path.Combine(directory.FullName, "a.asc");
            File.WriteAllText(sourcePath, "startup payload");
            var fingerprint = new Sha256WorkspaceContentHasher()
                .ComputeAsync(sourcePath).GetAwaiter().GetResult()!;
            var document = StartupDoc(
                new JsonArray(JsonNode.Parse($$"""
                    {"id":"r1","kind":"asc","path":"a.asc","pathKind":"relative","fingerprint":"{{fingerprint}}"}
                    """)!.AsObject()),
                new JsonArray(JsonNode.Parse("""
                    {"resourceId":"r1","viewInstance":"trace","sourceDomain":"TraceViewer","persistedSourceId":"src:11111111-1111-1111-1111-111111111111"}
                    """)!.AsObject()));
            new WorkspaceStore(new WorkspaceFileStore()).Save(document, startupPath)
                .Ok.Should().BeTrue();

            // Inspect 失败让 S3 直接收敛为 Partial（真实异常路径，不靠假 completion）。
            var recoveryHost = Substitute.For<IWorkspaceRecoveryHost>();
            recoveryHost.InspectAsync(
                    Arg.Any<WorkspaceResourceParseResult>(), Arg.Any<string>(),
                    Arg.Any<CancellationToken>())
                .Returns(Task.FromException<WorkspaceRecoveryInspection>(
                    new InvalidOperationException("inspect boom")));
            var paths = StartupPaths(directory.FullName);
            var runtime = new WorkspaceRuntimeServices(
                new WorkspaceStore(new WorkspaceFileStore()),
                paths,
                new WorkspaceRecentStore(paths.Recent),
                new WorkspaceViewStateCodecRegistry(),
                NullLogger<WorkspaceCoordinator>.Instance,
                RecoveryHost: recoveryHost,
                ContentHasher: new Sha256WorkspaceContentHasher());
            var shell = NewShell(NewStore(), workspaceRuntime: runtime);
            shell.WorkspaceStartupPath = startupPath;
            try
            {
                ShowShell(shell);

                var completion = PumpUntil(shell.CompleteStartupRestoreAsync());

                completion.Outcome.Should().Be(WorkspaceStartupOutcome.Applied);
                completion.Complete.Should().BeFalse("Inspect 失败必须收敛为 Partial");
                var vm = (AppShellViewModel)shell.DataContext!;
                vm.StatusMessage.Should().Contain("部分恢复",
                    "异步 Partial 完成后用户必须在状态栏看到提示，而不是只进日志");
            }
            finally
            {
                shell.Close();
                Pump();
            }
        });
    }

    [Fact]
    public void CompleteStartup_With_Complete_Result_Does_Not_Write_PartialStatus()
    {
        RunSta(() =>
        {
            var directory = Directory.CreateTempSubdirectory();
            var startupPath = Path.Combine(directory.FullName, "ws.pcworkspace.json");
            var document = StartupDoc(new JsonArray(), new JsonArray());
            new WorkspaceStore(new WorkspaceFileStore()).Save(document, startupPath)
                .Ok.Should().BeTrue();

            var paths = StartupPaths(directory.FullName);
            var runtime = new WorkspaceRuntimeServices(
                new WorkspaceStore(new WorkspaceFileStore()),
                paths,
                new WorkspaceRecentStore(paths.Recent),
                new WorkspaceViewStateCodecRegistry(),
                NullLogger<WorkspaceCoordinator>.Instance);
            var shell = NewShell(NewStore(), workspaceRuntime: runtime);
            shell.WorkspaceStartupPath = startupPath;
            try
            {
                ShowShell(shell);
                var vm = (AppShellViewModel)shell.DataContext!;
                var before = vm.StatusMessage;

                var completion = PumpUntil(shell.CompleteStartupRestoreAsync());

                completion.Complete.Should().BeTrue(
                    "无资源文档在 S2 即完成，续体只是幂等查询");
                vm.StatusMessage.Should().NotContain("部分恢复");
                vm.StatusMessage.Should().NotContain("失败");
                vm.StatusMessage.Should().Be(before,
                    "Complete 且无 warning 时不得覆盖既有状态栏");
            }
            finally
            {
                shell.Close();
                Pump();
            }
        });
    }

    private static WorkspaceDocument StartupDoc(JsonArray resources, JsonArray bindings)
        => new(1, "ws", null,
            [new WorkspaceViewEntry(
                "trace", "trace", WorkspaceLifecycle.Visible, new JsonObject(), null)],
            new WorkspaceDockTree(
                DockNodeJson.Write(new DockLeaf("trace")), null, [], null),
            null, resources, bindings, null, null,
            new JsonArray(), new JsonObject(), null, null);

    private static WorkspacePaths StartupPaths(string directory)
        => new(
            Path.Combine(directory, "default.pcworkspace.json"),
            Path.Combine(directory, "recent.json"),
            Path.Combine(directory, "import.json"),
            Path.Combine(directory, "layout.json"),
            Path.Combine(directory, "window-state.json"));

    /// <summary>在 STA 线程上泵消息直到 <paramref name="task"/> 完成。</summary>
    private static T PumpUntil<T>(Task<T> task)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        task.ContinueWith(
            _ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)),
            TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        return task.GetAwaiter().GetResult();
    }

    // ---- STA helpers（照 AppShellViewLayoutTests）----

    internal static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);

        // 库内部 CreateFloatingWindow 路径未必触发 Created 事件；每次泵完再兜底
        // 把解算出来的浮动窗移出屏幕，避免测试窗口打断用户。
        if (Application.Current?.MainWindow is AppShell shell)
        {
            foreach (var floating in shell.MainDock.FloatingWindows)
            {
                floating.Left = -32000;
                floating.Top = -32000;
            }
        }
    }

    /// <summary>阻塞在第一次 SendAsync，制造「隐藏时序列仍在跑」。</summary>
    private sealed class BlockingSendService : SendService
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public BlockingSendService()
            : base(Microsoft.Extensions.Logging.Abstractions.NullLogger<SendService>.Instance)
        {
        }

        public override async ValueTask<Result<Unit>> SendAsync(
            CanFrame frame, CancellationToken ct = default)
        {
            Started.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return Result<Unit>.Ok(default);
        }
    }

    internal static void RunSta(Action body)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            LeakedApplicationReset.RunWithTokenResources(body);
            return;
        }

        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try { LeakedApplicationReset.RunWithTokenResources(body); }
            catch (Exception ex) { caught = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        LeakedApplicationReset.CleanupLeakedApplication();
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30));
        LeakedApplicationReset.CleanupLeakedApplication();
        if (thread.IsAlive) throw new TimeoutException("STA thread did not complete within 30 s.");
        // 保留原始堆栈：throw caught 会把堆栈重置到本行，WPF 用例的失败点会丢失。
        if (caught is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(caught).Throw();
    }
}
