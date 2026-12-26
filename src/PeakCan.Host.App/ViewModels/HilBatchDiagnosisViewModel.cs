using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class HilStabilityViewModel
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsDiagnosisVisible))]
    private HilBatchDiagnosisViewModel? _diagnosis;
    public bool IsDiagnosisVisible => Diagnosis is not null && !IsInspecting;
    internal Func<ReplayOptions>? GetReplayLimits { get; init; }

    [RelayCommand(CanExecute = nameof(HasTarget), IncludeCancelCommand = true)]
    private Task DiagnoseAsync(CancellationToken ct) => ExecuteAsync(async lifetime =>
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime);
        var analysis = _analysis!;
        var reader = new HilBatchDiagnosis(analysis, _history, _history?.Get().ToArray() ?? [],
            GetReplayLimits?.Invoke() ?? ReplayOptions.Default);
        Feedback = "正在核对运行明细…";
        var progress = new Progress<string>(message =>
        {
            if (!linked.IsCancellationRequested && ReferenceEquals(analysis, _analysis) && IsBusy && Diagnosis is null)
                Feedback = message;
        });
        try
        {
            var result = await Task.Run(() => reader.RunAsync(progress, linked.Token), linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(analysis, _analysis)) return;
            Diagnosis = new(result, _dialogs, InspectDiagnosis);
            Feedback = "";
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            if (!_disposed && ReferenceEquals(_analysis, analysis)) Feedback = "已取消批量诊断，保留原统计。";
        }
    });

    private void InspectDiagnosis(HilDiagnosisItem item)
    {
        if (!Ready() || _analysis is null || Diagnosis is null) return;
        var row = Rows.FirstOrDefault(r => ReferenceEquals(r.Data, item.Data.Row));
        if (row is not null) Rounds = new(_analysis, row, _history?.Get() ?? [], _review, item);
    }

    [RelayCommand]
    internal void CloseDiagnosis()
    {
        DiagnoseCommand.Cancel();
        Diagnosis?.ExportCommand.Cancel();
        Diagnosis = null;
    }
}

public sealed record HilDiagnosisFilter(string Label, int Count)
{
    internal HilFindingKind? Kind { get; init; }
    public string Text => $"{Label}  {Count}";
}

public sealed partial class HilBatchDiagnosisViewModel : ObservableObject
{
    private readonly HilDiagnosisSummary _summary;
    private readonly HilDiagnosisItem[] _all;
    private readonly IFileDialogService _dialogs;
    private readonly Action<HilDiagnosisItem> _inspect;
    public string Title => _summary.Title;
    public string Coverage => _summary.Coverage;
    public string Notice => _summary.Notice;
    public string Rules => _summary.Rules;
    public IReadOnlyList<HilDiagnosisFilter> Filters { get; }
    [ObservableProperty] private HilDiagnosisFilter? _selectedFilter;
    [ObservableProperty] private string _feedback = "";
    [ObservableProperty] private IReadOnlyList<HilDiagnosisItem> _items = [];
    [ObservableProperty] private HilDiagnosisItem? _selected;

    internal HilBatchDiagnosisViewModel(HilBatchDiagnosisResult result, IFileDialogService dialogs,
        Action<HilDiagnosisItem> inspect)
    {
        _summary = new(result);
        _dialogs = dialogs;
        _inspect = inspect;
        _all = result.Findings.Select(f => new HilDiagnosisItem(f)).ToArray();
        Filters = [new("全部", _all.Length), .. Enum.GetValues<HilFindingKind>().Select(k =>
            new HilDiagnosisFilter(HilDiagnosisItem.Label(k), _all.Count(i => i.Data.Kind == k)) { Kind = k })];
        SelectedFilter = Filters[0];
    }

    partial void OnSelectedFilterChanged(HilDiagnosisFilter? value)
    {
        Items = value?.Kind is { } kind ? _all.Where(i => i.Data.Kind == kind).ToArray() : _all;
        Selected = Items.Count == 0 ? null : Items[0];
        Feedback = "";
        ExportCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void Inspect(HilDiagnosisItem? item)
    {
        if (item is null || !Items.Contains(item)) return;
        Selected = item;
        _inspect(item);
    }

    private bool CanExport(string? format) => format == "html" || format == "zip" && Items.Count > 0;

    [RelayCommand(CanExecute = nameof(CanExport), IncludeCancelCommand = true)]
    private async Task ExportAsync(string? format, CancellationToken ct)
    {
        if (!CanExport(format)) return;
        var zip = format == "zip";
        var items = Items;
        var label = SelectedFilter?.Label ?? "全部";
        try
        {
            var path = zip ? _dialogs.ShowSaveDialog("分项诊断报告 (*.zip)|*.zip", ".zip", null)
                : _dialogs.ShowSaveDialog("批量诊断报告 (*.html)|*.html", ".html", null);
            if (string.IsNullOrWhiteSpace(path)) return;
            Feedback = $"正在生成{label}报告…";
            await Task.Run(() => HilEvidenceReport.WriteDiagnosis(path, _summary, items, label, zip, ct), ct);
            if (!ct.IsCancellationRequested) Feedback = $"已保存 {Path.GetFileName(path)} · {label} {items.Count} 项";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { Feedback = "已取消导出。"; }
        catch (Exception ex) { Feedback = $"导出失败 · {ex.Message}"; }
    }
}
