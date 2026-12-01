using System.Threading;
using System.Windows;
using FluentAssertions;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels.Xcp;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

// 目录工厂会实例化 WPF UserControl，MTA 线程构造 FrameworkElement 会抛；
// 本类里凡是调用 Factory() 的用例都必须在 STA + 生产资源字典下运行。
[Collection(WpfAppTestCollection.Name)]
public sealed class ViewRegistryTests
{
    private static ViewDescriptor Descriptor(string id, string category = "main", int order = 0) =>
        new(id, $"标题-{id}", category,
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), new object()),
            MenuOrder: order);

    [Fact]
    public void Register_Then_TryGet_Returns_Same_Descriptor()
    {
        var registry = new WorkspaceViewRegistry();
        var descriptor = Descriptor("trace");

        registry.Register(descriptor);

        registry.TryGet("trace", out var found).Should().BeTrue();
        found.Should().BeSameAs(descriptor);
    }

    [Fact]
    public void TryGet_Unknown_Id_Returns_False_Without_Throwing()
    {
        var registry = new WorkspaceViewRegistry();

        registry.TryGet("nope", out var found).Should().BeFalse();
        found.Should().BeNull();
    }

    [Fact]
    public void Register_Duplicate_Id_Throws()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(Descriptor("trace"));

        var act = () => registry.Register(Descriptor("trace"));

        act.Should().Throw<InvalidOperationException>().WithMessage("*trace*");
    }

    [Fact]
    public void MenuItems_Are_Ordered_By_MenuOrder()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(Descriptor("c", order: 30));
        registry.Register(Descriptor("a", order: 10));
        registry.Register(Descriptor("b", order: 20));

        registry.MenuItems().Select(d => d.ViewTypeId).Should().Equal("a", "b", "c");
    }

    [Fact]
    public void ByCategory_Returns_Only_That_Category()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(Descriptor("trace", category: "main"));
        registry.Register(Descriptor("send", category: "right"));

        registry.ByCategory("right").Select(d => d.ViewTypeId).Should().Equal("send");
    }

    [Fact]
    public void Factory_Is_Not_Invoked_Until_Called()
    {
        var calls = 0;
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "trace", "追踪", "main", ViewCapability.None,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => { calls++; return new ViewInstance(new object(), new object()); }));

        registry.TryGet("trace", out var descriptor);
        calls.Should().Be(0, "目录只描述工厂，不得在注册或查询时创建视图（懒加载前提）");

        _ = descriptor!.Factory("trace");
        calls.Should().Be(1);
    }

    /// <summary>
    /// 能力元数据是后续写守卫的分派依据，必须与子 spec 一致，否则写守卫会
    /// 允许/拒绝错误的方向。没有消费者时它是潜在契约——正是需要测试钉住的阶段。
    /// </summary>
    [Fact]
    public void Catalog_Declares_Trace_Online_Only_And_Replay_Write()
    {
        var registry = WorkspaceViewCatalog.Build(
            AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel()));

        registry.TryGet("trace", out var trace).Should().BeTrue();
        trace!.Capabilities.Should().Be(
            ViewCapability.Online | ViewCapability.ReadOnly,
            "子 spec A3：Trace 只做实时，离线日志归 TraceViewer");

        registry.TryGet("replay", out var replay).Should().BeTrue();
        replay!.Capabilities.Should().Be(
            ViewCapability.Offline | ViewCapability.Write,
            "子 spec §5：Replay 回放会写总线，不能标成 ReadOnly");
    }

    /// <summary>
    /// §4.2.1：Signal 拆成 graphics/data 两个视图，各自注册、同属右栏、
    /// 且共享同一个 <see cref="PeakCan.Host.App.ViewModels.SignalViewModel"/> 单例——
    /// 拆视图不得拆数据链。
    /// </summary>
    [Fact]
    public void Catalog_Registers_Signal_Graphics_And_Data_As_Separate_Views()
    {
        var shell = AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel());
        var catalog = WorkspaceViewCatalog.Build(shell);

        catalog.TryGet("signal.data", out var data).Should().BeTrue();
        catalog.TryGet("signal.graphics", out var graphics).Should().BeTrue();

        data!.Category.Should().Be(WorkspaceDockLayoutBuilder.RightCategory);
        graphics!.Category.Should().Be(WorkspaceDockLayoutBuilder.RightCategory);

        // 两个视图的标题必须可区分——都叫「信号」时用户分不清菜单项。
        data.Title.Should().Be("信号数据");
        graphics.Title.Should().Be("信号曲线");

        // 工厂会实例化 UserControl：必须在 STA + 生产资源字典下调用。
        var (dataVm, graphicsVm) = RunStaWithViewResources(() =>
        {
            var d = data.Factory("signal.data");
            var g = graphics.Factory("signal.graphics");
            return (d.ViewModel, g.ViewModel);
        });

        dataVm.Should().BeSameAs(graphicsVm,
            "§4.2：两个视图共享同一 SignalViewModel 单例");
        dataVm.Should().BeSameAs(shell.SignalViewModel);
    }

    /// <summary>
    /// 在 STA 线程上创建生产资源的 WPF Application 后执行 <paramref name="body"/>。
    /// 与 <c>WorkspaceDockLayoutBuilderTests.RunStaWithViewResources</c> 同一先例。
    /// </summary>
    private static T RunStaWithViewResources<T>(Func<T> body)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return LeakedApplicationReset.RunWithTokenResources(body);

        T? result = default;
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { result = LeakedApplicationReset.RunWithTokenResources(body); }
            catch (Exception ex) { captured = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        LeakedApplicationReset.CleanupLeakedApplication();
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30));
        LeakedApplicationReset.CleanupLeakedApplication();
        if (thread.IsAlive)
            throw new TimeoutException("STA thread did not complete within 30 s");
        if (captured is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        return result!;
    }
}
