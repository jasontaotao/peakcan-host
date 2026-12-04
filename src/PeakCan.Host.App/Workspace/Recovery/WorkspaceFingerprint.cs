using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>工作区资源内容哈希器。</summary>
public interface IWorkspaceContentHasher
{
    /// <summary>文件不存在返回 null；读取失败抛 IO 异常（调用方必须结构化上报）。</summary>
    Task<string?> ComputeAsync(string path, CancellationToken ct = default);
}

/// <summary>
/// 工作区指纹格式：<c>sha256:&lt;64 位小写十六进制&gt;</c>；
/// 稳定源 id 格式：<c>src:&lt;uuid-D-小写&gt;</c>。
/// </summary>
public static partial class WorkspaceFingerprint
{
    // 用 \A...\z 而非 ^...$：.NET 的 $ 会匹配结尾换行前的换行符，
    // 会让 "sha256:<64hex>\n" 通过校验。
    [GeneratedRegex(@"\Asha256:[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FormatRegex();

    public static bool IsValid(string? value) => value is not null && FormatRegex().IsMatch(value);

    public static string Format(byte[] hash) => "sha256:" + Convert.ToHexString(hash).ToLowerInvariant();

    /// <summary>
    /// 稳定源 id 必须严格是 <c>src:</c> + 小写 UUID(D)；大小写混用或缺少前缀都非法。
    /// </summary>
    public static bool IsPersistedSourceId(string? value)
    {
        if (value is null || !value.StartsWith("src:", StringComparison.Ordinal)) return false;
        var body = value[4..];
        return Guid.TryParseExact(body, "D", out var guid)
               && string.Equals(guid.ToString("D"), body, StringComparison.Ordinal);
    }
}

/// <summary>默认实现：流式 SHA-256（64KB 块），内存占用与文件大小无关。</summary>
public sealed class Sha256WorkspaceContentHasher : IWorkspaceContentHasher
{
    private const int ChunkSize = 64 * 1024;

    public async Task<string?> ComputeAsync(string path, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (!File.Exists(path)) return null;

        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSize, useAsync: true);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(stream, ct).ConfigureAwait(false);
        return Format(hash);
    }

    public static string Format(byte[] hash) => WorkspaceFingerprint.Format(hash);
}
