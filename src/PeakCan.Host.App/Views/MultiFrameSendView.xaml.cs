using System.Windows.Controls;

namespace PeakCan.Host.App.Views;

/// <summary>
/// 批量发送视图。工作区与测试窗口共用同一份 XAML；View 只做绑定，
/// 行为在 <c>MultiFrameSendViewModel</c>。
/// </summary>
public partial class MultiFrameSendView : UserControl
{
    public MultiFrameSendView() => InitializeComponent();
}
