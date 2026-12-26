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
            var keys = new HashSet<HilIssueKey>();
            foreach (var item in book.Items)
            {
                if (item is null || !keys.Add(item.Key)) throw new InvalidDataException("异常跟踪项为空或重复。");
                item.Validate();
            }
            return book;
        }
        catch (FileNotFoundException) { return new(1, Guid.Empty, []); }
    }

    internal HilIssueBook Save(Guid revision, HilIssue issue, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        issue.Validate();
        // 两个窗口不能用过期列表互相覆盖备注或验证结论。
        using var guard = new FileStream(path + ".lock", FileMode.CreateNew, FileAccess.Write, FileShare.None,
            1, FileOptions.DeleteOnClose);
        var current = Load();
        if (current.Revision != revision)
            throw new InvalidDataException("跟踪列表已在其他窗口更新，请保留备注并重新打开。");
        var book = new HilIssueBook(1, Guid.NewGuid(), [issue, .. current.Items.Where(i => i.Key != issue.Key)]);
        HilAtomicFile.Write(path, output =>
        {
            JsonSerializer.Serialize(output, book, Options);
            if (output.Length > Limit) throw new InvalidDataException("异常跟踪文件超过 8 MiB，未保存。");
        }, overwrite: revision != Guid.Empty, ct);
        return book;
    }

    // 验证只使用选中文件内的数据，不自动查找配套的 ASC 或本机历史。
    internal static HilIssue VerifyFile(HilIssue issue, string file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var input = File.OpenRead(file);
        if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            var (format, json) = HilEvidenceZip.Read(input, ct);
            if (format != HilEvidenceZip.CiFormat) throw new InvalidDataException("请选择 CI 诊断 ZIP。");
            return issue.Verify(HilCiEvidence.Read(json, ct).Diagnosis);
        }
        if (input.Length is 0 or > 32 * 1024 * 1024) throw new InvalidDataException("验证文件为空或超过 32 MiB。");
        using (var document = JsonDocument.Parse(input))
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("请选择 CI 诊断或目标快照。");
            if (root.TryGetProperty("findings", out _))
            {
                var report = root.Deserialize<HilCiDiagnosis>(HilCiDiagnosisFile.Options)
                    ?? throw new InvalidDataException("CI 诊断为空。");
                HilCiDiagnosisFile.Validate(root, report, ct);
                return issue.Verify(report);
            }
        }
        input.Position = 0;
        return issue.Verify(HilRegressionBatch.Read(input));
    }
}
