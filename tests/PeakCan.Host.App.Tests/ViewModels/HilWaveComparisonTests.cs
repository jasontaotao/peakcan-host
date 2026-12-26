using System.IO;
using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Analysis;
using PeakCan.Host.Core.HIL.Regression;
using PeakCan.Host.Infrastructure.HIL.Reporting;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class HilWaveComparisonTests : IDisposable
{
    private const string Failed = """
        0.000000 01 100x 2 FA0A fd
        0.006000 02 100x 2 140A fd
        0.011000 02 100x 2 1F0A fd
        0.015000 02 100x 2 140A fd
        0.017000 02 100 2 FF0A fd
        0.023456 02 100x 2 200A fd
        0.030000 02 100x 2 140A fd
        0.036000 02 100x 2 140A fd
        """;
    private const string Passed = """
        0.000000 07 100x 2 140A fd
        0.009000 02 100x 2 FF0A fd
        0.018000 07 100x 2 140A fd
        0.036000 07 100x 2 140A fd
        """;

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("peakcan-waves-");
    private readonly TraceSessionRegistry _registry = new(new TableauPalette(), NullLoggerFactory.Instance);
    private readonly DbcService _dbc = new(NullLogger<DbcService>.Instance);

    public void Dispose()
    {
        _registry.DisposeAllSources();
        _folder.Delete(true);
    }

    internal HilViewModel OpenReview(bool hasBaselineLog = true, string failed = Failed, string passed = Passed,
        string dbcText = HilTraceNavigationTests.DbcText,
        Func<bool, IReadOnlyDictionary<int, HilStepTiming>>? timings = null,
        Func<TraceViewerViewModel?>? present = null, IFileDialogService? dialogs = null)
    {
        string FileIn(string name) => Path.Combine(_folder.FullName, name);
        var dbcPath = FileIn("motor.dbc");
        File.WriteAllText(dbcPath, dbcText);
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dbcPath)));
        var inputs = new HilReviewInputs(new string('A', 64), null, [new(0x52, dbcPath, hash)]);
        var request = new HilRunRequest(dbcPath, "motor.suite.json", Mode: HilMode.Hardware, CaptureCaseLogs: true,
            HardwareChannels: [new ChannelConfig("bus-b", "0x52", null, true)]);
        HilRunHistoryStore Store() => new(NullLogger<HilRunHistoryStore>.Instance, FileIn("history.json"));
        foreach (var pass in new[] { true, false })
        {
            var dir = _folder.CreateSubdirectory(pass ? "passed" : "failed");
            var log = HilTraceNavigationTests.WriteLog(dir.FullName, pass ? passed : failed);
            if (pass) log = log with { Channels = new Dictionary<ushort, ushort> { [0x52] = 7 }, OriginUs = 870000 };
            log = log with { Steps = timings?.Invoke(pass) };
            var sample = HilFailureReviewTests.RunResult(pass, pass ? 12 : 42, pass ? "100" : "80");
            var record = new HilRunHistoryDto(DateTime.UtcNow.AddMinutes(pass ? -5 : 0), request.SuitePath,
                "Hardware", pass, 1, sample.PassedCases, sample.FailedCases, 0, 120, false, null, null, dir.FullName);
            var detail = HilRunDetail.Capture(request, sample, inputs,
                pass && !hasBaselineLog ? null : new Dictionary<int, HilCaseLog> { [0] = log });
            Store().AppendWithDetail(record, detail);
        }
        var host = new HilViewModel(Substitute.For<IHilRunnerService>(), NullLogger<HilViewModel>.Instance,
            dialogs ?? Substitute.For<IFileDialogService>(), Substitute.For<IHilAnalysisService>(),
            Substitute.For<IHilReportService>(), runHistoryStore: Store())
        {
            TraceNavigator = new HilTraceNavigator(_registry, _dbc,
                present ?? (() => throw new InvalidOperationException("不得打开 Trace Viewer")), () => false)
        };
        host.ReviewHistoryCommand.Execute(host.RunHistory[0]);
        return host;
    }

    private static async Task<HilWaveComparisonViewModel> CompareAsync(HilViewModel host)
    {
        var review = host.Review!;
        review.CompareWavesCommand.CanExecute(null).Should().BeFalse();
        review.SelectedFrame = review.Selected!.Frames.Single();
        review.CompareWavesCommand.CanExecute(null).Should().BeTrue();
        await review.CompareWavesCommand.ExecuteAsync(null);
        return review.WaveComparison!;
    }

    internal static IReadOnlyDictionary<int, HilStepTiming> Timings(bool pass) => pass
        ? new Dictionary<int, HilStepTiming> { [1] = new(0x52, 870000, 888000), [2] = new(0x52, 888000, 906000) }
        : new Dictionary<int, HilStepTiming> { [1] = new(0x52, 106000, 115000), [2] = new(0x52, 115000, 130000) };

    [Fact]
    public async Task Batch_failure_reopens_verified_logs_and_locates_samples_in_both_rounds()
    {
        using var viewer = HilTraceNavigationTests.Viewer(_registry, _dbc, Path.Combine(_folder.FullName, "lib.tmtrace"));
        using var host = OpenReview(timings: Timings, present: () => viewer);
        host.CloseReviewCommand.Execute(null);
        var store = new HilRunHistoryStore(NullLogger<HilRunHistoryStore>.Instance, Path.Combine(_folder.FullName, "history.json"));
        var snapshots = store.Get().Select(h => store.CaptureSnapshot(h, "v1")).ToArray();
        var scope = HilRegressionFile.ScopeFor(Path.GetFullPath(host.RunHistory[0].SuitePath), "Hardware");
        host.Stability.Display(HilStabilityResult.Analyze(null, new(scope, snapshots), HilRegressionPolicy.Default));
        host.Stability.InspectCommand.Execute(host.Stability.Rows.Single(r => r.Status == "偶发失败"));
        var panel = host.Stability.Rounds!;
        await panel.ReviewCommand.ExecuteAsync(null);
        host.Review.Should().NotBeNull(panel.Hint);
        host.Review!.Source.Should().Contain("本批第 2 轮");
        host.Review.Baseline.Should().Contain("本批第 1 轮");
        var waves = await CompareAsync(host);
        waves.Chart!.Result.Differences.Should().HaveCount(2);
        waves.CanAlignStep.Should().BeTrue();
        waves.FocusDifferenceCommand.Execute(0);
        await waves.LocateSampleCommand.ExecuteAsync("failed");
        viewer.RawFrameRows[viewer.SelectedRawFrameIndex].DataHex.Should().Be("1F 0A");
        waves.FocusDifferenceCommand.Execute(1);
        await waves.LocateSampleCommand.ExecuteAsync("passed");
        viewer.PickerChannel.Should().Be(new ChannelId(7));
        viewer.AnchorTimestampSeconds.Should().BeApproximately(0.018, 1e-9);
    }

    [Fact]
    public async Task Same_iteration_aligns_on_verified_step_boundaries_and_links_the_two_contributing_frames()
    {
        using var viewer = HilTraceNavigationTests.Viewer(_registry, _dbc, Path.Combine(_folder.FullName, "lib.tmtrace"));
        using var host = OpenReview(timings: Timings, present: () => viewer);
        var vm = await CompareAsync(host);
        host.Review!.Selected!.Location.Should().Contain("ASC 接收边界 15 至 30 ms");
        vm.CanAlignStep.Should().BeTrue(vm.Status);
        vm.Alignment.Should().Be(2);
        var result = vm.Chart!.Result;
        result.BaselineShiftUs.Should().Be(-3000);
        result.Failed.Steps.Should().HaveCount(2);
        result.Failed.Steps.Single(s => s.Selected).StartUs.Should().Be(15000);
        vm.OffsetMs = "1.234";
        await vm.ApplyCommand.ExecuteAsync(null);
        vm.Chart!.Result.BaselineShiftUs.Should().Be(-1766);
        vm.FocusDifferenceCommand.Execute(0);
        vm.FocusText.Should().StartWith("1/2");
        vm.Evidence!.StepText.Should().Contain("迭代 0");
        vm.LocateSampleCommand.CanExecute("failed").Should().BeTrue();
        await vm.LocateSampleCommand.ExecuteAsync("failed");
        vm.NavigationHint.Should().Contain("已定位");
        viewer.RawFrameRows[viewer.SelectedRawFrameIndex].DataHex.Should().Be("1F 0A");
        viewer.AnchorTimestampSeconds.Should().BeApproximately(0.011, 1e-9);
        vm.FocusDifferenceCommand.Execute(1);
        vm.Evidence!.StepText.Should().Contain("迭代 1");
        await vm.LocateSampleCommand.ExecuteAsync("passed");
        viewer.PickerChannel.Should().Be(new ChannelId(7));
        viewer.AnchorTimestampSeconds.Should().BeApproximately(0.018, 1e-9);
        vm.ShowAllCommand.Execute(null);
        vm.Evidence.Should().BeNull();
        vm.LocateSampleCommand.CanExecute("passed").Should().BeFalse();
        host.Review!.SelectedFrame!.Microseconds.Should().Be(123456);
    }

    [Theory]
    [InlineData(0x51, 888000, 906000)]
    [InlineData(0x52, 888001, 906000)]
    [InlineData(0x52, 888000, 906001)]
    [InlineData(0x52, 906000, 888000)]
    public async Task Invalid_or_unrecorded_bounds_cannot_shift_the_baseline(int handle, int start, int end)
    {
        using var host = OpenReview(timings: pass => pass
            ? new Dictionary<int, HilStepTiming> { [2] = new((ushort)handle, (ulong)start, (ulong)end) }
            : Timings(false));
        var vm = await CompareAsync(host);
        vm.CanAlignStep.Should().BeFalse();
        vm.Alignment.Should().Be(0);
        vm.Chart!.Result.BaselineShiftUs.Should().Be(0);
        vm.Alignment = 2;
        await vm.ApplyCommand.ExecuteAsync(null);
        vm.Chart.Should().BeNull();
        vm.Status.Should().Contain("步骤");
    }

    [Fact]
    public async Task Duplicate_receive_boundary_is_not_a_verified_step_anchor()
    {
        using var host = OpenReview(passed: Passed + "\n0.018000 07 200x 2 140A fd", timings: Timings);
        var vm = await CompareAsync(host);
        vm.CanAlignStep.Should().BeFalse();
        vm.Chart!.Result.BaselineShiftUs.Should().Be(0);
    }

    [Fact]
    public async Task Classic_and_FD_frames_with_the_same_ID_do_not_share_a_waveform()
    {
        using var viewer = HilTraceNavigationTests.Viewer(_registry, _dbc, Path.Combine(_folder.FullName, "lib.tmtrace"));
        // 同一微秒还有同 ID 的经典帧和发送帧，回跳只能命中参与比较的 FD 接收帧。
        using var host = OpenReview(passed: Passed + "\n0.012000 07 100x 2 FF0A",
            failed: Failed + "\n0.011000 02 100x 2 000A\n0.011000 02 100x Tx d 2 010A fd", present: () => viewer);
        var vm = await CompareAsync(host);
        vm.Chart!.Result.MaxDelta.Should().Be(12);
        vm.Chart.Result.Passed.Points.Should().HaveCount(3);
        vm.FocusDifferenceCommand.Execute(0);
        await vm.LocateSampleCommand.ExecuteAsync("failed");
        viewer.RawFrameRows[viewer.SelectedRawFrameIndex].DataHex.Should().Be("1F 0A");
    }

    [Fact]
    public async Task Ambiguous_or_changed_signal_sources_never_open_an_arbitrary_sample()
    {
        using var host = OpenReview(failed: Failed + "\n0.011000 02 100x 2 1F0B fd");
        var vm = await CompareAsync(host);
        vm.NextDifferenceCommand.Execute(null);
        await vm.LocateSampleCommand.ExecuteAsync("failed");
        vm.NavigationHint.Should().Contain("唯一");
        File.AppendAllText(Directory.GetFiles(Path.Combine(_folder.FullName, "passed"), "*.asc").Single(), "\n");
        await vm.LocateSampleCommand.ExecuteAsync("passed");
        vm.NavigationHint.Should().Contain("不一致");
        _registry.Sources.Should().BeEmpty();
        vm.Tolerance = "5";
        vm.Evidence.Should().BeNull();
        vm.NavigationHint.Should().BeEmpty();
    }

    [Fact]
    public async Task Multiplexed_signal_is_selectable_only_on_its_branch_and_does_not_bridge_an_inactive_frame()
    {
        const string mux = """
            VERSION ""
            NS_ :
            BS_:
            BU_: ECU

            BO_ 2147483904 ExtendedSpeed: 2 ECU
             SG_ Mode M : 8|8@1+ (1,0) [0|255] "" ECU
             SG_ Speed m10 : 0|8@1+ (0.5,0) [0|128] "rpm" ECU
             SG_ Other m11 : 0|8@1+ (1,0) [0|255] "" ECU
            """;
        using var host = OpenReview(dbcText: mux,
            passed: "0.000000 07 100x 2 140A fd\n0.012000 07 100x 2 140B fd\n0.021000 07 100x 2 140A fd\n0.036000 07 100x 2 140A fd");
        var vm = await CompareAsync(host);
        vm.Signals.Should().BeEquivalentTo(["Mode", "Speed"]);
        vm.Tolerance = "40";
        vm.SelectedSignal = "Speed";
        vm.Tolerance.Should().Be("0");
        vm.Unit.Should().Be("rpm");
        await vm.ApplyCommand.ExecuteAsync(null);
        vm.Chart.Should().NotBeNull(vm.Status);
        vm.Chart!.Result.Passed.ValueAt(-10000).Should().BeNull();
        vm.Chart.Result.Differences.Should().Equal(new HilDifference(-12456, -11456, 5.5),
            new HilDifference(0, 6544, 6));
    }

    [Fact]
    public async Task Closing_the_review_during_loading_cancels_work_and_cannot_reopen_the_view()
    {
        using var host = OpenReview();
        var review = host.Review!;
        review.SelectedFrame = review.Selected!.Frames.Single();
        HilWaveComparisonViewModel? loading = null;
        review.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(review.WaveComparison) || review.WaveComparison is not { } vm) return;
            loading = vm;
            vm.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(vm.IsBusy) && vm.IsBusy)
                    host.CloseReviewCommand.Execute(null);
            };
        };
        await review.CompareWavesCommand.ExecuteAsync(null);
        host.Review.Should().BeNull();
        review.WaveComparison.Should().BeNull();
        loading.Should().NotBeNull();
        loading!.Chart.Should().BeNull();
        loading.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task Reads_two_verified_logs_by_physical_port_and_frame_format_without_touching_live_state()
    {
        using var host = OpenReview();
        var vm = await CompareAsync(host);
        vm.Chart.Should().NotBeNull(vm.Status);
        var data = vm.Chart!.Result;
        vm.Signals.Should().Equal("Speed", "State");
        vm.Unit.Should().Be("rpm");
        vm.Readout.Should().Contain("失败 32").And.Contain("通过 20");
        data.MaxDelta.Should().Be(12);
        data.Differences.Should().Equal(new HilDifference(-12456, -8456, 11), new HilDifference(0, 6544, 12));
        vm.PreviousDifferenceCommand.Execute(null);
        vm.FocusText.Should().StartWith("2/2");
        vm.Chart.LeftUs.Should().BeGreaterThan(-8456);
        vm.NextDifferenceCommand.Execute(null);
        vm.FocusText.Should().StartWith("1/2");
        vm.ShowAllCommand.Execute(null);
        vm.Chart.LeftUs.Should().BeLessThan(-23456);
        vm.ShowAllCommand.CanExecute(null).Should().BeFalse();

        vm.Alignment = 1;
        vm.Chart.Should().BeNull();
        vm.Readout.Should().BeEmpty();
        vm.NextDifferenceCommand.CanExecute(null).Should().BeFalse();
        vm.OffsetMs = "-1.234";
        vm.Tolerance = "11";
        await vm.ApplyCommand.ExecuteAsync(null);
        vm.Chart!.Result.BaselineShiftUs.Should().Be(4766);
        vm.Chart.Result.Differences.Should().Equal(new HilDifference(0, 6544, 12));
        vm.OffsetMs = "100";
        await vm.ApplyCommand.ExecuteAsync(null);
        vm.Status.Should().Contain("没有重叠");
        vm.Chart!.Result.MaxDelta.Should().BeNull();
        vm.OffsetMs = "0";
        vm.SelectedSignal = "State";
        vm.Tolerance = "0";
        await vm.ApplyCommand.ExecuteAsync(null);
        vm.Unit.Should().BeEmpty();
        vm.Chart!.Result.MaxDelta.Should().Be(0);
        vm.NextDifferenceCommand.CanExecute(null).Should().BeFalse();
        _registry.Sources.Should().BeEmpty();
        _dbc.Current.Should().BeNull();
        host.Review!.SelectedFrame = null;
        host.Review.WaveComparison.Should().BeNull();
    }

    [Fact]
    public async Task Invalid_offsets_and_tolerances_clear_previous_results()
    {
        using var host = OpenReview();
        var vm = await CompareAsync(host);
        vm.OffsetMs = "0.0001";
        await vm.ApplyCommand.ExecuteAsync(null);
        vm.Status.Should().Contain("偏移");
        vm.Chart.Should().BeNull();
        vm.OffsetMs = "0";
        foreach (var tolerance in new[] { "-1", "NaN", "Infinity", "" })
        {
            vm.Tolerance = tolerance;
            await vm.ApplyCommand.ExecuteAsync(null);
            vm.Status.Should().Contain("容差");
            vm.Chart.Should().BeNull();
        }
    }

    [Theory]
    [InlineData("passed", "上次通过")]
    [InlineData("failed", "本次失败")]
    [InlineData("dbc", "DBC")]
    public async Task Changing_a_source_prevents_comparison_even_when_switching_signals(string target, string reason)
    {
        using var host = OpenReview();
        var vm = await CompareAsync(host);
        vm.Chart.Should().NotBeNull();
        var path = target == "dbc" ? Path.Combine(_folder.FullName, "motor.dbc") :
            Directory.GetFiles(Path.Combine(_folder.FullName, target), "*.asc").Single();
        File.AppendAllText(path, "\n");
        vm.SelectedSignal = "State";
        await vm.ApplyCommand.ExecuteAsync(null);
        vm.Chart.Should().BeNull();
        vm.Status.Should().Contain(reason);
        vm.Readout.Should().BeEmpty();
    }

    [Theory]
    [InlineData("0.023456 01 100x 2 200A fd", Passed, "缺失")]
    [InlineData(Failed + "\n0.023456 02 100x 2 200A fd", Passed, "不唯一")]
    [InlineData(Failed, "0.000000 07 100 2 140A fd", "有效信号")]
    [InlineData(Failed, "0.000000 07 100x 1 14 fd", "有效信号")]
    public async Task Missing_or_ambiguous_data_never_produces_a_green_result(string failed, string passed, string reason)
    {
        using var host = OpenReview(failed: failed, passed: passed);
        var vm = await CompareAsync(host);
        vm.Chart.Should().BeNull();
        vm.Status.Should().Contain(reason);
    }

    [Fact]
    public void Older_passing_record_without_a_log_still_compares_steps_and_allows_single_log_navigation()
    {
        using var host = OpenReview(hasBaselineLog: false);
        var review = host.Review!;
        review.SelectedFrame = review.Selected!.Frames.Single();
        review.PreviousActual.Should().Be("100");
        review.LocateFrameCommand.CanExecute(null).Should().BeTrue();
        review.CompareWavesCommand.CanExecute(null).Should().BeFalse();
        review.WaveHint.Should().Contain("上次通过没有可核验的 ASC");
    }
}
