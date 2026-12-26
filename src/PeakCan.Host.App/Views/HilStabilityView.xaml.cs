using System.Windows.Controls;
using System.Windows;
using System.Windows.Media;
using PeakCan.Host.App.Views.Controls;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Views;

public partial class HilStabilityView : UserControl
{
    public HilStabilityView() => InitializeComponent();

    public Button OpenBatch => UiElementLookup.Require<Button>(this, "HilStability.OpenBatch");
    public Button SaveBatch => UiElementLookup.Require<Button>(this, "HilStability.SaveBatch");
    public Button CompareBatch => UiElementLookup.Require<Button>(this, "HilStability.CompareBatch");
    public Button ClearBatch => UiElementLookup.Require<Button>(this, "HilStability.ClearBatch");
    public Button Diagnose => UiElementLookup.Require<Button>(this, "HilStability.Diagnose");
    public Button Track => UiElementLookup.Require<Button>(this, "HilStability.Track");

    private void OnTrackLoaded(object sender, RoutedEventArgs e)
    {
        // 操作区由共享头部的 ContentPresenter 挂载，控件加载后再接回工作台命令。
        for (DependencyObject? current = (Button)sender; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is FrameworkElement element && element.DataContext is HilViewModel host)
            {
                ((Button)sender).Command = host.ShowIssuesCommand;
                return;
            }
    }
}
