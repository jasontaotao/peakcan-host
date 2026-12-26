using System.Windows.Controls;
using System.Windows;
using System.Windows.Media;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views.Controls;

namespace PeakCan.Host.App.Views;

public partial class HilCiView : UserControl
{
    public HilCiView() => InitializeComponent();

    public Button Back => UiElementLookup.Require<Button>(this, "HilCi.Back");
    public Button LinkTarget => UiElementLookup.Require<Button>(this, "HilCi.LinkTarget");
    public Button Batch => UiElementLookup.Require<Button>(this, "HilCi.Batch");

    private void OnBatchLoaded(object sender, RoutedEventArgs e)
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
