using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using PeakCan.Host.Infrastructure.HIL;

namespace PeakCan.Host.App.Services.HilHistory;

internal static class HilEvidenceFile
{
    internal const string Filter = "HIL 证据包 (*.zip)|*.zip";
    private const int JsonLimit = 12 * 1024 * 1024;
    private const int ReportLimit = 8 * 1024 * 1024;
    private const int ArchiveLimit = 24 * 1024 * 1024;
    private const string Format = "peakcan.hil.evidence";
    private const string TimingFormat = "peakcan.hil.timing";
    private sealed record Manifest(string Format, int Version, string EvidenceSha256, string ReportSha256);

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        IgnoreReadOnlyProperties = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        MaxDepth = 24,
        Converters = { new EvidenceTextConverter() }
    };

    // 避免将异常长的单个字段带到 WPF 的文本布局和提示框中。
    private sealed class EvidenceTextConverter : JsonConverter<string>
    {
        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.GetString() is { Length: <= HilEvidenceSession.MaxText } s
                ? s : throw new JsonException("证据文本过长。");

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
            => writer.WriteStringValue(value);
    }

    internal static async Task<HilEvidenceDocument> ReadAsync(string path, CancellationToken ct) =>
        await ReadPackageAsync(path, ct).ConfigureAwait(false) as HilEvidenceDocument
            ?? throw new InvalidDataException("此文件不是故障证据包。");

    internal static Task<HilImportedEvidence> ReadPackageAsync(string path, CancellationToken ct)
        => Task.Run(() => Read(path, ct), ct);

    private static HilImportedEvidence Read(string path, CancellationToken ct)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is <= 0 or > ArchiveLimit)
            throw new InvalidDataException("证据包为空或超过 24 MiB。");
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        // 只在内存读取固定条目。拒绝重复项、额外目录和外部路径，绝不解压到磁盘或打开内嵌页面。
        if (zip.Entries.Count != 3) throw new InvalidDataException("证据包条目缺失或多余。");
        var manifest = Deserialize<Manifest>(ReadEntry("manifest.json", 2048));
        if ((manifest.Format, manifest.Version) is not ((Format, HilEvidenceSession.CurrentVersion)
            or (TimingFormat, HilTimingEvidence.CurrentVersion)))
            throw new InvalidDataException("不是受支持的 HIL 证据包版本。");
        var json = ReadEntry("evidence.json", JsonLimit);
        if (Hash(json) != manifest.EvidenceSha256 || Hash(ReadEntry("report.html", ReportLimit)) != manifest.ReportSha256)
            throw new InvalidDataException("证据包完整性校验失败，请重新获取文件。");
        ct.ThrowIfCancellationRequested();
        if (manifest.Format == TimingFormat) return Deserialize<HilTimingEvidence>(json).Review(ct);
        return Deserialize<HilEvidenceSession>(json).Review(ct);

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

    private static T Deserialize<T>(byte[] data) where T : class =>
        JsonSerializer.Deserialize<T>(data, Options) ?? throw new InvalidDataException("证据包内容为空。");

    internal static Task WriteAsync(string path, HilEvidenceSession session, bool htmlOnly, CancellationToken ct)
        => Task.Run(() => Write(path, Format, session.Version, session, HilEvidenceReport.Render(session.Review(ct), ct),
            htmlOnly, ct), ct);

    internal static Task WriteTimingAsync(string path, HilTimingExport snapshot, bool htmlOnly, CancellationToken ct)
        => Task.Run(() =>
        {
            var session = snapshot.Capture(ct);
            Write(path, TimingFormat, session.Version, session, HilEvidenceReport.Render(session.Review(ct), ct),
                htmlOnly, ct);
        }, ct);

    private static void Write<T>(string path, string format, int version, T session, byte[] report, bool htmlOnly,
        CancellationToken ct)
    {
        if (report.Length > ReportLimit) throw new InvalidDataException("HTML 报告超过 8 MiB。");
        HilAtomicFile.Write(path, output =>
        {
            if (htmlOnly)
            {
                output.Write(report);
                return;
            }
            var json = JsonSerializer.SerializeToUtf8Bytes(session, Options);
            if (json.Length > JsonLimit) throw new InvalidDataException("证据数据超过 12 MiB，请取消 HEX 或返回报文后重试。");
            using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
            Add(zip, "manifest.json", JsonSerializer.SerializeToUtf8Bytes(
                new Manifest(format, version, Hash(json), Hash(report)), Options));
            Add(zip, "evidence.json", json);
            Add(zip, "report.html", report);
        }, overwrite: true, ct);
    }

    private static void Add(ZipArchive zip, string name, byte[] data)
    {
        using var stream = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
        stream.Write(data);
    }

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
}
