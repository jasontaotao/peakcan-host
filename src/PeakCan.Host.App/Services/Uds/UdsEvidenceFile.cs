using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.Core.Analysis.Uds;

namespace PeakCan.Host.App.Services.Uds;

/// <summary>
/// Portable reference to one offline transaction. Frame indices use the analyzer's
/// stable order. Never serialize the report, local paths, payloads or decoded values.
/// </summary>
public sealed record UdsEvidencePin(
    int Version, string LogName, string Fingerprint, long? SourceRevision,
    string EngineVersion, bool OdxLoaded, UdsOfflineAddress Address, int FrameCount,
    int TransactionIndex, int RequestIndex, int LastIndex, double FirstSeconds,
    double LastSeconds, UdsFinalKind Outcome, byte? Nrc, string Note)
{
    public const double MarginSeconds = 2;
    public const int MaxNoteLength = 512;

    public static UdsEvidencePin Capture(UdsOfflineReport report, UdsOfflineTransaction tx, long? revision)
    {
        if (report.IsPartial || tx.Index <= 0 || tx.Index > report.Transactions.Count ||
            !ReferenceEquals(report.Transactions[tx.Index - 1], tx))
            throw new InvalidDataException("请选择当前完整报告中的事务。");

        var last = tx.Responses.Count == 0 ? tx.Request : tx.Responses[^1];
        var lastIndex = last.LastEvidenceIndex;
        var lastSeconds = last.LastTimestamp;
        // 回显校验失败的响应不会加入 Responses；它可能比请求晚几秒，仍属于本次复核。
        foreach (var failure in report.ValidationFailures)
            if (failure.ResponseEvidenceIndex > lastIndex && tx.Request.Evidence.Contains(failure.TransactionRequestEvidenceIndex))
                lastIndex = failure.ResponseEvidenceIndex;
        if (lastIndex != last.LastEvidenceIndex)
            lastSeconds = report.Evidence.FirstOrDefault(frame => frame.Index == lastIndex)?.Timestamp
                ?? throw new InvalidDataException("报告缺少校验失败的响应帧。");
        var pin = new UdsEvidencePin(1, Path.GetFileName(report.SourcePath), report.SourceId, revision,
            report.EngineVersion, report.Diagnostics.OdxLoaded, report.Address, report.Counts.Input,
            tx.Index, tx.Request.FirstEvidenceIndex, lastIndex, tx.FirstTimestamp,
            lastSeconds, tx.FinalKind, tx.FinalNrc, "");
        pin.Validate();
        return pin;
    }

    internal void Validate()
    {
        if (Version != 1) throw new InvalidDataException("不支持此证据版本，请使用兼容的 PeakCan Host 打开。");
        if (string.IsNullOrWhiteSpace(LogName) || LogName.Length > 255 ||
            LogName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Path.GetFileName(LogName) != LogName ||
            Path.GetExtension(LogName).ToLowerInvariant() is not (".asc" or ".blf"))
            throw new InvalidDataException("证据中的原日志名无效，只接受 ASC 或 BLF 文件名。");
        if (!WorkspaceFingerprint.IsValid(Fingerprint) || SourceRevision < 0 ||
            string.IsNullOrWhiteSpace(EngineVersion) || EngineVersion.Length > 128 ||
            Address is null || TransactionIndex <= 0 || TransactionIndex > FrameCount ||
            RequestIndex < 0 || LastIndex < RequestIndex || LastIndex >= FrameCount ||
            !double.IsFinite(FirstSeconds) || !double.IsFinite(LastSeconds) || LastSeconds < FirstSeconds ||
            !Enum.IsDefined(Outcome) || Note is null || Note.Length > MaxNoteLength)
            throw new InvalidDataException("证据中的来源、事务或时间范围无效。");

        uint maxId = Address.IsExtended ? 0x1FFF_FFFFu : 0x7FFu;
        if (Address.RequestId > maxId || Address.ResponseId > maxId || Address.FunctionalId > maxId)
            throw new InvalidDataException("证据中的 CAN ID 超出帧格式范围。");
    }
}

internal static class UdsEvidenceFile
{
    internal const string Extension = ".pcevidence";
    internal const string Filter = "UDS 事务证据 (*.pcevidence)|*.pcevidence";
    private const int MaxBytes = 32 * 1024;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.General)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        IgnoreReadOnlyProperties = true,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        MaxDepth = 6
    };

    public static async Task<UdsEvidencePin> ReadAsync(string path, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
        if (file.Length is 0 or > MaxBytes) throw new InvalidDataException("证据文件为空或超过 32 KiB。");
        var bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        try
        {
            var pin = JsonSerializer.Deserialize<UdsEvidencePin>(bytes, Options)
                ?? throw new InvalidDataException("证据文件为空。");
            pin.Validate();
            return pin;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("证据文件格式不正确，无法读取。", ex);
        }
    }

    public static async Task WriteAsync(string path, UdsEvidencePin pin, CancellationToken ct)
    {
        pin.Validate();
        if (!Path.GetExtension(path).Equals(Extension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请使用 .pcevidence 扩展名保存证据。");

        // 同目录写完再替换，取消或磁盘写满时保留原来的证据文件。
        var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetRandomFileName());
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
        try
        {
            await using (stream)
            {
                await JsonSerializer.SerializeAsync(stream, pin, Options, ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }
}
