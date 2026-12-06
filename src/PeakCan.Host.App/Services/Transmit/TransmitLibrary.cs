using System.IO;
using System.Text.Json;
using PeakCan.Host.App.Models;

namespace PeakCan.Host.App.Services.Transmit;

/// <summary>一次性发送模式。</summary>
public enum TransmitRunMode
{
    Concurrent = 0,
    Sequential = 1,
}

/// <summary>配置库中的一行；字段与 TransmitRow 一一对应，不含运行时计数。</summary>
public sealed class SavedTransmitRow
{
    public TransmitRowKind Kind { get; set; } = TransmitRowKind.Raw;
    public uint RawId { get; set; }
    public string DataHex { get; set; } = "";
    public bool IsExtended { get; set; }
    public bool IsFd { get; set; }
    public bool IsRtr { get; set; }
    public bool IsBitRateSwitch { get; set; }
    public bool IsErrorStateIndicator { get; set; }
    public string? DbcMessageName { get; set; }
    public List<SavedSignalValue> SignalValues { get; set; } = new();
    public string PgnHex { get; set; } = "0x0200";
    public string Priority { get; set; } = "6";
    public string SourceAddressHex { get; set; } = "0xF4";
    public string DestinationAddressHex { get; set; } = "0x56";
    public int TpMode { get; set; }
    public string PayloadHex { get; set; } = "";
    public ushort? ChannelId { get; set; }
    public int PeriodMs { get; set; }
}

public sealed class SavedSignalValue
{
    public string Name { get; set; } = "";
    public double? Value { get; set; }
}

public sealed record SavedTransmitConfig(
    string Name,
    ushort? DefaultChannelId,
    TransmitRunMode Mode,
    int DelayMs,
    int Iterations,
    IReadOnlyList<SavedTransmitRow> Rows,
    DateTimeOffset SavedAt);

public sealed record MigrationReport(int Imported, int Skipped, IReadOnlyList<string> Warnings);

/// <summary>
/// 统一发送配置库：一次读写全部命名配置，写入走 tmp + rename。
/// 首次打开时若新文件不存在，则从两个旧库迁移（旧文件只读）。
/// </summary>
public sealed class TransmitLibrary
{
    private sealed class LibraryFile
    {
        public int Version { get; set; } = 1;
        public List<SavedTransmitConfig> Configs { get; set; } = new();
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly string _path;
    private readonly string _legacySendPath;
    private readonly string _legacySequencePath;
    private readonly object _gate = new();

    public TransmitLibrary(
        string? path = null,
        string? legacySendPath = null,
        string? legacySequencePath = null)
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PeakCan.Host");
        _path = path ?? Path.Combine(root, "transmit-library.json");
        _legacySendPath = legacySendPath ?? Path.Combine(root, "send-library.json");
        _legacySequencePath = legacySequencePath ?? Path.Combine(root, "sequences.json");
    }

    public IReadOnlyList<SavedTransmitConfig> LoadOrMigrate(out MigrationReport report)
    {
        lock (_gate)
        {
            if (File.Exists(_path))
            {
                var configs = ReadAll(out var warning);
                report = new MigrationReport(0, 0, warning is null ? [] : [warning]);
                return configs;
            }

            var (migrated, migration) = TransmitLibraryMigration.Migrate(
                _legacySendPath, _legacySequencePath);
            report = migration;
            if (migrated.Count > 0)
            {
                try { WriteAll(migrated); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 迁移结果读到了但写不出去：本次仍可用，但要明确告知下次打开还会重新迁移。
                    report = migration with
                    {
                        Warnings = [.. migration.Warnings, $"发送配置库写入失败：{ex.Message}"],
                    };
                }
            }
            return migrated;
        }
    }

    /// <summary>新增或按名覆盖；返回保存后的条目总数。</summary>
    public int Add(SavedTransmitConfig config)
    {
        lock (_gate)
        {
            var all = ReadAll(out _);
            var index = all.FindIndex(c => string.Equals(c.Name, config.Name, StringComparison.Ordinal));
            if (index >= 0) all[index] = config;
            else all.Add(config);
            WriteAll(all);
            return all.Count;
        }
    }

    public bool Remove(string name)
    {
        lock (_gate)
        {
            var all = ReadAll(out _);
            var removed = all.RemoveAll(c => string.Equals(c.Name, name, StringComparison.Ordinal)) > 0;
            if (removed) WriteAll(all);
            return removed;
        }
    }

    private List<SavedTransmitConfig> ReadAll(out string? warning)
    {
        warning = null;
        if (!File.Exists(_path)) return new List<SavedTransmitConfig>();
        try
        {
            var file = JsonSerializer.Deserialize<LibraryFile>(File.ReadAllText(_path));
            return file?.Configs ?? new List<SavedTransmitConfig>();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // 损坏或读不了都按空处理，但必须上报：静默返回空会让用户以为配置被清空，
            // 直接抛出则会让 TransmitViewModel 构造失败、整个应用起不来。
            warning = $"发送配置库损坏或无法读取，已忽略：{ex.Message}";
            return new List<SavedTransmitConfig>();
        }
    }

    private void WriteAll(List<SavedTransmitConfig> configs)
    {
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(new LibraryFile { Configs = configs }, JsonOpts);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, _path, overwrite: true);
    }
}
