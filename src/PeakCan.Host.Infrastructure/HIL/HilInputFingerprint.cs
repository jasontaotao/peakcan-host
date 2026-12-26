using System.Security.Cryptography;
using System.Text.Json;
using PeakCan.Host.Core.HIL;

namespace PeakCan.Host.Infrastructure.HIL;

public sealed record HilInputFingerprint(string Value, string? DbcHash, IReadOnlyList<string?> ChannelDbcHashes)
{
    public static async Task<HilInputFingerprint> CaptureAsync(HilRunRequest request, CancellationToken ct,
        string? gatewayPath = null, string? keyDllPath = null, string? keyAlgorithm = null)
    {
        var paths = new List<string?> { request.SuitePath, request.DbcPath, request.TracePath,
            request.EcuScriptPath, request.MatrixPath, request.SecOcConfigPath };
        var channels = request.HardwareChannels ?? [];
        var firstChannelPath = paths.Count;
        paths.AddRange(channels.Select(c => c.DbcPath));
        // 原有桌面快照的序列化顺序固定。仅使用额外 CLI 配置时才扩展输入列表。
        if (gatewayPath is not null || keyDllPath is not null || keyAlgorithm is not null)
        {
            paths.Add(gatewayPath);
            paths.Add(keyDllPath);
        }

        var hashes = new List<string?>();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                hashes.Add(null);
                continue;
            }
            if (!File.Exists(path)) throw new FileNotFoundException($"缺少输入文件 {Path.GetFileName(path)}", path);
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
            hashes.Add(Convert.ToHexString(hash));
        }

        if (keyAlgorithm is not null) hashes.Add(keyAlgorithm);

        // 声明顺序决定默认通道。仅勾选失败用例重跑不改变步骤身份。
        var identity = new
        {
            request.Mode, request.HardwareChannel, request.EnableFaultInjection,
            request.UdsRequestId, request.UdsResponseId, hashes,
            Channels = channels.Select(c => new { c.Name, c.Handle, c.BaudRate, c.Fd, c.UdsRequestId, c.UdsResponseId })
        };
        return new(Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity))),
            hashes[1], hashes.GetRange(firstChannelPath, channels.Count));
    }
}
