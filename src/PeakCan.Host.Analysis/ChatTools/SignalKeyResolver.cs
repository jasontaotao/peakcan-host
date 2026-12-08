using System.Globalization;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.Analysis.ChatTools;

/// <summary>
/// AI 工具层的信号引用：<c>CAN_ID_HEX.SignalName[.SourceId]</c> 外加可选的
/// 报文名。<see cref="MessageName"/> 用于区分「同数值 ID、同名信号」的标准帧
/// 与扩展帧报文——单看裸 ID 键无法唯一确定报文。
/// </summary>
internal readonly record struct SignalKeyRef(string Key, string? MessageName);

/// <summary>
/// 信号键的解析 / 格式化 / 报文解析。
/// <para>
/// 键里的 CAN ID 有两种可接受写法：
/// <list type="bullet">
/// <item>裸 11/29 位 ID（<c>0x100</c>）——与 UI 显示一致，但同数值的标准/扩展
/// 报文会撞键，必须靠 <see cref="SignalKeyRef.MessageName"/> 消歧。</item>
/// <item>合并 32 位 ID（扩展帧置 bit31，<c>0x80000100</c>）——键自身即带格式，
/// 不需要报文名也能精确定位。<c>get_anchor_info</c> / <c>search_signals</c>
/// 对扩展报文回传这种形式。</item>
/// </list>
/// </para>
/// </summary>
internal static class SignalKeyResolver
{
    private const uint IdeBit = 0x80000000u;

    public static bool IsExtended(uint messageId) => (messageId & IdeBit) != 0;

    /// <summary>合并 32 位形式（扩展帧保留 IDE 位），用于工具对外的 signal key。</summary>
    public static string FormatId(uint messageId)
        => "0x" + messageId.ToString("X", CultureInfo.InvariantCulture);

    /// <summary>裸 ID 形式（剥掉 IDE 位），与 <c>WatchedSignalRow.CanIdHex</c>
    /// 同格式——后者由 <c>FormatCanIdHex</c> 生成，标准帧按 <c>X3</c> 补零
    /// （0x10 → "0x010"）。</summary>
    public static string FormatBareId(uint messageId)
        => "0x" + (messageId & ~IdeBit).ToString("X3", CultureInfo.InvariantCulture);

    /// <summary>Build the AI-facing key for a message + signal (+ optional source pin).</summary>
    public static string BuildKey(Message msg, string signalName, string? sourceId = null)
        => sourceId is null
            ? $"{FormatId(msg.Id)}.{signalName}"
            : $"{FormatId(msg.Id)}.{signalName}.{sourceId}";

    /// <summary>Parse <c>CAN_ID_HEX.SignalName[.SourceId]</c>.</summary>
    public static bool TryParse(string key, out string idHex, out string signalName, out string? sourceId)
    {
        idHex = "";
        signalName = "";
        sourceId = null;
        if (string.IsNullOrWhiteSpace(key)) return false;
        var dot1 = key.IndexOf('.');
        if (dot1 <= 0) return false;
        idHex = key[..dot1];
        var rest = key[(dot1 + 1)..];
        var dot2 = rest.IndexOf('.');
        if (dot2 < 0)
        {
            signalName = rest;
            return signalName.Length > 0;
        }
        signalName = rest[..dot2];
        sourceId = rest[(dot2 + 1)..];
        return signalName.Length > 0;
    }

    /// <summary>Parse the CAN ID portion of a key (hex or decimal).</summary>
    public static bool TryParseId(string idHex, out uint id)
    {
        // 实现从 FindRelatedSignalsTool 迁来：解析器随 SignalKeyResolver 走，
        // 工具类反过来引用它，避免辅助类反向依赖上层工具。
        if (idHex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(idHex.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out id);
        if (uint.TryParse(idHex, NumberStyles.Integer, CultureInfo.InvariantCulture, out id))
            return true;
        id = 0;
        return false;
    }

    /// <summary>
    /// Resolve a key + optional message name to the concrete DBC message and
    /// signal. Returns an <paramref name="error"/> (instead of guessing) when
    /// the key is ambiguous across standard/extended messages — the caller
    /// surfaces it so the assistant can retry with <c>message_names</c>.
    /// </summary>
    public static bool TryResolve(
        DbcDocument dbc,
        SignalKeyRef keyRef,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Message? msg,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Signal? sig,
        out string? sourceId,
        out string? error)
    {
        msg = null;
        sig = null;
        error = null;
        if (!TryParse(keyRef.Key, out var idHex, out var signalName, out sourceId)
            || !TryParseId(idHex, out var keyId))
        {
            error = "invalid key format (expected CAN_ID_HEX.SignalName)";
            return false;
        }

        var numericId = keyId & ~IdeBit;
        var candidates = new List<Message>();
        foreach (var m in dbc.Messages)
        {
            if ((m.Id & ~IdeBit) != numericId) continue;
            if (m.Signals.All(s => !string.Equals(s.Name, signalName, StringComparison.Ordinal))) continue;
            candidates.Add(m);
        }

        // 键里带 IDE 位 = 只认扩展报文（0x80000100.Foo 不会落到标准帧上）。
        if (IsExtended(keyId))
            candidates.RemoveAll(m => !IsExtended(m.Id));

        if (!string.IsNullOrEmpty(keyRef.MessageName))
            candidates.RemoveAll(m => !string.Equals(m.Name, keyRef.MessageName, StringComparison.Ordinal));

        if (candidates.Count == 0)
        {
            error = string.IsNullOrEmpty(keyRef.MessageName)
                ? "signal not found"
                : $"message '{keyRef.MessageName}' not found";
            return false;
        }
        if (candidates.Count > 1)
        {
            var names = string.Join(", ", candidates.Select(m => m.Name));
            error = $"ambiguous: signal '{signalName}' exists in multiple messages ({names}); "
                  + "pass message_names to disambiguate";
            return false;
        }

        msg = candidates[0];
        sig = msg.Signals.First(s => string.Equals(s.Name, signalName, StringComparison.Ordinal));
        return true;
    }

    /// <summary>
    /// Find the DBC message backing a watch row. Rows store the bare ID plus
    /// the message name, so the frame format is recovered from the DBC.
    /// Returns null when the DBC is absent or the message no longer exists.
    /// </summary>
    public static Message? FindMessageForRow(DbcDocument? dbc, string bareIdHex, string messageName)
    {
        if (dbc is null) return null;
        if (!TryParseId(bareIdHex, out var id)) return null;
        var numericId = id & ~IdeBit;
        foreach (var m in dbc.Messages)
        {
            if ((m.Id & ~IdeBit) == numericId
                && string.Equals(m.Name, messageName, StringComparison.Ordinal))
                return m;
        }
        return null;
    }
}
