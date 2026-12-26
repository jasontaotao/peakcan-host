using System.Windows;
using FluentAssertions;
using PeakCan.Host.App.Composition.Converters;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

// 本类在 STA 线程上创建 WPF Application + UserControl，必须与其它 WPF 应用
// 测试同属排他集合——AppDomain 只能有一个 Application（见 WpfAppTestCollection）。
[Collection(WpfAppTestCollection.Name)]
public sealed class WorkspaceDockLayoutBuilderTests
{
    private static readonly string[] ExpectedDockedIds =
    {
        // 2a：Signal 拆成 data/graphics 两项（子 spec §4.2.1）。
        // 4b：UDS 一族 6 个视图全部停靠在主区域。
        "trace", "dbc", "replay", "send", "signal.data", "signal.graphics", "stats",
        "record",
        "uds.session", "uds.did", "uds.routine", "uds.dtc", "uds.flash", "uds.logAnalysis",
    };

    // Floating 视图注册在目录里，但不进入默认骨架；目录断言与树断言必须分开。
    private static readonly string[] ExpectedRegisteredIds =
        [.. ExpectedDockedIds, "script", "hil", "ecu.editor", "traceviewer"];

    [Fact]
    public void Catalog_Registers_All_Eight_Docked_Views()
    {
        var shell = AppShellViewModelTests.NewVm();
        var registry = TestViewCatalog.Build(shell);

        registry.All.Select(d => d.ViewTypeId).Should().BeEquivalentTo(
            ExpectedRegisteredIds,
            "停靠视图 + 浮动视图；Bench/XCP 未注入时不出现（multiframe 已并入 send）");
    }

    [Fact]
    public void Catalog_Uses_Final_Signal_Id_Not_Intermediate()
    {
        // 评审 B1：基线里已是 signal.data，不得用 signal 这种中间 ID。
        var shell = AppShellViewModelTests.NewVm();
        var registry = TestViewCatalog.Build(shell);

        registry.TryGet("signal", out _).Should().BeFalse("signal 不是最终 ID，子 spec 定为 signal.data");
        registry.TryGet("signal.data", out _).Should().BeTrue();
    }

    [Fact]
    public void Catalog_Registers_Trace_As_Multiple_Now_That_FanOut_Lands()
    {
        // 2c：扇出（TraceInstanceHub）已落地，注册 Multiple 不再是假实现。
        var shell = AppShellViewModelTests.NewVm();
        var registry = TestViewCatalog.Build(shell);

        registry.TryGet("trace", out var trace).Should().BeTrue();
        trace!.InstancePolicy.Should().Be(ViewInstancePolicy.Multiple,
            "扇出已落地，trace 必须切到多实例（子 spec §3.1）");
    }

    [Fact]
    public void Catalog_Factories_Return_The_Shells_Own_ViewModels()
    {
        var shell = AppShellViewModelTests.NewVm();
        var domains = AppShellViewModelTests.DomainsOf(shell);
        var registry = TestViewCatalog.Build(shell);
        registry.TryGet("trace", out var trace).Should().BeTrue();

        // 工厂会实例化 WPF UserControl，必须在 STA + 生产资源字典的线程上调用
        // （与 ScriptViewTests 同先例）。
        var instance = RunStaWithViewResources(() => trace!.Factory("trace"));

        instance.ViewModel.Should().BeSameAs(domains.Trace,
            "目录工厂必须复用 AppShell 的 VM 单例，不得新建（§5.3 不得重建实例）");
    }

    [Fact]
    public void Build_Produces_Tree_Containing_Every_Docked_View_Id()
    {
        var shell = AppShellViewModelTests.NewVm();
        var registry = TestViewCatalog.Build(shell);

        var model = WorkspaceDockLayoutBuilder.Build(registry);

        WorkspaceDockLayoutBuilder.FlattenIds(model.Root).Should().BeEquivalentTo(
            ExpectedDockedIds);
    }

    [Fact]
    public void Build_Does_Not_Preopen_Floating_Views()
    {
        // §9.2 的「总线发送」是布局预设，不是默认骨架；本批不实现预设，
        // 因此 MultiFrame 不应在每次启动时弹出一个空的浮动窗。
        var shell = AppShellViewModelTests.NewVm();
        var registry = TestViewCatalog.Build(shell);

        var model = WorkspaceDockLayoutBuilder.Build(registry);

        WorkspaceDockLayoutBuilder.FlattenIds(model.Root)
            .Should().NotContain("multiframe",
                "Floating 只约束首次物化，不应进入默认骨架");
        WorkspaceDockLayoutBuilder.FlattenIds(model.Root)
            .Should().NotContain("traceviewer",
                "traceviewer 默认浮动，不得进入启动骨架；错注册成 Docked 时本用例会红");
    }

    [Fact]
    public void Build_First_Leaf_Is_Trace_So_Startup_Activates_It()
    {
        // 启动只 Materialize 首个视图（Review Focus #5）；首项必须是默认视图。
        var shell = AppShellViewModelTests.NewVm();
        var registry = TestViewCatalog.Build(shell);

        var model = WorkspaceDockLayoutBuilder.Build(registry);

        WorkspaceDockLayoutBuilder.FlattenIds(model.Root)[0].Should().Be("trace");
    }

    [Fact]
    public void Build_Preserves_Menu_Order_Inside_Each_Tab_Group()
    {
        // 上面那条用的是 BeEquivalentTo（忽略顺序），所以标签顺序从来没被钉住。
        // 用户在真实应用里看到的是「追踪 / DBC / 回放 / 脚本」，MenuOrder 10/20/30/40
        // 就是这个顺序；顺序漂移会让 Ctrl+2 之类的肌肉记忆指向别的页。
        var shell = AppShellViewModelTests.NewVm();
        var registry = TestViewCatalog.Build(shell);

        var model = WorkspaceDockLayoutBuilder.Build(registry);
        var split = model.Root.Should().BeOfType<DockSplit>().Which;

        var mainTabs = split.First.Should().BeOfType<DockTabs>().Which;
        // 4b：UDS 六项 MenuOrder 80..85，全部并入主区域标签组，排在既有四项之后。
        mainTabs.ViewInstanceIds.Should().Equal(
            "trace", "dbc", "replay",
            "uds.session", "uds.did", "uds.routine", "uds.dtc", "uds.flash", "uds.logAnalysis");

        var rightTabs = split.Second.Should().BeOfType<DockTabs>().Which;
        // MenuOrder 50/60/65/70/75：signal.graphics 紧跟 signal.data；record 在 stats 之后。
        rightTabs.ViewInstanceIds.Should().Equal(
            "send", "signal.data", "signal.graphics", "stats", "record");
    }

    [Fact]
    public void Build_Uses_View_Type_Id_As_Instance_Id_For_Single_Views()
    {
        // 单实例视图的实例 ID 约定等于类型 ID（§5.1）。本批所有视图都是单实例。
        // 默认树里主区域四项叠成一个 Tab 组，DockModel.FindLeaf 对组内成员按设计
        // 返回 null（见 DockModel.FindLeaf 注释），所以从 FlattenIds 取实例 ID。
        var shell = AppShellViewModelTests.NewVm();
        var registry = TestViewCatalog.Build(shell);

        var model = WorkspaceDockLayoutBuilder.Build(registry);
        var instanceIds = WorkspaceDockLayoutBuilder.FlattenIds(model.Root);
        var registeredIds = registry.All.Select(d => d.ViewTypeId).ToHashSet(StringComparer.Ordinal);

        instanceIds.Should().OnlyContain(id => registeredIds.Contains(id),
            "单实例视图的实例 ID 必须等于注册的类型 ID，不得出现派生实例 ID");
        instanceIds.Should().OnlyHaveUniqueItems("同一实例 ID 不得在树中出现两次（§5.1）");
    }

    [Fact]
    public void Build_Does_Not_Preopen_Floating_Default_Placement()
    {
        // Floating 的语义是「首次物化后浮动」，不是「启动即打开」。
        // 默认骨架不预开它；控制器在 Materialize 时负责 Attach → Detach。
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "anchor", "锚点", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Offline, ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), new object())));
        registry.Register(new ViewDescriptor(
            "float.view", "浮动", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Offline, ViewInstancePolicy.Single, DefaultPlacement.Floating,
            _ => new ViewInstance(new object(), new object()),
            MenuOrder: 1));

        var model = WorkspaceDockLayoutBuilder.Build(registry);

        model.FloatingWindows.Should().BeEmpty(
            "默认骨架不预开 Floating 视图，避免每次启动弹出空工具窗");
        WorkspaceDockLayoutBuilder.FlattenIds(model.Root).Should().NotContain("float.view",
            "Floating 视图不进入默认停靠树");
        WorkspaceDockLayoutBuilder.FlattenIds(model.Root).Should().Contain("anchor",
            "其余停靠视图不受影响");
    }

    [Fact]
    public void Build_Skips_Hidden_Default_Placement()
    {
        // 子 spec §3.4.1：Hidden = 默认收起。它必须仍注册在目录里
        // （菜单/快捷键/入口基线都能看到），但**不落进默认骨架**。
        // 用 Docked 承载「默认收起」会让语义混淆——用户没关过它，却像被关过。
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "anchor", "锚点", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Offline, ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), new object())));
        registry.Register(new ViewDescriptor(
            "hidden.view", "隐藏", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Offline, ViewInstancePolicy.Single, DefaultPlacement.Hidden,
            _ => new ViewInstance(new object(), new object()),
            MenuOrder: 1));

        var model = WorkspaceDockLayoutBuilder.Build(registry);

        WorkspaceDockLayoutBuilder.FlattenIds(model.Root).Should().NotContain("hidden.view",
            "Hidden 视图不得进入默认骨架");
        model.FloatingWindows.Select(f => f.ViewInstanceId).Should().NotContain("hidden.view",
            "Hidden 不是 Floating——不得混进浮动列表");
        WorkspaceDockLayoutBuilder.FlattenIds(model.Root).Should().Contain("anchor");
        registry.MenuItems().Select(d => d.ViewTypeId).Should().Contain("hidden.view",
            "Hidden 只影响默认骨架，目录仍要登记它，否则菜单打不开");
    }

    /// <summary>
    /// 在 STA 线程上创建生产资源的 WPF Application 后执行 <paramref name="body"/>。
    /// 视图工厂实例化 UserControl，MTA 线程会抛；TraceView 的 XAML 还引用
    /// App.xaml 里注册的两个转换器，测试没有 App.xaml 时必须手工补上。
    /// </summary>
    private static T RunStaWithViewResources<T>(Func<T> body)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            return RunWithResources(body);
        }

        T? result = default;
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { result = RunWithResources(body); }
            catch (Exception ex) { captured = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        LeakedApplicationReset.CleanupLeakedApplication();
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30));
        LeakedApplicationReset.CleanupLeakedApplication();
        if (thread.IsAlive)
        {
            throw new TimeoutException("STA thread did not complete within 30 s — likely a WPF dispatcher deadlock");
        }
        if (captured is not null) throw captured;
        return result!;
    }

    private static T RunWithResources<T>(Func<T> body)
        => LeakedApplicationReset.RunWithTokenResources(() =>
        {
            // TraceView.xaml 的 StaticResource 转换器来自 App.xaml，测试进程里没有，
            // 不补会直接 XamlParseException（不是业务断言失败）。
            Application.Current.Resources["NullToVisibilityConverter"] = new NullToVisibilityConverter();
            Application.Current.Resources["BoolToVis"] = new BooleanToVisibilityConverter();
            return body();
        });
}
