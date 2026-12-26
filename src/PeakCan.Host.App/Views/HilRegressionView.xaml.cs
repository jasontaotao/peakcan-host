using System.Windows.Controls;
using PeakCan.Host.App.Views.Controls;

namespace PeakCan.Host.App.Views;

public partial class HilRegressionView : UserControl
{
    public HilRegressionView() => InitializeComponent();

    public Button Back => UiElementLookup.Require<Button>(this, "HilRegression.Back");
    public Button Track => UiElementLookup.Require<Button>(this, "HilRegression.Track");
}
