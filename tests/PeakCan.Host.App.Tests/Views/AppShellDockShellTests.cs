using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Xml.Linq;
using AvalonDock;
using AvalonDock.Layout;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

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
    private static readonly string[] ExpectedVisibleMainViews = { "trace", "replay", "script" };

    // 默认布局下全部主视图（本批无 XCP 注入）。
    private static readonly string[] AllMainViews = { "trace", "dbc", "replay", "script" };

    // Task 10：右栏并入同一停靠树，默认骨架与恢复并集都必须覆盖它们。
    // 2a：Signal 拆成 data/graphics 两项（子 spec §4.2.1）。
    private static readonly string[] RightViews = { "send", "signal.data", "signal.graphics", "stats" };

    private static readonly string[] AllDockedViews = [.. AllMainViews, .. RightViews];

    private static readonly string[] VisibleDockedViews = [.. ExpectedVisibleMainViews, .. RightViews];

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
        model.MoveToTab("send", "stats");
        return model.Serialize();
    }

    /// <summary>
    /// Task 9 时代的快照形状：只有主区域四个视图，没有任何右栏视图。
    /// 用于证明升级后并集会在根级补出右列（MEDIUM-1）。
    /// </summary>
    private static string MainOnlySplitJson()
    {
        var model = new DockModel();
        model.AddView("trace", target: null, DockSide.Center);
        model.AddView("dbc", target: "trace", DockSide.Right);
        model.AddView("replay", target: "dbc", DockSide.Right);
        model.AddView("script", target: "replay", DockSide.Bottom);
        return model.Serialize();
    }

    private static LayoutStateStore NewStore() => new(
        NullLogger<LayoutStateStore>.Instance,
        Path.Combine(Path.GetTempPath(), $"dock-restore-{Guid.NewGuid():N}.json"));

    private static AppShell NewShell(LayoutStateStore store) => new()
    {
        WindowStateStore = null,
        LayoutStateStore = store,
        DataContext = AppShellViewModelTests.NewVm(),
    };

    private static void ShowShell(AppShell shell)
    {
        Application.Current!.MainWindow = shell;
        shell.Show();
        Pump();
    }

    private static IReadOnlyList<string> DockedIds(AppShell shell)
        => shell.MainDock.Layout!.Descendents()
            .OfType<LayoutAnchorable>()
            .Select(a => a.ContentId!)
            .ToList();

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
                    AllDockedViews,
                    "可见但缺席于快照的视图（含右栏）必须被并集规则加回，不能静默消失");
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

                DockedIds(shell).Should().BeEquivalentTo(VisibleDockedViews,
                    "隐藏的 DBC 即使出现在存档快照里，恢复后也必须再次被摘除");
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
    private static WorkspaceViewRegistry RegistryWith(Func<ViewInstance> traceFactory)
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
            () => new ViewInstance(new Border(), new object()), MenuOrder: 20));
        return registry;
    }

    [Fact]
    public void Failed_Activation_Shows_An_Inline_Error_Placeholder()
    {
        RunSta(() =>
        {
            var shell = NewShell(NewStore());
            shell.TestViewRegistry = RegistryWith(
                () => throw new InvalidOperationException("WebView2 运行时缺失"));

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
            shell.TestViewRegistry = RegistryWith(() =>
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
            shell.TestViewRegistry = RegistryWith(() =>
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
            shell.TestViewRegistry = RegistryWith(() => new ViewInstance(new Border(), new object()));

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
            shell.TestViewRegistry = RegistryWith(() => new ViewInstance(new Border(), new object()));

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
    /// 2b Task 8：确认「移除 → 释放发布者」这条链当前没有产品触发点。
    /// <para>
    /// <b>这是一个缺口断言，不是功能测试。</b><c>AppShell.ResolveClosePolicy</c>
    /// 给 trace / signal.data 的都是 <c>Hide</c>，只有 replay / script 走
    /// <c>Remove</c>，而那两个视图没有发布者。所以 <c>OnViewInstanceRemoved</c>
    /// 的两个 case 目前不可达。
    /// </para>
    /// <para>
    /// 钉住它是为了让缺口可见：等 2c 给多实例接上 Remove 策略时，这条会红，
    /// 提醒把这里的断言连同 R-6 一起更新，而不是让一段死代码悄悄留着。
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

    // ---- STA helpers（照 AppShellViewLayoutTests）----

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void RunSta(Action body)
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
        if (caught is not null) throw caught;
    }
}
