using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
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

        // 只有 Docked 进入默认骨架。Hidden 与 Floating 都表示「默认不占地方」：
        // Hidden 由菜单打开后停靠；Floating 由菜单首次物化后浮动（控制器负责
        // Detach）。§9.2 的「总线发送」预设不在本批实现；若把 Floating 在这里
        // 预开，每次启动都会弹一个空的批量发送窗。
        foreach (var descriptor in registry.MenuItems())
        {
            if (descriptor.DefaultPlacement is DefaultPlacement.Hidden or DefaultPlacement.Floating)
                continue;

            PlaceDocked(model, registry, descriptor);
        }

        return model;
    }

    /// <summary>把目录默认放置组合投影成宿主可直接重建的工作区停靠树。</summary>
    public static WorkspaceDockTree BuildWorkspaceTree(WorkspaceViewRegistry registry)
        => WorkspaceDockTreeFactory.FromDockModel(Build(registry));

    public static IReadOnlyList<string> PresetViewIds(WorkspaceLayoutPreset preset)
        => preset switch
        {
            WorkspaceLayoutPreset.RealtimeDebug =>
                new[] { "trace", "dbc", "send", "signal.data", "signal.graphics", "stats", "record" },
            WorkspaceLayoutPreset.OfflineReview =>
                new[] { "traceviewer", "replay", "uds.logAnalysis", "dbc", "signal.data", "signal.graphics", "stats" },
            WorkspaceLayoutPreset.TestRegression =>
                new[] { "hil", "trace", "uds.logAnalysis", "send", "stats", "record" },
            _ => Array.Empty<string>(),
        };

    public static DockModel Build(WorkspaceViewRegistry registry, WorkspaceLayoutPreset preset)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var model = new DockModel();
        foreach (var viewTypeId in PresetViewIds(preset))
        {
            if (!registry.TryGet(viewTypeId, out var descriptor) || descriptor is null) continue;
            PlaceDocked(model, registry, descriptor);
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
