using System.Windows;
using System.Windows.Controls;

namespace PeakCan.Host.App.Views;

public partial class HilStabilityRoundsView : UserControl
{
    public HilStabilityRoundsView() => InitializeComponent();

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => RevealSelection();

    private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => RevealSelection();

    private void RevealSelection()
    {
        if (RoundGrid is { IsVisible: true, SelectedItem: { } item }) RoundGrid.ScrollIntoView(item);
    }
}
