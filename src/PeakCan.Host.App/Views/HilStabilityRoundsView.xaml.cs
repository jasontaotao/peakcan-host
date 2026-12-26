using System.Windows;
using System.Windows.Controls;
using PeakCan.Host.App.Views.Controls;

namespace PeakCan.Host.App.Views;

public partial class HilStabilityRoundsView : UserControl
{
    public HilStabilityRoundsView() => InitializeComponent();

    public Button Back => UiElementLookup.Require<Button>(this, "HilStabilityRounds.Back");
    public Button PreviousIssue => UiElementLookup.Require<Button>(this, "HilStabilityRounds.PreviousIssue");
    public Button NextIssue => UiElementLookup.Require<Button>(this, "HilStabilityRounds.NextIssue");

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => RevealSelection();

    private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => RevealSelection();

    private void RevealSelection()
    {
        if (RoundGrid is { IsVisible: true, SelectedItem: { } item }) RoundGrid.ScrollIntoView(item);
    }
}
