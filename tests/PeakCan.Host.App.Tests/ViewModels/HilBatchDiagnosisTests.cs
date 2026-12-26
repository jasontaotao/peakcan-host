using System.IO;
using System.IO.Compression;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Analysis;
using PeakCan.Host.Core.HIL.Regression;
using PeakCan.Host.Infrastructure.HIL.Reporting;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class HilBatchDiagnosisTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("hil-investigate-");
    internal IFileDialogService Dialogs { get; } = Substitute.For<IFileDialogService>();
    internal string Report => Path.Combine(_dir.FullName, "analysis.html");
    internal string Archive => Path.Combine(_dir.FullName, "analysis.zip");
    internal HilStabilityResult Result { get; private set; } = null!;

    internal HilViewModel Host(bool local = true, bool changed = false, bool withBaseline = true,
        string timeout = "timeout waiting for 0x100", bool damage = false, bool repeat = false, string label = "转速响应", int timedStepIndex = 2)
    {
        var dialogs = Dialogs;
        dialogs.ShowSaveDialog(Arg.Any<string>(), ".html", Arg.Any<string?>()).Returns(Report);
        dialogs.ShowSaveDialog(Arg.Any<string>(), ".zip", Arg.Any<string?>()).Returns(Archive);
        var store = new HilRunHistoryStore(NullLogger<HilRunHistoryStore>.Instance, Path.Combine(_dir.FullName, "history.json"));
        var suite = Path.Combine(_dir.FullName, "bench.suite.json");
        var start = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        int[] durations = [50, 60, 85, 53];
        for (var i = 0; i <= 3; i++)
        {
            var dir = _dir.CreateSubdirectory($"run-{i}");
            var channel = i == 0 ? "07" : "02";
            var gap = i switch { 2 => 25000, 3 => 45000, _ => 10000 };
            var extra = repeat && i >= 2 ? $"0.020000 {channel} 100x 1 44 fd\n" : "";
            var data = $"0.000000 {channel} 400 1 00\n0.010000 {channel} 100x 1 11 fd\n" +
                $"0.015000 {channel} 100 1 33\n0.020000 {channel} 100x 1 22 fd\n{extra}" +
                $"0.{20000 + gap:D6} {channel} 100x 1 55 fd\n0.080000 {channel} 200 1 10";
            var log = HilTraceNavigationTests.WriteLog(dir.FullName, data) with
            {
                OriginUs = 100000, Channels = new Dictionary<ushort, ushort> { [0x52] = (ushort)(i == 0 ? 7 : 2) },
                Steps = new Dictionary<int, HilStepTiming> { [timedStepIndex] = new(0x52, 100000, 180000) }
            };
            if (damage && i >= 2) File.AppendAllText(Path.Combine(dir.FullName, log.FileName), "\n");
            var passed = i < 2;
            var steps = new HilReviewStep[]
            {
                new(1, "1", null, TestCaseStepKind.WaitForFrame, "等待泵响应", passed ? StepStatus.Passed : StepStatus.Failed,
                    "can-b", "0x52", i == 2 ? 100 : 20, "0x100", null, passed ? null : i == 2 ? timeout : "send failed", [], false),
                new(2, "2.1", 2, TestCaseStepKind.AssertResponseTime, label, StepStatus.Passed, "can-b",
                    "0x52", durations[i], "100", "42", null, [], false),
                new(3, "3", null, TestCaseStepKind.AssertCycleTime, "心跳周期", StepStatus.Passed, "can-b",
                    "0x52", 80, "ok", "pass", null, [], false)
            };
            var detail = new HilRunDetail(Guid.NewGuid(), new(new string(i == 0 && changed ? 'B' : 'A', 64), null),
                [new("pump", "冷却泵", passed, null, steps, log)]);
            store.AppendWithDetail(new(start.AddMinutes(i), suite, "Hardware", passed, 1, passed ? 1 : 0, passed ? 0 : 1,
                0, 300, false, null, null, dir.FullName), detail);
        }
        var runs = store.Get().OrderBy(r => r.CompletedAtUtc).Select((r, i) => store.CaptureSnapshot(r, i == 0 ? "1.5" : "1.6")).ToArray();
        var scope = HilRegressionFile.ScopeFor(suite, "Hardware");
        Result = HilStabilityResult.Analyze(withBaseline ? new(scope, [runs[0]]) : null, new(scope, runs[1..]), HilRegressionPolicy.Default);
        var host = new HilViewModel(Substitute.For<IHilRunnerService>(), NullLogger<HilViewModel>.Instance,
            dialogs, Substitute.For<IHilAnalysisService>(), Substitute.For<IHilReportService>(), runHistoryStore: local ? store : null);
        host.Stability.Display(Result);
        host.IsStabilitySelected = true;
        return host;
    }

    [Fact]
    public async Task Ranks_only_confirmed_timeouts_sustained_steps_and_message_gaps_then_opens_the_exact_sample()
    {
        using var host = Host();
        var panel = host.Stability;
        await panel.DiagnoseCommand.ExecuteAsync(null);
        var report = panel.Diagnosis!;
        report.Should().NotBeNull(panel.Feedback);
        report.Items.Select(i => i.Category).Should().Equal("偶发超时", "持续退化", "间隔增长");
        report.Items.Select(i => i.Frequency).Should().Equal("1/3", "2/3", "2/3");
        report.Items.Select(i => i.WorstRound).Should().Equal(2, 2, 3);
        report.Items[1].Impact.Should().Contain("+35");
        report.Items[2].Impact.Should().Contain("+35");
        report.Items[2].Detail.Should().Contain("0x00000100 EXT FD");
        report.Items[2].Data.Hits.Select(h => h.Reference).Should().Equal(1, 1);
        report.Items[0].Data.Hits.Single().Round.Should().Be(2);
        report.InspectCommand.Execute(report.Items[0]);
        panel.Rounds!.Selected!.Number.Should().Be(2);
        await panel.Rounds.ReviewCommand.ExecuteAsync(null);
        host.Review!.Selected!.Reason.Should().Contain("timeout");
        host.CloseReviewCommand.Execute(null);
        panel.CloseRoundsCommand.Execute(null);
        report.SelectedFilter = report.Filters[3];
        report.Items.Should().ContainSingle();
        report.InspectCommand.Execute(report.Items[0]);
        var rounds = panel.Rounds!;
        rounds.Selected!.Number.Should().Be(3);
        rounds.Reference!.Number.Should().Be(1);
        rounds.NextIssueCommand.Execute(null);
        rounds.Selected!.Number.Should().Be(2);
        await rounds.ReviewCommand.ExecuteAsync(null);
        rounds.Timing!.SelectedMessage!.Title.Should().Contain("0x00000100 EXT FD");
        rounds.Timing.SelectedFrame!.Interval.Should().Be("25");
        panel.CloseRoundsCommand.Execute(null);
        panel.Diagnosis.Should().BeSameAs(report);
        report.Items.Should().ContainSingle();
    }

    [Fact]
    public async Task Snapshots_without_history_only_yield_sustained_durations_and_explain_the_gaps()
    {
        using var host = Host(local: false);
        await host.Stability.DiagnoseCommand.ExecuteAsync(null);
        var report = host.Stability.Diagnosis!;
        report.Items.Should().ContainSingle().Which.Category.Should().Be("持续退化");
        report.Coverage.Should().Contain("0/3");
        report.Notice.Should().Contain("明细");
        host.Stability.Reset();
        host.Stability.Diagnosis.Should().BeNull();
        host.Stability.DiagnoseCommand.CanExecute(null).Should().BeFalse();
    }

    [Theory]
    [InlineData(true, false, false, false, "间隔增长")]
    [InlineData(false, true, false, false, "间隔增长")]
    [InlineData(false, false, true, false, "持续退化")]
    [InlineData(false, false, false, true, "持续退化")]
    public async Task Skips_invalid_cross_batch_and_frame_evidence_without_inventing_a_timeout(bool changed,
        bool noBaseline, bool damaged, bool duplicates, string only)
    {
        using var host = Host(changed: changed, withBaseline: !noBaseline, damage: damaged, repeat: duplicates,
            timeout: "send failed before timeout");
        await host.Stability.DiagnoseCommand.ExecuteAsync(null);
        var report = host.Stability.Diagnosis!;
        report.Items.Should().ContainSingle().Which.Category.Should().Be(only);
        if (changed) report.Notice.Should().Contain("指纹");
        if (noBaseline) report.Notice.Should().Contain("基线");
        if (damaged) report.Notice.Should().Contain("ASC");
    }

    [Fact]
    public async Task Rejects_unknown_reasons_and_can_export_coverage_even_when_the_filter_is_empty()
    {
        using var host = Host(local: false, withBaseline: false);
        var panel = host.Stability;
        await panel.DiagnoseCommand.ExecuteAsync(null);
        var report = panel.Diagnosis!;
        report.Items.Should().BeEmpty();
        report.Selected.Should().BeNull();
        report.ExportCommand.CanExecute("zip").Should().BeFalse();
        report.ExportCommand.CanExecute("html").Should().BeTrue();
        await report.ExportCommand.ExecuteAsync("html");
        (await File.ReadAllTextAsync(Report)).Should().Contain("没有可确认的异常").And.Contain("未选基线");
        panel.CloseDiagnosisCommand.Execute(null);
        panel.Rows.Should().HaveCount(3);
    }

    [Fact]
    public async Task Cancelled_scans_do_not_publish_partial_results_or_modify_the_original_batch()
    {
        using var host = Host();
        var original = Result.Rows.ToArray();
        var scan = new HilBatchDiagnosis(Result, null, [], PeakCan.Host.Core.Replay.ReplayOptions.Default);
        using var cts = new CancellationTokenSource();
        var progress = Substitute.For<IProgress<string>>();
        progress.When(p => p.Report(Arg.Any<string>())).Do(_ => cts.Cancel());
        Func<Task> run = () => scan.RunAsync(progress, cts.Token);
        await run.Should().ThrowAsync<OperationCanceledException>();
        Result.Rows.Should().Equal(original);
        host.Stability.Diagnosis.Should().BeNull();
    }

    [Fact]
    public async Task Gaps_without_an_earlier_target_round_link_to_the_correct_baseline()
    {
        using var host = Host();
        var subset = Result.Target with { Runs = Result.Target.Runs[1..] };
        var panel = host.Stability;
        panel.Display(HilStabilityResult.Analyze(Result.Baseline, subset, Result.Policy));
        await panel.DiagnoseCommand.ExecuteAsync(null);
        var report = panel.Diagnosis!;
        var gap = report.Items.Single(i => i.Category == "间隔增长");
        gap.Frequency.Should().Be("2/2");
        gap.Data.Hits.Should().OnlyContain(h => h.IsBaseline && h.Reference == 1);
        report.InspectCommand.Execute(gap);
        panel.Rounds!.Reference!.Label.Should().Be("基线第 1 轮");
        await panel.Rounds.ReviewCommand.ExecuteAsync(null);
        panel.Rounds.Timing!.SelectedFrame!.Interval.Should().Be("45");
        report.Items.Should().NotContain(i => i.Category == "偶发超时");
    }

    [Fact]
    public async Task Reports_follow_filter_escape_text_and_use_stable_numeric_archive_entries()
    {
        using var host = Host(label: "转速 <test>");
        await host.Stability.DiagnoseCommand.ExecuteAsync(null);
        var report = host.Stability.Diagnosis!;
        await report.ExportCommand.ExecuteAsync("html");
        File.Exists(Report).Should().BeTrue(report.Feedback);
        var html = await File.ReadAllTextAsync(Report);
        html.Should().Contain("转速 &lt;test&gt;").And.Contain("间隔增长").And.Contain("偶发超时")
            .And.NotContain("<test>").And.NotContain(_dir.FullName).And.NotContain("send failed");
        await report.ExportCommand.ExecuteAsync("zip");
        using (var zip = ZipFile.OpenRead(Archive))
            zip.Entries.Select(e => e.FullName).Should().Equal("index.html", "001.html", "002.html", "003.html");
        report.SelectedFilter = report.Filters[3];
        await report.ExportCommand.ExecuteAsync("zip");
        using var filtered = ZipFile.OpenRead(Archive);
        filtered.Entries.Should().HaveCount(2);
        using var reader = new StreamReader(filtered.GetEntry("001.html")!.Open());
        var item = await reader.ReadToEndAsync();
        item.Should().Contain("0x00000100 EXT FD").And.NotContain("转速").And.Contain("第 3 轮");
    }

    public void Dispose() => _dir.Delete(true);
}
