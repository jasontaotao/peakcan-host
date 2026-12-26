using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Registry;

namespace PeakCan.Host.App.Workspace.Modules;

/// <summary>
/// 模块运行时：把静态元数据与运行时绑定对账成可用的视图目录、命令表与关闭策略。
/// 构建阶段只保存闭包，不创建任何视图或 ViewModel。
/// </summary>
public sealed class ShellModuleRuntime
{
    private ShellModuleRuntime(
        WorkspaceViewRegistry views,
        IReadOnlyList<ShellCommandDescriptor> commands,
        IReadOnlyDictionary<string, Func<ViewCloseContext, ViewClosePolicy>> closePolicies,
        IReadOnlyList<IViewActivationHandler> activationHandlers,
        IReadOnlyDictionary<string, IWorkspaceViewStateCodec> stateCodecs)
    {
        Views = views;
        Commands = commands;
        ClosePolicies = closePolicies;
        ActivationHandlers = activationHandlers;
        StateCodecs = stateCodecs;
    }

    public WorkspaceViewRegistry Views { get; }

    public IReadOnlyList<ShellCommandDescriptor> Commands { get; }

    public IReadOnlyDictionary<string, Func<ViewCloseContext, ViewClosePolicy>> ClosePolicies { get; }

    public IReadOnlyList<IViewActivationHandler> ActivationHandlers { get; }

    public IReadOnlyDictionary<string, IWorkspaceViewStateCodec> StateCodecs { get; }

    public static ShellModuleRuntime Build(
        ShellModuleMetadataCatalog metadata,
        IReadOnlyList<FeatureModuleBinding> bindings,
        FeatureModuleBindingContext context)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(context);

        var factories = new Dictionary<string, Func<string, ViewInstance>>(StringComparer.Ordinal);
        var commands = new List<ShellCommandDescriptor>();
        var commandIds = new HashSet<string>(StringComparer.Ordinal);
        var gestures = new HashSet<string>(StringComparer.Ordinal);
        var stateCodecs = new Dictionary<string, IWorkspaceViewStateCodec>(StringComparer.Ordinal);
        var closePolicies = new Dictionary<string, Func<ViewCloseContext, ViewClosePolicy>>(StringComparer.Ordinal);
        var handlers = new List<IViewActivationHandler>();

        foreach (var binding in bindings)
        {
            ArgumentNullException.ThrowIfNull(binding);
            foreach (var (viewTypeId, factory) in binding.ViewFactories)
            {
                if (!factories.TryAdd(viewTypeId, factory))
                    throw new InvalidOperationException($"duplicate view factory for '{viewTypeId}'");
            }

            foreach (var command in binding.Commands)
            {
                if (!commandIds.Add(command.CommandId))
                    throw new InvalidOperationException($"duplicate shell command id: {command.CommandId}");

                if (!string.IsNullOrWhiteSpace(command.Gesture))
                {
                    var normalized = NormalizeGesture(command.Gesture);
                    if (normalized.Length > 0 && !gestures.Add(normalized))
                        throw new InvalidOperationException($"duplicate shell gesture: {command.Gesture}");
                }

                commands.Add(command);
            }

            foreach (var codec in binding.StateCodecs)
            {
                if (!stateCodecs.TryAdd(codec.ViewTypeId, codec.Codec))
                    throw new InvalidOperationException($"duplicate view state codec for '{codec.ViewTypeId}'");
            }

            foreach (var policy in binding.ClosePolicies)
            {
                if (!closePolicies.TryAdd(policy.ViewTypeId, policy.Resolve))
                    throw new InvalidOperationException($"duplicate close policy for '{policy.ViewTypeId}'");
            }

            if (binding.ActivationHandler is { } handler)
                handlers.Add(handler);
        }

        var knownViewIds = new HashSet<string>(metadata.Views.Keys, StringComparer.Ordinal);
        var registry = new WorkspaceViewRegistry();
        foreach (var view in metadata.Views.Values)
        {
            if (!factories.TryGetValue(view.ViewTypeId, out var factory))
                throw new InvalidOperationException($"missing view factory for '{view.ViewTypeId}'");

            registry.Register(new ViewDescriptor(
                view.ViewTypeId,
                view.Title,
                view.Category,
                view.Capabilities,
                view.InstancePolicy,
                view.DefaultPlacement,
                factory,
                view.MenuOrder,
                view.MenuGroup,
                view.ShortcutText));
        }

        foreach (var viewTypeId in factories.Keys)
        {
            if (!knownViewIds.Contains(viewTypeId))
                throw new InvalidOperationException($"view factory for unknown view type '{viewTypeId}'");
        }

        foreach (var viewTypeId in stateCodecs.Keys)
        {
            if (!knownViewIds.Contains(viewTypeId))
                throw new InvalidOperationException($"state codec for unknown view type '{viewTypeId}'");
        }

        foreach (var viewTypeId in closePolicies.Keys)
        {
            if (!knownViewIds.Contains(viewTypeId))
                throw new InvalidOperationException($"close policy for unknown view type '{viewTypeId}'");
        }

        if (stateCodecs.Count > 0
            && context.Services.GetService(typeof(WorkspaceViewStateCodecRegistry))
                is WorkspaceViewStateCodecRegistry codecRegistry)
        {
            foreach (var (viewTypeId, codec) in stateCodecs)
                codecRegistry.Register(viewTypeId, codec);
        }

        return new ShellModuleRuntime(registry, commands, closePolicies, handlers, stateCodecs);
    }

    public static ShellModuleRuntime Build(
        ShellModuleMetadataCatalog metadata,
        IEnumerable<IFeatureModule> modules,
        FeatureModuleBindingContext context)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(modules);
        ArgumentNullException.ThrowIfNull(context);

        var bindings = modules.Select(module => module.Bind(context)).ToList();
        return Build(metadata, bindings, context);
    }

    private static string NormalizeGesture(string gesture)
        => string.Concat(gesture.Where(c => !char.IsWhiteSpace(c))).ToLowerInvariant();
}
