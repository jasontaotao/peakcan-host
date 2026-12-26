using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AvalonDock;
using AvalonDock.Controls;
using AvalonDock.Layout;
using FluentAssertions;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// Task 7: <see cref="AvalonDockWorkspaceHost.ApplyModel"/> 用 <see cref="DockModel"/>
/// 重建停靠骨架——只建空 anchorable，内容由控制器后续 <c>Attach</c> 挂入。
/// </summary>
/// <remarks>
/// STA 约束：<see cref="DockingManager"/> 是 <see cref="System.Windows.FrameworkElement"/>，
/// xunit 的 MTA 线程构造它会抛异常；每个测试体都走 <see cref="RunSta"/>。
/// 构造 WPF 元素的测试类必须加入独占的 <see cref="WpfAppTestCollection"/>。
/// </remarks>
[Collection(WpfAppTestCollection.Name)]
public sealed class AvalonDockHostApplyModelTests
{
    private static DockModel TwoLeafModel()
    {
        var model = new DockModel();
        model.AddView("trace", target: null, DockSide.Center);
        model.AddView("dbc", target: "trace", DockSide.Right);
        return model;
    }

    private static DockModel TabsModel()
    {
        var model = new DockModel();
        model.AddView("trace", target: null, DockSide.Center);
        model.AddView("dbc", target: "trace", DockSide.Right);
        model.MoveToTab("dbc", "trace");
        return model;
    }

    [Fact]
    public void ApplyModel_Creates_Anchorable_Per_Leaf_Without_Content()
    {
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());

            host.ApplyModel(TwoLeafModel());

            host.IsAttached("trace").Should().BeFalse(
                "ApplyModel 只建骨架，内容由控制器在首次激活时 Attach（懒加载前提）");
            host.IsAttached("dbc").Should().BeFalse(
                "ApplyModel 不得把空 anchorable 当成已挂载实例");
            host.HasAnchorFor("trace").Should().BeTrue();
            host.HasAnchorFor("dbc").Should().BeTrue();

            var anchorables = host.Manager.Layout!.Descendents()
                .OfType<LayoutAnchorable>()
                .ToList();
            anchorables.Should().HaveCount(2);
            anchorables.Should().OnlyContain(a => a.Content == null,
                "骨架阶段只放 ContentId/Title，内容稍后由 Attach 填充");
            anchorables.Should().OnlyContain(a => !a.CanClose && !a.CanHide,
                "LOW-1：关闭/隐藏守卫必须在创建时就装上，不能等首次 Attach");
            anchorables.Select(a => a.ContentId)
                .Should().BeEquivalentTo("trace", "dbc");
        });
    }

    [Fact]
    public void Attach_Fills_Existing_Skeleton_Anchorable_Instead_Of_Appending_A_Duplicate()
    {
        // Task 8 评审 HIGH：ApplyModel 建好空骨架后，Attach 必须填充原锚点。
        // 若继续新建 pane/anchorable，四个骨架标签会留成空白幽灵，每激活一个视图
        // 再多切一列，Close 也删不掉旧标签。
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            host.ApplyModel(TwoLeafModel());

            var before = host.Manager.Layout!.Descendents()
                .OfType<LayoutAnchorable>()
                .ToList();

            var view = new Border();
            var viewModel = new object();
            host.Attach("trace", view, viewModel);

            var after = host.Manager.Layout!.Descendents()
                .OfType<LayoutAnchorable>()
                .ToList();

            after.Should().HaveCount(before.Count,
                "Attach 必须复用骨架空锚点，追加新窗格会让锚点数量增长");
            after.Select(a => a.ContentId).Should().OnlyHaveUniqueItems(
                "重复 ContentId 会让停靠树里出现两个同 id 标签");

            var skeleton = before.Single(a => a.ContentId == "trace");
            skeleton.Content.Should().BeSameAs(view,
                "视图必须挂进 ApplyModel 建的原骨架锚点，而不是旁边新建的窗格");

            host.IsAttached("trace").Should().BeTrue();
            host.GetView("trace").Should().BeSameAs(view);
            host.GetViewModel("trace").Should().BeSameAs(viewModel);

            // 未激活的兄弟锚点保持空骨架状态。
            before.Single(a => a.ContentId == "dbc").Content.Should().BeNull();

            // 工厂不幂等：两次激活必须仍是同一 View 实例。
            host.Activate("trace");
            host.Activate("trace");
            host.GetView("trace").Should().BeSameAs(view);
        });
    }

    [Fact]
    public void Library_Close_Request_Is_Cancelled_So_It_Cannot_Bypass_The_Controller()
    {
        // 评审 HIGH-3：AvalonDock 自带的关闭路径（ExecuteCloseCommand → CloseAnchorable）
        // 只检查 Closing 事件，不检查 CanClose。若放行，标签被摘掉而 WorkspaceViewController
        // 仍报 Visible，之后按 Ctrl+4 会激活一个已脱离的视图。
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            host.ApplyModel(TwoLeafModel());

            var view = new Border();
            host.Attach("trace", view, new object());

            var anchorable = host.Manager.Layout!.Descendents()
                .OfType<LayoutAnchorable>()
                .Single(a => a.ContentId == "trace");

            anchorable.CanClose.Should().BeFalse(
                "本批关闭编排未接线，停靠壳不得显示自己的关闭入口");

            anchorable.Close();

            host.IsAttached("trace").Should().BeTrue(
                "库发起的关闭不得绕过控制器把视图摘掉");
            anchorable.Parent.Should().BeOfType<LayoutAnchorablePane>(
                "静默关闭会把锚点的 Parent 改成 LayoutRoot；它必须仍留在原窗格里");
            anchorable.Content.Should().BeSameAs(view);
            host.GetView("trace").Should().BeSameAs(view);
        });
    }

    [Fact]
    public void Library_Hide_Affordance_Is_Disabled_But_Controller_Hide_Still_Works()
    {
        // 评审 HIGH-3（续）：CanClose=false 会把标题栏 X 改成 HideCommand。隐藏同样把视图
        // 移出可见布局，而控制器仍报 Visible（Ctrl+1/窗口菜单唤不回）。CanHide=false 必须
        // 让库的隐藏路径不可执行；但控制器自己的 SetVisible(false) 走 HideAnchorable，
        // 后者不检查 CanHide，必须保持可用（Task 10 的可见性桥依赖它）。
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            host.ApplyModel(TwoLeafModel());

            var view = new Border();
            host.Attach("trace", view, new object());

            var anchorable = host.Manager.Layout!.Descendents()
                .OfType<LayoutAnchorable>()
                .Single(a => a.ContentId == "trace");

            anchorable.CanClose.Should().BeFalse();
            anchorable.CanHide.Should().BeFalse(
                "CanClose=false 时标题栏 X 改走 HideCommand；CanHide=false 必须让这条路径不可执行");

            var item = host.Manager.GetLayoutItemFromModel(anchorable)
                .Should().BeOfType<LayoutAnchorableItem>().Which;

            item.HideCommand.CanExecute(null).Should().BeFalse(
                "库自带的隐藏入口不得把视图移出可见布局");
            item.HideCommand.Execute(null);
            anchorable.IsHidden.Should().BeFalse(
                "命令 CanExecute=false 时即使被直接调用也不得隐藏");
            host.IsAttached("trace").Should().BeTrue();

            // 控制器自己的隐藏仍必须可用。
            host.SetVisible("trace", visible: false);
            anchorable.IsHidden.Should().BeTrue(
                "控制器 SetVisible(false) 走 HideAnchorable，不检查 CanHide，必须继续工作");
            host.SetVisible("trace", visible: true);
            anchorable.IsHidden.Should().BeFalse();
            host.GetView("trace").Should().BeSameAs(view);
        });
    }

    [Fact]
    public void Attach_Without_ApplyModel_Applies_Library_Guards_On_Created_Anchorable()
    {
        // LOW-1：回退分支（没有骨架、直接 Attach）新建的 anchorable 也必须带同样的守卫，
        // 否则这条路径与骨架路径会漂移。
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            var view = new Border();
            host.Attach("trace", view, new object());

            var anchorable = host.Manager.Layout!.Descendents()
                .OfType<LayoutAnchorable>()
                .Single(a => a.ContentId == "trace");

            anchorable.CanClose.Should().BeFalse("回退分支同样不接受库的关闭路径");
            anchorable.CanHide.Should().BeFalse("CanClose=false 时 X 走 Hide，必须一起禁用");

            var item = host.Manager.GetLayoutItemFromModel(anchorable)
                .Should().BeOfType<LayoutAnchorableItem>().Which;
            item.HideCommand.CanExecute(null).Should().BeFalse();

            anchorable.Close();
            host.IsAttached("trace").Should().BeTrue();
            anchorable.Parent.Should().BeOfType<LayoutAnchorablePane>();
            anchorable.Content.Should().BeSameAs(view);
        });
    }

    [Fact]
    public void ApplyModel_After_Attach_Throws()
    {
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            host.ApplyModel(TwoLeafModel());
            host.Attach("trace", new Border(), new object());

            var act = () => host.ApplyModel(TwoLeafModel());

            act.Should().Throw<InvalidOperationException>(
                "已有附件时重建骨架会丢内容——必须先 Close 再重建");
        });
    }

    [Fact]
    public void ApplyModel_Builds_Tabs_Pane_With_Active_Index()
    {
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());

            host.ApplyModel(TabsModel());

            var pane = host.Manager.Layout!.Descendents()
                .OfType<LayoutAnchorablePane>()
                .Single(p => p.ChildrenCount == 2);
            pane.SelectedContentIndex.Should().Be(1,
                "DockTabs.ActiveIndex 必须成为窗格的选中项，否则恢复后看到的是错误的 tab");
            pane.Children.OfType<LayoutAnchorable>()
                .Select(a => a.ContentId)
                .Should().BeEquivalentTo("trace", "dbc");
            host.HasAnchorFor("trace").Should().BeTrue();
            host.HasAnchorFor("dbc").Should().BeTrue();
        });
    }

    [Fact]
    public void ApplyModel_Builds_Split_Panel_With_Orientation_And_Ratio()
    {
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            var model = DockModel.Deserialize("""
                {
                  "root": {
                    "kind": "split",
                    "orientation": "Vertical",
                    "ratio": 0.3,
                    "first": { "kind": "leaf", "viewInstanceId": "top" },
                    "second": { "kind": "leaf", "viewInstanceId": "bottom" }
                  }
                }
                """);

            host.ApplyModel(model);

            var split = host.Manager.Layout!.Descendents()
                .OfType<LayoutPanel>()
                .Single(p => p.Orientation == Orientation.Vertical);
            split.Children.Should().HaveCount(2);

            // 垂直分屏用 DockHeight 的星号权重表达比例：0.3 / 0.7。
            var first = split.Children[0].Should().BeOfType<LayoutAnchorablePane>().Which;
            var second = split.Children[1].Should().BeOfType<LayoutAnchorablePane>().Which;
            first.DockHeight.Value.Should().BeApproximately(0.3, 0.001);
            second.DockHeight.Value.Should().BeApproximately(0.7, 0.001);
            host.HasAnchorFor("top").Should().BeTrue();
            host.HasAnchorFor("bottom").Should().BeTrue();
        });
    }

    [Fact]
    public void ApplyModel_Unknown_Node_Kind_Throws()
    {
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            var model = DockModel.Deserialize("""
                { "root": { "kind": "future-node", "payload": 1 } }
                """);

            var act = () => host.ApplyModel(model);

            act.Should().Throw<InvalidOperationException>()
                .WithMessage("*UnknownDockNode*",
                    "未知节点必须显式失败，不能静默跳过导致布局缩水");
        });
    }

    [Fact]
    public void ApplyModel_Empty_Leaf_Id_Throws()
    {
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            var model = new DockModel();
            model.AddView("", target: null, DockSide.Center);

            var act = () => host.ApplyModel(model);

            act.Should().Throw<ArgumentException>(
                "空 ContentId 会生成无法寻址的幽灵 tab——必须在建骨架时显式失败");
        });
    }

    [Fact]
    public void Close_Detach_Failure_Keeps_Content_Attached()
    {
        // 两态契约：内容脱离失败时必须返回 ContentRetained，且附件登记、内容、
        // 布局锚点全部保持在可继续运行的状态——绝不能报 Closed。
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            var view = new Border();
            var vm = new object();
            host.Attach("trace", view, vm);
            host.DetachContentFailureForTest = _ => throw new InvalidOperationException("detach boom");

            var result = host.Close("trace");

            result.Should().Be(WorkspaceDockCloseResult.ContentRetained);
            host.IsAttached("trace").Should().BeTrue("失败时附件登记必须保留");
            host.GetView("trace").Should().BeSameAs(view);
            host.GetViewModel("trace").Should().BeSameAs(vm);
            view.Parent.Should().NotBeNull("内容必须仍在视觉树/布局树里可继续运行");
            host.HasAnchorFor("trace").Should().BeTrue();
        });
    }

    [Fact]
    public void Close_PaneCleanup_Failure_Keeps_Content_Attached()
    {
        // 内容已从窗格摘出、但窗格清理失败时，必须把锚点恢复到布局里，
        // 不能留下「内容已脱离但布局未清」的半关闭态。
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            var view = new Border();
            var vm = new object();
            host.Attach("trace", view, vm);
            host.PaneCleanupFailureForTest = _ => throw new InvalidOperationException("pane boom");

            var result = host.Close("trace");

            result.Should().Be(WorkspaceDockCloseResult.ContentRetained);
            host.IsAttached("trace").Should().BeTrue();
            host.GetView("trace").Should().BeSameAs(view);
            host.GetViewModel("trace").Should().BeSameAs(vm);
            host.HasAnchorFor("trace").Should().BeTrue();
            view.Parent.Should().NotBeNull("恢复后内容必须重新可承载");
        });
    }

    // ---------- Task 4：ApplyLayout 建 root + 浮动骨架 ----------

    [Fact]
    public void ApplyLayout_Builds_Root_And_Floating_Skeleton_Without_Attachments()
    {
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            var layout = new WorkspaceDockTree(
                DockNodeJson.Write(new DockLeaf("trace")),
                "trace",
                [
                    new WorkspaceFloatingWindow(100, 100, 900, 600,
                        DockNodeJson.Write(new DockTabs(["traceviewer", "vendor.future"], 0)), null),
                ],
                null);

            var result = host.ApplyLayout(layout);

            result.FailedWindows.Should().BeEmpty();
            host.HasAnchorFor("trace").Should().BeTrue();
            host.IsViewPlaced("traceviewer").Should().BeTrue("IsViewPlaced 必须覆盖浮动骨架");
            host.IsViewPlaced("vendor.future").Should().BeTrue();
            var floating = host.Manager.FloatingWindows.Should().ContainSingle().Which;
            floating.Left.Should().Be(100);
            floating.Top.Should().Be(100);
            floating.Width.Should().Be(900);
            floating.Height.Should().Be(600);
        });
    }

    [Fact]
    public void ApplyLayout_Invalid_Floating_Geometry_Returns_FailedWindow_And_Keeps_Root()
    {
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            var bad = new WorkspaceFloatingWindow(double.NaN, 0, -1, 0,
                DockNodeJson.Write(new DockLeaf("traceviewer")), null);
            var layout = new WorkspaceDockTree(
                DockNodeJson.Write(new DockLeaf("trace")), "trace", [bad], null);

            var result = host.ApplyLayout(layout);

            result.FailedWindows.Should().ContainSingle();
            host.HasAnchorFor("trace").Should().BeTrue();
            host.HasAnchorFor("traceviewer").Should().BeFalse(
                "失败窗口跳过骨架，由协调器按目录默认 placement 回退");
        });
    }

    [Fact]
    public void Detach_Uses_RestoreBounds_When_Host_Window_Is_Maximized()
    {
        RunSta(() =>
        {
            LeakedApplicationReset.RunWithTokenResources(() =>
            {
                var screens = new FixedScreens(new WorkspaceScreenRect(-40000, -40000, 40000, 40000));
                var manager = new DockingManager();
                var window = new Window
                {
                    Content = manager,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -32000,
                    Top = -32000,
                    Width = 1280,
                    Height = 720,
                };
                window.Show();
                Pump();
                var restore = window.RestoreBounds;
                restore.Width.Should().Be(1280);
                restore.Height.Should().Be(720);

                // 隐藏后再置 Maximized：WPF 只在可见时调用 ShowWindow，因此测试不会真的
                // 弹出一个最大化的全屏窗口；Arrange 模拟最大化后的实际尺寸，使 Left/Top
                // （还原态坐标）与 ActualWidth/Height（最大化尺寸）像真实最大化那样不一致。
                window.Hide();
                window.WindowState = WindowState.Maximized;
                window.Arrange(new Rect(0, 0, 1920, 1040));
                window.ActualWidth.Should().NotBe(restore.Width,
                    "前置：ActualWidth 必须与 RestoreBounds 不同，否则测不出混用");

                try
                {
                    var host = new AvalonDockWorkspaceHost(manager, screens);
                    host.ApplyModel(TwoLeafModel());
                    host.Attach("trace", new Border(), new object());

                    host.Detach("trace");

                    var floating = host.Manager.FloatingWindows.Should().ContainSingle().Which;
                    var expected = WorkspaceFloatingGeometry.DefaultFloatingRect(
                        new WorkspaceScreenRect(restore.Left, restore.Top, restore.Width, restore.Height),
                        screens);
                    floating.Width.Should().Be(expected.Width);
                    floating.Height.Should().Be(expected.Height);
                    floating.Left.Should().Be(expected.Left,
                        "最大化宿主必须按 RestoreBounds 取 owner，不得混用 Left/Top 与最大化尺寸");
                    floating.Top.Should().Be(expected.Top);
                }
                finally { window.Close(); }
            });
        });
    }

    // ---------- 程序化浮动（Detach）的默认几何 ----------

    [Fact]
    public void Detach_With_Unlaid_Out_Source_Pane_Uses_Default_Geometry_Clamped_To_Screen()
    {
        RunSta(() =>
        {
            var screens = new FixedScreens(new WorkspaceScreenRect(0, 0, 1920, 1080));
            var manager = new DockingManager();
            // 未显示的宿主窗口：浮动窗 Show 推迟到 Loaded，测试不会真的弹窗。
            _ = new Window
            {
                Content = manager,
                ShowActivated = false,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -32000,
                Top = -32000,
            };
            var host = new AvalonDockWorkspaceHost(manager, screens);
            host.ApplyModel(TwoLeafModel());
            host.Attach("trace", new Border(), new object());

            host.Detach("trace");

            var floating = host.Manager.FloatingWindows.Should().ContainSingle().Which;
            floating.Width.Should().Be(WorkspaceFloatingGeometry.DefaultFloatingWidth,
                "未排列源窗格推算出的退化尺寸必须被默认尺寸替换");
            floating.Height.Should().Be(WorkspaceFloatingGeometry.DefaultFloatingHeight);
            floating.Left.Should().Be((1920 - WorkspaceFloatingGeometry.DefaultFloatingWidth) / 2.0,
                "没有已布局宿主窗口时在主屏 WorkArea 居中");
            floating.Top.Should().Be((1080 - WorkspaceFloatingGeometry.DefaultFloatingHeight) / 2.0);
        });
    }

    [Fact]
    public void Detach_Centers_Default_Geometry_On_Laid_Out_Host_Window()
    {
        RunSta(() =>
        {
            // 需要真实 Application 才能让 Show() 完成布局（ActualWidth 才可用）。
            LeakedApplicationReset.RunWithTokenResources(() =>
            {
                // 屏幕 WorkArea 覆盖测试窗口所在的屏幕外区域，避免夹取干扰居中断言。
                var screens = new FixedScreens(new WorkspaceScreenRect(-40000, -40000, 40000, 40000));
                var manager = new DockingManager();
                var window = new Window
                {
                    Content = manager,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -32000,
                    Top = -32000,
                    Width = 1280,
                    Height = 720,
                };
                window.Show();
                Pump();
                try
                {
                    var host = new AvalonDockWorkspaceHost(manager, screens);
                    host.ApplyModel(TwoLeafModel());
                    host.Attach("trace", new Border(), new object());

                    host.Detach("trace");

                    var floating = host.Manager.FloatingWindows.Should().ContainSingle().Which;
                    floating.Width.Should().Be(
                        Math.Min(WorkspaceFloatingGeometry.DefaultFloatingWidth, window.ActualWidth));
                    floating.Height.Should().Be(
                        Math.Min(WorkspaceFloatingGeometry.DefaultFloatingHeight, window.ActualHeight));
                    floating.Left.Should().Be(window.Left + (window.ActualWidth - floating.Width) / 2,
                        "默认浮窗在宿主窗口上居中");
                    floating.Top.Should().Be(window.Top + (window.ActualHeight - floating.Height) / 2);
                }
                finally { window.Close(); }
            });
        });
    }

    [Fact]
    public void ApplyLayout_Preserves_Explicit_Small_Floating_Geometry()
    {
        RunSta(() =>
        {
            var manager = new DockingManager();
            // 未显示的宿主窗口：浮动窗 Show 推迟到 Loaded，测试不会真的弹窗。
            _ = new Window
            {
                Content = manager,
                ShowActivated = false,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -32000,
                Top = -32000,
            };
            var host = new AvalonDockWorkspaceHost(manager);
            var layout = new WorkspaceDockTree(
                DockNodeJson.Write(new DockLeaf("trace")),
                "trace",
                [
                    new WorkspaceFloatingWindow(10, 20, 300, 200,
                        DockNodeJson.Write(new DockLeaf("traceviewer")), null),
                ],
                null);

            var result = host.ApplyLayout(layout);

            result.FailedWindows.Should().BeEmpty();
            var floating = host.Manager.FloatingWindows.Should().ContainSingle().Which;
            floating.Width.Should().Be(300, "恢复路径的显式小几何不得被默认尺寸改写");
            floating.Height.Should().Be(200);
            floating.Left.Should().Be(10);
            floating.Top.Should().Be(20);
        });
    }

    private sealed class FixedScreens(params WorkspaceScreenRect[] areas) : IWorkspaceScreenGeometry
    {
        public IReadOnlyList<WorkspaceScreenRect> WorkAreasDip { get; } = areas;

        public WorkspaceScreenRect PrimaryWorkAreaDip { get; } = areas[0];
    }

    /// <summary>让 Show() 之后的布局/消息处理跑完，ActualWidth/Height 才可用。</summary>
    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    // ---------- Task 4 Step 9：单视图关闭 refloat 与批量抑制 ----------

    [Fact]
    public void Close_Floating_View_With_Refloat_Suppressed_Does_Not_Recreate_Windows()
    {
        // 批量 teardown 语义：协调器/适配器会先设 SuppressFloatingRefloat=true，
        // 再逐个 Close 全部视图。宿主必须只停回、不重新浮动，避免 O(n) 次窗口重建。
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            host.ApplyLayout(MultiTabFloatingLayout());
            host.Attach("traceviewer", new Border(), new object());
            host.Attach("vendor.future", new Border(), new object());

            host.SuppressFloatingRefloat = true;
            var windowsBefore = host.FloatingWindowCreateCount;

            var result = host.Close("traceviewer");

            result.Should().Be(WorkspaceDockCloseResult.Closed);
            host.RefloatCount.Should().Be(0,
                "批量 teardown 抑制期间不得重新浮动未受影响窗口");
            host.FloatingWindowCreateCount.Should().Be(windowsBefore,
                "抑制期间关闭视图不得重建浮动窗口");
        });
    }

    [Fact]
    public void Close_Floating_View_Without_Suppression_Refloats_Remaining_Tabs()
    {
        // 对照组：同一关闭路径在未抑制时必须把同组剩余 tab 重新浮起来，
        // 证明 SuppressFloatingRefloat 真的在门控 refloat 分支，而不是计数器恒为 0。
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            host.ApplyLayout(MultiTabFloatingLayout());
            host.Attach("traceviewer", new Border(), new object());
            host.Attach("vendor.future", new Border(), new object());

            var windowsBefore = host.FloatingWindowCreateCount;
            host.SuppressFloatingRefloat = false;

            var result = host.Close("traceviewer");

            result.Should().Be(WorkspaceDockCloseResult.Closed);
            host.RefloatCount.Should().BeGreaterThan(0,
                "未抑制时关闭一个浮动视图必须重新浮动同组其余视图");
            host.FloatingWindowCreateCount.Should().BeGreaterThan(windowsBefore,
                "refloat 必须创建一个新的浮动窗口");

            var survivor = host.Manager.Layout!.Descendents()
                .OfType<LayoutAnchorable>()
                .Single(a => a.ContentId == "vendor.future");
            survivor.IsFloating.Should().BeTrue("剩余 tab 必须回到浮动窗口");
        });
    }

    /// <summary>根停靠树 + 一个含两个 tab 的浮动窗口组（关闭路径共用夹具）。</summary>
    private static WorkspaceDockTree MultiTabFloatingLayout()
        => new(
            DockNodeJson.Write(new DockLeaf("trace")),
            "trace",
            [
                new WorkspaceFloatingWindow(100, 100, 900, 600,
                    DockNodeJson.Write(new DockTabs(["traceviewer", "vendor.future"], 0)), null),
            ],
            null);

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
