namespace PeakCan.Host.Core.Uds.FlashPipeline;

/// <summary>
/// Wraps any step failure with the structured context the report needs (step, service,
/// address, block, NRC, raw response). Deriving from UdsException keeps existing narrow
/// catches working.
/// </summary>
public sealed class FlashStepException : UdsException
{
    public int StepIndex { get; }
    public FlashStepKind Kind { get; }
    public byte? Service { get; }
    public uint? Address { get; }
    public byte? BlockIndex { get; }
    public byte? Nrc { get; }
    public byte[]? RawResponse { get; }

    public FlashStepException(
        int stepIndex, FlashStepKind kind, string message, Exception inner,
        byte? service = null, uint? address = null, byte? blockIndex = null,
        byte? nrc = null, byte[]? raw = null)
        : base(message, inner)
    {
        StepIndex = stepIndex;
        Kind = kind;
        Service = service;
        Address = address;
        BlockIndex = blockIndex;
        Nrc = nrc;
        RawResponse = raw;
    }
}
