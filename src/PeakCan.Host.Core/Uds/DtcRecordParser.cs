namespace PeakCan.Host.Core.Uds;

/// <summary>Parsed 0x19/0x04 response. <see cref="Data"/> is the opaque record tail (OEM-defined layout).</summary>
public sealed record DtcSnapshotResult(
    uint Dtc, byte Status, byte RecordNumber, byte NumberOfIdentifiers, byte[] Data, byte[] Raw);

/// <summary>Parsed 0x19/0x06 response. <see cref="Data"/> is the opaque extended data record.</summary>
public sealed record DtcExtendedDataResult(uint Dtc, byte Status, byte RecordNumber, byte[] Data, byte[] Raw);

/// <summary>Entry validation shared by the UI and <see cref="UdsClient"/> (never sends on failure).</summary>
public static class DtcRecordRequest
{
    public static void Validate(uint dtc, byte recordNumber)
    {
        if (dtc > 0xFFFFFF)
            throw new ArgumentException($"DTC must be a 24-bit value (0x000000-0xFFFFFF); got 0x{dtc:X}.", nameof(dtc));
        if (recordNumber is 0x00 or 0xFF)
            throw new ArgumentException(
                $"Record number 0x{recordNumber:X2} is not supported in this phase (use 0x01-0xFE).", nameof(recordNumber));
    }
}

/// <summary>
/// Parses ISO 14229-1 0x19 sub-function 0x04 (snapshot) and 0x06 (extended data).
/// <para><see cref="UdsClient.SendRequestAsync"/> strips the positive-response SID.</para>
/// <para>
/// 0x04 payload: <c>[0x04, DTC(3), status, recordNumber, numberOfIdentifiers, data...]</c> — 7-byte header.
/// 0x06 payload: <c>[0x06, DTC(3), status, recordNumber, data...]</c> — 6-byte header.
/// </para>
/// </summary>
public static class DtcRecordParser
{
    private const int SnapshotHeaderLength = 7;
    private const int ExtendedHeaderLength = 6;

    public static DtcSnapshotResult ParseSnapshot(ReadOnlySpan<byte> response, uint expectedDtc, byte expectedRecordNumber)
    {
        if (response.Length < SnapshotHeaderLength)
            throw new UdsProtocolException(
                $"DTC snapshot response too short: {response.Length} bytes (need 7-byte header).");
        if (response[0] != 0x04)
            throw new UdsProtocolException($"DTC snapshot sub-function echo 0x{response[0]:X2} != 0x04.");

        var dtc = ReadDtc(response);
        if (dtc != expectedDtc)
            throw new UdsProtocolException($"DTC snapshot echo 0x{dtc:X6} != requested 0x{expectedDtc:X6}.");

        var status = response[4];
        var recordNumber = response[5];
        if (recordNumber != expectedRecordNumber)
            throw new UdsProtocolException(
                $"DTC snapshot recordNumber echo 0x{recordNumber:X2} != requested 0x{expectedRecordNumber:X2}.");

        var identifiers = response[6];
        var data = response[SnapshotHeaderLength..].ToArray();

        if (identifiers == 0 && data.Length != 0)
            throw new UdsProtocolException(
                $"DTC snapshot reports 0 identifiers but carries {data.Length} extra byte(s).");
        if (identifiers > 0 && data.Length == 0)
            throw new UdsProtocolException(
                $"DTC snapshot reports {identifiers} identifier(s) but carries no data.");

        return new DtcSnapshotResult(dtc, status, recordNumber, identifiers, data, response.ToArray());
    }

    public static DtcExtendedDataResult ParseExtendedData(ReadOnlySpan<byte> response, uint expectedDtc, byte expectedRecordNumber)
    {
        if (response.Length < ExtendedHeaderLength)
            throw new UdsProtocolException(
                $"DTC extended-data response too short: {response.Length} bytes (need 6-byte header).");
        if (response[0] != 0x06)
            throw new UdsProtocolException($"DTC extended-data sub-function echo 0x{response[0]:X2} != 0x06.");

        var dtc = ReadDtc(response);
        if (dtc != expectedDtc)
            throw new UdsProtocolException($"DTC extended-data echo 0x{dtc:X6} != requested 0x{expectedDtc:X6}.");

        var status = response[4];
        var recordNumber = response[5];
        if (recordNumber != expectedRecordNumber)
            throw new UdsProtocolException(
                $"DTC extended-data recordNumber echo 0x{recordNumber:X2} != requested 0x{expectedRecordNumber:X2}.");

        var data = response[ExtendedHeaderLength..].ToArray();
        return new DtcExtendedDataResult(dtc, status, recordNumber, data, response.ToArray());
    }

    private static uint ReadDtc(ReadOnlySpan<byte> r) => (uint)((r[1] << 16) | (r[2] << 8) | r[3]);
}
