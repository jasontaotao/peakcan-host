namespace PeakCan.Host.App.Workspace.Registry;

/// <summary>视图目录（§4.1）。注册一次、只读查询；不得在查询时创建视图。</summary>
public sealed class WorkspaceViewRegistry
{
    private readonly Dictionary<string, ViewDescriptor> _byId = new(StringComparer.Ordinal);

    public IReadOnlyList<ViewDescriptor> All => _byId.Values.ToList();

    public void Register(ViewDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.ViewTypeId);

        if (!_byId.TryAdd(descriptor.ViewTypeId, descriptor))
        {
            throw new InvalidOperationException(
                $"view type '{descriptor.ViewTypeId}' is already registered; " +
                "目录是唯一入口来源，重复注册会让菜单出现两个同 ID 项");
        }
    }

    public bool TryGet(string viewTypeId, out ViewDescriptor? descriptor)
        => _byId.TryGetValue(viewTypeId, out descriptor);

    public IReadOnlyList<ViewDescriptor> ByCategory(string category)
        => _byId.Values.Where(d => d.Category == category).OrderBy(d => d.MenuOrder).ToList();

    /// <summary>「窗口」菜单项：按 <see cref="ViewDescriptor.MenuOrder"/> 排序。</summary>
    public IReadOnlyList<ViewDescriptor> MenuItems()
        => _byId.Values.OrderBy(d => d.MenuOrder).ThenBy(d => d.ViewTypeId, StringComparer.Ordinal).ToList();
}
