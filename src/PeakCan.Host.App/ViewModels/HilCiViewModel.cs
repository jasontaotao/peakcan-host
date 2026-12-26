using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.Core.HIL.Regression;

namespace PeakCan.Host.App.ViewModels;

public sealed class HilCiHitViewModel
{
    internal HilCiHitViewModel(HilCiHit data, Guid run)
    {
        Number = data.Round;
        Run = run.ToString("D");
        Elapsed = data.ElapsedMs;
        Label = $"第 {Number} 轮" + (Elapsed is { } ms ? $" · {ms} ms" : "") +
            (data.DeltaMs is { } delta ? $" (+{delta} ms)" : "");
    }

    internal int? Elapsed { get; }
    public int Number { get; }
    public string Label { get; }
    public string Run { get; }
}

public sealed class HilCiItem
{
    internal HilCiItem(HilCiFinding data, Guid[] ids)
    {
        Data = data;
        Hits = data.Hits.Select(h => new HilCiHitViewModel(h, ids[h.Round - 1])).ToArray();
        Location = DescribeLocation(data.Step);
    }

    internal static string DescribeLocation(HilStepPosition? position) => position is { } step
            ? $"{step.Path ?? step.Index.ToString(CultureInfo.InvariantCulture)} · {step.Label ?? step.Kind.ToString()}" +
                (step.Iteration is { } n ? $" · 迭代 {n}" : "") + $" · {step.Channel ?? "默认通道"}" +
                (step.Port is { } port ? $" → {port}" : "")
            : "用例级结果";

    internal HilCiFinding Data { get; }
    public string CaseId => Data.CaseId;
    public string Location { get; }
    public string Trend => HilCiText.Trend(Data.Trend);
    public string Baseline => HilCiText.RelativeToBaseline(Data.Current);
    public string Previous => HilCiText.Describe(Data.Previous);
    public string Current => HilCiText.Describe(Data.Current);
    public IReadOnlyList<HilCiHitViewModel> Hits { get; }
    public string Detail => $"{CaseId} · {Location}" +
        (Data.Current?.BaselineP50Ms is { } before ? $" · 基线 P50 {before} ms" : "") +
        (Data.Current?.P50Ms is { } now ? $" · 本次 P50 {now} ms" : "") +
        (Data.Current?.Worsened == true ? " · 失败率上升" : "");
}

public sealed partial class HilCiViewModel : ObservableObject
{
    private readonly HilCiItem[] _all;
    private readonly IFileDialogService _dialogs;
    private readonly HilRunHistoryDto[] _history;
    private readonly HilRunHistoryStore? _store;
    private readonly Func<HilCiViewModel, CancellationToken, Task> _review;
    private HilCiSource? _source;

    internal HilCiDocument? Package { get; }
    public bool CanLink => Package is null;
    internal HilCiDiagnosis Report { get; }
    internal HilIssueContext IssueContext()
    {
        var target = _source?.Target;
        return new("CI 诊断", ct => target is null ? new(Report) : new(target, Report, ct), Report);
    }
    public string Version { get; }
    public string ContextText => Package is null
        ? "离线诊断 · 可关联目标快照核对本机明细"
        : "证据包 · 只读复盘";
    public string Summary { get; }
    public string BatchHistory { get; }
    public IReadOnlyList<string> Filters { get; }
    [ObservableProperty] private string _filter = "全部趋势";
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private IReadOnlyList<HilCiItem> _items = [];
    [ObservableProperty] private HilCiItem? _selected;
    [ObservableProperty] private HilCiHitViewModel? _selectedHit;
    [ObservableProperty] private string _notice = "";
    public string Count => $"{Items.Count}/{_all.Length} 项";
    public string ReviewLabel => Selected?.Data.Current?.Timing == true ? "分析耗时" : "复盘失败";
    public string Empty => _all.Length == 0 ? "本次没有需要排查的异常或恢复项。" : "没有匹配项，请更换趋势或搜索内容。";

    internal HilCiViewModel(HilCiDiagnosis report, IFileDialogService dialogs, HilRunHistoryDto[] history,
        HilRunHistoryStore? store, Func<HilCiViewModel, CancellationToken, Task> review, HilCiDocument? package = null)
    {
        Package = package;
        Report = report;
        _dialogs = dialogs;
        _history = history;
        _store = store;
        _review = review;
        var target = report.Periods[^1];
        static string Tag(string text) => string.IsNullOrWhiteSpace(text) ? "未标注" : text;
        Version = $"基线 {Tag(report.BaselineVersion)} → 目标 {Tag(target.Version)} · {target.Rounds} 轮 · " +
            $"{target.CompletedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
        var gate = report.Passed ? "准入通过" : $"准入未通过 · {string.Join("、", report.BlockedBy.Select(HilCiText.Reason))}";
        Summary = $"{gate}  |  新增失败 {target.Summary.NewFailures} · 偶发失败 {target.Intermittent}" +
            $" · 性能退化 {target.Summary.Slower} · 待核对 {target.Summary.Review}" +
            (report.InputsChanged ? " · 基线输入不同" : "");
        BatchHistory = string.Join(Environment.NewLine, report.Periods.Select(p =>
            $"{Tag(p.Version)} · {p.CompletedUtc.ToLocalTime():MM-dd HH:mm} · {p.Rounds} 轮 · 新增 {p.Summary.NewFailures} · 持续 {p.Summary.StillFailing} · 偶发 {p.Intermittent} · 退化 {p.Summary.Slower} · 波动 {p.Spikes}"));
        _all = report.Findings.Select(f => new HilCiItem(f, target.RunIds)).ToArray();
        Filters = [Filter, .. _all.Select(i => i.Trend).Distinct()];
        ApplyFilter();
    }

    partial void OnSearchChanged(string value) => ApplyFilter();
    partial void OnFilterChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        var query = Search.Trim();
        Items = _all.Where(i => (Filter == Filters[0] || Filter == i.Trend) &&
            (i.CaseId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             i.Location.Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
        Selected = Items.Count > 0 ? Items[0] : null;
        OnPropertyChanged(nameof(Count));
        UpdateNotice();
    }

    partial void OnSelectedChanged(HilCiItem? value)
    {
        ReviewCommand.Cancel();
        var hits = value?.Hits ?? [];
        SelectedHit = Package is null ? hits.MaxBy(h => h.Elapsed ?? 0) :
            hits.Where(h => Package.Available(value!.Data, h.Number)).MaxBy(h => h.Elapsed ?? 0)
            ?? hits.MaxBy(h => h.Elapsed ?? 0);
        OnPropertyChanged(nameof(ReviewLabel));
        UpdateNotice();
    }

    partial void OnSelectedHitChanged(HilCiHitViewModel? value)
    {
        ReviewCommand.Cancel();
        UpdateNotice();
    }

    private bool CanReview() => Selected is { } item && SelectedHit is { } hit && item.Hits.Contains(hit) &&
        (Package?.Available(item.Data, hit.Number) ?? _source?.Available(item.Data, hit.Number)) == true;

    private void UpdateNotice()
    {
        ReviewCommand.NotifyCanExecuteChanged();
        if (LinkCommand.IsRunning && _source is null) return;
        Notice = Selected is null ? Empty :
            SelectedHit is null ? "该项无命中轮次，恢复或待核对项仅供查看。" :
            Package is not null ? Package.Describe(Selected.Data, SelectedHit.Number) :
            _source is null ? "已离线读取诊断。关联对应的目标快照，可核对本机明细或随附的 CI 日志。" :
            _source.Coverage + (CanReview() ? " · 可复盘所选轮次" :
                " · 本轮缺少可用记录。请保留配套的 .logs 目录或核对本机历史。");
    }

    [RelayCommand(CanExecute = nameof(CanLink))]
    private async Task LinkAsync(CancellationToken ct)
    {
        if (!CanLink) return;
        try
        {
            var path = _dialogs.ShowOpenDialog("CI 目标快照 (*.json)|*.json");
            if (string.IsNullOrWhiteSpace(path) || ct.IsCancellationRequested) return;
            ReviewCommand.Cancel();
            _source = null;
            ReviewCommand.NotifyCanExecuteChanged();
            Notice = "正在核对目标快照和报文索引…";
            var source = await Task.Run(() => HilCiSource.Link(path, Report, _history, _store, ct), ct);
            if (ct.IsCancellationRequested) return;
            _source = source;
            UpdateNotice();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                Notice = ex is JsonException ? "无法关联 · 快照或报文索引格式无效。" : $"无法关联 · {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanReview))]
    private async Task ReviewAsync(CancellationToken ct)
    {
        if (!CanReview()) return;
        Notice = "正在核对步骤和原始记录…";
        try
        {
            await _review(this, ct);
            if (!ct.IsCancellationRequested) UpdateNotice();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) Notice = $"无法复盘 · {ex.Message}";
        }
    }

    internal Task<HilCiReview> LoadAsync(PeakCan.Host.Core.Replay.ReplayOptions limits, CancellationToken ct)
    {
        var source = _source!;
        var row = Selected!.Data;
        var round = SelectedHit!.Number;
        return Task.Run(() => source.ReviewAsync(row, round, Report.Policy, limits, ct), ct);
    }

    internal void Cancel()
    {
        LinkCommand.Cancel();
        ReviewCommand.Cancel();
    }
}
