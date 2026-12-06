using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;

namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>
/// 旧布局导入上下文。目录、停靠区总宽与主/右栏标签顺序都由宿主提供——
/// 纯映射层不依赖 WPF ViewModel，也不猜测目录以外的视图。
/// </summary>
public sealed record LegacyImportContext(
    WorkspaceViewRegistry Registry,
    double TotalWidth,
    IReadOnlyDictionary<char, string> MainTabKeyToViewTypeId,
    IReadOnlyList<string> MainTabViewTypeIds,
    IReadOnlyList<string> RightTabViewTypeIds);

/// <summary>纯映射结果：文档可交给 Store 保存；Warnings 不阻断导入。</summary>
public sealed record LegacyImportResult(
    WorkspaceDocument Document, IReadOnlyList<string> Warnings);

/// <summary>
/// 旧布局无法映射为工作区文档。版本、顶层 JSON 结构或 instanceTypes 损坏时抛出；
/// `dockLayout` 严格解析失败不抛出——先尝试宽松归一化，仍不可读则降级为空停靠树并告警。
/// </summary>
public sealed class LegacyImportException : Exception
{
    public LegacyImportException(WorkspaceLoadError error, string message) : base(message)
        => Error = error;

    public WorkspaceLoadError Error { get; }
}

/// <summary>
/// `layout/v1` + `window-state/v1` → schema v1 工作区文档的纯映射（设计 §5.4）。
/// <para>
/// 本类只读输入字符串，不触碰文件系统——旧文件字节保护由导入服务（Task 13）负责。
/// 映射顺序固定：版本校验 → dockLayout → 实例映射 → 视图集合 → visibleMainTabs →
/// 选中项 → 右栏比例 → 偏好 → 浮动窗口组。顺序决定告警与隐藏语义，不得重排。
/// </para>
/// <para>
/// 文档不变量（设计 §3.4）在此落地：每个 visible 条目必须恰好出现在 root 或
/// floatingWindows 一次，hidden 条目不得出现。旧 `floating[]` 是逐视图几何，
/// 只能转成单视图浮动窗口组；MultiFrame/BenchPanel 键对应的视图会从停靠树移出再浮动。
/// </para>
/// </summary>
public static class LegacyWorkspaceImporter
{
    private const string LayoutVersion = "layout/v1";
    private const string WindowStateVersion = "window-state/v1";
    private const string MissingInstanceTypeWarning = "Import_InstanceTypeMissing:";
    private const string UnknownMainTabWarning = "Import_VisibleMainTabUnknown:";
    private const string RightPanelRatioUnresolvedWarning = "Import_RightPanelRatioUnresolved";
    private const string LegacyDockLayoutNormalizedWarning = "LegacyDockLayoutNormalized";
    private const string LegacyDockLayoutUnreadableWarning = "LegacyDockLayoutUnreadable";
    private const string ImportedDocumentName = "导入的布局";

    // 宽松归一化的比例边界：split ratio 必须在开区间 (0,1) 内，越界值夹到这里的哨兵。
    private const double MinDockSplitRatio = 0.001;
    private const double MaxDockSplitRatio = 0.999;

    /// <summary>旧 window-state 键 → 单实例视图 id（8a 已退役的 TraceViewer 与 AppShell 不在映射内）。</summary>
    private static readonly (string WindowKey, string ViewInstanceId)[] WindowStateFloatingViews =
    [
        // MultiFrame 已于 2026-12 合并进 send（不再生成浮动窗口）；旧 dockLayout
        // 里残留的 multiframe 实例由 WorkspaceDocumentNormalizer 统一收口。
        ("BenchPanel", "bench"),
    ];

    /// <summary>
    /// 把旧布局 JSON 映射为工作区文档。版本/结构损坏抛 <see cref="LegacyImportException"/>
    /// （<see cref="WorkspaceLoadError.Corrupt"/>）；`dockLayout` 严格解析失败时先尝试宽松
    /// 归一化，仍不可读则降级为空停靠树并记 <c>LegacyDockLayoutUnreadable</c> 告警，
    /// 不阻断整份导入。成功时返回文档与不阻断的告警。
    /// </summary>
    public static LegacyImportResult Import(
        string layoutJson, string windowStateJson, LegacyImportContext context)
    {
        ArgumentNullException.ThrowIfNull(layoutJson);
        ArgumentNullException.ThrowIfNull(windowStateJson);
        ArgumentNullException.ThrowIfNull(context);

        var layoutRoot = ParseRoot(layoutJson, "layout.json");
        RequireVersion(layoutRoot, LayoutVersion, "layout.json");
        var windowRoot = ParseRoot(windowStateJson, "window-state.json");
        RequireVersion(windowRoot, WindowStateVersion, "window-state.json");

        var layout = ReadObject(layoutRoot, "layout", "layout.json");
        var warnings = new List<string>();
        var model = ParseDockModel(layout, warnings);
        var typeById = ParseInstanceTypes(layout);

        var entries = BuildViewEntries(model, typeById, warnings);

        ApplyVisibleMainTabs(layout, model, entries, context, warnings);
        var activeViewInstanceId = ResolveActiveView(layout, model, entries, context);
        ApplyRightPanelRatio(layout, model, context, warnings);
        var compactTables = ReadBool(layout, "compactTables", fallback: false, "layout.json 的 layout");

        // 9b 保留区只写空值：导入不解释资源/会话绑定等语义（本批不实现 9b）。
        var document = new WorkspaceDocument(
            SchemaVersion: 1,
            Name: ImportedDocumentName,
            CreatedWith: null,
            Views: entries,
            DockTree: BuildDockTree(windowRoot, model, entries, activeViewInstanceId),
            LayoutPreferences: new WorkspaceLayoutPreferences(compactTables, null),
            Resources: new JsonArray(),
            SessionBindings: new JsonArray(),
            SharedEvidence: null,
            TimeCursor: null,
            LinkGroups: new JsonArray(),
            FollowOptions: new JsonObject(),
            RawEnvelope: null,
            OriginPath: null);

        // 退役视图 id（multiframe → send）在导入出口统一规范化：instanceTypes 与
        // dockLayout 两条来源都可能带旧 id，集中在一处收口，避免各自漏改。
        return new LegacyImportResult(WorkspaceDocumentNormalizer.NormalizeRetiredViewIds(document), warnings);
    }

    // ---------- 版本与结构 ----------

    private static JsonObject ParseRoot(string json, string fileName)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw Corrupt($"{fileName} 内容为空");

        try
        {
            return JsonNode.Parse(json) as JsonObject
                ?? throw Corrupt($"{fileName} 根节点必须是 JSON 对象");
        }
        catch (LegacyImportException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            throw Corrupt($"{fileName} 不是合法 JSON：{ex.Message}");
        }
    }

    private static void RequireVersion(JsonObject root, string expected, string fileName)
    {
        var version = ReadOptionalString(root, "version", fileName);
        if (!string.Equals(version, expected, StringComparison.Ordinal))
        {
            throw Corrupt(
                $"{fileName} 版本必须是 {expected}（实际：{version ?? "<缺失>"}）");
        }
    }

    private static DockModel ParseDockModel(JsonObject layout, List<string> warnings)
    {
        var dockLayout = ReadOptionalString(layout, "dockLayout", "layout.json 的 layout");
        if (string.IsNullOrWhiteSpace(dockLayout)) return new DockModel();

        try
        {
            return DockModel.Deserialize(dockLayout);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException
            or InvalidOperationException or FormatException)
        {
            // 严格解析失败：旧版本或手工编辑的 dockLayout 可能含退役 UI 容忍的
            // 非规范值。只在严格失败后尝试一次宽松归一化，成功时明确告警。
            if (TryNormalizeDockLayout(dockLayout, out var normalized)
                && TryDeserializeNormalized(normalized) is { } lenient)
            {
                warnings.Add(LegacyDockLayoutNormalizedWarning);
                return lenient;
            }

            // 归一化后仍不可读：不抛 Corrupt、也不静默丢内容——降级为空停靠树并
            // 明确告警。BuildViewEntries 会把所有实例标为 hidden，视图仍可从菜单
            // 打开，生成的文档必须是校验器可接受的合法空停靠树。
            warnings.Add(LegacyDockLayoutUnreadableWarning);
            return new DockModel();
        }
    }

    /// <summary>
    /// 宽松归一化：把严格解析失败的 dock JSON 修成 <see cref="DockModel.Deserialize"/>
    /// 可接受的形状。只覆盖旧版本/手工编辑可能出现的非规范值；返回 false 表示
    /// JSON 本身无法解析或没有任何可修正之处。
    /// </summary>
    private static bool TryNormalizeDockLayout(string json, out string normalizedJson)
    {
        normalizedJson = json;

        JsonObject? envelope;
        try
        {
            envelope = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            // 连 JSON 都不是：没有任何可归一化的结构，由调用方降级为不可读。
            return false;
        }

        if (envelope is null) return false;

        // 在深拷贝上重建节点：JsonNode 的一个节点只能有一个父节点，直接在原树上
        // 折叠 split / 重建 tabs 会抛 "node already has a parent"。
        var working = (JsonObject)envelope.DeepClone();
        var changed = false;

        if (working.TryGetPropertyValue("root", out var rootNode) && rootNode is not null)
        {
            if (rootNode is JsonObject rootObject)
            {
                var normalizedRoot = NormalizeDockNode(rootObject, out var rootChanged);
                if (rootChanged)
                {
                    changed = true;
                    working.Remove("root");
                    if (normalizedRoot is not null)
                        working["root"] = normalizedRoot;
                }
            }
            else
            {
                // root 必须是对象或 null；其它类型没有可恢复语义，丢弃整棵子树。
                working.Remove("root");
                changed = true;
            }
        }

        if (working.TryGetPropertyValue("floatingWindows", out var groupsNode)
            && groupsNode is JsonArray groups)
        {
            NormalizeFloatingWindowLayouts(groups, ref changed);
        }

        if (!changed) return false;

        normalizedJson = working.ToJsonString();
        return true;
    }

    /// <summary>浮动窗口组里的 layout 也是停靠节点树，必须与应用同一套归一化规则。</summary>
    private static void NormalizeFloatingWindowLayouts(JsonArray groups, ref bool changed)
    {
        for (var i = groups.Count - 1; i >= 0; i--)
        {
            if (groups[i] is not JsonObject group) continue;
            if (group["layout"] is not JsonObject layoutObject) continue;

            var normalizedLayout = NormalizeDockNode(layoutObject, out var layoutChanged);
            if (!layoutChanged) continue;

            changed = true;
            if (normalizedLayout is null)
                groups.RemoveAt(i);
            else
                group["layout"] = normalizedLayout;
        }
    }

    /// <summary>
    /// 归一化单个停靠节点。返回 null 表示该子树不可用、必须丢弃；
    /// <paramref name="changed"/> 为 true 时返回值已脱离原树，可直接挂到新父节点。
    /// </summary>
    private static JsonObject? NormalizeDockNode(JsonObject node, out bool changed)
    {
        changed = false;

        string? kind;
        var kindInferred = false;
        if (node.TryGetPropertyValue("kind", out var kindNode) && kindNode is not null)
        {
            // kind 不是字符串属于结构损坏，没有可无歧义恢复的语义。
            if (kindNode is not JsonValue kindValue
                || !kindValue.TryGetValue<string>(out var kindText))
            {
                changed = true;
                return null;
            }

            kind = kindText;
        }
        else
        {
            kind = InferDockKind(node);
            kindInferred = kind is not null;
        }

        if (kind is null)
        {
            changed = true;
            return null;
        }

        return kind switch
        {
            "leaf" => NormalizeDockLeaf(node, kindInferred, out changed),
            "split" => NormalizeDockSplit(node, kindInferred, out changed),
            "tabs" => NormalizeDockTabs(node, kindInferred, out changed),
            // 未知字符串 kind：旧文件里已退役的节点，整棵子树没有恢复语义。
            _ => DropDockSubtree(out changed),
        };
    }

    /// <summary>缺 kind 时按唯一字段族推断；字段互相矛盾或全缺时返回 null（不可无歧义恢复）。</summary>
    private static string? InferDockKind(JsonObject node)
    {
        var hasLeafField = node.ContainsKey("viewInstanceId");
        var hasTabsField = node.ContainsKey("viewInstanceIds");
        var hasSplitField = node.ContainsKey("first") || node.ContainsKey("second");

        var families = (hasLeafField ? 1 : 0) + (hasTabsField ? 1 : 0) + (hasSplitField ? 1 : 0);
        if (families != 1) return null;

        return hasLeafField ? "leaf" : hasTabsField ? "tabs" : "split";
    }

    private static JsonObject? DropDockSubtree(out bool changed)
    {
        changed = true;
        return null;
    }

    private static JsonObject? NormalizeDockLeaf(
        JsonObject node, bool kindInferred, out bool changed)
    {
        changed = kindInferred;
        if (node["viewInstanceId"] is not JsonValue idValue
            || !idValue.TryGetValue<string>(out var id)
            || string.IsNullOrEmpty(id))
        {
            changed = true;
            return null;
        }

        if (!changed) return node;

        var copy = (JsonObject)node.DeepClone();
        copy["kind"] = "leaf";
        return copy;
    }

    private static JsonObject? NormalizeDockSplit(
        JsonObject node, bool kindInferred, out bool changed)
    {
        changed = kindInferred;

        JsonObject? first = null;
        var firstChanged = false;
        if (node["first"] is JsonObject firstObject)
            first = NormalizeDockNode(firstObject, out firstChanged);

        JsonObject? second = null;
        var secondChanged = false;
        if (node["second"] is JsonObject secondObject)
            second = NormalizeDockNode(secondObject, out secondChanged);

        changed |= firstChanged || secondChanged;

        if (first is null && second is null)
        {
            changed = true;
            return null;
        }

        // 缺失/非法子节点：折叠到存活子树，避免整棵 dock 因一个坏分支不可读。
        if (first is null || second is null)
        {
            changed = true;
            // 存活节点可能仍挂在旧树上；深拷贝后再交给新父节点。
            var survivor = first ?? second!;
            return (JsonObject)survivor.DeepClone();
        }

        var orientation = ReadDockString(node, "orientation");
        var orientationValid = orientation is nameof(DockOrientation.Horizontal)
            or nameof(DockOrientation.Vertical);
        var ratioValid = TryReadDockRatio(node, out var ratio, out var ratioIsNumeric);

        if (!firstChanged && !secondChanged && orientationValid && ratioValid && !kindInferred)
            return node;

        changed = true;
        var copy = (JsonObject)node.DeepClone();
        copy["kind"] = "split";
        if (firstChanged) copy["first"] = first;
        if (secondChanged) copy["second"] = second;
        if (!orientationValid)
            copy["orientation"] = nameof(DockOrientation.Horizontal);
        if (!ratioValid)
            copy["ratio"] = NormalizeDockRatio(ratio, ratioIsNumeric);
        return copy;
    }

    private static JsonObject? NormalizeDockTabs(
        JsonObject node, bool kindInferred, out bool changed)
    {
        changed = kindInferred;

        var ids = new List<string>();
        if (node["viewInstanceIds"] is JsonArray idsArray)
        {
            foreach (var idNode in idsArray)
            {
                if (idNode is JsonValue idValue
                    && idValue.TryGetValue<string>(out var id)
                    && !string.IsNullOrEmpty(id))
                {
                    ids.Add(id);
                }
                else
                {
                    changed = true;
                }
            }
        }
        else
        {
            changed = true;
        }

        // 空 id 数组无法承载任何视图，按不可用子树丢弃。
        if (ids.Count == 0)
        {
            changed = true;
            return null;
        }

        var activeIndex = 0;
        if (node["activeIndex"] is JsonValue indexValue
            && indexValue.TryGetValue<int>(out var index))
        {
            activeIndex = Math.Clamp(index, 0, ids.Count - 1);
            if (activeIndex != index) changed = true;
        }
        else
        {
            changed = true;
        }

        if (!changed) return node;

        var copy = (JsonObject)node.DeepClone();
        copy["kind"] = "tabs";
        copy["viewInstanceIds"] = new JsonArray(ids.Select(id => (JsonNode)id).ToArray());
        copy["activeIndex"] = activeIndex;
        return copy;
    }

    private static string? ReadDockString(JsonObject node, string name)
        => node[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>只有有限且在开区间 (0,1) 内的 ratio 才无需归一化。</summary>
    private static bool TryReadDockRatio(JsonObject node, out double ratio, out bool isNumeric)
    {
        ratio = 0;
        isNumeric = false;
        if (node["ratio"] is not JsonValue value || !value.TryGetValue<double>(out var parsed))
            return false;

        isNumeric = double.IsFinite(parsed);
        ratio = parsed;
        return isNumeric && parsed > 0 && parsed < 1;
    }

    private static double NormalizeDockRatio(double ratio, bool isNumeric)
    {
        // 缺失/非数字/非有限值无法按边界夹取，取默认对半；显式越界值夹到开区间边界。
        if (!isNumeric) return 0.5;
        if (ratio <= 0) return MinDockSplitRatio;
        if (ratio >= 1) return MaxDockSplitRatio;
        return ratio;
    }

    private static DockModel? TryDeserializeNormalized(string json)
    {
        try
        {
            return DockModel.Deserialize(json);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException
            or InvalidOperationException or FormatException)
        {
            // 归一化后仍失败由调用方统一降级为 LegacyDockLayoutUnreadable，
            // 这里不重复告警、也不吞掉该结论。
            return null;
        }
    }

    private static Dictionary<string, string> ParseInstanceTypes(JsonObject layout)
    {
        var json = ReadOptionalString(layout, "instanceTypes", "layout.json 的 layout");

        IReadOnlyList<InstanceAllocation> rows;
        try
        {
            rows = InstanceTypeMap.Deserialize(json);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException
            or FormatException or NotSupportedException or NullReferenceException)
        {
            // "[null]" 这类数组元素会让映射器在构造 InstanceAllocation 时抛 NRE；
            // 边界只包住这一次反序列化调用，不吞其它 NRE。
            throw Corrupt($"layout.instanceTypes 无法解析：{ex.Message}");
        }

        // 实例 id 是不透明标识；空 id/type 无法生成合法文档条目，按损坏处理。
        var typeById = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.InstanceId)
                || string.IsNullOrWhiteSpace(row.ViewTypeId))
            {
                throw Corrupt("layout.instanceTypes 条目的 id/type 不能为空");
            }

            // 同一实例重复映射属于损坏数据：保留最后一条会掩盖矛盾。
            if (!typeById.TryAdd(row.InstanceId, row.ViewTypeId))
                throw Corrupt($"layout.instanceTypes 实例 '{row.InstanceId}' 重复");
        }

        return typeById;
    }

    // ---------- 视图集合 ----------

    private static List<WorkspaceViewEntry> BuildViewEntries(
        DockModel model, IReadOnlyDictionary<string, string> typeById, List<string> warnings)
    {
        var entries = new List<WorkspaceViewEntry>();
        var placed = new HashSet<string>(StringComparer.Ordinal);

        foreach (var instanceId in CollectPlacedIds(model))
        {
            // 缺映射不得用 id 猜 type：整节点移除（Close 会把空容器折叠掉）并告警。
            if (!typeById.TryGetValue(instanceId, out var typeId))
            {
                model.Close(instanceId);
                warnings.Add($"{MissingInstanceTypeWarning}{instanceId}");
                continue;
            }

            placed.Add(instanceId);
            entries.Add(new WorkspaceViewEntry(
                typeId, instanceId, WorkspaceLifecycle.Visible, new JsonObject(), null));
        }

        // 映射里有、树内没有的实例 = 用户隐藏的视图；按 id 排序保证结果稳定。
        foreach (var instanceId in typeById.Keys
                     .Where(id => !placed.Contains(id))
                     .OrderBy(id => id, StringComparer.Ordinal))
        {
            entries.Add(new WorkspaceViewEntry(
                typeById[instanceId], instanceId, WorkspaceLifecycle.Hidden, new JsonObject(), null));
        }

        return entries;
    }

    /// <summary>树内先序：root 深度优先，然后按旧 floating[] 顺序。快照避免边遍历边 Close。</summary>
    private static List<string> CollectPlacedIds(DockModel model)
    {
        var ids = WorkspaceDockLayoutBuilder.FlattenIds(model.Root).ToList();
        ids.AddRange(model.FloatingWindows.Select(f => f.ViewInstanceId));
        return ids;
    }

    // ---------- visibleMainTabs ----------

    private static void ApplyVisibleMainTabs(
        JsonObject layout,
        DockModel model,
        List<WorkspaceViewEntry> entries,
        LegacyImportContext context,
        List<string> warnings)
    {
        var keys = ReadOptionalString(layout, "visibleMainTabs", "layout.json 的 layout");
        if (string.IsNullOrEmpty(keys)) return;

        var wanted = new HashSet<char>(keys);
        foreach (var key in keys)
        {
            if (!context.MainTabKeyToViewTypeId.ContainsKey(key))
                warnings.Add($"{UnknownMainTabWarning}{key}");
        }

        // 旧 UI 语义：子集里的 key 全部未知时按“全部可见”处理；隐藏所有主视图会
        // 让工作区看起来像丢内容。未知 key 仍逐条告警，只是不据此隐藏任何视图。
        if (!keys.Any(context.MainTabKeyToViewTypeId.ContainsKey)) return;

        // 视图类型 → 旧标签 key（一个类型只应有一个 key，但不假设唯一）。
        var keysByType = new Dictionary<string, HashSet<char>>(StringComparer.Ordinal);
        foreach (var pair in context.MainTabKeyToViewTypeId)
        {
            if (!keysByType.TryGetValue(pair.Value, out var typeKeys))
                keysByType[pair.Value] = typeKeys = [];
            typeKeys.Add(pair.Key);
        }

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.Lifecycle != WorkspaceLifecycle.Visible) continue;

            // 只隐藏主区域视图；右栏/浮动视图不受 visibleMainTabs 影响。
            if (!IsCategory(context.Registry, entry.TypeId, WorkspaceDockLayoutBuilder.MainCategory))
                continue;

            // 没有旧 key 的视图无法用旧子集表达，保持可见——隐藏它会丢失新版本视图。
            if (!keysByType.TryGetValue(entry.TypeId, out var typeKeys)
                || typeKeys.Overlaps(wanted))
            {
                continue;
            }

            // 旧 floating[] 已是浮动视图（设计 §5.4：浮动/右栏不受 visibleMainTabs 影响）；
            // 它们随后会转成窗口组，不能因为旧主标签子集被移除。
            if (IsLegacyFloating(model, entry.InstanceId)) continue;

            model.Close(entry.InstanceId);
            entries[i] = entry with { Lifecycle = WorkspaceLifecycle.Hidden };
        }
    }

    // ---------- 选中项 ----------

    private static string? ResolveActiveView(
        JsonObject layout,
        DockModel model,
        List<WorkspaceViewEntry> entries,
        LegacyImportContext context)
    {
        var mainIndex = ReadInt(layout, "selectedMainTab", fallback: 0, "layout.json 的 layout");
        var rightIndex = ReadInt(layout, "selectedRightTab", fallback: 0, "layout.json 的 layout");

        // 主区域优先；只有它解析不到仍可见/已放置的条目时才退回右栏。
        return FindActiveCandidate(
                   context.MainTabViewTypeIds, mainIndex, model, entries)
               ?? FindActiveCandidate(
                   context.RightTabViewTypeIds, rightIndex, model, entries);    }

    private static string? FindActiveCandidate(
        IReadOnlyList<string> viewTypeIds,
        int index,
        DockModel model,
        List<WorkspaceViewEntry> entries)
    {
        if (index < 0 || index >= viewTypeIds.Count) return null;

        var viewTypeId = viewTypeIds[index];
        foreach (var entry in entries)
        {
            if (entry.Lifecycle != WorkspaceLifecycle.Visible) continue;
            if (!string.Equals(entry.TypeId, viewTypeId, StringComparison.Ordinal)) continue;
            if (IsPlaced(model, entry.InstanceId)) return entry.InstanceId;
        }

        return null;
    }

    private static bool IsPlaced(DockModel model, string instanceId)
        => WorkspaceDockLayoutBuilder.FlattenIds(model.Root)
               .Contains(instanceId, StringComparer.Ordinal)
           || IsLegacyFloating(model, instanceId);

    private static bool IsLegacyFloating(DockModel model, string instanceId)
        => model.FloatingWindows.Any(
            f => string.Equals(f.ViewInstanceId, instanceId, StringComparison.Ordinal));

    // ---------- 右栏比例 ----------

    private static void ApplyRightPanelRatio(
        JsonObject layout,
        DockModel model,
        LegacyImportContext context,
        List<string> warnings)
    {
        // 旧 dockLayout 的根分屏是权威：像素宽度只在根不是“主区域|右栏”时才兜底。
        if (LegacyLayoutMigration.TryGetRootRightPanelRatio(
                model.Root, context.Registry, out var rootRatio))
        {
            LegacyLayoutMigration.ApplyRightPanelRatio(model, context.Registry, rootRatio);
            return;
        }

        var rightPanelWidth = ReadDouble(
            layout, "rightPanelWidth", fallback: 0, "layout.json 的 layout");
        var ratio = LegacyLayoutMigration.RightPanelWidthToRatio(
            rightPanelWidth, context.TotalWidth);
        if (!LegacyLayoutMigration.ApplyRightPanelRatio(model, context.Registry, ratio))
            warnings.Add(RightPanelRatioUnresolvedWarning);
    }

    // ---------- 浮动窗口组 ----------

    private static WorkspaceDockTree BuildDockTree(
        JsonObject windowRoot,
        DockModel model,
        List<WorkspaceViewEntry> entries,
        string? activeViewInstanceId)
    {
        var windows = ReadObject(windowRoot, "windows", "window-state.json");
        var floatingWindows = new List<WorkspaceFloatingWindow>();

        foreach (var (windowKey, viewInstanceId) in WindowStateFloatingViews)
        {
            if (!windows.TryGetPropertyValue(windowKey, out var node) || node is null) continue;
            if (node is not JsonObject window)
                throw Corrupt($"window-state.json 的 windows.{windowKey} 必须是对象");

            if (!TryReadGeometry(window, out var left, out var top, out var width, out var height))
                continue;
            if (!WorkspaceFloatingGeometry.IsUsable(left, top, width, height)) continue;

            // window-state 几何是旧窗口的权威几何：视图若仍停靠或旧浮动，先移出，
            // 同一实例不得同时出现在停靠树与浮动窗口组（§5.1 实例唯一）。
            model.Close(viewInstanceId);
            PromoteToVisible(entries, viewInstanceId);
            floatingWindows.Add(new WorkspaceFloatingWindow(
                left, top, width, height,
                DockNodeJson.Write(new DockLeaf(viewInstanceId)), null));
        }

        // 旧 floating[] 是逐视图几何；文档只能表达为单视图窗口组。
        // 若丢弃，visible 条目会无处落地，重读校验将判 Corrupt。
        foreach (var floating in model.FloatingWindows)
        {
            floatingWindows.Add(new WorkspaceFloatingWindow(
                floating.Left, floating.Top, floating.Width, floating.Height,
                DockNodeJson.Write(new DockLeaf(floating.ViewInstanceId)), null));
        }

        return new WorkspaceDockTree(
            model.Root is null ? null : DockNodeJson.Write(model.Root),
            activeViewInstanceId,
            floatingWindows,
            Raw: null);
    }

    /// <summary>把窗口组对应的视图条目提升为 visible；缺失时按单实例约定补条目（id == type）。</summary>
    private static void PromoteToVisible(List<WorkspaceViewEntry> entries, string viewInstanceId)
    {
        var index = entries.FindIndex(
            e => string.Equals(e.InstanceId, viewInstanceId, StringComparison.Ordinal));
        if (index < 0)
        {
            entries.Add(new WorkspaceViewEntry(
                viewInstanceId, viewInstanceId, WorkspaceLifecycle.Visible, new JsonObject(), null));
            return;
        }

        if (entries[index].Lifecycle == WorkspaceLifecycle.Visible) return;
        entries[index] = entries[index] with { Lifecycle = WorkspaceLifecycle.Visible };
    }

    private static bool TryReadGeometry(
        JsonObject window, out double left, out double top, out double width, out double height)
    {
        left = top = width = height = 0;
        return TryReadDouble(window, "left", out left)
               && TryReadDouble(window, "top", out top)
               && TryReadDouble(window, "width", out width)
               && TryReadDouble(window, "height", out height);
    }

    private static bool TryReadDouble(JsonObject obj, string name, out double value)
    {
        value = 0;
        if (!obj.TryGetPropertyValue(name, out var node) || node is null) return false;
        return node is JsonValue jsonValue && jsonValue.TryGetValue<double>(out value);
    }

    // ---------- 读取辅助：缺省与损坏严格区分 ----------

    private static bool IsCategory(
        WorkspaceViewRegistry registry, string viewTypeId, string category)
        => registry.TryGet(viewTypeId, out var descriptor)
           && descriptor is not null
           && descriptor.Category == category;

    private static JsonObject ReadObject(JsonObject parent, string name, string context)
    {
        if (parent.TryGetPropertyValue(name, out var node) && node is JsonObject obj)
            return obj;

        throw Corrupt($"{context} 的 {name} 必须是对象");
    }

    private static string? ReadOptionalString(JsonObject parent, string name, string context)
    {
        if (!parent.TryGetPropertyValue(name, out var node) || node is null) return null;

        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        throw Corrupt($"{context} 的 {name} 必须是字符串");
    }

    private static int ReadInt(JsonObject parent, string name, int fallback, string context)
    {
        if (!parent.TryGetPropertyValue(name, out var node) || node is null) return fallback;

        if (node is JsonValue value && value.TryGetValue<int>(out var number)) return number;
        throw Corrupt($"{context} 的 {name} 必须是整数");
    }

    private static double ReadDouble(JsonObject parent, string name, double fallback, string context)
    {
        if (!parent.TryGetPropertyValue(name, out var node) || node is null) return fallback;

        if (node is JsonValue value && value.TryGetValue<double>(out var number)) return number;
        throw Corrupt($"{context} 的 {name} 必须是数字");
    }

    private static bool ReadBool(JsonObject parent, string name, bool fallback, string context)
    {
        if (!parent.TryGetPropertyValue(name, out var node) || node is null) return fallback;

        if (node is JsonValue value && value.TryGetValue<bool>(out var flag)) return flag;
        throw Corrupt($"{context} 的 {name} 必须是布尔值");
    }

    private static LegacyImportException Corrupt(string message)
        => new(WorkspaceLoadError.Corrupt, message);
}
