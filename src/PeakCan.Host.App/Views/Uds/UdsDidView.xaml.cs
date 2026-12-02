using System.Windows.Controls;

namespace PeakCan.Host.App.Views.Uds;

/// <summary>DID 视图（原 UdsWindow 的「DID」页签）。业务逻辑全在 <c>DidPanelViewModel</c>。</summary>
public partial class UdsDidView : UserControl
{
    public UdsDidView() => InitializeComponent();
}
