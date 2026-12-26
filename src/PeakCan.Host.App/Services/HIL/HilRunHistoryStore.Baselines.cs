using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PeakCan.Host.App.Services.HilHistory;

public sealed partial class HilRunHistoryStore
{
    private const int BaselineLimit = 8 * 1024 * 1024;
    private sealed record BaselineFile(int Schema, string Scope, HilRegressionSnapshot Snapshot);
    private static readonly JsonSerializerOptions BaselineOptions = new()
    {
        IgnoreReadOnlyProperties = true,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    // 套件路径与模式确定槽位。软件版本和输入指纹是需要对照的内容，不参与槽位选择。
    private static string BaselineKey(HilRunHistoryDto run) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(run.SuitePath.ToUpperInvariant() + "\0" + run.Mode)));

    private string BaselinePath(string key) => Path.Combine(_path + ".baselines", key + ".json");

    internal HilRegressionSnapshot? ReadBaseline(HilRunHistoryDto scope)
    {
        var key = BaselineKey(scope);
        try
        {
            using var stream = File.OpenRead(BaselinePath(key));
            if (stream.Length is 0 or > BaselineLimit) throw new InvalidDataException("锁定基线文件大小无效。");
            var file = JsonSerializer.Deserialize<BaselineFile>(stream, BaselineOptions);
            if (file is not { Schema: 1, Snapshot: not null } || file.Scope != key)
                throw new InvalidDataException("锁定基线的格式或所属套件不匹配。");
            file.Snapshot.Validate();
            return file.Snapshot;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (JsonException ex) { throw new InvalidDataException("锁定基线文件损坏，未切换到其他记录。", ex); }
    }

    internal HilRegressionSnapshot LockBaseline(HilRunHistoryDto run, string version, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var snapshot = HilRegressionSnapshot.Capture(run, ReadDetail(run), version);
        var key = BaselineKey(run);
        var path = BaselinePath(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // 即使另一个窗口刚锁定，也不允许覆盖已有基线。
        HilAtomicFile.Write(path, stream =>
        {
            JsonSerializer.Serialize(stream, new BaselineFile(1, key, snapshot), BaselineOptions);
            if (stream.Length > BaselineLimit) throw new InvalidDataException("基线超过 8 MiB，无法锁定。");
        }, overwrite: false, ct);
        return snapshot;
    }

    internal void QuarantineBaseline(HilRunHistoryDto scope)
    {
        try
        {
            _ = ReadBaseline(scope);
            throw new InvalidOperationException("基线已变化，请重新打开版本对比。");
        }
        catch (InvalidDataException)
        {
            var path = BaselinePath(BaselineKey(scope));
            File.Move(path, path + $".{Guid.NewGuid():N}.invalid");
        }
    }

    internal void UnlockBaseline(HilRunHistoryDto scope, Guid expectedId)
    {
        if (ReadBaseline(scope)?.Id != expectedId)
            throw new InvalidOperationException("锁定基线已发生变化，请重新打开版本对比。");
        File.Delete(BaselinePath(BaselineKey(scope)));
    }
}
