using System.Linq;
using System.Windows.Controls;
using System.Windows.Input;
using OxyPlot;
using OxyPlot.Axes;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Views;

/// <summary>
/// Signal Graphics 视图：绘图工具条 + 曲线 + 统计条（§4.2.1）。
/// 双击曲线点返回该样本来源帧（通过 VM 事件交给证据定位链路）。
/// </summary>
public partial class SignalGraphicsView : UserControl
{
    public SignalGraphicsView()
    {
        InitializeComponent();
    }

    private void OnPlotDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not SignalViewModel vm || Plot.Model is not { } model) return;
        var area = model.PlotArea;
        if (area.Width <= 0 || area.Height <= 0) return;
        var xAxis = model.Axes.FirstOrDefault(a => a.Position == AxisPosition.Bottom);
        var yAxis = model.Axes.FirstOrDefault(a => a.Position == AxisPosition.Left);
        if (xAxis is null || yAxis is null) return;
        var pos = e.GetPosition(Plot);
        var x = xAxis.InverseTransform(pos.X, pos.Y, yAxis).X;
        vm.RequestLocateChartPoint(x);
    }
}
