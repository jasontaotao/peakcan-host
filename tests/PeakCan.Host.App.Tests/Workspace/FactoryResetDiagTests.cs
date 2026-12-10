using AvalonDock;
using AvalonDock.Layout;
using FluentAssertions;
using PeakCan.Host.App.Tests.Collections;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// 恢复出厂布局的端到端回归：真实壳重建骨架后，活动视图必须仍是已物化的内容，
/// 不能落到默认骨架里未物化的空标签（否则主区域全白）。
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class FactoryResetDiagTests
{
    [Fact]
    public void FactoryReset_Restores_Active_Content_After_Rebuild()
    {
        WorkspaceFileOffscreenTests.RunSta(() =>
        {
            var shell = WorkspaceFileOffscreenTests.NewShell(out _);
            try
            {
                WorkspaceFileOffscreenTests.ShowShellForTest(shell);

                // 启动默认布局只物化首个主视图（trace）；用户再打开并切到 DBC。
                shell.ViewController!.Activate("dbc");
                var dbcView = shell.DockHost!.GetView("dbc");
                dbcView.Should().NotBeNull("前置：DBC 必须先物化");
                shell.DockHost.ActiveViewInstanceId.Should().Be("dbc", "前置：用户当前在看 DBC");

                // 记录重建前的锚点：目标树的活动项恒为 null、用户当前有活动视图，
                // 二者不等，因此 reset 一定会走整树重建（无需再人为偏离布局）。
                var beforeAnchor = FindAnchorable(shell, "dbc");
                beforeAnchor.Should().NotBeNull();
                WorkspaceFileOffscreenTests.PumpForTest();

                var result = shell.WorkspaceCoordinator!.RestoreFactoryLayout(shell);
                result.Ok.Should().BeTrue(result.Message ?? "恢复出厂布局应成功");

                WorkspaceFileOffscreenTests.PumpForTest();

                var afterAnchor = FindAnchorable(shell, "dbc");
                afterAnchor.Should().NotBeNull("重建后 DBC 锚点必须仍在布局树里");
                afterAnchor.Should().NotBeSameAs(beforeAnchor, "前置：reset 必须真的重建了骨架");
                afterAnchor!.Content.Should().BeSameAs(
                    dbcView, "重建布局只重排骨架，不得丢掉已挂载视图内容");

                // 核心回归：重建后活动项必须是用户之前的活动视图且已物化，
                // 不能落到骨架默认的未物化空标签（用户看到的『面板全白』）。
                shell.DockHost.ActiveViewInstanceId.Should().Be(
                    "dbc", "重建前用户正在看 DBC，恢复出厂布局后应保持该活动视图");

                var active = shell.MainDock.Layout!.ActiveContent as LayoutAnchorable;
                active.Should().NotBeNull(
                    "重建后必须有活动内容，否则库会显示 SelectedContentIndex 指向的空骨架白板");
                active!.ContentId.Should().Be("dbc");
                active.Content.Should().BeSameAs(dbcView);
            }
            finally
            {
                WorkspaceFileOffscreenTests.EnsureShellClosedForTest(shell);
            }
        });
    }

    private static LayoutAnchorable? FindAnchorable(AppShell shell, string id)
        => shell.MainDock.Layout?.Descendents()
            .OfType<LayoutAnchorable>()
            .FirstOrDefault(a => a.ContentId == id);
}
