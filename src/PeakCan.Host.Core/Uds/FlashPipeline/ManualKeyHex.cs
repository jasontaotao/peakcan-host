using System.Globalization;

namespace PeakCan.Host.Core.Uds.FlashPipeline;

/// <summary>
/// Decodes the operator-typed Manual SecurityAccess key string. Shared by the App-side
/// preflight checker (which must reject a bad key BEFORE the secondary stack is built)
/// and <see cref="PipelineExecutor"/> (which sends the decoded bytes on the wire). One
/// implementation keeps the two call sites from drifting: preflight must never accept a
/// key the executor would reject, or vice versa.
/// <para>
/// Security: the error text NEVER echoes the key itself — it reaches logs and exported
/// reports.
/// </para>
/// </summary>
public static class ManualKeyHex
{
    /// <summary>Error for an empty / whitespace-only key.</summary>
    public const string EmptyMessage =
        "Manual SecurityAccess key is empty — supply hex bytes.";

    /// <summary>Error for a non-hex or odd-length key.</summary>
    public const string InvalidMessage =
        "Manual SecurityAccess key is not valid hex (must be even-length hex digits).";

    /// <summary>
    /// Try to decode <paramref name="hex"/> into bytes. Optional spaces / tabs between
    /// byte pairs are ignored (so "AA BB" and "AABB" are equivalent). Rejects empty input,
    /// odd digit counts, and any non-hex character.
    /// </summary>
    /// <param name="hex">Operator-typed hex string. Null/empty/whitespace is rejected.</param>
    /// <param name="bytes">Decoded bytes on success; empty array on failure.</param>
    /// <param name="error">Human-readable reason on failure; null on success. Never contains the key.</param>
    /// <returns>True when the key decoded; false otherwise.</returns>
    public static bool TryDecode(string hex, out byte[] bytes, out string? error)
    {
        bytes = Array.Empty<byte>();

        if (string.IsNullOrWhiteSpace(hex))
        {
            error = EmptyMessage;
            return false;
        }

        // Strip optional whitespace; reject embedded non-hex.
        var trimmed = hex.Replace(" ", string.Empty).Replace("\t", string.Empty);
        if (trimmed.Length == 0 || trimmed.Length % 2 != 0 || !IsAllHex(trimmed))
        {
            error = InvalidMessage;
            return false;
        }

        var decoded = new byte[trimmed.Length / 2];
        for (int i = 0; i < decoded.Length; i++)
        {
            decoded[i] = byte.Parse(trimmed.AsSpan(i * 2, 2), NumberStyles.HexNumber,
                CultureInfo.InvariantCulture);
        }

        bytes = decoded;
        error = null;
        return true;
    }

    private static bool IsAllHex(string s)
    {
        foreach (var c in s)
        {
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                return false;
        }
        return true;
    }
}
