using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using PeakCan.Host.Core.HIL.Regression;
using PeakCan.Host.Infrastructure.HIL;

namespace PeakCan.Host.Cli;

internal static class HilRegressionCommand
{
    private static readonly JsonSerializerOptions ReportOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private sealed record Options(string Baseline, string Target, string Output, HilRegressionPolicy Policy,
        HilStabilityPolicy? Stability, string? DiagnosisDir, string[] History, bool Evidence, bool Payloads);

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is ["--help"] or ["-h"])
        {
            Console.WriteLine("""
                peakcan-hil regression --baseline <snapshot> --target <snapshot> --output <report.json>
                  --min-ms N                 Minimum time increase in ms (10)
                  --min-percent N            Minimum relative increase in percent (20)
                  --max-new-failures N       Allowed new failures (0)
                  --max-slower N             Allowed performance regressions (0)
                  --max-review N             Allowed changed or unmatched rows (0)
                  --max-still-failing N      Allowed continuing failures (unlimited)
                  --allow-input-changes      Accept differing input fingerprints
                  --diagnosis-dir DIR        Create diagnosis.html and diagnosis.json (no overwrite)
                  --evidence                 Add diagnosis.zip with hit steps and verified frames (requires --diagnosis-dir)
                  --include-frame-data       Include raw CAN payloads in diagnosis.zip (requires --evidence)
                  --history SNAPSHOT         Earlier target, oldest first (up to 20, requires --diagnosis-dir)
                For --repeat targets (2..50 rounds):
                  --max-intermittent N       Allowed rows with both passes and failures (unlimited)
                  --max-failure-rate P       Maximum failure percent per row (0..100, default unlimited)
                  --max-worsened N           Allowed existing failures with a higher rate (0)
                Exit 0: passed, 1: blocked, 2: invalid arguments, input or output error.
                Use --snapshot <path> on a normal HIL run to produce a snapshot.
                """);
            return 0;
        }
        var options = Parse(args);
        var baselineInput = HilCiInput.Load(options.Baseline, options.Evidence);
        var targetInput = HilCiInput.Load(options.Target, options.Evidence);
        var baseline = baselineInput.Batch;
        var target = targetInput.Batch;
        if (target.Runs.Length > 1) return await CompareBatchAsync(options, baselineInput, targetInput);
        if (baseline.Runs.Length > 1 || options.Stability is not null)
            throw new ArgumentException("A batch baseline or stability policy requires a multi-round target.");
        if (baseline.Scope != target.Scope)
            throw new InvalidDataException("Snapshot suite or mode mismatch. Check the suite paths or --suite-key.");

        var policy = options.Policy;
        var diff = HilRegressionResult.Compare(baseline.Runs[0], target.Runs[0], policy.MinMs, policy.MinPercent, default);
        var decision = policy.Evaluate(diff);

        // 只输出流水线定位问题需要的字段，不把测量值、报文或整个快照放进报告。
        var report = new
        {
            schema = 1,
            decision.Passed,
            decision.BlockedBy,
            baseline.Scope,
            baseline = Describe(diff.Baseline),
            target = Describe(diff.Target),
            inputsChanged = diff.ChangedInputs,
            policy,
            decision.Summary,
            rows = diff.Rows.Select(row => new
            {
                row.Kind,
                row.CaseId,
                step = row.Position,
                baselineStatus = row.BaselineStep?.Status,
                targetStatus = row.TargetStep?.Status,
                baselineMs = row.BaselineStep?.ElapsedMs,
                targetMs = row.TargetStep?.ElapsedMs,
                row.DeltaMs
            })
        };
        await PublishAsync(options, baselineInput, targetInput, decision, report, () => HilCiScan.Single(diff));
        Console.WriteLine($"HIL regression {(decision.Passed ? "PASS" : "BLOCKED")} {string.Join(", ", decision.BlockedBy)}");
        Console.WriteLine(diff.Summary);
        Console.WriteLine($"Report: {options.Output}");
        return decision.Passed ? 0 : 1;
    }

    private static object Describe(HilRegressionSnapshot run) => new
    {
        run.Id, run.Version, run.CompletedUtc, run.Fingerprint, run.ElapsedMs,
        totalCases = run.Cases.Length, failedCases = run.Cases.Count(c => !c.Passed)
    };

    private static HilRegressionBatch Load(string path)
    {
        using var stream = File.OpenRead(path);
        return HilRegressionBatch.Read(stream);
    }

    private static async Task<int> CompareBatchAsync(Options options, HilCiInput baselineInput, HilCiInput targetInput)
    {
        var baseline = baselineInput.Batch;
        var target = targetInput.Batch;
        var diff = HilStabilityResult.Analyze(baseline, target, options.Policy);
        var stability = options.Stability ?? new HilStabilityPolicy();
        var decision = stability.Evaluate(diff, options.Policy);
        var report = new
        {
            schema = 2,
            decision.Passed,
            decision.BlockedBy,
            baseline.Scope,
            baseline = DescribeBatch(baseline),
            target = DescribeBatch(target),
            inputsChanged = diff.ChangedInputs,
            options.Policy,
            stability,
            decision.Summary,
            diff.Intermittent,
            diff.Worsened,
            diff.Rows
        };
        await PublishAsync(options, baselineInput, targetInput, decision, report, () => HilCiScan.Batch(diff));
        Console.WriteLine($"HIL stability {(decision.Passed ? "PASS" : "BLOCKED")} {string.Join(", ", decision.BlockedBy)}");
        Console.WriteLine($"Rounds {baseline.Runs.Length} -> {target.Runs.Length}, new failures {diff.Counts.NewFailures}, " +
            $"intermittent {diff.Intermittent}, worsened {diff.Worsened}, slower {diff.Counts.Slower}, review {diff.Counts.Review}");
        Console.WriteLine($"Report: {options.Output}");
        return decision.Passed ? 0 : 1;
    }

    private static object DescribeBatch(HilRegressionBatch batch) => new
    {
        batch.Version, batch.Fingerprint, runs = batch.Runs.Length,
        firstCompletedUtc = batch.Runs[0].CompletedUtc, lastCompletedUtc = batch.Runs[^1].CompletedUtc,
        stats = HilStabilityStats.ForRuns(batch.Runs),
        rounds = batch.Runs.Select(Describe)
    };

    private static async Task PublishAsync<T>(Options options, HilCiInput baseline, HilCiInput target,
        HilRegressionDecision decision, T report, Func<HilCiScan> scan)
    {
        HilCiDiagnosis? diagnosis = null;
        HilCiEvidence? evidence = null;
        if (options.DiagnosisDir is { } directory)
        {
            diagnosis = HilCiDiagnosis.Create(baseline.Batch, target.Batch, options.Policy,
                target.Batch.Runs.Length > 1 ? options.Stability ?? new HilStabilityPolicy() : null,
                decision, scan(), options.History.Select(Load));
            if (options.Evidence)
                evidence = await HilCiEvidenceBuilder.BuildAsync(diagnosis, baseline, target, options.Payloads);
            Directory.CreateDirectory(directory);
        }

        // 先写准入报告的临时文件，全部诊断产物成功后才发布准入结果。
        HilAtomicFile.Write(options.Output, stream =>
        {
            JsonSerializer.Serialize(stream, report, ReportOptions);
            if (diagnosis is not null) HilCiDiagnosisReport.Write(options.DiagnosisDir!, diagnosis, evidence);
        }, overwrite: true, default);
        if (diagnosis is not null)
            Console.WriteLine($"Diagnosis: {options.DiagnosisDir} ({diagnosis.Periods.Length} targets)");
    }

    private static Options Parse(string[] args)
    {
        string? baseline = null, target = null, output = null, diagnosisDir = null;
        var history = new List<string>();
        bool evidence = false, payloads = false;
        var policy = HilRegressionPolicy.Default;
        HilStabilityPolicy? stability = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var option = args[i];
            if (option != "--history" && !seen.Add(option)) throw new ArgumentException($"Duplicate {option}.");
            if (option == "--evidence") { evidence = true; continue; }
            if (option == "--include-frame-data") { payloads = true; continue; }
            if (option == "--allow-input-changes")
            {
                policy = policy with { AllowInputChanges = true };
                continue;
            }
            if (++i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"Missing value for {option}.");
            var value = args[i];
            int Number() => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n :
                throw new ArgumentException($"{option} requires a non-negative integer.");
            switch (option)
            {
                case "--baseline": baseline = Path.GetFullPath(value); break;
                case "--target": target = Path.GetFullPath(value); break;
                case "--output": output = Path.GetFullPath(value); break;
                case "--diagnosis-dir": diagnosisDir = Path.GetFullPath(value); break;
                case "--history":
                    if (history.Count == 20) throw new ArgumentException("At most 20 history snapshots are supported.");
                    history.Add(Path.GetFullPath(value));
                    break;
                case "--min-ms": policy = policy with { MinMs = Number() }; break;
                case "--min-percent": policy = policy with { MinPercent = Number() }; break;
                case "--max-new-failures": policy = policy with { MaxNewFailures = Number() }; break;
                case "--max-slower": policy = policy with { MaxSlower = Number() }; break;
                case "--max-review": policy = policy with { MaxReview = Number() }; break;
                case "--max-still-failing": policy = policy with { MaxStillFailing = Number() }; break;
                case "--max-intermittent":
                    stability = (stability ?? new HilStabilityPolicy()) with { MaxIntermittent = Number() };
                    break;
                case "--max-worsened":
                    stability = (stability ?? new HilStabilityPolicy()) with { MaxWorsened = Number() };
                    break;
                case "--max-failure-rate":
                    if (!decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var rate)
                        || rate is < 0 or > 100)
                        throw new ArgumentException("--max-failure-rate requires a percentage in 0..100.");
                    stability = (stability ?? new HilStabilityPolicy()) with { MaxFailureRate = rate };
                    break;
                default: throw new ArgumentException($"Unknown regression option {option}.");
            }
        }
        if (baseline is null || target is null || output is null)
            throw new ArgumentException("regression requires --baseline, --target and --output.");
        if (history.Count > 0 && diagnosisDir is null)
            throw new ArgumentException("--history requires --diagnosis-dir.");
        if (output.Equals(baseline, StringComparison.OrdinalIgnoreCase) ||
            output.Equals(target, StringComparison.OrdinalIgnoreCase) || history.Contains(output, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("Report path must be different from all input paths.");
        if (evidence && diagnosisDir is null) throw new ArgumentException("--evidence requires --diagnosis-dir.");
        if (payloads && !evidence) throw new ArgumentException("--include-frame-data requires --evidence.");
        if (evidence)
        {
            foreach (var folder in new[] { baseline + ".logs", target + ".logs" })
            {
                bool IsLogPath(string path) => string.Equals(path, folder, StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                if (IsLogPath(output) || IsLogPath(diagnosisDir!))
                    throw new ArgumentException("Keep report outputs separate from input case logs.");
            }
        }
        if (diagnosisDir is not null) HilCiDiagnosisReport.CheckPaths(diagnosisDir, output, evidence);
        return new(baseline, target, output, policy, stability, diagnosisDir, history.ToArray(), evidence, payloads);
    }
}
