using System.Windows.Controls;
using PeakCan.Host.App.Views.Controls;

namespace PeakCan.Host.App.Views;

public partial class HilFailureTrendsView : UserControl
{
    public HilFailureTrendsView() => InitializeComponent();

    public Button Back => UiElementLookup.Require<Button>(this, "HilFailureTrends.Back");
}
