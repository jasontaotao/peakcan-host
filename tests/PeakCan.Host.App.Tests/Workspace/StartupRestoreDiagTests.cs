using System.IO;
using System.Text.Json.Nodes;
using AvalonDock.Layout;
using FluentAssertions;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// 诊断：启动恢复上次布局后，点击已登记为 Visible 的视图是否还能正常激活。
/// 复现用户日志里的 "view instance 'dbc' is not attached"。
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class StartupRestoreDiagTests
{
    // trace#2/#3 是隐藏的多实例，测试壳没有生产的多实例工厂，激活它们会按目录
    // 契约明确失败（不是本测试要防的状态失配），因此只探测单实例视图。
    private static readonly string[] UserWorkspaceProbeIds =
        ["dbc", "signal.data", "trace", "replay"];

    [Fact]
    public void User_Default_Workspace_Startup_Then_Activate_Should_Not_Throw_NotAttached()
    {
        var source = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "PeakCan.Host", "default.pcworkspace.json");
        if (!File.Exists(source)) return; // 只在存在用户真实文档的机器上跑

        WorkspaceFileOffscreenTests.RunSta(() =>
        {
            var dir = Directory.CreateTempSubdirectory().FullName;
            var docPath = Path.Combine(dir, "user-default.pcworkspace.json");
            File.Copy(source, docPath);

            var shell = WorkspaceFileOffscreenTests.NewShell(out _, startupPath: docPath);
            try
            {
                WorkspaceFileOffscreenTests.ShowShellForTest(shell);

                foreach (var id in UserWorkspaceProbeIds)
                {
                    var state = shell.ViewController!.StateOf(id);
                    var attached = shell.DockHost!.IsAttached(id);
                    var act = () => shell.ViewController.Activate(id);
                    act.Should().NotThrow(
                        $"启动恢复后 {id} 必须可激活（状态={state}, 附件={attached}）");
                }
            }
            finally
            {
                WorkspaceFileOffscreenTests.EnsureShellClosedForTest(shell);
            }
        });
    }

    [Fact]
    public void Startup_Restore_Then_Activate_Should_Not_Throw_NotAttached()
    {
        WorkspaceFileOffscreenTests.RunSta(() =>
        {
            var dir = Directory.CreateTempSubdirectory().FullName;
            var docPath = Path.Combine(dir, "startup-layout.pcworkspace.json");
            var root = new DockSplit(
                DockOrientation.Horizontal, 0.5,
                new DockTabs(["trace", "dbc", "replay"], ActiveIndex: 2),
                new DockTabs(["send", "signal.data"], ActiveIndex: 1));
            SaveDocument(docPath, Doc(
                "startup-layout",
                Tree(DockNodeJson.Write(root)),
                Visible("trace"),
                Visible("dbc"),
                Visible("replay"),
                Visible("send"),
                Visible("signal.data")));

            var shell = WorkspaceFileOffscreenTests.NewShell(out _, startupPath: docPath);
            try
            {
                WorkspaceFileOffscreenTests.ShowShellForTest(shell);

                var state = shell.ViewController!.StateOf("dbc");
                var attached = shell.DockHost!.IsAttached("dbc");

                // 用户点 DBC：控制器按状态决定是否 Materialize。
                var act = () => shell.ViewController.Activate("dbc");
                act.Should().NotThrow(
                    $"启动恢复后 dbc 必须可激活（状态={state}, 附件={attached}）");
            }
            finally
            {
                WorkspaceFileOffscreenTests.EnsureShellClosedForTest(shell);
            }
        });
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

    private static void SaveDocument(string path, WorkspaceDocument document)
    {
        var saved = new WorkspaceStore(new WorkspaceFileStore()).Save(document, path);
        saved.Ok.Should().BeTrue(saved.Message);
    }
}
