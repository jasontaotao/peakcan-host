using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.App.Workspace.Registry;

namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>
/// schema v1 工作区文档的结构与交叉引用校验。加载管线在 <see cref="WorkspaceDocumentJson.Parse"/>
/// 之后调用：Parse 负责顶层字段与 9b 保留区的形状，本类负责视图唯一性、停靠树引用完整性、
/// 生命周期出现次数、活动视图有效性，以及 resources[] / sessionBindings[] 的类型化校验，
/// 并把全部失败归类为 <see cref="WorkspaceLoadError"/>。
/// <para>
/// 未知停靠节点归 <see cref="WorkspaceLoadError.UnsupportedNode"/>（拒绝整个工作区，
/// 不能声称可恢复）；其余结构损坏归 <see cref="WorkspaceLoadError.Corrupt"/>。
/// 任何输入都返回结构化结果，异常不得逃逸到启动路径。
/// </para>
/// </summary>
public static class WorkspaceDocumentValidator
{
    private const string ActiveViewInstanceMissingWarning = "ActiveViewInstanceMissing";

    /// <summary>校验并解析工作区 JSON；所有失败都以结构化结果返回，不抛出。</summary>
    public static WorkspaceValidationResult Validate(
        string json, string? originPath, WorkspaceViewRegistry? registry = null)
    {
        JsonObject envelope;
        try
        {
            envelope = JsonNode.Parse(json) as JsonObject
                ?? throw new WorkspaceDocumentException(WorkspaceLoadError.Corrupt, "工作区根节点必须是对象");
        }
        catch (WorkspaceDocumentException ex)
        {
            return Error(ex.Error, ex.Message);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException
            or FormatException or ArgumentException)
        {
            return Error(WorkspaceLoadError.Corrupt, $"JSON 解析失败：{ex.Message}");
        }

        WorkspaceDocument document;
        try
        {
            document = WorkspaceDocumentJson.Parse(envelope, originPath);
        }
        catch (WorkspaceDocumentException ex)
        {
            return Error(ex.Error, ex.Message);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException
            or InvalidDataException or ArgumentException or JsonException)
        {
            // Parse 内的读取错误（format 非字符串、schemaVersion 非整数、坏 dock 节点）
            // 统一归 Corrupt，不得逃逸到启动路径。
            return Error(WorkspaceLoadError.Corrupt, ex.Message);
        }

        var warnings = new List<string>();
        var views = ValidateViews(document, registry);
        if (views.Error is { } viewError)
            return Error(viewError, views.Message!);

        var treeError = ValidateDockTree(document, views.ById, warnings, out var dockTree);
        if (treeError is { } dockError)
        {
            return Error(dockError, dockError == WorkspaceLoadError.UnsupportedNode
                ? "停靠树包含当前版本不支持的节点类型"
                : "停靠树结构损坏");
        }

        // 9b：resources[] / sessionBindings[] 的类型化校验。结构错误归 Corrupt；
        // 未知域等可恢复问题追加到 warnings。
        WorkspaceResourceParseResult resourceParse;
        try
        {
            resourceParse = WorkspaceResourceDocument.Parse(document);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException
            or InvalidDataException or ArgumentException)
        {
            // Parse 对“字段存在但类型错误”（如 id 是数字）抛异常；校验器契约要求
            // 任何输入都返回结构化结果，异常不得逃逸到启动路径，这里统一归 Corrupt。
            return Error(WorkspaceLoadError.Corrupt, ex.Message);
        }

        if (resourceParse.Errors.Count > 0)
            return Error(WorkspaceLoadError.Corrupt, resourceParse.Errors[0]);
        warnings.AddRange(resourceParse.Warnings);

        // 活动视图修正必须写回文档本身：调用方拿到的是新记录，不能只改局部变量。
        return new WorkspaceValidationResult(
            document with { DockTree = dockTree }, null, null, warnings);
    }

    private static WorkspaceValidationResult Error(WorkspaceLoadError error, string message)
        => new(null, error, message, Array.Empty<string>());

    /// <summary>视图校验结果：ById 供停靠树交叉引用；Error 非空时应终止加载。</summary>
    private sealed record ViewValidation(
        Dictionary<string, WorkspaceViewEntry> ById, WorkspaceLoadError? Error, string? Message);

    /// <summary>
    /// 视图条目自身的约束：type/instance 非空、instance 全局唯一、单实例视图的
    /// instance 必须等于 type。返回按 instance 建索引的视图表供停靠树交叉校验。
    /// </summary>
    private static ViewValidation ValidateViews(
        WorkspaceDocument document, WorkspaceViewRegistry? registry)
    {
        var byId = new Dictionary<string, WorkspaceViewEntry>(StringComparer.Ordinal);
        foreach (var view in document.Views)
        {
            if (string.IsNullOrWhiteSpace(view.TypeId))
            {
                return new ViewValidation(
                    byId, WorkspaceLoadError.Corrupt, "views[].type 不能为空");
            }

            if (string.IsNullOrWhiteSpace(view.InstanceId))
            {
                return new ViewValidation(
                    byId, WorkspaceLoadError.Corrupt, "views[].instance 不能为空");
            }

            if (!byId.TryAdd(view.InstanceId, view))
            {
                return new ViewValidation(
                    byId, WorkspaceLoadError.Corrupt,
                    $"视图实例 '{view.InstanceId}' 重复；instance 必须全局唯一");
            }

            // 单实例视图的实例 ID 必须等于类型 ID（§5.1），否则恢复时无法定位唯一实例。
            if (registry is not null
                && registry.TryGet(view.TypeId, out var descriptor)
                && descriptor is not null
                && descriptor.InstancePolicy == ViewInstancePolicy.Single
                && view.InstanceId != view.TypeId)
            {
                return new ViewValidation(
                    byId, WorkspaceLoadError.Corrupt,
                    $"单实例视图 '{view.TypeId}' 的实例 ID 必须等于类型 ID");
            }
        }

        return new ViewValidation(byId, null, null);
    }

    /// <summary>
    /// 停靠树校验：加载期解析 root 与每个浮动窗口的 layout、收集视图 id、校验
    /// 唯一性与 visible/hidden 出现次数，并修正失效的 activeViewInstanceId。
    /// 成功时 <paramref name="normalizedTree"/> 为修正后的树；失败时返回错误分类。
    /// </summary>
    private static WorkspaceLoadError? ValidateDockTree(
        WorkspaceDocument document,
        IReadOnlyDictionary<string, WorkspaceViewEntry> viewsById,
        List<string> warnings,
        out WorkspaceDockTree normalizedTree)
    {
        normalizedTree = document.DockTree;

        // 加载期必须解析 root 与每个浮动窗口 layout：Write 路径会再次解析，
        // 坏结构若拖到保存时才暴露，就会以未分类的 InvalidDataException 逃逸
        //（task-1 复核发现）。
        var layouts = new List<DockNode>(document.DockTree.FloatingWindows.Count);
        DockNode? root;
        try
        {
            root = document.DockTree.Root is null
                ? null
                : DockNodeJson.Parse(document.DockTree.Root);
            foreach (var window in document.DockTree.FloatingWindows)
                layouts.Add(DockNodeJson.Parse(window.Layout));
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException
            or FormatException or ArgumentException or JsonException)
        {
            return WorkspaceLoadError.Corrupt;
        }

        if (root is not null && ContainsUnknownNode(root))
            return WorkspaceLoadError.UnsupportedNode;
        foreach (var layout in layouts)
        {
            if (ContainsUnknownNode(layout))
                return WorkspaceLoadError.UnsupportedNode;
        }

        var treeIds = new List<string>();
        if (root is not null) CollectIds(root, treeIds);
        foreach (var layout in layouts) CollectIds(layout, treeIds);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in treeIds)
        {
            // 停靠树（root + 所有浮动窗口）内 id 必须唯一。
            if (!seen.Add(id))
                return WorkspaceLoadError.Corrupt;

            // 悬空引用会让恢复时创建空叶子；树内每个 id 都必须能解析到 views。
            if (!viewsById.ContainsKey(id))
                return WorkspaceLoadError.Corrupt;
        }

        // visible 恰好出现 1 次（缺了会丢视图、多了会重复承载）；hidden 必须不在树内。
        foreach (var view in document.Views)
        {
            var occurrences = treeIds.Count(id => id == view.InstanceId);
            var expected = view.Lifecycle == WorkspaceLifecycle.Visible ? 1 : 0;
            if (occurrences != expected)
                return WorkspaceLoadError.Corrupt;
        }

        if (document.DockTree.ActiveViewInstanceId is { } activeId
            && (!viewsById.TryGetValue(activeId, out var activeView)
                || activeView.Lifecycle != WorkspaceLifecycle.Visible))
        {
            // 活动页失效不阻断加载：清掉引用并给出可展示的警告。
            warnings.Add(ActiveViewInstanceMissingWarning);
            normalizedTree = document.DockTree with { ActiveViewInstanceId = null };
        }

        return null;
    }

    private static bool ContainsUnknownNode(DockNode node) => node switch
    {
        UnknownDockNode => true,
        DockSplit split => ContainsUnknownNode(split.First) || ContainsUnknownNode(split.Second),
        _ => false,
    };

    /// <summary>递归收集叶子与标签组里的视图实例 id；未知节点已在调用前拒绝。</summary>
    private static void CollectIds(DockNode node, List<string> ids)
    {
        switch (node)
        {
            case DockLeaf leaf:
                ids.Add(leaf.ViewInstanceId);
                break;
            case DockTabs tabs:
                ids.AddRange(tabs.ViewInstanceIds);
                break;
            case DockSplit split:
                CollectIds(split.First, ids);
                CollectIds(split.Second, ids);
                break;
            case UnknownDockNode:
                break;
        }
    }
}
