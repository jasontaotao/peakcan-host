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

    private sealed record Options(string Baseline, string Target, string Output, HilRegressionPolicy Policy);

    internal static int Run(string[] args)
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
                Exit 0: passed, 1: blocked, 2: invalid arguments, input or output error.
                Use --snapshot <path> on a normal HIL run to produce a snapshot.
                """);
            return 0;
        }
        var options = Parse(args);
        var baseline = Load(options.Baseline);
        var target = Load(options.Target);
        if (baseline.Scope != target.Scope)
            throw new InvalidDataException("Snapshot suite or mode mismatch. Check the suite paths or --suite-key.");

        var policy = options.Policy;
        var diff = HilRegressionResult.Compare(baseline.Snapshot, target.Snapshot, policy.MinMs, policy.MinPercent, default);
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
        HilAtomicFile.Write(options.Output, s => JsonSerializer.Serialize(s, report, ReportOptions),
            overwrite: true, default);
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

    private static HilRegressionFile Load(string path)
    {
        using var stream = File.OpenRead(path);
        var file = HilRegressionFile.Read(stream);
        var snapshot = file.Snapshot;
        if (snapshot.CompletedUtc.Kind != DateTimeKind.Utc || snapshot.Fingerprint.Length != 64 ||
            !snapshot.Fingerprint.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Snapshot requires a UTC timestamp and a valid input fingerprint.");
        return file;
    }

    private static Options Parse(string[] args)
    {
        string? baseline = null, target = null, output = null;
        var policy = new HilRegressionPolicy();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var option = args[i];
            if (!seen.Add(option)) throw new ArgumentException($"Duplicate {option}.");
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
                case "--min-ms": policy = policy with { MinMs = Number() }; break;
                case "--min-percent": policy = policy with { MinPercent = Number() }; break;
                case "--max-new-failures": policy = policy with { MaxNewFailures = Number() }; break;
                case "--max-slower": policy = policy with { MaxSlower = Number() }; break;
                case "--max-review": policy = policy with { MaxReview = Number() }; break;
                case "--max-still-failing": policy = policy with { MaxStillFailing = Number() }; break;
                default: throw new ArgumentException($"Unknown regression option {option}.");
            }
        }
        if (baseline is null || target is null || output is null)
            throw new ArgumentException("regression requires --baseline, --target and --output.");
        if (output.Equals(baseline, StringComparison.OrdinalIgnoreCase) || output.Equals(target, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Report path must be different from both input paths.");
        return new(baseline, target, output, policy);
    }
}
