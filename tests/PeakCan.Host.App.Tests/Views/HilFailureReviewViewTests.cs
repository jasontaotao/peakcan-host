using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.Tests.Workspace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Analysis;
using PeakCan.Host.Infrastructure.HIL.Reporting;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

[Collection(WpfAppTestCollection.Name)]
public sealed class HilFailureReviewViewTests
{
    [Fact]
    public void History_opens_a_read_only_step_comparison_and_returns_without_starting_a_run()
    {
        WorkspaceFileOffscreenTests.RunSta(() =>
        {
            var folder = Directory.CreateTempSubdirectory("hil-compare-");
            var store = new HilRunHistoryStore(NullLogger<HilRunHistoryStore>.Instance,
                Path.Combine(folder.FullName, "history.json"));
            var runner = Substitute.For<IHilRunnerService>();
            var request = new HilRunRequest("a.dbc", "motor.suite.json", Mode: HilMode.Hardware,
                HardwareChannels: [new ChannelConfig("bus-b", "0x52", null, true)]);
            for (int i = 0; i < 2; i++)
            {
                var pass = i == 0;
                var sample = HilFailureReviewTests.RunResult(pass, pass ? 12 : 42, pass ? "100" : "80");
                var run = new HilRunHistoryDto(DateTime.UtcNow.AddMinutes(pass ? -5 : 0), request.SuitePath, "Hardware", pass, 1,
                    sample.PassedCases, sample.FailedCases, 0, 120, false, null, null, null);
                store.AppendWithDetail(run, HilRunDetail.Capture(request, sample, new("same", null)));
            }
            using var vm = new HilViewModel(runner, NullLogger<HilViewModel>.Instance,
                Substitute.For<IFileDialogService>(), Substitute.For<IHilAnalysisService>(),
                Substitute.For<IHilReportService>(), runHistoryStore: store);
            var resources = Application.Current!.Resources;
            resources["EmptyStringToVisibilityConverter"] = new PeakCan.Host.App.Composition.Converters.EmptyStringToVisibilityConverter();
            resources["BoolToVis"] = new PeakCan.Host.App.Composition.Converters.BooleanToVisibilityConverter();
            var view = new HilView { DataContext = vm, FontSize = 13 };
            view.Background = (Brush)view.FindResource("Surface");
            view.Resources["DataGridRowHeight"] = 22d;
            view.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"/{typeof(HilView).Assembly.GetName().Name};component/Themes/Workbench.xaml", UriKind.Relative)
            });
            var window = new Window { Content = view, Width = 816, Height = 540, WindowStyle = WindowStyle.None,
                Left = -3000, Top = -3000, ShowInTaskbar = false, ShowActivated = false };
            try
            {
                window.Show();
                WorkspaceFileOffscreenTests.PumpForTest();
                var tabs = Find<TabControl>(view).First();
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => Equals(t.Header, "历史"));
                WorkspaceFileOffscreenTests.PumpForTest();
                view.OpenEvidence.IsVisible.Should().BeTrue();
                view.OpenEvidence.IsEnabled.Should().BeTrue();
                var open = Find<Button>(view).Single(b => b.Command == vm.ReviewHistoryCommand &&
                    ReferenceEquals(b.CommandParameter, vm.RunHistory[0]));
                open.Command.Execute(open.CommandParameter);
                WorkspaceFileOffscreenTests.PumpForTest();
                var review = view.FailureReview;
                review.IsVisible.Should().BeTrue();
                review.FailureSelector.SelectedIndex.Should().Be(0);
                review.FailureFrames.ActualHeight.Should().BeGreaterThan(85);
                review.FailureFrames.Items.Count.Should().Be(1);
                review.FailureFrames.SelectedIndex = 0;
                review.LocateFrame.IsEnabled.Should().BeFalse("旧记录没有可核验的用例日志");
                Find<TextBlock>(review).Should().Contain(t => t.Text.Contains("+30 ms"));
                Find<TextBlock>(review).Should().Contain(t => t.Text.Contains("bus-b → 0x52"));
                var back = Find<Button>(review).Single(b => b.Command == vm.CloseReviewCommand);
                back.Command.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                review.IsVisible.Should().BeFalse();
                ((TabItem)tabs.SelectedItem).Header.Should().Be("历史");
                view.OpenTrends.Command.Execute(null);
                WaitFor(vm.ShowTrendsCommand.ExecutionTask!);
                var trends = view.FailureTrends;
                trends.IsVisible.Should().BeTrue();
                trends.Faults.Items.Count.Should().Be(1);
                trends.ReviewPoint.IsEnabled.Should().BeTrue();
                trends.LastPass.Command.Execute(trends.LastPass.CommandParameter);
                WorkspaceFileOffscreenTests.PumpForTest();
                trends.ReviewPoint.IsEnabled.Should().BeFalse();
                trends.PointDetail.Text.Should().Contain("通过");
                trends.FirstFailure.Command.Execute(trends.FirstFailure.CommandParameter);
                WorkspaceFileOffscreenTests.PumpForTest();
                trends.ReviewPoint.Command.Execute(trends.ReviewPoint.CommandParameter);
                WorkspaceFileOffscreenTests.PumpForTest();
                trends.IsVisible.Should().BeFalse();
                review.IsVisible.Should().BeTrue();
                back.Content.Should().Be("返回趋势");
                back.Command.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                trends.IsVisible.Should().BeTrue();
                trends.Timeline.SelectedIndex.Should().Be(1);
                trends.Back.Command.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                view.OpenRegression.Command.Execute(null);
                WaitFor(vm.ShowRegressionCommand.ExecutionTask!);
                view.RegressionView.IsVisible.Should().BeTrue();
                view.RegressionView.Compare.IsEnabled.Should().BeTrue();
                view.RegressionView.Back.Command.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                view.RegressionView.IsVisible.Should().BeFalse();
                view.OpenRegression.IsEnabled.Should().BeTrue();
                ((TabItem)tabs.SelectedItem).Header.Should().Be("历史");
                runner.ReceivedCalls().Should().BeEmpty();
            }
            finally
            {
                window.Close();
                folder.Delete(true);
            }
        });
    }

    [Fact]
    public void Selecting_a_history_frame_opens_the_real_viewer_and_scrolls_to_the_bound_row()
    {
        WorkspaceFileOffscreenTests.RunSta(() =>
        {
            var folder = Directory.CreateTempSubdirectory("hil-trace-view-");
            string FileIn(string name) => Path.Combine(folder.FullName, name);
            var registry = new TraceSessionRegistry(new TableauPalette(), NullLoggerFactory.Instance);
            var dbc = new DbcService(NullLogger<DbcService>.Instance);
            var shell = AppShellDockShellTests.NewShellWithRealTraceViewer(AppShellDockShellTests.NewStore(),
                traceViewerFactory: () => HilTraceNavigationTests.Viewer(registry, dbc, FileIn("lib.tmtrace")));
            var store = new HilRunHistoryStore(NullLogger<HilRunHistoryStore>.Instance, FileIn("runs.json"));
            var runner = Substitute.For<IHilRunnerService>();
            using var vm = new HilViewModel(runner, NullLogger<HilViewModel>.Instance,
                Substitute.For<IFileDialogService>(), Substitute.For<IHilAnalysisService>(),
                Substitute.For<IHilReportService>(), runHistoryStore: store)
            {
                TraceNavigator = new HilTraceNavigator(registry, dbc, () =>
                    ((IViewPresenter)shell).TryPresent("traceviewer")
                        ? ((AppShellViewModel)shell.DataContext).TraceViewer : null, () => false)
            };
            var review = new HilFailureReviewView { DataContext = vm, FontSize = 13 };
            review.Background = (Brush)review.FindResource("Surface");
            var window = new Window { Content = review, Width = 816, Height = 540, WindowStyle = WindowStyle.None,
                Left = -32000, Top = -32000, ShowInTaskbar = false, ShowActivated = false };
            try
            {
                AppShellDockShellTests.ShowShell(shell);
                var log = HilTraceNavigationTests.WriteLog(folder.FullName,
                    string.Join("\n", Enumerable.Range(0, 150).Select(i =>
                        FormattableString.Invariant($"0.{i * 100:D6} 02 100x 2 {i % 30:X2}0A fd"))) +
                    "\n0.023456 02 100x 2 200A fd\n0.024000 02 100x 2 240A fd");
                File.WriteAllText(FileIn("drive.dbc"), HilTraceNavigationTests.DbcText);
                var request = new HilRunRequest(FileIn("drive.dbc"), "motor.suite.json", Mode: HilMode.Hardware,
                    CaptureCaseLogs: true, HardwareChannels: [new ChannelConfig("bus-b", "0x52", null, true)]);
                var run = new HilRunHistoryDto(DateTime.UtcNow, request.SuitePath, "Hardware", false, 1,
                    0, 1, 0, 120, false, null, null, folder.FullName);
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(request.DbcPath!)));
                var detail = HilRunDetail.Capture(request, HilFailureReviewTests.RunResult(false),
                    new("verified", null, [new(0x52, request.DbcPath!, hash)]), new Dictionary<int, HilCaseLog> { [0] = log });
                vm.ReviewHistoryCommand.Execute(store.AppendWithDetail(run, detail));
                window.Show();
                AppShellDockShellTests.Pump();
                review.LocateFrame.IsEnabled.Should().BeFalse();
                review.FailureFrames.SelectedIndex = 0;
                AppShellDockShellTests.Pump();
                review.LocateFrame.IsEnabled.Should().BeTrue();
                review.LocateFrame.Command.Execute(null);
                var task = vm.Review!.LocateFrameCommand.ExecutionTask!;
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (!task.IsCompleted && DateTime.UtcNow < deadline) AppShellDockShellTests.Pump();
                AppShellDockShellTests.Pump();
                task.IsCompletedSuccessfully.Should().BeTrue();
                vm.Review.TraceHint.Should().Contain("已定位");
                var trace = (TraceViewerView)shell.DockHost!.GetView("traceviewer");
                trace.RawFrameGrid.SelectedIndex.Should().Be(150);
                trace.RawFrameGrid.ItemContainerGenerator.ContainerFromIndex(150).Should().NotBeNull();
                trace.RawFrameGrid.ActualWidth.Should().BeGreaterThan(400);
                trace.RawFrameGrid.ItemContainerGenerator.ContainerFromIndex(149).Should().NotBeNull();
                trace.RawFrameGrid.ItemContainerGenerator.ContainerFromIndex(151).Should().NotBeNull();
                trace.RawSignalChoice.SelectedItem.Should().Be("Speed");
                var plot = Find<Button>(trace).Single(b => Equals(b.Content, "显示曲线"));
                plot.IsEnabled.Should().BeTrue();
                plot.Command.Execute(null);
                AppShellDockShellTests.Pump();
                ((TraceViewerViewModel)trace.DataContext).ChartViewModel.Series.Should().ContainSingle();
                runner.ReceivedCalls().Should().BeEmpty();
                var expand = Find<CheckBox>(trace).Single(c => Equals(c.Content, "展开帧详情"));
                expand.IsChecked.Should().BeFalse();
                expand.IsChecked = true;
                AppShellDockShellTests.Pump();
                Find<TextBlock>(trace.RawFrameGrid).Should().Contain(t =>
                    t.IsVisible && t.TextWrapping == TextWrapping.Wrap && t.Text.Contains("Speed=32"));
            }
            finally
            {
                window.Close();
                shell.Close();
                registry.DisposeAllSources();
                folder.Delete(true);
            }
        });
    }

    [Fact]
    public void Trend_timeline_filters_by_state_and_navigates_to_a_previous_occurrence()
    {
        WorkspaceFileOffscreenTests.RunSta(() =>
        {
            using var fixture = new HilFailureTrendsTests();
            for (int i = 0; i < 8; i++)
            {
                var n = i;
                fixture.Add(false, edit: c =>
                {
                    HilReviewStep Step(string name, int index, bool pass) => c.Steps[^1] with
                    {
                        Label = name, Index = index, Path = $"{index}.0",
                        Status = pass ? StepStatus.Passed : StepStatus.Failed, Actual = pass ? "100" : $"{80 + n}",
                        Message = pass ? null : "断言未满足"
                    };
                    return c with { Steps = [Step("电机转速", 1, n < 4), Step("扭矩反馈", 2, n != 7),
                        Step("母线电压", 3, n % 2 == 0), Step("冷却水温", 4, n > 3)] };
                });
            }
            using var host = fixture.Host();
            var view = new HilFailureTrendsView { DataContext = host, FontSize = 13 };
            view.Background = (Brush)view.FindResource("Surface");
            var window = new Window { Content = view, Width = 816, Height = 540, WindowStyle = WindowStyle.None,
                Left = -32000, Top = -32000, ShowInTaskbar = false, ShowActivated = false };
            try
            {
                window.Show();
                WaitFor(host.ShowTrendsCommand.ExecuteAsync(null));
                view.Faults.Items.Count.Should().Be(4);
                view.Faults.ActualHeight.Should().BeGreaterThan(180);
                view.Timeline.Items.Count.Should().Be(8);
                view.Timeline.SelectedIndex.Should().Be(7);
                view.StatusFilter.SelectedIndex = 3;
                WorkspaceFileOffscreenTests.PumpForTest();
                view.Faults.Items.Count.Should().Be(1);
                host.Trends!.SelectedRow!.Status.Should().Be("间歇性");
                view.SearchBox.Text = "无匹配项";
                WorkspaceFileOffscreenTests.PumpForTest();
                view.Faults.Items.Count.Should().Be(0);
                view.ReviewPoint.IsVisible.Should().BeFalse();
                view.SearchBox.Text = "母线";
                WorkspaceFileOffscreenTests.PumpForTest();
                view.Faults.Items.Count.Should().Be(1);
                view.FirstFailure.Command.Execute(view.FirstFailure.CommandParameter);
                WorkspaceFileOffscreenTests.PumpForTest();
                view.Timeline.SelectedIndex.Should().Be(1);
                view.PointDetail.Text.Should().Contain("实际 81");
                view.ReviewPoint.Command.Execute(view.ReviewPoint.CommandParameter);
                host.Review!.Selected!.Title.Should().Contain("母线电压");
                host.Review.Selected.Actual.Should().Be("81");
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Wave_panel_compares_the_selected_frame_and_returns_without_losing_the_selection(bool timed)
    {
        WorkspaceFileOffscreenTests.RunSta(() =>
        {
            using var fixture = new HilWaveComparisonTests();
            using var host = fixture.OpenReview(timings: timed ? HilWaveComparisonTests.Timings : null);
            var view = new HilFailureReviewView { DataContext = host, FontSize = 13 };
            view.Background = (Brush)view.FindResource("Surface");
            var window = new Window { Content = view, Width = 816, Height = 540, WindowStyle = WindowStyle.None,
                Left = -32000, Top = -32000, ShowInTaskbar = false, ShowActivated = false };
            try
            {
                window.Show();
                WorkspaceFileOffscreenTests.PumpForTest();
                view.CompareWaves.IsEnabled.Should().BeFalse();
                view.FailureFrames.SelectedIndex = 0;
                WorkspaceFileOffscreenTests.PumpForTest();
                view.CompareWaves.IsEnabled.Should().BeTrue();
                view.CompareWaves.Command.Execute(null);
                var review = host.Review!;
                WaitFor(review.CompareWavesCommand.ExecutionTask!);
                var waves = review.WaveComparison!;
                var plot = Find<HilWavePlot>(view).Single();
                plot.Chart.Should().NotBeNull(waves.Status);
                plot.Chart!.Result.Differences.Should().HaveCount(2);
                plot.ActualHeight.Should().BeGreaterThan(160);
                view.FailureFrames.IsVisible.Should().BeFalse();
                view.WaveSignal.SelectedItem.Should().Be("Speed");
                view.WaveAlignment.SelectedIndex.Should().Be(timed ? 2 : 0);
                ((ComboBoxItem)view.WaveAlignment.Items[2]).IsEnabled.Should().Be(timed);
                var chart = plot.Chart;
                var span = chart.Result.Differences[0];
                var t = (span.StartUs + span.EndUs) / 2.0;
                var area = plot.PlotArea;
                var x = area.Left + (t - chart.LeftUs) / (chart.RightUs - chart.LeftUs) * area.Width;
                plot.SelectDifferenceAt(new Point(x, area.Top + 10)).Should().BeTrue();
                WorkspaceFileOffscreenTests.PumpForTest();
                view.LocateFailedSample.IsEnabled.Should().BeTrue();
                view.LocatePassedSample.IsEnabled.Should().BeTrue();
                view.LocateFailedSample.Content.Should().Be("定位失败 ASC · 11 ms");
                waves.FocusText.Should().StartWith("1/2");
                Find<Button>(view).Single(b => b.Command == waves.NextDifferenceCommand).Command.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                waves.FocusText.Should().StartWith("2/2");
                view.WaveTolerance.Text = "12";
                WorkspaceFileOffscreenTests.PumpForTest();
                plot.Chart.Should().BeNull();
                view.LocateFailedSample.IsVisible.Should().BeFalse();
                Find<Button>(view).Single(b => b.Command == waves.ApplyCommand).Command.Execute(null);
                WaitFor(waves.ApplyCommand.ExecutionTask!);
                plot.Chart!.Result.Differences.Should().BeEmpty();
                view.WaveSignal.SelectedItem = "State";
                view.WaveAlignment.SelectedIndex = 1;
                view.WaveOffset.Text = "-1.234";
                WorkspaceFileOffscreenTests.PumpForTest();
                view.WaveTolerance.Text.Should().Be("0");
                Find<Button>(view).Single(b => b.Command == waves.ApplyCommand).Command.Execute(null);
                WaitFor(waves.ApplyCommand.ExecutionTask!);
                plot.Chart!.Result.BaselineShiftUs.Should().Be(4766);
                plot.Chart.Result.MaxDelta.Should().Be(0);
                Find<Button>(view).Single(b => b.Command == review.CloseWavesCommand).Command.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                view.WavePanel.IsVisible.Should().BeFalse();
                view.FailureFrames.IsVisible.Should().BeTrue();
                view.FailureFrames.SelectedIndex.Should().Be(0);
                view.LocateFrame.IsEnabled.Should().BeTrue();
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Evidence_toolbar_saves_and_reopens_the_same_interval_read_only_at_compact_width()
    {
        WorkspaceFileOffscreenTests.RunSta(() =>
        {
            var folder = Directory.CreateTempSubdirectory("peakcan-package-view-");
            var path = Path.Combine(folder.FullName, "evidence.zip");
            var dialogs = Substitute.For<IFileDialogService>();
            dialogs.ShowSaveDialog(HilEvidenceFile.Filter, ".zip", null).Returns(path);
            dialogs.ShowOpenDialog(HilEvidenceFile.Filter).Returns(path);
            using var fixture = new HilWaveComparisonTests();
            using var host = fixture.OpenReview(timings: HilWaveComparisonTests.Timings, dialogs: dialogs);
            var view = new HilFailureReviewView { DataContext = host, FontSize = 13 };
            view.Background = (Brush)view.FindResource("Surface");
            var window = new Window { Content = view, Width = 816, Height = 540, WindowStyle = WindowStyle.None,
                Left = -32000, Top = -32000, ShowInTaskbar = false, ShowActivated = false };
            try
            {
                window.Show();
                WorkspaceFileOffscreenTests.PumpForTest();
                view.FailureFrames.SelectedIndex = 0;
                WorkspaceFileOffscreenTests.PumpForTest();
                view.CompareWaves.Command.Execute(null);
                WaitFor(host.Review!.CompareWavesCommand.ExecutionTask!);
                host.Review.WaveComparison!.NextDifferenceCommand.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                view.SaveEvidence.IsEnabled.Should().BeTrue();
                view.SaveEvidenceHtml.IsEnabled.Should().BeTrue();
                view.IncludeFrameData.IsChecked.Should().BeFalse();
                view.SaveEvidence.Command.Execute(view.SaveEvidence.CommandParameter);
                WaitFor(host.SaveEvidenceCommand.ExecutionTask!);
                File.Exists(path).Should().BeTrue(host.EvidenceStatus);
                host.CloseReviewCommand.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                WaitFor(host.OpenEvidenceCommand.ExecuteAsync(null));
                host.Review.Should().NotBeNull(host.EvidenceStatus);
                view.SaveEvidence.IsVisible.Should().BeFalse();
                view.OfflineSummary.Text.Should().Contain("HEX 已隐藏");
                view.OfflineSummary.ToolTip.ToString().Should().Contain("bus-b");
                view.WaveSignal.IsVisible.Should().BeFalse();
                view.OfflineWaveSettings.Text.Should().Contain("Speed").And.Contain("步骤起点");
                view.LocateFailedSample.IsVisible.Should().BeFalse();
                host.Review!.WaveComparison!.FocusText.Should().StartWith("1/2");
                var plot = Find<HilWavePlot>(view).Single();
                plot.ActualHeight.Should().BeGreaterThan(160);
                host.Review.CloseWavesCommand.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                view.FailureFrames.SelectedIndex.Should().Be(0);
                view.CompareWaves.IsEnabled.Should().BeTrue();
                view.LocateFrame.IsVisible.Should().BeFalse();
            }
            finally
            {
                window.Close();
                folder.Delete(true);
            }
        });
    }

    [Fact]
    public void Version_comparison_locks_baseline_and_invalidates_a_stale_report_when_settings_change()
    {
        WorkspaceFileOffscreenTests.RunSta(() =>
        {
            using var fixture = new HilFailureTrendsTests();
            HilReviewCase Case(HilReviewCase c, bool latest)
            {
                HilReviewStep Step(int i, string label, bool pass, string value, int ms) => c.Steps[^1] with
                {
                    Label = label, Status = pass ? StepStatus.Passed : StepStatus.Failed,
                    Index = i, Path = $"{i}.0", Iteration = null, ElapsedMs = ms, Actual = value
                };
                return c with { Steps = [
                    Step(1, "电机转速", !latest, latest ? "83" : "100", latest ? 42 : 32),
                    Step(2, "扭矩反馈", true, "100", latest ? 85 : 50),
                    Step(3, "母线电压", false, "92", 48),
                    Step(4, "温度反馈", latest, latest ? "100" : "77", 25),
                    Step(5, "目标转速", true, "100", 22)] };
            }
            fixture.Add(false, new string('A', 64), edit: c => Case(c, false));
            fixture.Add(false, new string('A', 64), edit: c => Case(c, true));
            using var host = fixture.Host();
            var view = new HilRegressionView { DataContext = host, FontSize = 13 };
            view.Background = (Brush)view.FindResource("Surface");
            var window = new Window { Content = view, Width = 816, Height = 540, WindowStyle = WindowStyle.None,
                Left = -32000, Top = -32000, ShowInTaskbar = false, ShowActivated = false };
            try
            {
                window.Show();
                WaitFor(host.ShowRegressionCommand.ExecuteAsync(null));
                var panel = host.Regression!;
                view.BaselineVersionBox.Text = "ECU 1.5.0";
                view.LockBaseline.Command.Execute(null);
                WaitFor(panel.ToggleLockCommand.ExecutionTask!);
                view.BaselineRun.IsEnabled.Should().BeFalse(panel.Notice);
                view.BaselineVersionBox.IsReadOnly.Should().BeTrue();
                view.TargetVersionBox.Text = "ECU 1.6.0";
                view.Compare.Command.Execute(null);
                WaitFor(panel.CompareCommand.ExecutionTask!);
                view.Results.Items.Count.Should().Be(4, panel.Notice);
                view.Results.ActualHeight.Should().BeGreaterThan(180);
                view.SaveReport.IsEnabled.Should().BeTrue();
                view.Track.IsEnabled.Should().BeTrue();
                view.Track.Command.Execute(view.Track.CommandParameter);
                WaitFor(host.ShowIssuesCommand.ExecutionTask!);
                host.Issues!.Preview!.Rows.Should().HaveCount(3);
                host.Issues.CancelBatchCommand.Execute(null);
                host.Issues.BackCommand.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                view.PercentBox.Text = "90";
                WorkspaceFileOffscreenTests.PumpForTest();
                view.SaveReport.IsEnabled.Should().BeFalse();
                view.Track.IsEnabled.Should().BeFalse();
                view.Results.Items.Count.Should().Be(0);
                WaitFor(panel.CompareCommand.ExecuteAsync(null));
                view.Results.Items.Count.Should().Be(3);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Choosing_rounds_opens_stability_and_shows_intermittent_failures_and_sustained_slowdowns()
    {
        WorkspaceFileOffscreenTests.RunSta(() =>
        {
            using var fixture = new HilStabilityViewModelTests();
            using var host = fixture.Host();
            var next = 0;
            fixture.Runner.RunAsync(Arg.Any<HilRunRequest>(), Arg.Any<IProgress<TestProgress>>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    var round = next++;
                    var failed = round == 7;
                    var run = HilFailureReviewTests.RunResult(!failed);
                    var sample = run.CaseResults.Single();
                    StepResult Step(int index, string name, int ms, bool fail = false) => sample.StepResults[^1] with
                    {
                        Label = name, StepIndex = index, Path = $"1.{index}", Iteration = null, ElapsedMs = ms,
                        ActualValue = fail ? "80" : "100",
                        Status = fail ? StepStatus.Failed : StepStatus.Passed
                    };
                    var slower = round >= 5 && round != 8;
                    return Task.FromResult(run with
                    {
                        ElapsedMs = round < 5 ? 150 : 181 + round,
                        CaseResults = [sample with { StepResults = [
                            Step(1, "转速响应", failed ? 2000 : 32 + round % 4, failed),
                            Step(2, "扭矩反馈", slower ? 80 + round : 50),
                            Step(3, "母线电压", round == 9 ? 95 : 43),
                            Step(4, "温度采样", 24 + round % 2)] }]
                    });
                });
            fixture.Dialogs.ShowSaveDialog(Arg.Any<string>(), ".json", Arg.Any<string?>()).Returns(fixture.Baseline);
            fixture.Dialogs.ShowOpenDialog(Arg.Any<string>()).Returns(fixture.Baseline);
            var resources = Application.Current!.Resources;
            resources["EmptyStringToVisibilityConverter"] = new PeakCan.Host.App.Composition.Converters.EmptyStringToVisibilityConverter();
            resources["BoolToVis"] = new PeakCan.Host.App.Composition.Converters.BooleanToVisibilityConverter();
            var view = new HilView { DataContext = host, FontSize = 13 };
            view.Background = (Brush)view.FindResource("Surface");
            view.Resources["DataGridRowHeight"] = 22d;
            view.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"/{typeof(HilView).Assembly.GetName().Name};component/Themes/Workbench.xaml", UriKind.Relative)
            });
            var window = new Window { Content = view, Width = 1000, Height = 722, WindowStyle = WindowStyle.None,
                Left = -32000, Top = -32000, ShowInTaskbar = false, ShowActivated = false };
            try
            {
                window.Show();
                WorkspaceFileOffscreenTests.PumpForTest();
                view.RunRounds.SelectedItem = 5;
                host.RoundCount.Should().Be(5);
                WaitFor(host.RunCommand.ExecuteAsync(null));
                view.StabilityView.IsVisible.Should().BeTrue(host.StatusMessage);
                view.StabilityView.SaveBatch.IsEnabled.Should().BeTrue();
                WaitFor(host.Stability.SaveCommand.ExecuteAsync(null));
                host.SoftwareVersion = "ECU 1.6.0";
                WaitFor(host.RunCommand.ExecuteAsync(null));
                view.StabilityView.CompareBatch.Command.Execute(null);
                WaitFor(host.Stability.CompareCommand.ExecutionTask!);
                var grid = view.StabilityView.Metrics;
                grid.Items.Count.Should().Be(4);
                grid.ActualHeight.Should().BeGreaterThan(180);
                host.Stability.Rows.Select(r => r.Status).Should().BeEquivalentTo("偶发失败", "耗时波动", "持续退化", "通过");
                host.Stability.Rows.Single(r => r.Status == "持续退化").Slower.Should().Be("4/5");
                host.Stability.Rows.Single(r => r.Status == "偶发失败").Failures.Should().Be("1/5 · 20%");

                var action = Find<Button>(grid).Single(b => b.Command == host.Stability.InspectCommand &&
                    b.CommandParameter is HilStabilityRowViewModel { Status: "偶发失败" });
                action.Command.Execute(action.CommandParameter);
                WorkspaceFileOffscreenTests.PumpForTest();
                var rounds = view.RoundView;
                rounds.IsVisible.Should().BeTrue();
                rounds.RoundGrid.Items.Count.Should().Be(10);
                rounds.RoundGrid.SelectedIndex.Should().Be(2);
                rounds.ReferencePicker.Items.Count.Should().Be(7);
                rounds.ReferencePicker.SelectedIndex.Should().Be(0);
                rounds.ReviewRound.IsEnabled.Should().BeTrue();
                window.Width = 816;
                window.Height = 540;
                WorkspaceFileOffscreenTests.PumpForTest();
                rounds.RoundGrid.ActualHeight.Should().BeGreaterThan(260);
                rounds.RoundGrid.Columns.Sum(c => c.ActualWidth).Should().BeLessThanOrEqualTo(rounds.RoundGrid.ActualWidth);
                rounds.ReferencePicker.SelectedIndex = 2;
                rounds.ReviewRound.Command.Execute(null);
                WaitFor(host.Stability.Rounds!.ReviewCommand.ExecutionTask!);
                view.FailureReview.IsVisible.Should().BeTrue(host.Stability.Rounds.Hint);
                rounds.IsVisible.Should().BeFalse();
                host.Review!.Baseline.Should().Contain("基线第 5 轮");
                host.Review.Selected!.Title.Should().Contain("转速响应");
                view.FailureReview.FailureFrames.Items.Count.Should().Be(1);
                Find<Button>(view.FailureReview).Single(b => Equals(b.Content, "返回轮次")).Command.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                rounds.RoundGrid.SelectedIndex.Should().Be(2);
                rounds.ReferencePicker.SelectedIndex.Should().Be(2);
                rounds.Back.Command.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                view.StabilityView.IsVisible.Should().BeTrue();
                host.Stability.InspectCommand.Execute(host.Stability.Rows.Single(r => r.Status == "持续退化"));
                WorkspaceFileOffscreenTests.PumpForTest();
                rounds.RoundGrid.SelectedIndex.Should().Be(0);
                rounds.ReviewRound.IsEnabled.Should().BeFalse();
                rounds.NextIssue.Command.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                rounds.RoundGrid.SelectedIndex.Should().Be(1);
                next.Should().Be(10);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Timing_panel_drills_into_a_passed_step_and_returns_to_the_selected_round()
    {
        WorkspaceFileOffscreenTests.RunSta(() =>
        {
            using var fixture = new HilTimingReviewTests();
            using var host = fixture.Open();
            var view = new HilStabilityRoundsView { DataContext = host.Stability, FontSize = 13 };
            view.Background = (Brush)view.FindResource("Surface");
            view.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"/{typeof(HilView).Assembly.GetName().Name};component/Themes/Workbench.xaml", UriKind.Relative)
            });
            var window = new Window { Content = view, Width = 816, Height = 540, WindowStyle = WindowStyle.None,
                Left = -32000, Top = -32000, ShowInTaskbar = false, ShowActivated = false };
            try
            {
                window.Show();
                WorkspaceFileOffscreenTests.PumpForTest();
                var panel = host.Stability.Rounds!;
                view.ReviewRound.Content.Should().Be("分析耗时");
                view.ReviewRound.IsEnabled.Should().BeTrue();
                view.ReviewRound.Command.Execute(null);
                WaitFor(panel.ReviewCommand.ExecutionTask!);
                var timing = view.TimingView;
                timing.IsVisible.Should().BeTrue(panel.Hint);
                timing.TimingGrid.Items.Count.Should().Be(3);
                timing.FrameGrid.Items.Count.Should().Be(7);
                timing.FrameGrid.ActualHeight.Should().BeGreaterThan(105);
                timing.FrameGrid.Columns.Sum(c => c.ActualWidth).Should().BeLessThanOrEqualTo(timing.FrameGrid.ActualWidth);
                timing.LocateFrame.IsEnabled.Should().BeTrue();
                timing.MessagePicker.SelectedIndex = 1;
                WorkspaceFileOffscreenTests.PumpForTest();
                timing.ResponseFrame.Command.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                timing.MessagePicker.SelectedIndex.Should().Be(0);
                panel.Timing!.SelectedFrame!.Data.Should().Be("20 0A");
                timing.CompareSignals.IsEnabled.Should().BeTrue();
                timing.CompareSignals.Command.Execute(null);
                WaitFor(panel.Timing.OpenSignalsCommand.ExecutionTask!);
                timing.SignalPlot.IsVisible.Should().BeTrue(panel.Timing.Navigation);
                timing.SignalPlot.Chart.Should().NotBeNull(panel.Timing.SignalStatus);
                timing.SignalPlot.ActualHeight.Should().BeGreaterThan(145);
                var plot = timing.SignalPlot;
                var chart = plot.Chart!;
                var interval = chart.Result.Differences.Single();
                var midpoint = (interval.StartUs + interval.EndUs) / 2.0;
                var x = plot.PlotArea.Left + (midpoint - chart.LeftUs) / (chart.RightUs - chart.LeftUs) * plot.PlotArea.Width;
                plot.SelectDifferenceAt(new Point(x, plot.PlotArea.Top + 10)).Should().BeTrue();
                WorkspaceFileOffscreenTests.PumpForTest();
                timing.FrameGrid.IsVisible.Should().BeTrue();
                panel.Timing.SelectedFrame!.Data.Should().Be("12 0A");
                timing.Back.Command.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                view.RoundGrid.IsVisible.Should().BeTrue();
                view.RoundGrid.SelectedIndex.Should().Be(1);
                view.ReferencePicker.SelectedIndex.Should().Be(0);
                panel.Timing.Should().BeNull();
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Timing_panel_exports_current_wave_and_imports_into_history_without_local_trace_actions()
    {
        WorkspaceFileOffscreenTests.RunSta(() =>
        {
            using var export = new HilTimingEvidenceTests();
            using var fixture = new HilTimingReviewTests();
            using var host = fixture.Open(dialogs: export.Dialogs);
            using var receiver = export.Receiver();
            var resources = Application.Current!.Resources;
            resources["EmptyStringToVisibilityConverter"] = new PeakCan.Host.App.Composition.Converters.EmptyStringToVisibilityConverter();
            resources["BoolToVis"] = new PeakCan.Host.App.Composition.Converters.BooleanToVisibilityConverter();
            var view = new HilView { DataContext = host, FontSize = 13 };
            view.Background = (Brush)view.FindResource("Surface");
            view.Resources["DataGridRowHeight"] = 22d;
            view.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"/{typeof(HilView).Assembly.GetName().Name};component/Themes/Workbench.xaml", UriKind.Relative)
            });
            var window = new Window { Content = view, Width = 816, Height = 540, WindowStyle = WindowStyle.None,
                Left = -32000, Top = -32000, ShowInTaskbar = false, ShowActivated = false };
            try
            {
                window.Show();
                WorkspaceFileOffscreenTests.PumpForTest();
                var panel = host.Stability.Rounds!;
                WaitFor(panel.ReviewCommand.ExecuteAsync(null));
                var local = view.RoundView.TimingView;
                local.SaveHex.IsChecked.Should().BeFalse();
                local.SavePackage.IsEnabled.Should().BeTrue();
                local.SaveReport.IsEnabled.Should().BeTrue();
                WaitFor(panel.Timing!.OpenSignalsCommand.ExecuteAsync(null));
                local.SavePackage.Command.Execute(local.SavePackage.CommandParameter);
                WaitFor(panel.Timing.SaveEvidenceCommand.ExecutionTask!);
                File.Exists(export.Package).Should().BeTrue(panel.Timing.ExportStatus);

                view.DataContext = receiver;
                WorkspaceFileOffscreenTests.PumpForTest();
                var tabs = Find<TabControl>(view).First();
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => Equals(t.Header, "历史"));
                WorkspaceFileOffscreenTests.PumpForTest();
                view.OpenEvidence.Command.Execute(null);
                WaitFor(receiver.OpenEvidenceCommand.ExecutionTask!);
                var offline = view.OfflineTiming;
                offline.IsVisible.Should().BeTrue(receiver.EvidenceStatus);
                offline.Back.Content.Should().Be("返回 HIL");
                offline.SavePackage.IsVisible.Should().BeFalse();
                offline.SavedSignal.Text.Should().Be("Speed");
                offline.SignalPlot.IsVisible.Should().BeTrue();
                offline.SignalPlot.ActualHeight.Should().BeGreaterThan(145);
                receiver.Timing!.LocateDifferenceCommand.Execute(0);
                WorkspaceFileOffscreenTests.PumpForTest();
                offline.FrameGrid.IsVisible.Should().BeTrue();
                offline.FrameGrid.SelectedItem.Should().BeSameAs(receiver.Timing.SelectedFrame);
                offline.LocateFrame.IsVisible.Should().BeFalse();
                offline.CompareSignals.IsEnabled.Should().BeTrue();
                offline.Back.Command.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                view.OpenEvidence.IsVisible.Should().BeTrue();
                view.OpenEvidence.IsEnabled.Should().BeTrue();
                view.OfflineTiming.IsVisible.Should().BeFalse();
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Batch_diagnosis_filters_reports_and_returns_from_the_matching_gap_to_the_same_filter()
    {
        WorkspaceFileOffscreenTests.RunSta(() =>
        {
            using var fixture = new HilBatchDiagnosisTests();
            using var host = fixture.Host();
            var resources = Application.Current!.Resources;
            resources["EmptyStringToVisibilityConverter"] = new PeakCan.Host.App.Composition.Converters.EmptyStringToVisibilityConverter();
            resources["BoolToVis"] = new PeakCan.Host.App.Composition.Converters.BooleanToVisibilityConverter();
            var view = new HilView { DataContext = host, FontSize = 13 };
            view.Background = (Brush)view.FindResource("Surface");
            view.Resources["DataGridRowHeight"] = 22d;
            view.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"/{typeof(HilView).Assembly.GetName().Name};component/Themes/Workbench.xaml", UriKind.Relative)
            });
            var window = new Window { Content = view, Width = 816, Height = 540, WindowStyle = WindowStyle.None,
                Left = -32000, Top = -32000, ShowInTaskbar = false, ShowActivated = false };
            try
            {
                window.Show();
                WorkspaceFileOffscreenTests.PumpForTest();
                var panel = host.Stability;
                var tabs = Find<TabControl>(view).First();
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => Equals(t.Header, "稳定性"));
                WorkspaceFileOffscreenTests.PumpForTest();
                view.StabilityView.Track.IsEnabled.Should().BeTrue();
                view.StabilityView.Track.Command.Execute(view.StabilityView.Track.CommandParameter);
                WaitFor(host.ShowIssuesCommand.ExecutionTask!);
                view.IssueView.BatchView.IsVisible.Should().BeTrue(host.Issues!.Notice);
                view.IssueView.BatchView.List.Items.Count.Should().Be(2);
                view.IssueView.BatchView.Cancel.Command.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                view.IssueView.Back.Command.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                view.StabilityView.Diagnose.IsVisible.Should().BeTrue();
                view.StabilityView.Diagnose.Command.Execute(null);
                WaitFor(panel.DiagnoseCommand.ExecutionTask!);
                var diagnosis = view.DiagnosisView;
                diagnosis.IsVisible.Should().BeTrue(panel.Feedback);
                diagnosis.Findings.Items.Count.Should().Be(3);
                diagnosis.Findings.ActualHeight.Should().BeGreaterThan(165);
                diagnosis.Findings.Columns.Sum(c => c.ActualWidth).Should().BeLessThanOrEqualTo(diagnosis.Findings.ActualWidth);
                diagnosis.ExportHtml.Command.Execute(diagnosis.ExportHtml.CommandParameter);
                WaitFor(panel.Diagnosis!.ExportCommand.ExecutionTask!);
                diagnosis.ExportZip.Command.Execute(diagnosis.ExportZip.CommandParameter);
                WaitFor(panel.Diagnosis.ExportCommand.ExecutionTask!);
                File.Exists(fixture.Report).Should().BeTrue(panel.Diagnosis.Feedback);
                File.Exists(fixture.Archive).Should().BeTrue(panel.Diagnosis.Feedback);
                diagnosis.Filter.SelectedIndex = 3;
                WorkspaceFileOffscreenTests.PumpForTest();
                diagnosis.Findings.Items.Count.Should().Be(1);
                var open = Find<Button>(diagnosis.Findings).Single(b => b.Command == panel.Diagnosis.InspectCommand);
                open.Command.Execute(open.CommandParameter);
                WorkspaceFileOffscreenTests.PumpForTest();
                view.RoundView.IsVisible.Should().BeTrue();
                diagnosis.IsVisible.Should().BeFalse();
                panel.Rounds!.Selected!.Number.Should().Be(3);
                view.RoundView.Back.Content.Should().Be("返回批量诊断");
                view.RoundView.ReviewRound.Command.Execute(null);
                WaitFor(panel.Rounds.ReviewCommand.ExecutionTask!);
                panel.Rounds.Timing!.SelectedFrame!.Interval.Should().Be("45");
                view.RoundView.TimingView.Back.Command.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                view.RoundView.Back.Command.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                diagnosis.Filter.SelectedIndex.Should().Be(3);
                diagnosis.IsVisible.Should().BeTrue();
                diagnosis.Back.Command.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                view.StabilityView.IsVisible.Should().BeTrue();
                panel.Diagnosis.Should().BeNull();
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Ci_report_opens_the_hit_and_returns_to_the_same_list(bool package, bool local)
    {
        WorkspaceFileOffscreenTests.RunSta(() =>
        {
            using var fixture = new HilCiReviewTests();
            using var host = fixture.Host(local: local);
            if (package) WaitFor(fixture.WritePackageAsync());
            var resources = Application.Current!.Resources;
            resources["EmptyStringToVisibilityConverter"] = new PeakCan.Host.App.Composition.Converters.EmptyStringToVisibilityConverter();
            resources["BoolToVis"] = new PeakCan.Host.App.Composition.Converters.BooleanToVisibilityConverter();
            var view = new HilView { DataContext = host, FontSize = 13 };
            view.Background = (Brush)view.FindResource("Surface");
            view.Resources["DataGridRowHeight"] = 22d;
            view.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"/{typeof(HilView).Assembly.GetName().Name};component/Themes/Workbench.xaml", UriKind.Relative)
            });
            var window = new Window { Content = view, Width = 816, Height = 540, WindowStyle = WindowStyle.None,
                Left = -32000, Top = -32000, ShowInTaskbar = false, ShowActivated = false };
            try
            {
                window.Show();
                WorkspaceFileOffscreenTests.PumpForTest();
                var tabs = Find<TabControl>(view).First();
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t => Equals(t.Header, "历史"));
                WorkspaceFileOffscreenTests.PumpForTest();
                view.OpenCi.IsVisible.Should().BeTrue();
                view.OpenCi.Command.Execute(null);
                WaitFor(host.OpenCiCommand.ExecutionTask!);
                var panel = host.Ci!;
                panel.Should().NotBeNull(host.EvidenceStatus);
                var ci = view.CiView;
                ci.IsVisible.Should().BeTrue();
                ci.Findings.Items.Count.Should().Be(2);
                ci.Findings.ActualHeight.Should().BeGreaterThan(140);
                ci.Findings.Columns.Sum(c => c.ActualWidth).Should().BeLessThanOrEqualTo(ci.Findings.ActualWidth);
                ci.LinkTarget.IsVisible.Should().Be(!package);
                ci.ReviewHit.IsEnabled.Should().Be(package);
                if (!package)
                {
                    ci.LinkTarget.Command.Execute(null);
                    WaitFor(panel.LinkCommand.ExecutionTask!);
                }
                ci.Round.SelectedIndex = 1;
                WorkspaceFileOffscreenTests.PumpForTest();
                ci.ReviewHit.IsEnabled.Should().BeTrue(panel.Notice);
                ci.ReviewHit.Command.Execute(null);
                WaitFor(panel.ReviewCommand.ExecutionTask!);
                view.FailureReview.IsVisible.Should().BeTrue(panel.Notice);
                ci.IsVisible.Should().BeFalse();
                host.Review!.IsOffline.Should().Be(package);
                if (!package) host.Review.Selected!.Reason.Should().Be("send failed");
                host.CloseReviewCommand.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                ci.Round.SelectedIndex.Should().Be(1);
                if (local)
                {
                    ci.Track.IsEnabled.Should().BeTrue();
                    ci.Track.Command.Execute(null);
                    WaitFor(host.ShowIssuesCommand.ExecutionTask!);
                    var issues = host.Issues!;
                    var page = view.IssueView;
                    page.IsVisible.Should().BeTrue();
                    ci.IsVisible.Should().BeFalse();
                    page.List.Items.Count.Should().Be(1);
                    page.List.ActualWidth.Should().BeGreaterThan(280);
                    page.Note.IsVisible.Should().BeTrue();
                    page.State.SelectedIndex = 2;
                    page.Known.IsChecked = true;
                    page.Note.Text = "检查泵电源";
                    WorkspaceFileOffscreenTests.PumpForTest();
                    page.Back.IsEnabled.Should().BeFalse();
                    page.Save.IsEnabled.Should().BeTrue();
                    page.Save.Command.Execute(null);
                    WaitFor(issues.SaveCommand.ExecutionTask!);
                    page.Checks.Items.Count.Should().Be(1);
                    page.Back.IsEnabled.Should().BeTrue(issues.Notice);
                    page.Back.Command.Execute(null);
                    WorkspaceFileOffscreenTests.PumpForTest();
                    ci.Round.SelectedIndex.Should().Be(1);
                    ci.IsVisible.Should().BeTrue();

                    ci.Batch.Command.Execute(ci.Batch.CommandParameter);
                    WaitFor(host.ShowIssuesCommand.ExecutionTask!);
                    var batch = page.BatchView;
                    var pageVm = host.Issues!;
                    batch.IsVisible.Should().BeTrue(pageVm.Notice);
                    page.Note.IsVisible.Should().BeFalse();
                    batch.List.Items.Count.Should().Be(2);
                    batch.Supplement.IsVisible.Should().Be(package);
                    batch.List.ActualHeight.Should().BeGreaterThan(145);
                    batch.List.Columns.Sum(c => c.ActualWidth).Should().BeLessThanOrEqualTo(batch.List.ActualWidth);
                    batch.Apply.IsEnabled.Should().BeFalse();
                    var checks = Find<CheckBox>(batch.List).ToArray();
                    checks.Should().HaveCount(2);
                    checks.Single(c => c.IsEnabled).IsChecked = true;
                    WorkspaceFileOffscreenTests.PumpForTest();
                    batch.Apply.IsEnabled.Should().BeTrue();
                    batch.Search.Text = "等待";
                    WorkspaceFileOffscreenTests.PumpForTest();
                    batch.Selection.Text.Should().Contain("筛选外 1 项");
                    batch.Apply.Command.Execute(null);
                    WaitFor(pageVm.ApplyBatchCommand.ExecutionTask!);
                    batch.IsVisible.Should().BeFalse(pageVm.Notice);
                    page.List.Items.Count.Should().Be(2);
                    page.UndoBatch.IsVisible.Should().BeTrue();
                    page.UndoBatch.Command.Execute(null);
                    WaitFor(pageVm.UndoBatchCommand.ExecutionTask!);
                    page.List.Items.Count.Should().Be(1);
                    page.Note.Text.Should().Be("检查泵电源");
                    page.Back.Command.Execute(null);
                    WorkspaceFileOffscreenTests.PumpForTest();
                    ci.Round.SelectedIndex.Should().Be(1);
                }
                ci.Findings.SelectedIndex = 1;
                WorkspaceFileOffscreenTests.PumpForTest();
                ci.ReviewHit.Command.Execute(null);
                WaitFor(panel.ReviewCommand.ExecutionTask!);
                view.OfflineTiming.IsVisible.Should().BeTrue(panel.Notice);
                host.Timing!.IsOffline.Should().Be(package);
                ci.IsVisible.Should().BeFalse();
                view.OfflineTiming.Back.Command.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                ci.Findings.SelectedIndex.Should().Be(1);
                ci.Back.Command.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                view.OpenCi.IsVisible.Should().BeTrue();
                host.Ci.Should().BeNull();
                if (local)
                {
                    view.OpenIssues.Command.Execute(null);
                    WaitFor(host.ShowIssuesCommand.ExecutionTask!);
                    view.IssueView.Note.Text.Should().Be("检查泵电源");
                    view.IssueView.State.SelectedIndex.Should().Be(2);
                    view.IssueView.Known.IsChecked.Should().BeTrue();
                    view.IssueView.Back.Command.Execute(null);
                    WorkspaceFileOffscreenTests.PumpForTest();
                    view.OpenIssues.IsVisible.Should().BeTrue();
                }
            }
            finally { window.Close(); }
        });
    }

    private static void WaitFor(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!task.IsCompleted && DateTime.UtcNow < deadline) WorkspaceFileOffscreenTests.PumpForTest();
        WorkspaceFileOffscreenTests.PumpForTest();
        task.IsCompletedSuccessfully.Should().BeTrue();
    }

    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T current) yield return current;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Find<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
}
