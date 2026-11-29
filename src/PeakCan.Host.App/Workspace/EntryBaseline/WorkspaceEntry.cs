namespace PeakCan.Host.App.Workspace.EntryBaseline;

/// <summary>
/// 入口映射基线的一条记录。字段对应总 spec §9.4，不得增删语义。
/// </summary>
public sealed record WorkspaceEntry(
    string OldEntryId,
    string SourceEvidence,
    string EntryKind,
    string NewLocation,
    string OwnerSpec,
    string Verification);
