using System.Windows.Controls;

namespace PeakCan.Host.App.Views;

/// <summary>
/// Signal Graphics 视图：绘图工具条 + 曲线 + 统计条（§4.2.1）。
/// <para>
/// 无事件处理器。Plot 勾选的操作入口在 <see cref="SignalDataView"/>，
/// 本视图只消费共享 <see cref="ViewModels.SignalViewModel"/> 的绘图状态。
/// </para>
/// </summary>
public partial class SignalGraphicsView : UserControl
{
    public SignalGraphicsView()
    {
        InitializeComponent();
    }
}
