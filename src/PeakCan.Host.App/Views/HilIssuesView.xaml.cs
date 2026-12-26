using System.Windows.Controls;
using PeakCan.Host.App.Views.Controls;

namespace PeakCan.Host.App.Views;

public partial class HilIssuesView : UserControl
{
    public HilIssuesView() => InitializeComponent();

    public Button Back => UiElementLookup.Require<Button>(this, "HilIssues.Back");
    public Button BatchFile => UiElementLookup.Require<Button>(this, "HilIssues.BatchFile");
    public Button BatchCurrent => UiElementLookup.Require<Button>(this, "HilIssues.BatchCurrent");
    public Button UndoBatch => UiElementLookup.Require<Button>(this, "HilIssues.UndoBatch");
}
