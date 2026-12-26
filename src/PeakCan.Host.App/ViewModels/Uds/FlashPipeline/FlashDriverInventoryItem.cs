using System.IO;
using PeakCan.Host.Core.Uds.FlashPipeline;

namespace PeakCan.Host.App.ViewModels.Uds.FlashPipeline;

/// <summary>
/// 刷写驱动在刷写页的可读摘要。驱动数据来自已加载的内存快照，列表刷新不会重新解析文件。
/// </summary>
public sealed class FlashDriverInventoryItem
{
    public FlashDriverInventoryItem(FlashDriver driver)
    {
        SourceDriver = driver;
        FileName = Path.GetFileName(driver.Path);
        LoadedBytes = driver.Data.LongLength;
        SegmentCount = driver.Segments.Count;
        PayloadBytes = driver.Segments.Aggregate<Segment, ulong>(0, (sum, segment) => sum + segment.Length);
        SourceBytes = ReadSourceLength(driver.Path);
        IsSourcePresent = File.Exists(driver.Path);
        CurrentSourceFingerprint = SourceFileFingerprint.TryCapture(driver.Path, driver.SourceFingerprint);
    }

    public FlashDriver SourceDriver { get; }
    public string FileName { get; }
    public long LoadedBytes { get; }
    public int SegmentCount { get; }
    public ulong PayloadBytes { get; }
    public long? SourceBytes { get; }
    public bool IsSourcePresent { get; }
    public SourceFileFingerprint? CurrentSourceFingerprint { get; }

    public bool IsSourceStale => SourceDriver.SourceFingerprint is { } expected
                                 && !expected.Matches(CurrentSourceFingerprint);

    public string MetadataText
    {
        get
        {
            var source = SourceBytes is { } size ? $"源文件 {size:N0} 字节" : "源文件大小未知";
            var fingerprint = SourceDriver.SourceFingerprint is { } snapshot
                ? $"SHA-256 {snapshot.ShortHash}"
                : "来源指纹未记录";
            return $"{source} · 已加载 {LoadedBytes:N0} 字节 · {SegmentCount} 段 · " +
                   $"CRC32 0x{SourceDriver.Checksum:X8} · {fingerprint}";
        }
    }

    public string AddressRangeText
    {
        get
        {
            if (SourceDriver.Segments.Count == 0) return "没有有效地址段";
            var start = SourceDriver.Segments.Min(s => s.StartAddress);
            var end = SourceDriver.Segments.Max(s => s.EndAddress);
            var suffix = IsRawBinary
                ? "，裸二进制地址默认为 0x00000000，请确认 RAM 地址"
                : string.Empty;
            return $"地址范围 0x{start:X8} - 0x{end:X8}{suffix}";
        }
    }

    public string StatusText
    {
        get
        {
            if (!IsSourcePresent) return "已加载，源文件不可访问";
            if (IsSourceStale) return "源文件已变更，请重新加载";
            return "就绪";
        }
    }

    public bool IsRawBinary
    {
        get
        {
            var extension = Path.GetExtension(SourceDriver.Path);
            return !extension.Equals(".hex", StringComparison.OrdinalIgnoreCase)
                   && !extension.Equals(".ihx", StringComparison.OrdinalIgnoreCase)
                   && !extension.Equals(".s19", StringComparison.OrdinalIgnoreCase)
                   && !extension.Equals(".srec", StringComparison.OrdinalIgnoreCase)
                   && !extension.Equals(".mot", StringComparison.OrdinalIgnoreCase);
        }
    }

    private static long? ReadSourceLength(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : null;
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
