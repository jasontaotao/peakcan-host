using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class HilViewModel
{
    [ObservableProperty] private string _softwareVersion = "";
    private string? _runningSoftwareVersion;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsRegressionOpen))]
    private HilRegressionViewModel? _regression;
    public bool IsRegressionOpen => Regression is not null && !IsIssuesOpen;

    private bool CanOpenHistoryTool() => !_disposed && CanReviewHistory() && Review is null && Trends is null
        && Regression is null && Timing is null && Ci is null;

    [RelayCommand(CanExecute = nameof(CanOpenHistoryTool))]
    private async Task ShowRegressionAsync()
    {
        if (!CanOpenHistoryTool()) return;
        OpenCiCommand.Cancel();
        OpenEvidenceCommand.Cancel();
        EvidenceStatus = "";
        var panel = new HilRegressionViewModel(RunHistory, _runHistoryStore, _fileDialog);
        Regression = panel;
        await panel.Loading;
    }

    partial void OnRegressionChanged(HilRegressionViewModel? oldValue, HilRegressionViewModel? newValue)
    {
        oldValue?.Dispose();
        ShowRegressionCommand.NotifyCanExecuteChanged();
        ShowTrendsCommand.NotifyCanExecuteChanged();
        RefreshEvidenceCommands();
    }

    [RelayCommand]
    private void CloseRegression() => Regression = null;
}
