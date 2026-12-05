using PeakCan.Host.App.Workspace.Layout;

namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>打开/保存共用的双向源身份查询（spec §2.2）。</summary>
public interface IWorkspaceSourceIdentityResolver
{
    /// <summary>打开/重放：稳定身份 → 当前 live 运行时源；未恢复返回 null。</summary>
    string? ToRuntimeSourceId(
        WorkspaceSourceDomain domain, string viewInstance, string persistedSourceId);

    /// <summary>保存：当前 live 运行时源 → 稳定身份；无法定位返回 null。</summary>
    string? ToPersistedSourceId(
        WorkspaceSourceDomain domain, string viewInstance, string runtimeSourceId);
}

/// <summary>
/// 打开/保存共用的双向身份映射。键必须带 domain + viewInstance；同一侧出现
/// 一对多直接抛错——宁可在构造点失败，也不在恢复中途静默挑一个。
/// </summary>
public sealed class WorkspaceSourceIdentityResolver : IWorkspaceSourceIdentityResolver
{
    private readonly Dictionary<string, string> _toRuntime;
    private readonly Dictionary<string, string> _toPersisted;

    public static WorkspaceSourceIdentityResolver Empty { get; } = new([]);

    public WorkspaceSourceIdentityResolver(
        IEnumerable<(WorkspaceSourceDomain Domain, string ViewInstance,
            string PersistedSourceId, string RuntimeSourceId)> pairs)
    {
        ArgumentNullException.ThrowIfNull(pairs);
        _toRuntime = new Dictionary<string, string>(StringComparer.Ordinal);
        _toPersisted = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (domain, view, persisted, runtime) in pairs)
        {
            ArgumentException.ThrowIfNullOrEmpty(view);
            ArgumentException.ThrowIfNullOrEmpty(persisted);
            ArgumentException.ThrowIfNullOrEmpty(runtime);
            var runtimeKey = CompositeKey(domain, view, persisted);
            var persistedKey = CompositeKey(domain, view, runtime);
            // 两个字典分别兜住“一个 runtime 配多个 persisted”和反向冲突。
            // out 变量先初始化：|| 短路时另一个变量不会被赋值。
            string? existingRuntime = null;
            string? existingPersisted = null;
            if (_toRuntime.TryGetValue(runtimeKey, out existingRuntime)
                || _toPersisted.TryGetValue(persistedKey, out existingPersisted))
            {
                throw new InvalidOperationException(
                    $"workspace source identity is not one-to-one: " +
                    $"persisted '{persisted}' / runtime '{runtime}' conflicts with " +
                    $"'{existingPersisted}' / '{existingRuntime}'");
            }

            _toRuntime[runtimeKey] = runtime;
            _toPersisted[persistedKey] = persisted;
        }
    }

    public string? ToRuntimeSourceId(
        WorkspaceSourceDomain domain, string viewInstance, string persistedSourceId)
        => _toRuntime.GetValueOrDefault(CompositeKey(domain, viewInstance, persistedSourceId));

    public string? ToPersistedSourceId(
        WorkspaceSourceDomain domain, string viewInstance, string runtimeSourceId)
        => _toPersisted.GetValueOrDefault(CompositeKey(domain, viewInstance, runtimeSourceId));

    public static WorkspaceSourceIdentityResolver FromMap(WorkspaceSourceIdentityMap map)
    {
        ArgumentNullException.ThrowIfNull(map);
        var pairs = new List<(WorkspaceSourceDomain, string, string, string)>();
        foreach (var (composite, runtime) in map.PersistedToRuntime)
        {
            var parts = composite.Split('\u001f');
            if (parts.Length != 3 || !Enum.TryParse<WorkspaceSourceDomain>(parts[0], out var domain))
                throw new InvalidOperationException(
                    $"invalid workspace source identity key: '{composite}'");
            pairs.Add((domain, parts[1], parts[2], runtime));
        }

        return new WorkspaceSourceIdentityResolver(pairs);
    }

    internal static string CompositeKey(
        WorkspaceSourceDomain domain, string viewInstance, string id)
        => domain + "\u001f" + viewInstance + "\u001f" + id;
}
