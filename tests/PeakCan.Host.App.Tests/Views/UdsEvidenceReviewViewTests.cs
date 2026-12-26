using System.IO;
using System.Windows;
using System.Windows.Controls;
using FluentAssertions;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.ViewModels.Uds;
using PeakCan.Host.App.Tests.Workspace;
using PeakCan.Host.App.Views;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

[Collection(WpfAppTestCollection.Name)]
public sealed class UdsEvidenceReviewViewTests
{
    [Fact]
    public void Narrow_view_keeps_primary_columns_and_opens_at_the_exact_request()
    {
        WorkspaceFileOffscreenTests.RunSta(() =>
        {
            using var files = new UdsLogAnalysisViewModelTests.EvidenceDialogs();
            File.WriteAllText(files.Trace, UdsLogAnalysisViewModelTests.DiagnosticLog);
            var vm = UdsLogAnalysisViewModelTests.Vm(new UdsOfflineTraceLoader(), dialogs: files);
            var view = new UdsLogAnalysisView { DataContext = vm, FontSize = 13 };
            view.Background = (System.Windows.Media.Brush)view.FindResource("Surface");
            view.Resources["DataGridRowHeight"] = 22d;
            view.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"/{typeof(UdsLogAnalysisView).Assembly.GetName().Name};component/Themes/Workbench.xaml", UriKind.Relative)
            });
            var window = new Window
            {
                Content = view, Width = 790, Height = 525, WindowStyle = WindowStyle.None,
                Left = -3000, Top = -3000, ShowInTaskbar = false, ShowActivated = false
            };
            window.Show();
            try
            {
                vm.FilePath = files.Trace;
                Complete(vm.AnalyzeAsync());
                view.TransactionGrid.SelectedIndex = 1;
                WorkspaceFileOffscreenTests.PumpForTest();
                var visible = view.TransactionGrid.Columns.Where(c => c.Visibility == Visibility.Visible);
                visible.Select(c => c.Header).Should().ContainInOrder("#", "时间(s)", "服务", "对象", "结果", "总(ms)");
                visible.Sum(c => c.ActualWidth).Should().BeLessThanOrEqualTo(view.TransactionGrid.ActualWidth);
                view.PinButton.IsEnabled.Should().BeTrue();
                Complete(vm.PinEvidenceCommand.ExecuteAsync(null));
                view.TransactionGrid.IsVisible.Should().BeFalse();
                var panel = view.EvidencePanel;
                panel.Frames.IsVisible.Should().BeTrue(vm.Evidence.Status);
                panel.Frames.ActualHeight.Should().BeGreaterThan(100);
                panel.Frames.SelectedItem.Should().BeOfType<UdsEvidenceFrame>().Which.Index.Should().Be(5);
                panel.NoteBox.Text = "请复核第二次请求的负响应";
                Complete(vm.Evidence.SaveCommand.ExecuteAsync(null));
                vm.Evidence.CloseCommand.Execute(null);
                Complete(vm.Evidence.OpenCommand.ExecuteAsync(null));
                panel.NoteBox.IsReadOnly.Should().BeTrue();
                panel.NoteBox.Text.Should().Be("请复核第二次请求的负响应");
                panel.Frames.SelectedItem.Should().BeOfType<UdsEvidenceFrame>().Which.Index.Should().Be(5);
                vm.Evidence.CloseCommand.Execute(null);
                WorkspaceFileOffscreenTests.PumpForTest();
                view.TransactionGrid.IsVisible.Should().BeTrue();
                view.TransactionGrid.SelectedIndex.Should().Be(1);
                window.Width = 1320;
                WorkspaceFileOffscreenTests.PumpForTest();
                view.TransactionGrid.Columns.Should().OnlyContain(c => c.Visibility == Visibility.Visible);
            }
            finally
            {
                window.Close();
                vm.StopForWindowClose();
            }
        });
    }

    private static void Complete(Task work)
    {
        var deadline = Environment.TickCount64 + 10000;
        while (!work.IsCompleted && Environment.TickCount64 < deadline)
            WorkspaceFileOffscreenTests.PumpForTest();
        work.IsCompleted.Should().BeTrue();
        work.GetAwaiter().GetResult();
        WorkspaceFileOffscreenTests.PumpForTest();
    }
}
