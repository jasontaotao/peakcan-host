using System.Text.Json.Nodes;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;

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
    private readonly HashSet<string> _placed = new(StringComparer.Ordinal);
    private WorkspaceDockTree _layout = EmptyLayout;
    private string? _activeViewInstanceId;

    /// <summary>当前活动视图的实例 ID；无活动内容时为 null。</summary>
    public string? ActiveViewInstanceId => _activeViewInstanceId;

    /// <summary>活动视图变化。参数是新的实例 ID；无活动内容时为 null。</summary>
    public event Action<string?>? ActiveViewChanged;

    /// <inheritdoc />
    public event Action<string>? CloseRequested;

    /// <summary>测试钩子：模拟用户点浮动窗标题栏 X。</summary>
    public void RequestClose(string viewInstanceId) => CloseRequested?.Invoke(viewInstanceId);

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

        // 只有活动视图真的变了才广播；重复激活同一视图不算变化。
        if (!string.Equals(_activeViewInstanceId, viewInstanceId, StringComparison.Ordinal))
        {
            _activeViewInstanceId = viewInstanceId;
            ActiveViewChanged?.Invoke(viewInstanceId);
        }
    }

    public bool IsAttached(string viewInstanceId) => _attached.ContainsKey(viewInstanceId);

    /// <summary>内存宿主没有独立骨架；已 Attach 或已由 <see cref="ApplyLayout"/> 放置即视为已放置。</summary>
    public bool IsViewPlaced(string viewInstanceId)
        => _attached.ContainsKey(viewInstanceId) || _placed.Contains(viewInstanceId);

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

    /// <summary>
    /// 测试探针：当前是否登记在浮动集合里。与 <see cref="IsVisible"/> 同款——
    /// 可见性/浮动是控制器状态，不塞进 <see cref="IWorkspaceDockHost"/> 接口。
    /// </summary>
    public bool IsFloating(string viewInstanceId)
    {
        if (!_attached.ContainsKey(viewInstanceId))
            throw new InvalidOperationException($"view instance '{viewInstanceId}' is not attached");

        return _detached.Contains(viewInstanceId);
    }

    public WorkspaceDockCloseResult Close(string viewInstanceId)
    {
        // 内存宿主没有可残留的布局锚点：未知 id 视为已经关闭。
        if (!_attached.ContainsKey(viewInstanceId))
            return WorkspaceDockCloseResult.Closed;

        _attached.Remove(viewInstanceId);
        _detached.Remove(viewInstanceId);
        _hidden.Remove(viewInstanceId);
        // 关掉活动视图后就没有活动内容了，必须复位——否则 ActiveViewInstanceId
        // 会一直返回已关闭实例的 id，违反接口契约「无活动内容时为 null」。
        if (string.Equals(_activeViewInstanceId, viewInstanceId, StringComparison.Ordinal))
        {
            _activeViewInstanceId = null;
            ActiveViewChanged?.Invoke(null);
        }

        return WorkspaceDockCloseResult.Closed;
    }

    // ---------- Task 4：布局捕获 / 恢复（内存语义） ----------

    /// <summary>内存宿主只保存最近一次应用的布局投影；不模拟真实窗口。</summary>
    public WorkspaceDockTree CaptureLayout() => _layout;

    /// <summary>
    /// 记录布局并把其中所有实例标记为“已放置”（含浮动窗口组）。
    /// 内存宿主没有几何/窗口限制，因此不会产生失败窗口。
    /// </summary>
    public WorkspaceLayoutApplyResult ApplyLayout(WorkspaceDockTree layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        _layout = layout;
        _placed.Clear();
        foreach (var id in FlattenIds(layout)) _placed.Add(id);
        return new WorkspaceLayoutApplyResult([]);
    }

    public static WorkspaceDockTree EmptyLayout => new(null, null, [], null);

    /// <summary>按树顺序展开布局里的全部实例 id（停靠树 + 每个浮动窗口组）。</summary>
    public static IReadOnlyList<string> FlattenIds(WorkspaceDockTree layout)
    {
        var ids = new List<string>();

        void Walk(JsonObject? node)
        {
            if (node is null) return;

            switch (DockNodeJson.Parse(node))
            {
                case DockLeaf leaf:
                    ids.Add(leaf.ViewInstanceId);
                    break;
                case DockTabs tabs:
                    ids.AddRange(tabs.ViewInstanceIds);
                    break;
                case DockSplit split:
                    Walk(DockNodeJson.Write(split.First));
                    Walk(DockNodeJson.Write(split.Second));
                    break;
            }
        }

        Walk(layout.Root);
        foreach (var window in layout.FloatingWindows) Walk(window.Layout);
        return ids;
    }

    private (object View, object Vm) Lookup(string id) =>
        _attached.TryGetValue(id, out var pair)
            ? pair
            : throw new InvalidOperationException($"view instance '{id}' is not attached");
}
