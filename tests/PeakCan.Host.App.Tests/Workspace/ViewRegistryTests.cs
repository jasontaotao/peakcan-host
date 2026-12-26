using System.Collections.ObjectModel;
using System.IO;
using System.Threading;
using System.Windows;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.Tests.ViewModels.Bench;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Xcp;
using PeakCan.Host.App.Views;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

// 目录工厂会实例化 WPF UserControl，MTA 线程构造 FrameworkElement 会抛；
// 本类里凡是调用 Factory() 的用例都必须在 STA + 生产资源字典下运行。
[Collection(WpfAppTestCollection.Name)]
public sealed class ViewRegistryTests
{
    private static ViewDescriptor Descriptor(string id, string category = "main", int order = 0) =>
        new(id, $"标题-{id}", category,
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), new object()),
            MenuOrder: order);

    [Fact]
    public void Register_Then_TryGet_Returns_Same_Descriptor()
    {
        var registry = new WorkspaceViewRegistry();
        var descriptor = Descriptor("trace");

        registry.Register(descriptor);

        registry.TryGet("trace", out var found).Should().BeTrue();
        found.Should().BeSameAs(descriptor);
    }

    [Fact]
    public void TryGet_Unknown_Id_Returns_False_Without_Throwing()
    {
        var registry = new WorkspaceViewRegistry();

        registry.TryGet("nope", out var found).Should().BeFalse();
        found.Should().BeNull();
    }

    [Fact]
    public void Register_Duplicate_Id_Throws()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(Descriptor("trace"));

        var act = () => registry.Register(Descriptor("trace"));

        act.Should().Throw<InvalidOperationException>().WithMessage("*trace*");
    }

    [Fact]
    public void MenuItems_Are_Ordered_By_MenuOrder()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(Descriptor("c", order: 30));
        registry.Register(Descriptor("a", order: 10));
        registry.Register(Descriptor("b", order: 20));

        registry.MenuItems().Select(d => d.ViewTypeId).Should().Equal("a", "b", "c");
    }

    [Fact]
    public void ByCategory_Returns_Only_That_Category()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(Descriptor("trace", category: "main"));
        registry.Register(Descriptor("send", category: "right"));

        registry.ByCategory("right").Select(d => d.ViewTypeId).Should().Equal("send");
    }

    [Fact]
    public void Factory_Is_Not_Invoked_Until_Called()
    {
        var calls = 0;
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "trace", "追踪", "main", ViewCapability.None,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => { calls++; return new ViewInstance(new object(), new object()); }));

        registry.TryGet("trace", out var descriptor);
        calls.Should().Be(0, "目录只描述工厂，不得在注册或查询时创建视图（懒加载前提）");

        _ = descriptor!.Factory("trace");
        calls.Should().Be(1);
    }

    /// <summary>
    /// 能力元数据是后续写守卫的分派依据，必须与子 spec 一致，否则写守卫会
    /// 允许/拒绝错误的方向。没有消费者时它是潜在契约——正是需要测试钉住的阶段。
    /// </summary>
    [Fact]
    public void Catalog_Declares_Trace_Online_Only_And_Replay_Write()
    {
        var registry = TestViewCatalog.Build(
            AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel()));

        registry.TryGet("trace", out var trace).Should().BeTrue();
        trace!.Capabilities.Should().Be(
            ViewCapability.Online | ViewCapability.ReadOnly,
            "子 spec A3：Trace 只做实时，离线日志归 TraceViewer");

        registry.TryGet("replay", out var replay).Should().BeTrue();
        replay!.Capabilities.Should().Be(
            ViewCapability.Offline | ViewCapability.Write,
            "子 spec §5：Replay 回放会写总线，不能标成 ReadOnly");
    }

    /// <summary>
    /// §4.2.1：Signal 拆成 graphics/data 两个视图，各自注册、同属右栏、
    /// 且共享同一个 <see cref="PeakCan.Host.App.ViewModels.SignalViewModel"/> 单例——
    /// 拆视图不得拆数据链。
    /// </summary>
    [Fact]
    public void Catalog_Registers_Signal_Graphics_And_Data_As_Separate_Views()
    {
        var shell = AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel());
        var domains = AppShellViewModelTests.DomainsOf(shell);
        var catalog = TestViewCatalog.Build(shell);

        catalog.TryGet("signal.data", out var data).Should().BeTrue();
        catalog.TryGet("signal.graphics", out var graphics).Should().BeTrue();

        data!.Category.Should().Be(WorkspaceDockLayoutBuilder.RightCategory);
        graphics!.Category.Should().Be(WorkspaceDockLayoutBuilder.RightCategory);

        // 两个视图的标题必须可区分——都叫「信号」时用户分不清菜单项。
        data.Title.Should().Be("信号数据");
        graphics.Title.Should().Be("信号曲线");

        // 工厂会实例化 UserControl：必须在 STA + 生产资源字典下调用。
        var (dataVm, graphicsVm) = RunStaWithViewResources(() =>
        {
            var d = data.Factory("signal.data");
            var g = graphics.Factory("signal.graphics");
            return (d.ViewModel, g.ViewModel);
        });

        dataVm.Should().BeSameAs(graphicsVm,
            "§4.2：两个视图共享同一 SignalViewModel 单例");
        dataVm.Should().BeSameAs(domains.Signal);
    }

    // ========================================================================
    // UDS 一族（4b Task 6）
    // ========================================================================

    private static readonly string[] UdsViewIds =
        ["uds.session", "uds.did", "uds.routine", "uds.dtc", "uds.flash", "uds.logAnalysis"];

    /// <summary>
    /// 「最后一个 uds.* 才停」的判据用的是 <see cref="AppShell.UdsViewTypeIds"/>，
    /// 而目录注册用的是 <c>WorkspaceViewCatalog</c>。两处各写一份列表，新增 UDS 视图
    /// 时漏改一处就会让「最后一个」判错——漏注册的视图不算同伴，关掉它会误停整个域。
    /// </summary>
    [Fact]
    public void The_Close_Policy_View_List_Matches_The_Catalog()
    {
        var registry = TestViewCatalog.Build(
            AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel()));

        var catalogUdsIds = registry.All
            .Select(d => d.ViewTypeId)
            .Where(id => id.StartsWith("uds.", StringComparison.Ordinal))
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();

        AppShell.UdsViewTypeIds.OrderBy(id => id, StringComparer.Ordinal)
            .Should().Equal(catalogUdsIds,
                "关窗判据的视图列表必须与目录完全一致，否则「最后一个」会判错");
    }

    [Fact]
    public void Catalog_Contains_Unified_Send_But_Not_Multiframe()
    {
        using var bench = new BenchPanelHarness();
        var catalog = TestViewCatalog.Build(
            AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel(), benchVm: bench.Vm),
            aiVm: AppShellViewModelTests.NewAiConversationVm());

        var ids = catalog.All.Select(d => d.ViewTypeId).ToArray();
        ids.Should().Contain("send");
        ids.Should().NotContain("multiframe", "批量发送已合并进统一发送视图");
        ids.Should().HaveCount(21, "生产目录 = 原 22 项减去已退役的 multiframe");

        catalog.TryGet("send", out var send).Should().BeTrue();
        send!.DefaultPlacement.Should().Be(DefaultPlacement.Docked);
        send.InstancePolicy.Should().Be(ViewInstancePolicy.Single);
        send.Category.Should().Be(WorkspaceDockLayoutBuilder.RightCategory);
    }

    [Fact]
    public void Catalog_Registers_Bench_When_Injected()
    {
        var withoutBench = TestViewCatalog.Build(AppShellViewModelTests.NewVm());

        withoutBench.TryGet("bench", out _).Should().BeFalse(
            "未注入 BenchPanelViewModel 时目录不注册 bench（与 xcp 同款可选注册）");

        using var bench = new BenchPanelHarness();
        var withBench = TestViewCatalog.Build(
            AppShellViewModelTests.NewVm(benchVm: bench.Vm));

        withBench.TryGet("bench", out var benchView).Should().BeTrue(
            "生产组合根注入 BenchPanelViewModel 后，bench 必须在目录里");
        benchView!.DefaultPlacement.Should().Be(DefaultPlacement.Docked,
            "Bench 是主区域停靠视图，不是独立窗口");
        benchView.Category.Should().Be(WorkspaceDockLayoutBuilder.MainCategory);
    }

    [Fact]
    public void Catalog_Registers_Record_As_A_Docked_Right_Panel_View_Reusing_The_Shell_Vm()
    {
        var shell = AppShellViewModelTests.NewVm();
        var catalog = TestViewCatalog.Build(shell);

        catalog.TryGet("record", out var record).Should().BeTrue(
            "录制必须成为工作区视图；底部 Expander 不再是宿主");
        record!.Category.Should().Be(WorkspaceDockLayoutBuilder.RightCategory);
        record.DefaultPlacement.Should().Be(DefaultPlacement.Docked);
        record.InstancePolicy.Should().Be(ViewInstancePolicy.Single,
            "RecordViewModel 是 DI 单例，多实例会争同一个文件写入");
        record.Capabilities.Should().Be(
            ViewCapability.Online | ViewCapability.ReadOnly,
            "录制写本机文件、不写总线；不得标 Write 被卷进总线写守卫");
        record.MenuOrder.Should().BeGreaterThan(70, "录制排在统计之后");

        var instance = RunStaWithViewResources(() => record.Factory("record"));
        instance.ViewModel.Should().BeSameAs(shell.RecordingPanel,
            "视图工厂必须复用 DI 的 RecordViewModel 单例");
    }

    [Fact]
    public void Catalog_Registers_Hil_And_EcuEditor_As_Floating_Main_Views_Reusing_The_Shell_Vms()
    {
        var shell = AppShellViewModelTests.NewVm();
        var domains = AppShellViewModelTests.DomainsOf(shell);
        var catalog = TestViewCatalog.Build(shell);

        catalog.TryGet("script", out var script).Should().BeTrue();
        script!.DefaultPlacement.Should().Be(DefaultPlacement.Floating,
            "第 7 批按总 spec §9.3 把脚本改为默认浮动");

        catalog.TryGet("hil", out var hil).Should().BeTrue(
            "HIL 必须成为工作区视图；独立窗口入口才有迁移终点");
        hil!.Category.Should().Be(WorkspaceDockLayoutBuilder.MainCategory);
        hil.DefaultPlacement.Should().Be(DefaultPlacement.Floating,
            "HIL 默认浮动打开，但不应进入默认骨架");
        hil.InstancePolicy.Should().Be(ViewInstancePolicy.Single,
            "HilViewModel 是 DI 单例，多实例会争同一运行/面板状态");
        hil.Capabilities.Should().Be(ViewCapability.Online | ViewCapability.Write);

        catalog.TryGet("ecu.editor", out var editor).Should().BeTrue(
            "ECU 编辑器必须成为工作区视图");
        editor!.Category.Should().Be(WorkspaceDockLayoutBuilder.MainCategory);
        editor.DefaultPlacement.Should().Be(DefaultPlacement.Floating);
        editor.InstancePolicy.Should().Be(ViewInstancePolicy.Single);
        editor.Capabilities.Should().Be(
            ViewCapability.Offline | ViewCapability.ReadOnly,
            "编辑器只读写本机 JSON，不写总线/ECU");

        // 目录工厂要实例化真实 UserControl；HIL 视图的 XAML 还依赖两个转换器，
        // 测试 Application 默认只合并 Colors.xaml，这里显式补齐。
        var hilInstance = RunStaWithViewResources(() =>
        {
            Application.Current!.Resources["EmptyStringToVisibilityConverter"] =
                new PeakCan.Host.App.Composition.Converters.EmptyStringToVisibilityConverter();
            Application.Current.Resources["BoolToVis"] =
                new PeakCan.Host.App.Composition.Converters.BooleanToVisibilityConverter();
            return hil.Factory("hil");
        });
        hilInstance.ViewModel.Should().BeSameAs(domains.Hil,
            "视图工厂必须复用 DI 的 HilViewModel 单例");

        var editorInstance = RunStaWithViewResources(() => editor.Factory("ecu.editor"));
        editorInstance.ViewModel.Should().BeSameAs(domains.EcuEditor,
            "视图工厂必须复用 DI 的 EcuScriptEditorViewModel 单例");
    }

    [Fact]
    public void Catalog_Registers_All_Six_Uds_Views()
    {
        var registry = TestViewCatalog.Build(
            AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel()));

        foreach (var id in UdsViewIds)
        {
            registry.TryGet(id, out var d).Should().BeTrue($"目录必须登记 {id}");
            d!.InstancePolicy.Should().Be(ViewInstancePolicy.Single,
                "UdsViewModel 及其面板 VM 都是 DI 单例，多实例在协议层站不住");
            d.Category.Should().Be(WorkspaceDockLayoutBuilder.MainCategory);
        }
    }

    [Fact]
    public void Uds_Views_Declare_The_Right_Capabilities()
    {
        var registry = TestViewCatalog.Build(
            AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel()));

        foreach (var id in UdsViewIds.Where(i => i != "uds.logAnalysis"))
        {
            registry.TryGet(id, out var d).Should().BeTrue();
            d!.Capabilities.Should().Be(ViewCapability.Online | ViewCapability.Write,
                $"{id} 要连 ECU 且会写，标成 ReadOnly 会让写守卫放行错误的方向");
        }

        registry.TryGet("uds.logAnalysis", out var log).Should().BeTrue();
        log!.Capabilities.Should().Be(ViewCapability.Offline | ViewCapability.ReadOnly,
            "日志分析读 ASC/BLF，零总线写路径");
    }

    [Fact]
    public void Uds_Views_Have_Distinct_Menu_Orders_After_Existing_Views()
    {
        var registry = TestViewCatalog.Build(
            AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel()));

        var udsOrders = UdsViewIds
            .Select(id => { registry.TryGet(id, out var d); return d!.MenuOrder; })
            .ToArray();

        udsOrders.Should().BeInAscendingOrder("UDS 一族按页签顺序排列");
        udsOrders.Should().OnlyHaveUniqueItems("MenuOrder 重复会让菜单顺序不稳定");
        udsOrders[0].Should().BeGreaterThan(70,
            "现有目录已占用 10..70；UDS 从 80 起，不挤占既有顺序");
    }

    // ========================================================================
    // 第 8 批：TraceViewer 迁入工作区（目录注册）
    // ========================================================================

    /// <summary>
    /// 目录工厂会真实执行，<see cref="TraceViewerViewModel"/> 是 sealed，
    /// <c>Substitute.For&lt;TraceViewerViewModel&gt;()</c> 会在工厂执行时抛
    /// <c>TypeLoadException</c>——所以必须注入真实 VM 的工厂。
    /// </summary>
    private static Func<TraceViewerViewModel> RealTraceViewerFactory()
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(Array.Empty<TraceSource>());
        var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        return () => new TraceViewerViewModel(
            session, registry, dbc, NullLogger<TraceViewerViewModel>.Instance,
            new TraceSessionLibrary(
                Path.Combine(Path.GetTempPath(), $"reg-tv-{Guid.NewGuid():N}.tmtrace"),
                NullLogger<TraceSessionLibrary>.Instance));
    }

    [Fact]
    public void Catalog_Registers_Trace_Viewer_As_A_Floating_Offline_Single_View()
    {
        var shell = AppShellViewModelTests.NewVm(traceViewerFactory: RealTraceViewerFactory());
        var catalog = TestViewCatalog.Build(shell);

        catalog.TryGet("traceviewer", out var d).Should().BeTrue(
            "窗口入口迁入工作区后目录必须有 traceviewer");
        d!.Category.Should().Be(WorkspaceDockLayoutBuilder.MainCategory);
        d.Capabilities.Should().Be(
            ViewCapability.Offline | ViewCapability.ReadOnly,
            "离线 ASC/BLF 分析、零总线写；能力位是 8b 写守卫的唯一依据");
        d.InstancePolicy.Should().Be(ViewInstancePolicy.Single);
        d.DefaultPlacement.Should().Be(DefaultPlacement.Floating,
            "首次菜单打开浮动，不进入启动骨架");
        d.MenuOrder.Should().Be(48);

        var instance = RunStaWithViewResources(() => d.Factory("traceviewer"));
        instance.View.Should().BeOfType<TraceViewerView>();
        instance.ViewModel.Should().BeSameAs(shell.TraceViewer,
            "工厂必须复用壳创建的当前 VM，不得 new 第二个");
    }

    [Fact]
    public void Production_Catalog_Labels_Every_View_With_A_Known_Menu_Group()
    {
        using var bench = new BenchPanelHarness();
        var registry = TestViewCatalog.Build(
            AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel(), benchVm: bench.Vm),
            aiVm: AppShellViewModelTests.NewAiConversationVm());

        string[] known = ["实时测量", "发送与台架", "离线分析", "诊断与标定", "自动化"];

        registry.All.Should().OnlyContain(d => !string.IsNullOrWhiteSpace(d.MenuGroup),
            "每个视图都必须有用户可见的菜单分组");
        registry.All.Should().OnlyContain(d => known.Contains(d.MenuGroup!),
            "分组名必须来自固定表，拼错会落到「其他」");

        registry.MenuGroups().SelectMany(g => g.Views)
            .Select(d => d.ViewTypeId)
            .Should().BeEquivalentTo(registry.All.Select(d => d.ViewTypeId),
                "菜单分组必须覆盖目录里的每一个视图");
    }

    [Fact]
    public void Production_Catalog_Shortcut_Texts_Match_The_KeyBindings()
    {
        using var bench = new BenchPanelHarness();
        var registry = TestViewCatalog.Build(
            AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel(), benchVm: bench.Vm),
            aiVm: AppShellViewModelTests.NewAiConversationVm());

        registry.TryGet("trace", out var trace);
        trace!.ShortcutText.Should().Be("Ctrl+1");
        registry.TryGet("dbc", out var dbc);
        dbc!.ShortcutText.Should().Be("Ctrl+2");
        registry.TryGet("replay", out var replay);
        replay!.ShortcutText.Should().Be("Ctrl+3");
        registry.TryGet("script", out var script);
        script!.ShortcutText.Should().Be("Ctrl+4");
        registry.TryGet("xcp.realtime", out var xcp);
        xcp!.ShortcutText.Should().Be("Ctrl+5");
        registry.TryGet("send", out var send);
        send!.ShortcutText.Should().Be("Ctrl+Shift+1");
        // Ctrl+Shift+2 是「信号数据+曲线」复合入口，不是 signal.data 单项的手势。
        registry.TryGet("signal.data", out var signal);
        signal!.ShortcutText.Should().BeNull();
        registry.TryGet("stats", out var stats);
        stats!.ShortcutText.Should().Be("Ctrl+Shift+3");
    }

    /// <summary>
    /// 在 STA 线程上创建生产资源的 WPF Application 后执行 <paramref name="body"/>。
    /// 与 <c>WorkspaceDockLayoutBuilderTests.RunStaWithViewResources</c> 同一先例。
    /// </summary>
    private static T RunStaWithViewResources<T>(Func<T> body)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return LeakedApplicationReset.RunWithTokenResources(body);

        T? result = default;
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { result = LeakedApplicationReset.RunWithTokenResources(body); }
            catch (Exception ex) { captured = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        LeakedApplicationReset.CleanupLeakedApplication();
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30));
        LeakedApplicationReset.CleanupLeakedApplication();
        if (thread.IsAlive)
            throw new TimeoutException("STA thread did not complete within 30 s");
        if (captured is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        return result!;
    }
}
