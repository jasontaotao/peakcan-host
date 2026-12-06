using System.Text.Json.Nodes;
using PeakCan.Host.App.Workspace.Docking;

namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>
/// 把已退役的视图 id 规范化到现行目录；必须在
/// <see cref="WorkspaceDocumentValidator"/> 之前执行——否则旧文档会带着一个
/// 目录里已不存在的视图 id 通过校验，恢复时静默丢视图。
/// <para>
/// <c>multiframe</c> 已于 2026-12 合并进 <c>send</c>：文档若同时含有两者，
/// 必须把旧条目整条移除（而不是改名为 send），否则停靠树里会出现两个
/// 指向同一实例的叶子，validator 会判 Corrupt。
/// </para>
/// </summary>
public static class WorkspaceDocumentNormalizer
{
    private const string Retired = "multiframe";
    private const string Replacement = "send";

    public static WorkspaceDocument NormalizeRetiredViewIds(WorkspaceDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        var hasReplacement = document.Views.Any(v => v.TypeId == Replacement);

        var views = new List<WorkspaceViewEntry>(document.Views.Count);
        foreach (var view in document.Views)
        {
            if (view.TypeId != Retired)
            {
                views.Add(view);
                continue;
            }

            if (hasReplacement) continue; // 已有 send：丢弃旧条目，不制造第二个实例

            views.Add(view with
            {
                TypeId = Replacement,
                InstanceId = Replacement,
                Raw = RewriteRaw(view.Raw),
            });
        }

        var tree = document.DockTree;
        var transformedRoot = tree.Root is null
            ? null
            : Transform(DockNodeJson.Parse(tree.Root), hasReplacement);
        var root = transformedRoot is null ? null : DockNodeJson.Write(transformedRoot);
        var floating = new List<WorkspaceFloatingWindow>(tree.FloatingWindows.Count);
        foreach (var window in tree.FloatingWindows)
        {
            var layout = Transform(DockNodeJson.Parse(window.Layout), hasReplacement);
            // 整个窗口只承载已退役视图时没有内容可留：丢弃窗口，避免空壳或重复实例。
            if (layout is null) continue;
            floating.Add(window with { Layout = DockNodeJson.Write(layout) });
        }

        var active = tree.ActiveViewInstanceId == Retired ? Replacement : tree.ActiveViewInstanceId;

        return document with
        {
            Views = views,
            DockTree = tree with
            {
                Root = root,
                FloatingWindows = floating,
                ActiveViewInstanceId = active,
                Raw = RewriteRaw(tree.Raw),
            },
        };
    }

    /// <summary>改写视图条目里的原始 JSON（state 内的实例引用等），保持未知字段。</summary>
    private static JsonNode? RewriteRaw(JsonNode? raw) => raw switch
    {
        null => null,
        JsonObject obj => RewriteText(obj),
        _ => raw.DeepClone(),
    };

    private static JsonObject RewriteText(JsonObject obj)
    {
        var copy = new JsonObject();
        foreach (var (key, value) in obj)
        {
            copy[key] = value switch
            {
                null => null,
                JsonObject child => RewriteText(child),
                JsonArray items => new JsonArray(items.Select(item =>
                    item is JsonObject o ? (JsonNode)RewriteText(o) : item?.DeepClone()).ToArray()),
                JsonValue v when v.TryGetValue<string>(out var text) && text == Retired => Replacement,
                _ => value.DeepClone(),
            };
        }
        return copy;
    }

    /// <summary>
    /// 节点级改写。<paramref name="remove"/> 为 true 时删除退役视图（已有 send），
    /// 否则把实例 id 改名为 send。返回 null 表示该子树已空，调用方须折叠。
    /// </summary>
    private static DockNode? Transform(DockNode node, bool remove) => node switch
    {
        DockLeaf leaf when leaf.ViewInstanceId == Retired =>
            remove ? null : new DockLeaf(Replacement) { RawJson = leaf.RawJson },
        DockSplit split => Combine(split, Transform(split.First, remove), Transform(split.Second, remove)),
        DockTabs tabs => TransformTabs(tabs, remove),
        _ => node,
    };

    private static DockNode? Combine(DockSplit split, DockNode? first, DockNode? second)
        => first is null ? second
            : second is null ? first
            : split with { First = first, Second = second };

    private static DockNode? TransformTabs(DockTabs tabs, bool remove)
    {
        var activeId = tabs.ActiveIndex >= 0 && tabs.ActiveIndex < tabs.ViewInstanceIds.Count
            ? tabs.ViewInstanceIds[tabs.ActiveIndex]
            : null;

        var ids = new List<string>(tabs.ViewInstanceIds.Count);
        foreach (var id in tabs.ViewInstanceIds)
        {
            if (id == Retired && remove) continue;
            ids.Add(id == Retired ? Replacement : id);
        }

        if (ids.Count == 0) return null;
        if (ids.Count == tabs.ViewInstanceIds.Count
            && ids.SequenceEqual(tabs.ViewInstanceIds, StringComparer.Ordinal))
        {
            return tabs;
        }

        var active = activeId is null ? 0 : ids.IndexOf(activeId);
        if (active < 0) active = 0;
        return new DockTabs(ids, active) { RawJson = tabs.RawJson };
    }
}
