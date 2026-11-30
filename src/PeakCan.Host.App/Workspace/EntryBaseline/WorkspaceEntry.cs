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
/// </summary>
public sealed record WorkspaceEntry(
    string OldEntryId,
    string SourceEvidence,
    string EntryKind,
    string NewLocation,
    string OwnerSpec,
    string Verification,
    string? CurrentLocation = null,
    string? MigrationStatus = null);
