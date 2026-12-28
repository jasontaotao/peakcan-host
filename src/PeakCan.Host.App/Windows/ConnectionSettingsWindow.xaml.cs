using System.Windows;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Windows;

/// <summary>
/// P1-2: modal connection-settings dialog. Fields (device / channel /
/// bitrate / FD) are driven by the selected <see cref="ViewModels.DeviceDescriptor"/>
/// via <see cref="ViewModels.ConnectionSettingsViewModel"/>; "应用并连接"
/// writes the selection back to the shell and triggers Connect.
/// </summary>
public partial class ConnectionSettingsWindow : Window
{
    private ConnectionSettingsViewModel? _viewModel;

    public ConnectionSettingsWindow()
    {
        InitializeComponent();
        DataContextChanged += OnWindowDataContextChanged;
        Closed += OnWindowClosed;
    }

    private void OnWindowDataContextChanged(object? sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null) _viewModel.Connected -= OnConnected;
        _viewModel = DataContext as ConnectionSettingsViewModel;
        if (_viewModel is not null) _viewModel.Connected += OnConnected;
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_viewModel is not null) _viewModel.Connected -= OnConnected;
        _viewModel = null;
    }

    /// <summary>连接成功 → 弹窗自行关闭，不再要求用户再点一次取消。</summary>
    private void OnConnected(object? sender, EventArgs e) => Close();

    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();

    // 添加按钮固定在底部，新增参数行可能位于滚动区外。
    private void OnExtraChannelLoaded(object sender, RoutedEventArgs e)
        => ((FrameworkElement)sender).BringIntoView();
}
