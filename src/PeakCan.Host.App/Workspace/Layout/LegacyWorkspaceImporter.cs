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

/// <summary>旧布局无法映射为工作区文档。只在输入结构/版本非法时抛出，不做静默降级。</summary>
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
    private const string ImportedDocumentName = "导入的布局";

    /// <summary>旧 window-state 键 → 单实例视图 id（8a 已退役的 TraceViewer 与 AppShell 不在映射内）。</summary>
    private static readonly (string WindowKey, string ViewInstanceId)[] WindowStateFloatingViews =
    [
        ("MultiFrame", "multiframe"),
        ("BenchPanel", "bench"),
    ];

    /// <summary>
    /// 把旧布局 JSON 映射为工作区文档。输入损坏或版本不符抛 <see cref="LegacyImportException"/>
    /// （<see cref="WorkspaceLoadError.Corrupt"/>），成功时返回文档与不阻断的告警。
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
        var model = ParseDockModel(layout);
        var typeById = ParseInstanceTypes(layout);

        var warnings = new List<string>();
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

        return new LegacyImportResult(document, warnings);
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

    private static DockModel ParseDockModel(JsonObject layout)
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
            throw Corrupt($"layout.dockLayout 无法解析：{ex.Message}");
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
