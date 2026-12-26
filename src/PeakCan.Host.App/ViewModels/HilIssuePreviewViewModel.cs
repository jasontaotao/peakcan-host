using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.Core.HIL.Regression;

namespace PeakCan.Host.App.ViewModels;

public sealed class HilIssuePreviewRow : ObservableObject
{
    private readonly Action _changed;
    private bool _included;
    internal HilIssueChange Change { get; }
    internal HilIssueOutcome Outcome => Change.Outcome;
    internal HilIssueKey Key => (Change.Before ?? Change.After!).Key;
    public string Title { get; }
    public string Context { get; }
    public string Result { get; }
    public string Transition { get; }
    public string Detail { get; }
    public string Criteria { get; }
    public string Identity { get; }
    public string IncludeHint => CanInclude
        ? (Included ? "已选择写入本机跟踪记录" : "可选写入本机跟踪记录")
        : (Change.Reason ?? "缺少可核对的数据，不能写入");
    public bool CanInclude => Change.After is not null;
    public bool Included
    {
        get => _included;
        set
        {
            if (CanInclude && SetProperty(ref _included, value)) _changed();
        }
    }

    internal HilIssuePreviewRow(HilIssueChange change, Action changed, bool? selected)
    {
        Change = change;
        _changed = changed;
        var before = change.Before is { } item ? new HilIssueRow(item) : null;
        var after = change.After is { } next ? new HilIssueRow(next) : null;
        var row = before ?? after!;
        Title = row.Title;
        Criteria = row.Criteria;
        Identity = $"{Criteria}\n{row.Identity}";
        Context = before is null ? "未跟踪" : before.Latest + (before.Data.Known ? " · 已知" : "") +
            (before.Archived ? " · 已归档" : "");
        Result = Label(Outcome);
        Transition = after is null ? "保持原记录" : before is null ? "加入跟踪" :
            before.State == after.State ? after.State : $"{before.State} → {after.State}";
        var check = change.After?.Latest;
        Detail = check is null ? change.Reason! :
            (change.Before?.Archived == true && !change.After!.Archived ? "取消归档 · " : "") +
            (check.Hits.Length == 0 ? $"{check.RunIds.Length} 轮均通过" :
                $"第 {string.Join("、", check.Hits)} 轮命中，共 {check.RunIds.Length} 轮");
        _included = CanInclude && (selected ?? (before is { Archived: false } && Outcome != HilIssueOutcome.StillClear));
    }

    internal static string Label(HilIssueOutcome outcome) => outcome switch
    {
        HilIssueOutcome.Reopened => "再次出现",
        HilIssueOutcome.Persisting => "仍有命中",
        HilIssueOutcome.Recovered => "验证通过",
        HilIssueOutcome.StillClear => "继续通过",
        HilIssueOutcome.New => "新增跟踪候选",
        _ => "不可验证"
    };
}

public sealed partial class HilIssuePreviewViewModel : ObservableObject
{
    private readonly HilIssuePreviewRow[] _all;
    private readonly Action _selectionChanged;
    private bool _changing;
    internal HilCiDiagnosis? Report { get; }
    internal IEnumerable<HilIssuePreviewRow> Selected => _all.Where(r => r.Included);
    public bool CanSupplement => Report is not null;
    public string Source { get; }
    public string SourceDetail { get; }
    public string Summary { get; }
    public string[] Filters { get; }
    [ObservableProperty] private int _filter;
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private IReadOnlyList<HilIssuePreviewRow> _rows = [];
    public int SelectedCount { get; private set; }
    public int HiddenSelected { get; private set; }
    public string Selection { get; private set; } = "";
    public string ApplyLabel => $"确认写入 {SelectedCount} 项";
    public string Empty => _all.Length == 0 ? "本机还没有跟踪记录，所选数据中也没有可加入的异常。" :
        "没有匹配项，请更换筛选条件。";

    internal HilIssuePreviewViewModel(HilIssueSource source, HilIssueChange[] changes,
        Action onChanged, HilIssuePreviewViewModel? previous = null, string? origin = null)
    {
        _selectionChanged = onChanged;
        Report = source.Snapshot is null ? source.Report : null;
        var type = source.Snapshot is null ? "CI 诊断" : source.Report is null ? "目标快照" : "CI 诊断与目标快照";
        var version = string.IsNullOrWhiteSpace(source.Version) ? "未标注版本" : source.Version;
        Source = $"{origin ?? type} · {version} · {source.RunIds.Length} 轮 · {source.CompletedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
        var scope = source.Snapshot?.Scope ?? source.Report!.Scope;
        var fingerprint = source.Snapshot?.Fingerprint ?? source.Report!.TargetFingerprint;
        SourceDetail = $"{Source}\n套件分组 {scope}\n目标输入 {fingerprint}";

        // 补充快照后只沿用结论和命中轮次都未变的勾选，其余项需要重新确认。
        var prior = previous?.Selected.ToDictionary(r => r.Key);
        bool? KeepSelection(HilIssueChange change)
        {
            if (prior is null) return null;
            return change.After is { } after && prior.TryGetValue(after.Key, out var row) &&
                row.Outcome == change.Outcome && row.Change.After!.Latest.Hits.SequenceEqual(after.Latest.Hits);
        }
        _all = changes.OrderBy(c => c.Outcome).Select(c => new HilIssuePreviewRow(c, UpdateSelection,
            KeepSelection(c))).ToArray();
        var outcomes = Enum.GetValues<HilIssueOutcome>();
        Filters = ["全部结果", "仅看已选", .. outcomes.Select(HilIssuePreviewRow.Label)];
        Summary = _all.Length == 0 ? "无记录" : string.Join("　", _all.GroupBy(r => r.Result).Select(g => $"{g.Key} {g.Count()}"));
        _rows = _all;
        UpdateSelection();
    }

    partial void OnFilterChanged(int value) => ApplyFilter();
    partial void OnSearchChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        FilterRows();
        UpdateCounts();
    }

    private void FilterRows()
    {
        var query = Search.Trim();
        Rows = _all.Where(r => (Filter switch
        {
            0 => true,
            1 => r.Included,
            _ => (int)r.Outcome == Filter - 2
        }) && (r.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               r.Detail.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               r.Context.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               r.Identity.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               (r.Change.Before?.Note.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))).ToArray();
    }

    [RelayCommand]
    private void ChooseVisible() => SetSelection(Rows, true);

    [RelayCommand]
    private void Clear() => SetSelection(_all, false);

    private void SetSelection(IEnumerable<HilIssuePreviewRow> rows, bool include)
    {
        _changing = true;
        foreach (var row in rows) row.Included = include;
        _changing = false;
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        if (_changing) return;
        if (Filter == 1) FilterRows();
        UpdateCounts();
    }

    private void UpdateCounts()
    {
        var added = 0;
        var archived = 0;
        SelectedCount = 0;
        foreach (var row in Selected)
        {
            SelectedCount++;
            if (row.Change.Before is null) added++;
            if (row.Change.Before?.Archived == true) archived++;
        }
        HiddenSelected = SelectedCount - Rows.Count(r => r.Included);
        Selection = $"已选 {SelectedCount}/{_all.Length} 项 · 新增 {added} · 已归档 {archived}" +
            (HiddenSelected == 0 ? "" : $" · 含筛选外 {HiddenSelected} 项");
        OnPropertyChanged(nameof(Selection));
        OnPropertyChanged(nameof(ApplyLabel));
        _selectionChanged();
    }
}
