using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.HIL.Core.HIL.Contracts;
using PeakCan.Host.Core.HIL;
using System.Text.Json;
using System.Text.Json.Nodes;
using PeakCan.Host.Core.HIL.Regression;

namespace PeakCan.Host.Cli.Tests;

[Collection("CliProgram")]
public sealed class HilCiDiagnosisTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("hil-ci-");
    private string FilePath(string name) => Path.Combine(_folder.FullName, name);
    private string Baseline => FilePath("baseline.json");
    private string Target => FilePath("target.json");
    private string Report => FilePath("regression.json");
    private string Json => FilePath("diagnosis.json");
    private string Html => FilePath("diagnosis.html");
    private Task<int> Compare(params string[] extra) => Program.Main(
        ["regression", "--baseline", Baseline, "--target", Target, "--output", Report, .. extra]);
    private Task<int> Diagnose(params string[] extra) => Compare(["--diagnosis-dir", _folder.FullName, .. extra]);
    private static JsonNode Read(string path) => JsonNode.Parse(File.ReadAllText(path))!;

    // 负数代表失败步骤，绝对值为实际耗时。按列表示步骤，按行表示轮次。
    private static void Write(string path, int day, params int[][] rounds)
    {
        var runs = rounds.Select((values, i) => new
        {
            Id = Guid.NewGuid(), CompletedUtc = new DateTime(2026, 10, day, 0, i, 0, DateTimeKind.Utc),
            Version = $"build-{day}", Fingerprint = new string('A', 64), ElapsedMs = values.Sum(Math.Abs),
            Cases = new[]
            {
                new
                {
                    Id = "<rpm&>", Name = "Motor", Passed = values.All(v => v >= 0),
                    Steps = values.Select((v, index) => new
                    {
                        Position = new { Index = index, Path = index.ToString(CultureInfo.InvariantCulture),
                            Iteration = 1, Kind = 2, Label = "<script>alert(1)", Channel = "bus-a", Port = "0x51" },
                        Expected = "private-expectation", Actual = "private-reading",
                        Status = v < 0 ? 1 : 0, ElapsedMs = Math.Abs(v)
                    })
                }
            }
        }).ToArray();
        var scope = new string('B', 64);
        File.WriteAllText(path, rounds.Length == 1
            ? JsonSerializer.Serialize(new { Schema = 1, Scope = scope, Snapshot = runs[0] })
            : JsonSerializer.Serialize(new { Schema = 2, Scope = scope, Runs = runs }));
    }

    private static JsonNode Finding(JsonNode report, int index) => report["findings"]!.AsArray()
        .Single(item => item!["step"]!["index"]!.GetValue<int>() == index)!;

    [Fact]
    public async Task Single_run_keeps_gate_compatible_and_only_opt_in_creates_safe_reports()
    {
        Write(Baseline, 1, [50, 10]);
        Write(Target, 2, [60, -12]);
        Assert.Equal(1, await Compare());
        var gate = File.ReadAllText(Report);
        Assert.False(File.Exists(Html));
        Assert.False(File.Exists(Json));
        Assert.Equal(1, await Diagnose());
        Assert.Equal(gate, File.ReadAllText(Report));
        using var stream = File.OpenRead(Json);
        Assert.False(HilCiDiagnosisFile.Read(stream).Passed);
        var report = Read(Json);
        Assert.False(report["passed"]!.GetValue<bool>());
        Assert.Equal(1, report["schema"]!.GetValue<int>());
        Assert.Equal("observed", Finding(report, 0)["trend"]!.GetValue<string>());
        Assert.Equal("slower", Finding(report, 0)["current"]!["signal"]!.GetValue<string>());
        Assert.Equal("failure", Finding(report, 1)["current"]!["signal"]!.GetValue<string>());
        var page = File.ReadAllText(Html);
        Assert.Contains("&lt;rpm&amp;&gt;", page);
        Assert.Contains("未通过", page);
        foreach (var body in new[] { page, File.ReadAllText(Json) })
        {
            Assert.DoesNotContain("<script>", body);
            Assert.DoesNotContain("private-reading", body);
            Assert.DoesNotContain("private-expectation", body);
            Assert.DoesNotContain(_folder.FullName, body);
        }
    }

    [Fact]
    public async Task Batch_distinguishes_sustained_spikes_and_intermittent_failures_even_when_allowed()
    {
        Write(Baseline, 1, [50, 50, 50], [99, 50, 50]);
        Write(Target, 2, [60, 55, 50], [70, 50, -72], [59, 88, 50]);
        Assert.Equal(0, await Diagnose("--max-new-failures", "1", "--max-slower", "1"));
        var report = Read(Json);
        Assert.True(report["passed"]!.GetValue<bool>());
        var slow = Finding(report, 0);
        Assert.Equal("sustained", slow["current"]!["signal"]!.GetValue<string>());
        Assert.Equal(50, slow["current"]!["baselineP50Ms"]!.GetValue<int>());
        Assert.Equal(2, slow["hits"]!.AsArray().Count);
        Assert.Equal(20, slow["hits"]![1]!["deltaMs"]!.GetValue<int>());
        Assert.Equal("spike", Finding(report, 1)["current"]!["signal"]!.GetValue<string>());
        var fail = Finding(report, 2);
        Assert.Equal("intermittent", fail["current"]!["signal"]!.GetValue<string>());
        Assert.Equal(2, fail["hits"]![0]!["round"]!.GetValue<int>());
        Assert.Equal(72, fail["hits"]![0]!["elapsedMs"]!.GetValue<int>());
        Assert.Null(fail["hits"]![0]!["deltaMs"]);
        Assert.Contains("偶发失败", File.ReadAllText(Html));
    }

    [Fact]
    public async Task History_is_recomputed_with_one_policy_and_missing_samples_never_count_as_recovery()
    {
        Write(Baseline, 1, [50, 50, 50, 50, 50, 50]);
        Write(FilePath("old.json"), 2, [-51, 50, 50, 50, 50, 50]);
        Write(FilePath("last.json"), 3, [50, -51, -51, 50, 61, -50]);
        Write(Target, 4, [-55, -56, 50, -53, 66]);
        Assert.Equal(1, await Diagnose("--history", FilePath("old.json"), "--history", FilePath("last.json"),
            "--min-ms", "15"));
        var report = Read(Json);
        using var stream = File.OpenRead(Json);
        Assert.Equal(3, HilCiDiagnosisFile.Read(stream).Periods.Length);
        Assert.Equal(3, report["periods"]!.AsArray().Count);
        Assert.Equal(0, report["periods"]![1]!["summary"]!["slower"]!.GetValue<int>());
        Assert.Equal("returned", Finding(report, 0)["trend"]!.GetValue<string>());
        Assert.Equal("ongoing", Finding(report, 1)["trend"]!.GetValue<string>());
        Assert.Equal("recovered", Finding(report, 2)["trend"]!.GetValue<string>());
        Assert.Equal("new", Finding(report, 3)["trend"]!.GetValue<string>());
        Assert.Equal("new", Finding(report, 4)["trend"]!.GetValue<string>());
        Assert.Equal("unverified", Finding(report, 5)["trend"]!.GetValue<string>());
        Assert.Equal(1, report["trends"]!["recovered"]!.GetValue<int>());
        Assert.Contains("build-2", File.ReadAllText(Html));
    }

    [Theory]
    [InlineData("future")]
    [InlineData("sameRun")]
    [InlineData("scope")]
    [InlineData("fingerprint")]
    [InlineData("mixed")]
    [InlineData("overlap")]
    public async Task Incompatible_history_fails_before_publishing_any_report(string problem)
    {
        Write(Baseline, 1, [50]);
        Write(Target, 3, [50], [50]);
        var prior = FilePath("prior.json");
        Write(prior, problem == "future" ? 4 : 2, [52], [52]);
        var file = Read(prior);
        if (problem == "sameRun") file["Runs"]![1]!["Id"] = Read(Target)["Runs"]![0]!["Id"]!.DeepClone();
        if (problem == "scope") file["Scope"] = new string('D', 64);
        if (problem == "fingerprint")
            foreach (var run in file["Runs"]!.AsArray()) run!["Fingerprint"] = new string('F', 64);
        File.WriteAllText(prior, file.ToJsonString());
        if (problem == "mixed") Write(prior, 2, [52]);
        string[] extra = problem == "overlap" ? ["--history", prior] : [];
        Assert.Equal(2, await Diagnose(["--history", prior, "--allow-input-changes", .. extra]));
        Assert.False(File.Exists(Report));
        Assert.False(File.Exists(Html));
        Assert.False(File.Exists(Json));
    }

    [Fact]
    public async Task Rejects_collisions_and_retains_all_input_and_existing_files()
    {
        Write(Baseline, 1, [50]);
        Write(Target, 3, [50]);
        Write(Report, 2, [52]);
        var original = File.ReadAllText(Report);
        Assert.Equal(2, await Diagnose("--history", Report));
        Assert.Equal(original, File.ReadAllText(Report));
        Assert.Equal(2, await Compare("--history", Baseline));
        File.WriteAllText(Html, "keep");
        Assert.Equal(2, await Diagnose());
        Assert.Equal("keep", File.ReadAllText(Html));
        Assert.False(File.Exists(Json));
        Assert.Equal(original, File.ReadAllText(Report));
    }

    [Fact]
    public async Task A_prior_failure_does_not_turn_an_unrelated_timing_regression_into_a_recurrence()
    {
        Write(Baseline, 1, [50, 50]);
        Write(FilePath("old.json"), 2, [-60, -60]);
        Write(FilePath("last.json"), 3, [50, -60]);
        Write(Target, 4, [60, 60]);
        Assert.Equal(1, await Diagnose("--history", FilePath("old.json"), "--history", FilePath("last.json")));
        var report = Read(Json);
        Assert.Equal("new", Finding(report, 0)["trend"]!.GetValue<string>());
        Assert.Equal("changed", Finding(report, 1)["trend"]!.GetValue<string>());
    }

    [Fact]
    public async Task Changed_inputs_preserve_gate_counts_and_defer_timing_interpretation()
    {
        Write(Baseline, 1, [50]);
        Write(Target, 2, [60], [61]);
        var file = Read(Baseline);
        file["Snapshot"]!["Fingerprint"] = new string('E', 64);
        File.WriteAllText(Baseline, file.ToJsonString());
        Assert.Equal(0, await Diagnose("--allow-input-changes", "--max-slower", "1"));
        var report = Read(Json);
        Assert.True(report["inputsChanged"]!.GetValue<bool>());
        Assert.Equal(1, report["periods"]![0]!["summary"]!["slower"]!.GetValue<int>());
        Assert.Equal("review", Finding(report, 0)["current"]!["signal"]!.GetValue<string>());
        Assert.Empty(Finding(report, 0)["hits"]!.AsArray());
    }

    [Fact]
    public async Task Batch_case_failures_do_not_inherit_the_duration_of_a_passing_step()
    {
        Write(Baseline, 1, [50]);
        Write(Target, 2, [50], [50]);
        var file = Read(Target);
        foreach (var run in file["Runs"]!.AsArray()) run!["Cases"]![0]!["Passed"] = false;
        File.WriteAllText(Target, file.ToJsonString());
        Assert.Equal(1, await Diagnose());
        var finding = Assert.Single(Read(Json)["findings"]!.AsArray())!;
        Assert.Null(finding["step"]);
        Assert.Equal(2, finding["hits"]!.AsArray().Count);
        Assert.Null(finding["hits"]![0]!["elapsedMs"]);
        Assert.Contains("用例级结果", File.ReadAllText(Html));
    }

    [Fact]
    public async Task Missing_gate_directory_and_conflicting_output_do_not_leave_success_diagnostics()
    {
        Write(Baseline, 1, [50]);
        Write(Target, 2, [50]);
        foreach (var path in new[] { Json, Html, FilePath("missing/gate.json") })
        {
            Assert.Equal(2, await Program.Main(["regression", "--baseline", Baseline, "--target", Target,
                "--output", path, "--diagnosis-dir", _folder.FullName]));
            Assert.False(File.Exists(Html));
            Assert.False(File.Exists(Json));
        }
    }

    [Fact]
    public async Task Stable_run_creates_a_new_diagnosis_directory_even_without_findings()
    {
        Write(Baseline, 1, [50]);
        Write(Target, 2, [50]);
        var path = FilePath("run 2");
        Assert.Equal(0, await Compare("--diagnosis-dir", path));
        var json = Path.Combine(path, "diagnosis.json");
        Assert.Empty(Read(json)["findings"]!.AsArray());
        Assert.Contains("准入通过", File.ReadAllText(Path.Combine(path, "diagnosis.html")));
        Assert.Equal(2, await Compare("--diagnosis-dir", path));
    }

    [Fact]
    public async Task Explicit_case_capture_binds_a_new_log_index_to_the_snapshot_and_never_reuses_a_directory()
    {
        var (dbc, ecu, suite) = CliReportIntegrationTests.WriteTempE2E(failingCase: false);
        try
        {
            string[] args = ["--dbc", dbc, "--ecu", ecu, "--suite", suite, "--capture-case-logs"];
            Assert.Equal(2, await Program.Main(args));
            var dir = Target + ".logs";
            Directory.CreateDirectory(dir);
            Assert.Equal(2, await Program.Main([.. args, "--snapshot", Target]));
            Assert.False(File.Exists(Target));

            Assert.Equal(0, await Program.Main([.. args, "--snapshot", Baseline, "--repeat", "2"]));
            var folder = Baseline + ".logs";
            var index = Read(Path.Combine(folder, "index.json"));
            Assert.Equal(2, index["Runs"]!.AsArray().Count);
            Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Baseline))),
                index["SnapshotHash"]!.GetValue<string>());
            var runs = Read(Baseline)["Runs"]!.AsArray();
            for (var i = 0; i < runs.Count; i++)
            {
                var log = index["Runs"]![i]![0]!;
                var name = $"case_0_{runs[i]!["Id"]!.GetValue<Guid>():N}.asc";
                Assert.Equal(name, log["FileName"]!.GetValue<string>());
                Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(folder, name)))),
                    log["Sha256"]!.GetValue<string>());
                Assert.NotEmpty(log["Steps"]!.AsObject());
            }
            Assert.DoesNotContain("FramesAroundFailure", File.ReadAllText(Baseline));
        }
        finally
        {
            File.Delete(dbc);
            File.Delete(ecu);
            File.Delete(suite);
        }
    }

    private string Zip => FilePath("diagnosis.zip");

    private void Record(int round, bool duplicateEnd = false)
    {
        var runs = Read(Target)["Runs"]!.AsArray();
        var folder = Directory.CreateDirectory(Target + ".logs");
        var data = "0.000000 02 400 1 00\n0.001000 02 101 1 11\n0.002000 02 111 1 22\n" +
            "0.002000 02 123 3 AB CD EF\n0.005000 02 101 1 44\n0.006000 02 500 1 FF\n";
        if (duplicateEnd) data = data.Replace("0.006000", "0.005000", StringComparison.Ordinal);
        var logs = runs.Select(_ => new HilCaseLog?[1]).ToArray();
        var failures = runs.Select(_ => Array.Empty<HilCiFailure>()).ToArray();
        for (var i = 0; i <= round; i++)
        {
            var name = $"case_0_{runs[i]!["Id"]!.GetValue<Guid>():N}.asc";
            var path = Path.Combine(folder.FullName, name);
            File.WriteAllText(path, data);
            logs[i][0] = new(name, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), 100_000,
                new Dictionary<ushort, ushort> { [0x51] = 2 })
            {
                Steps = new Dictionary<int, HilStepTiming> { [0] = new(0x51, 100_000, 105_000) }
            };
        }
        failures[round] = [new(0, 1, true,
            [HilCiFrameStamp.From(102_000, 0x51, 0x123, false, FrameFlags.None, [0xAB, 0xCD, 0xEF])])];
        var capture = new HilCiCapture(1, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Target))), logs, failures);
        using var stream = File.Create(Path.Combine(folder.FullName, HilCiCapture.IndexName));
        capture.Write(stream);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Evidence_contains_only_verified_hits_and_earlier_pass_with_explicit_payload_policy(bool raw)
    {
        Write(Baseline, 1, [50, 10, 50]);
        Write(Target, 2, [51, 10, 50], [79, -12, 50], [50, 10, 50]);
        Record(1);
        Assert.Equal(1, await Compare());
        var gate = File.ReadAllText(Report);
        Assert.False(File.Exists(Zip));
        Assert.Equal(1, await Diagnose(raw ? ["--evidence", "--include-frame-data"] : ["--evidence"]));
        Assert.Equal(gate, File.ReadAllText(Report));

        using var archive = ZipFile.OpenRead(Zip);
        Assert.Equal(3, archive.Entries.Count);
        using var reader = new StreamReader(archive.GetEntry("evidence.json")!.Open());
        var content = reader.ReadToEnd();
        Assert.DoesNotContain("private-", content);
        Assert.DoesNotContain(".asc", content);
        Assert.DoesNotContain("Motor", content);
        Assert.Equal(raw, content.Contains("AB CD EF", StringComparison.Ordinal));
        var proof = HilCiEvidence.Read(System.Text.Encoding.UTF8.GetBytes(content), default);
        var ids = proof.Diagnosis.Periods[^1].RunIds;
        Assert.Equal(4, proof.Steps.Length);
        var hits = proof.Steps.Where(s => s.Run == ids[1]).ToArray();
        Assert.Equal(2, hits.Length);
        Assert.All(hits, s => Assert.Equal(ids[0], s.Reference));
        var failure = hits.Single(s => s.Failure is not null);
        Assert.True(failure.Failure!.Timeout);
        Assert.Equal(0x123u, Assert.Single(failure.Frames).Id);
        var timing = hits.Single(s => s.Window is not null);
        Assert.Equal(new uint[] { 0x101, 0x111, 0x123, 0x101 }, timing.Frames.Select(f => f.Id));
        Assert.All(proof.Steps.SelectMany(s => s.Frames), f => Assert.Equal(raw, f.Hex is not null));
        Assert.DoesNotContain(proof.Steps, s => s.Run == ids[2]);
    }

    [Theory]
    [InlineData("index")]
    [InlineData("asc")]
    [InlineData("collision")]
    [InlineData("logs")]
    public async Task Invalid_evidence_never_replaces_gate_or_leaves_published_diagnostics(string problem)
    {
        Write(Baseline, 1, [50, 10]);
        Write(Target, 2, [51, 10], [79, -12]);
        Record(1);
        var logs = Target + ".logs";
        if (problem == "index") File.AppendAllText(Target, " ");
        if (problem == "asc")
            foreach (var file in Directory.GetFiles(logs, "*.asc")) File.AppendAllText(file, "\n");
        if (problem == "collision") File.WriteAllText(Zip, "keep");
        File.WriteAllText(Report, "kept gate");
        if (problem == "logs")
        {
            var path = Path.Combine(logs, "index.json");
            var saved = File.ReadAllText(path);
            Assert.Equal(2, await Program.Main(["regression", "--baseline", Baseline, "--target", Target,
                "--output", path, "--diagnosis-dir", _folder.FullName, "--evidence"]));
            Assert.Equal(saved, File.ReadAllText(path));
        }
        else Assert.Equal(2, await Diagnose("--evidence"));
        Assert.Equal("kept gate", File.ReadAllText(Report));
        Assert.False(File.Exists(Json));
        Assert.False(File.Exists(Html));
        if (problem == "collision") Assert.Equal("keep", File.ReadAllText(Zip));
        else Assert.False(File.Exists(Zip));
    }

    [Fact]
    public async Task Evidence_requires_explicit_paths_and_allows_a_pass_with_no_hits()
    {
        Write(Baseline, 1, [50]);
        Write(Target, 2, [50]);
        Assert.Equal(2, await Compare("--evidence"));
        Assert.Equal(2, await Diagnose("--include-frame-data"));
        Assert.Equal(2, await Diagnose("--evidence", "--evidence"));
        Assert.Equal(2, await Program.Main(["regression", "--baseline", Baseline, "--target", Target,
            "--output", Zip, "--diagnosis-dir", _folder.FullName, "--evidence"]));
        Assert.False(File.Exists(Zip));
        Assert.Equal(0, await Diagnose("--evidence"));
        Assert.True(File.Exists(Zip));
    }

    [Fact]
    public async Task Ambiguous_window_drops_only_unverifiable_timing_frames_and_its_unused_reference()
    {
        Write(Baseline, 1, [50, 10]);
        Write(Target, 2, [50, 10], [75, -12]);
        Record(1, duplicateEnd: true);
        Assert.Equal(1, await Diagnose("--evidence"));
        using var zip = File.OpenRead(Zip);
        var proof = HilCiEvidence.Read(HilEvidenceZip.Read(zip, default).Json, default);
        var timing = Assert.Single(proof.Steps, s => s.Key.Step?.Index == 0);
        Assert.Null(timing.Window);
        Assert.Null(timing.Reference);
        Assert.Empty(timing.Frames);
        Assert.Single(proof.Steps.SelectMany(s => s.Frames));
    }

    [Fact]
    public async Task A_single_failure_can_use_the_baseline_without_logs_but_never_across_changed_inputs()
    {
        Write(Baseline, 1, [50]);
        Write(Target, 2, [-59]);
        Assert.Equal(1, await Diagnose("--evidence"));
        using var zip = File.OpenRead(Zip);
        var proof = HilCiEvidence.Read(HilEvidenceZip.Read(zip, default).Json, default);
        var hit = proof.Find(proof.Diagnosis.Findings.Single(), 1);
        Assert.Empty(hit.Frames);
        Assert.Equal(50, proof.Prior(hit)!.ElapsedMs);

        var other = Read(Target);
        other["Snapshot"]!["Fingerprint"] = new string('D', 64);
        File.WriteAllText(Target, other.ToJsonString());
        var path = FilePath("changed");
        Assert.Equal(1, await Compare("--diagnosis-dir", path, "--allow-input-changes", "--evidence"));
        using var changed = File.OpenRead(Path.Combine(path, "diagnosis.zip"));
        var different = HilCiEvidence.Read(HilEvidenceZip.Read(changed, default).Json, default);
        Assert.Null(Assert.Single(different.Steps).Reference);
    }

    [Fact]
    public async Task Snapshot_preserves_structured_fault_action_for_ci_evidence()
    {
        Write(Baseline, 1, [50]);
        Write(Target, 2, [60], [-60]);
        void Patch(string path, bool hasRuns)
        {
            var root = Read(path);
            IEnumerable<JsonNode> runs = hasRuns
                ? root["Runs"]!.AsArray().Select(node => node!)
                : [root["Snapshot"]!];
            foreach (var run in runs)
            {
                var step = run["Cases"]![0]!["Steps"]![0]!;
                step["Position"]!["Kind"] = (int)TestCaseStepKind.InjectFault;
                step["FaultAction"] = new JsonObject
                {
                    ["Type"] = (int)FaultType.Drop,
                    ["Direction"] = (int)FaultDirection.Send,
                    ["TargetChannel"] = "bus-a"
                };
            }
            File.WriteAllText(path, root.ToJsonString());
        }
        Patch(Baseline, hasRuns: false);
        Patch(Target, hasRuns: true);

        Assert.Equal(1, await Diagnose("--evidence"));

        using var zip = File.OpenRead(Zip);
        var proof = HilCiEvidence.Read(HilEvidenceZip.Read(zip, default).Json, default);
        Assert.True(proof.Diagnosis.Findings.Length > 0 && proof.Steps.Length > 0,
            $"findings={proof.Diagnosis.Findings.Length}, steps={proof.Steps.Length}, " +
            string.Join(";", proof.Diagnosis.Findings.Select(f =>
                $"{f.CaseId}:{f.Current?.Signal}:{f.Hits.Length}:{f.Step?.Kind}")));
        var hit = proof.Steps.First(s => s.FaultAction is not null);
        Assert.Equal(FaultType.Drop, hit.FaultAction!.Type);
        Assert.Equal(FaultDirection.Send, hit.FaultAction.Direction);
        Assert.Equal("bus-a", hit.FaultAction.TargetChannel);
    }

    public void Dispose() => _folder.Delete(recursive: true);
}
