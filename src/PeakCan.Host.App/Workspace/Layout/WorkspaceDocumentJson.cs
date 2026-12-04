using System.Text.Json.Nodes;
using PeakCan.Host.App.Workspace.Docking;

namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>
/// schema v1 工作区文档与 JSON 的互转。全部手写 <see cref="JsonNode"/>（不用 JsonSerializer 多态），
/// 以原始 JSON 为合并底座：已知字段覆盖，未知字段原样写回各自层级。
/// <para>
/// 9b 保留区（resources/sessionBindings/sharedEvidence/timeCursor/linkGroups/followOptions）
/// 只校验顶层 JSON 类型并透传，不解释内容，也不做存在性/指纹/唯一性校验。
/// </para>
/// <para>
/// 父级规则：Parse 后各节点仍挂在原文档上；Write 每次 DeepClone 后再挂进新对象，
/// 禁止直接复用同一节点（否则抛 "node already has a parent"）。
/// </para>
/// </summary>
public static class WorkspaceDocumentJson
{
    public const string Format = "peakcan-workspace";

    private const int CurrentSchemaVersion = 1;

    /// <summary>解析工作区文档。结构/版本问题抛 <see cref="WorkspaceDocumentException"/>。</summary>
    public static WorkspaceDocument Parse(JsonObject envelope, string? originPath)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        if (envelope["format"] is not JsonValue formatValue
            || !formatValue.TryGetValue<string>(out var format)
            || format != Format)
        {
            throw new WorkspaceDocumentException(
                WorkspaceLoadError.Corrupt, $"format 必须是 {Format}");
        }

        var version = ReadInt(envelope, "schemaVersion");
        if (version > CurrentSchemaVersion)
        {
            throw new WorkspaceDocumentException(
                WorkspaceLoadError.NewerVersion,
                $"schemaVersion {version} 高于当前支持版本 {CurrentSchemaVersion}");
        }

        if (version < 1)
            throw new WorkspaceDocumentException(WorkspaceLoadError.Corrupt, "schemaVersion 必须 >= 1");

        var views = ParseViews(envelope);
        var dockTree = ParseDockTree(envelope);
        var preferences = ParsePreferences(envelope);
        var resources = ReadArrayOrEmpty(envelope, "resources");
        var sessionBindings = ReadArrayOrEmpty(envelope, "sessionBindings");
        var sharedEvidence = ReadObjectOrNull(envelope, "sharedEvidence");
        var timeCursor = ReadObjectOrNull(envelope, "timeCursor");
        var linkGroups = ReadArrayOrEmpty(envelope, "linkGroups");
        var followOptions = ReadObjectOrEmpty(envelope, "followOptions");

        return new WorkspaceDocument(
            version,
            ReadOptionalString(envelope, "name") ?? "",
            ReadOptionalString(envelope, "createdWith"),
            views,
            dockTree,
            preferences,
            resources,
            sessionBindings,
            sharedEvidence,
            timeCursor,
            linkGroups,
            followOptions,
            envelope,
            originPath);
    }

    /// <summary>写回文档：以 RawEnvelope 深拷贝为底，覆盖受管字段；不生成 <c>raw</c> 属性。</summary>
    public static JsonObject Write(WorkspaceDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        var envelope = document.RawEnvelope is null
            ? new JsonObject()
            : (JsonObject)document.RawEnvelope.DeepClone();

        envelope["format"] = Format;
        envelope["schemaVersion"] = document.SchemaVersion;
        envelope["name"] = document.Name;

        if (document.CreatedWith is null)
            envelope.Remove("createdWith");
        else
            envelope["createdWith"] = document.CreatedWith;

        envelope["views"] = new JsonArray(document.Views.Select(WriteView).ToArray());
        envelope["dockTree"] = WriteDockTree(document.DockTree);

        if (document.LayoutPreferences is null)
            envelope.Remove("layoutPreferences");
        else
            envelope["layoutPreferences"] = WritePreferences(document.LayoutPreferences);

        envelope["resources"] = CloneArray(document.Resources);
        envelope["sessionBindings"] = CloneArray(document.SessionBindings);
        envelope["sharedEvidence"] = document.SharedEvidence?.DeepClone();
        envelope["timeCursor"] = document.TimeCursor?.DeepClone();
        envelope["linkGroups"] = CloneArray(document.LinkGroups);
        envelope["followOptions"] = document.FollowOptions is null
            ? new JsonObject()
            : (JsonObject)document.FollowOptions.DeepClone();

        return envelope;
    }

    // ---------- views ----------

    private static IReadOnlyList<WorkspaceViewEntry> ParseViews(JsonObject envelope)
    {
        if (envelope["views"] is not JsonArray views)
            throw new WorkspaceDocumentException(WorkspaceLoadError.Corrupt, "views 必须是数组");

        var result = new List<WorkspaceViewEntry>(views.Count);
        foreach (var item in views)
        {
            if (item is not JsonObject entry)
            {
                throw new WorkspaceDocumentException(
                    WorkspaceLoadError.Corrupt, "views 每一项必须是对象");
            }

            var typeId = ReadRequiredString(entry, "type");
            var instanceId = ReadRequiredString(entry, "instance");
            var lifecycle = ReadRequiredString(entry, "lifecycle");
            if (lifecycle is not (WorkspaceLifecycle.Visible or WorkspaceLifecycle.Hidden))
            {
                throw new WorkspaceDocumentException(
                    WorkspaceLoadError.Corrupt,
                    $"views[].lifecycle '{lifecycle}' 必须是 {WorkspaceLifecycle.Visible}|{WorkspaceLifecycle.Hidden}");
            }

            // state 可缺省（写 {}）；存在时保留原始引用（任意 JSON），未知类型不解释其含义。
            var state = entry["state"] is { } stateNode ? stateNode : new JsonObject();
            result.Add(new WorkspaceViewEntry(typeId, instanceId, lifecycle, state, entry));
        }

        return result;
    }

    private static JsonObject WriteView(WorkspaceViewEntry entry)
    {
        var view = entry.Raw is JsonObject raw ? (JsonObject)raw.DeepClone() : new JsonObject();
        view["type"] = entry.TypeId;
        view["instance"] = entry.InstanceId;
        view["lifecycle"] = entry.Lifecycle;
        view["state"] = entry.State is null ? new JsonObject() : entry.State.DeepClone();
        return view;
    }

    // ---------- dockTree ----------

    private static WorkspaceDockTree ParseDockTree(JsonObject envelope)
    {
        if (envelope["dockTree"] is not JsonObject tree)
            throw new WorkspaceDocumentException(WorkspaceLoadError.Corrupt, "dockTree 必须是对象");

        JsonObject? root = tree["root"] switch
        {
            null => null,
            JsonObject node => node,
            _ => throw new WorkspaceDocumentException(
                WorkspaceLoadError.Corrupt, "dockTree.root 必须是对象或 null"),
        };

        string? activeViewInstanceId = null;
        if (tree.ContainsKey("activeViewInstanceId") && tree["activeViewInstanceId"] is { } activeNode)
        {
            if (activeNode is not JsonValue activeValue
                || !activeValue.TryGetValue<string>(out var activeId))
            {
                throw new WorkspaceDocumentException(
                    WorkspaceLoadError.Corrupt, "dockTree.activeViewInstanceId 必须是字符串或 null");
            }

            activeViewInstanceId = activeId;
        }

        var floatingWindows = new List<WorkspaceFloatingWindow>();
        if (tree.ContainsKey("floatingWindows"))
        {
            if (tree["floatingWindows"] is not JsonArray floating)
            {
                throw new WorkspaceDocumentException(
                    WorkspaceLoadError.Corrupt, "dockTree.floatingWindows 必须是数组");
            }

            foreach (var item in floating)
            {
                if (item is not JsonObject window)
                {
                    throw new WorkspaceDocumentException(
                        WorkspaceLoadError.Corrupt, "dockTree.floatingWindows 每一项必须是对象");
                }

                floatingWindows.Add(new WorkspaceFloatingWindow(
                    ReadRequiredDouble(window, "left"),
                    ReadRequiredDouble(window, "top"),
                    ReadRequiredDouble(window, "width"),
                    ReadRequiredDouble(window, "height"),
                    ReadRequiredObject(window, "layout"),
                    window));
            }
        }

        return new WorkspaceDockTree(root, activeViewInstanceId, floatingWindows, tree);
    }

    private static JsonObject WriteDockTree(WorkspaceDockTree tree)
    {
        var dockTree = tree.Raw is JsonObject raw ? (JsonObject)raw.DeepClone() : new JsonObject();

        // root 存的是原始节点；写回前经 DockNodeJson 规范化（未知节点原样深拷贝）。
        dockTree["root"] = tree.Root is null
            ? null
            : DockNodeJson.Write(DockNodeJson.Parse(tree.Root));
        dockTree["activeViewInstanceId"] = tree.ActiveViewInstanceId;
        dockTree["floatingWindows"] = new JsonArray(
            tree.FloatingWindows.Select(WriteFloatingWindow).ToArray());

        return dockTree;
    }

    private static JsonObject WriteFloatingWindow(WorkspaceFloatingWindow window)
    {
        var o = window.Raw is JsonObject raw ? (JsonObject)raw.DeepClone() : new JsonObject();
        o["left"] = window.Left;
        o["top"] = window.Top;
        o["width"] = window.Width;
        o["height"] = window.Height;
        o["layout"] = DockNodeJson.Write(DockNodeJson.Parse(window.Layout));
        return o;
    }

    // ---------- layoutPreferences ----------

    private static WorkspaceLayoutPreferences? ParsePreferences(JsonObject envelope)
    {
        if (!envelope.ContainsKey("layoutPreferences"))
            return null;

        if (envelope["layoutPreferences"] is not JsonObject preferences)
        {
            throw new WorkspaceDocumentException(
                WorkspaceLoadError.Corrupt, "layoutPreferences 必须是对象");
        }

        bool? compactTables = null;
        if (preferences.ContainsKey("compactTables"))
        {
            if (preferences["compactTables"] is not JsonValue compactValue
                || !compactValue.TryGetValue<bool>(out var compact))
            {
                throw new WorkspaceDocumentException(
                    WorkspaceLoadError.Corrupt, "layoutPreferences.compactTables 必须是 bool");
            }

            compactTables = compact;
        }

        return new WorkspaceLayoutPreferences(compactTables, preferences);
    }

    private static JsonObject WritePreferences(WorkspaceLayoutPreferences preferences)
    {
        var o = preferences.Raw is JsonObject raw ? (JsonObject)raw.DeepClone() : new JsonObject();
        if (preferences.CompactTables is { } compact)
            o["compactTables"] = compact;
        else
            o.Remove("compactTables");
        return o;
    }

    // ---------- 9b 保留区：只校验顶层类型，内容不解释 ----------

    private static JsonArray ReadArrayOrEmpty(JsonObject envelope, string name)
    {
        if (!envelope.ContainsKey(name))
            return new JsonArray();

        return envelope[name] as JsonArray
               ?? throw new WorkspaceDocumentException(
                   WorkspaceLoadError.Corrupt, $"{name} 必须是数组");
    }

    private static JsonObject ReadObjectOrEmpty(JsonObject envelope, string name)
    {
        if (!envelope.ContainsKey(name))
            return new JsonObject();

        return envelope[name] as JsonObject
               ?? throw new WorkspaceDocumentException(
                   WorkspaceLoadError.Corrupt, $"{name} 必须是对象");
    }

    /// <summary>可选对象：缺失或显式 null → null；其余类型 → Corrupt。</summary>
    private static JsonNode? ReadObjectOrNull(JsonObject envelope, string name)
    {
        if (!envelope.ContainsKey(name) || envelope[name] is null)
            return null;

        return envelope[name] as JsonObject
               ?? throw new WorkspaceDocumentException(
                   WorkspaceLoadError.Corrupt, $"{name} 必须是对象或 null");
    }

    private static JsonArray CloneArray(JsonArray source)
    {
        // 元素逐个深拷贝：它们仍挂在原文档上，不能直接复用。
        var clone = new JsonArray();
        foreach (var item in source)
            clone.Add(item?.DeepClone());
        return clone;
    }

    // ---------- 标量读取：类型错误一律 Corrupt ----------

    private static int ReadInt(JsonObject envelope, string name)
    {
        if (!envelope.ContainsKey(name)
            || envelope[name] is not JsonValue value
            || !value.TryGetValue<int>(out var number))
        {
            throw new WorkspaceDocumentException(
                WorkspaceLoadError.Corrupt, $"{name} 必须是整数");
        }

        return number;
    }

    private static string ReadRequiredString(JsonObject obj, string name)
    {
        if (obj[name] is not JsonValue value || !value.TryGetValue<string>(out var text))
            throw new WorkspaceDocumentException(WorkspaceLoadError.Corrupt, $"{name} 必须是字符串");

        return text;
    }

    /// <summary>可选字符串：缺失 → null；存在但不是字符串（含显式 null）→ Corrupt。</summary>
    private static string? ReadOptionalString(JsonObject obj, string name)
    {
        if (!obj.ContainsKey(name))
            return null;

        if (obj[name] is not JsonValue value || !value.TryGetValue<string>(out var text))
            throw new WorkspaceDocumentException(WorkspaceLoadError.Corrupt, $"{name} 必须是字符串");

        return text;
    }

    private static double ReadRequiredDouble(JsonObject obj, string name)
    {
        if (obj[name] is not JsonValue value || !value.TryGetValue<double>(out var number))
            throw new WorkspaceDocumentException(WorkspaceLoadError.Corrupt, $"{name} 必须是数字");

        return number;
    }

    private static JsonObject ReadRequiredObject(JsonObject obj, string name)
        => obj[name] as JsonObject
           ?? throw new WorkspaceDocumentException(
               WorkspaceLoadError.Corrupt, $"{name} 必须是对象");
}
