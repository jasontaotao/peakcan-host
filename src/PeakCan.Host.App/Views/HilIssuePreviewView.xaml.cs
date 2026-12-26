using System.Windows.Controls;
using PeakCan.Host.App.Views.Controls;

namespace PeakCan.Host.App.Views;

public partial class HilIssuePreviewView : UserControl
{
    public HilIssuePreviewView() => InitializeComponent();

    public Button Cancel => UiElementLookup.Require<Button>(this, "HilIssuePreview.Cancel");
    public Button Supplement => UiElementLookup.Require<Button>(this, "HilIssuePreview.Supplement");
}
