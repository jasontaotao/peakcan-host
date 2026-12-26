using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.Core.HIL.Regression;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class HilViewModel
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsCiOpen)), NotifyPropertyChangedFor(nameof(ReviewBackLabel))]
    private HilCiViewModel? _ci;
    public bool IsCiOpen => Ci is not null;

    partial void OnCiChanged(HilCiViewModel? oldValue, HilCiViewModel? newValue)
    {
        oldValue?.Cancel();
        ShowTrendsCommand.NotifyCanExecuteChanged();
        ShowRegressionCommand.NotifyCanExecuteChanged();
        RefreshEvidenceCommands();
    }

    [RelayCommand(CanExecute = nameof(CanOpenHistoryTool))]
    private async Task OpenCiAsync(CancellationToken ct)
    {
        if (!CanOpenHistoryTool() || Stability.IsInspecting || Stability.IsDiagnosisVisible) return;
        try
        {
            var path = _fileDialog.ShowOpenDialog("CI 诊断报告 (diagnosis.json)|*.json");
            if (string.IsNullOrWhiteSpace(path) || ct.IsCancellationRequested) return;
            OpenEvidenceCommand.Cancel();
            EvidenceStatus = "正在校验 CI 诊断报告…";
            var history = RunHistory.ToArray();
            var panel = await Task.Run(() =>
            {
                using var file = File.OpenRead(path);
                var report = HilCiDiagnosisFile.Read(file, ct);
                return new HilCiViewModel(report, _fileDialog, history, _runHistoryStore, ReviewCiAsync);
            }, ct);
            if (ct.IsCancellationRequested || !CanOpenHistoryTool() || Stability.IsInspecting || Stability.IsDiagnosisVisible) return;
            EvidenceStatus = "";
            Ci = panel;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && CanOpenHistoryTool())
                EvidenceStatus = ex is JsonException ? "无法导入 · CI 诊断格式无效。" : $"无法导入 · {ex.Message}";
        }
    }

    [RelayCommand]
    private void CloseCi()
    {
        OpenCiCommand.Cancel();
        Ci = null;
    }

    private async Task ReviewCiAsync(HilCiViewModel panel, CancellationToken ct)
    {
        if (!ReferenceEquals(Ci, panel) || panel.Selected is not { } item || !CanReviewHistory()) return;
        var loaded = await panel.LoadAsync(TraceNavigator?.Limits ?? ReplayOptions.Default, ct);
        ct.ThrowIfCancellationRequested();
        if (_disposed || !ReferenceEquals(Ci, panel) || !CanReviewHistory() || Review is not null || Timing is not null) return;
        if (loaded.Timing is { } timing)
        {
            Timing = new HilTimingReviewViewModel(item.CaseId, item.Location, timing, panel.Report.Policy, TraceNavigator, _fileDialog)
                { FromCi = true };
            return;
        }

        var run = loaded.Current;
        var prior = loaded.Reference;
        var review = new HilFailureReviewViewModel(run.Record, run.Detail, prior?.Record, prior?.Detail, null,
            TraceNavigator, run.Label, prior?.Label);
        var matches = review.Failures.Where(f => f.Test.Id == item.CaseId && f.Step?.Position == item.Data.Step)
            .Take(2).ToArray();
        if (matches.Length != 1) throw new InvalidDataException("无法唯一定位本次失败的用例和步骤。");
        review.Selected = matches[0];
        Review = review;
    }
}
