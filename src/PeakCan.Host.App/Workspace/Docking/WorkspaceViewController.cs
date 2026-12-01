using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;

namespace PeakCan.Host.App.Workspace.Docking;

/// <summary>
/// 视图实例控制器（§5.1/§5.2/§5.4）：唯一知道每个实例当前状态的地方。
/// <para>
/// 职责：状态机维护、<b>解析 → Materialize → 激活</b>的顺序保证、关闭动作编排。
/// 宿主只负责承载，不承担状态判断。
/// </para>
/// </summary>
public sealed class WorkspaceViewController
{
    private readonly WorkspaceViewRegistry _registry;
    private readonly IWorkspaceDockHost _host;
    private readonly Func<string, ViewClosePolicy> _closePolicyResolver;
    private readonly Action _domainStop;
    private readonly Dictionary<string, ViewInstanceState> _states = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _failures = new(StringComparer.Ordinal);

    public WorkspaceViewController(
        WorkspaceViewRegistry registry,
        IWorkspaceDockHost host,
        Func<string, ViewClosePolicy> closePolicyResolver,
        Action domainStop)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _closePolicyResolver = closePolicyResolver ?? throw new ArgumentNullException(nameof(closePolicyResolver));
        _domainStop = domainStop ?? throw new ArgumentNullException(nameof(domainStop));
    }

    /// <summary>
    /// 实例已从工作区移除（转入 <see cref="ViewInstanceState.Removed"/>）。
    /// <para>
    /// Hide 不触发——隐藏的实例还能唤回，它的订阅必须保留。
    /// 发布者/定位器据此 <c>Dispose</c>（子 spec §6.4 生命周期契约）。
    /// </para>
    /// </summary>
    public event Action<string>? ViewInstanceRemoved;

    public ViewInstanceState StateOf(string viewInstanceId)
        => _states.TryGetValue(viewInstanceId, out var s) ? s : ViewInstanceState.NotCreated;

    /// <summary>
    /// 确保实例已挂载。NotCreated/Removed → 创建并 Attach；Hidden → 显示；
    /// Visible → 无操作；Failed → 重试创建。
    /// </summary>
    public void Materialize(string viewInstanceId)
    {
        var state = StateOf(viewInstanceId);
        switch (state)
        {
            case ViewInstanceState.Visible:
                return;
            case ViewInstanceState.Hidden:
                _host.SetVisible(viewInstanceId, visible: true);
                _states[viewInstanceId] = ViewInstanceState.Visible;
                return;
        }

        var descriptor = ResolveDescriptor(viewInstanceId);
        try
        {
            var instance = descriptor.Factory();
            _host.Attach(viewInstanceId, instance.View, instance.ViewModel);
            _states[viewInstanceId] = ViewInstanceState.Visible;
            _failures.Remove(viewInstanceId);
        }
        catch (Exception ex)
        {
            // 失败要记录原因供 UI 显示，但不能吞掉——重新抛出，由调用方决定是否展示。
            _states[viewInstanceId] = ViewInstanceState.Failed;
            _failures[viewInstanceId] = ex.Message;
            throw;
        }
    }

    /// <summary>§5.2：先 Materialize 再激活。三步顺序不可颠倒。</summary>
    public void Activate(string viewInstanceId)
    {
        Materialize(viewInstanceId);
        _host.Activate(viewInstanceId);
    }

    public void SetVisible(string viewInstanceId, bool visible)
    {
        if (visible)
        {
            Materialize(viewInstanceId);
            _host.Activate(viewInstanceId);
            return;
        }

        if (StateOf(viewInstanceId) is not ViewInstanceState.Visible) return;
        _host.SetVisible(viewInstanceId, visible: false);
        _states[viewInstanceId] = ViewInstanceState.Hidden;
    }

    /// <summary>
    /// 关闭视图。返回是否真的执行了关闭——确认被取消时返回 false 且无副作用。
    /// </summary>
    public bool TryClose(string viewInstanceId, Func<ViewClosePolicy, bool> confirm)
    {
        ArgumentNullException.ThrowIfNull(confirm);

        // 已移除的实例无物可关：不再解析策略、不弹确认、不重复领域停止。
        // 幂等返回 true——"关闭一个已经关掉的视图"即目标已达成。
        if (StateOf(viewInstanceId) is ViewInstanceState.Removed)
        {
            return true;
        }

        var policy = _closePolicyResolver(viewInstanceId);

        // §5.4：Confirm 是前置修饰。取消 → 什么都没发生。
        if (policy.Modifiers.HasFlag(CloseModifier.Confirm) && !confirm(policy))
        {
            return false;
        }

        if (policy.Destination == CloseDestination.Hide)
        {
            // 对从未出现过的实例，SetVisible 会提前返回；"关闭一个没出现过的视图"即无事可做，仍算成功。
            SetVisible(viewInstanceId, visible: false);
            return true;
        }

        if (policy.Modifiers.HasFlag(CloseModifier.DomainStop))
        {
            _domainStop();
        }

        try
        {
            _host.Close(viewInstanceId);
        }
        catch
        {
            // 宿主可能先脱离锚点再抛异常（如浮动内容停不回主布局）：以宿主实际状态对账。
            // 已脱离 → 同步为 Removed；仍挂着 → 保持原状态。异常不吞，照常上抛。
            if (!_host.IsAttached(viewInstanceId))
            {
                _states[viewInstanceId] = ViewInstanceState.Removed;
                _failures.Remove(viewInstanceId);
                ViewInstanceRemoved?.Invoke(viewInstanceId);
            }

            throw;
        }

        _states[viewInstanceId] = ViewInstanceState.Removed;
        _failures.Remove(viewInstanceId);
        ViewInstanceRemoved?.Invoke(viewInstanceId);
        return true;
    }

    /// <summary>取失败原因，供错误占位显示。未失败返回 null。</summary>
    public string? FailureReasonOf(string viewInstanceId)
        => _failures.TryGetValue(viewInstanceId, out var reason) ? reason : null;

    private ViewDescriptor ResolveDescriptor(string viewInstanceId)
    {
        // 单实例视图的实例 ID 约定等于类型 ID；多实例（本批尚未启用）由分配器生成。
        if (_registry.TryGet(viewInstanceId, out var descriptor) && descriptor is not null)
        {
            return descriptor;
        }

        throw new InvalidOperationException(
            $"view instance '{viewInstanceId}' has no matching view type in the registry; " +
            "目录是唯一入口来源，未登记的视图不得创建（§4.1）");
    }
}
