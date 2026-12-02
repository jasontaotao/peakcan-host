using System.Windows.Controls;

namespace PeakCan.Host.App.Views.Uds;

/// <summary>
/// 刷写视图（原 UdsWindow 的「刷写」页签）。业务逻辑全在 <c>FlashPanelViewModel</c>。
/// <para>本页**不随刷写锁定**——刷写中用户必须能点「停止」。</para>
/// </summary>
public partial class UdsFlashView : UserControl
{
    public UdsFlashView() => InitializeComponent();
}
