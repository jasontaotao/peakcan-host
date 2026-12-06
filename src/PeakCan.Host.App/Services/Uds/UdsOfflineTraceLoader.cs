using System.IO;
using System.Security.Cryptography;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.Services.Uds;

/// <summary>
/// ASC/BLF loader for the offline UDS analysis page. Rejects missing files,
/// oversized files and unknown extensions with a user-readable
/// <see cref="UdsOfflineLoadException"/> instead of letting a parser exception
/// or an empty frame list stand in for "analysis complete".
/// </summary>
public sealed class UdsOfflineTraceLoader(ReplayOptions? options = null) : IUdsOfflineTraceLoader
{
    private readonly ReplayOptions _options = options ?? ReplayOptions.Default;

    public async Task<UdsOfflineTraceLoadResult> LoadAsync(string path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new UdsOfflineLoadException("未选择日志文件。");

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new UdsOfflineLoadException($"路径无效：{ex.Message}");
        }

        if (!File.Exists(fullPath))
            throw new UdsOfflineLoadException($"文件不存在：{fullPath}");

        var length = new FileInfo(fullPath).Length;
        if (length > _options.MaxFileSizeBytes)
            throw new UdsOfflineLoadException(
                $"文件 {length:N0} 字节超过上限 {_options.MaxFileSizeBytes:N0} 字节（默认上限 200 MB）。");

        var extension = Path.GetExtension(fullPath).ToLowerInvariant();
        if (extension is not (".asc" or ".blf"))
            throw new UdsOfflineLoadException($"不支持的日志格式：{extension}（仅支持 .asc / .blf）");

        // 解析器异常（坏 magic、空文件、超限）必须变成用户可读的显式错误，
        // 不能穿透成 WPF 未处理异常，也不能被当成“分析完成”。
        try
        {
            await using var stream = File.OpenRead(fullPath);

            // 指纹必须覆盖完整原始文件：BLF parser 会 seek/回退/跳对象，用「解析器
            // 读到的字节」算哈希会漏掉被跳过的区域。同一 stream 先哈希再 rewind 再
            // 解析，避免「指纹属于一次打开、帧属于另一次打开」。
            string fingerprint;
            using (var sha = SHA256.Create())
            {
                var hash = await sha.ComputeHashAsync(stream, ct).ConfigureAwait(false);
                fingerprint = WorkspaceFingerprint.Format(hash);
            }

            stream.Position = 0;
            var frames = extension == ".asc"
                ? await AscParser.ParseAsync(stream, _options, logger: null, ct).ConfigureAwait(false)
                : await BlfParser.ParseAsync(stream, _options, logger: null, ct).ConfigureAwait(false);

            return new(frames, extension == ".asc" ? "ASC" : "BLF", fingerprint);
        }
        catch (ReplayFormatException ex)
        {
            throw new UdsOfflineLoadException($"日志格式无法解析：{ex.Message}");
        }
        catch (ReplayLoadException ex)
        {
            throw new UdsOfflineLoadException($"读取日志失败：{ex.Message}");
        }
    }
}
