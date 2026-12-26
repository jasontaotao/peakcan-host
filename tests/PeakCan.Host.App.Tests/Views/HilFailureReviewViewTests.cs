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
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(request.DbcPath)));
                var detail = HilRunDetail.Capture(request, HilFailureReviewTests.RunResult(false),
                    new("verified", null, [new(0x52, request.DbcPath, hash)]), new Dictionary<int, HilCaseLog> { [0] = log });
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
            fixture.Add(false, edit: c => Case(c, false));
            fixture.Add(false, edit: c => Case(c, true));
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
                view.PercentBox.Text = "90";
                WorkspaceFileOffscreenTests.PumpForTest();
                view.SaveReport.IsEnabled.Should().BeFalse();
                view.Results.Items.Count.Should().Be(0);
                WaitFor(panel.CompareCommand.ExecuteAsync(null));
                view.Results.Items.Count.Should().Be(3);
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
