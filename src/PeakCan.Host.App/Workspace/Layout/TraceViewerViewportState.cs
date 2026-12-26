using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json.Nodes;
using PeakCan.HIL.Core;

namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>
/// TraceViewer 中被绘制 series 的稳定身份（spec §4.1）。
/// 只允许持久化身份参与：运行时 source id、effectiveKey 都是运行时 GUID/派生值，
/// 一旦写入文档，下次启动就无法关联回源。
/// </summary>
public sealed record TraceViewerPlottedSeriesKey(
    string PersistedSourceId, string MessageName, string CanIdHex, string SignalName,
    ChannelId? Channel = null)
{
    /// <summary>稳定身份的规范串（用单元分隔符 \u001f 连接），仅用于字典/集合比较。</summary>
    public string StableKey => string.Join('\u001f',
        PersistedSourceId, MessageName, CanIdHex, SignalName,
        Channel is { } channel ? channel.Handle.ToString(CultureInfo.InvariantCulture) : "");
}

/// <summary>单个 series 的已保存 viewport：X 轴范围与 focus/collapse 标志。</summary>
public sealed record TraceViewerViewportEntry(
    TraceViewerPlottedSeriesKey Key,
    double XMin, double XMax, bool IsFocused, bool IsCollapsed);

/// <summary>
/// 一次捕获得到的 live viewport（spec §4.7 三路合并的 live 侧）。
/// <paramref name="PersistedSourceId"/> 为 null 表示无法解析持久身份：
/// 该 live 项既不能更新原文，也不能作为新项写入（运行时 GUID 永不下盘）。
/// </summary>
public sealed record TraceViewerLiveViewport(
    TraceViewerPlottedSeriesKey? Key, string? PersistedSourceId,
    double? XMin, double? XMax, bool IsFocused, bool IsCollapsed);

/// <summary>
/// TraceViewer view state 中的 viewport 已知字段（spec §4.1）：
/// <c>plottedSeries</c> 与 <c>viewports</c> 的解析结果与告警。纯逻辑，不依赖 UI。
/// </summary>
public sealed record TraceViewerViewportState(
    IReadOnlyList<TraceViewerPlottedSeriesKey> PlottedSeries,
    IReadOnlyList<TraceViewerViewportEntry> Viewports,
    IReadOnlyList<string> Warnings)
{
    private const string Unrecognized = "ViewportEntryUnrecognized";
    private const string Duplicate = "ViewportDuplicateIdentity";

    /// <summary>
    /// 解析已知字段。未识别的条目跳过并记 warning，但原文仍由调用方持有的文档保留，
    /// 下次保存会原样写回（spec §4.1）。
    /// </summary>
    public static TraceViewerViewportState Parse(JsonNode state)
    {
        var series = new List<TraceViewerPlottedSeriesKey>();
        var viewports = new List<TraceViewerViewportEntry>();
        var warnings = new List<string>();

        // Ruling P6a：两个数组各自判重。同一稳定身份的 series 与 viewport 描述的是
        // 同一条曲线的两种信息（谁被绘制 / 轴在哪），必须都能解析，不能互相排除。
        var seriesSeen = new HashSet<string>(StringComparer.Ordinal);
        var viewportSeen = new HashSet<string>(StringComparer.Ordinal);

        if (state is JsonObject root)
        {
            if (root["plottedSeries"] is JsonArray plotted)
            {
                foreach (var node in plotted)
                {
                    if (TryReadKey(node, out var key))
                    {
                        if (seriesSeen.Add(key.StableKey))
                            series.Add(key);
                        else
                            warnings.Add(Duplicate);
                    }
                    else
                    {
                        warnings.Add(Unrecognized);
                    }
                }
            }

            if (root["viewports"] is JsonArray savedViewports)
            {
                foreach (var node in savedViewports)
                {
                    if (TryReadViewport(node, out var entry))
                    {
                        if (viewportSeen.Add(entry.Key.StableKey))
                            viewports.Add(entry);
                        else
                            warnings.Add(Duplicate);
                    }
                    else
                    {
                        warnings.Add(Unrecognized);
                    }
                }
            }
        }

        return new TraceViewerViewportState(series, viewports, warnings);
    }

    /// <summary>
    /// 以 originalState 深拷贝为底座做三路合并（spec §4.7）：命中项更新已知字段并保留
    /// 未知字段；无对应 original 的 live 项追加；只有用户真实 Remove/Unplot 的项才删除。
    /// </summary>
    public static JsonNode Merge(
        JsonNode originalState,
        IReadOnlyList<TraceViewerLiveViewport> live,
        IReadOnlySet<string> unresolvedPersistedSourceIds,
        IReadOnlySet<string> userRemovedStableKeys)
    {
        ArgumentNullException.ThrowIfNull(originalState);
        ArgumentNullException.ThrowIfNull(live);
        ArgumentNullException.ThrowIfNull(unresolvedPersistedSourceIds);
        ArgumentNullException.ThrowIfNull(userRemovedStableKeys);

        var root = originalState.DeepClone().AsObject();

        // 只有身份可确定且源已解析的 live 项才参与合并；
        // unresolved 项即使出现在 live 里也必须保留 original 原文（spec §4.7）。
        var liveByKey = new Dictionary<string, TraceViewerLiveViewport>(StringComparer.Ordinal);
        foreach (var item in live)
        {
            if (item.PersistedSourceId is not { } persistedSourceId || item.Key is not { } key)
                continue;
            if (unresolvedPersistedSourceIds.Contains(persistedSourceId))
                continue;

            liveByKey.TryAdd(key.StableKey, item);
        }

        var seriesOut = new JsonArray();
        var seriesConsumed = new HashSet<string>(StringComparer.Ordinal);
        var seriesRemovedConsumed = new HashSet<string>(StringComparer.Ordinal);
        if (root["plottedSeries"] is JsonArray originalSeries)
        {
            foreach (var node in originalSeries)
            {
                var key = ReadKeyOrNull(node);
                if (key is null)
                {
                    // 未识别条目原样保留：宁可下次重试，不可静默丢弃。
                    seriesOut.Add(node?.DeepClone());
                    continue;
                }

                if (!seriesConsumed.Contains(key.StableKey)
                    && liveByKey.TryGetValue(key.StableKey, out var item))
                {
                    seriesConsumed.Add(key.StableKey);
                    var merged = CloneObject(node);
                    WriteIdentity(merged, item.Key!, item.PersistedSourceId!);
                    seriesOut.Add(merged);
                }
                else if (!seriesRemovedConsumed.Contains(key.StableKey)
                         && userRemovedStableKeys.Contains(key.StableKey)
                         && !unresolvedPersistedSourceIds.Contains(key.PersistedSourceId))
                {
                    // 只有 codec 记录了真实用户 Unplot/Remove 才到这里；
                    // 同一 StableKey 有重复时只删首项，其余项按 original 保留（spec §4.1）。
                    seriesRemovedConsumed.Add(key.StableKey);
                }
                else
                {
                    seriesOut.Add(node?.DeepClone());
                }
            }
        }

        foreach (var item in live)
        {
            if (item.PersistedSourceId is not { } persistedSourceId || item.Key is not { } key)
                continue;
            if (unresolvedPersistedSourceIds.Contains(persistedSourceId))
                continue;
            if (seriesConsumed.Contains(key.StableKey))
                continue;

            var added = new JsonObject();
            WriteIdentity(added, key, persistedSourceId);
            seriesOut.Add(added);
        }

        var viewportsOut = new JsonArray();
        var viewportConsumed = new HashSet<string>(StringComparer.Ordinal);
        var viewportRemovedConsumed = new HashSet<string>(StringComparer.Ordinal);
        if (root["viewports"] is JsonArray originalViewports)
        {
            foreach (var node in originalViewports)
            {
                var key = ReadKeyOrNull(node);
                if (key is null)
                {
                    viewportsOut.Add(node?.DeepClone());
                    continue;
                }

                if (!viewportConsumed.Contains(key.StableKey)
                    && liveByKey.TryGetValue(key.StableKey, out var item))
                {
                    viewportConsumed.Add(key.StableKey);
                    var merged = CloneObject(node);
                    WriteIdentity(merged, item.Key!, item.PersistedSourceId!);
                    if (item.XMin is { } xMin && item.XMax is { } xMax
                        && double.IsFinite(xMin) && double.IsFinite(xMax))
                    {
                        merged["xMin"] = xMin;
                        merged["xMax"] = xMax;
                        merged["isFocused"] = item.IsFocused;
                        merged["isCollapsed"] = item.IsCollapsed;
                    }
                    viewportsOut.Add(merged);
                }
                else if (!viewportRemovedConsumed.Contains(key.StableKey)
                         && userRemovedStableKeys.Contains(key.StableKey)
                         && !unresolvedPersistedSourceIds.Contains(key.PersistedSourceId))
                {
                    viewportRemovedConsumed.Add(key.StableKey);
                }
                else
                {
                    viewportsOut.Add(node?.DeepClone());
                }
            }
        }

        foreach (var item in live)
        {
            if (item.PersistedSourceId is not { } persistedSourceId || item.Key is not { } key)
                continue;
            if (item.XMin is not { } xMin || item.XMax is not { } xMax)
                continue;
            if (!double.IsFinite(xMin) || !double.IsFinite(xMax))
                continue;
            if (unresolvedPersistedSourceIds.Contains(persistedSourceId))
                continue;

            // Ruling P6b：判断“已匹配”必须用 viewport 自己的集合。series 命中只说明
            // plottedSeries 已合并，不代表 original 里已有 viewport 条目。
            if (viewportConsumed.Contains(key.StableKey))
                continue;

            var added = new JsonObject();
            WriteIdentity(added, key, persistedSourceId);
            added["xMin"] = xMin;
            added["xMax"] = xMax;
            added["isFocused"] = item.IsFocused;
            added["isCollapsed"] = item.IsCollapsed;
            viewportsOut.Add(added);
        }

        root["plottedSeries"] = seriesOut;
        root["viewports"] = viewportsOut;
        return root;
    }

    /// <summary>UseAsNew：把两个数组里的旧 persisted id 改写为新 id，其余字段原样保留。</summary>
    public static JsonNode Remap(
        JsonNode state, IReadOnlyDictionary<string, string> remap)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(remap);

        var root = state.DeepClone().AsObject();
        RemapArray(root["plottedSeries"] as JsonArray, remap);
        RemapArray(root["viewports"] as JsonArray, remap);
        return root;
    }

    private static void RemapArray(JsonArray? array, IReadOnlyDictionary<string, string> remap)
    {
        if (array is null)
            return;

        foreach (var node in array)
        {
            if (node is not JsonObject obj)
                continue;
            if (obj["persistedSourceId"] is JsonValue value
                && value.TryGetValue<string>(out var id)
                && id is not null
                && remap.TryGetValue(id, out var updated))
            {
                obj["persistedSourceId"] = updated;
            }
        }
    }

    /// <summary>
    /// 读取四元组稳定身份。任何已知字段形状不符都视为未识别条目。
    /// 口径见 spec §4.1：persistedSourceId 以 <c>src:</c> 开头；messageName 可为空
    /// 但字段必须存在；canIdHex 是 <c>0x</c> + 3/8 位十六进制；signalName 非空。
    /// </summary>
    private static bool TryReadKey(
        JsonNode? node,
        [NotNullWhen(true)] out TraceViewerPlottedSeriesKey? key)
    {
        key = null;

        if (node is not JsonObject obj)
            return false;

        if (!TryReadString(obj, "persistedSourceId", out var persistedSourceId)
            || !persistedSourceId.StartsWith("src:", StringComparison.Ordinal)
            || !TryReadString(obj, "messageName", out var messageName)
            || !TryReadString(obj, "canIdHex", out var canIdHex)
            || !IsValidCanIdHex(canIdHex)
            || !TryReadString(obj, "signalName", out var signalName)
            || signalName.Length == 0
            || !TryReadOptionalChannel(obj, out var channel))
        {
            return false;
        }

        key = new TraceViewerPlottedSeriesKey(
            persistedSourceId, messageName, canIdHex, signalName, channel);
        return true;
    }

    /// <summary>viewport 条目在四元组之外还要求 <c>xMin/xMax</c> 是有限 double。</summary>
    private static bool TryReadViewport(
        JsonNode? node,
        [NotNullWhen(true)] out TraceViewerViewportEntry? entry)
    {
        entry = null;
        if (!TryReadKey(node, out var key) || node is not JsonObject obj)
            return false;

        if (!TryReadFiniteDouble(obj, "xMin", out var xMin)
            || !TryReadFiniteDouble(obj, "xMax", out var xMax)
            || !TryReadOptionalBool(obj, "isFocused", out var isFocused)
            || !TryReadOptionalBool(obj, "isCollapsed", out var isCollapsed))
        {
            return false;
        }

        entry = new TraceViewerViewportEntry(key, xMin, xMax, isFocused, isCollapsed);
        return true;
    }

    private static TraceViewerPlottedSeriesKey? ReadKeyOrNull(JsonNode? node)
        => TryReadKey(node, out var key) ? key : null;

    /// <summary>可选 <c>channel</c>：缺省/null = 旧布局（聚合）；存在时必须为 0..65535。</summary>
    private static bool TryReadOptionalChannel(JsonObject obj, out ChannelId? channel)
    {
        channel = null;
        if (!obj.TryGetPropertyValue("channel", out var node) || node is null)
            return true;
        if (node is not JsonValue value
            || !value.TryGetValue<int>(out var handle)
            || handle is < 0 or > 65535)
        {
            return false;
        }
        channel = new ChannelId((ushort)handle);
        return true;
    }

    private static bool TryReadString(JsonObject obj, string name, out string value)
    {
        value = "";
        if (!obj.TryGetPropertyValue(name, out var node) || node is not JsonValue jsonValue)
            return false;
        if (!jsonValue.TryGetValue<string>(out var text) || text is null)
            return false;

        value = text;
        return true;
    }

    private static bool TryReadFiniteDouble(JsonObject obj, string name, out double value)
    {
        value = 0;
        if (!obj.TryGetPropertyValue(name, out var node) || node is not JsonValue jsonValue)
            return false;
        if (!jsonValue.TryGetValue<double>(out var number) || !double.IsFinite(number))
            return false;

        value = number;
        return true;
    }

    /// <summary>可选布尔字段：缺省按 false；字段存在但类型不对则整条视为未识别。</summary>
    private static bool TryReadOptionalBool(JsonObject obj, string name, out bool value)
    {
        value = false;
        if (!obj.TryGetPropertyValue(name, out var node))
            return true;
        if (node is not JsonValue jsonValue)
            return false;

        return jsonValue.TryGetValue<bool>(out value);
    }

    /// <summary>canIdHex 口径：小写 <c>0x</c> 前缀 + 3 位（标准帧）或 8 位（扩展帧）十六进制。</summary>
    private static bool IsValidCanIdHex(string canIdHex)
    {
        if (canIdHex.Length != 5 && canIdHex.Length != 10)
            return false;
        if (canIdHex[0] != '0' || canIdHex[1] != 'x')
            return false;

        for (var i = 2; i < canIdHex.Length; i++)
        {
            if (!char.IsAsciiHexDigit(canIdHex[i]))
                return false;
        }

        return true;
    }

    private static JsonObject CloneObject(JsonNode? node)
        => node is JsonObject obj ? (JsonObject)obj.DeepClone() : new JsonObject();

    /// <summary>写入四元组已知字段；persistedSourceId 以 live 侧的解析结果为准。</summary>
    private static void WriteIdentity(
        JsonObject target,
        TraceViewerPlottedSeriesKey key,
        string persistedSourceId)
    {
        target["persistedSourceId"] = persistedSourceId;
        target["messageName"] = key.MessageName;
        target["canIdHex"] = key.CanIdHex;
        target["signalName"] = key.SignalName;
        if (key.Channel is { } channel)
            target["channel"] = (int)channel.Handle;
        else
            target.Remove("channel");
    }
}
