using System.Text.Json.Nodes;
using PeakCan.Host.Infrastructure.Cli;

namespace PeakCan.Host.Cli.Tests;

[Collection("CliProgram")]
public sealed class HilStabilityCommandTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("hil-rounds-");
    private string FilePath(string name) => Path.Combine(_folder.FullName, name);
    private string Baseline => FilePath("baseline.json");
    private string Target => FilePath("target.json");
    private string Report => FilePath("diff.json");
    private Task<int> Compare(params string[] extra) => Program.Main(
        ["regression", "--baseline", Baseline, "--target", Target, "--output", Report, .. extra]);

    [Fact]
    public async Task Suite_timeout_inside_last_case_stops_without_publishing_a_partial_batch()
    {
        var (dbc, ecu, suite) = CliReportIntegrationTests.WriteTempE2E(failingCase: false);
        try
        {
            var source = JsonNode.Parse(await File.ReadAllTextAsync(suite))!;
            source["timeoutMs"] = 60;
            source["cases"]![0]!["steps"] = JsonNode.Parse(
                """[{"parameters":{"$kind":"delay","milliseconds":600}}]""");
            await File.WriteAllTextAsync(suite, source.ToJsonString());
            var exit = await Program.Main(["--dbc", dbc, "--ecu", ecu, "--suite", suite, "--repeat", "3",
                "--snapshot", Target, "--format", "json", "--output", FilePath("result.json")]);
            Assert.Equal(2, exit);
            Assert.True(File.Exists(FilePath("result-001.json")));
            Assert.False(File.Exists(FilePath("result-002.json")));
            Assert.False(File.Exists(Target));
        }
        finally
        {
            File.Delete(dbc);
            File.Delete(ecu);
            File.Delete(suite);
        }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("51")]
    [InlineData("2.5")]
    public void Repeat_count_is_validated(string value) =>
        Assert.Throws<ArgumentException>(() => CliArgsParser.Parse(
            ["--dbc", "x", "--suite", "y", "--ecu", "z", "--snapshot", Target, "--repeat", value]));

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task Repeated_runs_keep_each_junit_and_publish_one_complete_batch(bool failing, int exitCode)
    {
        var (dbc, ecu, suite) = CliReportIntegrationTests.WriteTempE2E(failing);
        try
        {
            string[] run = ["--dbc", dbc, "--ecu", ecu, "--suite", suite, "--format", "junit", "--repeat", "3"];
            Assert.Equal(exitCode, await Program.Main([.. run, "--snapshot", Baseline, "--output", FilePath("v1.xml")]));
            var file = JsonNode.Parse(await File.ReadAllTextAsync(Baseline))!;
            Assert.Equal(2, file["Schema"]!.GetValue<int>());
            var rounds = file["Runs"]!.AsArray();
            Assert.Equal(3, rounds.Count);
            Assert.Equal(3, rounds.Select(r => r!["Id"]!.GetValue<string>()).Distinct().Count());
            Assert.True(File.Exists(FilePath("v1-001.xml")));
            Assert.True(File.Exists(FilePath("v1-003.xml")));
            Assert.Equal(exitCode, await Program.Main([.. run, "--snapshot", Target, "--output", FilePath("v2.xml")]));
            Assert.Equal(0, await Compare("--min-ms", "60000"));
            var json = JsonNode.Parse(await File.ReadAllTextAsync(Report))!;
            Assert.Equal(2, json["schema"]!.GetValue<int>());
            Assert.Equal(3, json["target"]!["runs"]!.GetValue<int>());
            Assert.Equal(exitCode, json["summary"]!["stillFailing"]!.GetValue<int>());
            Assert.Equal(exitCode, await Compare("--max-failure-rate", "0", "--min-ms", "60000"));
        }
        finally
        {
            File.Delete(dbc);
            File.Delete(ecu);
            File.Delete(suite);
        }
    }

    [Fact]
    public async Task Single_baseline_can_gate_a_batch_without_disclosing_measurements()
    {
        var (dbc, ecu, suite) = CliReportIntegrationTests.WriteTempE2E(failingCase: false);
        try
        {
            string[] run = ["--dbc", dbc, "--ecu", ecu, "--suite", suite, "--format", "junit"];
            Assert.Equal(0, await Program.Main([.. run, "--snapshot", Baseline, "--output", FilePath("base.xml")]));
            Assert.Equal(0, await Program.Main([.. run, "--snapshot", Target, "--repeat", "3", "--output", FilePath("next.xml")]));
            var file = JsonNode.Parse(await File.ReadAllTextAsync(Target))!;
            var runs = file["Runs"]!.AsArray();
            var item = runs[1]!["Cases"]![0]!;
            item["Passed"] = false;
            item["Steps"]![1]!["Status"] = 1;
            item["Steps"]![1]!["Actual"] = "private-reading";
            await File.WriteAllTextAsync(Target, file.ToJsonString());
            string[] limits = ["--max-new-failures", "1", "--min-ms", "60000"];
            Assert.Equal(1, await Compare([.. limits, "--max-intermittent", "0", "--max-failure-rate", "33.33"]));
            var body = await File.ReadAllTextAsync(Report);
            Assert.DoesNotContain("private-reading", body);
            var diff = JsonNode.Parse(body)!;
            Assert.Equal(1, diff["baseline"]!["runs"]!.GetValue<int>());
            Assert.Equal(1, diff["intermittent"]!.GetValue<int>());
            Assert.Equal(2, diff["blockedBy"]!.AsArray().Count);
            Assert.Equal(0, await Compare([.. limits, "--max-intermittent", "1", "--max-failure-rate", "33.34"]));
            Assert.Equal(2, await Compare("--max-failure-rate", "101"));
            Assert.Equal(2, await Compare("--max-failure-rate", "-1"));
            Assert.Equal(2, await Compare("--max-worsened", "-1"));
            runs[1]!["Id"] = runs[0]!["Id"]!.DeepClone();
            await File.WriteAllTextAsync(Target, file.ToJsonString());
            Assert.Equal(2, await Compare("--allow-input-changes"));
        }
        finally
        {
            File.Delete(dbc);
            File.Delete(ecu);
            File.Delete(suite);
        }
    }

    [Fact]
    public async Task Conflicts_in_later_rounds_are_detected_before_writing_any_results()
    {
        var (dbc, ecu, suite) = CliReportIntegrationTests.WriteTempE2E(failingCase: false);
        try
        {
            string[] run = ["--dbc", dbc, "--ecu", ecu, "--suite", suite, "--format", "junit", "--repeat", "3"];
            Assert.Throws<ArgumentException>(() => CliArgsParser.Parse(run));
            await File.WriteAllTextAsync(FilePath("next-003.xml"), "preserve");
            Assert.Equal(2, await Program.Main([.. run, "--snapshot", Target, "--output", FilePath("next.xml")]));
            Assert.False(File.Exists(FilePath("next-001.xml")));
            Assert.False(File.Exists(Target));
            Assert.Equal("preserve", await File.ReadAllTextAsync(FilePath("next-003.xml")));
        }
        finally
        {
            File.Delete(dbc);
            File.Delete(ecu);
            File.Delete(suite);
        }
    }

    public void Dispose() => _folder.Delete(recursive: true);
}
