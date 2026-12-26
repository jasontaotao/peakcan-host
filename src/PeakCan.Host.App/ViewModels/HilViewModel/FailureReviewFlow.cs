using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.Core.Replay;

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
        OnPropertyChanged(nameof(ReviewBackLabel));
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
            CloseCi();
            CloseTrends();
            CloseRegression();
            Stability.CloseRounds();
            Stability.CloseDiagnosis();
            CloseTiming();
            EvidenceStatus = "";
            Review = null;
        }
        RefreshEvidenceCommands();
        ShowTrendsCommand.NotifyCanExecuteChanged();
        ShowRegressionCommand.NotifyCanExecuteChanged();
        ReviewLastFailureCommand.NotifyCanExecuteChanged();
        ReviewHistoryCommand.NotifyCanExecuteChanged();
    }

    private bool CanReviewHistory() => !IsRunning && !IsTrialing && Issues is null;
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
        CloseCi();
        var detail = ReferenceEquals(record, _currentRecord) ? _currentDetail : _runHistoryStore?.ReadDetail(record);
        var index = RunHistory.IndexOf(record);
        Review = BuildReview(record, detail, target, index < 0 ? [] : RunHistory.Skip(index + 1));
    }

    private async Task ReviewRoundAsync(HilStabilityRoundsViewModel panel, CancellationToken ct)
    {
        if (!CanOpenHistoryTool() || !ReferenceEquals(Stability.Rounds, panel) || _runHistoryStore is null ||
            panel.Selected is not { Record: { } record } point || !panel.Points.Contains(point)) return;
        var prior = panel.Reference;
        if (prior is not null && !panel.References.Contains(prior)) return;
        var (detail, previous) = await Task.Run(() =>
        {
            var current = _runHistoryStore.ReadMatchingDetail(record, point.Point.Run)
                ?? throw new InvalidDataException("本轮明细已过期、损坏或与快照不符。");
            ct.ThrowIfCancellationRequested();
            var reference = prior?.Record is { } run ? _runHistoryStore.ReadMatchingDetail(run, prior.Point.Run) : null;
            return (current, reference);
        }, ct);
        ct.ThrowIfCancellationRequested();
        if (!CanOpenHistoryTool() || !ReferenceEquals(Stability.Rounds, panel) ||
            point != panel.Selected || prior != panel.Reference) return;

        var row = panel.Row.Data;
        if (point.IsTimedStep)
        {
            var limits = TraceNavigator?.Limits ?? ReplayOptions.Default;
            var analysis = await Task.Run(() => HilTimingAnalysis.ReadAsync(new(row.CaseId, row.Step), panel.Policy, point.Label,
                record, detail, prior?.Label, prior?.Record, previous, limits, ct), ct);
            ct.ThrowIfCancellationRequested();
            if (CanOpenHistoryTool() && ReferenceEquals(Stability.Rounds, panel) &&
                point == panel.Selected && prior == panel.Reference)
            {
                var timing = new HilTimingReviewViewModel(panel.Row.Title, panel.Location, analysis, panel.Policy, TraceNavigator, _fileDialog);
                panel.FocusMessage(timing);
                panel.Timing = timing;
            }
            return;
        }

        // 对照轮不可用时仍可核对本轮报文，不允许替换为其他历史中的通过记录。
        var review = new HilFailureReviewViewModel(record, detail, previous is null ? null : prior!.Record,
            previous, null, TraceNavigator, point.Label, prior?.Label);
        var matches = review.Failures.Where(f => f.Test.Id == row.CaseId && f.Step?.Position == row.Step)
            .Take(2).ToArray();
        if (matches.Length != 1)
            throw new InvalidDataException("本轮明细中没有唯一匹配的失败项，请核对用例和步骤。");
        review.Selected = matches[0];
        Review = review;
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
