using System.IO;
using System.Text.Json.Nodes;
using PeakCan.Host.App.Workspace.Layout;

namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>
/// 一次保存的 live 投影：要写盘的 resources[]/sessionBindings[]，以及供 overlay 使用的
/// 逐项快照。projection 只描述 live 源；未恢复项由 <see cref="WorkspaceRestoreOverlay"/> 补回。
/// </summary>
internal sealed record WorkspaceLiveProjectionResult(
    JsonArray Resources, JsonArray Bindings,
    IReadOnlyDictionary<string, JsonNode> LiveOverlay,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 把 live 运行时源投影成 <c>resources[]</c> + <c>sessionBindings[]</c>（spec §3.2/§4.1）。
/// 已有条目按规范化路径/稳定身份复用 id；新源分配新 id。
/// </summary>
internal static class WorkspaceLiveProjection
{
    public static WorkspaceLiveProjectionResult Project(
        WorkspaceResourceParseResult original,
        IReadOnlyList<WorkspaceLiveSource> live,
        string workspacePath,
        Func<string> allocateSourceId,
        Func<string> allocateResourceId)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(live);
        ArgumentException.ThrowIfNullOrEmpty(workspacePath);
        ArgumentNullException.ThrowIfNull(allocateSourceId);
        ArgumentNullException.ThrowIfNull(allocateResourceId);

        var dir = Path.GetDirectoryName(Path.GetFullPath(workspacePath)) ?? ".";
        var resources = new JsonArray();
        var bindings = new JsonArray();
        var overlay = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        var resourceIdByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 1. 资源按规范化路径去重；已有条目复用 id，新路径分配新 id。
        foreach (var source in live.Where(s => !string.IsNullOrWhiteSpace(s.Path)))
        {
            var absolute = Path.GetFullPath(source.Path!);
            if (resourceIdByPath.ContainsKey(absolute)) continue;

            var existing = original.Resources.FirstOrDefault(r =>
                string.Equals(Resolve(r, dir), absolute, StringComparison.OrdinalIgnoreCase));
            var id = existing?.Id ?? allocateResourceId();
            resourceIdByPath[absolute] = id;

            var pathKind = "relative";
            var stored = Path.GetRelativePath(dir, absolute);
            if (!string.Equals(
                    Path.GetPathRoot(absolute), Path.GetPathRoot(dir), StringComparison.OrdinalIgnoreCase))
            {
                pathKind = "absolute";
                stored = absolute;
            }

            var resource = existing?.ToJson() ?? new JsonObject();
            resource["id"] = id;
            resource["kind"] = existing?.RawKind ?? KindFromExtension(absolute);
            resource["path"] = stored;
            resource["pathKind"] = pathKind;
            if (source.Fingerprint is null) resource.Remove("fingerprint");
            else resource["fingerprint"] = source.Fingerprint;

            resources.Add(resource);
            overlay["resource:" + id] = resource.DeepClone();
        }

        // 2. binding：按域 + locator 复用稳定 id；新源分配新 id。
        var assignment = WorkspaceBindingAssigner.Assign(
            original.Bindings, live, allocateSourceId);
        foreach (var binding in assignment.Bindings)
        {
            var resourceId = binding.ResourceId;
            if (binding.ResourceId is null)
            {
                var source = live.First(s =>
                    assignment.RuntimeSourceIds[binding.Key] == s.RuntimeSourceId);
                if (source.Path is { } path
                    && resourceIdByPath.TryGetValue(Path.GetFullPath(path), out var mapped))
                {
                    resourceId = mapped;
                }
            }

            // Key 只由 domain + persisted id 组成，with 后不变，overlay 键与原始条目对齐。
            var updated = binding with { ResourceId = resourceId };
            var json = updated.ToJson();
            bindings.Add(json);
            overlay[updated.Key] = json.DeepClone();
        }

        return new WorkspaceLiveProjectionResult(
            resources, bindings, overlay, assignment.Warnings);
    }

    private static string Resolve(WorkspaceResourceEntry resource, string dir)
        => resource.PathKind == "absolute"
            ? Path.GetFullPath(resource.Path)
            : Path.GetFullPath(Path.Combine(dir, resource.Path));

    private static string KindFromExtension(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".dbc" => "dbc",
        ".odx" => "odx",
        ".a2l" => "a2l",
        ".asc" => "asc",
        ".blf" => "blf",
        ".mf4" => "mf4",
        ".tmtrace" => "tmtrace",
        _ => "unknown",
    };
}
