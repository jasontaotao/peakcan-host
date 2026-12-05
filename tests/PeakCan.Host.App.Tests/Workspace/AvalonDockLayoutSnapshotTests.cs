using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Controls;
using AvalonDock;
using AvalonDock.Layout;
using FluentAssertions;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// Task 9: 从 AvalonDock 的<b>真实布局树</b>回写 <see cref="DockModel"/>（§5.3）。
/// <para>
/// 评审 A5：承载库当前树才是运行时真相；保存前若不回写，用户的拖动会在重启后丢光。
/// 本组测试直接改真实树再捕获，证明快照来自树而不是旧模型。
/// </para>
/// </summary>
/// <remarks>
/// STA 约束：<see cref="DockingManager"/> 是 <see cref="System.Windows.FrameworkElement"/>，
/// xunit 的 MTA 线程构造它会抛异常；每个测试体都走 <see cref="RunSta"/>。
/// </remarks>
[Collection(WpfAppTestCollection.Name)]
public sealed class AvalonDockLayoutSnapshotTests
{
    // 2a：Signal 拆成 data/graphics 两项（子 spec §4.2.1）。
    // 6b：record 迁入右栏并进入默认骨架（MenuOrder 75）。
    private static readonly string[] RightViewIds =
        { "send", "signal.data", "signal.graphics", "stats", "record" };

    private static DockModel TwoLeafModel()
    {
        var model = new DockModel();
        model.AddView("trace", target: null, DockSide.Center);
        model.AddView("dbc", target: "trace", DockSide.Right);
        return model;
    }

    /// <summary>
    /// 覆盖全部可表达节点：水平分屏 + 垂直分屏 + 标签组（含非零 ActiveIndex）。
    /// </summary>
    private static DockModel MixedModel()
    {
        var model = new DockModel();
        model.AddView("trace", target: null, DockSide.Center);
        model.AddView("dbc", target: "trace", DockSide.Right);
        model.AddView("signal", target: "dbc", DockSide.Bottom);
        model.AddView("stats", target: "trace", DockSide.Right);
        model.MoveToTab("stats", "trace");
        return model;
    }

    [Fact]
    public void Capture_Reflects_Current_Layout_Not_Stale_Model()
    {
        // Review Focus #2：保存必须从真实布局回写，不得序列化旧快照。
        RunSta(() =>
        {
            var model = TwoLeafModel();
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            host.ApplyModel(model);

            var captured = AvalonDockLayoutSnapshot.Capture(host.Manager);

            captured.FindLeaf("trace").Should().NotBeNull();
            captured.FindLeaf("dbc").Should().NotBeNull();
            captured.Root.Should().BeOfType<DockSplit>(
                "两个叶子在真实树里是同一窗格组的两个窗格，捕获必须还原成分屏");
            captured.FloatingWindows.Should().BeEmpty(
                "本场景没有浮动窗；浮动窗由 FloatingWindowGroups 单独表达");
        });
    }

    [Fact]
    public void Capture_Tracks_Live_Tree_Edits_Instead_Of_The_Applied_Model()
    {
        // 直接改真实树、完全不碰 original model：若 Capture 返回仍是 TwoLeafModel，
        // 说明它读的是旧快照——正是评审 A5 的静默丢失。
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            host.ApplyModel(TwoLeafModel());

            var dbc = host.Manager.Layout!.Descendents()
                .OfType<LayoutAnchorable>()
                .Single(a => a.ContentId == "dbc");
            ((ILayoutContainer)dbc.Parent).RemoveChild(dbc);

            var captured = AvalonDockLayoutSnapshot.Capture(host.Manager);

            captured.FindLeaf("dbc").Should().BeNull("用户已把 dbc 移出布局，快照必须跟随真实树");
            captured.FindLeaf("trace").Should().NotBeNull();
            captured.Root.Should().BeOfType<DockLeaf>(
                "另一侧窗格已空，空容器必须折叠，不能在快照里留下空分屏");
        });
    }

    [Fact]
    public void Capture_Then_Serialize_Then_Deserialize_Produces_Two_Leaves()
    {
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            host.ApplyModel(TwoLeafModel());

            var captured = AvalonDockLayoutSnapshot.Capture(host.Manager);
            var json = captured.Serialize();
            var back = DockModel.Deserialize(json);

            back.FindLeaf("trace").Should().NotBeNull();
            back.FindLeaf("dbc").Should().NotBeNull();
        });
    }

    [Fact]
    public void Capture_Preserves_Tab_Order_And_Active_Index()
    {
        // 真实应用启动后保存下来的快照里，标签顺序是 trace/replay/dbc 而不是
        // 骨架构造的 trace/dbc/replay——必须区分「承载库重排」与「用户拖动」。
        // 这条测试钉住：未经任何 UI 交互的 ApplyModel → Capture 不得改顺序。
        RunSta(() =>
        {
            var model = new DockModel();
            model.AddView("trace", target: null, DockSide.Center);
            model.MoveToTab("dbc", "trace");
            model.MoveToTab("replay", "trace");
            model.MoveToTab("script", "trace");

            var host = new AvalonDockWorkspaceHost(new DockingManager());
            host.ApplyModel(model);

            var captured = AvalonDockLayoutSnapshot.Capture(host.Manager);
            var tabs = captured.Root.Should().BeOfType<DockTabs>().Which;

            // ApplyModel → Capture 不得重排标签；顺序漂移会让 Ctrl+1..5 指向别的页。
            tabs.ViewInstanceIds.Should().Equal("trace", "dbc", "replay", "script");
        });
    }

    [Fact]
    public void Round_Trip_Shape_Is_Stable_Without_An_Extra_Split_Layer()
    {
        // ApplyModel 在根外面多包一层水平 LayoutPanel。若 Capture 不折叠单子容器，
        // 每往返一次就多一层 DockSplit；这里用两轮 ApplyModel → Capture 证明形状稳定。
        RunSta(() =>
        {
            var model = MixedModel();

            var firstHost = new AvalonDockWorkspaceHost(new DockingManager());
            firstHost.ApplyModel(model);
            var first = AvalonDockLayoutSnapshot.Capture(firstHost.Manager);

            var firstRoot = first.Root.Should().BeOfType<DockSplit>().Which;
            firstRoot.Orientation.Should().Be(DockOrientation.Horizontal);
            firstRoot.First.Should().BeOfType<DockTabs>(
                "trace/stats 是同一窗格里的标签组");
            firstRoot.First.As<DockTabs>().ViewInstanceIds.Should().Equal("trace", "stats");
            firstRoot.First.As<DockTabs>().ActiveIndex.Should().Be(1);

            // 捕获结果应完整还原原模型（比例、活动索引、嵌套形状）。
            first.Serialize().Should().Be(model.Serialize(),
                "ApplyModel → Capture 必须无信息损失，根部的包装面板不得留下额外分屏");

            var secondHost = new AvalonDockWorkspaceHost(new DockingManager());
            secondHost.ApplyModel(first);
            var second = AvalonDockLayoutSnapshot.Capture(secondHost.Manager);

            second.Serialize().Should().Be(first.Serialize(),
                "再走一轮 ApplyModel → Capture 形状必须稳定（不随往返层数增长）");
        });
    }

    [Fact]
    public void Capture_Throws_On_Element_Kind_It_Cannot_Represent()
    {
        // 静默跳过 = 静默布局丢失。DockModel 没有文档节点，遇到文档窗格必须显式失败。
        RunSta(() =>
        {
            var root = new LayoutPanel { Orientation = Orientation.Horizontal };
            var documents = new LayoutDocumentPane();
            documents.Children.Add(new LayoutDocument { ContentId = "doc", Title = "doc" });
            root.Children.Add(documents);

            var manager = new DockingManager { Layout = new LayoutRoot { RootPanel = root } };

            var act = () => AvalonDockLayoutSnapshot.Capture(manager);

            act.Should().Throw<NotSupportedException>()
                .WithMessage("*LayoutDocumentPane*",
                    "无法表达的布局元素必须带类型名抛错，不能静默丢弃");
        });
    }

    [Fact]
    public void Deserialize_Rejects_Duplicate_View_Instance_Id()
    {
        // LOW-2：重复 id 若进得了 model，会在关闭时让 Capture 抛错（退出崩溃、坏文件清不掉）。
        // 在唯一入口 Deserialize 拒掉，就变成启动路径已处理的坏档回退。
        var json = """
            {
              "root": {
                "kind": "tabs",
                "viewInstanceIds": ["trace", "trace"],
                "activeIndex": 0
              }
            }
            """;

        var act = () => DockModel.Deserialize(json);

        act.Should().Throw<InvalidDataException>()
            .WithMessage("*'trace'*", "错误消息必须点名重复的 id，便于定位坏快照");
    }

    // ---------- Task 4：浮动窗口按窗口组捕获（DIP 几何） ----------

    [Fact]
    public void Capture_FloatingWindows_As_Groups_With_DIP_Geometry()
    {
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            host.ApplyModel(TwoLeafModel());
            host.Attach("trace", new System.Windows.Controls.Border(), new object());
            host.Detach("trace");

            var captured = AvalonDockLayoutSnapshot.Capture(host.Manager);

            captured.FloatingWindowGroups.Should().ContainSingle();
            var group = captured.FloatingWindowGroups[0];
            group.Layout.Should().BeOfType<DockLeaf>().Which.ViewInstanceId.Should().Be("trace");
            group.Width.Should().BeGreaterThan(0);
            captured.FindLeaf("trace").Should().BeNull("浮动视图不得同时出现在停靠树里");
        });
    }

    [Fact]
    public void Capture_Floating_Window_Multi_Tab_Group_Preserves_Order_And_ActiveIndex()
    {
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            var layout = new WorkspaceDockTree(
                DockNodeJson.Write(new DockLeaf("trace")), "trace",
                [
                    new WorkspaceFloatingWindow(100, 100, 900, 600,
                        DockNodeJson.Write(new DockTabs(["traceviewer", "vendor.future"], 1)), null),
                ],
                null);
            host.ApplyLayout(layout);

            var captured = AvalonDockLayoutSnapshot.Capture(host.Manager);

            var group = captured.FloatingWindowGroups.Should().ContainSingle().Which;
            group.Layout.As<DockTabs>().ViewInstanceIds.Should().Equal("traceviewer", "vendor.future");
            group.Layout.As<DockTabs>().ActiveIndex.Should().Be(1);
        });
    }

    [Fact]
    public void ConvertFloatingModel_Skips_Empty_Floating_Window()
    {
        // AvalonDock 关闭浮动窗后，模型可能已没有 RootPanel；此时没有可捕获内容。
        // 捕获不得 NRE，必须把该窗口当作空模型跳过。
        var window = new LayoutAnchorableFloatingWindow { RootPanel = null };
        window.RootPanel.Should().BeNull("模拟已关闭窗口的空模型");

        var converted = AvalonDockLayoutSnapshot.ConvertFloatingModel(
            window, new HashSet<string>(StringComparer.Ordinal));

        converted.Should().BeNull("空模型没有可捕获内容，不得抛 NRE");
    }

    // ---- Task 10：旧右栏像素宽度 → 分隔比例（§8.4）----

    [Fact]
    public void Legacy_Right_Panel_Width_Becomes_Split_Ratio()
    {
        // §8.4：旧右栏宽度必须映射为分隔比例，不得丢弃、不得写 0（评审 B2）。
        // 300px 右栏 + 1200px 总宽 → 右栏约占 25%。
        var ratio = LegacyLayoutMigration.RightPanelWidthToRatio(rightWidth: 300, totalWidth: 1200);

        ratio.Should().BeApproximately(0.25, 0.01);
    }

    [Fact]
    public void Legacy_Right_Panel_Width_Clamps_To_Sane_Range()
    {
        // 非法值不得产生 0 或 1 的极端比例。
        var tooSmall = LegacyLayoutMigration.RightPanelWidthToRatio(rightWidth: 0, totalWidth: 1200);
        var tooBig = LegacyLayoutMigration.RightPanelWidthToRatio(rightWidth: 5000, totalWidth: 1200);

        tooSmall.Should().BeGreaterThan(0).And.BeLessThan(0.5);
        tooBig.Should().BeGreaterThan(0.5).And.BeLessThan(1);
    }

    [Fact]
    public void Legacy_Ratio_Is_Applied_To_And_Read_Back_From_The_Default_Split()
    {
        // 只测换算函数不够：换算结果必须真的落进“主区域 | 右栏”那条分屏，
        // 保存时也要能从树里读回来，否则旧宽度依旧是死字段。
        var shell = AppShellViewModelTests.NewVm();
        var registry = WorkspaceViewCatalog.Build(shell);
        var model = WorkspaceDockLayoutBuilder.Build(registry);

        LegacyLayoutMigration.ApplyRightPanelRatio(model, registry, 0.25)
            .Should().BeTrue("默认骨架存在主区域/右栏水平分屏，比例必须能写进去");

        var split = model.Root.Should().BeOfType<DockSplit>().Which;
        // DockSplit.Ratio 是 First（主区）占比：右栏 0.25 → 主区 0.75。
        split.Ratio.Should().BeApproximately(0.75, 0.001);
        WorkspaceDockLayoutBuilder.FlattenIds(split.Second)
            .Should().BeEquivalentTo(RightViewIds, "右栏视图必须仍在 Second 一侧");

        LegacyLayoutMigration.TryGetRightPanelRatio(model.Root, registry, out var readBack)
            .Should().BeTrue();
        readBack.Should().BeApproximately(0.25, 0.001, "保存时从树里读回的必须就是写进去的比例");
    }

    [Fact]
    public void Legacy_Right_Panel_Width_Lands_On_The_Second_Side()
    {
        // 评审 HIGH-1：DockSplit.Ratio 是 First（主区）占比。右栏 25% 必须写成
        // Ratio = 0.75；若把右栏占比原样塞进 Ratio，方向就是反的（右栏会得到 75%）。
        // 这条断言的是 Ratio 的实际数值方向，不是往返——往返在读写同时反向时会假绿。
        var shell = AppShellViewModelTests.NewVm();
        var registry = WorkspaceViewCatalog.Build(shell);
        var model = WorkspaceDockLayoutBuilder.Build(registry);

        LegacyLayoutMigration.ApplyRightPanelRatio(model, registry, 0.25)
            .Should().BeTrue();

        var split = model.Root.Should().BeOfType<DockSplit>().Which;
        split.Ratio.Should().BeApproximately(0.75, 0.001,
            "DockSplit.Ratio 是 First（主区）占比；右栏 25% 必须换算成主区 75%");
        WorkspaceDockLayoutBuilder.FlattenIds(split.Second)
            .Should().BeEquivalentTo(RightViewIds, "右栏视图必须仍在 Second 一侧");
    }

    /// <summary>
    /// Run <paramref name="body"/> on an STA thread (DockingManager is a WPF
    /// FrameworkElement). Cleans any Application leaked by a parallel test
    /// collection around the thread.
    /// </summary>
    private static void RunSta(Action body)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            body();
            return;
        }

        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { caught = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        LeakedApplicationReset.CleanupLeakedApplication();
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30));
        LeakedApplicationReset.CleanupLeakedApplication();

        if (thread.IsAlive)
            throw new TimeoutException("STA thread did not complete within 30 s — likely a WPF dispatcher deadlock");
        if (caught is not null) throw caught;
    }
}
