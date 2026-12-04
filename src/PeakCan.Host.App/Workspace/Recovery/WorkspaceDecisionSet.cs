using System.Text.Json.Nodes;

namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>用户在恢复计划上可做的选择（spec §5.2）。</summary>
public enum WorkspaceDecisionKind { Relocate, UseNew, Skip, UseAsNew }

/// <summary>资源级决策；<see cref="NewPath"/> 仅 Relocate/UseNew 需要。</summary>
public sealed record WorkspaceResourceDecision(
    string ResourceId, WorkspaceDecisionKind Kind, string? NewPath);

/// <summary>绑定级决策；<see cref="RuntimeSourceId"/> 用于用户从候选中选定的运行时源。</summary>
public sealed record WorkspaceBindingDecision(
    string BindingKey, WorkspaceDecisionKind Kind, string? RuntimeSourceId);

/// <summary>一组用户决策。</summary>
public sealed record WorkspaceDecisionSet(
    IReadOnlyList<WorkspaceResourceDecision> Resources,
    IReadOnlyList<WorkspaceBindingDecision> Bindings)
{
    public static readonly WorkspaceDecisionSet Empty = new([], []);
}

/// <summary>单个 binding 的迁移：旧 Key 用于定位，Updated 携带新的稳定身份。</summary>
public sealed record WorkspaceBindingMigration(string OldKey, WorkspaceSessionBinding Updated);

/// <summary>迁移计划。<see cref="Warnings"/> 不阻断应用。</summary>
public sealed record WorkspaceMigrationPlan(
    IReadOnlyList<WorkspaceBindingMigration> Bindings, IReadOnlyList<string> Warnings);

/// <summary>校验决策并生成 binding 迁移计划；本类不加载/卸载任何源。</summary>
public static class WorkspaceDecisionPlanner
{
    /// <summary>
    /// 校验决策并生成迁移计划。UseAsNew 是 all-or-nothing：只要有一个决策指向
    /// 不存在的资源/绑定，或某个 UseAsNew 资源没有任何 binding，整个计划失败，
    /// 不得部分应用，且错误路径绝不调用 <paramref name="allocateId"/>（spec §5.2）。
    /// </summary>
    public static (WorkspaceMigrationPlan? Plan, IReadOnlyList<string> Errors) Validate(
        WorkspaceRestorePlan plan, WorkspaceDecisionSet decisions,
        IReadOnlyList<WorkspaceSessionBinding> existingBindings, Func<string> allocateId)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(decisions);
        ArgumentNullException.ThrowIfNull(existingBindings);
        ArgumentNullException.ThrowIfNull(allocateId);

        var errors = new List<string>();
        var byResource = plan.Resources.ToDictionary(r => r.ResourceId, StringComparer.Ordinal);
        var bindingsByKey = existingBindings.ToDictionary(b => b.Key, StringComparer.Ordinal);

        var useAsNew = new HashSet<string>(StringComparer.Ordinal);
        foreach (var decision in decisions.Resources)
        {
            if (!byResource.ContainsKey(decision.ResourceId))
            {
                errors.Add($"decision references unknown resource '{decision.ResourceId}'");
                continue;
            }
            switch (decision.Kind)
            {
                case WorkspaceDecisionKind.Relocate:
                case WorkspaceDecisionKind.UseNew:
                    if (string.IsNullOrWhiteSpace(decision.NewPath))
                        errors.Add($"resource '{decision.ResourceId}' requires NewPath");
                    break;
                case WorkspaceDecisionKind.UseAsNew:
                    useAsNew.Add(decision.ResourceId);
                    break;
                case WorkspaceDecisionKind.Skip:
                    break;
            }
        }

        foreach (var decision in decisions.Bindings)
        {
            if (!bindingsByKey.ContainsKey(decision.BindingKey))
                errors.Add($"decision references unknown binding '{decision.BindingKey}'");
        }

        // 先做完全部校验再分配：UseAsNew 必须覆盖该资源的全部 binding。
        // 若某个资源没有任何 binding，计划整体失败，且此前不得分配任何 id。
        foreach (var resourceId in useAsNew)
        {
            if (!existingBindings.Any(b => string.Equals(b.ResourceId, resourceId, StringComparison.Ordinal)))
                errors.Add($"resource '{resourceId}' has no binding to migrate");
        }

        if (errors.Count > 0) return (null, errors);

        var migrations = new List<WorkspaceBindingMigration>();
        foreach (var binding in existingBindings)
        {
            if (binding.ResourceId is null || !useAsNew.Contains(binding.ResourceId))
                continue;

            migrations.Add(new WorkspaceBindingMigration(binding.Key, binding with
            {
                PersistedSourceId = allocateId(),
                // locator 必须一并清空：旧 bundle id / 指纹属于迁移前的身份，保留会让
                // WorkspaceBindingAssigner 无法用 locator-less 单候选回退复用新 id，
                // 异步保存就会为同一源再分配一个 binding（重复项）。
                BundleSourceId = null,
                SourceFingerprint = null,
                // 保留原始条目的未知字段（合并底座），迁移不能丢向前兼容数据。
                Raw = (JsonObject)binding.Raw.DeepClone(),
            }));
        }

        return (new WorkspaceMigrationPlan(migrations, []), []);
    }
}
