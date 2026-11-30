using System.IO;
using System.Text;
using System.Text.Json;

namespace PeakCan.Host.App.Workspace.Layout;

public sealed record SaveResult(bool Ok, string? Error);

public sealed record LoadResult(string? Json, string? Error);

/// <summary>
/// 工作区文件读写。与旧的 LayoutStateStore/WindowStateStore 的关键差别：
/// 保存失败必须返回错误，不得吞掉；不得删除原文件；临时文件必须清理。
/// </summary>
public sealed class WorkspaceFileStore
{
    public const long MaxLoadFileBytes = 8 * 1024 * 1024;

    public SaveResult Save(string path, string json)
    {
        var tmp = path + ".tmp";
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
            return new SaveResult(true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            TryDelete(tmp);
            return new SaveResult(false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    public LoadResult Load(string path)
    {
        if (!File.Exists(path)) return new LoadResult(null, null);
        var info = new FileInfo(path);
        if (info.Length > MaxLoadFileBytes)
            return new LoadResult(null, $"file exceeds {MaxLoadFileBytes} bytes");

        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new LoadResult(null, $"read failed: {ex.Message}");
        }

        try
        {
            using var _ = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            return new LoadResult(null, $"corrupt workspace json: {ex.Message}");
        }
        return new LoadResult(json, null);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }
}
