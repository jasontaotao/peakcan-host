using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.Core.HIL.Regression;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class HilTimingReviewViewModel
{
    private readonly HilTimingDocument? _offline;
    private readonly IFileDialogService? _dialogs;
    private readonly HilRegressionPolicy _policy;
    private readonly string _location;
    [ObservableProperty] private bool _includeFrameData;
    [ObservableProperty] private string _exportStatus = "";

    public bool IsOffline => _offline is not null;
    public bool IsLocal => !IsOffline;
    internal bool FromCi { get; init; }
    public string BackLabel => FromCi ? "返回 CI 诊断" : IsOffline ? "返回 HIL" : "返回轮次";
    public string? ArchivedSignal => _offline?.Session.Wave?.Signal;
    public string? SignalUnit => _offline?.Session.Wave?.Unit ?? SelectedSignal?.Unit;
    public string OfflineSummary => _offline is null ? "" :
        (_offline.Session.Payloads ? "含原始 HEX" : "HEX 已隐藏") +
        (ArchivedSignal is null ? "  ·  未附波形" : $"  ·  已保存 {ArchivedSignal}") +
        $"  ·  {_analysis.Current.Origin.Suite}  ·  {_analysis.Current.Origin.Mode}" +
        $"  ·  本轮 {_analysis.Current.Origin.CompletedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}" +
        (_analysis.Reference is { } prior ? $"  ·  对照 {prior.Origin.CompletedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}" : "");

    internal HilTimingReviewViewModel(HilTimingDocument document)
        : this(document.Session.Title, document.Session.Location, document.Analysis, document.Policy, null, null)
    {
        _offline = document;
        if (document.Message is { } msg) SelectedMessage = Messages.Single(m => m.Data == msg);
        if (document.Session.Selection is { } selection)
            SelectedFrame = Frames.Single(f => f.Primary == selection.Primary && f.Item.Frame.Number == selection.Number);
        if (document.Result is not null) OpenArchivedWave();
    }

    private void OpenArchivedWave()
    {
        var tolerance = _archivedResult is null ? _offline!.Session.Wave!.Tolerance : _appliedTolerance;
        Tolerance = tolerance.ToString("R", CultureInfo.InvariantCulture);
        SignalsOpen = true;
        ShowChart(_archivedResult ?? _offline!.Result!, tolerance);
    }

    private bool CanSaveEvidence() => _dialogs is not null && _analysis.Current.Step.Kind != TestCaseStepKind.SecurityAccess;

    [RelayCommand(CanExecute = nameof(CanSaveEvidence))]
    private async Task SaveEvidenceAsync(string? format, CancellationToken ct)
    {
        if (!CanSaveEvidence() || _dialogs is null || format is not ("zip" or "html")) return;
        try
        {
            if (SignalsOpen && (Chart is null || SelectedSignal is null))
            {
                ExportStatus = "请先应用信号与容差，或返回报文后导出。";
                return;
            }
            var selection = SelectedFrame is { } frame ? new HilTimingSelection(frame.Primary, frame.Item.Frame.Number) : null;
            var snapshot = new HilTimingExport(Title, _location, _analysis, _policy, SelectedMessage?.Data.Key,
                selection, IncludeFrameData, Chart?.Result, SelectedSignal?.Name, SelectedSignal?.Unit,
                Chart is null ? 0 : _appliedTolerance);
            var html = format == "html";
            var path = html ? _dialogs.ShowSaveDialog("HTML 耗时报告 (*.html)|*.html", ".html", null)
                            : _dialogs.ShowSaveDialog(HilEvidenceFile.Filter, ".zip", null);
            if (string.IsNullOrWhiteSpace(path) || ct.IsCancellationRequested) return;
            ExportStatus = "正在生成耗时证据…";
            await HilEvidenceFile.WriteTimingAsync(path, snapshot, html, ct);
            if (!ct.IsCancellationRequested)
                ExportStatus = $"已保存 {Path.GetFileName(path)}  ·  " +
                    (snapshot.Result is null ? "未附波形" : $"含波形 {snapshot.Signal}") +
                    (snapshot.Payloads ? "  ·  含 HEX，分享前请复核" : "  ·  HEX 已隐藏");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) ExportStatus = $"无法导出 · {ex.Message}";
        }
        finally { IncludeFrameData = false; }
    }
}
