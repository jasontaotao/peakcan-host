using System.Text.Json;
using System.Text.Json.Nodes;
using PeakCan.Host.Infrastructure.Cli;

namespace PeakCan.Host.Cli.Tests;

[Collection("CliProgram")]
public sealed class HilRegressionCommandTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("hil-gate-");
    private string FilePath(string name) => Path.Combine(_dir.FullName, name);
    private string Baseline => FilePath("baseline.json");
    private string Target => FilePath("target.json");
    private string Report => FilePath("report.json");
    private Task<int> Compare(params string[] extra) => Program.Main(
        ["regression", "--baseline", Baseline, "--target", Target, "--output", Report, .. extra]);

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task Run_writes_independent_snapshot_and_preserves_normal_exit_code_and_json(bool fail, int expected)
    {
        var (dbc, ecu, suite) = CliReportIntegrationTests.WriteTempE2E(fail);
        try
        {
            string[] run = ["--dbc", dbc, "--ecu", ecu, "--suite", suite, "--format", "json",
                "--output", FilePath("run.json"), "--suite-key", "motor", "--snapshot"];
            Assert.Equal(expected, await Program.Main([.. run, Baseline, "--software-version", "v1"]));
            var saved = await File.ReadAllTextAsync(Baseline);
            Assert.Contains("v1", saved);
            Assert.DoesNotContain("FramesAroundFailure", saved);
            Assert.DoesNotContain(Path.GetFileName(suite), saved);
            Assert.Contains("caseResults", await File.ReadAllTextAsync(FilePath("run.json")), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(expected, await Program.Main([.. run, Target, "--software-version", "v2"]));
            Assert.Equal(0, await Compare("--min-ms", "60000"));
            var report = JsonNode.Parse(await File.ReadAllTextAsync(Report))!;
            Assert.True(report["passed"]!.GetValue<bool>());
            Assert.Equal("v1", report["baseline"]!["version"]!.GetValue<string>());
            Assert.Equal("v2", report["target"]!["version"]!.GetValue<string>());
            Assert.Equal(expected, report["summary"]!["stillFailing"]!.GetValue<int>());
            Assert.Equal(2, await Program.Main([.. run, Baseline]));
            Assert.Equal(saved, await File.ReadAllTextAsync(Baseline));
        }
        finally
        {
            File.Delete(dbc);
            File.Delete(ecu);
            File.Delete(suite);
        }
    }

    [Theory]
    [InlineData("--software-version", "v1")]
    [InlineData("--suite-key", "motor")]
    [InlineData("--snapshot", "")]
    [InlineData("--snapshot", "--output")]
    public void Snapshot_flags_require_a_valid_snapshot_path(string option, string value)
        => Assert.Throws<ArgumentException>(() => CliArgsParser.Parse(
            ["--dbc", "a.dbc", "--trace", "a.asc", "--suite", "s.json", option, value]));

    [Fact]
    public async Task Suite_key_allows_relocation_but_does_not_bypass_the_default_path_scope()
    {
        var (dbc, ecu, suite) = CliReportIntegrationTests.WriteTempE2E(failingCase: false);
        try
        {
            var copy = FilePath("relocated.json");
            File.Copy(suite, copy);
            string[] common = ["--dbc", dbc, "--ecu", ecu, "--format", "junit", "--output", FilePath("result.xml")];
            Assert.Equal(0, await Program.Main([.. common, "--suite", suite, "--snapshot", Baseline]));
            Assert.Equal(0, await Program.Main([.. common, "--suite", copy, "--snapshot", Target]));
            Assert.Equal(2, await Compare("--allow-input-changes"));
            var first = FilePath("stable-1.json");
            var second = FilePath("stable-2.json");
            Assert.Equal(0, await Program.Main([.. common, "--suite", suite, "--snapshot", first, "--suite-key", "BMS"]));
            Assert.Equal(0, await Program.Main([.. common, "--suite", copy, "--snapshot", second, "--suite-key", "bms"]));
            Assert.Equal(0, await Program.Main(["regression", "--baseline", first, "--target", second,
                "--output", Report, "--min-ms", "60000"]));
            Assert.False(JsonNode.Parse(await File.ReadAllTextAsync(Report))!["inputsChanged"]!.GetValue<bool>());
        }
        finally
        {
            File.Delete(dbc);
            File.Delete(ecu);
            File.Delete(suite);
        }
    }

    [Fact]
    public async Task Conflicting_snapshot_options_are_rejected_before_running_the_suite()
    {
        string[] common = ["--dbc", "x.dbc", "--suite", "s.json", "--ecu", "sim.json", "--snapshot", Target];
        Assert.Throws<ArgumentException>(() => CliArgsParser.Parse([.. common, "--snapshot", Baseline]));
        Assert.Throws<ArgumentException>(() => CliArgsParser.Parse([.. common, "--software-version", new string('v', 65)]));
        Assert.Throws<ArgumentException>(() => CliArgsParser.Parse([.. common, "--suite-key", new string('a', 129)]));
        Assert.Throws<ArgumentException>(() => CliArgsParser.Parse([.. common, "--unknown"]));
        Assert.Throws<ArgumentException>(() => CliArgsParser.Parse([.. common, "--simulate", "--hw", "USB1"]));
        Assert.Equal(2, await Program.Main([.. common, "--format", "json", "--output", Target]));
        Assert.False(File.Exists(Target));
    }

    // 按桌面端已有的 v1 结构构造输入，避免读写实现一起变化时漏掉兼容性问题。
    private static void WriteSnapshot(string path, DateTime completed, string scope, string fingerprint,
        params (int Status, int Ms, string Expected)[] steps)
    {
        var data = new
        {
            Schema = 1, Scope = scope,
            Snapshot = new
            {
                Id = Guid.NewGuid(), CompletedUtc = completed, Version = "manual", Fingerprint = fingerprint,
                ElapsedMs = steps.Sum(s => s.Ms),
                Cases = new[]
                {
                    new
                    {
                        Id = "rpm", Name = "Motor speed", Passed = steps.All(s => s.Status != 1),
                        Steps = steps.Select((s, index) => new
                        {
                            Position = new { Index = index, Path = index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                Iteration = 1, Kind = 2, Label = "sample", Channel = "bus-a", Port = "0x51" },
                            s.Expected, Actual = "private-reading", s.Status, ElapsedMs = s.Ms
                        })
                    }
                }
            }
        };
        File.WriteAllText(path, JsonSerializer.Serialize(data));
    }

    private static readonly DateTime Start = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly string Key = new('A', 64);
    private static readonly string Fingerprint = new('B', 64);

    [Fact]
    public async Task Reports_mixed_failures_timing_and_review_rows_and_honors_each_limit()
    {
        WriteSnapshot(Baseline, Start, Key, Fingerprint, (0, 50, "a"), (0, 10, "b"), (1, 4, "c"), (1, 2, "d"),
            (0, 5, "old"), (0, 3, "f"));
        WriteSnapshot(Target, Start.AddMinutes(1), Key, Fingerprint, (0, 60, "a"), (1, 11, "b"), (0, 3, "c"), (1, 2, "d"),
            (0, 5, "new"), (0, 3, "f"));
        Assert.Equal(1, await Compare("--max-still-failing", "0"));
        var json = await File.ReadAllTextAsync(Report);
        Assert.DoesNotContain("private-reading", json);
        var doc = JsonNode.Parse(json)!;
        Assert.False(doc["passed"]!.GetValue<bool>());
        Assert.Equal(["newFailures", "slower", "review", "stillFailing"], doc["blockedBy"]!.Deserialize<string[]>()!);
        var summary = doc["summary"]!;
        foreach (var key in new[] { "newFailures", "slower", "fixed", "stillFailing", "changed", "review", "unchanged" })
            Assert.Equal(1, summary[key]!.GetValue<int>());
        var row = doc["rows"]!.AsArray().Single(n => n!["kind"]!.GetValue<string>() == "slower")!;
        Assert.Equal("rpm", row["caseId"]!.GetValue<string>());
        Assert.Equal("bus-a", row["step"]!["channel"]!.GetValue<string>());
        Assert.Equal(50, row["baselineMs"]!.GetValue<int>());
        Assert.Equal(60, row["targetMs"]!.GetValue<int>());
        Assert.Equal(10, row["deltaMs"]!.GetValue<int>());

        string[] allow = ["--max-new-failures", "1", "--max-review", "1"];
        Assert.Equal(1, await Compare(allow));
        Assert.Equal(0, await Compare([.. allow, "--max-slower", "1"]));
        Assert.Equal(0, await Compare([.. allow, "--min-percent", "21"]));
        Assert.Equal(0, await Compare([.. allow, "--min-ms", "11"]));
    }

    [Fact]
    public async Task Changed_input_needs_explicit_acceptance_and_cannot_hide_a_new_failure()
    {
        WriteSnapshot(Baseline, Start, Key, Fingerprint, (0, 2, "1"));
        WriteSnapshot(Target, Start.AddSeconds(1), Key, new string('D', 64), (0, 2, "1"));
        Assert.Equal(1, await Compare());
        Assert.Contains("inputsChanged", await File.ReadAllTextAsync(Report));
        Assert.Equal(0, await Compare("--allow-input-changes"));
        WriteSnapshot(Target, Start.AddSeconds(2), Key, new string('D', 64), (1, 2, "1"));
        Assert.Equal(1, await Compare("--allow-input-changes"));
        Assert.Contains("newFailures", await File.ReadAllTextAsync(Report));
    }

    [Fact]
    public async Task No_comparable_results_blocks_even_if_review_is_permitted()
    {
        WriteSnapshot(Baseline, Start, Key, Fingerprint, (0, 2, "1"));
        WriteSnapshot(Target, Start.AddSeconds(1), Key, Fingerprint, (0, 2, "2"));
        Assert.Equal(1, await Compare("--max-review", "1"));
        Assert.Contains("noComparableResults", await File.ReadAllTextAsync(Report));
    }

    [Fact]
    public async Task Invalid_snapshot_wrong_scope_reversed_time_and_same_run_are_input_errors()
    {
        WriteSnapshot(Baseline, Start, Key, Fingerprint, (0, 2, "1"));
        var original = await File.ReadAllTextAsync(Baseline);
        Assert.Equal(2, await Compare());
        await File.WriteAllTextAsync(Target, original);
        Assert.Equal(2, await Compare());
        WriteSnapshot(Target, Start.AddSeconds(-1), Key, Fingerprint, (0, 1, "1"));
        Assert.Equal(2, await Compare());
        WriteSnapshot(Target, Start.AddSeconds(1), new string('C', 64), Fingerprint, (0, 1, "1"));
        Assert.Equal(2, await Compare("--allow-input-changes"));
        WriteSnapshot(Target, Start.AddSeconds(1), Key, Fingerprint, (0, 1, "1"));
        var valid = await File.ReadAllTextAsync(Target);
        foreach (var invalid in new[] { "{", valid.Replace("\"Schema\":1", "\"Schema\":2", StringComparison.Ordinal),
                     valid.Replace("sample", "secret=abc", StringComparison.Ordinal),
                     valid.Replace("\"Schema\":1", "\"Schema\":1,\"Schema\":1", StringComparison.Ordinal) })
        {
            await File.WriteAllTextAsync(Target, invalid);
            Assert.Equal(2, await Compare());
        }
        Assert.False(File.Exists(Report));
        Assert.Equal(original, await File.ReadAllTextAsync(Baseline));
    }

    [Fact]
    public async Task Bad_options_and_output_errors_never_return_pass_or_overwrite_an_input()
    {
        WriteSnapshot(Baseline, Start, Key, Fingerprint, (0, 2, "1"));
        WriteSnapshot(Target, Start.AddSeconds(1), Key, Fingerprint, (0, 2, "1"));
        var original = await File.ReadAllTextAsync(Baseline);
        Assert.Equal(2, await Compare("--min-ms", "-1"));
        Assert.Equal(2, await Compare("--max-review", "0.5"));
        Assert.Equal(2, await Compare("--max-new-failures", "2147483648"));
        Assert.Equal(2, await Compare("--unknown", "1"));
        Assert.Equal(2, await Compare("--min-percent"));
        Assert.Equal(2, await Compare("--max-slower", "0", "--max-slower", "1"));
        Assert.Equal(2, await Program.Main(["regression", "--baseline", Baseline, "--target", Target, "--output", Baseline]));
        Assert.Equal(2, await Program.Main(["regression", "--baseline", Baseline, "--target", Target, "--output", _dir.FullName]));
        Assert.Equal(original, await File.ReadAllTextAsync(Baseline));
        Assert.False(File.Exists(Report));
    }

    public void Dispose() => _dir.Delete(recursive: true);
}
