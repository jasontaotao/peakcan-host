using System.Windows;
using System.Windows.Controls;
using PeakCan.Host.App.Views.Controls;

namespace PeakCan.Host.App.Views;

public partial class HilTimingReviewView : UserControl
{
    public HilTimingReviewView() => InitializeComponent();

    public Button Back => UiElementLookup.Require<Button>(this, "HilTimingReview.Back");
    public CheckBox SaveHex => UiElementLookup.Require<CheckBox>(this, "HilTimingReview.SaveHex");
    public Button SavePackage => UiElementLookup.Require<Button>(this, "HilTimingReview.SavePackage");
    public Button SaveReport => UiElementLookup.Require<Button>(this, "HilTimingReview.SaveReport");

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => RevealSelection();
    private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => RevealSelection();

    private void RevealSelection()
    {
        if (FrameGrid is { IsVisible: true, SelectedItem: { } item }) FrameGrid.ScrollIntoView(item);
    }
}
