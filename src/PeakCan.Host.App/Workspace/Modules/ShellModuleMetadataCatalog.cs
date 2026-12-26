using PeakCan.Host.App.Services.Measurement;

namespace PeakCan.Host.App.Workspace.Modules;

/// <summary>
/// 模块元数据目录：收集、校验并分发各模块的静态声明。
/// 构建阶段不解析 Shell，也不创建任何视图。
/// </summary>
public sealed class ShellModuleMetadataCatalog
{
    private ShellModuleMetadataCatalog(
        IReadOnlyList<FeatureModuleMetadata> modules,
        IReadOnlyDictionary<string, ViewMetadata> views,
        IReadOnlyDictionary<string, MeasurementTaskDescriptor> tasks)
    {
        Modules = modules;
        Views = views;
        MeasurementTasks = tasks.Values.ToList();
    }

    public IReadOnlyList<FeatureModuleMetadata> Modules { get; }

    public IReadOnlyDictionary<string, ViewMetadata> Views { get; }

    public IReadOnlyList<MeasurementTaskDescriptor> MeasurementTasks { get; }

    public static ShellModuleMetadataCatalog Build(
        IEnumerable<IFeatureModule> modules, IServiceProvider services)
    {
        var list = new List<FeatureModuleMetadata>();
        var moduleIds = new HashSet<string>(StringComparer.Ordinal);
        var views = new Dictionary<string, ViewMetadata>(StringComparer.Ordinal);
        var tasks = new Dictionary<string, MeasurementTaskDescriptor>(StringComparer.Ordinal);

        foreach (var module in modules)
        {
            var meta = module.DescribeMetadata(services);
            if (!moduleIds.Add(meta.ModuleId))
                throw new InvalidOperationException($"duplicate module id: {meta.ModuleId}");
            list.Add(meta);

            foreach (var view in meta.Views)
            {
                if (!views.TryAdd(view.ViewTypeId, view))
                    throw new InvalidOperationException($"duplicate view type id: {view.ViewTypeId}");
            }

            foreach (var task in meta.MeasurementTasks)
            {
                if (!string.Equals(task.ModuleId, meta.ModuleId, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"task {task.TaskId} declared by wrong module {task.ModuleId}");
                }

                if (!tasks.TryAdd(task.TaskId, task))
                    throw new InvalidOperationException($"duplicate measurement task id: {task.TaskId}");
            }
        }

        return new ShellModuleMetadataCatalog(list, views, tasks);
    }
}
