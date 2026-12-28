using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using PeakCan.Host.Core.HIL.Regression;
using PeakCan.Host.Infrastructure.HIL;
using static PeakCan.Host.Core.HIL.Regression.HilEvidenceZip;

namespace PeakCan.Host.App.Services.HilHistory;

internal static class HilEvidenceFile
{
    internal const string Filter = "HIL 证据包 (*.zip)|*.zip";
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
        var (format, json) = HilEvidenceZip.Read(stream, ct);
        return format switch
        {
            CiFormat => new HilCiDocument(HilCiEvidence.Read(json, ct)),
            TimingFormat => Deserialize<HilTimingEvidence>(json).Review(ct),
            _ => Deserialize<HilEvidenceSession>(json).Review(ct)
        };
    }

    private static T Deserialize<T>(byte[] data) where T : class =>
        JsonSerializer.Deserialize<T>(data, Options) ?? throw new InvalidDataException("证据包内容为空。");

    internal static Task WriteAsync(string path, HilEvidenceSession session, bool htmlOnly, HilRunDetail detail,
        CancellationToken ct)
        => Task.Run(() =>
        {
            ArgumentNullException.ThrowIfNull(detail);
            Write(path, Format, session.Version, session,
            HilEvidenceReport.Render(session.Review(ct), detail, ct),
            htmlOnly, ct);
        }, ct);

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
            HilEvidenceZip.Write(output, format, version, json, report);
        }, overwrite: true, ct);
    }
}
