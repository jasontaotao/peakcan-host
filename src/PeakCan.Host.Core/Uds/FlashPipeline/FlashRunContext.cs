using System.Collections.Immutable;
using System.Collections.ObjectModel;
using PeakCan.HIL.Core.Uds.IsoTp;

namespace PeakCan.Host.Core.Uds.FlashPipeline;

/// <summary>
/// One address-contiguous firmware region frozen for a single flash run.
/// <see cref="Data"/> is immutable, so post-freeze edits to the source
/// <see cref="Segment"/> buffer can never leak into an in-flight run.
/// </summary>
/// <param name="StartAddress">Target memory address carried from the parsed file.</param>
/// <param name="Data">Immutable payload bytes for this region.</param>
public sealed record FirmwareImageSegment(uint StartAddress, ImmutableArray<byte> Data);

/// <summary>
/// One firmware file frozen for a single flash run: source path plus its ordered,
/// deep-copied segments. Mirrors <see cref="FirmwareFile"/> without the format tag —
/// the executor never needs it after parsing.
/// </summary>
/// <param name="Path">Source file path, kept only for display and reporting.</param>
/// <param name="Segments">Frozen segments in parse order.</param>
public sealed record FirmwareImageFile(string Path, IReadOnlyList<FirmwareImageSegment> Segments);

/// <summary>
/// One flash-driver file frozen for a single flash run: source path, the raw file
/// bytes, and the ordered, deep-copied segments. Mirrors <see cref="FlashDriver"/>.
/// The raw bytes matter for raw-binary drivers, whose segment list is empty and whose
/// download falls back to <c>FlashDriver.Data</c> in the executor.
/// </summary>
/// <param name="Path">Source file path, kept only for display and reporting.</param>
/// <param name="Data">Raw file bytes as read by the operator (defensive copy on freeze).</param>
/// <param name="Segments">Frozen driver segments in parse order.</param>
public sealed record FlashDriverImage(
    string Path,
    ImmutableArray<byte> Data,
    IReadOnlyList<FirmwareImageSegment> Segments)
{
    /// <summary>Source content captured when the driver was loaded, if available.</summary>
    public SourceFileFingerprint? SourceFingerprint { get; init; }
}

/// <summary>
/// Immutable, once-per-run snapshot of every input a flash run reads. Built by
/// <see cref="Create"/> before the secondary stack exists; all execution paths must
/// consume this instance and never the live profile.
/// <para>Rules enforced at construction:</para>
/// <list type="bullet">
/// <item>Every <c>byte[]</c> is deep-copied. Mutating a source <see cref="Segment"/>,
/// <see cref="FirmwareImage"/> or driver buffer after <see cref="Create"/> returns
/// cannot affect the run.</item>
/// <item><see cref="Segments"/> flattens all files in file order, then segment order —
/// exactly the ordering of <c>FlashPanelViewModel.SegmentAtIndex</c>, so a step's
/// <c>SegmentIndex</c> keeps its meaning. Legacy <c>FirmwarePath</c> files are appended
/// after the profile's files and are never referenced by <c>SegmentIndex</c>.</item>
/// <item><see cref="FirmwareByStep"/> is keyed by the <b>0-based index into the enabled
/// step list</b> (the same list <see cref="Steps"/> snapshots, the one the App's
/// <c>ToSnapshot</c> produces) — not by the profile-wide step index.</item>
/// <item>The manual security-access key travels inside <see cref="FlashStepSnapshot"/>
/// in memory only; this type must never be serialized into logs or reports.</item>
/// </list>
/// </summary>
public sealed class FlashRunContext
{
    private FlashRunContext(
        Guid runId,
        IReadOnlyList<FlashStepSnapshot> steps,
        IReadOnlyList<FirmwareImageFile> firmwareFiles,
        IReadOnlyList<FirmwareImageSegment> segments,
        IReadOnlyDictionary<int, FirmwareImage> firmwareByStep,
        FlashDriver? flashDriver,
        CanIdConfig programmingCanId,
        bool autoResetOnFailure)
    {
        RunId = runId;
        Steps = steps;
        FirmwareFiles = firmwareFiles;
        Segments = segments;
        FirmwareByStep = firmwareByStep;
        FlashDriver = flashDriver;
        ProgrammingCanId = programmingCanId;
        AutoResetOnFailure = autoResetOnFailure;
    }

    /// <summary>Correlation id for this run; also stamped on the run result and report.</summary>
    public Guid RunId { get; }

    /// <summary>Enabled steps, in execution order.</summary>
    public IReadOnlyList<FlashStepSnapshot> Steps { get; }

    /// <summary>Frozen firmware files, in profile order.</summary>
    public IReadOnlyList<FirmwareImageFile> FirmwareFiles { get; }

    /// <summary>
    /// All firmware segments flattened across <see cref="FirmwareFiles"/> (file order,
    /// then segment order) — the frozen equivalent of <c>FlashPanelViewModel.SegmentAtIndex</c>.
    /// Files parsed from the legacy <c>FirmwarePath</c> are appended after the profile's
    /// <c>FirmwareFiles</c>, so <c>SegmentIndex</c> values (which only address profile files)
    /// keep their meaning.
    /// </summary>
    public IReadOnlyList<FirmwareImageSegment> Segments { get; }

    /// <summary>
    /// Firmware parsed for <c>DownloadTransfer</c> steps, keyed by the 0-based index into
    /// the enabled step list (matching <see cref="Steps"/>).
    /// </summary>
    public IReadOnlyDictionary<int, FirmwareImage> FirmwareByStep { get; }

    /// <summary>Frozen flash driver, or <see langword="null"/> when none is configured.</summary>
    public FlashDriver? FlashDriver { get; }

    /// <summary>
    /// Programming-session CAN ids. <see cref="CanIdConfig"/> is an immutable record, so
    /// holding the caller's instance is already a safe freeze.
    /// </summary>
    public CanIdConfig ProgrammingCanId { get; }

    /// <summary>Whether a failed run should attempt an ECU reset (frozen at start time).</summary>
    public bool AutoResetOnFailure { get; }

    /// <summary>
    /// Freezes the given run inputs into a context. See the type-level rules: all byte
    /// arrays are deep-copied, segments are flattened file-then-segment, and
    /// <paramref name="firmwareByStep"/> keys are enabled-step indexes.
    /// </summary>
    /// <param name="runId">Correlation id for this run.</param>
    /// <param name="steps">Enabled steps in execution order.</param>
    /// <param name="files">Firmware files to freeze.</param>
    /// <param name="driver">Flash driver to freeze, or <see langword="null"/>.</param>
    /// <param name="firmwareByStep">Per-step parsed firmware, keyed by enabled-step index.</param>
    /// <param name="programmingCanId">Programming-session CAN ids.</param>
    /// <param name="autoResetOnFailure">Whether to reset the ECU after a failed run.</param>
    public static FlashRunContext Create(
        Guid runId,
        IReadOnlyList<FlashStepSnapshot> steps,
        IReadOnlyList<FirmwareImageFile> files,
        FlashDriverImage? driver,
        IReadOnlyDictionary<int, FirmwareImage> firmwareByStep,
        CanIdConfig programmingCanId,
        bool autoResetOnFailure)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(firmwareByStep);
        ArgumentNullException.ThrowIfNull(programmingCanId);

        var frozenSteps = steps.ToArray();

        var frozenFiles = new List<FirmwareImageFile>(files.Count);
        var flattenedSegments = new List<FirmwareImageSegment>();
        foreach (var file in files)
        {
            if (file is null)
                throw new ArgumentException("Firmware file entries must not be null.", nameof(files));

            var segments = new List<FirmwareImageSegment>(file.Segments.Count);
            foreach (var segment in file.Segments)
            {
                if (segment is null)
                    throw new ArgumentException("Firmware segment entries must not be null.", nameof(files));

                var frozen = FreezeSegment(segment.StartAddress, segment.Data, nameof(files));
                segments.Add(frozen);
                flattenedSegments.Add(frozen);
            }

            frozenFiles.Add(new FirmwareImageFile(file.Path, segments));
        }

        var frozenFirmwareByStep = new Dictionary<int, FirmwareImage>(firmwareByStep.Count);
        foreach (var (stepIndex, image) in firmwareByStep)
        {
            if (image is null)
                throw new ArgumentException("Firmware images must not be null.", nameof(firmwareByStep));

            frozenFirmwareByStep[stepIndex] = new FirmwareImage
            {
                Data = CopyOrThrow(image.Data, nameof(firmwareByStep)),
                Length = image.Length,
            };
        }

        var frozenDriver = driver is null ? null : FreezeDriver(driver);

        return new FlashRunContext(
            runId,
            frozenSteps,
            frozenFiles.AsReadOnly(),
            flattenedSegments.AsReadOnly(),
            new ReadOnlyDictionary<int, FirmwareImage>(frozenFirmwareByStep),
            frozenDriver,
            programmingCanId,
            autoResetOnFailure);
    }

    private static FirmwareImageSegment FreezeSegment(
        uint startAddress, ImmutableArray<byte> data, string paramName)
    {
        if (data.IsDefault)
            throw new ArgumentException("Firmware segment data must be initialized.", paramName);

        return new FirmwareImageSegment(startAddress, ImmutableArray.Create(data.ToArray()));
    }

    /// <summary>
    /// Rebuilds the frozen driver from the image. <see cref="FlashDriver.Data"/> is a
    /// defensive copy of the raw file bytes (not an aggregate of the segments), so a
    /// raw-binary driver with no parsed segments still downloads its original payload.
    /// </summary>
    private static FlashDriver FreezeDriver(FlashDriverImage driver)
    {
        var rawData = CopyOrThrow(driver.Data, nameof(driver));

        var segments = new List<Segment>(driver.Segments.Count);
        foreach (var segment in driver.Segments)
        {
            if (segment is null)
                throw new ArgumentException("Driver segment entries must not be null.", nameof(driver));

            segments.Add(new Segment(segment.StartAddress, CopyOrThrow(segment.Data, nameof(driver))));
        }

        return new FlashDriver(driver.Path, rawData)
        {
            Segments = segments,
            SourceFingerprint = driver.SourceFingerprint,
        };
    }

    private static byte[] CopyOrThrow(ImmutableArray<byte> data, string paramName)
    {
        if (data.IsDefault)
            throw new ArgumentException("Firmware data must be initialized.", paramName);

        return data.ToArray();
    }

    private static byte[] CopyOrThrow(byte[] data, string paramName)
        => data is null
            ? throw new ArgumentException("Firmware data must not be null.", paramName)
            : (byte[])data.Clone();
}
