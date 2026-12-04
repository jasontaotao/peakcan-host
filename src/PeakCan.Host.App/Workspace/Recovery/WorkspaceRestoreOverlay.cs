using System.Text.Json.Nodes;
using PeakCan.Host.App.Workspace.Layout;

namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>
/// 部分恢复的保存投影（spec §6）：以原始文档为底座，按 key 用 Live 项覆盖；
/// 未恢复项保持 Original，绝不把默认值写成 live。
/// </summary>
internal sealed class WorkspaceRestoreOverlay
{
    private readonly Dictionary<string, JsonNode> _original = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonNode> _live = new(StringComparer.Ordinal);

    public bool HasEntries => _original.Count > 0 || _live.Count > 0;

    /// <summary>
    /// 捕获原始底座。已恢复项（本次 open 的 staging 成功结果）不进入 Original：
    /// 它们归 live 投影所有，用户移除后必须从保存结果消失；只有未恢复/跳过项
    /// 才需要按原始引用保留（spec §6）。
    /// </summary>
    public void CaptureOriginal(
        WorkspaceResourceParseResult parsed,
        IReadOnlySet<string>? restoredResourceIds = null,
        IReadOnlySet<string>? restoredBindingKeys = null)
    {
        ArgumentNullException.ThrowIfNull(parsed);
        foreach (var resource in parsed.Resources)
        {
            if (restoredResourceIds?.Contains(resource.Id) == true) continue;
            _original["resource:" + resource.Id] = resource.Raw.DeepClone();
        }

        foreach (var binding in parsed.Bindings)
        {
            if (restoredBindingKeys?.Contains(binding.Key) == true) continue;
            _original[binding.Key] = binding.Raw.DeepClone();
        }
    }

    public void MarkLive(string key, JsonNode node)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(node);
        _live[key] = node.DeepClone();
    }

    /// <summary>
    /// 迁移改变 binding 稳定 id 后重映射 overlay 键（Original 与 Live 都是）。
    /// UseAsNew 之后旧 key 的 Original 必须跟随新身份，否则保存会补回一个
    /// 指向已跳过资源的悬空 binding。
    /// </summary>
    public void RemapBindingKeys(IReadOnlyDictionary<string, string> oldToNew)
    {
        ArgumentNullException.ThrowIfNull(oldToNew);
        foreach (var (oldKey, newKey) in oldToNew)
        {
            if (string.Equals(oldKey, newKey, StringComparison.Ordinal)) continue;
            if (_original.Remove(oldKey, out var original)) _original[newKey] = original;
            if (_live.Remove(oldKey, out var live)) _live[newKey] = live;
        }
    }

    public JsonArray ApplyBindingsCore(JsonArray original)
    {
        var result = new JsonArray();
        foreach (var item in original)
        {
            if (item is not JsonObject obj)
            {
                result.Add(item?.DeepClone());
                continue;
            }

            var key = BindingKey(obj);
            if (key is not null && _live.TryGetValue(key, out var live))
                result.Add(live.DeepClone());
            else if (key is not null && _original.TryGetValue(key, out var originalNode))
                result.Add(originalNode.DeepClone());
            else
                result.Add(obj.DeepClone());
        }

        foreach (var (key, node) in _live)
        {
            if (!key.StartsWith("binding:", StringComparison.Ordinal)) continue;
            if (result.Any(item => item is JsonObject o && BindingKey(o) == key)) continue;
            result.Add(node.DeepClone());
        }

        // 未恢复项：projection 不会生成它们，必须从原始底座补回，绝不能静默丢弃。
        foreach (var (key, node) in _original)
        {
            if (!key.StartsWith("binding:", StringComparison.Ordinal)) continue;
            if (result.Any(item => item is JsonObject o && BindingKey(o) == key)) continue;
            result.Add(node.DeepClone());
        }
        return result;
    }

    public JsonArray ApplyResourcesCore(JsonArray original)
    {
        var result = new JsonArray();
        foreach (var item in original)
        {
            var id = (item as JsonObject)?["id"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            var key = id is null ? null : "resource:" + id;
            if (key is not null && _live.TryGetValue(key, out var live))
                result.Add(live.DeepClone());
            else if (key is not null && _original.TryGetValue(key, out var originalNode))
                result.Add(originalNode.DeepClone());
            else
                result.Add(item?.DeepClone());
        }

        foreach (var (key, node) in _live)
        {
            if (!key.StartsWith("resource:", StringComparison.Ordinal)) continue;
            var id = key["resource:".Length..];
            if (result.Any(item => (item as JsonObject)?["id"] is JsonValue v
                    && v.TryGetValue<string>(out var s) && s == id)) continue;
            result.Add(node.DeepClone());
        }

        // 未恢复项：projection 不会生成它们，必须从原始底座补回。
        foreach (var (key, node) in _original)
        {
            if (!key.StartsWith("resource:", StringComparison.Ordinal)) continue;
            var id = key["resource:".Length..];
            if (result.Any(item => (item as JsonObject)?["id"] is JsonValue v
                    && v.TryGetValue<string>(out var s) && s == id)) continue;
            result.Add(node.DeepClone());
        }
        return result;
    }

    public void Clear()
    {
        _original.Clear();
        _live.Clear();
    }

    private static string? BindingKey(JsonObject obj)
    {
        var domain = obj["sourceDomain"] is JsonValue d && d.TryGetValue<string>(out var ds) ? ds : null;
        var id = obj["persistedSourceId"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        return domain is null || id is null ? null : $"binding:{domain}:{id}";
    }
}
