using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Regression;
using PeakCan.Host.Core.HIL.Analysis;
using PeakCan.Host.Infrastructure.HIL.Reporting;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class HilStabilityViewModelTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("hil-stability-");
    internal IHilRunnerService Runner { get; } = Substitute.For<IHilRunnerService>();
    internal IFileDialogService Dialogs { get; } = Substitute.For<IFileDialogService>();
    internal string Baseline => Path.Combine(_dir.FullName, "baseline.json");
    internal string Target => Path.Combine(_dir.FullName, "target.json");

    internal HilViewModel Host()
    {
        var suite = Path.Combine(_dir.FullName, "suite.json");
        var dbc = Path.Combine(_dir.FullName, "test.dbc");
        var trace = Path.Combine(_dir.FullName, "test.asc");
        File.WriteAllText(suite, HilViewModelHistoryTests.SuiteJson(["转速检查"]));
        File.WriteAllText(dbc, "VERSION \"1\"");
        File.WriteAllText(trace, "input");
        var store = new HilRunHistoryStore(NullLogger<HilRunHistoryStore>.Instance, Path.Combine(_dir.FullName, "history.json"));
        return new(Runner, NullLogger<HilViewModel>.Instance, Dialogs,
            Substitute.For<IHilAnalysisService>(), Substitute.For<IHilReportService>(), runHistoryStore: store)
        {
            SuitePath = suite, DbcPath = dbc, TracePath = trace, SoftwareVersion = "ECU 1.5.0"
        };
    }

    internal void Queue(params int[] timings)
    {
        var values = new Queue<int>(timings);
        Runner.RunAsync(Arg.Any<HilRunRequest>(), Arg.Any<IProgress<TestProgress>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var value = values.Dequeue();
                return Task.FromResult(HilFailureReviewTests.RunResult(value >= 0, Math.Abs(value)));
            });
    }

    [Fact]
    public async Task Batch_runs_sequentially_and_persists_independent_snapshots_for_offline_comparison()
    {
        Queue(50, 50, 51, 80, -500, 81);
        Dialogs.ShowSaveDialog(Arg.Any<string>(), ".json", Arg.Any<string?>()).Returns(Baseline, Target, Baseline);
        using var host = Host();
        host.RoundCount.Should().Be(1);
        host.RoundCount = 3;
        await host.RunCommand.ExecuteAsync(null);
        host.IsStabilitySelected.Should().BeTrue(host.StatusMessage);
        host.Stability.Summary.Should().Contain("3/3");
        await host.Stability.SaveCommand.ExecuteAsync(null);
        var original = File.ReadAllBytes(Baseline);
        host.SoftwareVersion = "ECU 1.6.0";
        await host.RunCommand.ExecuteAsync(null);
        host.RunHistory.Should().HaveCount(6);
        host.ProgressPercent.Should().Be(100);
        host.Stability.Summary.Should().Contain("2/3");
        host.Stability.Rows.Should().ContainSingle(r => r.Status == "偶发失败" && r.P95 == 81 && r.Mean == 80.5);
        await host.Stability.SaveCommand.ExecuteAsync(null);
        await host.Stability.SaveCommand.ExecuteAsync(null);
        File.ReadAllBytes(Baseline).Should().Equal(original);

        Dialogs.ShowOpenDialog(Arg.Any<string>()).Returns(Target, Baseline);
        using var reopened = Host();
        var panel = reopened.Stability;
        await panel.OpenBatchCommand.ExecuteAsync(null);
        await panel.CompareCommand.ExecuteAsync(null);
        panel.HasBaseline.Should().BeTrue(panel.Notice);
        panel.Rows.Should().ContainSingle(r => r.Status == "持续退化" && r.Reference == 50);
        panel.Rows.Should().ContainSingle(r => r.Status == "偶发失败");
        await panel.ClearCommand.ExecuteAsync(null);
        panel.HasBaseline.Should().BeFalse();
        panel.Rows.Should().NotContain(r => r.Reference != null);
        await Runner.Received(6).RunAsync(Arg.Any<HilRunRequest>(), Arg.Any<IProgress<TestProgress>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Selected_failure_uses_only_its_exact_iteration_and_the_chosen_earlier_pass_after_reopen()
    {
        Queue(22, 35, -470, 18, -520);
        Dialogs.ShowSaveDialog(Arg.Any<string>(), ".json", Arg.Any<string?>()).Returns(Target);
        using (var host = Host())
        {
            host.RoundCount = 5;
            await host.RunCommand.ExecuteAsync(null);
            await host.Stability.SaveCommand.ExecuteAsync(null);
        }
        Dialogs.ShowOpenDialog(Arg.Any<string>()).Returns(Target);
        using var reopened = Host();
        var panel = reopened.Stability;
        await panel.OpenBatchCommand.ExecuteAsync(null);
        panel.InspectCommand.Execute(panel.Rows.Single(r => r.Status == "偶发失败"));
        var rounds = panel.Rounds!;
        rounds.Selected!.Number.Should().Be(3);
        rounds.References.Select(p => p.Number).Should().Equal(2, 1);
        rounds.Reference = rounds.References[1];
        rounds.Comparison.Should().Contain("+448 ms");
        await rounds.ReviewCommand.ExecuteAsync(null);
        var review = reopened.Review!;
        review.Selected!.Step!.Iteration.Should().Be(1);
        review.Selected.Duration.Should().Be("470 ms");
        review.Selected.Frames.Should().ContainSingle().Which.Hex.Should().Be("20 0A");
        review.PreviousDuration.Should().Be("22 ms");
        review.Baseline.Should().Contain("本批第 1 轮");
        reopened.ReviewBackLabel.Should().Be("返回轮次");
        reopened.CloseReviewCommand.Execute(null);
        panel.Rounds.Should().BeSameAs(rounds);
        rounds.Reference.Number.Should().Be(1);
        rounds.NextIssueCommand.Execute(null);
        rounds.Selected.Number.Should().Be(5);
        rounds.Reference.Number.Should().Be(4);
        rounds.PreviousIssueCommand.Execute(null);
        rounds.Selected.Number.Should().Be(3);
        rounds.Selected = rounds.Points[0];
        rounds.ReviewCommand.CanExecute(null).Should().BeFalse();
        panel.CloseRoundsCommand.Execute(null);
        panel.Rounds.Should().BeNull();
        await Runner.Received(5).RunAsync(Arg.Any<HilRunRequest>(), Arg.Any<IProgress<TestProgress>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Offline_rounds_keep_scalar_measurements_but_cannot_link_an_unrelated_history_record()
    {
        Queue(15, -60);
        using var host = Host();
        host.RoundCount = 2;
        await host.RunCommand.ExecuteAsync(null);
        var store = new HilRunHistoryStore(NullLogger<HilRunHistoryStore>.Instance, Path.Combine(_dir.FullName, "history.json"));
        var runs = store.Get().Select(h => store.CaptureSnapshot(h, "v1") with { Id = Guid.NewGuid() }).ToArray();
        var scope = HilRegressionFile.ScopeFor(host.SuitePath, host.RunHistory[0].Mode);
        host.Stability.Display(HilStabilityResult.Analyze(null, new(scope, runs), HilRegressionPolicy.Default));
        host.Stability.InspectCommand.Execute(host.Stability.Rows.Single(r => r.Status == "偶发失败"));
        var rounds = host.Stability.Rounds!;
        rounds.Selected!.Actual.Should().Be("80");
        rounds.Selected.Expected.Should().Be("100");
        rounds.Comparison.Should().Contain("+45 ms");
        rounds.Hint.Should().Contain("本机");
        rounds.ReviewCommand.CanExecute(null).Should().BeFalse();
        await rounds.ReviewCommand.ExecuteAsync(null);
        host.Review.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Changed_or_expired_local_detail_never_opens_an_unrelated_failure(bool changed)
    {
        Queue(-42, 10);
        using var host = Host();
        host.RoundCount = 2;
        await host.RunCommand.ExecuteAsync(null);
        host.Stability.InspectCommand.Execute(host.Stability.Rows.Single(r => r.Status == "偶发失败"));
        var rounds = host.Stability.Rounds!;
        rounds.References.Should().BeEmpty("后续通过不能当作更早的对照");
        var path = Path.Combine(_dir.FullName, "history.json.details", $"{host.RunHistory[1].DetailId:N}.json");
        if (changed)
            File.WriteAllText(path, File.ReadAllText(path).Replace("\"Actual\":\"80\"", "\"Actual\":\"changed\""));
        else File.Delete(path);
        await rounds.ReviewCommand.ExecuteAsync(null);
        host.Review.Should().BeNull();
        rounds.Hint.Should().Contain("明细");
        rounds.Selected!.Number.Should().Be(1);
    }

    [Fact]
    public async Task Two_failed_iterations_open_the_requested_leaf_instead_of_the_first_failure()
    {
        var failed = HilFailureReviewTests.RunResult(false, 470, "81");
        var test = failed.CaseResults.Single();
        var other = test.StepResults[1] with { Status = StepStatus.Failed, ActualValue = "64", Message = "第一次未达标" };
        failed = failed with
        {
            CaseResults = [test with
            {
                PassedSteps = 0, FailedSteps = 3,
                StepResults = [test.StepResults[0], other, test.StepResults[2]]
            }]
        };
        Runner.RunAsync(Arg.Any<HilRunRequest>(), Arg.Any<IProgress<TestProgress>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(HilFailureReviewTests.RunResult(true, 31, "99")), Task.FromResult(failed));
        using var host = Host();
        host.RoundCount = 2;
        await host.RunCommand.ExecuteAsync(null);
        var panel = host.Stability;
        panel.InspectCommand.Execute(panel.Rows.Single(r => r.Data.Step?.Iteration == 1));
        await panel.Rounds!.ReviewCommand.ExecuteAsync(null);
        host.Review!.Failures.Should().HaveCount(2);
        host.Review.Selected.Should().BeSameAs(host.Review.Failures[1]);
        host.Review.Selected!.Actual.Should().Be("81");
        host.Review.Selected.Frames.Should().ContainSingle();
        host.Review.PreviousActual.Should().Be("99");
    }

    [Fact]
    public async Task Missing_reference_retains_the_target_frames_without_substituting_another_good_run()
    {
        Queue(21, 35, -470);
        using var host = Host();
        host.RoundCount = 3;
        await host.RunCommand.ExecuteAsync(null);
        host.Stability.InspectCommand.Execute(host.Stability.Rows.Single(r => r.Status == "偶发失败"));
        var rounds = host.Stability.Rounds!;
        rounds.Reference!.Number.Should().Be(2);
        File.Delete(Path.Combine(_dir.FullName, "history.json.details", $"{host.RunHistory[1].DetailId:N}.json"));
        await rounds.ReviewCommand.ExecuteAsync(null);
        host.Review!.Selected!.Frames.Should().ContainSingle();
        host.Review.PreviousDuration.Should().Be("—");
        host.Review.Comparison.Should().Contain("对照轮").And.Contain("明细缺失");
        host.Review.CompareWavesCommand.CanExecute(null).Should().BeFalse();
        host.CloseReviewCommand.Execute(null);
        rounds.Reference = rounds.References.Single(r => r.Number == 1);
        await rounds.ReviewCommand.ExecuteAsync(null);
        host.Review!.PreviousDuration.Should().Be("21 ms");
    }

    [Fact]
    public async Task Reference_requires_a_full_pass_with_matching_inputs_and_expectation()
    {
        Queue(12, 30, -35, -40);
        using var host = Host();
        host.RoundCount = 4;
        await host.RunCommand.ExecuteAsync(null);
        var store = new HilRunHistoryStore(NullLogger<HilRunHistoryStore>.Instance, Path.Combine(_dir.FullName, "history.json"));
        var runs = store.Get().Select(h => store.CaptureSnapshot(h, "v1")).ToArray();
        var scope = HilRegressionFile.ScopeFor(host.SuitePath, host.RunHistory[0].Mode);
        var old = runs[0] with { Fingerprint = new string('0', 64) };
        var steps = runs[1].Cases[0].Steps;
        steps[0] = steps[0] with { Expected = "120" };
        host.Stability.Display(HilStabilityResult.Analyze(new(scope, [old]), new(scope, runs[1..]), HilRegressionPolicy.Default));
        host.Stability.InspectCommand.Execute(host.Stability.Rows.Single(r => r.Location.Contains("迭代 0", StringComparison.Ordinal)));
        var rounds = host.Stability.Rounds!;
        rounds.Selected = rounds.Points[2];
        rounds.References.Should().BeEmpty("基线输入不同，本批第一轮期望不同，第二轮另一个步骤失败");
        rounds.Summary.Should().Contain("输入指纹不同");
    }

    [Fact]
    public async Task Stop_cancels_entire_batch_keeps_previous_history_and_releases_the_operation_gate()
    {
        using var host = Host();
        host.RoundCount = 5;
        var calls = 0;
        Runner.RunAsync(Arg.Any<HilRunRequest>(), Arg.Any<IProgress<TestProgress>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                calls++;
                if (calls == 2) host.StopCommand.Execute(null);
                return Task.FromResult(HilFailureReviewTests.RunResult(true));
            });
        await host.RunCommand.ExecuteAsync(null);
        calls.Should().Be(2);
        host.StatusMessage.Should().Contain("取消");
        host.IsRunning.Should().BeFalse();
        host.RunHistory.Should().HaveCount(2);
        host.RunHistory[0].Cancelled.Should().BeTrue();
        host.Stability.SaveCommand.CanExecute(null).Should().BeFalse();
        host.RoundCount = 1;
        await host.RunCommand.ExecuteAsync(null);
        calls.Should().Be(3);
    }

    [Fact]
    public async Task Input_change_stops_before_repeating_and_does_not_publish_a_partial_batch()
    {
        using var host = Host();
        host.RoundCount = 3;
        Runner.RunAsync(Arg.Any<HilRunRequest>(), Arg.Any<IProgress<TestProgress>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                File.AppendAllText(call.Arg<HilRunRequest>().TracePath!, "changed");
                return Task.FromResult(HilFailureReviewTests.RunResult(true));
            });
        await host.RunCommand.ExecuteAsync(null);
        host.RunHistory.Should().ContainSingle();
        host.Stability.Rows.Should().BeEmpty();
        host.StatusMessage.Should().Contain("输入发生变化");
    }

    [Fact]
    public async Task Failed_case_rerun_is_always_one_round()
    {
        Queue(30, 30, -50, 10);
        using var host = Host();
        host.RoundCount = 3;
        await host.RunCommand.ExecuteAsync(null);
        await host.RerunFailedCommand.ExecuteAsync(null);
        host.RunHistory.Should().HaveCount(4);
        host.Results.Should().ContainSingle();
    }

    public void Dispose() => _dir.Delete(true);
}
