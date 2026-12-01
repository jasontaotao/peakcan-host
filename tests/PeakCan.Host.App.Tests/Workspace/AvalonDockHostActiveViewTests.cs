using System.Threading;
using System.Windows.Controls;
using AvalonDock;
using FluentAssertions;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

[Collection(WpfAppTestCollection.Name)]
public sealed class AvalonDockHostActiveViewTests
{
    [Fact]
    public void ActiveViewChanged_Fires_With_The_Instance_Id_When_A_View_Is_Activated()
    {
        RunSta(() =>
        {
            // 用户点标签页时，激活不走 WorkspaceViewController.Activate——它直接改
            // DockingManager.ActiveContent。所以壳必须订阅 ActiveContentChanged，
            // 否则顶部「实时/回放」在用户点标签后永远不更新。
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            var model = new DockModel();
            model.AddView("trace", target: null, DockSide.Center);
            model.AddView("dbc", target: "trace", DockSide.Right);
            host.ApplyModel(model);
            host.Attach("trace", new Border(), new object());
            host.Attach("dbc", new Border(), new object());

            var seen = new List<string?>();
            host.ActiveViewChanged += id => seen.Add(id);

            host.Activate("dbc");

            seen.Should().Contain("dbc",
                "壳必须把 ActiveContent 的变化翻译成实例 ID，否则顶部数据来源永远不更新");
            host.ActiveViewInstanceId.Should().Be("dbc");
        });
    }

    [Fact]
    public void ActiveViewInstanceId_Is_Null_When_Nothing_Is_Active()
    {
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            host.ApplyModel(new DockModel());

            host.ActiveViewInstanceId.Should().BeNull(
                "没有活动内容时报 null，上层据此显示「—」，不得默认成「实时」");
        });
    }

    /// <summary>
    /// 照抄 <c>AvalonDockHostApplyModelTests.RunSta</c>：DockingManager 是
    /// FrameworkElement，xunit 的 MTA 线程构造它会抛异常。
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
