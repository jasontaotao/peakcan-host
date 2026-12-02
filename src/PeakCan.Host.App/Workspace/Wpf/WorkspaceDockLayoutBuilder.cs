using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Registry;

namespace PeakCan.Host.App.Workspace.Wpf;

/// <summary>
/// 把目录的默认放置声明翻译成初始停靠树（§4.1/§5.2）。
/// <para>
/// 本类只建<b>骨架</b>：树里只有 id，没有 View/VM。内容由
/// <c>WorkspaceViewController</c> 在首次激活时挂载。
/// </para>
/// </summary>
public static class WorkspaceDockLayoutBuilder
{
    public const string MainCategory = "main";
    public const string RightCategory = "right";

    public static DockModel Build(WorkspaceViewRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        var model = new DockModel();

        // 第一遍只放停靠视图：同类别叠成 Tab 组，跨类别停到根的右边缘。
        // 浮动视图留到第二遍——DockModel.Float 要求视图已经在停靠树里。
        var floating = new List<ViewDescriptor>();
        foreach (var descriptor in registry.MenuItems())
        {
            // Hidden = 默认收起：不进骨架、也不进浮动列表（它不是 Floating）。
            // 仍注册在目录里，用户经菜单打开时由控制器正常物化。
            if (descriptor.DefaultPlacement == DefaultPlacement.Hidden) continue;

            if (descriptor.DefaultPlacement == DefaultPlacement.Floating)
            {
                floating.Add(descriptor);
                continue;
            }

            PlaceDocked(model, registry, descriptor);
        }

        foreach (var descriptor in floating)
        {
            PlaceDocked(model, registry, descriptor);
            model.Float(descriptor.ViewTypeId,
                new FloatingState(descriptor.ViewTypeId, Left: 200, Top: 150, Width: 900, Height: 600));
        }

        return model;
    }

    public static IReadOnlyList<string> FlattenIds(DockNode? node) => node switch
    {
        null => Array.Empty<string>(),
        DockLeaf leaf => new[] { leaf.ViewInstanceId },
        DockTabs tabs => tabs.ViewInstanceIds,
        DockSplit split => FlattenIds(split.First).Concat(FlattenIds(split.Second)).ToList(),
        _ => Array.Empty<string>(),
    };

    private static void PlaceDocked(
        DockModel model, WorkspaceViewRegistry registry, ViewDescriptor descriptor)
    {
        // 单实例视图的实例 ID 约定等于类型 ID（§5.1）。
        var instanceId = descriptor.ViewTypeId;

        if (model.Root is null)
        {
            model.AddView(instanceId, target: null, DockSide.Center);
            return;
        }

        var sameCategory = FlattenIds(model.Root)
            .FirstOrDefault(id => IsInCategory(registry, id, descriptor.Category));

        if (sameCategory is not null)
        {
            model.MoveToTab(instanceId, sameCategory);
        }
        else
        {
            model.AddView(instanceId, target: FlattenIds(model.Root)[0], DockSide.Right);
        }
    }

    private static bool IsInCategory(WorkspaceViewRegistry registry, string viewInstanceId, string category)
        => registry.TryGet(viewInstanceId, out var descriptor)
           && descriptor is not null
           && descriptor.Category == category;
}
