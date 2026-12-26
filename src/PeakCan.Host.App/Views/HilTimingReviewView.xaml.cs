using System.Windows;
using System.Windows.Controls;

namespace PeakCan.Host.App.Views;

public partial class HilTimingReviewView : UserControl
{
    public HilTimingReviewView() => InitializeComponent();

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => RevealSelection();
    private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => RevealSelection();

    private void RevealSelection()
    {
        if (FrameGrid is { IsVisible: true, SelectedItem: { } item }) FrameGrid.ScrollIntoView(item);
    }
}
