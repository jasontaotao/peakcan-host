namespace PeakCan.Host.Core.Uds;

/// <summary>One DTC record: 3-byte code + 1-byte status.</summary>
public readonly record struct DtcRecord(uint Code, byte Status);

/// <summary>Parsed 0x19/0x02 response.</summary>
public sealed record DtcByStatusMaskResult(byte AvailabilityMask, IReadOnlyList<DtcRecord> Records);

/// <summary>
/// Parses ISO 14229-1 0x19 sub-function 0x02 (reportDTCByStatusMask) responses.
/// <para>
/// <see cref="UdsClient.SendRequestAsync"/> strips the positive-response SID, so the
/// payload is <c>[0x02, availabilityMask, DTC(3B), status, ...]</c>.
/// </para>
/// </summary>
public static class DtcResponseParser
{
    public static DtcByStatusMaskResult ParseReportDtcByStatusMask(ReadOnlySpan<byte> response)
    {
        if (response.Length < 2)
            throw new UdsProtocolException(
                $"DTC response too short: {response.Length} bytes (need 0x02 echo + availability mask).");

        if (response[0] != 0x02)
            throw new UdsProtocolException(
                $"DTC response sub-function echo 0x{response[0]:X2} != 0x02.");

        var records = new List<DtcRecord>();
        int offset = 2;
        for (; offset + 4 <= response.Length; offset += 4)
        {
            uint code = (uint)((response[offset] << 16) | (response[offset + 1] << 8) | response[offset + 2]);
            records.Add(new DtcRecord(code, response[offset + 3]));
        }

        if (offset != response.Length)
            throw new UdsProtocolException(
                $"DTC response truncated: {response.Length - offset} trailing byte(s).");

        return new DtcByStatusMaskResult(response[1], records);
    }
}
