using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PeakCan.Host.App.Workspace.EntryBaseline;

/// <summary>
/// 入口映射基线的读写。文件是人类审阅过的契约，不是运行时数据。
/// </summary>
public static class EntryBaselineStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Loads the entry map baseline from <paramref name="path"/>.</summary>
    public static IReadOnlyList<WorkspaceEntry> Load(string path)
    {
        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<Envelope>(json, JsonOpts)?.Entries
               ?? throw new InvalidDataException($"Entry map has no 'entries' array: {path}");
    }

    /// <summary>Writes <paramref name="entries"/> atomically (temp file + move).</summary>
    public static void Save(string path, IReadOnlyList<WorkspaceEntry> entries)
    {
        var json = JsonSerializer.Serialize(new Envelope { Entries = entries.ToList() }, JsonOpts);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>JSON envelope for the entry map file.</summary>
    public sealed class Envelope
    {
        [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; } = 1;
        [JsonPropertyName("entries")] public List<WorkspaceEntry> Entries { get; set; } = [];
    }
}
