using System.IO;
using System.Text.Json.Nodes;

namespace PeakCan.Host.App.Workspace.Docking;

/// <summary>
/// 停靠树节点与 JSON 的互转。手写 <see cref="JsonNode"/> 映射（非 JsonSerializer 多态），
/// 以便未知字段与未知节点原样保留（ADR §8.3）。规则与 <see cref="DockModel"/> 的
/// 旧私有实现一致，并补充结构校验：
/// <list type="bullet">
/// <item>缺 <c>kind</c> 或 <c>kind</c> 非字符串是结构损坏（<see cref="InvalidDataException"/>），不当作未知节点；</item>
/// <item>只有未知字符串 <c>kind</c> 才返回 <see cref="UnknownDockNode"/>（由上层归 UnsupportedNode）；</item>
/// <item>split 的 <c>ratio</c> 必须在 (0,1) 内，tabs 的 <c>activeIndex</c> 必须落在 [0, count)。</item>
/// </list>
/// </summary>
public static class DockNodeJson
{
    /// <summary>解析单个节点对象。结构损坏抛 <see cref="InvalidDataException"/>。</summary>
    public static DockNode Parse(JsonObject obj)
    {
        ArgumentNullException.ThrowIfNull(obj);

        if (obj["kind"] is not { } kindNode)
            throw new InvalidDataException("dock node property 'kind' is required");

        // kind 类型错误（数字/对象等）属于结构损坏；只有未知字符串才是未知节点。
        var kind = ReadValue<string>(kindNode, "dock node property 'kind'");

        return kind switch
        {
            "leaf" => ParseLeaf(obj),
            "split" => ParseSplit(obj),
            "tabs" => ParseTabs(obj),
            _ => new UnknownDockNode(obj),
        };
    }

    /// <summary>把节点写回 JSON；已知节点以原始对象为底座覆盖受管字段，未知节点原样深拷贝。</summary>
    public static JsonObject Write(DockNode node)
    {
        ArgumentNullException.ThrowIfNull(node);

        return node switch
        {
            DockLeaf l => WithRaw(l.RawJson, o =>
            {
                o["kind"] = "leaf";
                o["viewInstanceId"] = l.ViewInstanceId;
            }),
            DockSplit s => WithRaw(s.RawJson, o =>
            {
                o["kind"] = "split";
                o["orientation"] = s.Orientation.ToString();
                o["ratio"] = s.Ratio;
                o["first"] = Write(s.First);
                o["second"] = Write(s.Second);
            }),
            DockTabs t => WithRaw(t.RawJson, o =>
            {
                o["kind"] = "tabs";
                o["viewInstanceIds"] = new JsonArray(t.ViewInstanceIds.Select(i => (JsonNode)i).ToArray());
                o["activeIndex"] = t.ActiveIndex;
            }),
            UnknownDockNode u => (JsonObject)u.Raw.DeepClone(),
            _ => throw new InvalidOperationException($"unhandled dock node kind {node.GetType().Name}"),
        };
    }

    private static DockLeaf ParseLeaf(JsonObject obj)
        => new(ReadRequired<string>(obj, "viewInstanceId")) { RawJson = obj };

    private static DockSplit ParseSplit(JsonObject obj)
    {
        var orientationText = ReadRequired<string>(obj, "orientation");
        var orientation = orientationText switch
        {
            nameof(DockOrientation.Horizontal) => DockOrientation.Horizontal,
            nameof(DockOrientation.Vertical) => DockOrientation.Vertical,
            _ => throw new InvalidDataException(
                $"dock split orientation '{orientationText}' is not supported"),
        };

        var ratio = ReadRequired<double>(obj, "ratio");
        // 非有限值与越界比例都不是合法布局；0/1 会让一侧完全消失。
        if (!double.IsFinite(ratio) || ratio <= 0 || ratio >= 1)
            throw new InvalidDataException(
                $"dock split ratio must be a finite number between 0 and 1 (exclusive), got {ratio}");

        return new DockSplit(
            orientation,
            ratio,
            Parse(ReadRequiredObject(obj, "first")),
            Parse(ReadRequiredObject(obj, "second")))
        { RawJson = obj };
    }

    private static DockTabs ParseTabs(JsonObject obj)
    {
        if (obj["viewInstanceIds"] is not JsonArray ids)
            throw new InvalidDataException("dock tabs property 'viewInstanceIds' must be an array");

        var viewInstanceIds = new List<string>(ids.Count);
        foreach (var id in ids)
        {
            var text = ReadValue<string>(id, "dock tabs 'viewInstanceIds' entry");
            if (string.IsNullOrEmpty(text))
                throw new InvalidDataException(
                    "dock tabs 'viewInstanceIds' entries must not be empty");
            viewInstanceIds.Add(text);
        }

        if (viewInstanceIds.Count == 0)
            throw new InvalidDataException(
                "dock tabs property 'viewInstanceIds' must not be an empty array");

        var activeIndex = ReadRequired<int>(obj, "activeIndex");
        if (activeIndex < 0 || activeIndex >= viewInstanceIds.Count)
            throw new InvalidDataException(
                $"dock tabs activeIndex {activeIndex} is out of range [0, {viewInstanceIds.Count})");

        return new DockTabs(viewInstanceIds, activeIndex) { RawJson = obj };
    }

    private static JsonObject ReadRequiredObject(JsonObject obj, string name)
        => obj[name] as JsonObject
           ?? throw new InvalidDataException($"dock split property '{name}' must be an object");

    /// <summary>以 <paramref name="raw"/> 为底深拷贝，应用受管字段的当前值；raw 为 null 时新建对象。</summary>
    private static JsonObject WithRaw(JsonObject? raw, Action<JsonObject> write)
    {
        // DeepClone 是硬要求：raw 仍挂在原始文档上，直接挂进新对象会抛 "node already has a parent"。
        var o = raw is null ? new JsonObject() : (JsonObject)raw.DeepClone();
        write(o);
        return o;
    }

    private static T ReadRequired<T>(JsonObject obj, string name) where T : notnull
        => ReadValue<T>(obj[name], $"dock object property '{name}'");

    /// <summary>读取必填标量；缺失或类型不符统一抛 <see cref="InvalidDataException"/>，不泄漏 NRE。</summary>
    private static T ReadValue<T>(JsonNode? node, string context) where T : notnull
    {
        if (node is null)
            throw new InvalidDataException($"{context} is required");

        try
        {
            return node.GetValue<T>();
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException($"{context} is not a valid {typeof(T).Name}", ex);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException($"{context} is not a valid {typeof(T).Name}", ex);
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException($"{context} is out of range for {typeof(T).Name}", ex);
        }
    }
}
