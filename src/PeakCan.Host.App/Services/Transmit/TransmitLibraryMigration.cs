using System.IO;
using System.Linq;
using System.Text.Json;
using PeakCan.Host.App.Models;

namespace PeakCan.Host.App.Services.Transmit;

/// <summary>把两个旧库文件读成统一配置；旧文件只读，不改不删。</summary>
internal static class TransmitLibraryMigration
{
    public static (List<SavedTransmitConfig> Configs, MigrationReport Report) Migrate(
        string framePath, string sequencePath)
    {
        var configs = new List<SavedTransmitConfig>();
        var skipped = 0;
        var warnings = new List<string>();

        if (File.Exists(framePath))
        {
            var usedFrameNames = new List<string>();
            foreach (var (name, row, error) in ReadRows(framePath, "frames"))
            {
                if (error is not null) { skipped++; warnings.Add(error); continue; }
                var finalName = UniqueName(usedFrameNames, name!);
                usedFrameNames.Add(finalName);
                configs.Add(NewConfig(finalName, row!));
            }
        }

        if (File.Exists(sequencePath))
        {
            foreach (var (name, saved, error) in ReadSequences(sequencePath))
            {
                if (error is not null) { skipped++; warnings.Add(error); continue; }
                configs.Add(saved! with { Name = Unique(configs, name!) });
            }
        }

        return (configs, new MigrationReport(configs.Count, skipped, warnings));
    }

    private static SavedTransmitConfig NewConfig(string name, SavedTransmitRow row) =>
        new(name, row.ChannelId, TransmitRunMode.Sequential, 0, 1, [row], DateTimeOffset.UtcNow);

    /// <summary>跨库重名时加「序列」后缀；同库内的帧重名由 <see cref="UniqueName"/> 处理。</summary>
    private static string Unique(List<SavedTransmitConfig> existing, string name)
    {
        if (existing.All(c => c.Name != name)) return name;
        var candidate = $"{name}（序列）";
        var i = 2;
        while (existing.Any(c => c.Name == candidate)) candidate = $"{name}（序列{i++}）";
        return candidate;
    }

    private static string UniqueName(List<string> used, string name)
    {
        if (!used.Contains(name)) return name;
        var i = 2;
        while (used.Contains($"{name} ({i})")) i++;
        return $"{name} ({i})";
    }

    private static List<(string? Name, SavedTransmitRow? Row, string? Error)> ReadRows(
        string path, string arrayName)
    {
        var results = new List<(string?, SavedTransmitRow?, string?)>();

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            results.Add((null, null, $"旧帧库不可读：{ex.Message}"));
            return results;
        }

        using (doc)
        {
            if (!TryGet(doc.RootElement, arrayName, out var rows)
                || rows.ValueKind != JsonValueKind.Array)
            {
                results.Add((null, null, $"旧帧库缺少 {arrayName} 数组"));
                return results;
            }

            foreach (var item in rows.EnumerateArray())
            {
                string? name = null;
                try
                {
                    name = GetString(item, "Name");
                    if (string.IsNullOrWhiteSpace(name)) throw new FormatException("Name 为空");
                    var row = new SavedTransmitRow
                    {
                        Kind = TransmitRowKind.Raw,
                        RawId = TryGet(item, "RawId", out var id) ? id.GetUInt32() : 0u,
                        DataHex = GetString(item, "DataHex") ?? "",
                        IsExtended = GetBool(item, "IsExtended"),
                        IsFd = GetBool(item, "IsFd"),
                        IsRtr = GetBool(item, "IsRtr"),
                        // 旧帧库这个字段叫 BitRateSwitch，序列行才叫 IsBitRateSwitch。
                        IsBitRateSwitch = GetBool(item, "BitRateSwitch"),
                        ChannelId = null,
                    };
                    results.Add((name, row, null));
                }
                catch (Exception ex) when (ex is FormatException or InvalidOperationException or KeyNotFoundException or ArgumentException)
                {
                    results.Add((name, null, $"跳过旧帧条目：{ex.Message}"));
                }
            }
        }

        return results;
    }

    private static List<(string? Name, SavedTransmitConfig? Config, string? Error)> ReadSequences(
        string path)
    {
        var results = new List<(string?, SavedTransmitConfig?, string?)>();

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            results.Add((null, null, $"旧序列库不可读：{ex.Message}"));
            return results;
        }

        using (doc)
        {
            if (!TryGet(doc.RootElement, "sequences", out var seqs)
                || seqs.ValueKind != JsonValueKind.Array)
            {
                results.Add((null, null, "旧序列库缺少 sequences 数组"));
                return results;
            }

            foreach (var item in seqs.EnumerateArray())
            {
                string? name = null;
                try
                {
                    name = GetString(item, "Name");
                    if (string.IsNullOrWhiteSpace(name)) throw new FormatException("Name 为空");
                    var mode = TryGet(item, "Mode", out var m) && m.GetInt32() == 1
                        ? TransmitRunMode.Sequential
                        : TransmitRunMode.Concurrent;

                    var rows = new List<SavedTransmitRow>();
                    if (TryGet(item, "Rows", out var rowsElement)
                        && rowsElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var r in rowsElement.EnumerateArray())
                        {
                            rows.Add(new SavedTransmitRow
                            {
                                Kind = TryGet(r, "Kind", out var k) && k.GetInt32() == 1
                                    ? TransmitRowKind.Dbc
                                    : TransmitRowKind.Raw,
                                RawId = TryGet(r, "Id", out var id) ? id.GetUInt32() : 0u,
                                DataHex = GetString(r, "DataHex") ?? "",
                                IsExtended = GetBool(r, "IsExtended"),
                                IsFd = GetBool(r, "IsFd"),
                                IsRtr = GetBool(r, "IsRtr"),
                                IsBitRateSwitch = GetBool(r, "IsBitRateSwitch"),
                                IsErrorStateIndicator = GetBool(r, "IsErrorStateIndicator"),
                                DbcMessageName = GetString(r, "DbcMessageName"),
                                SignalValues = ReadLegacySignalValues(r),
                            });
                        }
                    }

                    results.Add((name, new SavedTransmitConfig(
                        name,
                        null,
                        mode,
                        TryGet(item, "DelayMs", out var delay) ? delay.GetInt32() : 0,
                        TryGet(item, "Iterations", out var it) ? Math.Max(1, it.GetInt32()) : 1,
                        rows,
                        DateTimeOffset.UtcNow), null));
                }
                catch (Exception ex) when (ex is FormatException or InvalidOperationException or KeyNotFoundException or ArgumentException)
                {
                    results.Add((name, null, $"跳过旧序列：{ex.Message}"));
                }
            }
        }

        return results;
    }

    private static List<SavedSignalValue> ReadLegacySignalValues(JsonElement row)
    {
        var values = new List<SavedSignalValue>();
        if (!TryGet(row, "DbcSignalValues", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return values;

        foreach (var v in arr.EnumerateArray())
        {
            values.Add(new SavedSignalValue
            {
                Name = GetString(v, "Name") ?? "",
                Value = TryGet(v, "Value", out var value) && value.ValueKind == JsonValueKind.Number
                    ? value.GetDouble()
                    : null,
            });
        }
        return values;
    }

    /// <summary>
    /// 旧库信封键是小写的（<c>version</c> / <c>frames</c> / <c>sequences</c>），
    /// 但测试与手工文件可能写成 PascalCase。两种都接受，避免「有文件却读不到」。
    /// </summary>
    private static bool TryGet(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value)) return true;
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? GetString(JsonElement element, string name) =>
        TryGet(element, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool GetBool(JsonElement element, string name) =>
        TryGet(element, name, out var value) && value.ValueKind == JsonValueKind.True;
}
