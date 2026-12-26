using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Services.ChatTools;

namespace PeakCan.Host.App.ViewModels;

/// <summary>按信号键在监视列表里定位行的结果。</summary>
internal readonly record struct WatchRowMatch(
    WatchedSignalRow? Row,
    IReadOnlyList<string> AmbiguousCandidates)
{
    public bool IsAmbiguous => AmbiguousCandidates.Count > 0;

    public static WatchRowMatch NotFound { get; } = new(null, Array.Empty<string>());
}

/// <summary>
/// 监视列表行的键匹配。键格式见 <see cref="SignalKeyResolver"/>：
/// <c>CAN_ID_HEX.SignalName[.SourceId]</c>，CAN ID 可以是裸 ID 或带 IDE 位的
/// 合并 ID。
/// <para>
/// 同数值 ID 的标准/扩展报文且信号同名时，裸键会命中两行——这里返回
/// ambiguous 而不是猜一行：删除/改别名错对象比报错更难发现。
/// </para>
/// </summary>
internal static class WatchRowMatcher
{
    private const uint IdeBit = 0x80000000u;

    public static WatchRowMatch Find(
        IReadOnlyList<WatchedSignalRow> rows,
        string signalKey,
        string? messageName,
        DbcDocument? dbc,
        ChannelId? channel = null)
    {
        if (!SignalKeyResolver.TryParse(signalKey, out var idHex, out var signalName, out var sourceId)
            || !SignalKeyResolver.TryParseId(idHex, out var keyId))
        {
            return WatchRowMatch.NotFound;
        }

        var numericId = keyId & ~IdeBit;
        var candidates = new List<WatchedSignalRow>();
        foreach (var row in rows)
        {
            if (row.IsPlaceholder) continue;
            if (!string.Equals(row.SignalName, signalName, StringComparison.Ordinal)) continue;
            // 键里没写 source = 跨源行；写了就必须与该源完全一致（与旧字符串键语义相同）。
            if (!string.Equals(row.SourceId, sourceId, StringComparison.Ordinal)) continue;
            if (!FindRelatedSignalsTool.TryParseCanId(row.CanIdHex, out var rowId)) continue;
            if ((rowId & ~IdeBit) != numericId) continue;
            if (!string.IsNullOrEmpty(messageName)
                && !string.Equals(row.MessageName, messageName, StringComparison.Ordinal))
                continue;
            if (channel is { } ch && row.Channel != ch) continue;
            candidates.Add(row);
        }

        // 键里带 IDE 位 = 只认扩展报文。DBC 不可用/报文已删时无法核实格式：
        // 只有调用方显式给了报文名（精确匹配到该行）才放行，避免落到同名但
        // 格式不符的行上；否则视为未命中。
        if (SignalKeyResolver.IsExtended(keyId))
            candidates = candidates
                .Where(r => IsExtendedRow(dbc, r) ?? !string.IsNullOrEmpty(messageName))
                .ToList();

        if (candidates.Count == 0) return WatchRowMatch.NotFound;
        if (candidates.Count == 1) return new WatchRowMatch(candidates[0], Array.Empty<string>());

        var hasChannelIdentity = candidates.Any(r => r.Channel is not null);
        var names = candidates
            .Select(r =>
            {
                var name = string.IsNullOrEmpty(r.MessageName) ? r.SignalKey : r.MessageName;
                return hasChannelIdentity ? $"{name} ({r.ChannelLabel})" : name;
            })
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return new WatchRowMatch(null, names);
    }

    /// <summary>true/false = 行或 DBC 确认的格式；null = 查不到（旧行且 DBC 未加载/报文已删）。</summary>
    private static bool? IsExtendedRow(DbcDocument? dbc, WatchedSignalRow row)
    {
        if (row.IsExtended is { } known) return known;
        var msg = SignalKeyResolver.FindMessageForRow(dbc, row.CanIdHex, row.MessageName);
        return msg is null ? null : SignalKeyResolver.IsExtended(msg.Id);
    }
}
