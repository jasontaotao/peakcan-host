namespace PeakCan.Host.App.Workspace.Registry;

/// <summary>「视图」菜单的一个用户可见分组。</summary>
public sealed record ViewMenuGroup(string Title, IReadOnlyList<ViewDescriptor> Views);
