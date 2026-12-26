using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class HilViewModel
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsIssuesOpen))]
    private HilIssuesViewModel? _issues;
    public bool IsIssuesOpen => Issues is not null;

    private bool CanShowIssues() => !_disposed && _runHistoryStore is not null && CanReviewHistory() &&
        Review is null && Timing is null && Trends is null && Regression is null;

    partial void OnIssuesChanged(HilIssuesViewModel? oldValue, HilIssuesViewModel? newValue)
    {
        oldValue?.Cancel();
        ReviewLastFailureCommand.NotifyCanExecuteChanged();
        ReviewHistoryCommand.NotifyCanExecuteChanged();
        ShowTrendsCommand.NotifyCanExecuteChanged();
        ShowRegressionCommand.NotifyCanExecuteChanged();
        RefreshEvidenceCommands();
    }

    [RelayCommand(CanExecute = nameof(CanShowIssues))]
    private async Task ShowIssuesAsync(CancellationToken ct)
    {
        if (!CanShowIssues() || Stability.IsInspecting || Stability.IsDiagnosisVisible) return;
        OpenCiCommand.Cancel();
        OpenEvidenceCommand.Cancel();
        Ci?.ReviewCommand.Cancel();
        EvidenceStatus = "";
        var panel = new HilIssuesViewModel(_runHistoryStore!.Issues, _fileDialog, Ci?.Report, CloseIssues);
        Issues = panel;
        await panel.LoadAsync(Ci?.Selected?.Data, ct);
    }

    private void CloseIssues()
    {
        ShowIssuesCommand.Cancel();
        Issues = null;
    }
}
