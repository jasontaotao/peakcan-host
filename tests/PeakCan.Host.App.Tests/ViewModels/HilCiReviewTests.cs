using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Regression;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class HilCiReviewTests : IDisposable
{
    private readonly HilBatchDiagnosisTests _fixture = new();
    private string Folder => Path.GetDirectoryName(_fixture.Report)!;
    internal string Report => Path.Combine(Folder, "diagnosis.json");
    internal string Target => Path.Combine(Folder, "target.snapshot.json");
    private string Logs => Target + ".logs";
    private string Index => Path.Combine(Logs, "index.json");

    internal HilViewModel Host(bool local = true)
    {
        var host = _fixture.Host(local, timedStepIndex: 1);
        var diff = _fixture.Result;
        var gate = new HilStabilityPolicy();
        var report = HilCiDiagnosis.Create(diff.Baseline!, diff.Target, diff.Policy, gate, gate.Evaluate(diff, diff.Policy),
            HilCiScan.Batch(diff), []);
        File.WriteAllText(Report, JsonSerializer.Serialize(report, HilCiDiagnosisFile.Options));
        using (var file = File.Create(Target)) diff.Target.Write(file);
        _fixture.Dialogs.ShowOpenDialog(Arg.Any<string>()).Returns(Report, Target);
        return host;
    }

    [Fact]
    public async Task Import_is_read_only_and_reopens_exact_local_failure_and_timing_without_losing_selection()
    {
        using var host = Host();
        var count = host.RunHistory.Count;
        await host.OpenCiCommand.ExecuteAsync(null);
        var panel = host.Ci!;
        panel.Should().NotBeNull(host.EvidenceStatus);
        panel.Items.Should().HaveCount(2);
        panel.ReviewCommand.CanExecute(null).Should().BeFalse();
        await panel.LinkCommand.ExecuteAsync(null);
        panel.ReviewCommand.CanExecute(null).Should().BeTrue(panel.Notice);
        panel.SelectedHit = panel.Selected!.Hits[^1];
        await panel.ReviewCommand.ExecuteAsync(null);
        host.Review!.Selected!.Reason.Should().Be("send failed");
        host.ReviewBackLabel.Should().Be("返回 CI 诊断");
        host.CloseReviewCommand.Execute(null);
        panel.SelectedHit!.Number.Should().Be(3);
        panel.Search = "转速";
        panel.Items.Should().ContainSingle();
        panel.SelectedHit!.Number.Should().Be(2);
        await panel.ReviewCommand.ExecuteAsync(null);
        host.Timing.Should().NotBeNull(panel.Notice);
        host.Timing!.BackLabel.Should().Be("返回 CI 诊断");
        host.Timing.Messages.Should().NotBeEmpty();
        host.CloseTimingCommand.Execute(null);
        panel.Search.Should().Be("转速");
        host.CloseCiCommand.Execute(null);
        host.Ci.Should().BeNull();
        host.RunHistory.Should().HaveCount(count);
        host.OpenCiCommand.CanExecute(null).Should().BeTrue();
    }

    [Theory]
    [InlineData("schema")]
    [InlineData("gate")]
    [InlineData("round")]
    [InlineData("repeat")]
    [InlineData("count")]
    [InlineData("null")]
    public async Task Invalid_documents_are_rejected_before_showing_results(string problem)
    {
        using var host = Host();
        var doc = JsonNode.Parse(File.ReadAllText(Report))!;
        if (problem == "schema") doc["schema"] = 3;
        if (problem == "gate")
        {
            doc["passed"] = true;
            doc["blockedBy"] = new JsonArray();
        }
        if (problem == "round") doc["findings"]![0]!["hits"]![0]!["round"] = 0;
        if (problem == "repeat") doc["findings"]!.AsArray().Add(doc["findings"]![0]!.DeepClone());
        if (problem == "count") doc["periods"]![0]!["rounds"] = 4;
        if (problem == "null") doc["findings"]![0] = null;
        File.WriteAllText(Report, doc.ToJsonString());
        await host.OpenCiCommand.ExecuteAsync(null);
        host.Ci.Should().BeNull();
        host.EvidenceStatus.Should().Contain("无法导入");
        host.Review.Should().BeNull();
    }

    [Theory]
    [InlineData("run")]
    [InlineData("fingerprint")]
    [InlineData("step")]
    [InlineData("elapsed")]
    [InlineData("port")]
    public async Task A_mismatched_target_must_not_redirect_review_to_another_step(string problem)
    {
        using var host = Host();
        var doc = JsonNode.Parse(File.ReadAllText(Target))!;
        var runs = doc["Runs"]!.AsArray();
        if (problem == "run") runs[1]!["Id"] = Guid.NewGuid();
        if (problem == "fingerprint")
            foreach (var run in runs) run!["Fingerprint"] = new string('C', 64);
        var step = runs[1]!["Cases"]![0]!["Steps"]![0]!;
        if (problem == "step") step["Position"]!["Iteration"] = 9;
        if (problem == "elapsed") step["ElapsedMs"] = 999;
        if (problem == "port") step["Position"]!["Port"] = "0x53";
        File.WriteAllText(Target, doc.ToJsonString());
        await host.OpenCiCommand.ExecuteAsync(null);
        var panel = host.Ci!;
        await panel.LinkCommand.ExecuteAsync(null);
        panel.Notice.Should().Contain("无法关联");
        panel.ReviewCommand.CanExecute(null).Should().BeFalse();
        panel.Items.Should().HaveCount(2);
    }

    private string WriteCapture(bool duplicate = false)
    {
        Directory.CreateDirectory(Logs);
        var runs = _fixture.Result.Target.Runs;
        var rows = "0.000000 02 100 1 11\n0.000000 02 101 1 33\n0.001000 02 100 1 44";
        if (duplicate) rows += "\n0.001000 02 100 1 44";
        var log = HilTraceNavigationTests.WriteLog(Logs, rows);
        var name = $"case_0_{runs[1].Id:N}.asc";
        var path = Path.Combine(Logs, name);
        File.Move(Path.Combine(Logs, log.FileName), path);
        log = log with
        {
            FileName = name,
            Steps = new Dictionary<int, HilStepTiming> { [0] = new(0x52, 100000, 101000, true) }
        };
        var stamp = HilCiFrameStamp.From(101000, 0x52, 0x100, false, FrameFlags.None, [0x44]);
        var first = HilCiFrameStamp.From(100000, 0x52, 0x101, false, FrameFlags.None, [0x33]);
        var index = new HilCiCapture(1, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Target))),
            [[null], [log], [null]], [[], [new(0, 0, true, [first, stamp])], []]);
        using var stream = File.Create(Index);
        index.Write(stream);
        return path;
    }

    [Fact]
    public async Task CI_capture_selects_only_recorded_frames_even_when_timestamps_collide_and_rechecks_on_reopen()
    {
        using var host = Host(local: false);
        var log = WriteCapture();
        await host.OpenCiCommand.ExecuteAsync(null);
        var panel = host.Ci!;
        await panel.LinkCommand.ExecuteAsync(null);
        await panel.ReviewCommand.ExecuteAsync(null);
        host.Review.Should().NotBeNull(panel.Notice);
        var selected = host.Review!.Selected!;
        selected.Frames.Select(f => f.Hex).Should().Equal("33", "44");
        selected.Reason.Should().Contain("超时");
        host.CloseReviewCommand.Execute(null);
        File.AppendAllText(log, "\n");
        await panel.ReviewCommand.ExecuteAsync(null);
        host.Review.Should().BeNull();
        panel.Notice.Should().Contain("不一致");
        host.RunHistory.Should().BeEmpty();
    }

    [Theory]
    [InlineData("path")]
    [InlineData("digest")]
    [InlineData("ambiguous")]
    public async Task Untrusted_log_names_changed_snapshots_and_ambiguous_frames_do_not_open_review(string issue)
    {
        using var host = Host(local: false);
        WriteCapture(issue == "ambiguous");
        if (issue == "path")
        {
            var node = JsonNode.Parse(File.ReadAllText(Index))!;
            node["Runs"]![1]![0]!["FileName"] = "../log.asc";
            File.WriteAllText(Index, node.ToJsonString());
        }
        if (issue == "digest") File.AppendAllText(Target, " ");
        await host.OpenCiCommand.ExecuteAsync(null);
        var panel = host.Ci!;
        await panel.LinkCommand.ExecuteAsync(null);
        if (panel.ReviewCommand.CanExecute(null)) await panel.ReviewCommand.ExecuteAsync(null);
        host.Review.Should().BeNull();
        panel.Notice.Should().Contain("无法");
    }

    [Fact]
    public async Task Portable_timing_uses_the_matched_leaf_window_and_keeps_the_original_round()
    {
        using var host = Host(local: false);
        Directory.CreateDirectory(Logs);
        var run = _fixture.Result.Target.Runs[1];
        var log = HilTraceNavigationTests.WriteLog(Logs, "0.000000 02 100 1 11\n0.010000 02 100 1 22\n0.035000 02 100 1 33");
        var name = $"case_0_{run.Id:N}.asc";
        File.Move(Path.Combine(Logs, log.FileName), Path.Combine(Logs, name));
        log = log with
        {
            FileName = name,
            Steps = new Dictionary<int, HilStepTiming> { [1] = new(0x52, 100000, 135000, true) }
        };
        var index = new HilCiCapture(1, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Target))),
            [[null], [log], [null]], [[], [], []]);
        using (var stream = File.Create(Index)) index.Write(stream);
        await host.OpenCiCommand.ExecuteAsync(null);
        var panel = host.Ci!;
        panel.Search = "转速";
        await panel.LinkCommand.ExecuteAsync(null);
        await panel.ReviewCommand.ExecuteAsync(null);
        host.Timing.Should().NotBeNull(panel.Notice);
        host.Timing!.Frames.Select(f => f.Data).Should().Equal("11", "22", "33");
        host.Timing.Frames[2].Interval.Should().Be("25");
        host.CloseTimingCommand.Execute(null);
        panel.SelectedHit!.Number.Should().Be(2);
        panel.SelectedHit = panel.Selected!.Hits[0];
        panel.ReviewCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task A_snapshot_without_evidence_does_not_invent_a_local_trace()
    {
        using var host = Host(local: false);
        await host.OpenCiCommand.ExecuteAsync(null);
        var panel = host.Ci!;
        await panel.LinkCommand.ExecuteAsync(null);
        panel.ReviewCommand.CanExecute(null).Should().BeFalse();
        panel.Notice.Should().Contain("缺少");
        panel.Filter = "本次观察";
        panel.Search = "不存在";
        panel.Items.Should().BeEmpty();
        panel.Search = "";
        panel.Items.Should().HaveCount(2);
        host.RunHistory.Should().BeEmpty();
    }

    internal async Task WritePackageAsync(bool raw = false)
    {
        Directory.CreateDirectory(Logs);
        var target = _fixture.Result.Target;
        var log = HilTraceNavigationTests.WriteLog(Logs,
            "0.000000 02 100 1 11\n0.010000 02 100 1 22\n0.035000 02 100 1 33\n0.036000 02 111 1 44");
        var name = $"case_0_{target.Runs[1].Id:N}.asc";
        File.Move(Path.Combine(Logs, log.FileName), Path.Combine(Logs, name));
        log = log with
        {
            FileName = name,
            Steps = new Dictionary<int, HilStepTiming> { [1] = new(0x52, 100000, 135000, true) }
        };
        var stamp = HilCiFrameStamp.From(136000, 0x52, 0x111, false, FrameFlags.None, [0x44]);
        var index = new HilCiCapture(1, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Target))),
            [[null], [log], [null]], [[], [new(0, 0, true, [stamp])], []]);
        using (var stream = File.Create(Index)) index.Write(stream);
        var baseline = _fixture.Result.Baseline!;
        var before = log with { FileName = $"case_0_{baseline.Runs[0].Id:N}.asc" };
        File.Copy(Path.Combine(Logs, name), Path.Combine(Logs, before.FileName));
        using var file = File.OpenRead(Report);
        var proof = await HilCiEvidenceBuilder.BuildAsync(HilCiDiagnosisFile.Read(file),
            new(baseline, Logs, new(1, "", [[before]], [[]])), HilCiInput.Load(Target, true), raw);
        using (var stream = File.Create(_fixture.Archive)) proof.Write(stream, "CI report"u8.ToArray());
        _fixture.Dialogs.ShowOpenDialog(Arg.Any<string>()).Returns(_fixture.Archive);
        File.Delete(Target);
        Directory.Move(Logs, Path.Combine(Folder, "detached"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Package_opens_without_snapshot_through_both_history_commands_and_restores_the_round(bool raw)
    {
        using var host = Host(local: false);
        await WritePackageAsync(raw);
        if (raw) await host.OpenEvidenceCommand.ExecuteAsync(null);
        else await host.OpenCiCommand.ExecuteAsync(null);
        var panel = host.Ci!;
        panel.Should().NotBeNull(host.EvidenceStatus);
        panel.LinkCommand.CanExecute(null).Should().BeFalse();
        panel.ReviewCommand.CanExecute(null).Should().BeTrue(panel.Notice);
        await panel.ReviewCommand.ExecuteAsync(null);
        host.Review.Should().NotBeNull(panel.Notice);
        host.Review!.IsOffline.Should().BeTrue();
        host.Review.Selected!.Frames.Should().ContainSingle().Which.Hex.Should().Be(raw ? "44" : "已隐藏");
        host.Review.Selected.Reason.Should().Contain("超时");
        host.Review.PreviousDuration.Should().Be("20 ms");
        host.ReviewBackLabel.Should().Be("返回 CI 诊断");
        host.CloseReviewCommand.Execute(null);
        panel.SelectedHit = panel.Selected!.Hits[^1];
        panel.Notice.Should().Contain("未附报文");
        await panel.ReviewCommand.ExecuteAsync(null);
        host.Review!.Selected!.Frames.Should().BeEmpty();
        host.CloseReviewCommand.Execute(null);
        panel.Search = "转速";
        panel.SelectedHit!.Number.Should().Be(2);
        panel.Notice.Should().Contain("基线第 1 轮");
        await panel.ReviewCommand.ExecuteAsync(null);
        host.Timing.Should().NotBeNull(panel.Notice);
        host.Timing!.IsOffline.Should().BeTrue();
        host.Timing.BackLabel.Should().Be("返回 CI 诊断");
        host.Timing.Frames.Select(f => f.Data).Should().OnlyContain(s => raw ? s != "已隐藏" : s == "已隐藏");
        host.Timing.Frames.Select(f => f.Interval).Should().Contain("25");
        host.CloseTimingCommand.Execute(null);
        panel.Search.Should().Be("转速");
        panel.SelectedHit = panel.Selected!.Hits[0];
        panel.ReviewCommand.CanExecute(null).Should().BeFalse();
        panel.Notice.Should().Contain("无可核验");
        host.RunHistory.Should().BeEmpty();
    }

    [Theory]
    [InlineData("extra")]
    [InlineData("payload")]
    [InlineData("frame")]
    [InlineData("prior")]
    [InlineData("duration")]
    [InlineData("gate")]
    [InlineData("checksum")]
    public async Task Invalid_zip_never_displays_partial_or_unrelated_evidence(string problem)
    {
        using var host = Host(local: false);
        await WritePackageAsync();
        byte[] json;
        using (var input = File.OpenRead(_fixture.Archive)) json = HilEvidenceZip.Read(input, default).Json;
        var doc = JsonNode.Parse(json)!;
        var steps = doc["steps"]!.AsArray();
        var failure = steps.Single(s => s!["failure"] is not null)!;
        if (problem == "extra") steps.Add(failure.DeepClone());
        if (problem == "payload") failure["frames"]![0]!["hex"] = "11";
        if (problem == "frame") steps.First(s => s!["window"] is not null)!["frames"]![0]!["us"] = 999999;
        if (problem == "prior") failure["reference"] = failure["run"]!.DeepClone();
        if (problem == "duration") failure["elapsedMs"] = 400;
        if (problem == "gate") doc["diagnosis"]!["passed"] = true;
        using (var stream = File.Create(_fixture.Archive))
            HilEvidenceZip.Write(stream, HilEvidenceZip.CiFormat, 1, JsonSerializer.SerializeToUtf8Bytes(doc), [1]);
        if (problem == "checksum")
        {
            using var zip = System.IO.Compression.ZipFile.Open(_fixture.Archive, System.IO.Compression.ZipArchiveMode.Update);
            using var stream = zip.GetEntry("report.html")!.Open();
            stream.WriteByte(3);
        }
        await host.OpenCiCommand.ExecuteAsync(null);
        host.Ci.Should().BeNull();
        host.Review.Should().BeNull();
        host.Timing.Should().BeNull();
        host.EvidenceStatus.Should().Contain("无法导入");
    }

    internal void SelectFile(string path) => _fixture.Dialogs.ShowOpenDialog(Arg.Any<string>()).Returns(path);

    internal async Task<string> WriteLaterAsync(string input, bool recur = false, bool includeHistory = true)
    {
        var original = _fixture.Result.Target;
        var source = recur ? original : _fixture.Result.Baseline!;
        var baseline = _fixture.Result.Baseline!;
        var target = original with
        {
            Runs = original.Runs.Select((run, i) => source.Runs[i % source.Runs.Length] with
            {
                CompletedUtc = run.CompletedUtc.AddDays(recur ? 3 : 2), Id = Guid.NewGuid(), Version = recur ? "1.8" : "1.7"
            }).ToArray()
        };
        var policy = _fixture.Result.Policy;
        var diff = HilStabilityResult.Analyze(baseline, target, policy);
        var gate = new HilStabilityPolicy();
        var report = HilCiDiagnosis.Create(baseline, target, policy, gate, gate.Evaluate(diff, policy),
            HilCiScan.Batch(diff), includeHistory ? [original] : []);
        var path = Path.Combine(Folder, input + (input == "zip" ? ".zip" : ".json"));
        if (!includeHistory)
        {
            using var snapshot = File.Create(path + ".target.json");
            target.Write(snapshot);
        }
        using var file = File.Create(path);
        if (input == "snapshot") target.Write(file);
        else if (input == "zip")
        {
            var proof = await HilCiEvidenceBuilder.BuildAsync(report, new(baseline, "", null), new(target, "", null), false);
            proof.Write(file, "test"u8.ToArray());
        }
        else JsonSerializer.Serialize(file, report, HilCiDiagnosisFile.Options);
        _fixture.Dialogs.ShowOpenDialog(Arg.Any<string>()).Returns(path);
        return path;
    }

    public void Dispose() => _fixture.Dispose();
}
