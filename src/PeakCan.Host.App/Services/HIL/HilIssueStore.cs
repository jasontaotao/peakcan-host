using System.IO;
using System.Text.Json;
using PeakCan.Host.Core.HIL.Regression;
using PeakCan.Host.Infrastructure.HIL;

namespace PeakCan.Host.App.Services.HilHistory;

public sealed partial class HilRunHistoryStore
{
    internal HilIssueStore Issues => new(Path.ChangeExtension(_path, "issues.json"));
}

internal sealed record HilIssueBook(int Schema, Guid Revision, HilIssue[] Items);

// 跟踪记录独立于运行历史的滚动清理。只在用户进入跟踪页时读取，文件损坏时不覆盖原件。
internal sealed class HilIssueStore(string path)
{
    private const int Limit = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new(HilRegressionFile.BaselineOptions)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    internal HilIssueBook Load()
    {
        try
        {
            using var input = File.OpenRead(path);
            if (input.Length is 0 or > Limit) throw new InvalidDataException("异常跟踪文件为空或超过 8 MiB。");
            var book = JsonSerializer.Deserialize<HilIssueBook>(input, Options);
            if (book is not { Schema: 1 } || book.Revision == Guid.Empty)
                throw new InvalidDataException("异常跟踪文件版本或修订号无效。");
            ValidateItems(book.Items, default);
            return book;
        }
        catch (FileNotFoundException) { return new(1, Guid.Empty, []); }
    }

    private static HashSet<HilIssueKey> ValidateItems(HilIssue[] items, CancellationToken ct)
    {
        var keys = new HashSet<HilIssueKey>();
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            if (item is null || !keys.Add(item.Key)) throw new InvalidDataException("异常跟踪项为空或重复。");
            item.Validate();
        }
        return keys;
    }

    internal HilIssueBook Save(Guid revision, HilIssue issue, CancellationToken ct) => SaveBatch(revision, [issue], ct);

    internal HilIssueBook SaveBatch(Guid revision, HilIssue[] changes, CancellationToken ct)
    {
        if (changes.Length == 0) throw new InvalidDataException("未选择可写入的记录。");
        var keys = ValidateItems(changes, ct);
        return Write(revision, current => [.. changes, .. current.Where(i => !keys.Contains(i.Key))], ct);
    }

    internal HilIssueBook Restore(Guid revision, HilIssueBook before, CancellationToken ct)
    {
        ValidateItems(before.Items, ct);
        return Write(revision, _ => before.Items, ct);
    }

    private HilIssueBook Write(Guid revision, Func<HilIssue[], HilIssue[]> update, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // 两个窗口不能用过期列表互相覆盖备注或验证结论。
        using var guard = new FileStream(path + ".lock", FileMode.CreateNew, FileAccess.Write, FileShare.None,
            1, FileOptions.DeleteOnClose);
        var current = Load();
        if (current.Revision != revision)
            throw new InvalidDataException("跟踪列表已在其他窗口更新，请保留备注并重新打开。");
        var book = new HilIssueBook(1, Guid.NewGuid(), update(current.Items));
        HilAtomicFile.Write(path, output =>
        {
            JsonSerializer.Serialize(output, book, Options);
            if (output.Length > Limit) throw new InvalidDataException("异常跟踪文件超过 8 MiB，未保存。");
        }, overwrite: revision != Guid.Empty, ct);
        return book;
    }

    // 验证只使用选中文件内的数据，不自动查找配套的 ASC 或本机历史。
    internal static HilIssue VerifyFile(HilIssue issue, string file, CancellationToken ct) =>
        issue.Verify(ReadSource(file, ct));

    internal static HilIssueSource ReadSource(string file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var input = File.OpenRead(file);
        if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            var (format, json) = HilEvidenceZip.Read(input, ct);
            if (format != HilEvidenceZip.CiFormat) throw new InvalidDataException("请选择 CI 诊断 ZIP。");
            return new(HilCiEvidence.Read(json, ct).Diagnosis);
        }
        if (input.Length is 0 or > 32 * 1024 * 1024) throw new InvalidDataException("验证文件为空或超过 32 MiB。");
        using var document = JsonDocument.Parse(input);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("请选择 CI 诊断或目标快照。");
        return root.TryGetProperty("findings", out _)
            ? new HilIssueSource(HilCiDiagnosisFile.Read(root, ct))
            : new HilIssueSource(HilRegressionBatch.Read(root, input.Length), ct: ct);
    }
}
