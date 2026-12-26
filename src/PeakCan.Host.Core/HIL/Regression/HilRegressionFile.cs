using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PeakCan.Host.Core.HIL.Regression;

// 保持桌面端既有 v1 文件格式，CI 可直接把已锁定文件作为基线。
internal sealed record HilRegressionFile(int Schema, string Scope, HilRegressionSnapshot Snapshot)
{
    private const int BaselineLimit = 8 * 1024 * 1024;
    internal static readonly JsonSerializerOptions BaselineOptions = new()
    {
        IgnoreReadOnlyProperties = true,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static string ScopeFor(string suite, string mode) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(suite.ToUpperInvariant() + "\0" + mode)));

    internal static HilRegressionFile Read(Stream stream)
    {
        if (stream.Length is 0 or > BaselineLimit) throw new InvalidDataException("回归快照文件大小无效。");
        return Validate(JsonSerializer.Deserialize<HilRegressionFile>(stream, BaselineOptions));
    }

    internal static HilRegressionFile Read(JsonElement root, long length)
    {
        if (length is 0 or > BaselineLimit) throw new InvalidDataException("回归快照文件大小无效。");
        return Validate(root.Deserialize<HilRegressionFile>(BaselineOptions));
    }

    private static HilRegressionFile Validate(HilRegressionFile? file)
    {
        if (file is not { Schema: 1, Snapshot: not null, Scope.Length: 64 } || !file.Scope.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("回归快照格式或版本无效。");
        file.Snapshot.Validate();
        return file;
    }

    internal static void Write(Stream stream, string scope, HilRegressionSnapshot snapshot)
    {
        snapshot.Validate();
        JsonSerializer.Serialize(stream, new HilRegressionFile(1, scope, snapshot), BaselineOptions);
        if (stream.Length > BaselineLimit) throw new InvalidDataException("回归快照超过 8 MiB。");
    }
}
