using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PeakCan.Host.Analysis.Dbc;

namespace PeakCan.Host.App.Services.Trace;

/// <summary>会话只保存引用和内容指纹，不嵌入 DBC。</summary>
public sealed record TraceChannelDbc(
    [property: JsonPropertyName("channel"), JsonRequired] ushort Channel,
    [property: JsonPropertyName("shared")] bool Shared,
    [property: JsonPropertyName("path")] string? Path,
    [property: JsonPropertyName("sha256")] string? Hash);

internal static class TraceChannelDbcs
{
    internal static List<TraceChannelDbc>? Capture(TraceSource source, DbcService service)
    {
        var snapshot = source.ChannelDbcs.Snapshot;
        if (snapshot.IsEmpty) return null;

        var shared = service.Loaded;
        return snapshot.OrderBy(pair => pair.Key).Select(pair =>
        {
            var binding = pair.Value;
            return new TraceChannelDbc(pair.Key, binding.Shared,
                binding.Shared ? shared?.Document.SourcePath : binding.Path,
                binding.Shared ? shared?.Hash : binding.Hash);
        }).ToList();
    }

    internal static async Task RestoreWorkspaceAsync(TraceSessionStaging staging, string sourceId,
        JsonNode node, List<string> warnings, CancellationToken ct)
    {
        var source = staging.Registry.Sources.FirstOrDefault(s => s.SourceId == sourceId);
        if (source is null) return;
        List<TraceChannelDbc>? entries;
        try
        {
            entries = node.Deserialize<List<TraceChannelDbc>>();
        }
        catch (JsonException)
        {
            warnings.Add($"ChannelDbcInvalid:{sourceId}");
            entries = [];
        }
        await RestoreAsync(staging.Registry, source, entries, staging.Dbc, warnings, ct).ConfigureAwait(true);
    }

    internal static async Task RestoreAsync(ITraceSessionRegistry registry, TraceSource source,
        List<TraceChannelDbc>? entries, DbcService service, List<string> warnings, CancellationToken ct)
    {
        // 旧会话不带通道表，保留加载日志时建立的单通道默认值或多通道未绑定状态。
        if (entries is null) return;
        var bindings = source.ChannelDbcs;
        if (bindings.Snapshot.IsEmpty && registry.GetService(source.SourceId)?.LoadedFrames is { } frames)
            bindings.SetChannels(frames.Select(f => f.Channel));
        var before = bindings.Snapshot;
        var restored = new ChannelDbcBindings();
        restored.SetChannels(before.Keys);
        var byChannel = entries.Where(e => e is not null).ToLookup(e => e.Channel);
        if (byChannel.Any(group => !before.ContainsKey(group.Key)) || entries.Any(e => e is null))
            warnings.Add($"ChannelDbcUnknown:{source.SourceId}");
        foreach (var handle in before.Keys)
        {
            ct.ThrowIfCancellationRequested();
            restored.Unbind(handle);
            var matches = byChannel[handle];
            if (matches.Count() != 1)
            {
                warnings.Add($"ChannelDbcInvalid:{source.SourceId}:{handle}");
                continue;
            }
            var entry = matches.Single();
            if (string.IsNullOrEmpty(entry.Path))
            {
                if (entry.Shared && entry.Hash is null) restored.ShareDefault(handle);
                continue;
            }

            // 共享和独立绑定均校验实际解析的文件，禁止在同一路径上静默使用其他版本。
            var path = entry.Path;
            if (entry.Hash is { Length: 64 } && Path.IsPathFullyQualified(path)
                && !path.StartsWith(@"\\", StringComparison.Ordinal)
                && !path.StartsWith("//", StringComparison.Ordinal)
                && string.Equals(Path.GetExtension(path), ".dbc", StringComparison.OrdinalIgnoreCase)
                && File.Exists(path))
            {
                var candidate = service.Loaded;
                if (candidate is null || !string.Equals(candidate.Document.SourcePath, path, StringComparison.OrdinalIgnoreCase))
                {
                    var loader = service.CreateStagingClone();
                    await loader.LoadAsync(path, ct).ConfigureAwait(true);
                    ct.ThrowIfCancellationRequested();
                    candidate = loader.Loaded;
                }

                if (candidate is not null && string.Equals(candidate.Hash, entry.Hash, StringComparison.OrdinalIgnoreCase))
                {
                    if (entry.Shared && service.Current is null)
                        service.AdoptForWorkspace(candidate.Document, candidate.Hash);
                    if (entry.Shared && ReferenceEquals(service.Current, candidate.Document))
                        restored.ShareDefault(handle);
                    else
                        restored.Bind(handle, candidate.Document, candidate.Hash);
                    continue;
                }
            }

            restored.MarkMissing(handle, path, entry.Hash);
            warnings.Add(path);
        }
        // 异步加载期间用户手动更改过绑定，保留用户最后的选择。
        if (ReferenceEquals(before, bindings.Snapshot))
            bindings.ReplaceFrom(restored);
    }
}
