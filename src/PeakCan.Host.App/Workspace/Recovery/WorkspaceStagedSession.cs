using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>一次恢复操作的 staging 容器。Commit 前不得触碰 live 会话。</summary>
public sealed class WorkspaceStagedSession : IDisposable
{
    internal WorkspaceStagedSession(
        TraceSessionStaging? trace, ReplayStaging? replay, IReadOnlyList<string> warnings,
        IReadOnlyList<WorkspaceSessionBinding>? bindings = null,
        IReadOnlyList<string>? restoredResourceIds = null,
        IReadOnlyList<string>? restoredBindingKeys = null)
    {
        Trace = trace;
        Replay = replay;
        Warnings = warnings;
        Bindings = bindings ?? [];
        RestoredResourceIds = restoredResourceIds ?? [];
        RestoredBindingKeys = restoredBindingKeys ?? [];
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
    /// 本次 Trace staging 来自 bundle 时，bundle 对应的资源 id；raw 源或未
    /// stage Trace 时为 null。Commit 成功后宿主据此给 live 源打资源身份。
    /// </summary>
    internal string? TraceBundleResourceId { get; init; }

    /// <summary>
    /// 本次 Replay staging 来自 bundle 时的资源 id；raw 文件为 null。
    /// </summary>
    internal string? ReplayBundleResourceId { get; init; }

    public void Dispose()
    {
        Trace?.Dispose();
        Replay?.Dispose();
        GC.SuppressFinalize(this);
    }
}
