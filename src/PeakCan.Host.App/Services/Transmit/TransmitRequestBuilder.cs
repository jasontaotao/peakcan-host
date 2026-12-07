using System.Globalization;
using System.Linq;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.HIL.Core.J1939;
using PeakCan.Host.App.Models;
using PeakCan.Host.App.Services;
using PeakCan.Host.Core.J1939;

namespace PeakCan.Host.App.Services.Transmit;

/// <summary>一行构建出的发送意图：Raw/DBC 是帧，J1939 是 TP 规格（单帧行也走 <see cref="Frame"/>）。</summary>
internal sealed record TransmitRequest(CanFrame? Frame, J1939TransmitSpec? J1939, string? Error)
{
    public bool IsSuccess => Error is null;
}

internal static class TransmitRequestBuilder
{
    public static TransmitRequest Build(
        TransmitRow row, DbcService dbc, DbcEncodeService encoder, bool cyclic = false)
    {
        return row.Kind switch
        {
            TransmitRowKind.Raw => BuildRaw(row),
            TransmitRowKind.Dbc => BuildDbc(row, dbc, encoder),
            TransmitRowKind.J1939 => BuildJ1939(row, cyclic),
            _ => new TransmitRequest(null, null, $"未知行类型：{row.Kind}"),
        };
    }

    private static TransmitRequest BuildRaw(TransmitRow row)
    {
        var max = row.IsExtended ? 0x1FFFFFFFu : 0x7FFu;
        if (row.RawId > max)
            return new(null, null, $"ID 0x{row.RawId:X} 超出{(row.IsExtended ? "扩展" : "标准")}帧上限");

        byte[] bytes;
        try { bytes = ParseHex(row.DataHex); }
        catch (FormatException ex) { return new(null, null, $"数据无效：{ex.Message}"); }

        if (row.IsRtr && row.IsFd)
            return new(null, null, "RTR 不适用于 CAN FD");
        if (!row.IsFd && bytes.Length > 8)
            return new(null, null, $"非 FD 数据不能超过 8 字节（当前 {bytes.Length}）");
        if (row.IsFd && bytes.Length > 64)
            return new(null, null, $"FD 数据不能超过 64 字节（当前 {bytes.Length}）");

        var canId = new CanId(row.RawId, row.IsExtended ? FrameFormat.Extended : FrameFormat.Standard);
        var flags = FrameFlags.None;
        if (row.IsFd) flags |= FrameFlags.Fd;
        if (row.IsRtr) flags |= FrameFlags.Rtr;
        if (row.IsBitRateSwitch) flags |= FrameFlags.BitRateSwitch;
        if (row.IsErrorStateIndicator) flags |= FrameFlags.ErrorStateIndicator;
        return new(new CanFrame(canId, bytes, flags, ChannelId.None, default), null, null);
    }

    private static TransmitRequest BuildDbc(
        TransmitRow row, DbcService dbc, DbcEncodeService encoder)
    {
        var message = dbc.Current?.Messages
            .FirstOrDefault(m => string.Equals(m.Name, row.DbcMessageName, StringComparison.Ordinal));
        if (message is null)
            return new(null, null, $"DBC 消息不存在：{row.DbcMessageName}");

        // 空白值表示「该信号不编码」——与 Encode 的「不在输入里就留 0」语义一致。
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var signal in row.SignalValues)
        {
            if (signal.Value.HasValue) values[signal.Name] = signal.Value.Value;
        }

        try
        {
            var payload = encoder.Encode(message, values);
            return new(DbcFrameFactory.Create(message, payload), null, null);
        }
        catch (DbcSignalEncodeException ex)
        {
            return new(null, null, ex.Message);
        }
        catch (ArgumentException ex)
        {
            return new(null, null, ex.Message);
        }
    }

    private static TransmitRequest BuildJ1939(TransmitRow row, bool cyclic)
    {
        if (!TryParseHexUInt32(row.PgnHex, out var pgn))
            return new(null, null, $"PGN 无效：{row.PgnHex}");
        // J1939Id.Compose 对超范围 PGN 抛异常；周期 tick 路径没人接就是崩溃，
        // 所以在构建阶段按行拒绝（spec §4.2：校验失败只写行状态）。
        if (pgn > 0x3FFFF)
            return new(null, null, $"PGN 超出 18 位范围（最大 0x3FFFF，当前 0x{pgn:X}）");
        if (J1939Id.IsPdu1Pgn(pgn) && (pgn & 0xFF) != 0)
            return new(null, null, $"PDU1 PGN 低 8 位必须为 0（当前 0x{pgn:X}）");
        if (!byte.TryParse(row.Priority, NumberStyles.Integer, CultureInfo.InvariantCulture, out var priority)
            || priority > 7)
            return new(null, null, $"优先级无效：{row.Priority}");
        if (!TryParseHexByte(row.SourceAddressHex, out var sa))
            return new(null, null, $"源地址无效：{row.SourceAddressHex}");

        byte? da = null;
        if (!string.IsNullOrWhiteSpace(row.DestinationAddressHex))
        {
            if (!TryParseHexByte(row.DestinationAddressHex, out var parsed))
                return new(null, null, $"目标地址无效：{row.DestinationAddressHex}");
            da = parsed;
        }

        byte[] payload;
        try { payload = ParseHex(row.PayloadHex); }
        catch (FormatException ex) { return new(null, null, $"载荷无效：{ex.Message}"); }

        // TP 会话由 J1939TpLayer 走活动通道，行通道对它没有意义。指定了就报错，
        // 而不是悄悄忽略——用户以为发在 A 通道、实际发在 B 通道比发送失败更糟。
        if (row.TpMode is TpMode.Bam or TpMode.RtsCts && row.Channel is { } tpChannel)
            return new(null, null, $"J1939 TP 只走活动通道，行通道必须留空（当前 {tpChannel}）");

        if (row.TpMode == TpMode.RtsCts && da is null)
            return new(null, null, "RTS-CTS 模式必须提供目标地址（DA）");

        // BAM 是广播（TP.CM.BAM 的 PS 固定为广播地址）。带单播 DA 时用户会以为
        // 只发给某个节点，实际全网都会收到——明确拒绝而不是悄悄忽略 DA。
        if (row.TpMode == TpMode.Bam && da is not (null or 0xFF))
            return new(null, null, $"BAM 是广播，目标地址（DA）必须留空或 0xFF（当前 0x{da:X2}）");

        if (row.TpMode == TpMode.Single)
        {
            if (payload.Length is < 1 or > 8)
                return new(null, null, $"单帧载荷必须 1–8 字节（当前 {payload.Length}）");
            if (J1939Id.IsPdu1Pgn(pgn) && da is null)
                return new(null, null, "PDU1 PGN 必须提供目标地址（DA）");
            if (!J1939Id.IsPdu1Pgn(pgn) && da is not null)
                return new(null, null, "PDU2 PGN 不允许目标地址（DA）");
            // spec §4.2：PDU2 是广播周期报文，单帧周期没有合法目的地址语义。
            if (cyclic && !J1939Id.IsPdu1Pgn(pgn))
                return new(null, null, "单帧 + PDU2 不允许周期发送；如需周期请改用 BAM（>8 字节）或 PDU1 PGN");
        }
        else
        {
            if (payload.Length <= 8)
                return new(null, null, $"TP 模式载荷必须大于 8 字节（当前 {payload.Length}）；≤8 字节请选择单帧模式");
            var maxPayload = new J1939TpOptions().MaxPayloadBytes;
            if (payload.Length > maxPayload)
                return new(null, null, $"载荷超过 TP 上限 {maxPayload} 字节");
        }

        return new(null, new J1939TransmitSpec(pgn, priority, sa, da, payload, row.TpMode), null);
    }

    /// <summary>
    /// TP 会话的互斥键：BAM 同 (PGN, SA)、RTS-CTS 同 (SA, DA) 不能同时进行，
    /// 否则帧会交错。单帧与非法字段返回 null（由 Build 报具体错误）。
    /// </summary>
    internal static string? TpKey(TransmitRow row)
    {
        if (row.Kind != TransmitRowKind.J1939 || row.TpMode == TpMode.Single) return null;
        if (!TryParseHexUInt32(row.PgnHex, out var pgn)) return null;
        if (!TryParseHexByte(row.SourceAddressHex, out var sa)) return null;
        if (row.TpMode == TpMode.Bam) return $"BAM:{pgn}:{sa}";
        return TryParseHexByte(row.DestinationAddressHex, out var da) ? $"RTS:{sa}:{da}" : null;
    }

    /// <summary>同一批行内部（或与已在运行的键）冲突的 TP 行 → 冲突键。</summary>
    internal static Dictionary<TransmitRow, string> FindDuplicateTpRows(
        IEnumerable<TransmitRow> rows, IEnumerable<string>? alreadyActive = null)
    {
        var seen = new HashSet<string>(alreadyActive ?? [], StringComparer.Ordinal);
        var duplicates = new Dictionary<TransmitRow, string>();
        foreach (var row in rows)
        {
            var key = TpKey(row);
            if (key is null) continue;
            if (!seen.Add(key)) duplicates[row] = key;
        }
        return duplicates;
    }

    private static byte[] ParseHex(string text)
    {
        var stripped = (text ?? "").Replace(" ", "").Replace("-", "");
        if (stripped.Length == 0) throw new FormatException("hex 为空");
        if ((stripped.Length & 1) == 1) stripped = "0" + stripped;
        var bytes = new byte[stripped.Length / 2];
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = Convert.ToByte(stripped.Substring(i * 2, 2), 16);
        return bytes;
    }

    private static bool TryParseHexUInt32(string? text, out uint value)
    {
        var s = (text ?? "").Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryParseHexByte(string? text, out byte value)
    {
        var s = (text ?? "").Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return byte.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }
}

internal sealed record J1939TransmitSpec(
    uint Pgn, byte Priority, byte Sa, byte? Da, byte[] Payload, TpMode Mode);
