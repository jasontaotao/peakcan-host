using FluentAssertions;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceViewControllerTests
{
    [Fact]
    public void Activate_Heals_Visible_State_When_Host_Attachment_Is_Gone()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "dbc", "DBC", "main", ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), new object())));
        var host = new InMemoryWorkspaceDockHost();
        var controller = new WorkspaceViewController(
            registry, host, _ => ViewClosePolicy.Remove(), _ => { });

        controller.Activate("dbc");
        controller.StateOf("dbc").Should().Be(ViewInstanceState.Visible);
        host.IsAttached("dbc").Should().BeTrue();

        // 模拟附件在控制器不知情时丢失（布局重建半途/外部关闭）。
        // 生产症状：用户点击标签 → "view instance 'dbc' is not attached"，
        // 面板保持空白，且每次点击都失败。
        host.Close("dbc").Should().Be(WorkspaceDockCloseResult.Closed);
        host.IsAttached("dbc").Should().BeFalse();

        var act = () => controller.Activate("dbc");

        act.Should().NotThrow(
            "状态与宿主失配时控制器必须自愈，不能把过期的 Visible 当真理");
        controller.StateOf("dbc").Should().Be(ViewInstanceState.Visible);
        host.IsAttached("dbc").Should().BeTrue("自愈后必须重新挂载附件");
    }

    [Fact]
    public void Heal_Does_Not_Reapply_Default_Floating_After_Attachment_Lost()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "script", "脚本", "main", ViewCapability.Write,
            ViewInstancePolicy.Single, DefaultPlacement.Floating,
            _ => new ViewInstance(new object(), new object())));
        var host = new InMemoryWorkspaceDockHost();
        var controller = new WorkspaceViewController(
            registry, host, _ => ViewClosePolicy.Remove(), _ => { });

        controller.Activate("script");
        host.IsFloating("script").Should().BeTrue("前置：默认 Floating 首次打开会浮动");

        // 附件丢失后点击：视图已经被用户打开过，不得再按默认放置弹回浮动窗。
        host.Close("script").Should().Be(WorkspaceDockCloseResult.Closed);
        controller.Activate("script");

        host.IsAttached("script").Should().BeTrue();
        host.IsFloating("script").Should().BeFalse(
            "愈合是恢复已打开视图的承载，不是首次打开，不能再套 DefaultPlacement");
    }

    [Fact]
    public void SetVisible_False_Does_Not_Throw_When_Attachment_Is_Gone()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "dbc", "DBC", "main", ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), new object())));
        var host = new InMemoryWorkspaceDockHost();
        var controller = new WorkspaceViewController(
            registry, host, _ => ViewClosePolicy.Remove(), _ => { });

        controller.Activate("dbc");
        host.Close("dbc").Should().Be(WorkspaceDockCloseResult.Closed);

        var act = () => controller.SetVisible("dbc", visible: false);

        act.Should().NotThrow("附件已丢时关闭只应回正控制器状态，不再向宿主下命令");
        controller.StateOf("dbc").Should().Be(ViewInstanceState.Hidden);
    }

    [Fact]
    public void Materialize_Does_Not_Refloat_A_Restored_Placed_View()
    {
        // 用户上次把 multiframe 停回主布局并保存；重启恢复后骨架里已有锚点。
        // 首次激活不得再按 DefaultPlacement 把它弹成浮动窗。
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "multiframe", "批量发送", "right", ViewCapability.None,
            ViewInstancePolicy.Single, DefaultPlacement.Floating,
            _ => new ViewInstance(new object(), new object())));
        var host = new PreplacedHost();
        var controller = new WorkspaceViewController(
            registry, host, _ => ViewClosePolicy.Hide(), _ => { });

        controller.Activate("multiframe");

        host.DetachCalls.Should().Be(0,
            "恢复出来已经放置的实例不得被默认 Floating 重新弹出");
    }

    [Fact]
    public void Materialize_Detach_Failure_Rolls_Back_The_Attachment()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "multiframe", "批量发送", "right", ViewCapability.None,
            ViewInstancePolicy.Single, DefaultPlacement.Floating,
            _ => new ViewInstance(new object(), new object())));
        var host = new DetachThenThrowingHost();
        var controller = new WorkspaceViewController(
            registry, host, _ => ViewClosePolicy.Hide(), _ => { });

        var act = () => controller.Activate("multiframe");

        act.Should().Throw<InvalidOperationException>().WithMessage("*float failed*");
        controller.StateOf("multiframe").Should().Be(ViewInstanceState.Failed);
        host.IsAttached("multiframe").Should().BeFalse(
            "Detach 失败必须回滚 Attach，否则下次重试永远撞 already attached");
    }

    [Fact]
    public void Close_ContentRetained_Does_Not_CompleteRemoval()
    {
        var h = new Harness("trace");
        h.Host.CloseResultOverride = WorkspaceDockCloseResult.ContentRetained;
        h.ClosePolicy = ViewClosePolicy.Remove();
        var controller = h.CreateController();
        controller.Activate("trace");
        var removed = new List<string>();
        controller.ViewInstanceRemoved += removed.Add;

        controller.TryClose("trace", _ => true).Should().BeFalse();

        removed.Should().BeEmpty("关闭失败不是移除成功");
        controller.StateOf("trace").Should().Be(ViewInstanceState.Visible);
        controller.FailureReasonOf("trace").Should().NotBeNull();
        controller.FailureLeavesContentAttached("trace").Should().BeTrue();
        h.Host.IsAttached("trace").Should().BeTrue();
    }

    [Fact]
    public void Materialize_Detach_Failure_With_ContentRetained_Keeps_The_Created_Vm()
    {
        // Floating 才会走 Detach；失败时宿主没交出内容，实例与 VM 必须原样保留。
        var h = new Harness(DefaultPlacement.Floating, "trace");
        h.Host.DetachThrows = true;
        h.Host.CloseResultOverride = WorkspaceDockCloseResult.ContentRetained;
        var controller = h.CreateController();

        var act = () => controller.Activate("trace");

        act.Should().Throw<InvalidOperationException>();
        controller.StateOf("trace").Should().Be(ViewInstanceState.Failed);
        controller.FailureLeavesContentAttached("trace").Should().BeTrue();
        h.FactoryCalls.Should().Be(1, "失败实例必须保留，重试不得再建第二个 VM");
        h.Host.CloseCalls.Should().Be(1);

        // 重试只做清理性关闭，不得调工厂、不得再次 Attach。
        var retry = () => controller.Activate("trace");
        retry.Should().Throw<InvalidOperationException>();
        h.FactoryCalls.Should().Be(1);
        h.Host.AttachCalls.Should().Be(1);
        h.Host.CloseCalls.Should().Be(2);
    }

    [Fact]
    public void Materialize_Detach_Failure_With_Closed_Rollback_Releases_The_Vm()
    {
        var h = new Harness(DefaultPlacement.Floating, "trace");
        h.Host.DetachThrows = true;
        h.Host.CloseResultOverride = WorkspaceDockCloseResult.Closed;
        var controller = h.CreateController();

        var act = () => controller.Activate("trace");

        act.Should().Throw<InvalidOperationException>();
        controller.StateOf("trace").Should().Be(ViewInstanceState.Failed);
        controller.FailureLeavesContentAttached("trace").Should().BeFalse();
        h.Host.IsAttached("trace").Should().BeFalse();
    }

    [Fact]
    public void Materialization_Failure_Disposes_The_Created_Disposable_Vm()
    {
        var disposed = 0;
        var h = new Harness("trace", viewModelFactory: () => new DisposableVm(() => disposed++));
        h.Host.CloseResultOverride = WorkspaceDockCloseResult.Closed;
        h.Host.AttachThrows = true;
        var controller = h.CreateController();

        controller.Invoking(c => c.Activate("trace")).Should().Throw<InvalidOperationException>();

        disposed.Should().Be(1, "Closed 回滚后内容已脱离，transient VM 必须释放，否则每次重试泄漏一个");
        controller.FailureLeavesContentAttached("trace").Should().BeFalse();
    }

    [Fact]
    public void Materialize_Factory_Failure_Allows_A_Fresh_Retry()
    {
        var calls = 0;
        var h = new Harness("trace", viewModelFactory: () =>
        {
            calls++;
            if (calls == 1) throw new InvalidOperationException("factory boom");
            return new object();
        });
        var controller = h.CreateController();

        controller.Invoking(c => c.Activate("trace")).Should().Throw<InvalidOperationException>();
        controller.StateOf("trace").Should().Be(ViewInstanceState.Failed);
        controller.FailureLeavesContentAttached("trace").Should().BeFalse();

        controller.Activate("trace");

        calls.Should().Be(2, "首次工厂失败不得占住实例名额，重试必须得到新 VM");
        controller.StateOf("trace").Should().Be(ViewInstanceState.Visible);
    }

    private sealed class DisposableVm(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    [Fact]
    public void Materialize_Honors_Floating_Default_Placement()
    {
        var harness = new Harness();
        harness.Registry.Register(new ViewDescriptor(
            "multiframe", "批量发送", "right", ViewCapability.None,
            ViewInstancePolicy.Single, DefaultPlacement.Floating,
            _ => new ViewInstance(new object(), new object())));

        harness.CreateController().Activate("multiframe");

        harness.Host.IsAttached("multiframe").Should().BeTrue();
        harness.Host.IsFloating("multiframe").Should().BeTrue(
            "DefaultPlacement.Floating 必须在首次物化后真的浮动，而不是只写枚举");
    }

    private sealed class Harness
    {
        public WorkspaceViewRegistry Registry { get; } = new();
        public HarnessHost Host { get; } = new();
        public int FactoryCalls { get; private set; }
        public ViewClosePolicy ClosePolicy { get; set; } = ViewClosePolicy.Hide();
        public bool ConfirmResult { get; set; } = true;
        public int ConfirmCalls { get; private set; }
        public int DomainStopCalls { get; private set; }
        public Action? DomainStopHook { get; set; }

        private readonly Func<object>? _viewModelFactory;

        public Harness(params string[] viewTypeIds)
            : this(DefaultPlacement.Docked, viewModelFactory: null, viewTypeIds)
        {
        }

        /// <summary>单视图 + 自定义 ViewModel 工厂（用于验证失败后的释放/重试）。</summary>
        public Harness(string viewTypeId, Func<object> viewModelFactory)
            : this(DefaultPlacement.Docked, viewModelFactory, new[] { viewTypeId })
        {
        }

        /// <summary>显式指定默认承载方式：Detach 失败类用例必须是 Floating 才会走 Detach。</summary>
        public Harness(DefaultPlacement placement, params string[] viewTypeIds)
            : this(placement, viewModelFactory: null, viewTypeIds)
        {
        }

        private Harness(DefaultPlacement placement, Func<object>? viewModelFactory, string[] viewTypeIds)
        {
            _viewModelFactory = viewModelFactory;
            foreach (var id in viewTypeIds)
            {
                Registry.Register(new ViewDescriptor(
                    id, $"标题-{id}", "main", ViewCapability.None,
                    ViewInstancePolicy.Single, placement,
                    _ =>
                    {
                        FactoryCalls++;
                        var viewModel = _viewModelFactory is null ? new object() : _viewModelFactory();
                        return new ViewInstance(new object(), viewModel);
                    }));
            }
        }

        public WorkspaceViewController CreateController() => new(
            Registry, Host,
            _ => ClosePolicy,
            () => { DomainStopCalls++; DomainStopHook?.Invoke(); });

        public bool Confirm(ViewClosePolicy _) { ConfirmCalls++; return ConfirmResult; }
    }

    /// <summary>
    /// 2c：多实例目录的工厂必须拿到实例 ID，控制器必须能按映射把 trace#2 解析回 trace。
    /// </summary>
    [Fact]
    public void Multiple_Instance_Factory_Receives_The_Instance_Id()
    {
        var registry = new WorkspaceViewRegistry();
        var seen = new List<string>();
        registry.Register(new ViewDescriptor(
            "trace", "追踪", "main", ViewCapability.None,
            ViewInstancePolicy.Multiple, DefaultPlacement.Docked,
            id => { seen.Add(id); return new ViewInstance(new object(), new object()); }));

        var host = new InMemoryWorkspaceDockHost();
        var controller = new WorkspaceViewController(
            registry, host, _ => ViewClosePolicy.Hide(), () => { });

        controller.TryAddInstance("trace", out var first, out _).Should().BeTrue();
        controller.TryAddInstance("trace", out var second, out _).Should().BeTrue();

        first.Should().Be("trace");
        second.Should().Be("trace#2");

        controller.Materialize(first);
        controller.Materialize(second);

        seen.Should().Equal("trace", "trace#2")
            .And.HaveCount(2, "工厂按实例 ID 构造，不能只给一个无参工厂");
        controller.ResolveTypeId("trace#2").Should().Be("trace");
    }

    /// <summary>2c §3.3：第 5 个实例被拒绝，且拒绝不占名额。</summary>
    [Fact]
    public void Fifth_Instance_Is_Rejected_And_Does_Not_Consume_A_Slot()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "trace", "追踪", "main", ViewCapability.None,
            ViewInstancePolicy.Multiple, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), new object())));

        var controller = new WorkspaceViewController(
            registry, new InMemoryWorkspaceDockHost(), _ => ViewClosePolicy.Hide(), () => { });

        for (var i = 0; i < 4; i++)
            controller.TryAddInstance("trace", out _, out _).Should().BeTrue();

        controller.TryAddInstance("trace", out _, out var rejection).Should().BeFalse();
        rejection.Should().Contain("4");
        controller.Allocations.Count(a => a.ViewTypeId == "trace").Should().Be(4);
    }

    /// <summary>2c §3.3：工厂失败后必须释放预留，不占名额。</summary>
    [Fact]
    public void Factory_Failure_Releases_The_Reserved_Slot()
    {
        var registry = new WorkspaceViewRegistry();
        var calls = 0;
        registry.Register(new ViewDescriptor(
            "trace", "追踪", "main", ViewCapability.None,
            ViewInstancePolicy.Multiple, DefaultPlacement.Docked,
            _ =>
            {
                calls++;
                if (calls == 2) throw new InvalidOperationException("boom");
                return new ViewInstance(new object(), new object());
            }));

        var controller = new WorkspaceViewController(
            registry, new InMemoryWorkspaceDockHost(), _ => ViewClosePolicy.Hide(), () => { });

        controller.TryAddInstance("trace", out _, out _).Should().BeTrue();
        var act = () => controller.Materialize("trace#2");
        act.Should().Throw<InvalidOperationException>();

        controller.Allocations.Count(a => a.ViewTypeId == "trace")
            .Should().Be(1, "工厂失败后必须释放预留，不占名额（§3.3）");
    }

    /// <summary>
    /// 2b Task 2：实例真正被移除时控制器要发事件，发布者的 Dispose 才有挂载点。
    /// Hide 不触发——实例还在，可唤回。
    /// </summary>
    [Fact]
    public void ViewInstanceRemoved_Fires_On_Remove_But_Not_On_Hide()
    {
        // 复用本文件既有的 Harness（内嵌类，ctor 接受 viewTypeIds）。
        var h = new Harness("trace", "replay");
        var controller = h.CreateController();

        var removed = new List<string>();
        controller.ViewInstanceRemoved += id => removed.Add(id);

        h.ClosePolicy = ViewClosePolicy.Hide();
        controller.Materialize("trace");
        controller.TryClose("trace", _ => true);

        removed.Should().BeEmpty("Hide 只是折叠，实例还在");

        h.ClosePolicy = ViewClosePolicy.Remove();
        controller.Materialize("replay");
        controller.TryClose("replay", _ => true);

        removed.Should().ContainSingle().Which.Should().Be("replay");
    }

    /// <summary>测试替身基类：除 Close 外全部转发给内存宿主。</summary>
    private abstract class HostProxy : IWorkspaceDockHost
    {
        protected InMemoryWorkspaceDockHost Inner { get; } = new();

        /// <summary>Detach 先真的脱离再抛异常，模拟宿主"已摘掉锚点但仍报错"。</summary>
        public bool DetachThrows { get; set; }

        /// <summary>Attach 直接失败，模拟视图接入宿主时出错。</summary>
        public bool AttachThrows { get; set; }

        public WorkspaceDockCloseResult CloseResultOverride { get; set; } = WorkspaceDockCloseResult.Closed;

        public int AttachCalls { get; private set; }

        /// <summary>由派生替身的 Close 累加（基类不实现 Close）。</summary>
        public int CloseCalls { get; protected set; }

        /// <summary>测试探针：是否已浮动（宿主具体实现，不在接口上）。</summary>
        public bool IsFloating(string viewInstanceId) => Inner.IsFloating(viewInstanceId);

        public event Action<string>? CloseRequested
        {
            add => Inner.CloseRequested += value;
            remove => Inner.CloseRequested -= value;
        }

        public void Attach(string viewInstanceId, object view, object viewModel)
        {
            AttachCalls++;
            if (AttachThrows) throw new InvalidOperationException("attach failed");
            Inner.Attach(viewInstanceId, view, viewModel);
        }

        public virtual void Detach(string viewInstanceId)
        {
            Inner.Detach(viewInstanceId);
            if (DetachThrows) throw new InvalidOperationException("detach failed");
        }

        public void Reattach(string viewInstanceId) => Inner.Reattach(viewInstanceId);

        // Task 4：布局捕获/恢复契约转发给内存宿主（接口新增成员）。
        public WorkspaceDockTree CaptureLayout() => Inner.CaptureLayout();

        public WorkspaceLayoutApplyResult ApplyLayout(WorkspaceDockTree layout)
            => Inner.ApplyLayout(layout);

        public object GetView(string viewInstanceId) => Inner.GetView(viewInstanceId);

        public object GetViewModel(string viewInstanceId) => Inner.GetViewModel(viewInstanceId);

        public void Activate(string viewInstanceId) => Inner.Activate(viewInstanceId);

        public bool IsAttached(string viewInstanceId) => Inner.IsAttached(viewInstanceId);

        public virtual bool IsViewPlaced(string viewInstanceId) => Inner.IsViewPlaced(viewInstanceId);

        public void SetVisible(string viewInstanceId, bool visible)
            => Inner.SetVisible(viewInstanceId, visible);

        public string? ActiveViewInstanceId => Inner.ActiveViewInstanceId;

        public event Action<string?>? ActiveViewChanged
        {
            add => Inner.ActiveViewChanged += value;
            remove => Inner.ActiveViewChanged -= value;
        }

        public abstract WorkspaceDockCloseResult Close(string viewInstanceId);
    }

    /// <summary>
    /// 测试替身：Close 先真的从宿主脱离，再抛异常——模拟 AvalonDock 宿主
    /// "浮动内容停不回主布局时已摘掉锚点但仍报错"的真实路径。
    /// </summary>
    private sealed class PreplacedHost : HostProxy
    {
        public int DetachCalls { get; private set; }

        public override bool IsViewPlaced(string viewInstanceId) => true;

        public override void Detach(string viewInstanceId) => DetachCalls++;

        public override WorkspaceDockCloseResult Close(string viewInstanceId)
            => WorkspaceDockCloseResult.Closed;
    }

    private sealed class DetachThenThrowingHost : HostProxy
    {
        public override void Detach(string viewInstanceId)
        {
            Inner.Detach(viewInstanceId);
            throw new InvalidOperationException("float failed");
        }

        public override WorkspaceDockCloseResult Close(string viewInstanceId)
            => Inner.Close(viewInstanceId);
    }

    /// <summary>
    /// 测试替身：Close 先真的从宿主脱离，再返回 Closed——新契约用返回值表达
    /// “内容已完全关闭”，不再靠异常传达部分完成。
    /// </summary>
    private sealed class DetachingThenClosedHost : HostProxy
    {
        public override WorkspaceDockCloseResult Close(string viewInstanceId)
            => Inner.Close(viewInstanceId);
    }

    /// <summary>
    /// 测试替身：Close 抛异常但保持挂载——模拟宿主拒绝关闭且锚点仍在的情况。
    /// 控制器不得把这种"没关掉"误记为 Removed。
    /// </summary>
    private sealed class ThrowingWithoutDetachingHost : HostProxy
    {
        public override WorkspaceDockCloseResult Close(string viewInstanceId)
            => throw new InvalidOperationException($"view instance '{viewInstanceId}' refused to close");
    }

    /// <summary>测试替身：Close 返回「内容仍保留」，用于验证控制器不完成移除。</summary>
    private sealed class ContentRetainingHost : HostProxy
    {
        public override WorkspaceDockCloseResult Close(string viewInstanceId)
        {
            CloseCalls++;
            return WorkspaceDockCloseResult.ContentRetained;
        }
    }

    /// <summary>
    /// Harness 使用的可配置宿主：Closed 时真的从内存宿主脱离；
    /// ContentRetained 时保持挂载，符合「内容仍被宿主持有」的语义。
    /// </summary>
    private sealed class HarnessHost : HostProxy
    {
        public override WorkspaceDockCloseResult Close(string viewInstanceId)
        {
            CloseCalls++;
            return CloseResultOverride == WorkspaceDockCloseResult.ContentRetained
                ? WorkspaceDockCloseResult.ContentRetained
                : Inner.Close(viewInstanceId);
        }
    }

    [Fact]
    public void Activate_On_NotCreated_Instance_Materializes_First()
    {
        // Review Focus #1：先 Materialize 再 Activate，否则宿主对未知 id 抛异常。
        var h = new Harness("trace");
        var controller = h.CreateController();

        controller.StateOf("trace").Should().Be(ViewInstanceState.NotCreated);

        controller.Activate("trace");

        controller.StateOf("trace").Should().Be(ViewInstanceState.Visible);
        h.FactoryCalls.Should().Be(1);
        h.Host.IsAttached("trace").Should().BeTrue();
    }

    [Fact]
    public void Activate_Twice_Does_Not_Rebuild_Instance()
    {
        var h = new Harness("trace");
        var controller = h.CreateController();

        controller.Activate("trace");
        var view = h.Host.GetView("trace");
        controller.Activate("trace");

        h.FactoryCalls.Should().Be(1, "重复激活只切换可见性，不得重建（§5.2 单例只激活）");
        h.Host.GetView("trace").Should().BeSameAs(view);
    }

    [Fact]
    public void Hidden_View_Reactivate_Reuses_Same_Instance()
    {
        // Review Focus #4：隐藏是折叠，唤回必须复用旧实例。
        var h = new Harness("trace");
        var controller = h.CreateController();
        controller.Activate("trace");
        var view = h.Host.GetView("trace");

        controller.SetVisible("trace", visible: false);
        controller.StateOf("trace").Should().Be(ViewInstanceState.Hidden);

        controller.Activate("trace");

        controller.StateOf("trace").Should().Be(ViewInstanceState.Visible);
        h.FactoryCalls.Should().Be(1, "唤回隐藏视图不得重新执行工厂");
        h.Host.GetView("trace").Should().BeSameAs(view);
    }

    [Fact]
    public void Only_First_View_Is_Materialized_On_Startup()
    {
        // Review Focus #5：懒加载——启动只建首个视图。
        var h = new Harness("trace", "dbc", "replay");
        var controller = h.CreateController();

        controller.Activate("trace");

        h.FactoryCalls.Should().Be(1, "其余视图必须保持 NotCreated，否则启动即建全部（WebView2 延迟）");
        controller.StateOf("dbc").Should().Be(ViewInstanceState.NotCreated);
    }

    [Fact]
    public void Factory_Failure_Transitions_To_Failed_And_Retry_Succeeds()
    {
        var registry = new WorkspaceViewRegistry();
        var attempts = 0;
        registry.Register(new ViewDescriptor(
            "boom", "坏视图", "main", ViewCapability.None,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ =>
            {
                attempts++;
                if (attempts == 1) throw new InvalidOperationException("WebView2 Runtime 缺失");
                return new ViewInstance(new object(), new object());
            }));
        var host = new InMemoryWorkspaceDockHost();
        var controller = new WorkspaceViewController(registry, host, _ => ViewClosePolicy.Hide(), () => { });

        var first = () => controller.Activate("boom");
        first.Should().Throw<InvalidOperationException>().WithMessage("*WebView2*");
        controller.StateOf("boom").Should().Be(ViewInstanceState.Failed);
        controller.FailureReasonOf("boom").Should().Contain("WebView2");

        controller.Activate("boom");
        controller.StateOf("boom").Should().Be(ViewInstanceState.Visible);
        attempts.Should().Be(2);
    }

    [Fact]
    public void TryClose_Hide_Destination_Keeps_Instance()
    {
        var h = new Harness("trace");
        h.ClosePolicy = ViewClosePolicy.Hide();
        var controller = h.CreateController();
        controller.Activate("trace");
        var view = h.Host.GetView("trace");

        var closed = controller.TryClose("trace", h.Confirm);

        closed.Should().BeTrue();
        controller.StateOf("trace").Should().Be(ViewInstanceState.Hidden);
        h.Host.IsAttached("trace").Should().BeTrue("Hide 不脱离承载树");
        h.Host.GetView("trace").Should().BeSameAs(view);
    }

    [Fact]
    public void TryClose_Confirm_Cancelled_Has_No_Side_Effects()
    {
        // §5.4：取消确认必须回到"什么都没发生"。
        var h = new Harness("replay");
        h.ClosePolicy = ViewClosePolicy.RemoveWithStopAndConfirm();
        h.ConfirmResult = false;
        var controller = h.CreateController();
        controller.Activate("replay");
        var view = h.Host.GetView("replay");

        var closed = controller.TryClose("replay", h.Confirm);

        closed.Should().BeFalse();
        h.ConfirmCalls.Should().Be(1);
        h.DomainStopCalls.Should().Be(0, "确认被取消时不得执行领域停止");
        controller.StateOf("replay").Should().Be(ViewInstanceState.Visible);
        h.Host.GetView("replay").Should().BeSameAs(view);
    }

    [Fact]
    public void TryClose_RemoveWithStop_Runs_DomainStop_Before_Removal()
    {
        var h = new Harness("bench");
        h.ClosePolicy = ViewClosePolicy.RemoveWithStop();
        var attachedWhenStopRan = false;
        h.DomainStopHook = () => attachedWhenStopRan = h.Host.IsAttached("bench");
        var controller = h.CreateController();
        controller.Activate("bench");

        controller.TryClose("bench", h.Confirm);

        h.DomainStopCalls.Should().Be(1);
        h.ConfirmCalls.Should().Be(0, "没有 Confirm 修饰时不弹确认");
        attachedWhenStopRan.Should().BeTrue("DomainStop 必须在宿主移除之前执行，否则停领域任务时视图已不在承载树里");
        controller.StateOf("bench").Should().Be(ViewInstanceState.Removed);
        h.Host.IsAttached("bench").Should().BeFalse();
    }

    [Fact]
    public void TryClose_Twice_Does_Not_Repeat_DomainStop()
    {
        // Removed 之后再关闭必须是无副作用的空操作，否则重复弹确认、重复停领域任务。
        var h = new Harness("bench");
        h.ClosePolicy = ViewClosePolicy.RemoveWithStopAndConfirm();
        var controller = h.CreateController();
        controller.Activate("bench");

        controller.TryClose("bench", h.Confirm);
        var confirmCallsAfterFirst = h.ConfirmCalls;

        controller.TryClose("bench", h.Confirm);

        h.DomainStopCalls.Should().Be(1, "第二次关闭不得重复执行领域停止");
        h.ConfirmCalls.Should().Be(confirmCallsAfterFirst, "第二次关闭不得再解析策略或弹确认");
        controller.StateOf("bench").Should().Be(ViewInstanceState.Removed);
    }

    [Fact]
    public void Closed_Close_After_Detach_Completes_Removal_And_Allows_Rematerialize()
    {
        // 新契约用返回值表达「先脱离、再报告关闭完成」：宿主返回 Closed 后控制器
        // 必须完成移除；否则后续 Activate 会走 Visible 快路径，撞宿主
        // "not attached" 且无法从菜单恢复。（旧契约用「先脱离再抛异常」表达同一场景。）
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "floating", "浮动视图", "main", ViewCapability.None,
            ViewInstancePolicy.Single, DefaultPlacement.Floating,
            _ => new ViewInstance(new object(), new object())));
        var host = new DetachingThenClosedHost();
        var controller = new WorkspaceViewController(registry, host, _ => ViewClosePolicy.Remove(), () => { });
        controller.Activate("floating");

        controller.TryClose("floating", _ => true).Should().BeTrue();

        host.IsAttached("floating").Should().BeFalse();
        controller.StateOf("floating").Should().Be(ViewInstanceState.Removed);

        // 重新唤回必须重建并成功激活，而不是抛 "is not attached"。
        controller.Activate("floating");

        controller.StateOf("floating").Should().Be(ViewInstanceState.Visible);
        host.IsAttached("floating").Should().BeTrue();
    }

    [Fact]
    public void Throwing_Close_While_Still_Attached_Leaves_State_Visible()
    {
        // 宿主抛异常但锚点仍在：没有真正关掉，控制器不得误记为 Removed，异常照常上抛。
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "stuck", "无法关闭的视图", "main", ViewCapability.None,
            ViewInstancePolicy.Single, DefaultPlacement.Floating,
            _ => new ViewInstance(new object(), new object())));
        var host = new ThrowingWithoutDetachingHost();
        var controller = new WorkspaceViewController(registry, host, _ => ViewClosePolicy.Remove(), () => { });
        controller.Activate("stuck");

        var close = () => controller.TryClose("stuck", _ => true);
        close.Should().Throw<InvalidOperationException>().WithMessage("*stuck*");

        controller.StateOf("stuck").Should().Be(ViewInstanceState.Visible);
        host.IsAttached("stuck").Should().BeTrue("宿主未脱离，状态必须保持原样");
    }

    [Fact]
    public void Materialize_Unknown_Id_Throws_With_Id_In_Message()
    {
        var h = new Harness("trace");
        var controller = h.CreateController();

        var act = () => controller.Materialize("ghost");

        act.Should().Throw<InvalidOperationException>().WithMessage("*ghost*");
    }

    [Fact]
    public void Domain_Stop_Receives_The_Instance_Id_Being_Closed()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "uds.session", "诊断会话", "main", ViewCapability.None,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), new object())));
        var host = new InMemoryWorkspaceDockHost();

        string? stopped = null;
        var controller = new WorkspaceViewController(
            registry, host,
            _ => ViewClosePolicy.RemoveWithStop(),
            id => stopped = id);

        controller.Activate("uds.session");
        controller.TryClose("uds.session", _ => true);

        stopped.Should().Be("uds.session",
            "领域停止必须知道自己停的是哪个视图——无参 Action 只能全局停，"
            + "而 UDS 与 Replay 的停止规则完全不同");
    }

    [Fact]
    public void Confirm_Receives_The_Instance_Id()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "uds.flash", "刷写", "main", ViewCapability.None,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), new object())));
        var host = new InMemoryWorkspaceDockHost();
        var controller = new WorkspaceViewController(
            registry, host, _ => ViewClosePolicy.RemoveWithStopAndConfirm(), _ => { });

        string? confirmedId = null;
        controller.Activate("uds.flash");
        var closed = controller.TryClose("uds.flash", (id, _) => { confirmedId = id; return true; });

        closed.Should().BeTrue();
        confirmedId.Should().Be("uds.flash",
            "确认条件依赖运行时状态（是否刷写中、是否有未保存编辑），不拿到实例 ID 就没法判断");
    }

    [Fact]
    public void Cancelling_The_Confirmation_Leaves_The_View_Visible_And_Nothing_Stopped()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "uds.session", "诊断会话", "main", ViewCapability.None,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), new object())));
        var host = new InMemoryWorkspaceDockHost();
        var stopped = 0;
        var controller = new WorkspaceViewController(
            registry, host, _ => ViewClosePolicy.RemoveWithStopAndConfirm(), _ => stopped++);

        controller.Activate("uds.session");
        var closed = controller.TryClose("uds.session", (_, _) => false);

        closed.Should().BeFalse("用户点「否」时关闭必须取消");
        controller.StateOf("uds.session").Should().Be(ViewInstanceState.Visible,
            "取消必须零副作用——视图还在");
        stopped.Should().Be(0,
            "确认在停止之前：点「否」时五项一项都不能停");
    }

    [Fact]
    public void Closing_Twice_Does_Not_Repeat_The_Domain_Stop()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "uds.session", "诊断会话", "main", ViewCapability.None,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), new object())));
        var host = new InMemoryWorkspaceDockHost();
        var stopped = 0;
        var controller = new WorkspaceViewController(
            registry, host, _ => ViewClosePolicy.RemoveWithStop(), _ => stopped++);

        controller.Activate("uds.session");
        controller.TryClose("uds.session", (_, _) => true);
        controller.TryClose("uds.session", (_, _) => true);

        stopped.Should().Be(1, "关一个已经关掉的视图不得重复领域停止（幂等）");
    }

    // ---------- Task 6：未知视图占位与 workspace-only 控制器路径 ----------

    private static WorkspaceViewController WorkspaceOnlyController(
        InMemoryWorkspaceDockHost host, DefaultPlacement placement,
        Func<ViewInstance> factory, out Func<int> factoryCalls)
    {
        var calls = 0;
        var registry = new WorkspaceViewRegistry();
        var controller = new WorkspaceViewController(
            registry, host, _ => ViewClosePolicy.Remove(), _ => { });
        controller.RegisterWorkspaceOnlyInstance(
            "vendor.future", "vendor.future", placement,
            () => { calls++; return factory(); });
        factoryCalls = () => calls;
        return controller;
    }

    [Fact]
    public void PersistedHidden_Recall_WithoutDuplicateAnchor()
    {
        var host = new InMemoryWorkspaceDockHost();
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "dbc", "DBC", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.ReadOnly, ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), new object())));
        var controller = new WorkspaceViewController(
            registry, host, _ => ViewClosePolicy.Remove(), _ => { });

        // 冷恢复 hidden：只登记，不物化。
        controller.StateOf("dbc").Should().Be(ViewInstanceState.NotCreated);

        controller.SetVisible("dbc", visible: true);

        controller.StateOf("dbc").Should().Be(ViewInstanceState.Visible);
        host.IsAttached("dbc").Should().BeTrue();
        // 再次激活不得重复 Attach（InMemory 宿主对重复 id 会抛）。
        controller.Activate("dbc");
        host.IsAttached("dbc").Should().BeTrue();
    }

    [Fact]
    public void WorkspaceOnly_Visible_Placeholder_Materializes()
    {
        var host = new InMemoryWorkspaceDockHost();
        var controller = WorkspaceOnlyController(
            host, DefaultPlacement.Docked,
            () => new ViewInstance(new object(), new object()), out _);

        controller.StateOf("vendor.future").Should().Be(ViewInstanceState.NotCreated);
        controller.Materialize("vendor.future");

        controller.StateOf("vendor.future").Should().Be(ViewInstanceState.Visible);
        host.IsAttached("vendor.future").Should().BeTrue();
        controller.ResolveTypeId("vendor.future").Should().Be("vendor.future");
        controller.ResolveDataSource("vendor.future").Should().Be(ViewDataSource.Unknown);
        controller.IsRightPanelView("vendor.future").Should().BeFalse();
    }

    [Fact]
    public void WorkspaceOnly_Hidden_First_Recall_Creates_Placeholder()
    {
        var host = new InMemoryWorkspaceDockHost();
        var controller = WorkspaceOnlyController(
            host, DefaultPlacement.Hidden,
            () => new ViewInstance(new object(), new object()), out var calls);

        controller.StateOf("vendor.future").Should().Be(ViewInstanceState.NotCreated);
        calls().Should().Be(0, "hidden 冷恢复只登记，不得提前物化");

        controller.SetVisible("vendor.future", visible: true);

        calls().Should().Be(1);
        host.IsAttached("vendor.future").Should().BeTrue();
    }

    [Fact]
    public void WorkspaceOnly_Close_Skips_DomainPolicy_And_Removes_Entry()
    {
        var host = new InMemoryWorkspaceDockHost();
        var controller = WorkspaceOnlyController(
            host, DefaultPlacement.Docked,
            () => new ViewInstance(new object(), new object()), out _);
        controller.Materialize("vendor.future");
        var domainStops = 0;
        var controllerWithStop = new WorkspaceViewController(
            new WorkspaceViewRegistry(), host, _ => ViewClosePolicy.Remove(), _ => domainStops++)
            .Also(c => c.RegisterWorkspaceOnlyInstance(
                "vendor.future", "vendor.future", DefaultPlacement.Docked,
                () => new ViewInstance(new object(), new object())));

        var closed = controllerWithStop.TryClose(
            "vendor.future",
            _ => throw new InvalidOperationException("未知视图不得弹确认"),
            ViewClosePolicy.Remove());

        closed.Should().BeTrue();
        domainStops.Should().Be(0, "未知视图关闭不得执行 DomainStop");
        host.IsAttached("vendor.future").Should().BeFalse();
        controllerWithStop.IsWorkspaceOnly("vendor.future").Should().BeFalse(
            "关闭后注册项必须移除，再次打开才走新占位");
    }

    [Fact]
    public void WorkspaceUnknownViewModel_Exposes_TypeId()
    {
        var vm = new PeakCan.Host.App.ViewModels.WorkspaceUnknownViewModel("vendor.future#2", "vendor.future");
        vm.TypeId.Should().Be("vendor.future");
        vm.InstanceId.Should().Be("vendor.future#2");
    }
}

/// <summary>测试内链式辅助：执行副作用并返回原对象（扩展方法必须在顶层静态类）。</summary>
internal static class TestObjectExtensions
{
    public static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
