using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core.Resources;

namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>一次恢复操作的 staging 容器。Commit 前不得触碰 live 会话。</summary>
public sealed class WorkspaceStagedSession : IDisposable
{
    internal WorkspaceStagedSession(
        TraceSessionStaging? trace, ReplayStaging? replay, IReadOnlyList<string> warnings,
        IReadOnlyList<WorkspaceSessionBinding>? bindings = null,
        IReadOnlyList<string>? restoredResourceIds = null,
        IReadOnlyList<string>? restoredBindingKeys = null,
        IReadOnlyDictionary<string, string>? bindingRuntimeSourceIds = null,
        IReadOnlyList<string>? unresolvedBindingKeys = null)
    {
        Trace = trace;
        Replay = replay;
        Warnings = warnings;
        Bindings = bindings ?? [];
        RestoredResourceIds = restoredResourceIds ?? [];
        RestoredBindingKeys = restoredBindingKeys ?? [];
        BindingRuntimeSourceIds = bindingRuntimeSourceIds
            ?? new Dictionary<string, string>(StringComparer.Ordinal);
        UnresolvedBindingKeys = unresolvedBindingKeys ?? [];
        // 打开侧身份映射只从最终 staging 的 binding→runtime 记账派生；运行时
        // GUID 不得写进文档，只在本会话内存中供 codec Apply 使用。
        SourceIdentity = WorkspaceSourceIdentityMap.FromBindingRuntimeMap(
            Bindings, BindingRuntimeSourceIds);
    }

    internal TraceSessionStaging? Trace { get; }
    internal ReplayStaging? Replay { get; }

    /// <summary>staging 期间的非阻断告警（缺失源 / DBC 失败 / 引用未迁移）。</summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>本次 staging 依据的 binding 列表；供 Task 7 的保存投影使用。</summary>
    public IReadOnlyList<WorkspaceSessionBinding> Bindings { get; }

    /// <summary>
    /// 本次 staging 真正恢复成功的资源 id。保存 overlay 只对**未**恢复项保留
    /// Original：已恢复项归 live 投影所有，用户移除后不得在下次保存时复活。
    /// </summary>
    public IReadOnlyList<string> RestoredResourceIds { get; }

    /// <summary>本次 staging 真正恢复成功的 binding key（同 Key 口径）。</summary>
    public IReadOnlyList<string> RestoredBindingKeys { get; }

    /// <summary>
    /// 本次最终 staging 得到的 binding.Key → live 运行时 source id。只含真实
    /// 加载成功的源；未恢复/缺失项不在此表中。
    /// </summary>
    public IReadOnlyDictionary<string, string> BindingRuntimeSourceIds { get; }

    /// <summary>
    /// 本次 staging 未能映射到 live 运行时源的 binding key（缺失源、unsupported
    /// 多实例、冻结资源等）。协调器据此填充 codec 的未解决集合。
    /// </summary>
    public IReadOnlyList<string> UnresolvedBindingKeys { get; }

    /// <summary>打开侧 runtime↔persisted 复合键映射；Commit 成功后才可安装到协调器。</summary>
    public WorkspaceSourceIdentityMap SourceIdentity { get; }

    /// <summary>
    /// 本次 Trace staging 来自 bundle 时，bundle 对应的资源 id；raw 源或未
    /// stage Trace 时为 null。Commit 成功后宿主据此给 live 源打资源身份。
    /// </summary>
    internal string? TraceBundleResourceId { get; init; }

    /// <summary>
    /// 本次 Replay staging 来自 bundle 时的资源 id；raw 文件为 null。
    /// </summary>
    internal string? ReplayBundleResourceId { get; init; }

    /// <summary>本次 Replay 恢复对应的原工作区资源 id（raw/bundle 均有）。</summary>
    internal string? ReplayResourceId { get; init; }

    /// <summary>本次恢复的工程资源事务；Commit 时提交，Dispose 未提交则丢弃。</summary>
    internal IProjectResourceTransaction? ResourceTransaction { get; init; }

    public void Dispose()
    {
        ResourceTransaction?.Dispose();
        Trace?.Dispose();
        Replay?.Dispose();
        GC.SuppressFinalize(this);
    }
}
