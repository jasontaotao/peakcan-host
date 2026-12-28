using System.IO;
using System.Text.Json;
using PeakCan.Host.Core.HIL.Regression;
using PeakCan.Host.Infrastructure.HIL;

namespace PeakCan.Host.App.Services.HilHistory;

public sealed partial class HilRunHistoryStore
{
    internal static bool EligibleForRegression(HilRunHistoryDto run) => run.DetailId is not null && !run.Cancelled &&
        run.ErrorMessage is null && !string.IsNullOrWhiteSpace(run.SuitePath) && !string.IsNullOrWhiteSpace(run.Mode) &&
        run.TotalCases > 0 && run.SkippedCases == 0 && run.TotalCases == run.PassedCases + run.FailedCases;

    internal HilRegressionSnapshot CaptureSnapshot(HilRunHistoryDto run, string version) =>
        CaptureSnapshot(run, ReadDetail(run), version);

    internal static bool MatchesRun(HilRunHistoryDto record, string scope, HilRegressionSnapshot snapshot)
    {
        if (!EligibleForRegression(record) || record.DetailId != snapshot.Id ||
            record.CompletedAtUtc != snapshot.CompletedUtc || record.ElapsedMs != snapshot.ElapsedMs ||
            record.TotalCases != snapshot.Cases.Length || record.Passed != snapshot.Cases.All(c => c.Passed))
            return false;
        try
        {
            return HilRegressionFile.ScopeFor(Path.GetFullPath(record.SuitePath), record.Mode) == scope;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return false; }
    }

    internal HilRunDetail? ReadMatchingDetail(HilRunHistoryDto record, HilRegressionSnapshot snapshot)
    {
        // 快照可能来自外部。只按本机历史读取明细，重建所有叶步骤并核对，不能仅凭 GUID 打开报文。
        var detail = ReadDetail(record);
        if (detail is null || detail.Inputs.Fingerprint != snapshot.Fingerprint) return null;
        try
        {
            var local = CaptureSnapshot(record, detail, snapshot.Version);
            return local.Cases.Length == snapshot.Cases.Length && local.Cases.Zip(snapshot.Cases).All(pair =>
                pair.First.Id == pair.Second.Id && pair.First.Name == pair.Second.Name &&
                pair.First.Passed == pair.Second.Passed && pair.First.Steps.SequenceEqual(pair.Second.Steps))
                ? detail : null;
        }
        catch (InvalidDataException) { return null; }
    }

    internal static HilRegressionSnapshot CaptureSnapshot(HilRunHistoryDto run, HilRunDetail? detail, string version)
    {
        if (!EligibleForRegression(run) || detail is null || run.DetailId != detail.Id || detail.Inputs.Issue is not null ||
            string.IsNullOrWhiteSpace(detail.Inputs.Fingerprint) || detail.Cases.Length != run.TotalCases ||
            detail.Cases.Count(c => c.Passed) != run.PassedCases)
            throw new InvalidDataException("运行未完成、步骤明细缺失或输入指纹不可用，请重选运行。");
        var cases = detail.Cases.Select(c => HilRegressionCase.Capture(c.Id, c.Name, c.Passed,
            c.Steps.Select(s => new HilRegressionStep(s.Position, s.Expected, s.Actual, s.Status, s.ElapsedMs)
                { FaultAction = s.FaultAction })
                .ToArray())).ToArray();
        var snapshot = new HilRegressionSnapshot(detail.Id, run.CompletedAtUtc, HilReportText.Safe(version.Trim())!,
            detail.Inputs.Fingerprint, run.ElapsedMs, cases);
        snapshot.Validate();
        return snapshot;
    }

    // 新锁与 CLI、多轮分析使用同一完整路径。旧版相对路径锁仍按原名读取、隔离、解锁。
    internal string BaselineKey(HilRunHistoryDto run)
    {
        var original = HilRegressionFile.ScopeFor(run.SuitePath, run.Mode);
        string full;
        try { full = Path.GetFullPath(run.SuitePath); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return original;
        }
        if (string.Equals(full, run.SuitePath, StringComparison.OrdinalIgnoreCase)) return original;
        var canonical = HilRegressionFile.ScopeFor(full, run.Mode);
        return File.Exists(BaselinePath(canonical)) || !File.Exists(BaselinePath(original)) ? canonical : original;
    }

    private string BaselinePath(string key) => Path.Combine(_path + ".baselines", key + ".json");

    internal HilRegressionSnapshot? ReadBaseline(HilRunHistoryDto scope)
    {
        var key = BaselineKey(scope);
        try
        {
            using var stream = File.OpenRead(BaselinePath(key));
            var file = HilRegressionFile.Read(stream);
            if (file.Scope != key) throw new InvalidDataException("锁定基线的所属套件不匹配。");
            return file.Snapshot;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (JsonException ex) { throw new InvalidDataException("锁定基线文件损坏，未切换到其他记录。", ex); }
    }

    internal HilRegressionSnapshot LockBaseline(HilRunHistoryDto run, string version, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var snapshot = CaptureSnapshot(run, version);
        var key = BaselineKey(run);
        var path = BaselinePath(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // 即使另一个窗口刚锁定，也不允许覆盖已有基线。
        HilAtomicFile.Write(path, stream => HilRegressionFile.Write(stream, key, snapshot), overwrite: false, ct);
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
