using System.Windows.Controls;
using PeakCan.Host.App.Views.Controls;

namespace PeakCan.Host.App.Views;

public partial class HilFailureReviewView : UserControl
{
    public HilFailureReviewView() => InitializeComponent();

    public Button Back => UiElementLookup.Require<Button>(this, "HilFailureReview.Back");
    public CheckBox IncludeFrameData => UiElementLookup.Require<CheckBox>(this, "HilFailureReview.IncludeFrameData");
    public Button SaveEvidenceHtml => UiElementLookup.Require<Button>(this, "HilFailureReview.SaveEvidenceHtml");
    public Button SaveEvidence => UiElementLookup.Require<Button>(this, "HilFailureReview.SaveEvidence");
    public TextBlock OfflineSummary => UiElementLookup.Require<TextBlock>(this, "HilFailureReview.Back.Context");
}
