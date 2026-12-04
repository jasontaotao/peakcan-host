using System.Collections.Concurrent;
using System.IO;
using System.Security;
using System.Text;
using System.Text.Json;

namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>文件级错误分类。保存与加载共用；不得靠解析错误字符串分类。</summary>
public enum WorkspaceFileError
{ Missing, AlreadyExists, InvalidPath, TooLarge, Corrupt, IoError, Permission }

public sealed record SaveResult(bool Ok, string? Error, WorkspaceFileError? Kind = null)
{
    /// <summary>不阻断成功的清理/降级提示（例如陈旧 tmp 清理失败）。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

public sealed record LoadResult(string? Json, string? Error, WorkspaceFileError? Kind = null);

/// <summary>
/// 文件系统接缝。生产实现为 <see cref="PhysicalWorkspaceFileSystem"/>；
/// 测试替身可模拟“检查后文件增长”、锁定的 tmp、删除失败等场景。
/// </summary>
public interface IWorkspaceFileSystem
{
    bool FileExists(string path);

    bool DirectoryExists(string path);

    long GetLength(string path);

    /// <summary>Read at most <paramref name="maxBytes"/> bytes; never return more.</summary>
    byte[] ReadAllBytes(string path, int maxBytes);

    void WriteAllBytes(string path, byte[] bytes);

    void Move(string sourcePath, string destinationPath, bool overwrite);

    void Delete(string path);

    IEnumerable<string> EnumerateFiles(string directory, string searchPattern);

    void CreateDirectory(string directory);
}

/// <summary>真实文件系统实现。</summary>
public sealed class PhysicalWorkspaceFileSystem : IWorkspaceFileSystem
{
    public bool FileExists(string path) => File.Exists(path);

    public bool DirectoryExists(string path) => Directory.Exists(path);

    public long GetLength(string path) => new FileInfo(path).Length;

    public byte[] ReadAllBytes(string path, int maxBytes)
    {
        // 有界读取：最多返回 maxBytes 字节。调用方传“上限 + 1”来探测检查后的增长，
        // 返回值长度超过上限即拒绝，不会把部分数据当成合法文档。
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var buffer = new byte[maxBytes];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer, total, buffer.Length - total);
            if (read == 0) break;
            total += read;
        }

        if (total == buffer.Length) return buffer;

        Array.Resize(ref buffer, total);
        return buffer;
    }

    public void WriteAllBytes(string path, byte[] bytes) => File.WriteAllBytes(path, bytes);

    public void Move(string sourcePath, string destinationPath, bool overwrite)
        => File.Move(sourcePath, destinationPath, overwrite);

    public void Delete(string path) => File.Delete(path);

    public IEnumerable<string> EnumerateFiles(string directory, string searchPattern)
        => Directory.EnumerateFiles(directory, searchPattern);

    public void CreateDirectory(string directory) => Directory.CreateDirectory(directory);
}

/// <summary>
/// 工作区文件读写。与旧的 LayoutStateStore/WindowStateStore 的关键差别：
/// 保存失败必须返回结构化错误，不得吞掉；不得删除原文件；临时文件必须清理。
/// tmp 与目标同目录（同卷）以保证替换是原子的；同一目标路径的保存串行化。
/// </summary>
public sealed class WorkspaceFileStore
{
    /// <summary>工作区文件大小上限；加载与保存共用，避免写出自己永远读不回来的文件。</summary>
    public const long MaxWorkspaceFileBytes = 8 * 1024 * 1024;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SaveGates =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly IWorkspaceFileSystem _fileSystem;

    public WorkspaceFileStore(IWorkspaceFileSystem? fileSystem = null)
        => _fileSystem = fileSystem ?? new PhysicalWorkspaceFileSystem();

    /// <summary>
    /// 注入的文件系统接缝。导入服务用它做旧文件/目标/marker 的存在性检查、
    /// marker 直写与失败清理；调用方不得绕过它直接使用 <see cref="File"/>。
    /// </summary>
    public IWorkspaceFileSystem FileSystem => _fileSystem;

    /// <summary>原子替换保存：目标可存在。</summary>
    public SaveResult Save(string path, string json) => SaveCore(path, json, overwrite: true);

    /// <summary>
    /// 原子创建保存：目标必须不存在，绝不覆盖。用于旧布局导入首次写默认工作区；
    /// 检查后被其它进程抢先创建时返回 <see cref="WorkspaceFileError.AlreadyExists"/>，
    /// 调用方据此改走“已有工作区”分支。
    /// </summary>
    public SaveResult SaveNew(string path, string json) => SaveCore(path, json, overwrite: false);

    private SaveResult SaveCore(string path, string json, bool overwrite)
    {
        if (IsInvalidPath(path))
            return new SaveResult(false, "path is null, empty or contains invalid characters",
                WorkspaceFileError.InvalidPath);

        if (!TryGetFullPath(path, out var fullPath))
            return new SaveResult(false, "path is not a valid file path", WorkspaceFileError.InvalidPath);

        // 保存与加载共用同一上限：先编码为 UTF-8 再按“字节数”判断（不是字符数）。
        // 超过上限的文档可以写盘却永远无法重新加载，必须在创建 tmp 前结构化拒绝，
        // 原文件与调用方 dirty/身份均保持原样。
        var payload = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(json);
        if (payload.LongLength > MaxWorkspaceFileBytes)
        {
            return new SaveResult(
                false, $"document exceeds {MaxWorkspaceFileBytes} bytes", WorkspaceFileError.TooLarge);
        }

        var gate = SaveGates.GetOrAdd(fullPath, _ => new SemaphoreSlim(1, 1));
        gate.Wait();
        try
        {
            var warnings = new List<string>();
            string? directory;
            try
            {
                if (_fileSystem.DirectoryExists(fullPath))
                    return new SaveResult(false, "path is a directory, not a file",
                        WorkspaceFileError.InvalidPath);

                // SaveNew 的“目标必须不存在”语义：写盘前先查一次（覆盖测试可注入的
                // 竞态）；真正的并发保护仍由下面的 Move(overwrite:false) 兜底。
                if (!overwrite && _fileSystem.FileExists(fullPath))
                    return new SaveResult(false, "target exists", WorkspaceFileError.AlreadyExists);

                directory = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(directory))
                    _fileSystem.CreateDirectory(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or SecurityException or ArgumentException or NotSupportedException)
            {
                // 建目录/路径探测失败也必须结构化返回；此时尚未写盘，原文件不受影响。
                var prepareKind = ex is UnauthorizedAccessException or SecurityException
                    ? WorkspaceFileError.Permission
                    : WorkspaceFileError.IoError;
                return FailSave(ex, prepareKind, warnings);
            }

            // 活动 tmp 与目标同目录、名字唯一；清理陈旧 tmp 时跳过它，避免自删。
            var activeTmp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            CleanupStaleTmp(directory, Path.GetFileName(fullPath), activeTmp, warnings);

            try
            {
                // 无 BOM UTF-8：payload 已在入口按同一编码生成，避免写盘与限长口径漂移。
                _fileSystem.WriteAllBytes(activeTmp, payload);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                // 写临时文件阶段失败：权限问题才是 Permission，其余是 IO 失败。
                TryDelete(activeTmp, warnings);
                var writeKind = ex is UnauthorizedAccessException or SecurityException
                    ? WorkspaceFileError.Permission
                    : WorkspaceFileError.IoError;
                return FailSave(ex, writeKind, warnings);
            }

            try
            {
                _fileSystem.Move(activeTmp, fullPath, overwrite);
                return new SaveResult(true, null) { Warnings = warnings };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                // 替换失败：原文件保持不变；本次 tmp 必须删除（删除失败只进 Warnings）。
                // Windows 对“目标被其它进程占用”的原子替换报 UnauthorizedAccessException
                //（Access denied），语义是 IO/占用而非权限不足，替换阶段统一归 IoError；
                // 只有 SecurityException 仍按权限拒绝处理。
                TryDelete(activeTmp, warnings);

                // SaveNew 的并发兜底：Move(overwrite:false) 在目标已存在时报
                // “文件已存在”类 IOException，必须归 AlreadyExists 而不是普通 IO 失败，
                // 否则调用方可能误删并发创建的文件。
                if (!overwrite && IsDestinationExists(ex))
                    return new SaveResult(false, "target exists", WorkspaceFileError.AlreadyExists)
                    {
                        Warnings = warnings,
                    };

                var moveKind = ex is SecurityException
                    ? WorkspaceFileError.Permission
                    : WorkspaceFileError.IoError;
                return FailSave(ex, moveKind, warnings);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public LoadResult Load(string path)
    {
        // 区分缺失与非法：目录、非法路径、元数据读取异常都必须结构化失败，
        // 不能让 FileInfo.Length 抛到调用方。
        if (IsInvalidPath(path))
            return LoadFail("path is null, empty or contains invalid characters",
                WorkspaceFileError.InvalidPath);

        if (!TryGetFullPath(path, out var fullPath))
            return LoadFail("path is not a valid file path", WorkspaceFileError.InvalidPath);

        try
        {
            if (_fileSystem.DirectoryExists(fullPath))
                return LoadFail("path is a directory, not a file", WorkspaceFileError.InvalidPath);

            if (!_fileSystem.FileExists(fullPath))
                return new LoadResult(null, null, WorkspaceFileError.Missing);

            // 先看元数据再读；两次之间的增长由有界读取兜底（最多读“上限 + 1”字节）。
            var length = _fileSystem.GetLength(fullPath);
            if (length > MaxWorkspaceFileBytes)
                return LoadFail($"file exceeds {MaxWorkspaceFileBytes} bytes", WorkspaceFileError.TooLarge);

            var bytes = _fileSystem.ReadAllBytes(fullPath, (int)(MaxWorkspaceFileBytes + 1));
            if (bytes.LongLength > MaxWorkspaceFileBytes)
                return LoadFail($"file exceeds {MaxWorkspaceFileBytes} bytes", WorkspaceFileError.TooLarge);

            var json = DecodeUtf8(bytes);
            try
            {
                using var _ = JsonDocument.Parse(json);
            }
            catch (JsonException ex)
            {
                return LoadFail($"corrupt workspace json: {ex.Message}", WorkspaceFileError.Corrupt);
            }

            return new LoadResult(json, null);
        }
        catch (DecoderFallbackException ex)
        {
            // 非法 UTF-8 不得用 U+FFFD 替换后当成合法文档（那会在下次保存时
            // 把坏字节写成替换字符，破坏同版本无损保证）。明确归 Corrupt。
            return LoadFail($"corrupt workspace json: invalid UTF-8 ({ex.Message})",
                WorkspaceFileError.Corrupt);
        }
        catch (UnauthorizedAccessException ex)
        {
            return LoadFail($"access denied: {ex.Message}", WorkspaceFileError.Permission);
        }
        catch (SecurityException ex)
        {
            return LoadFail($"access denied: {ex.Message}", WorkspaceFileError.Permission);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            return LoadFail($"read failed: {ex.Message}", WorkspaceFileError.IoError);
        }
    }

    /// <summary>
    /// 保存前尽力清理同一目标的陈旧 tmp：只匹配 <c>{fileName}.*.tmp</c>，跳过本次活动名；
    /// 删除失败（含被其它进程锁定）只记 Warnings，不得把保存判成失败。
    /// </summary>
    private void CleanupStaleTmp(
        string? directory, string fileName, string activeTmp, List<string> warnings)
    {
        if (string.IsNullOrEmpty(directory))
            return;

        try
        {
            foreach (var candidate in _fileSystem.EnumerateFiles(directory, fileName + ".*.tmp"))
            {
                if (string.Equals(candidate, activeTmp, StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    _fileSystem.Delete(candidate);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
                {
                    warnings.Add($"stale tmp cleanup skipped: {candidate}: {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or SecurityException or ArgumentException)
        {
            warnings.Add($"stale tmp cleanup enumeration failed: {directory}: {ex.Message}");
        }
    }

    /// <summary>
    /// Win32 <c>ERROR_FILE_EXISTS</c> (80) / <c>ERROR_ALREADY_EXISTS</c> (183) 的错误码。
    /// 只有这两类明确错误才把 Move(overwrite:false) 失败归为 AlreadyExists；
    /// 目标被占用、路径失效等仍按普通 IO 失败处理。
    /// </summary>
    private static bool IsDestinationExists(Exception exception)
        => exception.HResult == unchecked((int)0x80070050)
           || exception.HResult == unchecked((int)0x800700B7);

    private void TryDelete(string path, List<string> warnings)
    {
        try
        {
            if (_fileSystem.FileExists(path))
                _fileSystem.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            warnings.Add($"tmp cleanup failed: {path}: {ex.Message}");
        }
    }

    private static string DecodeUtf8(byte[] bytes)
    {
        var span = bytes.AsSpan();
        // 接受 UTF-8 BOM（旧文件可能来自带 BOM 的编辑器）；保存时不会写回。
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            span = span[3..];

        // 严格 UTF-8：字符串字面量内的非法字节必须让加载返回 Corrupt，
        // 不能静默替换成 U+FFFD（见 Load 的 DecoderFallbackException 映射）。
        return new UTF8Encoding(
            encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(span);
    }

    private static bool IsInvalidPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            return true;

        // 文件名部分额外拒绝 * ? 等“只对文件名非法”的字符：它们会变成 tmp 清理
        // 模式里的通配符，可能误删同目录的其它临时文件。
        var fileName = Path.GetFileName(path);
        return fileName.Length > 0 && fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0;
    }

    private static bool TryGetFullPath(string path, out string fullPath)
    {
        try
        {
            fullPath = Path.GetFullPath(path);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
            or IOException or SecurityException)
        {
            fullPath = string.Empty;
            return false;
        }
    }

    private static SaveResult FailSave(
        Exception exception, WorkspaceFileError kind, IReadOnlyList<string> warnings)
        => new(false, $"{exception.GetType().Name}: {exception.Message}", kind)
        {
            Warnings = warnings,
        };

    private static LoadResult LoadFail(string error, WorkspaceFileError kind)
        => new(null, error, kind);
}
