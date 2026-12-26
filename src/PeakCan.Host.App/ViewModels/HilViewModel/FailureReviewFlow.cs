using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.Services.HilHistory;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class HilViewModel
{
    private HilRunHistoryDto? _currentRecord;
    private HilRunDetail? _currentDetail;
    internal HilTraceNavigator? TraceNavigator { get; set; }

    partial void OnReviewChanging(HilFailureReviewViewModel? oldValue, HilFailureReviewViewModel? newValue)
    {
        oldValue?.CancelPending();
        if (oldValue is not null) SaveEvidenceCommand.Cancel();
        if (newValue is { IsOffline: false }) OpenEvidenceCommand.Cancel();
        IncludeFrameData = false;
        EvidenceStatus = "";
    }

    partial void OnReviewChanged(HilFailureReviewViewModel? value)
    {
        RefreshEvidenceCommands();
        ShowTrendsCommand.NotifyCanExecuteChanged();
        ShowRegressionCommand.NotifyCanExecuteChanged();
        ReviewTrendCommand.NotifyCanExecuteChanged();
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsReviewOpen))]
    private HilFailureReviewViewModel? _review;
    public bool IsReviewOpen => Review is not null;

    private void RefreshReviewCommands()
    {
        if (IsRunning || IsTrialing)
        {
            OpenEvidenceCommand.Cancel();
            CloseTrends();
            CloseRegression();
            EvidenceStatus = "";
            Review = null;
        }
        RefreshEvidenceCommands();
        ShowTrendsCommand.NotifyCanExecuteChanged();
        ShowRegressionCommand.NotifyCanExecuteChanged();
        ReviewLastFailureCommand.NotifyCanExecuteChanged();
        ReviewHistoryCommand.NotifyCanExecuteChanged();
    }

    private bool CanReviewHistory() => !IsRunning && !IsTrialing;
    private bool CanReviewLastFailure() => CanReviewHistory() && _currentRecord is { Passed: false };

    [RelayCommand(CanExecute = nameof(CanReviewLastFailure))]
    private void ReviewLastFailure(StepNode? target)
    {
        if (CanReviewLastFailure()) ShowReview(_currentRecord!, target);
    }

    [RelayCommand(CanExecute = nameof(CanReviewHistory))]
    private void ReviewHistory(HilRunHistoryDto? record)
    {
        if (CanReviewHistory() && record is not null) ShowReview(record, null);
    }

    [RelayCommand]
    private void CloseReview() => Review = null;

    private void ShowReview(HilRunHistoryDto record, StepNode? target)
    {
        var detail = ReferenceEquals(record, _currentRecord) ? _currentDetail : _runHistoryStore?.ReadDetail(record);
        var index = RunHistory.IndexOf(record);
        Review = BuildReview(record, detail, target, index < 0 ? [] : RunHistory.Skip(index + 1));
    }

    private HilFailureReviewViewModel BuildReview(HilRunHistoryDto record, HilRunDetail? detail, StepNode? target,
        IEnumerable<HilRunHistoryDto> earlierRuns)
    {
        // 只向选中记录之前寻找，不能用未来的通过结果解释过去的失败。
        var baseline = earlierRuns.FirstOrDefault(candidate =>
            candidate.Passed && !candidate.Cancelled && candidate.ErrorMessage is null &&
            candidate.TotalCases > 0 && candidate.PassedCases == candidate.TotalCases &&
            candidate.FailedCases == 0 && candidate.SkippedCases == 0 &&
            string.Equals(candidate.SuitePath, record.SuitePath, StringComparison.OrdinalIgnoreCase) &&
            candidate.Mode == record.Mode);
        var previous = baseline is null ? null : _runHistoryStore?.ReadDetail(baseline);
        return new HilFailureReviewViewModel(record, detail, baseline, previous, target, TraceNavigator);
    }
}
