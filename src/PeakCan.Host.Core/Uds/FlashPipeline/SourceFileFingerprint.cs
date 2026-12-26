using System.Security;
using System.Security.Cryptography;

namespace PeakCan.Host.Core.Uds.FlashPipeline;

/// <summary>
/// Content fingerprint captured when a firmware or driver source is loaded.
/// The hash is the authoritative identity. Length and last-write time provide
/// a safe fast path for reusing a snapshot during UI refreshes.
/// </summary>
public sealed record SourceFileFingerprint(
    long Length,
    string Sha256,
    DateTimeOffset LastWriteTimeUtc)
{
    private const int ShortHashLength = 12;

    public string ShortHash => Sha256.Length <= ShortHashLength
        ? Sha256
        : Sha256[..ShortHashLength];

    /// <summary>Whether the current source has the same content as this snapshot.</summary>
    public bool Matches(SourceFileFingerprint? current)
        => current is not null
           && Length == current.Length
           && string.Equals(Sha256, current.Sha256, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Capture a source fingerprint. A missing or inaccessible source returns null so the
    /// caller can surface a user-facing stale/unavailable state without throwing from UI refresh.
    /// </summary>
    public static SourceFileFingerprint? TryCapture(string path)
        => TryCapture(path, null);

    /// <summary>
    /// Reuse a fingerprint captured during the load operation when the file metadata is still
    /// unchanged. Preflight must call <see cref="TryCapture(string)"/> to force a fresh hash.
    /// </summary>
    public static SourceFileFingerprint? TryCapture(
        string path,
        SourceFileFingerprint? knownFingerprint)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        try
        {
            var before = new FileInfo(path);
            if (knownFingerprint is not null
                && knownFingerprint.Length == before.Length
                && knownFingerprint.LastWriteTimeUtc == before.LastWriteTimeUtc)
                return knownFingerprint;

            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                64 * 1024,
                FileOptions.SequentialScan);
            var hash = Convert.ToHexString(SHA256.HashData(stream));
            var after = new FileInfo(path);
            return new SourceFileFingerprint(
                after.Length,
                hash,
                after.LastWriteTimeUtc);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (SecurityException)
        {
            return null;
        }
    }
}
