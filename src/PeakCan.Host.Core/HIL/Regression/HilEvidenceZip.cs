using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace PeakCan.Host.Core.HIL.Regression;

internal static class HilEvidenceZip
{
    internal const int JsonLimit = 12 * 1024 * 1024;
    internal const int ReportLimit = 8 * 1024 * 1024;
    internal const int ArchiveLimit = 24 * 1024 * 1024;
    internal const string Format = "peakcan.hil.evidence";
    internal const string TimingFormat = "peakcan.hil.timing";
    private sealed record Manifest(string Format, int Version, string EvidenceSha256, string ReportSha256);

    internal const string CiFormat = "peakcan.hil.ci";
    private static readonly JsonSerializerOptions Options = new(HilRegressionFile.BaselineOptions)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    internal static (string Format, byte[] Json) Read(Stream stream, CancellationToken ct)
    {
        if (stream.Length is <= 0 or > ArchiveLimit)
            throw new InvalidDataException("证据包为空或超过 24 MiB。");
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        // 只在内存读取固定条目。拒绝重复项、额外目录和外部路径，绝不解压到磁盘或打开内嵌页面。
        if (zip.Entries.Count != 3) throw new InvalidDataException("证据包条目缺失或多余。");
        var manifest = JsonSerializer.Deserialize<Manifest>(ReadEntry("manifest.json", 2048), Options);
        if (manifest is not { Version: 1, Format: Format or TimingFormat or CiFormat })
            throw new InvalidDataException("不是受支持的 HIL 证据包版本。");
        var json = ReadEntry("evidence.json", JsonLimit);
        if (Hash(json) != manifest.EvidenceSha256 || Hash(ReadEntry("report.html", ReportLimit)) != manifest.ReportSha256)
            throw new InvalidDataException("证据包完整性校验失败，请重新获取文件。");
        ct.ThrowIfCancellationRequested();
        return (manifest.Format, json);

        byte[] ReadEntry(string name, int max)
        {
            ct.ThrowIfCancellationRequested();
            var item = zip.GetEntry(name);
            if (item is null || item.Length <= 0 || item.Length > max)
                throw new InvalidDataException($"证据包缺少 {name} 或文件大小无效。");
            using var input = item.Open();
            var data = new byte[(int)item.Length];
            input.ReadExactly(data);
            if (input.ReadByte() >= 0) throw new InvalidDataException("证据包条目长度无效。");
            return data;
        }
    }

    internal static void Write(Stream output, string format, int version, byte[] json, byte[] report)
    {
        if (report.Length > ReportLimit) throw new InvalidDataException("HTML 报告超过 8 MiB。");
        if (json.Length > JsonLimit) throw new InvalidDataException("证据数据超过 12 MiB，请减少轮次或关闭 HEX 后重试。");
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        Add(zip, "manifest.json", JsonSerializer.SerializeToUtf8Bytes(
            new Manifest(format, version, Hash(json), Hash(report)), Options));
        Add(zip, "evidence.json", json);
        Add(zip, "report.html", report);
    }

    private static void Add(ZipArchive zip, string name, byte[] data)
    {
        using var stream = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
        stream.Write(data);
    }

    internal static bool ValidHex(string hex)
    {
        if (hex.Length == 0) return true;
        if (hex.Length > 191 || hex.Length % 3 != 2) return false;
        for (var i = 0; i < hex.Length; i++)
            if (i % 3 == 2 ? hex[i] != ' ' : !char.IsAsciiHexDigit(hex[i])) return false;
        return true;
    }

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
}
