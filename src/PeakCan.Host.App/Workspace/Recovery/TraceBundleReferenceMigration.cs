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

        string? MigrateId(string? id, bool nullWhenMissing)
        {
            if (string.IsNullOrEmpty(id)) return null;
            if (bundleToRuntime.TryGetValue(id, out var runtime)) return runtime;
            warnings.Add($"BundleSourceIdNotMigrated:{id}");
            return nullWhenMissing ? null : id;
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
            });
        }

        var groups = new List<BundleGroupDto>(dto.Groups.Count);
        foreach (var group in dto.Groups)
        {
            var keys = group.SignalKeys.Select(key => MigrateSignalKey(key, bundleToRuntime)).ToList();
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
        string key, IReadOnlyDictionary<string, string> bundleToRuntime)
    {
        foreach (var (oldId, runtimeId) in bundleToRuntime)
        {
            var suffix = "." + oldId;
            if (key.EndsWith(suffix, StringComparison.Ordinal))
                return key[..^suffix.Length] + "." + runtimeId;
        }
        return key;
    }
}
