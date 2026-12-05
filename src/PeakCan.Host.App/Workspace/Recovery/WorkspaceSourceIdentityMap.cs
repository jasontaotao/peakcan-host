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

    /// <summary>
    /// UseAsNew 后把 persisted 侧重写为迁移后的新 id（old → new）。runtime 侧不变；
    /// 复合键中的 persisted 段替换后重建双向字典。旧 id 不保留（resolver 是唯一
    /// 身份权威）；空 remap 原样返回。重写后若出现一对多仍按构造点口径抛错。
    /// </summary>
    public WorkspaceSourceIdentityMap RemapPersisted(
        IReadOnlyDictionary<string, string> persistedSourceIdRemap)
    {
        ArgumentNullException.ThrowIfNull(persistedSourceIdRemap);
        if (persistedSourceIdRemap.Count == 0) return this;

        var runtimeToPersisted = new Dictionary<string, string>(StringComparer.Ordinal);
        var persistedToRuntime = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (composite, runtime) in PersistedToRuntime)
        {
            var parts = composite.Split('\u001f');
            if (parts.Length != 3
                || !Enum.TryParse<WorkspaceSourceDomain>(parts[0], out var domain))
            {
                throw new InvalidOperationException(
                    $"invalid workspace source identity key: '{composite}'");
            }

            var view = parts[1];
            var persisted = parts[2];
            var remapped = persistedSourceIdRemap.GetValueOrDefault(persisted) ?? persisted;
            var runtimeKey = WorkspaceSourceIdentityResolver.CompositeKey(
                domain, view, runtime);
            var remappedPersistedKey = WorkspaceSourceIdentityResolver.CompositeKey(
                domain, view, remapped);
            if (!runtimeToPersisted.TryAdd(runtimeKey, remapped)
                || !persistedToRuntime.TryAdd(remappedPersistedKey, runtime))
            {
                throw new InvalidOperationException(
                    $"workspace source identity is not one-to-one after remap: " +
                    $"persisted '{remapped}' / runtime '{runtime}'");
            }
        }

        return new WorkspaceSourceIdentityMap(runtimeToPersisted, persistedToRuntime);
    }
}
