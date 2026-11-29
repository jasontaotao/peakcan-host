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

    public void Close(string viewInstanceId)
    {
        _attached.Remove(viewInstanceId);
        _detached.Remove(viewInstanceId);
    }

    private (object View, object Vm) Lookup(string id) =>
        _attached.TryGetValue(id, out var pair)
            ? pair
            : throw new InvalidOperationException($"view instance '{id}' is not attached");
}
