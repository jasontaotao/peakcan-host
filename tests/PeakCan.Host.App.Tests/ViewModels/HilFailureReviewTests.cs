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

public sealed class HilFailureReviewTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("peakcan-review-");
    private string FileIn(string name) => Path.Combine(_folder.FullName, name);
    private HilRunHistoryStore Store() => new(NullLogger<HilRunHistoryStore>.Instance, FileIn("runs.json"));

    public void Dispose() => _folder.Delete(true);

    private HilViewModel NewVm(IHilRunnerService runner) => new(
        runner, NullLogger<HilViewModel>.Instance, Substitute.For<IFileDialogService>(),
        Substitute.For<IHilAnalysisService>(), Substitute.For<IHilReportService>(), runHistoryStore: Store())
    {
        SuitePath = FileIn("suite.json"), DbcPath = FileIn("db.dbc"),
        SelectedMode = HilMode.TraceReplay, TracePath = FileIn("trace.asc")
    };

    private void WriteInputs()
    {
        File.WriteAllText(FileIn("suite.json"), HilViewModelHistoryTests.SuiteJson(["转速检查"]));
        File.WriteAllText(FileIn("db.dbc"), "VERSION \"1\"");
        File.WriteAllText(FileIn("trace.asc"), "trace version A");
    }

    internal static TestSuiteResult RunResult(bool passed, int elapsedMs = 42, string actual = "80",
        int iteration = 1, string channel = "bus-b", bool duplicate = false)
    {
        var frame = new CanFrame(new CanId(0x100, FrameFormat.Extended), new byte[] { 0x20, 0x0A },
            FrameFlags.Fd, new ChannelId(0x52), new Timestamp(123456));
        var status = passed ? StepStatus.Passed : StepStatus.Failed;
        var step = new StepResult(2, TestCaseStepKind.AssertSignal, "电机转速", status,
            passed ? null : "转速低于下限", actual, "100", elapsedMs, passed ? null : [frame], "2.0", iteration, channel);
        var steps = new List<StepResult>
        {
            new(2, TestCaseStepKind.Repeat, "重复两次", status, "summary", null, null, 0),
            step with { Iteration = 0, Status = StepStatus.Passed, ActualValue = "101", FramesAroundFailure = null },
            step
        };
        if (duplicate) steps.Add(step);
        var test = new TestCaseResult("rpm", "转速检查", passed, passed ? null : "assertion failed",
            100, 3, passed ? 3 : 1, passed ? 0 : 2, 0, 0, steps);
        return new TestSuiteResult("S", 1, passed ? 1 : 0, passed ? 0 : 1, 0, 100, [], [test]);
    }

    private static void Queue(IHilRunnerService runner, TestSuiteResult first, params TestSuiteResult[] rest)
        => runner.RunAsync(Arg.Any<HilRunRequest>(), Arg.Any<IProgress<TestProgress>>(), Arg.Any<CancellationToken>())
            .Returns(first, rest);

    [Fact]
    public async Task Software_version_is_captured_at_start_and_survives_a_restart()
    {
        WriteInputs();
        var runner = Substitute.For<IHilRunnerService>();
        using (var host = NewVm(runner))
        {
            host.SoftwareVersion = "  FW-2.1  ";
            runner.RunAsync(Arg.Any<HilRunRequest>(), Arg.Any<IProgress<TestProgress>>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    host.SoftwareVersion = "FW-2.2";
                    return Task.FromResult(RunResult(true));
                });
            await host.RunAsync();
        }
        using var reopened = NewVm(runner);
        reopened.RunHistory.Single().SoftwareVersion.Should().Be("FW-2.1");
    }

    [Fact]
    public async Task Completed_pass_retains_its_actual_case_log_for_wave_comparison_after_restart()
    {
        WriteInputs();
        var log = HilTraceNavigationTests.WriteLog(_folder.FullName, "0.023456 02 100x 2 200A fd");
        var runner = Substitute.For<IHilRunnerService>();
        runner.LastCaseLogs.Returns(new Dictionary<int, HilCaseLog> { [0] = log });
        runner.LastCaseLogDirectory.Returns(_folder.FullName);
        Queue(runner, RunResult(true));
        using (var vm = NewVm(runner))
        {
            vm.CaptureCaseLogs = true;
            await vm.RunAsync();
        }
        using var restarted = NewVm(runner);
        var record = restarted.RunHistory.Single();
        record.Passed.Should().BeTrue();
        Store().ReadDetail(record)!.Cases.Single().Log.Should().BeEquivalentTo(log);
    }

    [Fact]
    public async Task Run_keeps_the_executed_case_log_across_restart_but_never_reuses_it_when_recording_is_off()
    {
        WriteInputs();
        var log = HilTraceNavigationTests.WriteLog(_folder.FullName, "0.023456 02 100x 2 200A fd");
        var runner = Substitute.For<IHilRunnerService>();
        runner.LastCaseLogs.Returns(new Dictionary<int, HilCaseLog> { [0] = log });
        runner.LastCaseLogDirectory.Returns(_folder.FullName);
        Queue(runner, RunResult(false), RunResult(false));
        using (var vm = NewVm(runner))
        {
            vm.CaptureCaseLogs = true;
            await vm.RunAsync();
            vm.ReviewLastFailureCommand.Execute(null);
            vm.Review!.Selected!.Test.Log.Should().BeEquivalentTo(log);
            vm.CaptureCaseLogs = false;
            await vm.RunAsync();
        }

        using var restarted = NewVm(runner);
        restarted.ReviewHistoryCommand.Execute(restarted.RunHistory[0]);
        restarted.Review!.Selected!.Test.Log.Should().BeNull();
        restarted.ReviewHistoryCommand.Execute(restarted.RunHistory[1]);
        restarted.Review!.Selected!.Test.Log.Should().BeEquivalentTo(log);
    }

    [Fact]
    public async Task Restart_preserves_failure_frames_and_compares_the_right_iteration_only_with_an_earlier_pass()
    {
        WriteInputs();
        var runner = Substitute.For<IHilRunnerService>();
        Queue(runner, RunResult(true, 12, "100"), RunResult(false), RunResult(true, 8, "99"));
        using (var vm = NewVm(runner))
        {
            await vm.RunAsync();
            vm.ReviewLastFailureCommand.CanExecute(null).Should().BeFalse();
            await vm.RunAsync();
            var selected = ((TestCaseNode)vm.ResultsTree.Single()).Steps[2];
            vm.ReviewLastFailureCommand.Execute(selected);
            vm.Review!.Failures.Should().ContainSingle("聚合容器不能遮住真实的失败步骤");
            vm.Review.Selected!.Actual.Should().Be("80");
            vm.Review.PreviousActual.Should().Be("100");
            vm.CloseReviewCommand.Execute(null);
            await vm.RunAsync();
            vm.IsReviewOpen.Should().BeFalse();
        }

        using var restarted = NewVm(runner);
        restarted.RunHistory.Should().HaveCount(3);
        restarted.ReviewHistoryCommand.Execute(restarted.RunHistory[1]);
        var review = restarted.Review!;
        review.Selected!.Title.Should().Contain("2.0").And.Contain("迭代 1");
        review.Selected.Location.Should().Contain("bus-b");
        review.PreviousActual.Should().Be("100");
        review.PreviousDuration.Should().Be("12 ms");
        review.Comparison.Should().Contain("+30 ms");
        var frame = review.Selected.Frames.Single();
        frame.Port.Should().Be("0x52");
        frame.Identifier.Should().Contain("EXT");
        frame.Microseconds.Should().Be(123456);
        frame.Hex.Should().Be("20 0A");
        restarted.ReviewHistoryCommand.Execute(restarted.RunHistory[2]);
        restarted.Review!.Selected.Should().BeNull();
        restarted.Review.PreviousActual.Should().Be("—");
    }

    [Theory]
    [InlineData("dbc", "输入文件")]
    [InlineData("trace", "输入文件")]
    [InlineData("suite", "输入文件")]
    [InlineData("iteration", "唯一匹配")]
    [InlineData("channel", "唯一匹配")]
    [InlineData("duplicate", "唯一匹配")]
    [InlineData("deleted", "缺失")]
    public async Task Refuses_incompatible_baselines_without_losing_the_failure(string change, string why)
    {
        WriteInputs();
        var runner = Substitute.For<IHilRunnerService>();
        Queue(runner, RunResult(true, 3, "100", change == "iteration" ? 2 : 1,
            change == "channel" ? "bus-a" : "bus-b", change == "duplicate"), RunResult(false));
        using var vm = NewVm(runner);
        await vm.RunAsync();
        if (change == "dbc") File.WriteAllText(vm.DbcPath, "VERSION \"2\"");
        if (change == "trace") File.WriteAllText(vm.TracePath, "trace version B");
        if (change == "suite") File.AppendAllText(vm.SuitePath, " ");
        if (change == "deleted") File.Delete(Directory.GetFiles(FileIn("runs.json.details")).Single());
        await vm.RunAsync();
        vm.ReviewLastFailureCommand.Execute(null);
        vm.Review!.Comparison.Should().Contain("不可比较").And.Contain(why);
        vm.Review.PreviousDuration.Should().Be("—");
        vm.Review.Selected!.Frames.Should().ContainSingle();
    }

    [Fact]
    public async Task Hardware_mapping_filters_foreign_port_frames_and_rejects_a_port_swap()
    {
        WriteInputs();
        var request = new HilRunRequest(FileIn("db.dbc"), FileIn("suite.json"), Mode: HilMode.Hardware,
            HardwareChannels: [new ChannelConfig("bus-b", "0x51", null, true)]);
        var original = await HilReviewInputs.CaptureAsync(request, default);
        var swapped = await HilReviewInputs.CaptureAsync(request with
        {
            HardwareChannels = [new ChannelConfig("bus-b", "0x52", null, true)]
        }, default);
        original.Fingerprint.Should().NotBeNull().And.NotBe(swapped.Fingerprint);
        var detail = HilRunDetail.Capture(request, RunResult(false), original);
        var step = detail.Cases[0].Steps[2];
        step.Frames.Should().BeEmpty("bus-b 已绑定 0x51，不能把 0x52 的帧当成本步骤的证据");
        step.FramesExcluded.Should().BeTrue();
    }

    [Fact]
    public async Task Cancelled_and_partial_runs_never_replace_a_complete_baseline()
    {
        WriteInputs();
        var runner = Substitute.For<IHilRunnerService>();
        Queue(runner, RunResult(true, 25, "100"), RunResult(false));
        using (var first = NewVm(runner)) await first.RunAsync();
        var store = Store();
        var passed = store.Get().Single();
        store.Append(passed with { Cancelled = true, DetailId = null });
        store.Append(passed with { SkippedCases = 1, DetailId = null });
        using var vm = NewVm(runner);
        await vm.RunAsync();
        vm.ReviewLastFailureCommand.Execute(null);
        vm.Review!.PreviousDuration.Should().Be("25 ms");
    }

    [Fact]
    public async Task Corrupt_detail_is_isolated_from_history_and_later_records()
    {
        WriteInputs();
        var runner = Substitute.For<IHilRunnerService>();
        Queue(runner, RunResult(false));
        using (var first = NewVm(runner)) await first.RunAsync();
        var path = Directory.GetFiles(FileIn("runs.json.details")).Single();
        File.WriteAllText(path, "{broken");
        using var vm = NewVm(runner);
        vm.ReviewHistoryCommand.Execute(vm.RunHistory.Single());
        vm.Review!.Selected.Should().BeNull();
        vm.Review.EmptyReason.Should().Contain("损坏");
        await vm.RunAsync();
        vm.RunHistory.Should().HaveCount(2);
        vm.ReviewLastFailureCommand.Execute(null);
        vm.Review!.Selected!.Frames.Should().ContainSingle();
    }

    [Fact]
    public async Task Legacy_history_keeps_reports_and_expiration_removes_only_its_own_detail()
    {
        WriteInputs();
        var runner = Substitute.For<IHilRunnerService>();
        Queue(runner, RunResult(false));
        using var vm = NewVm(runner);
        await vm.RunAsync();
        var detail = Directory.GetFiles(FileIn("runs.json.details")).Single();
        var legacy = vm.RunHistory[0] with { DetailId = null, ReportPath = "old.html" };
        var store = Store();
        for (var i = 0; i < HilRunHistoryStore.MaxRecords; i++) store.Append(legacy);
        File.Exists(detail).Should().BeFalse();
        using var other = NewVm(runner);
        other.RunHistory.Should().HaveCount(HilRunHistoryStore.MaxRecords);
        other.ReviewHistoryCommand.Execute(other.RunHistory[0]);
        other.Review!.EmptyReason.Should().Contain("汇总");
        other.RunHistory[0].ReportPath.Should().Be("old.html");
    }
}
