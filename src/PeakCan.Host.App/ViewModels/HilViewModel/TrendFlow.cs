using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.Services.HilHistory;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class HilViewModel
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsTrendOpen)), NotifyPropertyChangedFor(nameof(ReviewBackLabel))]
    private HilFailureTrendsViewModel? _trends;
    public bool IsTrendOpen => Trends is not null;
    public string ReviewBackLabel => IsCiOpen ? "返回 CI 诊断" : IsTrendOpen ? "返回趋势" :
        Review?.IsRoundReview == true ? "返回轮次" : "返回 HIL";

    partial void OnTrendsChanged(HilFailureTrendsViewModel? value)
    {
        ShowRegressionCommand.NotifyCanExecuteChanged();
        RefreshEvidenceCommands();
        ReviewTrendCommand.NotifyCanExecuteChanged();
    }

    private bool CanShowTrends() => !_disposed && CanReviewHistory() && Review is null && Regression is null && Timing is null && Ci is null;

    [RelayCommand(CanExecute = nameof(CanShowTrends))]
    private async Task ShowTrendsAsync(CancellationToken ct)
    {
        if (!CanShowTrends()) return;
        OpenCiCommand.Cancel();
        OpenEvidenceCommand.Cancel();
        EvidenceStatus = "";
        var panel = new HilFailureTrendsViewModel();
        Trends = panel;
        var history = RunHistory.ToArray();
        try
        {
            // 按需在后台逐条读取，启动及刷新历史列表都不读取步骤明细。
            var result = await Task.Run(() => HilTrendAnalysis.Build(history,
                run => _runHistoryStore?.ReadDetail(run), ct), ct);
            if (!ct.IsCancellationRequested && ReferenceEquals(Trends, panel)) panel.Load(result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && ReferenceEquals(Trends, panel))
                panel.EmptyReason = $"无法读取故障趋势 · {ex.Message}";
        }
    }

    [RelayCommand]
    private void CloseTrends()
    {
        if (Trends is null) return;
        ShowTrendsCommand.Cancel();
        Trends = null;
    }

    private bool CanReviewTrend(HilTrendPoint? point) => CanShowTrends() && Trends is not null && point?.IsFailure == true;

    [RelayCommand(CanExecute = nameof(CanReviewTrend))]
    private void ReviewTrend(HilTrendPoint? point)
    {
        if (!CanReviewTrend(point) || point?.Sample is not { } sample ||
            Trends is not { SelectedRow: { } row, SelectedScope: { } scope } panel ||
            !row.Points.Contains(point)) return;

        // 只允许回到同一版本的确切叶步骤。明细丢失或发生变化时不能退回默认的首项。
        var detail = _runHistoryStore?.ReadDetail(sample.Record);
        if (detail is not null && detail.Inputs.Issue is null && detail.Inputs.Fingerprint == scope.Group.Fingerprint)
        {
            // 复盘沿用趋势中选定的版本、迭代与期望值，仍要求基线整次通过。
            var earlierRuns = row.Points.TakeWhile(p => !ReferenceEquals(p, point)).Reverse().Select(p => p.Record);
            var review = BuildReview(sample.Record, detail, null, earlierRuns);
            var target = review.Failures.FirstOrDefault(f => f.CaseIndex == sample.CaseIndex &&
                f.StepIndex == sample.StepIndex && f.Test.Id == row.Key.CaseId &&
                f.Step?.Position == row.Key.Position && f.Step?.Expected == row.Key.Expected &&
                f.Step?.Actual == sample.Actual && f.Step?.ElapsedMs == sample.ElapsedMs &&
                (f.Step is null ? f.Test.Reason : f.Step.Message) == sample.Reason);
            if (target is not null)
            {
                review.Selected = target;
                Review = review;
                return;
            }
        }
        panel.Notice = "该次失败的明细已变化或缺失，请返回历史后重新查看趋势。";
    }
}
