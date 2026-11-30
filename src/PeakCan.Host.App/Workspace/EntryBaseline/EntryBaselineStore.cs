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
    /// <remarks>
    /// §9.4 入口基线门禁：缺失 entries 键或空数组都是拒绝信号——它们意味着基线未编写
    /// 或被错误清空，必须大声失败，而不是让对账测试在空集上 vacuous pass。
    /// </remarks>
    public static IReadOnlyList<WorkspaceEntry> Load(string path)
    {
        var json = File.ReadAllText(path);
        var entries = JsonSerializer.Deserialize<Envelope>(json, JsonOpts)?.Entries
               ?? throw new InvalidDataException($"Entry map has no 'entries' array: {path}");
        if (entries.Count == 0)
            throw new InvalidDataException($"Entry map 'entries' array is empty: {path}");
        return entries;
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
