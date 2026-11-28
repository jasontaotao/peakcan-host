namespace PeakCan.Host.Core.Uds;

/// <summary>One ISO 14229-1 DTC status bit (index 0-7) with its display names.</summary>
public readonly record struct DtcStatusBit(int Index, byte Mask, string IsoName, string ChineseName, bool IsSet);

/// <summary>
/// Decodes the 1-byte DTC status field into the eight ISO 14229-1 bits.
/// <para>Bit order is fixed: bit 0 = testFailed ... bit 7 = warningIndicatorRequested.</para>
/// </summary>
public static class DtcStatusDecoder
{
    private static readonly (byte Mask, string IsoName, string ChineseName)[] Table =
    [
        (0x01, "testFailed",                      "当前测试失败"),
        (0x02, "testFailedThisOperationCycle",    "本操作循环失败"),
        (0x04, "pendingDTC",                      "待定故障"),
        (0x08, "confirmedDTC",                    "已确认故障"),
        (0x10, "testNotCompletedSinceLastClear",  "自清除后未完成测试"),
        (0x20, "testFailedSinceLastClear",        "自清除后曾失败"),
        (0x40, "testNotCompletedThisOperationCycle", "本循环未完成测试"),
        (0x80, "warningIndicatorRequested",       "请求点亮故障灯"),
    ];

    /// <summary>Decode all eight bits, always in bit order 0..7.</summary>
    public static IReadOnlyList<DtcStatusBit> Decode(byte status)
    {
        var bits = new DtcStatusBit[Table.Length];
        for (int i = 0; i < Table.Length; i++)
        {
            var (mask, iso, zh) = Table[i];
            bits[i] = new DtcStatusBit(i, mask, iso, zh, (status & mask) != 0);
        }
        return bits;
    }

    /// <summary>Set bits' Chinese names joined by "、"; "无置位" when nothing is set.</summary>
    public static string ToText(byte status)
    {
        var names = Decode(status).Where(b => b.IsSet).Select(b => b.ChineseName).ToList();
        return names.Count == 0 ? "无置位" : string.Join("、", names);
    }
}
