using PeakCan.Host.App.Workspace.Layout;

namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>
/// 保存侧/打开侧共享的复合键双向映射。键固定为 domain + viewInstance + id，
/// 不允许裸双向字典——TraceViewer 之外的域将来加入时不会串键。
/// </summary>
public sealed record WorkspaceSourceIdentityMap(
    IReadOnlyDictionary<string, string> RuntimeToPersisted,
    IReadOnlyDictionary<string, string> PersistedToRuntime)
{
    public static WorkspaceSourceIdentityMap Empty { get; } = new(
        new Dictionary<string, string>(StringComparer.Ordinal),
        new Dictionary<string, string>(StringComparer.Ordinal));

    public static WorkspaceSourceIdentityMap FromAssignment(WorkspaceBindingAssignment assignment)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        var runtimeToPersisted = new Dictionary<string, string>(StringComparer.Ordinal);
        var persistedToRuntime = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var binding in assignment.Bindings)
        {
            if (!assignment.RuntimeSourceIds.TryGetValue(binding.Key, out var runtime))
                continue;
            var runtimeKey = WorkspaceSourceIdentityResolver.CompositeKey(
                binding.Domain, binding.ViewInstance, runtime);
            var persistedKey = WorkspaceSourceIdentityResolver.CompositeKey(
                binding.Domain, binding.ViewInstance, binding.PersistedSourceId);
            if (!runtimeToPersisted.TryAdd(runtimeKey, binding.PersistedSourceId))
                throw new InvalidOperationException(
                    $"workspace source identity is not one-to-one: runtime '{runtime}'");
            if (!persistedToRuntime.TryAdd(persistedKey, runtime))
                throw new InvalidOperationException(
                    $"workspace source identity is not one-to-one: persisted '{binding.PersistedSourceId}'");
        }

        return new WorkspaceSourceIdentityMap(runtimeToPersisted, persistedToRuntime);
    }

    /// <summary>打开侧：binding.Key → runtime id 与 binding 列表合成映射；缺失项不进入映射。</summary>
    public static WorkspaceSourceIdentityMap FromBindingRuntimeMap(
        IReadOnlyList<WorkspaceSessionBinding> bindings,
        IReadOnlyDictionary<string, string> bindingRuntimeSourceIds)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(bindingRuntimeSourceIds);
        var runtimeToPersisted = new Dictionary<string, string>(StringComparer.Ordinal);
        var persistedToRuntime = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var binding in bindings)
        {
            if (!bindingRuntimeSourceIds.TryGetValue(binding.Key, out var runtime)) continue;
            var runtimeKey = WorkspaceSourceIdentityResolver.CompositeKey(
                binding.Domain, binding.ViewInstance, runtime);
            var persistedKey = WorkspaceSourceIdentityResolver.CompositeKey(
                binding.Domain, binding.ViewInstance, binding.PersistedSourceId);
            if (!runtimeToPersisted.TryAdd(runtimeKey, binding.PersistedSourceId)
                || !persistedToRuntime.TryAdd(persistedKey, runtime))
            {
                throw new InvalidOperationException(
                    $"workspace source identity is not one-to-one: " +
                    $"persisted '{binding.PersistedSourceId}' / runtime '{runtime}'");
            }
        }

        return new WorkspaceSourceIdentityMap(runtimeToPersisted, persistedToRuntime);
    }

    public WorkspaceSourceIdentityResolver ToResolver()
        => WorkspaceSourceIdentityResolver.FromMap(this);
}
