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

    public void Dispose() => _fixture.Dispose();
}
