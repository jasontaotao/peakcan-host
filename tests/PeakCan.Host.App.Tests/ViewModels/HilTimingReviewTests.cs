using System.IO;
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

public sealed class HilTimingReviewTests : IDisposable
{
    private const string Slow = """
        0.000000 01 200 1 00
        0.010000 02 100x 2 FF0A fd
        0.015000 02 100x 2 110A fd
        0.025000 02 100x 2 120A fd
        0.026000 01 100x 2 EE0A fd
        0.027000 02 100 2 340A fd
        0.028000 02 100x 2 350A
        0.029000 02 100x Tx d 2 330A fd
        0.030000 02 300 1 55
        0.076000 02 100x 2 200A fd
        0.085000 02 100x 2 210A fd
        """;
    private const string Fast = """
        0.000000 01 200 1 00
        0.010000 07 400 1 00
        0.015000 07 100x 2 110A fd
        0.025000 07 100x 2 180A fd
        0.035000 07 100x 2 190A fd
        """;
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("hil-timing-");
    private readonly TraceSessionRegistry _registry = new(new TableauPalette(), NullLoggerFactory.Instance);
    private readonly DbcService _dbc = new(NullLogger<DbcService>.Instance);
    private TraceViewerViewModel? _viewer;
    internal TraceViewerViewModel Viewer => _viewer ??= HilTraceNavigationTests.Viewer(_registry, _dbc,
        Path.Combine(_folder.FullName, "trace.tmtrace"));

    private string LogPath(bool current) => Directory.GetFiles(Path.Combine(_folder.FullName,
        current ? "slow" : "normal"), "*.asc").Single();

    internal HilViewModel Open(Func<bool, HilStepTiming, HilStepTiming>? edit = null,
        string slow = Slow, bool alias = false, IFileDialogService? dialogs = null)
    {
        var store = new HilRunHistoryStore(NullLogger<HilRunHistoryStore>.Instance, Path.Combine(_folder.FullName, "history.json"));
        var suite = Path.Combine(_folder.FullName, "bench.suite.json");
        var start = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var fingerprint = new string('A', 64);
        var dbc = Path.Combine(_folder.FullName, "drive.dbc");
        File.WriteAllText(dbc, HilTraceNavigationTests.DbcText);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(dbc)));
        foreach (var current in new[] { false, true })
        {
            var dir = _folder.CreateSubdirectory(current ? "slow" : "normal");
            var log = HilTraceNavigationTests.WriteLog(dir.FullName, current ? slow : Fast);
            var origin = current ? 100000UL : 870000UL;
            var stamp = new HilResponseStamp(0x220, false, current ? 78000 : 22000, 0x52, origin + (current ? 76000UL : 35000UL));
            var bounds = new HilStepTiming(0x52, origin + 10000, origin + (current ? 85000UL : 35000UL))
            {
                Traffic = new(0x100, true, current ? 21000 : 4000, stamp)
            };
            var channels = new Dictionary<ushort, ushort> { [0x51] = 1, [0x52] = current ? (ushort)2 : (ushort)7 };
            if (current && alias) channels.Add(0x53, 2);
            log = log with { OriginUs = origin, Channels = channels,
                Steps = new Dictionary<int, HilStepTiming> { [1] = edit?.Invoke(current, bounds) ?? bounds } };
            var step = new HilReviewStep(2, "2.1", 2, TestCaseStepKind.AssertResponseTime, "冷却泵响应",
                StepStatus.Passed, "bus-b", "0x52", current ? 86 : 29, "<= 100ms", current ? "78" : "22", null, [], false);
            var detail = new HilRunDetail(Guid.NewGuid(), new(fingerprint, null, [new(0x52, dbc, hash)]),
                [new("pump", "冷却泵", true, null, [step with { Iteration = 1, ElapsedMs = 29 }, step], log)]);
            var record = new HilRunHistoryDto(start.AddMinutes(current ? 2 : 1), suite, "Hardware", true, 1, 1, 0, 0,
                step.ElapsedMs, false, null, null, dir.FullName);
            store.AppendWithDetail(record, detail);
        }

        var host = new HilViewModel(Substitute.For<IHilRunnerService>(), NullLogger<HilViewModel>.Instance,
            dialogs ?? Substitute.For<IFileDialogService>(), Substitute.For<IHilAnalysisService>(), Substitute.For<IHilReportService>(),
            runHistoryStore: store)
        {
            TraceNavigator = new HilTraceNavigator(_registry, _dbc, () => Viewer, () => false)
        };
        var runs = store.Get().Select(r => store.CaptureSnapshot(r, "1.6")).ToArray();
        var scope = HilRegressionFile.ScopeFor(suite, "Hardware");
        var baseline = runs[0] with { Id = Guid.NewGuid(), CompletedUtc = start, Version = "1.5" };
        host.Stability.Display(HilStabilityResult.Analyze(new(scope, [baseline]), new(scope, runs), HilRegressionPolicy.Default));
        host.Stability.InspectCommand.Execute(host.Stability.Rows.Single(r => r.Status == "耗时波动"));
        return host;
    }

    [Fact]
    public async Task Slow_pass_separates_host_wait_from_send_and_links_each_port_to_its_own_verified_frame()
    {
        using var host = Open();
        var rounds = host.Stability.Rounds!;
        rounds.Selected!.Number.Should().Be(2);
        rounds.ReviewLabel.Should().Be("分析耗时");
        await rounds.ReviewCommand.ExecuteAsync(null);
        var review = rounds.Timing!;
        review.Should().NotBeNull(rounds.Hint);
        host.Review.Should().BeNull();
        review.Summary.Should().Contain("发送调用变慢").And.Contain("返回后等待变长").And.Contain("1 组");
        review.Metrics[0].Should().Be(new HilTimingMetrics("本批第 2 轮", "86", "21", "78", "57", "51", "4"));
        review.Metrics[1].Should().Be(new HilTimingMetrics("本批第 1 轮", "29", "4", "22", "18", "10", "3"));
        review.Frames.Where(f => f.Primary).Select(f => f.Offset).Should().Equal("5", "15", "66", "75");
        review.Messages.Should().HaveCount(4);
        review.SelectedFrame!.Data.Should().Be("20 0A");
        await review.LocateCommand.ExecuteAsync(null);
        review.Navigation.Should().Contain("已定位");
        Viewer.AnchorTimestampSeconds.Should().BeApproximately(0.076, 1e-9);
        review.SelectedFrame = review.Frames.Single(f => !f.Primary && f.Event == "响应回调");
        await review.LocateCommand.ExecuteAsync(null);
        Viewer.PickerChannel.Should().Be(new ChannelId(7));
        Viewer.AnchorTimestampSeconds.Should().BeApproximately(0.035, 1e-9);
        review.SelectedMessage = review.Messages[^1];
        review.ResponseCommand.Execute(null);
        review.SelectedFrame!.Offset.Should().Be("66");
        rounds.CloseTimingCommand.Execute(null);
        rounds.Selected.Number.Should().Be(2);
        rounds.Reference!.Number.Should().Be(1);
    }

    [Fact]
    public async Task Signal_comparison_uses_only_verified_step_samples_and_diff_links_the_contributing_primary_frame()
    {
        using var host = Open();
        var panel = host.Stability.Rounds!;
        await panel.ReviewCommand.ExecuteAsync(null);
        var review = panel.Timing!;
        await review.OpenSignalsCommand.ExecuteAsync(null);
        review.SignalsOpen.Should().BeTrue(review.Navigation);
        review.Chart.Should().NotBeNull(review.SignalStatus);
        var result = review.Chart!.Result;
        result.Failed.Points.Select(p => p.Us).Should().Equal(5000L, 15000L, 66000L, 75000L);
        result.Passed.Points.Select(p => p.Us).Should().Equal(5000L, 15000L, 25000L);
        result.MaxDelta.Should().Be(7);
        review.Tolerance = "10";
        review.Chart.Should().BeNull();
        await review.ApplySignalCommand.ExecuteAsync(null);
        review.Chart!.Result.Differences.Should().BeEmpty();
        review.SelectedSignal = review.Signals[1];
        review.Tolerance.Should().Be("0");
        await review.ApplySignalCommand.ExecuteAsync(null);
        review.Chart!.Result.MaxDelta.Should().Be(0);
        review.SelectedSignal = review.Signals[0];
        await review.ApplySignalCommand.ExecuteAsync(null);
        review.LocateDifferenceCommand.Execute(0);
        review.SignalsOpen.Should().BeFalse();
        review.SelectedFrame!.Data.Should().Be("12 0A");
        await review.LocateCommand.ExecuteAsync(null);
        Viewer.AnchorTimestampSeconds.Should().BeApproximately(0.025, 1e-9);
    }

    [Fact]
    public async Task A_changed_database_prevents_decoding_without_losing_the_validated_timing_table()
    {
        using var host = Open();
        var panel = host.Stability.Rounds!;
        await panel.ReviewCommand.ExecuteAsync(null);
        File.AppendAllText(Path.Combine(_folder.FullName, "drive.dbc"), "\n");
        var review = panel.Timing!;
        await review.OpenSignalsCommand.ExecuteAsync(null);
        review.SignalsOpen.Should().BeFalse();
        review.Navigation.Should().Contain("DBC");
        review.Frames.Should().HaveCount(7);
    }

    [Fact]
    public async Task Legacy_step_keeps_intervals_but_does_not_infer_host_delay_or_a_response_from_the_first_frame()
    {
        using var host = Open((_, t) => t with { Traffic = null, FromFirstFrame = true });
        var panel = host.Stability.Rounds!;
        await panel.ReviewCommand.ExecuteAsync(null);
        var review = panel.Timing!;
        review.Metrics[0].Count.Should().Be("5");
        review.Metrics[0].Send.Should().Be("—");
        review.Metrics[0].Response.Should().Be("—");
        review.Summary.Should().Contain("间隔增长").And.NotContain("发送调用变慢");
        review.ResponseCommand.CanExecute(null).Should().BeFalse();
        review.Frames[0].Offset.Should().Be("0");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_response_on_another_port_or_at_an_ambiguous_timestamp_does_not_establish_wait(bool duplicate)
    {
        var source = duplicate ? Slow.Replace("0.076000", "0.076000 02 100x 2 1F0A fd\n0.076000", StringComparison.Ordinal) : Slow;
        using var host = Open((current, t) => current && !duplicate
            ? t with { Traffic = t.Traffic! with { Response = t.Traffic.Response! with { Handle = 0x51 } } }
            : t, source);
        var panel = host.Stability.Rounds!;
        await panel.ReviewCommand.ExecuteAsync(null);
        var review = panel.Timing!;
        review.Metrics[0].Send.Should().Be("21");
        review.Metrics[0].Response.Should().Be("—");
        review.Metrics[0].Wait.Should().Be("—");
        review.ResponseCommand.CanExecute(null).Should().BeFalse();
        review.Summary.Should().NotContain("等待变长");
        if (duplicate) review.Summary.Should().NotContain("间隔增长");
    }

    [Fact]
    public async Task Early_callback_does_not_create_negative_wait_and_absent_reference_is_not_replaced()
    {
        using var host = Open((current, t) => current ? t with { Traffic = t.Traffic! with { SendUs = 80000 } } : t);
        File.Delete(LogPath(false));
        var rounds = host.Stability.Rounds!;
        await rounds.ReviewCommand.ExecuteAsync(null);
        var review = rounds.Timing!;
        review.Metrics.Should().ContainSingle().Which.Wait.Should().Be("—");
        review.Summary.Should().Contain("仅显示本轮");
        review.ClockHint.Should().Contain("重叠");
        review.Frames.Should().OnlyContain(f => f.Primary);
    }

    [Theory]
    [InlineData("alias", "多个端口")]
    [InlineData("absent", "边界")]
    [InlineData("duplicate", "不唯一")]
    [InlineData("reversed", "回退")]
    [InlineData("changed", "内容与运行时不一致")]
    public async Task Unreliable_windows_cannot_produce_a_diagnosis(string issue, string message)
    {
        var source = issue switch
        {
            "duplicate" => Slow + "\n0.085000 02 350 1 06",
            "reversed" => Slow + "\n0.084000 02 350 1 06",
            _ => Slow
        };
        using var host = Open((a, t) => a && issue == "absent" ? t with { EndUs = t.EndUs + 1 } : t,
            source, issue == "alias");
        if (issue == "changed") File.AppendAllText(LogPath(true), "\n");
        var panel = host.Stability.Rounds!;
        await panel.ReviewCommand.ExecuteAsync(null);
        panel.Timing.Should().BeNull();
        panel.Hint.Should().Contain(message);
        host.Review.Should().BeNull();
    }

    public void Dispose()
    {
        _viewer?.Dispose();
        _registry.DisposeAllSources();
        _folder.Delete(true);
    }
}
