using System.IO;
using System.Text.Json.Nodes;
using PeakCan.Host.App.Workspace.Layout;

namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>工作区资源类型。未知 kind 保留为 <see cref="Unknown"/>，不拒绝整份文档。</summary>
public enum WorkspaceResourceKind { Dbc, Odx, A2l, Asc, Blf, Mf4, Tmtrace, ParameterSet, BenchCards, Unknown }

/// <summary>会话绑定的源域。未知域保留为 <see cref="Unknown"/>，按 unresolved 处理。</summary>
public enum WorkspaceSourceDomain { TraceLive, TraceViewer, Replay, UdsOffline, Signal, Unknown }

/// <summary>
/// resources[] 的类型化视图。<see cref="Raw"/> 是原始条目（合并底座）：
/// ToJson 以它深拷贝为底，只覆盖已知字段，未知字段原样写回。
/// </summary>
public sealed record WorkspaceResourceEntry(
    string Id, WorkspaceResourceKind Kind, string RawKind, string Path, string PathKind,
    string? Fingerprint, string? Role, IReadOnlyList<string> OwnerViews, JsonObject Raw)
{
    public JsonObject ToJson()
    {
        var json = (JsonObject)Raw.DeepClone();
        json["id"] = Id;
        json["kind"] = RawKind;
        if (!string.IsNullOrEmpty(Path)) json["path"] = Path;
        json["pathKind"] = PathKind;
        if (Fingerprint is null) json.Remove("fingerprint");
        else json["fingerprint"] = Fingerprint;
        if (Role is null) json.Remove("role"); else json["role"] = Role;
        json["ownerViews"] = new JsonArray(OwnerViews.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray());
        return json;
    }
}

/// <summary>
/// sessionBindings[] 的类型化视图。<see cref="Key"/> 由域 + 稳定源 id 组成，
/// 是恢复匹配的稳定身份；<see cref="Raw"/> 是原始条目（合并底座）。
/// </summary>
public sealed record WorkspaceSessionBinding(
    string? ResourceId, string ViewInstance, WorkspaceSourceDomain Domain, string RawDomain,
    string PersistedSourceId, string? BundleSourceId, string? SourceFingerprint,
    int? SourceIndexHint, string? SignalKey, string? DisplayName, string? Role, JsonObject Raw)
{
    public string Key => $"binding:{RawDomain}:{PersistedSourceId}";

    public JsonObject ToJson()
    {
        var json = (JsonObject)Raw.DeepClone();
        if (ResourceId is null) json.Remove("resourceId"); else json["resourceId"] = ResourceId;
        json["viewInstance"] = ViewInstance;
        json["sourceDomain"] = RawDomain;
        json["persistedSourceId"] = PersistedSourceId;
        if (BundleSourceId is null) json.Remove("bundleSourceId"); else json["bundleSourceId"] = BundleSourceId;
        if (SourceFingerprint is null) json.Remove("sourceFingerprint"); else json["sourceFingerprint"] = SourceFingerprint;
        if (SourceIndexHint is null) json.Remove("sourceIndexHint"); else json["sourceIndexHint"] = SourceIndexHint;
        if (SignalKey is null) json.Remove("signalKey"); else json["signalKey"] = SignalKey;
        if (DisplayName is null) json.Remove("displayName"); else json["displayName"] = DisplayName;
        if (Role is null) json.Remove("role"); else json["role"] = Role;
        return json;
    }
}

/// <summary>资源/绑定解析结果。Errors 非空时调用方必须按 Corrupt 处理；Warnings 不阻断。</summary>
public sealed record WorkspaceResourceParseResult(
    IReadOnlyList<WorkspaceResourceEntry> Resources,
    IReadOnlyList<WorkspaceSessionBinding> Bindings,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings)
{
    public static readonly WorkspaceResourceParseResult Empty =
        new([], [], [], []);
}

/// <summary>
/// 把 9a 只透传的 resources[] / sessionBindings[] 解释成类型化模型。
/// 未知 kind 允许加载并降级为 Unknown（原文保留，不产生 warning）；未知 sourceDomain
/// 允许加载、降级为 Unknown 并产生 warning。结构错误（缺 id、重复 id、非法指纹、
/// 非法稳定源 id、重复绑定等）积累到 Errors。
/// </summary>
public static class WorkspaceResourceDocument
{
    private static readonly HashSet<string> KnownKinds = new(StringComparer.Ordinal)
    {
        "dbc", "odx", "a2l", "asc", "blf", "mf4", "tmtrace", "parameterSet", "benchCards",
    };

    private static readonly HashSet<string> KnownDomains = new(StringComparer.Ordinal)
    {
        "TraceLive", "TraceViewer", "Replay", "UdsOffline", "Signal", "Unknown",
    };

    public static WorkspaceResourceParseResult Parse(WorkspaceDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var errors = new List<string>();
        var warnings = new List<string>();
        var viewIds = new HashSet<string>(document.Views.Select(v => v.InstanceId), StringComparer.Ordinal);

        var resources = new List<WorkspaceResourceEntry>(document.Resources.Count);
        var resourceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in document.Resources)
        {
            if (node is not JsonObject raw)
            {
                errors.Add("resources[] 每一项必须是对象");
                continue;
            }

            var id = ReadString(raw, "id");
            if (string.IsNullOrWhiteSpace(id))
                errors.Add("resources[].id 不能为空");
            else if (!resourceIds.Add(id))
                errors.Add($"资源 id '{id}' 重复；resources[].id 必须唯一");

            var rawKind = ReadString(raw, "kind") ?? "";
            var kind = KnownKinds.Contains(rawKind) ? ParseKind(rawKind) : WorkspaceResourceKind.Unknown;
            var path = ReadString(raw, "path") ?? "";
            var pathKind = ReadString(raw, "pathKind") ?? "relative";
            if (pathKind is not ("relative" or "absolute"))
            {
                errors.Add($"资源 '{id}' 的 pathKind '{pathKind}' 必须是 relative|absolute");
            }
            else if (pathKind == "absolute" && !Path.IsPathFullyQualified(path))
            {
                // §3.1：pathKind=absolute 的 path 必须是完全限定路径。
                errors.Add($"资源 '{id}' 的 path '{path}' 必须是完全限定路径（pathKind=absolute）");
            }

            var fingerprint = ReadString(raw, "fingerprint");
            if (fingerprint is not null && !WorkspaceFingerprint.IsValid(fingerprint))
                errors.Add($"资源 '{id}' 的 fingerprint 非法：{fingerprint}");

            var role = ReadString(raw, "role");
            if (role is not null and not ("primary" or "secondary"))
                errors.Add($"资源 '{id}' 的 role '{role}' 必须是 primary|secondary");

            var ownerViews = ReadStringArray(raw, "ownerViews", errors, $"资源 '{id}' 的 ownerViews");
            foreach (var owner in ownerViews.Where(v => !viewIds.Contains(v)))
                errors.Add($"资源 '{id}' 的 ownerViews 引用不存在的视图 '{owner}'");

            resources.Add(new WorkspaceResourceEntry(
                id ?? "", kind, rawKind, path, pathKind, fingerprint, role, ownerViews, raw));
        }

        var bindings = new List<WorkspaceSessionBinding>(document.SessionBindings.Count);
        var bindingKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in document.SessionBindings)
        {
            if (node is not JsonObject raw)
            {
                errors.Add("sessionBindings[] 每一项必须是对象");
                continue;
            }

            var viewInstance = ReadString(raw, "viewInstance") ?? "";
            if (!viewIds.Contains(viewInstance))
                errors.Add($"binding 的 viewInstance '{viewInstance}' 不存在于 views[]");

            // 空白 resourceId 一律视为未提供：下游以 ResourceId is not null 判定；
            // 严格域仍会因 null 报错，宽松域则归一为 null。
            var resourceId = ReadString(raw, "resourceId");
            if (string.IsNullOrWhiteSpace(resourceId)) resourceId = null;
            var rawDomain = ReadString(raw, "sourceDomain") ?? "";
            var domain = KnownDomains.Contains(rawDomain)
                ? Enum.Parse<WorkspaceSourceDomain>(rawDomain)
                : WorkspaceSourceDomain.Unknown;
            if (domain == WorkspaceSourceDomain.Unknown && rawDomain != "Unknown")
                warnings.Add($"未知 sourceDomain '{rawDomain}'；该绑定按 unresolved 保留原文");

            // 旧版本保存的工作区可能残留已失效的 resourceId（资源条目被重新分配了 id）。
            // 内容指纹能唯一命中一条资源时按指纹重新关联，避免整份工作区因此加载失败；
            // 非法指纹仍在原位置报错，不参与重关联。
            var sourceFp = ReadString(raw, "sourceFingerprint");
            if (resourceId is not null && !resourceIds.Contains(resourceId)
                && sourceFp is not null && WorkspaceFingerprint.IsValid(sourceFp))
            {
                var candidates = resources
                    .Where(r => string.Equals(r.Fingerprint, sourceFp, StringComparison.Ordinal))
                    .ToList();
                if (candidates.Count == 1)
                {
                    warnings.Add($"面板「{viewInstance}」引用的数据文件已按内容指纹重新关联");
                    resourceId = candidates[0].Id;
                }
            }

            // 按域分支：只有 TraceViewer/Replay/UdsOffline 必须指向存在的资源；
            // TraceLive/Signal/Unknown 允许 resourceId 为 null。
            if (domain is WorkspaceSourceDomain.TraceViewer or WorkspaceSourceDomain.Replay
                or WorkspaceSourceDomain.UdsOffline)
            {
                if (resourceId is null)
                    errors.Add($"面板「{viewInstance}」没有记录要打开的数据文件（binding（{rawDomain}）的 resourceId 必须非空）");
                else if (!resourceIds.Contains(resourceId))
                    errors.Add($"面板「{viewInstance}」要打开的数据文件不在工作区文件清单里（binding 的 resourceId '{resourceId}' 不存在于 resources[]）");
            }
            else if (resourceId is not null && !resourceIds.Contains(resourceId))
            {
                errors.Add($"面板「{viewInstance}」要打开的数据文件不在工作区文件清单里（binding 的 resourceId '{resourceId}' 不存在于 resources[]）");
            }

            var persisted = ReadString(raw, "persistedSourceId") ?? "";
            if (!WorkspaceFingerprint.IsPersistedSourceId(persisted))
                errors.Add($"binding 的 persistedSourceId 非法：{persisted}");

            if (sourceFp is not null && !WorkspaceFingerprint.IsValid(sourceFp))
                errors.Add($"binding（{persisted}）的 sourceFingerprint 非法：{sourceFp}");

            var hint = ReadNonNegativeInt(raw, "sourceIndexHint", errors, persisted);
            var role = ReadString(raw, "role");
            if (role is not null and not ("primary" or "secondary"))
                errors.Add($"binding（{persisted}）的 role '{role}' 必须是 primary|secondary");

            // 同域同稳定源 id 只能出现一次；不同域相同字符串合法且独立。
            if (bindingKeys.Add($"{rawDomain}\u001f{persisted}") is false)
                errors.Add($"binding 重复：同域 '{rawDomain}' 的 persistedSourceId '{persisted}' 只能出现一次");

            bindings.Add(new WorkspaceSessionBinding(
                resourceId, viewInstance, domain, rawDomain, persisted,
                ReadString(raw, "bundleSourceId"), sourceFp, hint,
                ReadString(raw, "signalKey"), ReadString(raw, "displayName"), role, raw));
        }

        return new WorkspaceResourceParseResult(resources, bindings, errors, warnings);
    }

    /// <summary>资源类型 → 工作区 JSON 规范 kind 字符串（小写驼峰，与 KnownKinds 一致）。</summary>
    public static string CanonicalKind(WorkspaceResourceKind kind) => kind switch
    {
        WorkspaceResourceKind.Dbc => "dbc",
        WorkspaceResourceKind.Odx => "odx",
        WorkspaceResourceKind.A2l => "a2l",
        WorkspaceResourceKind.Asc => "asc",
        WorkspaceResourceKind.Blf => "blf",
        WorkspaceResourceKind.Mf4 => "mf4",
        WorkspaceResourceKind.Tmtrace => "tmtrace",
        WorkspaceResourceKind.ParameterSet => "parameterSet",
        WorkspaceResourceKind.BenchCards => "benchCards",
        _ => "unknown",
    };

    private static WorkspaceResourceKind ParseKind(string raw) => raw switch
    {
        "dbc" => WorkspaceResourceKind.Dbc,
        "odx" => WorkspaceResourceKind.Odx,
        "a2l" => WorkspaceResourceKind.A2l,
        "asc" => WorkspaceResourceKind.Asc,
        "blf" => WorkspaceResourceKind.Blf,
        "mf4" => WorkspaceResourceKind.Mf4,
        "tmtrace" => WorkspaceResourceKind.Tmtrace,
        "parameterSet" => WorkspaceResourceKind.ParameterSet,
        "benchCards" => WorkspaceResourceKind.BenchCards,
        _ => WorkspaceResourceKind.Unknown,
    };

    /// <summary>读取可选字符串；字段存在但不是字符串（含数字/对象）时抛 InvalidOperationException。</summary>
    private static string? ReadString(JsonObject obj, string name)
    {
        if (!obj.ContainsKey(name) || obj[name] is null) return null;
        return obj[name] is JsonValue v && v.TryGetValue<string>(out var s)
            ? s
            : throw new InvalidOperationException($"{name} 必须是字符串或 null");
    }

    private static IReadOnlyList<string> ReadStringArray(
        JsonObject obj, string name, List<string> errors, string label)
    {
        if (!obj.ContainsKey(name) || obj[name] is null) return [];
        if (obj[name] is not JsonArray array)
        {
            errors.Add($"{label} 必须是字符串数组");
            return [];
        }
        var result = new List<string>(array.Count);
        foreach (var item in array)
        {
            if (item is JsonValue v && v.TryGetValue<string>(out var s)) result.Add(s);
            else errors.Add($"{label} 的每一项必须是字符串");
        }
        return result;
    }

    private static int? ReadNonNegativeInt(
        JsonObject obj, string name, List<string> errors, string label)
    {
        if (!obj.ContainsKey(name) || obj[name] is null) return null;
        if (obj[name] is JsonValue v && v.TryGetValue<int>(out var i) && i >= 0) return i;
        errors.Add($"binding（{label}）的 sourceIndexHint 必须是非负整数或 null");
        return null;
    }
}
