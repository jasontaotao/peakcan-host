using FluentAssertions;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;
using WorkspaceDockLayoutBuilder = PeakCan.Host.App.Workspace.Wpf.WorkspaceDockLayoutBuilder;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// 3a-1：视图的数据来源由视图类型决定（子 spec §11.3）。
/// </summary>
public class ViewDataSourceTests
{
    private static WorkspaceViewController NewController()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "replay", "回放", "main", ViewCapability.Offline | ViewCapability.Write,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), new object())));
        registry.Register(new ViewDescriptor(
            "trace", "追踪", "main", ViewCapability.Online | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), new object())));
        registry.Register(new ViewDescriptor(
            "traceviewer", "追踪查看器", "main",
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Floating,
            _ => new ViewInstance(new object(), new object())));
        var host = new InMemoryWorkspaceDockHost();
        return new WorkspaceViewController(registry, host, _ => ViewClosePolicy.Hide(), domainStop: () => { });
    }

    [Fact]
    public void Replay_View_Reports_Replay()
    {
        var c = NewController();
        c.ResolveDataSource("replay").Should().Be(ViewDataSource.Replay);
    }

    [Fact]
    public void Every_Other_View_Reports_Realtime()
    {
        var c = NewController();
        c.ResolveDataSource("trace").Should().Be(ViewDataSource.Realtime,
            "本批没有其他离线来源，其余视图一律实时");
    }

    [Fact]
    public void Unknown_View_Reports_Null_Not_Realtime()
    {
        var c = NewController();
        c.ResolveDataSource("nope").Should().BeNull(
            "取不到活动视图时顶部显示「—」，不得默认成「实时」（§11.3）");
    }

    [Fact]
    public void Right_Panel_Views_Are_Identified_But_Still_Have_A_Data_Source()
    {
        // 右栏与主区域在同一个停靠树里，激活「发送」也触发 ActiveViewChanged。
        // 调用方必须能区分「右栏 → 忽略」与「未知 → 清空」——把两者混成一个 null
        // 会让窗口无法执行正确动作，启动时最后点亮的右栏会把顶部清成「—」。
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "send", "发送", WorkspaceDockLayoutBuilder.RightCategory,
            ViewCapability.Online | ViewCapability.Write,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), new object())));
        var c = new WorkspaceViewController(
            registry, new InMemoryWorkspaceDockHost(), _ => ViewClosePolicy.Hide(), domainStop: () => { });

        c.IsRightPanelView("send").Should().BeTrue(
            "右栏视图必须可识别，否则调用方只能把它当未知实例清空顶部");
        c.ResolveDataSource("send").Should().Be(ViewDataSource.Realtime,
            "右栏看的也是实时数据，只是不参与顶部显示——「不参与」不是「没有来源」");
    }

    [Fact]
    public void Unknown_Instance_Is_Not_A_Right_Panel_View()
    {
        // 未知实例与右栏是两回事：前者该清空顶部，后者该被忽略。
        var c = NewController();
        c.IsRightPanelView("nope").Should().BeFalse(
            "未知实例不得被误判成右栏，否则顶部该清空时反而不动");
    }

    [Fact]
    public void Closing_The_Active_View_Clears_The_Active_Instance_Id()
    {
        // 接口契约：无活动内容时 ActiveViewInstanceId 必须是 null。
        // Close 掉活动视图后不复位，属性会一直返回已关闭实例的 id——
        // 顶部「实时/回放」就会一直显示一个已经不存在的视图的来源。
        var host = new InMemoryWorkspaceDockHost();
        host.Attach("trace", new object(), new object());
        host.Activate("trace");
        host.ActiveViewInstanceId.Should().Be("trace");

        var seen = new List<string?>();
        host.ActiveViewChanged += id => seen.Add(id);
        host.Close("trace");

        host.ActiveViewInstanceId.Should().BeNull("关掉活动视图后就没有活动内容了");
        seen.Should().Contain((string?)null, "关闭也必须广播，否则订阅方不知道要清空");
    }

    [Fact]
    public void TraceViewer_Reports_OfflineReadOnly()
    {
        var c = NewController();
        c.ResolveDataSource("traceviewer").Should().Be(ViewDataSource.OfflineReadOnly);
    }

    [Fact]
    public void UdsLogAnalysis_ResolvesOfflineReadOnly()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "uds.logAnalysis", "日志分析", "main",
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), new object())));
        var c = new WorkspaceViewController(
            registry, new InMemoryWorkspaceDockHost(), _ => ViewClosePolicy.Hide(), domainStop: () => { });

        c.ResolveDataSource("uds.logAnalysis").Should().Be(ViewDataSource.OfflineReadOnly,
            "Offline|ReadOnly 视图不得默认成实时");
    }

    [Fact]
    public void Only_TraceViewer_Returns_OfflineReadOnly()
    {
        // 第 8 批：traceviewer 是唯一返回 OfflineReadOnly 的视图；
        // replay 仍是 Replay，trace 仍是 Realtime。
        var c = NewController();
        c.ResolveDataSource("replay").Should().Be(ViewDataSource.Replay);
        c.ResolveDataSource("trace").Should().Be(ViewDataSource.Realtime);
        c.ResolveDataSource("traceviewer").Should().Be(ViewDataSource.OfflineReadOnly);
    }
}
