using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace PeakCan.Host.App.Services.HilHistory;

public sealed partial class HilRunHistoryStore
{
    // 摘要沿用 v1 的 1 MiB 限额。复盘按运行独立存储，避免重启时一次载入 50 批报文。
    private const int DetailLimit = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions DetailOptions = new()
    {
        IgnoreReadOnlyProperties = true,
        RespectRequiredConstructorParameters = true
    };
    private string DetailPath(Guid id) => Path.Combine(_path + ".details", $"{id:N}.json");

    internal HilRunDetail? ReadDetail(HilRunHistoryDto record)
    {
        if (record.DetailId is not { } id) return null;
        var path = DetailPath(id);
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length is 0 or > DetailLimit) return null;
            var detail = JsonSerializer.Deserialize<HilRunDetail>(stream, DetailOptions);
            if (detail?.Id != id || detail.Inputs is null || detail.Cases is null ||
                detail.Cases.Any(c => c?.Steps is null ||
                    c.Steps.Any(s => s?.Frames is null || s.Frames.Any(f => f is null)))) return null;
            return detail;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LogDetailFailure(_logger, ex, id);
            return null;
        }
    }

    internal HilRunHistoryDto AppendWithDetail(HilRunHistoryDto record, HilRunDetail detail)
    {
        var path = DetailPath(detail.Id);
        var temp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, detail, DetailOptions);
                if (output.Length > DetailLimit)
                    record = record with { DetailIssue = "步骤明细超过 4 MiB，仅本次可复盘。" };
            }
            if (record.DetailIssue is null)
            {
                File.Move(temp, path);
                record = record with { DetailId = detail.Id };
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LogDetailFailure(_logger, ex, detail.Id);
            record = record with { DetailIssue = "步骤明细保存失败，仅本次可复盘。" };
        }
        finally
        {
            DeleteDetailFile(temp, detail.Id);
        }
        Append(record);
        return record;
    }

    private void DeleteDetailFile(string path, Guid id)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogDetailFailure(_logger, ex, id);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "HIL review detail unavailable for run {RunId}")]
    private static partial void LogDetailFailure(ILogger logger, Exception ex, Guid runId);
}
