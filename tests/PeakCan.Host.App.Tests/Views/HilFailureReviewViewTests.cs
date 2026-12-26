using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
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
                var open = Find<Button>(view).Single(b => b.Command == vm.ReviewHistoryCommand &&
                    ReferenceEquals(b.CommandParameter, vm.RunHistory[0]));
                open.Command.Execute(open.CommandParameter);
                WorkspaceFileOffscreenTests.PumpForTest();
                var review = view.FailureReview;
                review.IsVisible.Should().BeTrue();
                review.FailureSelector.SelectedIndex.Should().Be(0);
                review.FailureFrames.ActualHeight.Should().BeGreaterThan(85);
                review.FailureFrames.Items.Count.Should().Be(1);
                Find<TextBlock>(review).Should().Contain(t => t.Text.Contains("+30 ms"));
                Find<TextBlock>(review).Should().Contain(t => t.Text.Contains("bus-b → 0x52"));
                var back = Find<Button>(review).Single(b => b.Command == vm.CloseReviewCommand);
                back.Command.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                review.IsVisible.Should().BeFalse();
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

    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T current) yield return current;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Find<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
}
