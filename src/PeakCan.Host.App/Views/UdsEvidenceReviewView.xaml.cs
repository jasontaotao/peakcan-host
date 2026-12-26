using System.Windows.Controls;
using System.Windows.Data;
using PeakCan.Host.App.ViewModels.Uds;

namespace PeakCan.Host.App.Views;

public partial class UdsEvidenceReviewView : UserControl
{
    public UdsEvidenceReviewView() => InitializeComponent();

    private void OnRowsUpdated(object sender, DataTransferEventArgs e)
    {
        if (e.Property != ItemsControl.ItemsSourceProperty ||
            DataContext is not UdsEvidenceReviewViewModel { Pin: { } pin } vm) return;
        var request = vm.Rows.FirstOrDefault(frame => frame.Index == pin.RequestIndex);
        if (request is null) return;
        Frames.SelectedItem = request;
        Frames.ScrollIntoView(request);
    }
}
