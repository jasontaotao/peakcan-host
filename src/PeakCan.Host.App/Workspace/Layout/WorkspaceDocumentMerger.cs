using System.Text.Json.Nodes;
using PeakCan.Host.App.Workspace.Docking;

namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>
/// 把一次捕获得到的 live 布局合并进原始工作区文档底座（spec §6.3 / ADR §8.3）：
/// 已知字段以 live 为准，未知字段按“结构路径 + kind + 有序实例 id”在原层级复用；
/// 9b 保留区整段深拷贝透传，不参与结构合并，也不解释语义。
/// <para>
/// 纯静态、无副作用（<paramref name="warnings"/> 除外），保存管线直接调用。
/// 本类不负责拒绝非法文档：未知停靠节点已在加载校验阶段被拒绝，
/// 合并器遇到 <see cref="UnknownDockNode"/> 只原样返回。
/// </para>
/// </summary>
public static class WorkspaceDocumentMerger
{
    private const string UnknownDockFieldsDroppedWarning = "UnknownDockFieldsDropped";

    // 各层级受管字段的已知键集合；其余键都视为未知字段，必须写回原层级。
    private static readonly HashSet<string> LeafKeys = new(StringComparer.Ordinal)
    {
        "kind", "viewInstanceId",
    };

    private static readonly HashSet<string> TabsKeys = new(StringComparer.Ordinal)
    {
        "kind", "viewInstanceIds", "activeIndex",
    };

    private static readonly HashSet<string> SplitKeys = new(StringComparer.Ordinal)
    {
        "kind", "orientation", "ratio", "first", "second",
    };

    private static readonly HashSet<string> FloatingWindowKeys = new(StringComparer.Ordinal)
    {
        "left", "top", "width", "height", "layout",
    };

    private static readonly HashSet<string> EmptyKeys = new(StringComparer.Ordinal);

    /// <summary>
    /// 合并 live 布局与原始文档：视图条目整体替换为 <paramref name="liveViews"/>（调用方负责带上
    /// 原始 <c>Raw</c>），停靠树逐节点关联，偏好与保留区按原层写回。
    /// </summary>
    public static WorkspaceDocument Merge(
        WorkspaceDocument baseDocument,
        WorkspaceDockTree liveLayout,
        IReadOnlyList<WorkspaceViewEntry> liveViews,
        WorkspaceLayoutPreferences? livePreferences,
        List<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(baseDocument);
        ArgumentNullException.ThrowIfNull(liveLayout);
        ArgumentNullException.ThrowIfNull(liveViews);
        ArgumentNullException.ThrowIfNull(warnings);

        var baseRoot = ParseNodeOrNull(baseDocument.DockTree.Root);
        var liveRoot = ParseNodeOrNull(liveLayout.Root);
        var mergedRoot = MergeNode(liveRoot, baseRoot, "$", warnings);

        // views 按 instance 关联：调用方未携带原始条目时，用底座同 instance 的 Raw 回填，
        // 保证未知字段在任何编辑下都不静默丢失（spec §6.3）。
        var baseViews = new Dictionary<string, WorkspaceViewEntry>(StringComparer.Ordinal);
        foreach (var view in baseDocument.Views)
            baseViews[view.InstanceId] = view;

        var views = new List<WorkspaceViewEntry>(liveViews.Count);
        foreach (var liveView in liveViews)
        {
            views.Add(liveView.Raw is null
                      && baseViews.TryGetValue(liveView.InstanceId, out var originalView)
                ? liveView with { Raw = originalView.Raw }
                : liveView);
        }

        var baseGroups = baseDocument.DockTree.FloatingWindows
            .Select(w => (Window: w, Node: ParseNodeOrNull(w.Layout)))
            .ToList();
        var used = new HashSet<int>();
        var floating = new List<WorkspaceFloatingWindow>();
        foreach (var live in liveLayout.FloatingWindows)
        {
            var liveNode = ParseNodeFromRequired(live.Layout);
            var match = FindGroupMatch(baseGroups, liveNode, used);
            var mergedNode = match is null
                ? MergeNode(liveNode, null, "$floating", warnings)
                : MergeNode(liveNode, match.Value.Node, "$floating", warnings);
            floating.Add(live with
            {
                Layout = DockNodeJson.Write(mergedNode!),
                Raw = match is null ? live.Raw : match.Value.Window.Raw,
            });
        }

        // 未被 live 关联的原始浮动窗组会整体消失；组对象或其内部布局节点只要有未知字段就算丢弃。
        if (baseGroups.Where((g, i) => !used.Contains(i))
            .Any(g => HasUnknownFields(g.Window.Raw, FloatingWindowKeys)
                      || (g.Node is not null && SubtreeHasUnknownFields(g.Node))))
        {
            warnings.Add(UnknownDockFieldsDroppedWarning);
        }

        var tree = new WorkspaceDockTree(
            mergedRoot is null ? null : DockNodeJson.Write(mergedRoot),
            liveLayout.ActiveViewInstanceId,
            floating,
            baseDocument.DockTree.Raw);

        var preferences = livePreferences is null
            ? baseDocument.LayoutPreferences
            : livePreferences with { Raw = baseDocument.LayoutPreferences?.Raw };

        return baseDocument with
        {
            Views = views,
            DockTree = tree,
            LayoutPreferences = preferences,
            // 保留区/顶层原文必须深拷贝：合并结果与底座不得共享 JsonNode（父级冲突 + 意外改底座）。
            Resources = (JsonArray)baseDocument.Resources.DeepClone(),
            SessionBindings = (JsonArray)baseDocument.SessionBindings.DeepClone(),
            SharedEvidence = baseDocument.SharedEvidence?.DeepClone(),
            TimeCursor = baseDocument.TimeCursor?.DeepClone(),
            LinkGroups = (JsonArray)baseDocument.LinkGroups.DeepClone(),
            FollowOptions = (JsonObject)baseDocument.FollowOptions.DeepClone(),
            RawEnvelope = baseDocument.RawEnvelope is null
                ? null
                : (JsonObject)baseDocument.RawEnvelope.DeepClone(),
        };
    }

    /// <summary>
    /// 按结构路径合并单个停靠节点（spec §6.3）：该路径的 kind 与有序后代实例 id 序列均未变时，
    /// 复用原始未知字段；split 子节点继续按位置递归。节点被编辑时只丢弃被编辑节点自身，
    /// 未发生结构编辑的后代仍按路径保留。
    /// </summary>
    private static DockNode? MergeNode(DockNode? live, DockNode? original, string path, List<string> warnings)
    {
        if (live is null)
        {
            WarnIfDroppedUnknownFields(original, warnings);
            return null;
        }

        if (original is null)
            return live;

        if (SameKindAndOrderedInstanceIds(live, original))
        {
            return live switch
            {
                DockLeaf leaf => leaf with { RawJson = original.RawJson },
                DockTabs tabs => tabs with { RawJson = original.RawJson },
                DockSplit split when original is DockSplit originalSplit => split with
                {
                    RawJson = originalSplit.RawJson,
                    First = MergeNode(split.First, originalSplit.First, path + "/0", warnings)!,
                    Second = MergeNode(split.Second, originalSplit.Second, path + "/1", warnings)!,
                },
                _ => live,
            };
        }

        // split 结构被编辑：只丢弃本层 raw；仍按位置递归，未编辑的后代不陪葬。
        if (live is DockSplit liveSplit && original is DockSplit originalSplitMismatch)
        {
            if (HasUnknownFields(originalSplitMismatch.RawJson))
                warnings.Add(UnknownDockFieldsDroppedWarning);

            return liveSplit with
            {
                RawJson = null,
                First = MergeNode(liveSplit.First, originalSplitMismatch.First, path + "/0", warnings)!,
                Second = MergeNode(liveSplit.Second, originalSplitMismatch.Second, path + "/1", warnings)!,
            };
        }

        // 非 split 的结构编辑（kind/id 改变、节点移动或增删）：live 视为新节点，
        // 被丢弃的原始子树只要任一层有未知字段就告警。
        WarnIfDroppedUnknownFields(original, warnings);
        return live;
    }

    /// <summary>整棵被丢弃的原始子树里只要任一层有未知字段，就必须告警（spec §6.3）。</summary>
    private static void WarnIfDroppedUnknownFields(DockNode? original, List<string> warnings)
    {
        if (original is not null && SubtreeHasUnknownFields(original))
            warnings.Add(UnknownDockFieldsDroppedWarning);
    }

    private static bool SubtreeHasUnknownFields(DockNode node) => node switch
    {
        DockSplit split => HasUnknownFields(split.RawJson)
                           || SubtreeHasUnknownFields(split.First)
                           || SubtreeHasUnknownFields(split.Second),
        _ => HasUnknownFields(node.RawJson),
    };

    /// <summary>
    /// 路径身份（spec §6.3）：kind 相同且有序后代实例 id 序列相同即视为未编辑。
    /// 刻意不比较 orientation/ratio 或逐层结构——这些属于受管字段，写回时以 live 为准；
    /// 未知节点没有可比对的已知身份，一律不匹配。
    /// </summary>
    private static bool SameKindAndOrderedInstanceIds(DockNode live, DockNode original) => (live, original) switch
    {
        (DockLeaf liveLeaf, DockLeaf originalLeaf) =>
            string.Equals(liveLeaf.ViewInstanceId, originalLeaf.ViewInstanceId, StringComparison.Ordinal),
        (DockTabs liveTabs, DockTabs originalTabs) =>
            liveTabs.ViewInstanceIds.SequenceEqual(originalTabs.ViewInstanceIds, StringComparer.Ordinal),
        (DockSplit liveSplit, DockSplit originalSplit) =>
            OrderedInstanceIds(liveSplit).SequenceEqual(
                OrderedInstanceIds(originalSplit), StringComparer.Ordinal),
        _ => false,
    };

    /// <summary>按 First→Second 顺序展平的后代实例 id 序列。</summary>
    private static List<string> OrderedInstanceIds(DockNode node)
    {
        var ids = new List<string>();
        CollectIds(node, ids);
        return ids;
    }

    /// <summary>
    /// 浮动窗口组关联：key = 组内实例 id 排序串；同 key 的组按出现顺序一一配对
    /// （先到先得，已配对的原始组不再参与）。集合变化即视为新组，不配对。
    /// </summary>
    private static (WorkspaceFloatingWindow Window, DockNode? Node)? FindGroupMatch(
        List<(WorkspaceFloatingWindow Window, DockNode? Node)> baseGroups,
        DockNode liveNode,
        HashSet<int> used)
    {
        var liveKey = GroupKey(liveNode);
        for (var i = 0; i < baseGroups.Count; i++)
        {
            if (used.Contains(i))
                continue;

            var candidate = baseGroups[i];
            if (candidate.Node is null)
                continue;

            if (!string.Equals(GroupKey(candidate.Node), liveKey, StringComparison.Ordinal))
                continue;

            used.Add(i);
            return candidate;
        }

        return null;
    }

    /// <summary>组内实例 id 的排序串；排序后比较，因此组内 tab 顺序变化不影响关联。</summary>
    private static string GroupKey(DockNode node)
    {
        var ids = new List<string>();
        CollectIds(node, ids);
        ids.Sort(StringComparer.Ordinal);
        return string.Join("\u001f", ids);
    }

    private static void CollectIds(DockNode? node, List<string> ids)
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
        }
    }

    /// <summary>节点对象是否含该 kind 受管字段之外的键；未知 kind 没有已知键。</summary>
    private static bool HasUnknownFields(JsonObject? nodeRaw)
    {
        if (nodeRaw is null)
            return false;

        var knownKeys = nodeRaw["kind"] is JsonValue kindValue
                        && kindValue.TryGetValue<string>(out var kind)
            ? kind switch
            {
                "leaf" => LeafKeys,
                "tabs" => TabsKeys,
                "split" => SplitKeys,
                _ => EmptyKeys,
            }
            : EmptyKeys;

        return HasExtraKeys(nodeRaw, knownKeys);
    }

    /// <summary>非节点对象（浮动窗口组等）按显式已知键集合判断；非对象原文无法比对，按有未知字段处理。</summary>
    private static bool HasUnknownFields(JsonNode? raw, IReadOnlySet<string> knownKeys) => raw switch
    {
        null => false,
        JsonObject obj => HasExtraKeys(obj, knownKeys),
        // 正常 Parse 出来的 Raw 必为对象；程序化构造出异常底座时宁可告警，不静默丢弃。
        _ => true,
    };

    private static bool HasExtraKeys(JsonObject raw, IReadOnlySet<string> knownKeys)
    {
        foreach (var property in raw)
        {
            if (!knownKeys.Contains(property.Key))
                return true;
        }

        return false;
    }

    private static DockNode? ParseNodeOrNull(JsonObject? node)
        => node is null ? null : DockNodeJson.Parse(node);

    private static DockNode ParseNodeFromRequired(JsonObject node)
        => DockNodeJson.Parse(node);
}
