using System.Threading;
using System.Windows.Controls;
using AvalonDock;
using AvalonDock.Layout;
using FluentAssertions;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

[Collection(WpfAppTestCollection.Name)]
public sealed class WorkspaceHostReferenceIdentityTests
{
    [Fact]
    public void Detach_Then_Reattach_Keeps_Same_View_And_Vm_Instances()
    {
        var host = new InMemoryWorkspaceDockHost();
        var view = new object();
        var vm = new object();
        host.Attach("trace-a", view, vm);

        host.Detach("trace-a");
        host.Reattach("trace-a");

        host.GetView("trace-a").Should().BeSameAs(view);
        host.GetViewModel("trace-a").Should().BeSameAs(vm);
    }

    [Fact]
    public void Attach_Same_Id_Twice_Throws()
    {
        var host = new InMemoryWorkspaceDockHost();
        host.Attach("trace-a", new object(), new object());

        var act = () => host.Attach("trace-a", new object(), new object());

        act.Should().Throw<InvalidOperationException>().WithMessage("*trace-a*");
    }

    [Fact]
    public void Detach_Unknown_Id_Throws()
    {
        var host = new InMemoryWorkspaceDockHost();
        var act = () => host.Detach("nope");
        act.Should().Throw<InvalidOperationException>().WithMessage("*nope*");
    }

    [Fact]
    public void Activate_On_Unattached_Id_Throws()
    {
        // §5.2：激活未挂载的 id 必须显式失败，不得静默成功。
        var host = new InMemoryWorkspaceDockHost();

        var act = () => host.Activate("never-attached");

        act.Should().Throw<InvalidOperationException>().WithMessage("*never-attached*");
    }

    [Fact]
    public void IsAttached_Reports_Only_Anchor_Presence()
    {
        var host = new InMemoryWorkspaceDockHost();
        host.IsAttached("x").Should().BeFalse();

        host.Attach("x", new object(), new object());
        host.IsAttached("x").Should().BeTrue();

        host.SetVisible("x", visible: false);
        host.IsAttached("x").Should().BeTrue(
            "折叠不等于脱离承载树——IsAttached 只回答锚点在不在（§5.1）");
    }

    [Fact]
    public void SetVisible_False_Then_True_Keeps_Same_Instances()
    {
        var host = new InMemoryWorkspaceDockHost();
        var view = new object();
        var vm = new object();
        host.Attach("x", view, vm);

        host.SetVisible("x", visible: false);
        host.SetVisible("x", visible: true);

        host.GetView("x").Should().BeSameAs(view);
        host.GetViewModel("x").Should().BeSameAs(vm);
    }

    [Fact]
    public void SetVisible_Actually_Toggles_Visibility()
    {
        // 只断言 View/VM 引用无法证明 SetVisible 有副作用（GetView 只读 _attached）；
        // 用内存实现的 IsVisible 探针确认真实折叠/展开，空实现会在这里变红。
        var host = new InMemoryWorkspaceDockHost();
        host.Attach("x", new object(), new object());
        host.IsVisible("x").Should().BeTrue();

        host.SetVisible("x", visible: false);
        host.IsVisible("x").Should().BeFalse("SetVisible(false) 必须真正折叠");

        host.SetVisible("x", visible: true);
        host.IsVisible("x").Should().BeTrue("SetVisible(true) 必须真正展开");
    }

    [Fact]
    public void IsVisible_On_Unattached_Id_Throws()
    {
        var host = new InMemoryWorkspaceDockHost();

        var act = () => host.IsVisible("never-attached");

        act.Should().Throw<InvalidOperationException>().WithMessage("*never-attached*");
    }

    // ---------- Task 10: 保留附件重建布局 ----------

    [Fact]
    public void RebuildLayoutPreservingAttachments_Keeps_Same_View_And_Vm_Instances()
    {
        RunSta(() =>
        {
            var manager = new DockingManager();
            var host = new AvalonDockWorkspaceHost(manager);
            var model = new DockModel();
            model.AddView("trace", null, DockSide.Center);
            model.AddView("dbc", "trace", DockSide.Right);
            host.ApplyModel(model);

            var view = new Border();
            var vm = new object();
            host.Attach("trace", view, vm);

            var target = new DockModel();
            target.AddView("dbc", null, DockSide.Center);
            target.AddView("trace", "dbc", DockSide.Right);
            host.RebuildLayout(WorkspaceDockTreeFactory.FromDockModel(target));

            host.GetView("trace").Should().BeSameAs(view);
            host.GetViewModel("trace").Should().BeSameAs(vm);
            host.HasAnchorFor("dbc").Should().BeTrue();
        });
    }

    [Fact]
    public void Skeleton_And_Attached_Anchorables_Forbid_AutoHide()
    {
        RunSta(() =>
        {
            var manager = new DockingManager();
            var host = new AvalonDockWorkspaceHost(manager);
            var model = new DockModel();
            model.AddView("trace", null, DockSide.Center);
            host.ApplyModel(model);

            var skeleton = manager.Layout!.Descendents()
                .OfType<LayoutAnchorable>()
                .Single(a => a.ContentId == "trace");
            skeleton.CanAutoHide.Should().BeFalse(
                "骨架锚点不得被用户拖成窗口边缘的自动隐藏竖条");

            // 无骨架 id 的纯 Attach 新建路径同样要装守卫。
            host.Attach("dbc", new Border(), new object());
            var attached = manager.Layout!.Descendents()
                .OfType<LayoutAnchorable>()
                .Single(a => a.ContentId == "dbc");
            attached.CanAutoHide.Should().BeFalse(
                "运行期新建的锚点同样不得开启自动隐藏");
        });
    }

    [Fact]
    public void RebuildLayout_Falls_Back_To_First_Materialized_View_When_Previous_Active_Is_Gone()
    {
        RunSta(() =>
        {
            var manager = new DockingManager();
            var host = new AvalonDockWorkspaceHost(manager);
            var model = new DockModel();
            model.AddView("trace", null, DockSide.Center);
            model.MoveToTab("dbc", "trace");
            host.ApplyModel(model);

            host.Attach("trace", new Border(), new object());
            host.Attach("dbc", new Border(), new object());
            host.Activate("dbc");

            // 目标树不含 dbc：重建后它进入隐藏锚点，不能继续当活动视图。
            var target = new DockModel();
            target.AddView("trace", null, DockSide.Center);
            host.RebuildLayout(WorkspaceDockTreeFactory.FromDockModel(target));

            host.ActiveViewInstanceId.Should().Be(
                "trace", "原活动视图不在目标树时应回退到第一个已物化视图");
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
