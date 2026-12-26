using System.Windows;

namespace PeakCan.Host.App.Windows;

/// <summary>
/// P1-2: modal connection-settings dialog. Fields (device / channel /
/// bitrate / FD) are driven by the selected <see cref="ViewModels.DeviceDescriptor"/>
/// via <see cref="ViewModels.ConnectionSettingsViewModel"/>; "应用并连接"
/// writes the selection back to the shell and triggers Connect.
/// </summary>
public partial class ConnectionSettingsWindow : Window
{
    public ConnectionSettingsWindow()
    {
        InitializeComponent();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();

    // 添加按钮固定在底部，新增参数行可能位于滚动区外。
    private void OnExtraChannelLoaded(object sender, RoutedEventArgs e)
        => ((FrameworkElement)sender).BringIntoView();
}
