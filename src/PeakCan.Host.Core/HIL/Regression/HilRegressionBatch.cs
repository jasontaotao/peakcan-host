using System.Text.Json;

namespace PeakCan.Host.Core.HIL.Regression;

// 同批次只允许同一套件、输入和版本。单轮文件继续使用原有的 v1 格式。
internal sealed record HilRegressionBatch(string Scope, HilRegressionSnapshot[] Runs)
{
    internal const int MaxRuns = 50;
    private const int SizeLimit = 32 * 1024 * 1024;
    private sealed record Payload(int Schema, string Scope, HilRegressionSnapshot[] Runs);

    internal string Version => Runs[0].Version;
    internal string Fingerprint => Runs[0].Fingerprint;

    internal static HilRegressionBatch Read(Stream stream)
    {
        if (stream.Length is 0 or > SizeLimit) throw new InvalidDataException("回归批次文件大小无效。");
        using var document = JsonDocument.Parse(stream);
        return Read(document.RootElement, stream.Length);
    }

    internal static HilRegressionBatch Read(JsonElement root, long length)
    {
        if (length is 0 or > SizeLimit) throw new InvalidDataException("回归批次文件大小无效。");
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("Schema", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var schema))
            throw new InvalidDataException("缺少回归快照版本。");

        HilRegressionBatch batch;
        if (schema == 1)
        {
            var single = HilRegressionFile.Read(root, length);
            batch = new(single.Scope, [single.Snapshot]);
        }
        else
        {
            if (schema != 2 || !root.TryGetProperty(nameof(Runs), out var runs) ||
                runs.ValueKind != JsonValueKind.Array || runs.GetArrayLength() is < 2 or > MaxRuns)
                throw new InvalidDataException("回归批次版本或轮数无效。");
            var payload = root.Deserialize<Payload>(HilRegressionFile.BaselineOptions)!;
            batch = new(payload.Scope, payload.Runs);
        }
        batch.Validate();
        return batch;
    }

    internal void Write(Stream stream)
    {
        Validate();
        if (Runs.Length == 1)
        {
            HilRegressionFile.Write(stream, Scope, Runs[0]);
            return;
        }
        JsonSerializer.Serialize(stream, new Payload(2, Scope, Runs), HilRegressionFile.BaselineOptions);
        if (stream.Length > SizeLimit) throw new InvalidDataException("回归批次超过 32 MiB，请减少轮数。");
    }

    internal void Validate()
    {
        if (Scope is not { Length: 64 } || !Scope.All(char.IsAsciiHexDigit) ||
            Runs is not { Length: > 0 and <= MaxRuns } || Runs.Any(r => r is null))
            throw new InvalidDataException("回归批次范围或运行记录无效。");
        var ids = new HashSet<Guid>();
        var last = DateTime.MinValue;
        foreach (var run in Runs)
        {
            run.Validate();
            if (!ids.Add(run.Id) || run.CompletedUtc.Kind != DateTimeKind.Utc || run.CompletedUtc < last)
                throw new InvalidDataException("批次存在重复运行、非 UTC 时间或时间倒序。");
            if (run.Version != Version || run.Fingerprint != Fingerprint ||
                run.Fingerprint.Length != 64 || !run.Fingerprint.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("同一批次要求有效且一致的输入指纹与软件版本。");
            last = run.CompletedUtc;
        }
    }
}
