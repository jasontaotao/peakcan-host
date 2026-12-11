using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// 真实视图布局回归：DataGrid 的内部 ScrollViewer 在横向可滚动时以无限宽度
/// 测量行，行详情里的 <c>TextWrapping="Wrap"</c> 只有在详情真正获得有限宽度
/// 时才会换行。只断言 XAML 属性字符串挡不住这个问题——必须真实 Measure/Arrange
/// 后量 <c>ActualWidth</c>/<c>ActualHeight</c>。
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class RawFrameRowDetailsLayoutTests
{
    private static TraceViewerViewModel NewVm()
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(Array.Empty<TraceSource>());
        var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        return new TraceViewerViewModel(
            session, registry, dbc, NullLogger<TraceViewerViewModel>.Instance,
            new TraceSessionLibrary(
                Path.Combine(Path.GetTempPath(), $"tv-rowdetails-{Guid.NewGuid():N}.tmtrace"),
                NullLogger<TraceSessionLibrary>.Instance));
    }

    [Fact]
    public void Long_Decoded_Text_Wraps_Within_Grid_Viewport()
    {
        TraceViewerViewLifecycleTests.RunSta(() =>
        {
            var vm = NewVm();
            vm.SetRawFramesExpandedForTest(true);

            // 40 个信号约 700 字符：不换行时宽度远超左栏视口。
            var decoded = string.Join(", ", Enumerable.Range(0, 40)
                .Select(i => $"Signal_{i:D2}=12345"));
            var row = new RawFrameRow(
                "0.8854", "0x02", "0x1830F456", "EXT", "Rx", "8",
                "0A F2 FF FF FF FF FF FF", "", "CFC", decoded, false);
            vm.RawFrameRows = new ObservableCollection<RawFrameRow> { row };

            var view = new TraceViewerView(vm);
            var window = new Window
            {
                Content = view,
                Width = 900,
                Height = 700,
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = false,
                Left = -2000,
                Top = -2000,
            };
            window.Show();
            view.UpdateLayout();
            Pump();

            var grid = FindVisual<DataGrid>(view)
                .Single(g => ReferenceEquals(g.ItemsSource, vm.RawFrameRows));
            grid.SelectedIndex = 0;
            grid.ScrollIntoView(row);
            Pump();
            grid.UpdateLayout();
            view.UpdateLayout();

            var wrapped = FindVisual<TextBlock>(grid)
                .Where(t => t.Text == decoded && t.TextWrapping == TextWrapping.Wrap)
                .ToList();
            wrapped.Should().ContainSingle("选中行后行详情里必须有完整解码文本");

            var text = wrapped[0];
            text.ActualHeight.Should().BeGreaterThan(30,
                "长解码必须真的换成多行；只有一行说明 RowDetails 仍按无限宽度测量");
            // 宽度必须有下界：退化成 0/极窄时，文本会“每个 token 一行”，
            // 同样满足“比一行高”和“不超视口”两条断言，测试会假绿。
            text.ActualWidth.Should().BeGreaterThan(grid.ActualWidth - 60,
                "详情必须铺满可用视口宽度；过窄说明宽度绑定退化（例如 ViewportWidth 解析为 0）");
            text.ActualWidth.Should().BeLessThanOrEqualTo(grid.ActualWidth + 1,
                "详情宽度不能超过 DataGrid 视口，否则仍要靠横向滚动才能读全文");

            // 宽度绑定的解析源必须真的是 DataGrid 内部 ScrollViewer 且视口非零。
            var detailBorder = FindVisual<Border>(grid)
                .Single(b => BindingOperations.GetBinding(b, FrameworkElement.WidthProperty)?.Path?.Path
                    == "ViewportWidth");
            var widthExpression = BindingOperations.GetBindingExpression(
                detailBorder, FrameworkElement.WidthProperty);
            var resolved = (widthExpression as BindingExpression)?.ResolvedSource;
            resolved.Should().BeOfType<ScrollViewer>(
                "详情宽度必须解析到 DataGrid 内部的滚动宿主");
            ((ScrollViewer)resolved!).ViewportWidth.Should().BeGreaterThan(0);
            detailBorder.ActualHeight.Should().BeLessThanOrEqualTo(140,
                "详情高度上限必须真实生效（MaxHeight=120 + 内边距）");

            window.Close();
        });
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static IEnumerable<T> FindVisual<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in FindVisual<T>(child)) yield return nested;
        }
    }
}
