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
        // 区分缺失与非法：目录、非法路径、元数据读取异常都必须结构化失败，
        // 不能让 FileInfo.Length 抛到调用方（Minor-2）。
        if (string.IsNullOrWhiteSpace(path))
            return new LoadResult(null, "path is null or empty");

        // 显式拒绝含非法字符的路径：File.Exists/Directory.Exists 对非法路径会静默返回 false，
        // 直接走 "missing" 分支会让用户误以为"还没保存过"，必须当作错误暴露。
        if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            return new LoadResult(null, "path contains invalid characters");

        bool exists;
        bool isDirectory;
        try
        {
            isDirectory = Directory.Exists(path);
            exists = !isDirectory && File.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return new LoadResult(null, $"path check failed: {ex.Message}");
        }

        if (isDirectory)
            return new LoadResult(null, "path is a directory, not a file");

        if (!exists) return new LoadResult(null, null);

        string json;
        try
        {
            // 把 Length 读进 try 内：文件在 Exists 之后被删除、元数据 IO 失败等都必须走这里。
            var info = new FileInfo(path);
            if (info.Length > MaxLoadFileBytes)
                return new LoadResult(null, $"file exceeds {MaxLoadFileBytes} bytes");

            json = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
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
