using System.IO;
using System.Security.Cryptography;

namespace DockingProbe;

/// <summary>
/// 读取 NuGet 全局缓存中实际消费的包内 LICENSE 文件，记录其哈希作为许可证据。
/// </summary>
internal static class LicenseProbe
{
    public static LicenseResult Inspect(string packageId, string version)
    {
        var packagesRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (string.IsNullOrWhiteSpace(packagesRoot))
        {
            packagesRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".nuget",
                "packages");
        }

        var path = Path.Combine(packagesRoot, packageId.ToLowerInvariant(), version, "LICENSE");
        if (!File.Exists(path))
        {
            return new LicenseResult(false, $"LICENSE not found at {path}", null, null);
        }

        var bytes = File.ReadAllBytes(path);
        var text = File.ReadAllText(path);
        var sha256 = Convert.ToHexString(SHA256.HashData(bytes));
        var isMsPl = text.Contains("Microsoft Public License", StringComparison.Ordinal)
                     && text.Contains("Ms-PL", StringComparison.Ordinal);

        return new LicenseResult(true, path, sha256, isMsPl);
    }

    public sealed record LicenseResult(bool Found, string Path, string? Sha256, bool? IsMsPl);
}
