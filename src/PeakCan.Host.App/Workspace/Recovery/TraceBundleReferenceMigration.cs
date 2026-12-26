using PeakCan.Host.App.Services.Trace;

namespace PeakCan.Host.App.Workspace.Recovery;

public sealed record TraceBundleReferenceMigrationResult(
    string? MasterSourceId,
    IReadOnlyList<BundleWatchedSignalDto> WatchedSignals,
    IReadOnlyList<BundleGroupDto> Groups,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 把 bundle 内部 id 重写为运行时 id（spec §7）。只按 source id 映射；
/// DisplayName 永远不参与，映射缺失时保留原文并告警，便于下次恢复重试。
/// </summary>
public static class TraceBundleReferenceMigration
{
    public static TraceBundleReferenceMigrationResult Migrate(
        TraceSessionBundleDto dto, IReadOnlyDictionary<string, string> bundleToRuntime)
    {
        ArgumentNullException.ThrowIfNull(dto);
        ArgumentNullException.ThrowIfNull(bundleToRuntime);
        var warnings = new List<string>();
        var warnedIds = new HashSet<string>(StringComparer.Ordinal);

        // 同一个缺失 id 无论出现在 master、watch 行还是组键，只告警一次；
        // 首次出现顺序即输出顺序，保证结果确定。
        void WarnNotMigrated(string id)
        {
            var warning = $"BundleSourceIdNotMigrated:{id}";
            if (warnedIds.Add(warning))
                warnings.Add(warning);
        }

        string? MigrateId(string? id, bool nullWhenMissing)
        {
            if (string.IsNullOrEmpty(id)) return null;
            if (bundleToRuntime.TryGetValue(id, out var runtime)) return runtime;
            WarnNotMigrated(id);
            return nullWhenMissing ? null : id;
        }

        // bundle 声明的非空 source id 是组键后缀的权威候选；声明顺序 + 去重。
        var declaredIds = new List<string>(dto.Sources.Count);
        var declaredSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in dto.Sources)
        {
            if (!string.IsNullOrEmpty(source.SourceId) && declaredSeen.Add(source.SourceId))
                declaredIds.Add(source.SourceId);
        }

        var watched = new List<BundleWatchedSignalDto>(dto.WatchedSignals.Count);
        foreach (var row in dto.WatchedSignals)
        {
            watched.Add(new BundleWatchedSignalDto
            {
                CanIdHex = row.CanIdHex,
                MessageName = row.MessageName,
                SignalName = row.SignalName,
                Unit = row.Unit,
                SourceId = row.SourceId is null ? null : MigrateId(row.SourceId, nullWhenMissing: false),
                Alias = row.Alias,
                Kind = row.Kind,
                Channel = row.Channel,
                IsExtended = row.IsExtended,
            });
        }

        var groups = new List<BundleGroupDto>(dto.Groups.Count);
        foreach (var group in dto.Groups)
        {
            var keys = group.SignalKeys
                .Select(key => MigrateSignalKey(key, bundleToRuntime, declaredIds, WarnNotMigrated))
                .ToList();
            groups.Add(new BundleGroupDto
            {
                Id = group.Id, Name = group.Name, Notes = group.Notes, SignalKeys = keys,
            });
        }

        var master = string.IsNullOrEmpty(dto.Playback?.MasterSourceId)
            ? null
            : MigrateId(dto.Playback.MasterSourceId, nullWhenMissing: true);

        return new TraceBundleReferenceMigrationResult(master, watched, groups, warnings);
    }

    private static string MigrateSignalKey(
        string key,
        IReadOnlyDictionary<string, string> bundleToRuntime,
        IReadOnlyList<string> declaredBundleSourceIds,
        Action<string> warnNotMigrated)
    {
        // 已声明但映射缺失的 id 优先：组键保留原文并告警，便于下次重试。
        // 只做精确后缀匹配，不解析键结构。
        foreach (var declaredId in declaredBundleSourceIds)
        {
            if (bundleToRuntime.ContainsKey(declaredId)) continue;
            var declaredSuffix = "." + declaredId;
            if (key.EndsWith(declaredSuffix, StringComparison.Ordinal))
            {
                warnNotMigrated(declaredId);
                return key;
            }
        }

        foreach (var (oldId, runtimeId) in bundleToRuntime)
        {
            var suffix = "." + oldId;
            if (key.EndsWith(suffix, StringComparison.Ordinal))
                return key[..^suffix.Length] + "." + runtimeId;
        }
        return key;
    }
}
