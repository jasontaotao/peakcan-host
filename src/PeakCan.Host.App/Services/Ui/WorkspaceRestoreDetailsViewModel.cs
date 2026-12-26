using CommunityToolkit.Mvvm.ComponentModel;

namespace PeakCan.Host.App.Services.Ui;

/// <summary>恢复详情窗口的只读数据。</summary>
public sealed class WorkspaceRestoreDetailsViewModel : ObservableObject
{
    public string Details { get; }

    public WorkspaceRestoreDetailsViewModel(string details)
        => Details = details ?? "";
}
