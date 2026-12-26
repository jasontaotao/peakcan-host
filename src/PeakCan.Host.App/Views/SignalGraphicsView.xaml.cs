using System.Windows.Controls;
using System.Windows.Input;
using OxyPlot;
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
        Plot.IsVisibleChanged += (_, _) =>
        {
            if (Plot.IsVisible) Plot.InvalidatePlot(true);
        };
    }

    private void OnPlotDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not SignalViewModel vm || Plot.Model is null) return;
        var pos = e.GetPosition(Plot);
        if (vm.RequestLocateChartMarker(new ScreenPoint(pos.X, pos.Y))) e.Handled = true;
    }
}
