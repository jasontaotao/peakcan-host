using System.Text.Json;
using System.Text.Json.Serialization;

namespace PeakCan.Host.Core.HIL.Regression;

internal static class HilCiDiagnosisFile
{
    internal static readonly JsonSerializerOptions Options = new(HilRegressionFile.BaselineOptions)
    {
        IgnoreReadOnlyProperties = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    internal static HilCiDiagnosis Read(Stream stream, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (stream.Length is 0 or > 32 * 1024 * 1024) throw new InvalidDataException("CI 诊断文件大小无效，最大支持 32 MiB。");
        using var doc = JsonDocument.Parse(stream);
        return Read(doc.RootElement, ct);
    }

    internal static HilCiDiagnosis Read(JsonElement root, CancellationToken ct)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("findings", out _))
            throw new InvalidDataException("请选择 CI 的 diagnosis.json，当前仅支持版本 1。");
        var report = root.Deserialize<HilCiDiagnosis>(Options) ?? throw new InvalidDataException("CI 诊断为空。");
        Validate(root, report, ct);
        return report;
    }

    internal static void Validate(JsonElement root, HilCiDiagnosis report, CancellationToken ct)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schema", out var schema) ||
            schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var v) || v != 1 ||
            !root.TryGetProperty("findings", out _))
            throw new InvalidDataException("请选择 CI 的 diagnosis.json，当前仅支持版本 1。");
        Validate(report, ct);
        ValidateDecision(report);
        // 只读派生字段也须与实际内容一致，例如趋势计数和每批的轮数。
        if (!JsonElement.DeepEquals(root, JsonSerializer.SerializeToElement(report, Options)))
            throw new InvalidDataException("CI 诊断字段缺失或汇总与明细不一致。");
    }

    private static void Validate(HilCiDiagnosis report, CancellationToken ct)
    {
        static bool Digest(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);
        static bool Version(string value) => value.Length <= 64 && value == HilReportText.Safe(value);
        var policy = report.Policy;
        if (!Digest(report.Scope) || !Digest(report.BaselineFingerprint) || !Digest(report.TargetFingerprint) ||
            !Version(report.BaselineVersion) || report.Periods.Length is < 1 or > 21 ||
            report.BaselineRunIds.Length is < 1 or > HilRegressionBatch.MaxRuns ||
            report.Passed != (report.BlockedBy.Length == 0) ||
            report.BlockedBy.Any(b => string.IsNullOrEmpty(b) || b.Length > 32 || !b.All(char.IsAsciiLetter)) ||
            policy.MinMs < 0 || policy.MinPercent < 0 || policy.MaxNewFailures < 0 || policy.MaxReview < 0 ||
            policy.MaxSlower < 0 || policy.MaxStillFailing < 0 || report.Stability is
                { MaxFailureRate: < 0 or > 100 } or { MaxWorsened: < 0 } or { MaxIntermittent: < 0 })
            throw new InvalidDataException("CI 诊断范围、策略或准入结果无效。");

        var ids = new HashSet<Guid> { Guid.Empty };
        if (report.BaselineRunIds.Any(id => !ids.Add(id)))
            throw new InvalidDataException("CI 基线的运行 ID 无效。");
        var time = DateTime.MinValue;
        foreach (var period in report.Periods)
        {
            if (period is null || !Version(period.Version) || period.Rounds is < 1 or > HilRegressionBatch.MaxRuns ||
                (period.Rounds > 1) != (report.Stability is not null) || period.CompletedUtc.Kind != DateTimeKind.Utc ||
                period.CompletedUtc == default || period.CompletedUtc < time || period.RunIds.Any(id => !ids.Add(id)) ||
                period.Intermittent < 0 || period.Spikes < 0 || period.Worsened < 0 ||
                period.Summary is { NewFailures: < 0 } or { StillFailing: < 0 } or { Slower: < 0 } or
                    { Unmatched: < 0 } or { Changed: < 0 } or { Unchanged: < 0 } or { Fixed: < 0 })
                throw new InvalidDataException("CI 诊断中的批次顺序、运行 ID 或统计无效。");
            time = period.CompletedUtc;
        }

        var keys = new HashSet<HilRegressionKey>();
        foreach (var item in report.Findings)
        {
            ct.ThrowIfCancellationRequested();
            if (item is null || !keys.Add(new(item.CaseId, item.Step)) || item.CaseId != HilReportText.Safe(item.CaseId) ||
                item.Step is { } p && (p.Label != HilReportText.Safe(p.Label) || p.Path != HilReportText.Safe(p.Path) ||
                    p.Channel != HilReportText.Safe(p.Channel) || p.Port != HilReportText.Safe(p.Port)) ||
                item.Previous is not null && report.Periods.Length < 2 ||
                item.Current is null && item.Previous?.Active != true)
                throw new InvalidDataException("CI 诊断项缺失或定位重复。");
            ValidateSample(item.Previous, report.Periods.Length > 1 ? report.Periods[^2].Rounds : 0);
            ValidateSample(item.Current, report.Periods[^1].Rounds);
            var sample = item.Current;
            var count = sample is not { Active: true } ? 0 : sample.Timing ? sample.SlowerRuns : sample.Failed;
            if (item.Hits.Length != count || item.Hits.Length > 0 && (string.IsNullOrWhiteSpace(item.CaseId) ||
                item.CaseId == HilReportText.Hidden || item.Step is { Path: HilReportText.Hidden } or
                    { Label: HilReportText.Hidden } or { Channel: HilReportText.Hidden } or { Port: HilReportText.Hidden }))
                throw new InvalidDataException("CI 诊断命中数或步骤定位无效。");
            var last = 0;
            foreach (var hit in item.Hits)
            {
                if (hit is null || hit.Round <= last || hit.Round > report.Periods[^1].Rounds || hit.ElapsedMs < 0 ||
                    (item.Step is null) != (hit.ElapsedMs is null) || (sample!.Timing
                        ? hit.ElapsedMs is not { } ms || sample.BaselineP50Ms is not { } before ||
                            hit.DeltaMs != ms - before || !HilRegressionResult.ExceedsThreshold(before, ms, policy.MinMs, policy.MinPercent)
                        : hit.DeltaMs is not null))
                    throw new InvalidDataException("CI 诊断的命中轮次或耗时无效。");
                last = hit.Round;
            }
        }
    }

    // 独立报告没有快照时也能复核准入结果。未列入清单的正常或已修复行不会触发失败率拦截。
    private static void ValidateDecision(HilCiDiagnosis report)
    {
        var target = report.Periods[^1];
        var summary = target.Summary;
        var rows = report.Findings.Select(f => f.Current).OfType<HilCiSample>().ToArray();
        var counts = HilRegressionSummary.From(rows.Select(row => row.Kind));
        if (counts.NewFailures != summary.NewFailures || counts.StillFailing != summary.StillFailing ||
            counts.Slower != summary.Slower || counts.Unmatched != summary.Unmatched || counts.Changed != summary.Changed ||
            counts.Fixed > summary.Fixed || counts.Unchanged > summary.Unchanged ||
            target.Intermittent != rows.Count(r => r.Failed > 0 && r.Failed < r.Executed) ||
            target.Worsened != rows.Count(r => r.Worsened) || target.Spikes != rows.Count(r => r.Signal == HilCiSignal.Spike))
            throw new InvalidDataException("CI 本批统计与诊断项不一致。");
        var total = (long)summary.NewFailures + summary.StillFailing + summary.Slower + summary.Changed +
            summary.Unmatched + summary.Fixed + summary.Unchanged;
        if (total > int.MaxValue) throw new InvalidDataException("CI 结果行数无效。");
        var gate = report.Policy.Evaluate(summary, report.InputsChanged, (int)total);
        if (report.Stability is { } stability)
            gate = stability.Evaluate(gate, target.Worsened, target.Intermittent,
                rows.Select(r => (r.Failed ?? 0, r.Executed ?? 0)));
        if (!report.BlockedBy.SequenceEqual(gate.BlockedBy))
            throw new InvalidDataException("CI 准入结果与统计或策略不一致。");
    }

    private static void ValidateSample(HilCiSample? sample, int rounds)
    {
        if (sample is null) return;
        if (sample.Failed < 0 || sample.Executed < 0 || sample.Executed > rounds || sample.Failed > sample.Executed ||
            sample.P50Ms < 0 || sample.BaselineP50Ms < 0 || sample.SlowerRuns < 0 || sample.SlowerRuns > rounds ||
            sample.Active && (sample.Executed != rounds || (sample.Timing
                ? sample.SlowerRuns is not > 0 || sample.Failed != 0 || sample.BaselineP50Ms is null
                : sample.Failed is not > 0)))
            throw new InvalidDataException("CI 诊断样本计数无效。");
    }
}
