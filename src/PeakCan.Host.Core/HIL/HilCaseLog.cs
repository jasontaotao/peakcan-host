namespace PeakCan.Host.Core.HIL;

/// <summary>A finalized ASC capture. Channels maps physical handles to the actual ASC channel numbers.</summary>
public sealed record HilCaseLog(string FileName, string Sha256, ulong OriginUs,
    IReadOnlyDictionary<ushort, ushort> Channels)
{
    public IReadOnlyDictionary<int, HilStepTiming>? Steps { get; init; }

    public static double ElapsedMicroseconds(ulong timestamp, ulong origin)
        => timestamp >= origin ? timestamp - origin : -(double)(origin - timestamp);
}
