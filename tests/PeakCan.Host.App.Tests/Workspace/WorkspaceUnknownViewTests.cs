using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using AvalonDock;
using AvalonDock.Layout;
using FluentAssertions;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// Task 6/14：工作区文件里的未知视图类型在真实停靠宿主上的端到端占位行为。
/// 未知视图不创建业务 View/VM，只登记占位；位置/标题/关闭/保存都必须保持原条目。
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class WorkspaceUnknownViewTests
{
    private static void RunSta(Action body) => WorkspaceFileOffscreenTests.RunSta(body);

    private static WorkspaceViewRegistry RegistryWith(params string[] ids)
    {
        var registry = new WorkspaceViewRegistry();
        foreach (var id in ids)
        {
            registry.Register(new ViewDescriptor(
                id, id, WorkspaceDockLayoutBuilder.MainCategory,
                ViewCapability.ReadOnly, ViewInstancePolicy.Single,
                DefaultPlacement.Docked,
                _ => new ViewInstance(new System.Windows.Controls.Border(), new object())));
        }

        return registry;
    }

    [Fact]
    public void Unknown_View_Exact_TreePath_And_TabIndex()
    {
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            var layout = new WorkspaceDockTree(
                DockNodeJson.Write(new DockSplit(DockOrientation.Horizontal, 0.4,
                    new DockLeaf("trace"),
                    new DockTabs(["dbc", "vendor.future"], 1))),
                "vendor.future",
                [], null);
            host.ApplyLayout(layout);

            // 精确树路径：split 根下第二棵子树是 tabs 窗格，未知视图在索引 1。
            // 不能用 RootPanel.Children 直接取 pane（split 会先包一层 LayoutPanel）。
            var pane = host.Manager.Layout!.Descendents()
                .OfType<LayoutAnchorablePane>()
                .Single(p => p.Children.Any(c => c.ContentId == "vendor.future"));
            pane.Children.Select(c => c.ContentId).Should().Equal("dbc", "vendor.future");
            pane.SelectedContentIndex.Should().Be(1);
            host.IsViewPlaced("vendor.future").Should().BeTrue();
        });
    }

    [Fact]
    public void Unknown_View_Title_Is_TypeId()
    {
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            var layout = new WorkspaceDockTree(
                DockNodeJson.Write(new DockTabs(["dbc", "vendor.future"], 1)),
                "dbc", [], null);
            host.ApplyLayout(layout);

            var controller = new WorkspaceViewController(
                RegistryWith("dbc"), host, _ => ViewClosePolicy.Remove(), _ => { });
            controller.RegisterWorkspaceOnlyInstance(
                "vendor.future", "vendor.future", DefaultPlacement.Hidden,
                () =>
                {
                    var vm = new WorkspaceUnknownViewModel("vendor.future", "vendor.future");
                    return new ViewInstance(
                        new WorkspaceUnknownView { DataContext = vm }, vm);
                });

            controller.Materialize("vendor.future");

            var anchorable = host.Manager.Layout!.Descendents()
                .OfType<LayoutAnchorable>()
                .Single(a => a.ContentId == "vendor.future");
            anchorable.Title.Should().Be("vendor.future",
                "未知视图的标题必须是类型 ID，而不是占位类名或空串");

            var view = host.GetView("vendor.future")
                .Should().BeOfType<WorkspaceUnknownView>().Subject;
            ((WorkspaceUnknownViewModel)view.DataContext).TypeId.Should().Be("vendor.future");
        });
    }

    [Fact]
    public void Unknown_View_Close_Only_Removes_Placeholder()
    {
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            var layout = new WorkspaceDockTree(
                DockNodeJson.Write(new DockTabs(["dbc", "vendor.future"], 1)),
                "dbc", [], null);
            host.ApplyLayout(layout);

            var domainStops = 0;
            var controller = new WorkspaceViewController(
                RegistryWith("dbc"), host, _ => ViewClosePolicy.Remove(), _ => domainStops++);
            controller.RegisterWorkspaceOnlyInstance(
                "vendor.future", "vendor.future", DefaultPlacement.Hidden,
                () =>
                {
                    var vm = new WorkspaceUnknownViewModel("vendor.future", "vendor.future");
                    return new ViewInstance(
                        new WorkspaceUnknownView { DataContext = vm }, vm);
                });
            controller.Materialize("vendor.future");

            controller.TryClose("vendor.future", (_, _) => true).Should().BeTrue();

            controller.StateOf("vendor.future").Should().Be(ViewInstanceState.Removed);
            domainStops.Should().Be(0, "未知视图占位没有领域语义，关闭不得执行 DomainStop");
            host.HasAnchorFor("vendor.future").Should().BeFalse();
            var pane = host.Manager.Layout!.Descendents()
                .OfType<LayoutAnchorablePane>()
                .Single(p => p.Children.Any(c => c.ContentId == "dbc"));
            pane.Children.Select(c => c.ContentId).Should().Equal(
                ["dbc"],
                "关闭占位只能移除它自己，同组其它视图必须保留");
        });
    }

    [Fact]
    public void Unknown_View_Save_Writes_Original_Entry()
    {
        RunSta(() =>
        {
            var dir = Directory.CreateTempSubdirectory().FullName;
            var startupPath = Path.Combine(dir, "unknown-view.pcworkspace.json");
            var savedPath = Path.Combine(dir, "unknown-view-saved.pcworkspace.json");

            var state = JsonNode.Parse("""{"memory":42}""")!;
            var raw = JsonNode.Parse(
                """
                {"type":"vendor.future","instance":"vendor.future","lifecycle":"visible",
                 "state":{"memory":42},"pluginData":7}
                """)!.AsObject();
            var document = new WorkspaceDocument(
                1, "unknown-view", null,
                [
                    new WorkspaceViewEntry("trace", "trace", WorkspaceLifecycle.Visible,
                        new JsonObject(), null),
                    new WorkspaceViewEntry("vendor.future", "vendor.future",
                        WorkspaceLifecycle.Visible, state, raw),
                ],
                new WorkspaceDockTree(
                    DockNodeJson.Write(new DockSplit(DockOrientation.Horizontal, 0.4,
                        new DockLeaf("trace"),
                        new DockTabs(["vendor.future"], 0))),
                    "trace", [], null),
                null, new JsonArray(), new JsonArray(), null, null,
                new JsonArray(), new JsonObject(), null, null);
            var store = new WorkspaceStore(new WorkspaceFileStore());
            store.Save(document, startupPath).Ok.Should().BeTrue();

            var shell = WorkspaceFileOffscreenTests.NewShell(out _, startupPath: startupPath);
            WorkspaceFileOffscreenTests.ShowShellForTest(shell);

            shell.WorkspaceCoordinator!.SaveAsCore(savedPath).Ok.Should().BeTrue();

            var saved = JsonNode.Parse(File.ReadAllText(savedPath))!;
            var entry = saved["views"]!.AsArray().OfType<JsonObject>()
                .Single(v => v["type"]!.GetValue<string>() == "vendor.future");
            entry["pluginData"]!.GetValue<int>().Should().Be(7,
                "未知视图条目的原始字段必须原样回写");
            entry["state"]!["memory"]!.GetValue<int>().Should().Be(42);
            entry["lifecycle"]!.GetValue<string>().Should().Be(WorkspaceLifecycle.Visible);

            shell.DockHost!.IsViewPlaced("vendor.future").Should().BeTrue(
                "未知视图必须在恢复后的真实停靠树里占据原位置");

            WorkspaceFileOffscreenTests.CloseShellForTest(shell);
        });
    }
}
