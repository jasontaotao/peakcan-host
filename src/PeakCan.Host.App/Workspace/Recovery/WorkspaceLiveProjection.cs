using System.IO;
using System.Text.Json.Nodes;
using PeakCan.Host.App.Workspace.Layout;

namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>
/// 一次保存的 live 投影：要写盘的 resources[]/sessionBindings[]，以及供 overlay 使用的
/// 逐项快照。projection 只描述 live 源；未恢复项由 <see cref="WorkspaceRestoreOverlay"/> 补回。
/// <see cref="SourceIdentity"/> 是本次投影的 runtime↔persisted 复合键映射（保存侧）。
/// </summary>
internal sealed record WorkspaceLiveProjectionResult(
    JsonArray Resources, JsonArray Bindings,
    IReadOnlyDictionary<string, JsonNode> LiveOverlay,
    IReadOnlyList<string> Warnings,
    WorkspaceSourceIdentityMap SourceIdentity);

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
        var explicitResourceIds = new HashSet<string>(StringComparer.Ordinal);
        var emittedResourceIds = new HashSet<string>(StringComparer.Ordinal);

        // 1a. bundle 加载源携带显式工作区资源 id（如恢复成功的 .tmtrace 资源）。
        // 原文档存在该资源时必须复用原条目（id/kind/path/fingerprint/未知字段），
        // 不得为同一 bundle 再派生一个以 .asc 路径为基准的新资源。多个源共享同一
        // 资源时，每个源路径都要登记到资源 id（loop 1b 依赖它去重），但资源 JSON
        // 只写一次。
        foreach (var source in live)
        {
            if (string.IsNullOrWhiteSpace(source.ResourceId)) continue;
            var resourceId = source.ResourceId!;

            var existing = original.Resources.FirstOrDefault(r =>
                string.Equals(r.Id, resourceId, StringComparison.Ordinal));
            if (existing is null) continue; // 防御：无原条目时交给 loop 1b 按路径派生

            // 先登记路径（后续共享同一 id 的源也要映射到该资源），再按 id 去重：
            // 资源 JSON 每个 id 只写一次，但每个源路径都必须可被 binding 映射命中。
            if (!string.IsNullOrWhiteSpace(source.Path))
                resourceIdByPath[Path.GetFullPath(source.Path!)] = resourceId;
            if (!explicitResourceIds.Add(resourceId)) continue;

            var resource = existing.ToJson();
            resources.Add(resource);
            emittedResourceIds.Add(resourceId);
            overlay["resource:" + resourceId] = resource.DeepClone();
        }

        // 1b. 其余源（raw / 显式 id 在原文档中不存在）按规范化路径去重；已有条目
        // 复用 id，新路径分配新 id。合法显式 id 的路径已在 1a 登记，这里靠路径表
        // 跳过；显式 id 无效时才会真正派生路径资源，保证 binding 不悬空。
        foreach (var source in live.Where(s => !string.IsNullOrWhiteSpace(s.Path)))
        {
            var absolute = Path.GetFullPath(source.Path!);
            if (resourceIdByPath.ContainsKey(absolute)) continue;

            var existing = original.Resources.FirstOrDefault(r =>
                string.Equals(Resolve(r, dir), absolute, StringComparison.OrdinalIgnoreCase));
            var id = existing?.Id ?? allocateResourceId();
            resourceIdByPath[absolute] = id;

            // 与恢复决策的 locator 写回共用同一规范化口径，二者不得漂移。
            var (stored, pathKind) = WorkspaceResourcePaths.Normalize(absolute, dir);

            var resource = existing?.ToJson() ?? new JsonObject();
            resource["id"] = id;
            resource["kind"] = existing?.RawKind ?? KindFromExtension(absolute);
            resource["path"] = stored;
            resource["pathKind"] = pathKind;
            if (source.Fingerprint is null) resource.Remove("fingerprint");
            else resource["fingerprint"] = source.Fingerprint;

            resources.Add(resource);
            emittedResourceIds.Add(id);
            overlay["resource:" + id] = resource.DeepClone();
        }

        // 2. binding：按域 + locator 复用稳定 id；新源分配新 id。
        var assignment = WorkspaceBindingAssigner.Assign(
            original.Bindings, live, allocateSourceId);
        foreach (var binding in assignment.Bindings)
        {
            // 显式资源身份优先于 binding 原有的 resourceId 与路径派生结果；
            // 若显式 id 在原文档中不存在（1a 未生成资源），必须回退到 1b 的路径
            // 资源，绝不能保留一个 resources[] 里没有的 resourceId。
            var source = live.First(s =>
                assignment.RuntimeSourceIds[binding.Key] == s.RuntimeSourceId);
            var resourceId = binding.ResourceId;
            if (source.ResourceId is { } explicitId)
            {
                if (explicitResourceIds.Contains(explicitId))
                {
                    resourceId = explicitId;
                }
                else if (source.Path is { } explicitPath
                    && resourceIdByPath.TryGetValue(Path.GetFullPath(explicitPath), out var fallbackId))
                {
                    resourceId = fallbackId;
                }
            }
            else if (source.Path is { } path
                && resourceIdByPath.TryGetValue(Path.GetFullPath(path), out var mapped))
            {
                // 旧版本遗留的 binding.ResourceId 可能已不在本次写盘的 resources[] 里
                // （资源条目被重新分配了 id）。只要它不在集合中就必须改指路径资源，
                // 否则写回后加载器会判 Corrupt。
                if (resourceId is null || !emittedResourceIds.Contains(resourceId))
                    resourceId = mapped;
            }

            // Key 只由 domain + persisted id 组成，with 后不变，overlay 键与原始条目对齐。
            var updated = binding with { ResourceId = resourceId };
            var json = updated.ToJson();
            if (source.Domain == WorkspaceSourceDomain.TraceViewer && source.ChannelDbcs is { } bindingsByChannel)
                json["channelDbcs"] = System.Text.Json.JsonSerializer.SerializeToNode(bindingsByChannel);
            bindings.Add(json);
            overlay[updated.Key] = json.DeepClone();
        }

        return new WorkspaceLiveProjectionResult(
            resources, bindings, overlay, assignment.Warnings,
            WorkspaceSourceIdentityMap.FromAssignment(assignment));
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
