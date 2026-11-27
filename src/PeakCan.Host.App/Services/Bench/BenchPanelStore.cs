using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.Models.Bench;

namespace PeakCan.Host.App.Services.Bench;

/// <summary>
/// 台架面板布局持久化。骨架照 <c>SendFrameLibrary</c>（版本化 + 原子写）
/// 与 <c>HilPanelStateStore</c>（corrupt/oversize 容错）的既有先例。
/// </summary>
public sealed partial class BenchPanelStore
{
    /// <summary>与 HilPanelStateStore 一致的上限：超过即视为损坏，空面板 + 提示。</summary>
    public const long MaxLoadFileBytes = 1 * 1024 * 1024;

    private const int CurrentVersion = 1;
    private const int DefaultPeriodMs = 100;
    private const int MinPeriodMs = 1;
    private const int MaxPeriodMs = 60000;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        // Spec §9.4 写的是 "role": "ctrl" / "mon"（字符串），不是 0/1。
        // 故意不设 DictionaryKeyPolicy：muxBranches 的键是报文名，必须逐字保留。
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly string _path;
    private readonly ILogger<BenchPanelStore> _logger;

    public BenchPanelStore(ILogger<BenchPanelStore> logger, string? overridePath = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _path = overridePath ?? DefaultPath();
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir))
        {
            try { Directory.CreateDirectory(dir); }
            catch (Exception ex) { LogSaveFailed(_logger, ex, dir); }
        }
    }

    /// <summary>最近一次 <see cref="Load"/> 是否因损坏/超限/版本不符而重置。</summary>
    public bool WasReset { get; private set; }

    public BenchPanelLayout Load()
    {
        WasReset = false;
        try
        {
            if (!File.Exists(_path)) return BenchPanelLayout.Empty;

            var info = new FileInfo(_path);
            if (info.Length > MaxLoadFileBytes)
            {
                LogOversized(_logger, _path, info.Length, MaxLoadFileBytes);
                WasReset = true;
                return BenchPanelLayout.Empty;
            }

            var json = File.ReadAllText(_path);
            var file = JsonSerializer.Deserialize<LayoutFile>(json, JsonOpts);
            if (file is null || file.Version != CurrentVersion)
            {
                LogVersionRejected(_logger, _path, file?.Version ?? 0);
                WasReset = true;
                return BenchPanelLayout.Empty;
            }

            // STJ 会把显式的 "cards": null 赋成 null（初始化器挡不住），这里统一折叠成空集合。
            // 语义选择：语法合法、版本正确的文件不算损坏——保留能读到的字段，WasReset 保持 false。
            return new BenchPanelLayout(
                PeriodMs: NormalizePeriodMs(file.PeriodMs),
                Cards: (file.Cards ?? new List<CardFile>())
                    .Where(c => !string.IsNullOrWhiteSpace(c.MessageName) && !string.IsNullOrWhiteSpace(c.SignalName))
                    .Select(c => new BenchPanelCard(c.Role, c.MessageName, c.SignalName, c.OriginalMessageId))
                    .ToArray(),
                MuxBranches: file.MuxBranches ?? new Dictionary<string, ushort>(),
                StoppedGroups: (file.StoppedGroups ?? new List<string>()).ToArray(),
                CollapsedGroups: (file.CollapsedGroups ?? new List<string>()).ToArray());
        }
        catch (Exception ex)
        {
            LogCorrupt(_logger, _path, ex);
            WasReset = true;
            return BenchPanelLayout.Empty;
        }
    }

    public void Save(BenchPanelLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var tmp = _path + ".tmp";
        try
        {
            var file = new LayoutFile
            {
                Version = CurrentVersion,
                PeriodMs = NormalizePeriodMs(layout.PeriodMs),
                Cards = layout.Cards.Select(c => new CardFile
                {
                    Role = c.Role,
                    MessageName = c.MessageName,
                    SignalName = c.SignalName,
                    OriginalMessageId = c.OriginalMessageId,
                }).ToList(),
                MuxBranches = new Dictionary<string, ushort>(layout.MuxBranches),
                StoppedGroups = layout.StoppedGroups.ToList(),
                CollapsedGroups = layout.CollapsedGroups.ToList(),
            };
            File.WriteAllText(tmp, JsonSerializer.Serialize(file, JsonOpts));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            LogSaveFailed(_logger, ex, _path);
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// 周期值超出 1..60000 时回落默认 100。调度器对越界值会抛
    /// <see cref="ArgumentOutOfRangeException"/>（plan BenchCyclicScheduler），
    /// 所以持久化层必须在写入和读回两侧都保证合法值。
    /// </summary>
    private static int NormalizePeriodMs(int value) =>
        value is >= MinPeriodMs and <= MaxPeriodMs ? value : DefaultPeriodMs;

    private static string DefaultPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "PeakCan.Host", "bench-panel.json");

    private sealed class LayoutFile
    {
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("periodMs")] public int PeriodMs { get; set; } = DefaultPeriodMs;
        // 可空：显式 JSON null 会覆盖初始化器，Load 侧统一折叠成空集合。
        [JsonPropertyName("cards")] public List<CardFile>? Cards { get; set; } = new();
        [JsonPropertyName("muxBranches")] public Dictionary<string, ushort>? MuxBranches { get; set; } = new();
        [JsonPropertyName("stoppedGroups")] public List<string>? StoppedGroups { get; set; } = new();
        [JsonPropertyName("collapsedGroups")] public List<string>? CollapsedGroups { get; set; } = new();
    }

    private sealed class CardFile
    {
        [JsonPropertyName("role")] public BenchCardRole Role { get; set; }
        [JsonPropertyName("messageName")] public string MessageName { get; set; } = "";
        [JsonPropertyName("signalName")] public string SignalName { get; set; } = "";
        [JsonPropertyName("originalMessageId")] public uint OriginalMessageId { get; set; }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Bench panel layout corrupt or unreadable: {Path}")]
    private static partial void LogCorrupt(ILogger logger, string path, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bench panel layout exceeds size cap ({Actual} > {Cap} bytes): {Path}")]
    private static partial void LogOversized(ILogger logger, string path, long actual, long cap);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bench panel layout version {Version} is not supported: {Path}")]
    private static partial void LogVersionRejected(ILogger logger, string path, int version);

    [LoggerMessage(Level = LogLevel.Error, Message = "Bench panel layout save failed: {Path}")]
    private static partial void LogSaveFailed(ILogger logger, Exception ex, string path);
}
