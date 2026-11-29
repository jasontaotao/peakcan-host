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

    private const int CurrentVersion = 3;
    private const int DefaultPeriodMs = 100;
    private const int MinPeriodMs = 1;
    private const int MaxPeriodMs = 60000;

    /// <summary>
    /// <see cref="LenientStringConverter"/> 遇到非字符串 JSON token 时返回的内部哨兵值。
    /// 与「字段缺失/显式 null」区分开：缺失是用户没选，非字符串是文件被写坏，后者要进
    /// <see cref="UnrecognizedControlKinds"/> 告警。NUL 前缀保证不会与真实枚举名冲突。
    /// </summary>
    private const string MalformedControlKindToken = "\u0000malformed-control-kind";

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

    /// <summary>
    /// 本次 <see cref="Load"/> 中控件形态无法识别、已回落默认值的卡片。
    /// 每次 Load 重新收集，不累积。供面板顶部提示与诊断日志使用。
    /// </summary>
    public IReadOnlyList<(string MessageName, string SignalName)> UnrecognizedControlKinds { get; private set; }
        = Array.Empty<(string, string)>();

    public BenchPanelLayout Load()
    {
        WasReset = false;
        UnrecognizedControlKinds = Array.Empty<(string, string)>();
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
            // 缺失 version 时 STJ 给 0，按不支持版本重置（手写/损坏文件不猜测）。
            if (file is null || file.Version < 1 || file.Version > CurrentVersion)
            {
                LogVersionRejected(_logger, _path, file?.Version ?? 0);
                WasReset = true;
                return BenchPanelLayout.Empty;
            }

            var unrecognized = new List<(string, string)>();
            var cards = (file.Cards ?? new List<CardFile>())
                .Where(c => !string.IsNullOrWhiteSpace(c.MessageName)
                         && !string.IsNullOrWhiteSpace(c.SignalName))
                .Select(c => new BenchPanelCard(
                    c.Role, c.MessageName, c.SignalName, c.OriginalMessageId,
                    ParseControlKind(c, unrecognized),
                    c.OverlaySignals is { Count: > 0 } o ? o.ToArray() : null))
                .ToArray();
            UnrecognizedControlKinds = unrecognized;
            // spec §6.3：日志必须点名具体是哪张卡被降级，否则用户不知道去改哪一行。
            if (unrecognized.Count > 0)
            {
                LogUnrecognizedControlKinds(_logger, _path,
                    string.Join(", ", unrecognized.Select(u => $"{u.Item1}.{u.Item2}")));
            }

            return new BenchPanelLayout(
                PeriodMs: NormalizePeriodMs(file.PeriodMs),
                Cards: cards,
                MuxBranches: file.MuxBranches ?? new Dictionary<string, ushort>(),
                StoppedGroups: (file.StoppedGroups ?? new List<string>()).ToArray(),
                CollapsedGroups: (file.CollapsedGroups ?? new List<string>()).ToArray(),
                PaletteName: string.IsNullOrWhiteSpace(file.PaletteName) ? null : file.PaletteName,
                TrendWindowMs: file.TrendWindowMs);
        }
        catch (Exception ex)
        {
            LogCorrupt(_logger, _path, ex);
            WasReset = true;
            // 「已重置」与「无未识别卡」两个信号保持一致。
            UnrecognizedControlKinds = Array.Empty<(string, string)>();
            return BenchPanelLayout.Empty;
        }
    }

    /// <summary>
    /// 逐卡解析形态字符串。未知值只让该卡回落（返回 null），不重置整个面板。
    /// <para>
    /// 必须显式挡掉纯数字：<c>Enum.TryParse</c> 会把 "4" 解析成枚举序号（Gauge），
    /// 这是静默的错误映射。
    /// </para>
    /// </summary>
    private static BenchControlKind? ParseControlKind(
        CardFile card, List<(string, string)> unrecognized)
    {
        if (string.IsNullOrWhiteSpace(card.ControlKind)) return null;

        // 非字符串 token（数字/布尔/对象/数组）由转换器标记，必须告警而非当作「未选择」。
        if (card.ControlKind == MalformedControlKindToken)
        {
            unrecognized.Add((card.MessageName, card.SignalName));
            return null;
        }

        var raw = card.ControlKind.Trim();
        if (char.IsDigit(raw[0]) || raw[0] == '-' || raw[0] == '+')
        {
            unrecognized.Add((card.MessageName, card.SignalName));
            return null;
        }

        // Enum.TryParse 对 "A,B" 会按位或：例如 "Enum,Gauge" → 1|4 = 5 → Bar，
        // 而 IsDefined 挡不住（枚举连续）。含逗号一律判为无法识别。
        if (raw.Contains(',', StringComparison.Ordinal))
        {
            unrecognized.Add((card.MessageName, card.SignalName));
            return null;
        }

        if (Enum.TryParse<BenchControlKind>(raw, ignoreCase: true, out var kind)
            && Enum.IsDefined(kind))
        {
            return kind;
        }

        unrecognized.Add((card.MessageName, card.SignalName));
        return null;
    }

    public void Save(BenchPanelLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var tmp = _path + ".tmp";
        try
        {
            BackupIfNewerOnDisk();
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
                    ControlKind = c.ControlKind?.ToString(),
                    OverlaySignals = c.OverlaySignals?.ToList(),
                }).ToList(),
                MuxBranches = new Dictionary<string, ushort>(layout.MuxBranches),
                StoppedGroups = layout.StoppedGroups.ToList(),
                CollapsedGroups = layout.CollapsedGroups.ToList(),
                PaletteName = layout.PaletteName,
                TrendWindowMs = layout.TrendWindowMs,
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
    /// 磁盘上的文件版本高于本程序时，先原样备份再覆盖。
    /// <para>
    /// 否则旧版程序读到新版文件会 <see cref="Load"/> 成空布局，随后任意一次保存就把新版配置
    /// 永久覆盖。备份失败不阻断保存（保存本身更重要），但要记日志——这里只有读不出
    /// version 字段或 JSON 损坏时静默返回，两者都由 <see cref="Load"/> 的告警覆盖。
    /// </para>
    /// </summary>
    private void BackupIfNewerOnDisk()
    {
        if (!File.Exists(_path)) return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(_path));
            if (!doc.RootElement.TryGetProperty("version", out var v)
                || !v.TryGetInt32(out var ver)) return;
            if (ver <= CurrentVersion) return;

            var backup = $"{_path}.v{ver}.bak";
            File.Copy(_path, backup, overwrite: true);
            LogBackedUpNewerFile(_logger, _path, backup, ver);
        }
        catch (JsonException)
        {
            // 损坏文件由 Load 负责重置并告警；保存不该因备份读不出来而失败。
        }
        catch (IOException ex)
        {
            // 备份写不进去（磁盘满/权限）不能连带让用户的正常保存失败，但必须留痕。
            LogSaveFailed(_logger, ex, _path);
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
        // phase2 §3.1：v3 新增，缺失时按默认（null）处理，v2 文件天然兼容。
        [JsonPropertyName("paletteName")] public string? PaletteName { get; set; }
        [JsonPropertyName("trendWindowMs")] public long? TrendWindowMs { get; set; }
    }

    private sealed class CardFile
    {
        [JsonPropertyName("role")] public BenchCardRole Role { get; set; }
        [JsonPropertyName("messageName")] public string MessageName { get; set; } = "";
        [JsonPropertyName("signalName")] public string SignalName { get; set; } = "";
        [JsonPropertyName("originalMessageId")] public uint OriginalMessageId { get; set; }
        // 按字符串读：未知值不能让整个文档反序列化失败；非字符串 token 由转换器标记为无法识别。
        [JsonPropertyName("controlKind")]
        [JsonConverter(typeof(LenientStringConverter))]
        public string? ControlKind { get; set; }
        // phase2 §3.1：叠加信号名（不含主信号）。缺失 = 单信号趋势。
        [JsonPropertyName("overlaySignals")] public List<string>? OverlaySignals { get; set; }
    }

    /// <summary>
    /// 只接受 JSON 字符串或 null 的 string 转换器。
    /// <para>
    /// 默认的 string 反序列化遇到裸数字/布尔/对象/数组会抛 <see cref="JsonException"/>，
    /// 被 <see cref="Load"/> 外层 catch 吞成「整盘损坏」——手改文件时把 controlKind 写成
    /// 枚举序号（<c>"controlKind": 4</c>）就会连带丢掉其它卡与组状态。
    /// 这里一律回落为 <see cref="MalformedControlKindToken"/>，让逐卡容错逻辑接管并告警
    /// （spec §6.3）。
    /// </para>
    /// </summary>
    private sealed class LenientStringConverter : JsonConverter<string?>
    {
        public override string? Read(
            ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.String:
                    return reader.GetString();
                case JsonTokenType.StartObject:
                case JsonTokenType.StartArray:
                    // 复合值必须整段消费，否则外层读取位置错位；Skip 停在 End 标记上，
                    // 由序列化器自行前进到下一个属性。
                    reader.Skip();
                    return MalformedControlKindToken;
                default:
                    // 数字/布尔等标量：返回哨兵让逐卡容错逻辑记录告警；
                    // 序列化器读完当前 token 后会自行前进。
                    return MalformedControlKindToken;
            }
        }

        public override void Write(
            Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
        {
            if (value is null) writer.WriteNullValue();
            else writer.WriteStringValue(value);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Bench panel layout corrupt or unreadable: {Path}")]
    private static partial void LogCorrupt(ILogger logger, string path, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bench panel layout exceeds size cap ({Actual} > {Cap} bytes): {Path}")]
    private static partial void LogOversized(ILogger logger, string path, long actual, long cap);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bench panel layout version {Version} is not supported: {Path}")]
    private static partial void LogVersionRejected(ILogger logger, string path, int version);

    [LoggerMessage(Level = LogLevel.Error, Message = "Bench panel layout save failed: {Path}")]
    private static partial void LogSaveFailed(ILogger logger, Exception ex, string path);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Bench panel layout has unrecognized controlKind on: {Cards} ({Path})")]
    private static partial void LogUnrecognizedControlKinds(
        ILogger logger, string path, string cards);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Bench panel layout on disk is newer than this build; backed up to {Backup} before overwriting ({Path}, version {Version})")]
    private static partial void LogBackedUpNewerFile(
        ILogger logger, string path, string backup, int version);
}
