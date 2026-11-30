namespace PeakCan.Host.App.Workspace.Wpf;

/// <summary>
/// 测试与无 UI 场景用的内存实现，同时是 <see cref="IWorkspaceDockHost"/> 契约的可执行说明。
/// <para>
/// <b>注意</b>：这里的 <see cref="Detach"/> / <see cref="Reattach"/> 只做字典标记，
/// 不能证明真实停靠库复用视图实例。真实停靠验证必须由 WPF 宿主与探针承担。
/// </para>
/// </summary>
public sealed class InMemoryWorkspaceDockHost : IWorkspaceDockHost
{
    private readonly Dictionary<string, (object View, object Vm)> _attached = new(StringComparer.Ordinal);
    private readonly HashSet<string> _detached = new(StringComparer.Ordinal);
    private readonly HashSet<string> _hidden = new(StringComparer.Ordinal);

    public void Attach(string viewInstanceId, object view, object viewModel)
    {
        if (!_attached.TryAdd(viewInstanceId, (view, viewModel)))
            throw new InvalidOperationException($"view instance '{viewInstanceId}' is already attached");
    }

    public void Detach(string viewInstanceId)
    {
        if (!_attached.ContainsKey(viewInstanceId))
            throw new InvalidOperationException($"view instance '{viewInstanceId}' is not attached");
        _detached.Add(viewInstanceId);
    }

    public void Reattach(string viewInstanceId)
    {
        if (!_attached.ContainsKey(viewInstanceId))
            throw new InvalidOperationException($"view instance '{viewInstanceId}' is not attached");
        _detached.Remove(viewInstanceId);
    }

    public object GetView(string viewInstanceId) => Lookup(viewInstanceId).View;

    public object GetViewModel(string viewInstanceId) => Lookup(viewInstanceId).Vm;

    public void Activate(string viewInstanceId)
    {
        // 未挂载必须显式失败，禁止“激活即创建”（接口 §5.2）。
        if (!_attached.ContainsKey(viewInstanceId))
            throw new InvalidOperationException($"view instance '{viewInstanceId}' is not attached");

        // 激活隐含展开：折叠状态下一旦被显式激活就应可见。
        _hidden.Remove(viewInstanceId);
    }

    public bool IsAttached(string viewInstanceId) => _attached.ContainsKey(viewInstanceId);

    public void SetVisible(string viewInstanceId, bool visible)
    {
        if (!_attached.ContainsKey(viewInstanceId))
            throw new InvalidOperationException($"view instance '{viewInstanceId}' is not attached");

        // 只切换折叠标记，不动 View/ViewModel 实例（接口 §5.4）。
        if (visible) _hidden.Remove(viewInstanceId);
        else _hidden.Add(viewInstanceId);
    }

    /// <summary>
    /// 测试探针：当前是否可见（未折叠）。仅供测试断言使用，刻意不放进
    /// <see cref="IWorkspaceDockHost"/>——可见性是控制器状态机（§5.1）的职责，
    /// 接口不得承担它。
    /// </summary>
    public bool IsVisible(string viewInstanceId)
    {
        if (!_attached.ContainsKey(viewInstanceId))
            throw new InvalidOperationException($"view instance '{viewInstanceId}' is not attached");

        return !_hidden.Contains(viewInstanceId);
    }

    public void Close(string viewInstanceId)
    {
        _attached.Remove(viewInstanceId);
        _detached.Remove(viewInstanceId);
        _hidden.Remove(viewInstanceId);
    }

    private (object View, object Vm) Lookup(string id) =>
        _attached.TryGetValue(id, out var pair)
            ? pair
            : throw new InvalidOperationException($"view instance '{id}' is not attached");
}
