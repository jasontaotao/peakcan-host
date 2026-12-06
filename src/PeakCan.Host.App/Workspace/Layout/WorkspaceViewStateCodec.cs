using System.Text.Json.Nodes;
using PeakCan.Host.App.Workspace.Recovery;

namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>
/// 一次视图状态编解码的身份上下文（spec §2.1）：打开/保存共用的双向源身份映射、
/// UseAsNew 迁移的 persisted id 重写表，以及尚未解析的 persisted id 集合。
/// 无身份映射的路径（9a）使用 <see cref="Empty"/>。
/// </summary>
public sealed record WorkspaceViewStateContext(
    IWorkspaceSourceIdentityResolver Sources,
    IReadOnlyDictionary<string, string> PersistedSourceIdRemap,
    IReadOnlySet<string> UnresolvedPersistedSourceIds)
{
    /// <summary>
    /// true = 资源 staging 已 Commit，视图可以安全启动恢复分析（9e §3.4）。
    /// 启动 S2 的物化发生在 Commit 之前，必须为 false。
    /// </summary>
    public bool IsRestoreCommitted { get; init; } = true;

    public static WorkspaceViewStateContext Empty { get; } = new(
        WorkspaceSourceIdentityResolver.Empty,
        new Dictionary<string, string>(StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal));
}

/// <summary>
/// 单个视图实例的状态编解码器（spec §4.2）。
/// 9a 没有生产实现：未注册的类型由协调器原样透传 state。
/// 实现不得吞异常——codec 失败必须让调用方观察并转为 CaptureFailed。
/// </summary>
public interface IWorkspaceViewStateCodec
{
    /// <summary>Capture live state. <paramref name="originalState"/> is never null;
    /// missing original state is normalized to an empty object so unknown fields survive.</summary>
    JsonNode Capture(string instanceId, JsonNode originalState, WorkspaceViewStateContext context);

    void Apply(string instanceId, JsonNode state, WorkspaceViewStateContext context);

    /// <summary>UseAsNew：把 state 内的旧 persisted id 改写为新 id；View 特定实现。</summary>
    JsonNode RemapPersistedSourceIds(
        JsonNode state, IReadOnlyDictionary<string, string> persistedSourceIdRemap);
}

/// <summary>
/// 按视图 typeId 解析 codec 的注册表。与视图目录同一原则：每个 typeId 只有一个来源，
/// 重复注册直接抛错，禁止后注册者静默覆盖。
/// </summary>
public sealed class WorkspaceViewStateCodecRegistry
{
    private readonly Dictionary<string, IWorkspaceViewStateCodec> _byTypeId = new(StringComparer.Ordinal);

    public void Register(string typeId, IWorkspaceViewStateCodec codec)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(typeId);
        ArgumentNullException.ThrowIfNull(codec);

        if (!_byTypeId.TryAdd(typeId, codec))
        {
            throw new InvalidOperationException(
                $"view state codec for type '{typeId}' is already registered; " +
                "同一视图类型的 codec 只能有一个来源，重复注册会让保存/恢复行为不确定");
        }
    }

    public bool TryGet(string typeId, out IWorkspaceViewStateCodec? codec)
        => _byTypeId.TryGetValue(typeId, out codec);
}
