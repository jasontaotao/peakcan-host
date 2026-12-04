using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>一次恢复操作的 staging 容器。Commit 前不得触碰 live 会话。</summary>
public sealed class WorkspaceStagedSession : IDisposable
{
    internal WorkspaceStagedSession(
        TraceSessionStaging? trace, ReplayStaging? replay, IReadOnlyList<string> warnings,
        IReadOnlyList<WorkspaceSessionBinding>? bindings = null)
    {
        Trace = trace;
        Replay = replay;
        Warnings = warnings;
        Bindings = bindings ?? [];
    }

    internal TraceSessionStaging? Trace { get; }
    internal ReplayStaging? Replay { get; }

    /// <summary>staging 期间的非阻断告警（缺失源 / DBC 失败 / 引用未迁移）。</summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>本次 staging 依据的 binding 列表；供 Task 7 的保存投影使用。</summary>
    public IReadOnlyList<WorkspaceSessionBinding> Bindings { get; }

    public void Dispose()
    {
        Trace?.Dispose();
        Replay?.Dispose();
        GC.SuppressFinalize(this);
    }
}
