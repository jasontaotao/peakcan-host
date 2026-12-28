using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.Services.HilHistory;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class HilViewModel
{
    [ObservableProperty] private bool _includeFrameData;
    [ObservableProperty] private string _evidenceStatus = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsTimingOpen))]
    private HilTimingReviewViewModel? _timing;
    public bool IsTimingOpen => Timing is not null;

    [RelayCommand]
    private void CloseTiming() => Timing = null;

    partial void OnTimingChanged(HilTimingReviewViewModel? oldValue, HilTimingReviewViewModel? newValue)
    {
        oldValue?.Cancel();
        EvidenceStatus = "";
        RefreshEvidenceCommands();
        ShowTrendsCommand.NotifyCanExecuteChanged();
        ShowRegressionCommand.NotifyCanExecuteChanged();
    }

    private void RefreshEvidenceCommands()
    {
        SaveEvidenceCommand.NotifyCanExecuteChanged();
        OpenEvidenceCommand.NotifyCanExecuteChanged();
        OpenCiCommand.NotifyCanExecuteChanged();
        ShowIssuesCommand.NotifyCanExecuteChanged();
    }

    private bool CanSaveEvidence() => !_disposed && CanReviewHistory() &&
        Review is { IsOffline: false, Failures.Count: > 0 };

    [RelayCommand(CanExecute = nameof(CanSaveEvidence))]
    private async Task SaveEvidenceAsync(string? format, CancellationToken ct)
    {
        if (!CanSaveEvidence() || Review is not { } review || format is not ("zip" or "html")) return;
        try
        {
            var html = format == "html";
            var session = review.CaptureEvidence(IncludeFrameData);
            var path = html ? _fileDialog.ShowSaveDialog("HTML 故障报告 (*.html)|*.html", ".html", null)
                            : _fileDialog.ShowSaveDialog(HilEvidenceFile.Filter, ".zip", null);
            if (string.IsNullOrWhiteSpace(path) || ct.IsCancellationRequested) return;
            EvidenceStatus = "正在生成故障报告…";
            await HilEvidenceFile.WriteAsync(path, session, html,
                review.CurrentDetail ?? throw new InvalidDataException("缺少本次运行的用例明细。"), ct);
            if (!ct.IsCancellationRequested)
                EvidenceStatus = $"已保存 {Path.GetFileName(path)}  ·  {session.Failures.Length} 项失败  ·  " +
                    (session.Wave is null ? "未含波形" : $"含波形 {session.Wave.Signal}") +
                    (session.Payloads ? "  ·  含报文 HEX，分享前请复核" : "  ·  报文 HEX 已隐藏");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) EvidenceStatus = $"无法导出 · {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(Review, review)) IncludeFrameData = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanOpenHistoryTool))]
    private async Task OpenEvidenceAsync(CancellationToken ct)
    {
        if (!CanOpenHistoryTool() || Stability.IsInspecting || Stability.IsDiagnosisVisible) return;
        try
        {
            var path = _fileDialog.ShowOpenDialog(HilEvidenceFile.Filter);
            if (string.IsNullOrWhiteSpace(path) || ct.IsCancellationRequested) return;
            OpenCiCommand.Cancel();
            EvidenceStatus = "正在校验证据包…";
            var document = await HilEvidenceFile.ReadPackageAsync(path, ct);
            var panel = document is HilCiDocument ci ? await OpenCiPackageAsync(ci, ct) : null;
            // 校验期间可能已开始新的运行或切换到本地复盘，不能覆盖新的界面。
            if (ct.IsCancellationRequested || !CanOpenHistoryTool() || Stability.IsInspecting || Stability.IsDiagnosisVisible) return;
            EvidenceStatus = "";
            if (panel is not null) Ci = panel;
            else if (document is HilTimingDocument timing) Timing = new HilTimingReviewViewModel(timing);
            else if (document is HilEvidenceDocument failure) Review = new HilFailureReviewViewModel(failure);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && CanOpenHistoryTool())
                EvidenceStatus = ex is JsonException ? "无法导入 · 证据数据格式无效。" : $"无法导入 · {ex.Message}";
        }
    }
}
