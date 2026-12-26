namespace PeakCan.Host.Core.Resources;

/// <summary>工程资源种类。</summary>
public enum ResourceKind
{
    Dbc,
    Odx,
    A2l,
    ChannelConfig,
    Log,
    TestSuite,
    Script,
    Other,
}

/// <summary>资源当前可用状态。</summary>
public enum ResourceState
{
    Loaded,
    Missing,
    Stale,
}

/// <summary>
/// 运行时资源引用。<see cref="PersistedKind"/> 保留工作区 JSON 原始 kind（规范小写如 asc/blf），
/// 不由运行时聚合 Kind 反推。
/// </summary>
public sealed record ProjectResourceRef(
    ResourceKind Kind,
    string Id,
    string? Path,
    string? Fingerprint,
    string? Version = null,
    ResourceState State = ResourceState.Loaded,
    string? PersistedKind = null);

public interface IProjectResources
{
    IReadOnlyList<ProjectResourceRef> All { get; }

    event Action? Changed;

    IProjectResourceTransaction BeginTransaction();

    bool TryGet(string id, out ProjectResourceRef reference);

    void Unregister(string id);
}

public interface IProjectResourceTransaction : IDisposable
{
    ProjectResourceRef Stage(
        ResourceKind kind,
        string id,
        string? path,
        string? fingerprint,
        string? version = null,
        string? persistedKind = null);

    void UpdateState(string id, ResourceState state);

    void Commit();

    /// <summary>
    /// 撤销最近一次 <see cref="Commit"/>：把台账恢复为提交前状态（新增的移除、覆盖的还原）。
    /// 仅用于工作区恢复提交后 swap 失败等需要补偿的场景；未提交或已回滚时调用抛异常。
    /// </summary>
    void Rollback();
}
