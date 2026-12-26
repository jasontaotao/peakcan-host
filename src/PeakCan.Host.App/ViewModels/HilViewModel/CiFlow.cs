using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.Services.HilHistory;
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
            var path = _fileDialog.ShowOpenDialog("CI 诊断 (diagnosis.zip, diagnosis.json)|*.zip;*.json");
            if (string.IsNullOrWhiteSpace(path) || ct.IsCancellationRequested) return;
            OpenEvidenceCommand.Cancel();
            EvidenceStatus = "正在校验 CI 诊断报告…";
            HilCiViewModel panel;
            if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                if (await HilEvidenceFile.ReadPackageAsync(path, ct) is not HilCiDocument package)
                    throw new InvalidDataException("请选择 diagnosis.zip。单项故障或耗时 ZIP 请从「导入证据包」打开。");
                panel = await OpenCiPackageAsync(package, ct);
            }
            else
            {
                var history = RunHistory.ToArray();
                panel = await Task.Run(() =>
                {
                    using var file = File.OpenRead(path);
                    var report = HilCiDiagnosisFile.Read(file, ct);
                    return new HilCiViewModel(report, _fileDialog, history, _runHistoryStore, ReviewCiAsync);
                }, ct);
            }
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

    private Task<HilCiViewModel> OpenCiPackageAsync(HilCiDocument package, CancellationToken ct) =>
        Task.Run(() => new HilCiViewModel(package.Report, _fileDialog, [], null, ReviewCiAsync, package), ct);

    [RelayCommand]
    private void CloseCi()
    {
        CloseIssues();
        OpenCiCommand.Cancel();
        Ci = null;
    }

    private async Task ReviewCiAsync(HilCiViewModel panel, CancellationToken ct)
    {
        if (!ReferenceEquals(Ci, panel) || panel.Selected is not { } item || !CanReviewHistory()) return;
        if (panel.Package is { } package && panel.SelectedHit is { } hit)
        {
            var document = await Task.Run(() => package.Review(item.Data, hit.Number, item.Location, ct), ct);
            ct.ThrowIfCancellationRequested();
            if (_disposed || !ReferenceEquals(Ci, panel) || !CanReviewHistory() || Review is not null || Timing is not null) return;
            if (document is HilTimingDocument elapsed) Timing = new HilTimingReviewViewModel(elapsed) { FromCi = true };
            else if (document is HilEvidenceDocument failure) Review = new HilFailureReviewViewModel(failure);
            return;
        }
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
