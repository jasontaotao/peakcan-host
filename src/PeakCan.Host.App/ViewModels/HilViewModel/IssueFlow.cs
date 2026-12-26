using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.Core.HIL.Regression;

namespace PeakCan.Host.App.ViewModels;

internal sealed record HilIssueContext(string Title, Func<CancellationToken, HilIssueSource> Read, HilCiDiagnosis? Report = null);

public sealed partial class HilViewModel
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsIssuesOpen))]
    private HilIssuesViewModel? _issues;
    public bool IsIssuesOpen => Issues is not null;

    private bool CanShowIssues(string? action) => !_disposed && _runHistoryStore is not null && CanReviewHistory() &&
        Review is null && Timing is null && Trends is null && action switch
        {
            "regression" => Regression is not null,
            "stability" => Regression is null && Ci is null,
            "batch" => Ci is not null,
            null => Regression is null,
            _ => false
        };

    partial void OnIssuesChanged(HilIssuesViewModel? oldValue, HilIssuesViewModel? newValue)
    {
        oldValue?.Cancel();
        OnPropertyChanged(nameof(IsRegressionOpen));
        ReviewLastFailureCommand.NotifyCanExecuteChanged();
        ReviewHistoryCommand.NotifyCanExecuteChanged();
        ShowTrendsCommand.NotifyCanExecuteChanged();
        ShowRegressionCommand.NotifyCanExecuteChanged();
        RefreshEvidenceCommands();
    }

    [RelayCommand(CanExecute = nameof(CanShowIssues))]
    private async Task ShowIssuesAsync(string? action, CancellationToken ct)
    {
        if (!CanShowIssues(action) || Stability.IsInspecting || Stability.IsDiagnosisVisible) return;
        var context = action switch
        {
            "regression" => Regression?.IssueContext(),
            "stability" => Stability.IssueContext(),
            _ => Ci?.IssueContext()
        };
        if (action is not null && context is null) return;
        OpenCiCommand.Cancel();
        OpenEvidenceCommand.Cancel();
        Ci?.ReviewCommand.Cancel();
        EvidenceStatus = "";
        var panel = new HilIssuesViewModel(_runHistoryStore!.Issues, _fileDialog, context, CloseIssues);
        Issues = panel;
        await panel.LoadAsync(Ci?.Selected?.Data, ct);
        if (action is not null && !ct.IsCancellationRequested && panel.PreviewBatchCommand.CanExecute("report"))
            await panel.PreviewBatchCommand.ExecuteAsync("report");
    }

    private void CloseIssues()
    {
        ShowIssuesCommand.Cancel();
        Issues = null;
    }
}
