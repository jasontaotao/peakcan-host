using System.Windows;
using PeakCan.Host.App.Services.Ui;

namespace PeakCan.Host.App.Windows;

/// <summary>展示工作区恢复警告，支持复制诊断文本供问题单使用。</summary>
public partial class WorkspaceRestoreDetailsWindow : Window
{
    public WorkspaceRestoreDetailsViewModel ViewModel { get; }

    public WorkspaceRestoreDetailsWindow(string details)
    {
        InitializeComponent();
        ViewModel = new WorkspaceRestoreDetailsViewModel(details);
        DataContext = ViewModel;
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(ViewModel.Details)) Clipboard.SetText(ViewModel.Details);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
