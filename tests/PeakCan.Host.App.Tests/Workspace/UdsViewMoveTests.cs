using FluentAssertions;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// 总 spec §13.2#2 的 UDS 子项：**移动视图后表格状态不重置**。
/// <para>
/// 移动（拖到别的停靠位、叠成 Tab、转浮动再停回）与关闭是两件事：
/// 前者只换承载位置，同一个 View / ViewModel 实例必须原样保留；后者才执行领域停止。
/// 4b 的 6 个 UDS 视图共享一个 <c>UdsViewModel</c> 单例，所以「移动不重建」
/// 意味着面板的选中行、过滤文本、滚动位置都还在——这正是本测试要钉住的不变量。
/// </para>
/// <para>
/// <b>为什么不用真实 AvalonDock</b>：本仓库的控制器契约由
/// <see cref="IWorkspaceDockHost"/> 表达，<see cref="InMemoryWorkspaceDockHost"/>
/// 是它的等价实现（Attach/Detach/Reattach 只做字典标记）。真实停靠库的移动行为
/// 由 §9.2 的人工验收覆盖；这里证明的是**控制器层不因移动而重建实例**。
/// </para>
/// </summary>
public sealed class UdsViewMoveTests
{
    private static readonly string[] UdsViewIds =
        ["uds.session", "uds.did", "uds.routine", "uds.dtc", "uds.flash", "uds.logAnalysis"];

    private static (WorkspaceViewController Controller, InMemoryWorkspaceDockHost Host, UdsViewModel Vm, FactoryCalls Calls)
        NewController()
    {
        var vm = AppShellViewModelTests.NewUdsVmWithLogAnalysisForTests();
        var calls = new FactoryCalls();
        var registry = new WorkspaceViewRegistry();
        foreach (var id in UdsViewIds)
        {
            // 每个视图返回同一份 UdsViewModel——生产 DI 里它们就是同一个单例。
            // 工厂调用次数是本测试的观测点：移动若重建实例，计数就会涨。
            var viewTypeId = id;
            registry.Register(new ViewDescriptor(
                viewTypeId, $"标题-{viewTypeId}", WorkspaceDockLayoutBuilder.MainCategory,
                ViewCapability.Online, ViewInstancePolicy.Single, DefaultPlacement.Docked,
                _ =>
                {
                    calls.Increment(viewTypeId);
                    return new ViewInstance(new object(), vm);
                }));
        }

        var host = new InMemoryWorkspaceDockHost();
        return (new WorkspaceViewController(registry, host, _ => ViewClosePolicy.Hide(), _ => { }),
                host, vm, calls);
    }

    /// <summary>视图工厂调用计数（按视图类型）。</summary>
    private sealed class FactoryCalls
    {
        private readonly Dictionary<string, int> _byType = new(StringComparer.Ordinal);

        public void Increment(string viewTypeId)
            => _byType[viewTypeId] = _byType.GetValueOrDefault(viewTypeId) + 1;

        public int CountOf(string viewTypeId) => _byType.GetValueOrDefault(viewTypeId);
    }

    [Fact]
    public void Moving_A_Uds_View_Keeps_The_Same_View_And_ViewModel()
    {
        var (controller, host, vm, calls) = NewController();

        controller.Activate("uds.did");
        var viewBefore = host.GetView("uds.did");
        var vmBefore = host.GetViewModel("uds.did");
        calls.CountOf("uds.did").Should().Be(1, "首次激活物化一次");

        // 移动 = 从当前承载位摘下，再挂回去（AvalonDock 的 Move/Detach 语义）。
        host.Detach("uds.did");
        host.Reattach("uds.did");

        host.GetView("uds.did").Should().BeSameAs(viewBefore,
            "移动只换承载位置，不重建 View——重建会丢掉滚动位置与列宽");
        host.GetViewModel("uds.did").Should().BeSameAs(vmBefore,
            "移动不重建 ViewModel——重建会让业务状态（选中行、过滤）全部归零");
        vmBefore.Should().BeSameAs(vm, "6 个 UDS 视图共享同一个 UdsViewModel 单例");
        controller.StateOf("uds.did").Should().Be(ViewInstanceState.Visible,
            "移动不是关闭，状态必须仍是可见");

        // 关键断言：移动路径上工厂**一次都没再调**。上面三条 SameAs 在
        // InMemoryWorkspaceDockHost 下是弱证据（字典本来就不会变），
        // 工厂计数才是「没有重建」的直接证明。
        calls.CountOf("uds.did").Should().Be(1,
            "移动不得重新物化实例——工厂再被调用一次就说明 View/VM 被重建了");
    }

    [Fact]
    public void Moving_A_Uds_View_Does_Not_Stop_Its_Domain_Work()
    {
        // 移动不得触发领域停止（总 spec §4.2：必须区分 Move/Detach 与 UserClose/AppExit）。
        // 这里用 DomainStop 计数器直接证明：移动路径上一次都没调。
        var registry = new WorkspaceViewRegistry();
        var vm = AppShellViewModelTests.NewUdsVmWithLogAnalysisForTests();
        registry.Register(new ViewDescriptor(
            "uds.session", "诊断会话", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Online, ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), vm)));

        var host = new InMemoryWorkspaceDockHost();
        var domainStops = 0;
        var controller = new WorkspaceViewController(
            registry, host, _ => ViewClosePolicy.RemoveWithStop(), _ => domainStops++);

        controller.Activate("uds.session");
        host.Detach("uds.session");
        host.Reattach("uds.session");

        domainStops.Should().Be(0,
            "移动视图不能让 TesterPresent 停掉——用户只是把面板拖到了别的位置");

        // 对照：真实关闭才停。证明这个计数器不是恒 0 的空转。
        controller.TryClose("uds.session", (_, _) => true);
        domainStops.Should().Be(1, "真实关闭走 DomainStop——否则上面的 0 证明不了任何事");
    }

    [Fact]
    public void Moving_A_Uds_View_Preserves_The_Selected_Transaction()
    {
        // 事务列表是 uds.session 视图里的 DataGrid，选中行走 VM 属性。
        // 移动后选中必须还在——否则用户拖一下面板，正在看的事务就没了。
        var (controller, host, vm, _) = NewController();

        controller.Activate("uds.session");
        var selected = new PeakCan.Host.App.Services.Uds.UdsTransaction(
            Index: 7,
            RequestSid: 0x22,
            RequestName: "读取 DID 0xF190",
            State: PeakCan.Host.App.Services.Uds.UdsTransactionState.Completed,
            Origin: PeakCan.Host.App.Services.Uds.UdsStackOrigin.Diagnostic);
        vm.SelectedTransaction = selected;

        host.Detach("uds.session");
        host.Reattach("uds.session");

        vm.SelectedTransaction.Should().BeSameAs(selected,
            "移动不重置表格选中行——这是 §13.2#2「UDS 子项」的核心断言");
    }
}
