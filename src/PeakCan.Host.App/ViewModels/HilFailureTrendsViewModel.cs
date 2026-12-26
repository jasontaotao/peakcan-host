using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.Services.HilHistory;

namespace PeakCan.Host.App.ViewModels;

public sealed class HilTrendPoint
{
    internal HilTrendPoint(HilRunHistoryDto record, HilObservation? sample)
    {
        Record = record;
        Sample = sample;
    }

    internal HilRunHistoryDto Record { get; }
    internal HilObservation? Sample { get; }
    public bool IsFailure => Sample is { Passed: false };
    public bool IsMissing => Sample is null;
    public string Symbol => Sample is null ? "–" : IsFailure ? "×" : "✓";
    public string Time => Record.CompletedLocal.ToString("MM-dd HH:mm:ss", CultureInfo.CurrentCulture);
    public string Detail
    {
        get
        {
            var date = $"{Record.CompletedLocal:yyyy-MM-dd HH:mm:ss.fff}";
            if (Sample is null) return $"{date}  ·  无可比执行，不计入失败率";
            var summary = $"{date}  ·  {(IsFailure ? "失败" : "通过")}";
            if (Sample.StepIndex >= 0) summary += $"  ·  实际 {Sample.Actual ?? "—"}  ·  {Sample.ElapsedMs} ms";
            return string.IsNullOrWhiteSpace(Sample.Reason) ? summary : $"{summary}  ·  {Sample.Reason}";
        }
    }
}

public sealed class HilTrendRow
{
    internal HilTrendRow(HilFaultSeries series)
    {
        Key = series.Key;
        Title = series.CaseName;
        if (Key.Position is { } step)
        {
            Title += $"  ·  {step.Label ?? step.Kind.ToString()}";
            if (step.Iteration is { } iteration) Title += $"  ·  迭代 {iteration}";
            Location = $"{Key.CaseId}  ·  路径 {step.Path ?? step.Index.ToString(CultureInfo.InvariantCulture)}" +
                $"  ·  {step.Channel ?? "默认通道"}" + (step.Port is null ? "" : $" → {step.Port}") +
                $"  ·  期望 {Key.Expected ?? "—"}";
        }
        else Location = $"{Key.CaseId}  ·  用例级失败";

        Points = series.Samples.Select(s => new HilTrendPoint(s.Record, s)).ToArray();
        FirstFailure = Points.First(p => p.IsFailure);
        LastFailure = Points.Last(p => p.IsFailure);
        LastPass = Points.LastOrDefault(p => !p.IsFailure);
        FailureCount = series.FailureCount;
        ConsecutiveFailures = series.ConsecutiveFailures;
        State = series.State;
    }

    internal HilFaultKey Key { get; }
    internal HilTrendPoint[] Points { get; }
    public string Title { get; }
    public string Location { get; }
    internal HilFaultState State { get; }
    public string Status => HilTrendFilter.Caption(State);
    public int FailureCount { get; }
    public int SampleCount => Points.Length;
    public double Rate => (double)FailureCount / SampleCount;
    public string Frequency => $"{FailureCount}/{SampleCount}  ·  {Rate * 100:0.#}%";
    public int ConsecutiveFailures { get; }
    public HilTrendPoint FirstFailure { get; }
    public HilTrendPoint LastFailure { get; }
    public HilTrendPoint? LastPass { get; }
    public string LastPassTime => LastPass?.Time ?? "未记录";
    public DateTime LastFailureTime => LastFailure.Record.CompletedLocal;

    internal bool Matches(string search) => Title.Contains(search, StringComparison.OrdinalIgnoreCase) ||
        Location.Contains(search, StringComparison.OrdinalIgnoreCase);
}

public sealed class HilTrendScope
{
    internal HilTrendScope(HilTrendGroup group)
    {
        Group = group;
        var recent = group.Runs[^1];
        var fingerprint = group.Fingerprint;
        var software = string.IsNullOrWhiteSpace(recent.SoftwareVersion) ? "" : $"{recent.SoftwareVersion}  ·  ";
        Title = $"{recent.SuiteName}  ·  {recent.Mode}  ·  {software}{fingerprint[..Math.Min(8, fingerprint.Length)]}" +
            $"  ·  {group.Runs.Length} 次运行  ·  至 {recent.CompletedLocal:MM-dd HH:mm}";
        Detail = $"{recent.SuitePath}\n输入指纹 {fingerprint}\n" +
            $"{group.Runs[0].CompletedLocal:yyyy-MM-dd HH:mm} 至 {recent.CompletedLocal:yyyy-MM-dd HH:mm}";
    }

    internal HilTrendGroup Group { get; }
    public string Title { get; }
    public string Detail { get; }
}

public sealed class HilTrendFilter
{
    internal HilTrendFilter(HilFaultState? state, int count)
    {
        State = state;
        Title = $"{Caption(state)}  {count}";
    }

    internal HilFaultState? State { get; }
    public string Title { get; }

    internal static string Caption(HilFaultState? state) => state switch
    {
        HilFaultState.Persistent => "持续失败",
        HilFaultState.New => "新增",
        HilFaultState.Intermittent => "间歇性",
        HilFaultState.Unconfirmed => "待复测",
        HilFaultState.Recovered => "已恢复",
        _ => "全部状态"
    };
}

public sealed partial class HilFailureTrendsViewModel : ObservableObject
{
    private HilTrendRow[] _all = [];

    [ObservableProperty] private IReadOnlyList<HilTrendScope> _scopes = [];
    [ObservableProperty] private HilTrendScope? _selectedScope;
    [ObservableProperty] private IReadOnlyList<HilTrendFilter> _filters = [];
    [ObservableProperty] private HilTrendFilter? _filter;
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private IReadOnlyList<HilTrendRow> _rows = [];
    [ObservableProperty] private HilTrendRow? _selectedRow;
    [ObservableProperty] private IReadOnlyList<HilTrendPoint> _timeline = [];
    [ObservableProperty] private HilTrendPoint? _selectedPoint;
    [ObservableProperty] private string _coverage = "";
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private string _emptyReason = "正在读取本机历史…";
    [ObservableProperty] private string _notice = "";

    internal void Load(HilTrendAnalysis result)
    {
        Coverage = $"最近 {result.Groups.Sum(g => g.Runs.Length) + result.Incomplete + result.Unavailable} 次运行" +
            $"  ·  未完成 {result.Incomplete}  ·  明细或指纹不可用 {result.Unavailable}  ·  无法唯一定位 {result.Ambiguous} 项";
        Scopes = result.Groups.Select(g => new HilTrendScope(g)).ToArray();
        SelectedScope = Scopes.FirstOrDefault(s => s.Group.Faults.Length > 0) ??
            (Scopes.Count == 0 ? null : Scopes[0]);
        if (SelectedScope is null) EmptyReason = "没有可比较的运行。完成一次带输入指纹和步骤明细的套件运行后再查看。";
    }

    partial void OnSelectedScopeChanged(HilTrendScope? value)
    {
        _all = value?.Group.Faults.Select(s => new HilTrendRow(s))
            .OrderByDescending(r => r.ConsecutiveFailures > 0)
            .ThenByDescending(r => r.LastFailureTime).ThenByDescending(r => r.FailureCount).ToArray() ?? [];
        var active = _all.Count(r => r.ConsecutiveFailures > 0);
        Summary = $"尚未恢复 {active}  ·  已恢复 {_all.Length - active}";
        Search = "";
        Filters = [new(null, _all.Length), .. Enum.GetValues<HilFaultState>()
            .Select(state => new HilTrendFilter(state, _all.Count(r => r.State == state)))];
        Filter = Filters[0];
    }

    partial void OnFilterChanged(HilTrendFilter? value) => FilterRows();
    partial void OnSearchChanged(string value) => FilterRows();

    private void FilterRows()
    {
        var text = Search.Trim();
        var selected = SelectedRow;
        Rows = _all.Where(r => (Filter?.State is null || r.State == Filter.State) && r.Matches(text)).ToArray();
        SelectedRow = selected is not null && Rows.Contains(selected) ? selected : Rows.Count == 0 ? null : Rows[0];
        EmptyReason = _all.Length == 0 ? "该版本没有可定位的失败项。" : "没有匹配的故障，请更改状态或搜索条件。";
    }

    partial void OnSelectedRowChanged(HilTrendRow? value)
    {
        Notice = "";
        // 缺测也显示在时间轴中，防止把未执行的步骤误读为通过。
        if (value is null || SelectedScope is null)
        {
            Timeline = [];
            SelectedPoint = null;
            return;
        }
        var map = value.Points.ToDictionary(p => p.Record.DetailId!.Value);
        Timeline = SelectedScope.Group.Runs.Select(r => map.TryGetValue(r.DetailId!.Value, out var point)
            ? point : new HilTrendPoint(r, null)).ToArray();
        SelectedPoint = value.Points[^1];
    }

    partial void OnSelectedPointChanged(HilTrendPoint? value) => Notice = "";

    private static bool CanSelectPoint(HilTrendPoint? point) => point is not null;

    [RelayCommand(CanExecute = nameof(CanSelectPoint))]
    private void SelectPoint(HilTrendPoint? point)
    {
        if (point is not null && Timeline.Contains(point)) SelectedPoint = point;
    }
}
