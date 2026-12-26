using System.IO;
using PeakCan.Host.Core.Uds.FlashPipeline;

namespace PeakCan.Host.App.ViewModels.Uds.FlashPipeline;

/// <summary>
/// 固件文件在刷写页的可读摘要。它只读取已经解析到内存中的段，不会在列表渲染时重新解析文件。
/// </summary>
public sealed class FirmwareInventoryItem
{
    public FirmwareInventoryItem(FirmwareFile file)
        : this(file, null, false)
    {
    }

    internal FirmwareInventoryItem(
        FirmwareFile file,
        SourceFileFingerprint? currentSourceFingerprint,
        bool useProvidedFingerprint)
    {
        SourceFile = file;
        FileName = Path.GetFileName(file.Path);
        FormatText = UdsDisplayText.FirmwareFormatText(file.Format);
        SegmentCount = file.Segments.Count;
        PayloadBytes = file.Segments.Aggregate<Segment, ulong>(0, (sum, segment) => sum + segment.Length);
        SourceBytes = ReadSourceLength(file.Path);
        IsSourcePresent = System.IO.File.Exists(file.Path);
        CurrentSourceFingerprint = useProvidedFingerprint
            ? currentSourceFingerprint
            : SourceFileFingerprint.TryCapture(file.Path, file.SourceFingerprint);
    }

    public FirmwareFile SourceFile { get; }
    public string FileName { get; }
    public string FormatText { get; }
    public int SegmentCount { get; }
    public ulong PayloadBytes { get; }
    public long? SourceBytes { get; }
    public bool IsSourcePresent { get; }
    public SourceFileFingerprint? CurrentSourceFingerprint { get; }

    public bool IsSourceStale => SourceFile.SourceFingerprint is { } expected
                                 && !expected.Matches(CurrentSourceFingerprint);

    public string MetadataText
    {
        get
        {
            var source = SourceBytes is { } size ? $"源文件 {size:N0} 字节" : "源文件大小未知";
            var checksum = SegmentCount == 1
                ? $"CRC32 0x{SourceFile.Segments[0].Crc32:X8}"
                : $"{SegmentCount} 段 CRC32";
            var fingerprint = SourceFile.SourceFingerprint is { } snapshot
                ? $"SHA-256 {snapshot.ShortHash}"
                : "来源指纹未记录";
            return $"{FormatText} · {source} · 载荷 {PayloadBytes:N0} 字节 · {checksum} · {fingerprint}";
        }
    }

    public string AddressRangeText
    {
        get
        {
            if (SourceFile.Segments.Count == 0) return "没有有效地址段";
            var start = SourceFile.Segments.Min(s => s.StartAddress);
            var end = SourceFile.Segments.Max(s => s.EndAddress);
            var suffix = SourceFile.Format == FirmwareFormat.RawBinary
                ? "，裸二进制目标地址可在下方调整"
                : string.Empty;
            return $"地址范围 0x{start:X8} - 0x{end:X8}{suffix}";
        }
    }

    public string StatusText
    {
        get
        {
            if (!IsSourcePresent) return "已解析，源文件不可访问";
            if (IsSourceStale) return "源文件已变更，请重新加载";
            return "就绪";
        }
    }

    private static long? ReadSourceLength(string path)
    {
        try
        {
            return System.IO.File.Exists(path) ? new FileInfo(path).Length : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
