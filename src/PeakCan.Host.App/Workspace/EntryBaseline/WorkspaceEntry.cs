namespace PeakCan.Host.App.Workspace.EntryBaseline;

/// <summary>
/// 入口映射基线的一条记录。字段对应总 spec §9.4，不得增删语义。
/// <para>
/// <see cref="CurrentLocation"/> / <see cref="MigrationStatus"/> 是第 1 批新增的
/// 「现状 vs 目标」两列：<see cref="NewLocation"/> 始终是最终目标（不被改名规避），
/// 尚未迁入的入口用 <c>currentLocation</c> 记录它现在真实所在（窗口/面板），
/// 用 <c>migrationStatus</c> 标记 migrated / pending。两列都可空，
/// 使既有的 6 参构造点（ShellEntryExtractor）无需改动。
/// </para>
/// <para>
/// <b><see cref="SourceRetired"/>（第 4 批新增）</b>：这条记录描述的是一个**已经被
/// 本次迁移删掉的旧入口**（例如 <c>window:Uds</c>——窗口删了，拆成 6 个视图），
/// 或一个**从来没有过独立旧入口**的拆分产物（<c>entryKind: nested</c>，
/// 例如 <c>uds.did</c> 原本只是旧窗口里的一个页签）。
/// </para>
/// <para>
/// 这类记录在源码里找不到对应构造，`ShellEntryExtractor` 提取不到它。没有这个字段时，
/// 它们要么被「已删除的入口要从基线移除」的守卫判成脏数据，要么为了让它变绿而
/// **删掉整条审计记录**——而 §3.4 恰恰要求保留它们，用来回答「旧窗口的每个页签
/// 迁到哪去了」。字段为 <c>null</c> 表示普通活入口（既有 78 条全是这种），
/// 序列化时省略，旧记录字节不变。
/// </para>
/// </summary>
public sealed record WorkspaceEntry(
    string OldEntryId,
    string SourceEvidence,
    string EntryKind,
    string NewLocation,
    string OwnerSpec,
    string Verification,
    string? CurrentLocation = null,
    string? MigrationStatus = null,
    bool? SourceRetired = null);
