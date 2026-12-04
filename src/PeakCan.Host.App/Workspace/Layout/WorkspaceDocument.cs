using System.Text.Json.Nodes;
using PeakCan.Host.App.Workspace.Docking;

namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>视图生命周期。持久化投影只有 visible|hidden 两种（见 workspace-file-design §3.2）。</summary>
public static class WorkspaceLifecycle
{
    public const string Visible = "visible";
    public const string Hidden = "hidden";
}

/// <summary>
/// schema v1 工作区文档（内存态）。RawEnvelope / OriginPath 不序列化：
/// 前者是未知字段的合并底座，后者用于另存为时定位旧路径。
/// 9b 保留区（Resources/SessionBindings/SharedEvidence/TimeCursor/LinkGroups/FollowOptions）
/// 在 9a 只透传，不解释语义。
/// </summary>
public sealed record WorkspaceDocument(
    int SchemaVersion,
    string Name,
    string? CreatedWith,
    IReadOnlyList<WorkspaceViewEntry> Views,
    WorkspaceDockTree DockTree,
    WorkspaceLayoutPreferences? LayoutPreferences,
    JsonArray Resources,
    JsonArray SessionBindings,
    JsonNode? SharedEvidence,
    JsonNode? TimeCursor,
    JsonArray LinkGroups,
    JsonObject FollowOptions,
    JsonObject? RawEnvelope,
    string? OriginPath);

/// <summary>单个视图条目。State 是视图自己的恢复状态；Raw 是原始条目（合并底座，不序列化）。</summary>
public sealed record WorkspaceViewEntry(
    string TypeId, string InstanceId, string Lifecycle, JsonNode State, JsonNode? Raw);

/// <summary>停靠树。Root 保存原始节点 JSON，写入时再经 <c>DockNodeJson</c> 规范化；Raw 是原始 dockTree 对象。</summary>
public sealed record WorkspaceDockTree(
    JsonObject? Root,
    string? ActiveViewInstanceId,
    IReadOnlyList<WorkspaceFloatingWindow> FloatingWindows,
    JsonNode? Raw);

/// <summary>浮动窗口组：DIP 几何 + 内部布局（leaf/tabs/split）。Raw 是原始窗口对象。</summary>
public sealed record WorkspaceFloatingWindow(
    double Left, double Top, double Width, double Height, JsonObject Layout, JsonNode? Raw);

/// <summary>布局偏好。Raw 是原始对象（未知偏好字段写回）。</summary>
public sealed record WorkspaceLayoutPreferences(bool? CompactTables, JsonNode? Raw);

/// <summary>加载失败的分类；与保存失败分类不重叠（§3.4）。</summary>
public enum WorkspaceLoadError
{ Missing, Corrupt, TooLarge, NewerVersion, UnsupportedNode, InvalidPath, IoError, Permission }

/// <summary>保存失败的分类。TooLarge 与加载上限同口径，避免“能保存、永远打不开”。</summary>
public enum WorkspaceSaveError
{ IoError, Permission, InvalidPath, Serialization, CaptureFailed, TooLarge }

/// <summary>加载结果：失败时 Document 为 null；Warnings 不阻断成功。</summary>
public sealed record WorkspaceLoadResult(
    WorkspaceDocument? Document, WorkspaceLoadError? Error, string? Message,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 加载校验结果：结构/交叉引用校验通过时 Document 非 null；失败时 Document 为 null。
/// Warnings 携带可恢复问题（如失效的活动视图引用），不阻断加载。
/// </summary>
public sealed record WorkspaceValidationResult(
    WorkspaceDocument? Document, WorkspaceLoadError? Error, string? Message,
    IReadOnlyList<string> Warnings);

/// <summary>保存结果。</summary>
public sealed record WorkspaceSaveResult(
    bool Ok, WorkspaceSaveError? Error, string? Message, IReadOnlyList<string> Warnings);

/// <summary>
/// 工作区停靠投影与纯内存 <see cref="DockModel"/> 的互转。
/// <para>
/// 投影（<see cref="WorkspaceDockTree"/>）是持久化/宿主重建的输入；<see cref="DockModel"/>
/// 是旧停靠绑定层的快照模型。节点级与浮动窗口级的原始 JSON 都随投影保留
/// （<see cref="DockNodeJson.Parse"/> / <see cref="WorkspaceFloatingWindow.Raw"/>），
/// 未知字段不会在这一层丢失。
/// </para>
/// </summary>
public static class WorkspaceDockTreeFactory
{
    /// <summary>把纯内存停靠模型转成工作区投影（root + 浮动窗口组）。</summary>
    public static WorkspaceDockTree FromDockModel(DockModel model)
    {
        ArgumentNullException.ThrowIfNull(model);

        return new WorkspaceDockTree(
            model.Root is null ? null : DockNodeJson.Write(model.Root),
            null,
            model.FloatingWindowGroups.Select(group => new WorkspaceFloatingWindow(
                group.Left,
                group.Top,
                group.Width,
                group.Height,
                DockNodeJson.Write(group.Layout),
                group.Raw)).ToList(),
            null);
    }

    /// <summary>
    /// 把工作区投影还原成纯内存停靠模型。root 与每个浮动窗口组的 layout 都经
    /// <see cref="DockNodeJson.Parse"/> 解析，原始节点 JSON 随解析结果保留。
    /// </summary>
    public static DockModel ToDockModel(WorkspaceDockTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);

        var model = new DockModel();
        if (tree.Root is not null)
            model.ReplaceRoot(DockNodeJson.Parse(tree.Root));

        model.ReplaceFloatingWindowGroups(tree.FloatingWindows.Select(window =>
            new FloatingWindowGroup(
                window.Left,
                window.Top,
                window.Width,
                window.Height,
                DockNodeJson.Parse(window.Layout))
            {
                Raw = window.Raw as JsonObject,
            }).ToList());

        return model;
    }
}

/// <summary>文档解析失败：携带固定的错误分类，供加载管线映射为 <see cref="WorkspaceLoadResult"/>。</summary>
public sealed class WorkspaceDocumentException : Exception
{
    public WorkspaceDocumentException(WorkspaceLoadError error, string message) : base(message)
        => Error = error;

    public WorkspaceLoadError Error { get; }
}
