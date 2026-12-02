using System.Windows.Controls;

namespace PeakCan.Host.App.Views.Uds;

/// <summary>DTC 视图（原 UdsWindow 的「DTC」页签）。业务逻辑全在 <c>DtcPanelViewModel</c>。</summary>
public partial class UdsDtcView : UserControl
{
    public UdsDtcView() => InitializeComponent();
}
