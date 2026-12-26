using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Analysis;
using PeakCan.Host.Infrastructure.HIL.Reporting;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class HilFailureTrendsTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("peakcan-trends-");
    private readonly IHilRunnerService _runner = Substitute.For<IHilRunnerService>();
    private readonly DateTime _start = new(2026, 9, 1, 8, 0, 0, DateTimeKind.Utc);
    private int _minute;

    public void Dispose() => _folder.Delete(true);

    internal string BaselineDirectory => Path.Combine(_folder.FullName, "history.json.baselines");

    internal HilRunHistoryStore Store() => new(NullLogger<HilRunHistoryStore>.Instance,
        Path.Combine(_folder.FullName, "history.json"));

    internal HilViewModel Host(IFileDialogService? dialogs = null) => new(_runner, NullLogger<HilViewModel>.Instance,
        dialogs ?? Substitute.For<IFileDialogService>(), Substitute.For<IHilAnalysisService>(),
        Substitute.For<IHilReportService>(), runHistoryStore: Store());

    internal HilRunHistoryDto Add(bool pass, string? fingerprint = "same", string suite = "motor.suite.json",
        string mode = "Hardware", bool cancelled = false, string? error = null,
        Func<HilReviewCase, HilReviewCase>? edit = null, string? version = null)
    {
        var result = HilFailureReviewTests.RunResult(pass, actual: pass ? "100" : "80");
        var request = new HilRunRequest("a.dbc", suite, Mode: HilMode.Hardware,
            HardwareChannels: [new ChannelConfig("bus-b", "0x52", null, true)]);
        var detail = HilRunDetail.Capture(request, result, new(fingerprint, null));
        if (edit is not null) detail.Cases[0] = edit(detail.Cases[0]);
        var record = new HilRunHistoryDto(_start.AddMinutes(_minute++), suite, mode, pass && !cancelled && error is null,
            1, pass ? 1 : 0, pass ? 0 : 1, 0, 120, cancelled, error, null, null);
        return Store().AppendWithDetail(record with { SoftwareVersion = version }, detail);
    }

    [Theory]
    [InlineData("F", "待复测", 1)]
    [InlineData("PPF", "新增", 1)]
    [InlineData("PFF", "持续失败", 2)]
    [InlineData("FPF", "间歇性", 1)]
    [InlineData("FFP", "已恢复", 0)]
    [InlineData("FPFF", "持续失败", 2)]
    public async Task Counts_only_leaf_executions_and_classifies_the_latest_state(string outcomes, string status, int streak)
    {
        var records = outcomes.Select(c => Add(c == 'P')).ToArray();
        using var host = Host();
        await host.ShowTrendsCommand.ExecuteAsync(null);
        var trends = host.Trends!;
        var row = trends.Rows.Should().ContainSingle().Subject;
        row.Status.Should().Be(status);
        row.ConsecutiveFailures.Should().Be(streak);
        row.FailureCount.Should().Be(outcomes.Count(c => c == 'F'));
        row.SampleCount.Should().Be(outcomes.Length);
        row.FirstFailure.Record.Should().Be(records[outcomes.IndexOf('F')]);
        row.LastFailure.Record.Should().Be(records[outcomes.LastIndexOf('F')]);
        row.LastPass?.Record.Should().Be(outcomes.Contains('P') ? records[outcomes.LastIndexOf('P')] : null);
        row.Title.Should().Contain("电机转速").And.Contain("迭代 1");
        host.Review.Should().BeNull();
        _runner.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Review_opens_the_exact_failure_and_return_preserves_the_scope_filter_and_sample()
    {
        Add(true);
        var first = Add(false, edit: c => c with
        {
            Steps = [.. c.Steps, c.Steps[^1] with { Iteration = 2, Actual = "11" }]
        });
        Add(true);
        Add(false, edit: c => c with
        {
            Steps = [.. c.Steps, c.Steps[^1] with { Iteration = 2, Actual = "12" }]
        });
        using var host = Host();
        await host.ShowTrendsCommand.ExecuteAsync(null);
        var trends = host.Trends!;
        trends.Rows.Should().HaveCount(2);
        trends.Search = "迭代 2";
        var row = trends.Rows.Should().ContainSingle().Subject;
        row.FailureCount.Should().Be(2);
        row.SampleCount.Should().Be(2);
        trends.SelectedPoint = row.FirstFailure;
        host.ReviewTrendCommand.Execute(row.FirstFailure);
        host.Review!.Selected!.Actual.Should().Be("11");
        host.Review.Source.Should().Contain($"{first.CompletedLocal:HH:mm:ss}");
        host.Review.Selected.Title.Should().Contain("迭代 2");
        host.CloseReviewCommand.Execute(null);
        host.Trends.Should().BeSameAs(trends);
        trends.SelectedPoint.Should().BeSameAs(row.FirstFailure);
        trends.Search.Should().Be("迭代 2");
        host.CloseTrendsCommand.Execute(null);
        host.Trends.Should().BeNull();
        _runner.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Different_suite_locations_modes_or_inputs_are_separate_even_when_names_match()
    {
        Add(false, suite: @"D:\a\motor.suite.json");
        Add(true, suite: @"d:\A\MOTOR.suite.json");
        Add(false, suite: @"D:\b\motor.suite.json");
        Add(false, "other", @"D:\a\motor.suite.json");
        Add(false, suite: @"D:\a\motor.suite.json", mode: "VirtualEcu");
        using var host = Host();
        await host.ShowTrendsCommand.ExecuteAsync(null);
        var panel = host.Trends!;
        panel.Scopes.Should().HaveCount(4);
        panel.SelectedScope!.Title.Should().Contain("VirtualEcu");
        panel.Rows.Single().Status.Should().Be("待复测");
        panel.Search = "no-match";
        panel.Rows.Should().BeEmpty();
        panel.SelectedPoint.Should().BeNull();
        panel.SelectedScope = panel.Scopes.Single(s => s.Group.Runs.Length == 2);
        panel.Rows.Single().Status.Should().Be("已恢复");
        panel.Search.Should().BeEmpty();
        panel.SelectedPoint!.IsFailure.Should().BeFalse();
        host.ReviewTrendCommand.CanExecute(panel.SelectedPoint).Should().BeFalse();
        host.OpenEvidenceCommand.CanExecute(null).Should().BeFalse();
        host.CloseTrendsCommand.Execute(null);
        host.OpenEvidenceCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task Missing_ambiguous_and_skipped_results_are_gaps_not_recoveries()
    {
        Add(false);
        Add(true, edit: c => c with { Id = "different" });
        Add(true, edit: c => c with { Steps = [.. c.Steps, c.Steps[^1]] });
        Add(true, edit: c => c with { Steps = [c.Steps[^1] with { Status = StepStatus.Skipped }] });
        Add(true, edit: c => c with { Steps = [c.Steps[^1] with { Expected = "120" }] });
        Add(true, edit: c => c with { Steps = [c.Steps[^1] with { Port = "USB1" }] });
        Add(true, edit: c => c with { Steps = [c.Steps[^1] with { Iteration = 3 }] });
        Add(true, edit: c => c with { Id = "" });
        Add(false);
        using var host = Host();
        await host.ShowTrendsCommand.ExecuteAsync(null);
        var panel = host.Trends!;
        var row = panel.Rows.Should().ContainSingle().Subject;
        row.Status.Should().Be("持续失败");
        row.SampleCount.Should().Be(2);
        row.LastPass.Should().BeNull();
        panel.Timeline.Should().HaveCount(9);
        panel.Timeline.Count(p => p.IsMissing).Should().Be(7);
        panel.Coverage.Should().Contain("无法唯一定位 3 项");
        host.ReviewTrendCommand.CanExecute(panel.Timeline[1]).Should().BeFalse();
        host.ReviewTrendCommand.Execute(panel.Timeline[1]);
        host.Review.Should().BeNull();
    }

    [Fact]
    public async Task Interrupted_corrupt_and_legacy_histories_do_not_bias_the_denominator()
    {
        Add(false);
        Add(true, cancelled: true);
        Add(true, error: "setup error");
        Add(true, fingerprint: null);
        var broken = Add(true);
        var detailPath = Path.Combine(_folder.FullName, "history.json.details", $"{broken.DetailId:N}.json");
        await File.WriteAllTextAsync(detailPath, "bad");
        Store().Append(broken with { DetailId = null });
        using var host = Host();
        await host.ShowTrendsCommand.ExecuteAsync(null);
        var panel = host.Trends!;
        panel.Rows.Single().Status.Should().Be("待复测");
        panel.Timeline.Should().ContainSingle();
        panel.Coverage.Should().Contain("未完成 2").And.Contain("明细或指纹不可用 3");
        host.RunHistory.Should().HaveCount(6);
    }

    [Fact]
    public async Task Case_only_failure_can_be_replayed_without_selecting_an_unrelated_step()
    {
        Add(false, edit: c => c with { Steps = [], Reason = "未进入执行阶段" });
        Add(true);
        using var host = Host();
        await host.ShowTrendsCommand.ExecuteAsync(null);
        var panel = host.Trends!;
        var row = panel.Rows.Single();
        row.Status.Should().Be("已恢复");
        row.Location.Should().Contain("用例级失败");
        panel.SelectPointCommand.Execute(row.FirstFailure);
        host.ReviewTrendCommand.Execute(panel.SelectedPoint);
        host.Review!.Selected!.Step.Should().BeNull();
        host.Review.Selected.Reason.Should().Be("未进入执行阶段");
        host.Review.PreviousActual.Should().Be("—");
    }

    [Fact]
    public async Task Missing_detail_after_scanning_keeps_the_trend_selection_and_reports_the_problem()
    {
        var removed = Add(false);
        using var host = Host();
        await host.ShowTrendsCommand.ExecuteAsync(null);
        var panel = host.Trends!;
        var selected = panel.SelectedPoint;
        File.Delete(Path.Combine(_folder.FullName, "history.json.details", $"{removed.DetailId:N}.json"));
        host.ReviewTrendCommand.Execute(selected);
        host.Review.Should().BeNull();
        panel.Notice.Should().Contain("缺失");
        panel.SelectedPoint.Should().BeSameAs(selected);
        host.LoadHistory();
        host.Trends.Should().BeNull();
        await host.ShowTrendsCommand.ExecuteAsync(null);
        host.Trends!.EmptyReason.Should().Contain("没有可比较");
    }

    [Fact]
    public async Task A_pass_in_a_later_run_does_not_become_the_baseline_of_an_earlier_failure()
    {
        Add(true, edit: c => c with { Steps = [c.Steps[^1] with { Actual = "98" }] });
        Add(true, fingerprint: "different");
        Add(true, edit: c => c with { Steps = [c.Steps[^1] with { Expected = "120" }] });
        Add(false);
        Add(true);
        using var host = Host();
        await host.ShowTrendsCommand.ExecuteAsync(null);
        var panel = host.Trends!;
        panel.SelectedPoint!.Detail.Should().Contain("100");
        panel.SelectPointCommand.Execute(panel.SelectedRow!.FirstFailure);
        host.ReviewTrendCommand.Execute(panel.SelectedPoint);
        host.Review!.PreviousActual.Should().Be("98");
        host.Review.Selected!.Frames.Should().ContainSingle();
        host.SaveEvidenceCommand.CanExecute("zip").Should().BeTrue();
    }

    [Fact]
    public async Task Duplicate_case_ids_are_not_observations_or_baseline_candidates()
    {
        Add(false);
        var store = Store();
        var record = Add(true);
        var detail = store.ReadDetail(record)!;
        Store().AppendWithDetail(record with { TotalCases = 2, PassedCases = 2, DetailId = null },
            detail with { Id = Guid.NewGuid(), Cases = [detail.Cases[0], detail.Cases[0]] });
        Add(false);
        using var host = Host();
        await host.ShowTrendsCommand.ExecuteAsync(null);
        var panel = host.Trends!;
        panel.Timeline[2].IsMissing.Should().BeTrue();
        panel.Rows.Single().SampleCount.Should().Be(3);
        host.ReviewTrendCommand.Execute(panel.SelectedPoint);
        host.Review!.PreviousActual.Should().Be("100");
    }

    [Fact]
    public async Task Trend_selection_can_reopen_the_original_wave_compare_after_a_restart()
    {
        using var fixture = new HilWaveComparisonTests();
        using var host = fixture.OpenReview(timings: HilWaveComparisonTests.Timings);
        host.CloseReviewCommand.Execute(null);
        await host.ShowTrendsCommand.ExecuteAsync(null);
        host.ReviewTrendCommand.Execute(host.Trends!.SelectedPoint);
        var review = host.Review!;
        review.SelectedFrame = review.Selected!.Frames.Single();
        await review.CompareWavesCommand.ExecuteAsync(null);
        review.WaveComparison!.Chart!.Result.Differences.Should().HaveCount(2);
        host.CloseReviewCommand.Execute(null);
        host.Trends.SelectedRow!.Status.Should().Be("新增");
    }

    [Fact]
    public async Task Trend_scans_respect_retention_and_stop_when_closed()
    {
        Add(false);
        for (var i = 0; i < HilRunHistoryStore.MaxRecords; i++) Add(true);
        using var host = Host();
        var scan = host.ShowTrendsCommand.ExecuteAsync(null);
        host.CloseTrendsCommand.Execute(null);
        await scan;
        host.Trends.Should().BeNull();
        await host.ShowTrendsCommand.ExecuteAsync(null);
        host.Trends!.Rows.Should().BeEmpty();
        host.Trends.EmptyReason.Should().Contain("没有可定位的失败项");
        host.Trends.SelectedScope!.Group.Runs.Should().HaveCount(HilRunHistoryStore.MaxRecords);
    }
}
