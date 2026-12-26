using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using FluentAssertions;
using OxyPlot;
using OxyPlot.Series;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.TestKit;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;

namespace PeakCan.Host.App.Tests.Views;

[Collection(WpfAppTestCollection.Name)]
public sealed class SignalChartRenderTests
{
    [Theory]
    [InlineData(2, "Speed")]
    [InlineData(6, "Other")]
    public void Picking_A_Marker_Uses_Both_Axes_For_Synchronous_Signals(double value, string expected)
    {
        TraceViewerViewLifecycleTests.RunSta(() =>
        {
            var chart = new SignalChartViewModel();
            using var vm = new SignalViewModel(chart);
            try
            {
                void AddPoint(string name, double y)
                {
                    var key = TestSignalKeys.Key("M", name);
                    chart.AddSignal(key, name);
                    chart.AppendSample(key, y, 0,
                        new SignalSampleFrame(key.Channel, 1, false, 0, "M", name));
                }
                AddPoint("Speed", 2);
                AddPoint("Other", 6);
                chart.DrainBufferForTest();
                chart.PlotModel.Axes[0].Minimum = -5;
                chart.PlotModel.Axes[1].Minimum = 0;
                chart.PlotModel.Axes[1].Maximum = 8;
                IPlotModel model = chart.PlotModel;
                model.Update(true);
                model.Render(new SignalCanvasRenderContext(new Canvas()), new OxyRect(0, 0, 600, 320));
                var line = (LineSeries)chart.PlotModel.Series[0];
                var cursor = new ScreenPoint(line.XAxis.Transform(0), line.YAxis.Transform(value));
                vm.RequestLocateChartMarker(new ScreenPoint(0, 0)).Should().BeFalse();
                vm.RequestLocateChartMarker(new ScreenPoint(cursor.X, line.YAxis.Transform(4))).Should().BeFalse();
                vm.RequestLocateChartMarker(cursor).Should().BeTrue();
                vm.SelectedSignalKey.Should().Be(TestSignalKeys.Key("M", expected));

                var next = TestSignalKeys.Key("M", expected);
                chart.AppendSample(next, 4, 5_000_000, new SignalSampleFrame(next.Channel, 1, false, 5_000_000, "M", expected));
                chart.DrainBufferForTest();
                var pending = new ScreenPoint(line.XAxis.Transform(5), line.YAxis.Transform(4));
                vm.RequestLocateChartMarker(pending).Should().BeFalse("尚未重绘的样本不应命中");
                model.Update(true);
                model.Render(new SignalCanvasRenderContext(new Canvas()), new OxyRect(0, 0, 600, 320));
                // 刷新滚动时间窗后，5 秒所在的屏幕坐标也随之改变。
                var shown = new ScreenPoint(line.XAxis.Transform(5), line.YAxis.Transform(4));
                vm.RequestLocateChartMarker(shown).Should().BeTrue();
            }
            finally
            {
                chart.Reset();
            }
        });
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    public void Live_Plot_Draws_Filled_Dots_And_Straight_Lines_And_Clears_Old_Pixels(double scale)
    {
        TraceViewerViewLifecycleTests.RunSta(() =>
        {
            var vm = new SignalChartViewModel();
            var a = TestSignalKeys.Key("M", "Speed");
            var b = TestSignalKeys.Key("M", "Other");
            vm.AddSignal(a, "Speed");
            vm.AddSignal(b, "Other");
            try
            {
                var first = (LineSeries)vm.PlotModel.Series[0];
                var second = (LineSeries)vm.PlotModel.Series[1];
                first.Points.Add(new DataPoint(5, 2));
                first.Points.Add(new DataPoint(15, 6));
                second.Points.Add(new DataPoint(20, 4));
                vm.PlotModel.Axes[1].Minimum = 0;
                vm.PlotModel.Axes[1].Maximum = 8;
                var canvas = new Canvas { Width = 600, Height = 320 };
                var context = new SignalCanvasRenderContext(canvas) { DpiScale = scale };
                IPlotModel model = vm.PlotModel;
                WriteableBitmap Render()
                {
                    canvas.Children.Clear();
                    model.Update(true);
                    model.Render(context, new OxyRect(0, 0, canvas.Width, canvas.Height));
                    vm.PlotModel.GetLastPlotException().Should().BeNull();
                    var layer = canvas.Children.OfType<Image>().Single();
                    layer.Clip.Should().NotBeNull();
                    layer.IsHitTestVisible.Should().BeFalse();
                    return (WriteableBitmap)layer.Source;
                }

                var bitmap = Render();
                var pixel = new byte[4];
                byte Alpha(double x, double y, double dx = 0, double dy = 0)
                {
                    int px = (int)((first.XAxis.Transform(x) + dx) * scale);
                    int py = (int)((first.YAxis.Transform(y) + dy) * scale);
                    bitmap.CopyPixels(new Int32Rect(px, py, 1, 1), pixel, 4, 0);
                    return pixel[3];
                }

                Alpha(5, 2).Should().Be(255);
                Alpha(10, 4).Should().BeGreaterThan(0, "直线经过两个样本的中点");
                Alpha(10, 2).Should().Be(0, "没有阶梯线");
                Alpha(20, 4).Should().Be(255);
                Alpha(20, 4, 2).Should().BeGreaterThan(0);
                Alpha(20, 4, 0, 2).Should().BeGreaterThan(0);
                Alpha(20, 4, 4).Should().Be(0);
                Alpha(20, 4, 2.8, 2.8).Should().Be(0, "圆点外角应透明");

                second.Points.Clear();
                Render().Should().BeSameAs(bitmap);
                Alpha(20, 4).Should().Be(0);
                Alpha(5, 2).Should().Be(255);
            }
            finally
            {
                vm.Reset();
            }
        });
    }
}
