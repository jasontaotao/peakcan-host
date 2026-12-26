using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.Core.HIL.Regression;

namespace PeakCan.Host.App.ViewModels;

public sealed class HilStabilityRoundViewModel
{
    internal HilStabilityRoundViewModel(HilStabilityRound point, string scope, IReadOnlyList<HilRunHistoryDto> history)
    {
        Point = point;
        PassedRun = point.Run.Cases.All(c => c.Passed);
        var matches = history.Where(h => h.DetailId == point.Run.Id).Take(2).ToArray();
        if (matches.Length == 1 && HilRunHistoryStore.MatchesRun(matches[0], scope, point.Run))
            Record = matches[0];
    }

    internal HilStabilityRound Point { get; }
    internal HilRunHistoryDto? Record { get; }
    internal bool PassedRun { get; }
    internal bool IsFailure => Point.Sample.State == HilRoundState.Failed;
    internal bool IsTimedStep => Point.Sample is { State: HilRoundState.Passed, Step: not null };
    internal bool IsIssue => IsFailure || Point.Slower || !Point.Sample.Executed;
    internal bool Hidden => Point.Sample.Step is { IsRedacted: true } or { Actual: HilReportText.Hidden };
    internal int? Elapsed => Point.Sample.Executed ? Point.Sample.Step?.ElapsedMs : null;
    public int Number => Point.Number;
    public string Label => $"{(Point.IsBaseline ? "基线" : "本批")}第 {Number} 轮";
    public string Time => Point.Run.CompletedUtc.ToLocalTime().ToString("MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
    public string Info => $"{Label} · {Point.Run.Version} · {Time} · 整轮 {Point.Run.ElapsedMs} ms";
    public string RunStatus => PassedRun ? "通过" : "失败";
    public string Status => Point.Sample.State switch
    {
        HilRoundState.Passed => Point.Slower ? "超阈" : "通过",
        HilRoundState.Failed => "失败",
        HilRoundState.Skipped => "跳过",
        HilRoundState.MissingCase => "缺用例",
        HilRoundState.MissingStep => "缺步骤",
        HilRoundState.Ambiguous => "定位不唯一",
        HilRoundState.StepFailure => "步骤失败",
        _ => "未执行"
    };
    public string Expected => Point.Sample.Step?.Expected ?? "—";
    public string Actual => Point.Sample.Executed ? Point.Sample.Step?.Actual ?? "—" : "—";
    public string Duration => Elapsed is { } ms ? $"{ms} ms" : "—";
    public double RelativeDuration { get; internal set; }
    public string ReferenceLabel => $"{Label} · {Duration}" + (Point.Slower ? " · 超阈" : "");

    internal bool CanCompareTo(HilStabilityRoundViewModel other) =>
        Point.Sample.Executed && !Hidden && other.PassedRun && !other.Hidden &&
        other.Point.Sample.State == HilRoundState.Passed &&
        Point.Run.Fingerprint == other.Point.Run.Fingerprint &&
        Point.Sample.Step?.Expected == other.Point.Sample.Step?.Expected &&
        (Point.IsBaseline == other.Point.IsBaseline ? other.Number < Number : other.Point.IsBaseline);
}

public sealed partial class HilStabilityRoundsViewModel : ObservableObject
{
    private readonly Func<HilStabilityRoundsViewModel, CancellationToken, Task> _review;
    private readonly HilStabilityRoundViewModel[] _issues;
    private readonly bool _changedInputs;
    private readonly HilDiagnosisItem? _diagnosis;
    public string BackLabel => _diagnosis is null ? "返回稳定性" : "返回批量诊断";
    public HilStabilityRowViewModel Row { get; }
    internal HilRegressionPolicy Policy { get; }
    public string ReviewLabel => Selected?.IsTimedStep == true ? "分析耗时" : "复盘失败";
    [ObservableProperty] private HilTimingReviewViewModel? _timing;
    public string Location { get; }
    public IReadOnlyList<HilStabilityRoundViewModel> Points { get; }
    [ObservableProperty] private HilStabilityRoundViewModel? _selected;
    [ObservableProperty] private IReadOnlyList<HilStabilityRoundViewModel> _references = [];
    [ObservableProperty] private HilStabilityRoundViewModel? _reference;
    [ObservableProperty] private string _comparison = "";
    [ObservableProperty] private string _hint = "";

    internal HilStabilityRoundsViewModel(HilStabilityResult analysis, HilStabilityRowViewModel row,
        IReadOnlyList<HilRunHistoryDto> history, Func<HilStabilityRoundsViewModel, CancellationToken, Task> review,
        HilDiagnosisItem? diagnosis = null)
    {
        _diagnosis = diagnosis;
        Row = row;
        Policy = analysis.Policy;
        Location = row.Location + (analysis.Target.Version.Length > 0 ? $"  ·  本批 {analysis.Target.Version}" : "") +
            (analysis.Baseline?.Version is { Length: > 0 } version ? $"  ·  基线 {version}" : "");
        _review = review;
        _changedInputs = analysis.ChangedInputs;
        Points = analysis.Inspect(row.Data).Select(p => new HilStabilityRoundViewModel(p, analysis.Target.Scope, history)).ToArray();
        if (Points.Max(p => p.Elapsed) is > 0 and { } max)
            foreach (var point in Points) point.RelativeDuration = (point.Elapsed ?? 0) / (double)max;
        _issues = Points.Where(p => diagnosis is null ? p.IsIssue : Hit(p) is not null).ToArray();
        Selected = _issues.FirstOrDefault(p => p.Number == diagnosis?.WorstRound)
            ?? _issues.FirstOrDefault(p => !p.Point.IsBaseline && p.IsFailure)
            ?? _issues.FirstOrDefault(p => p.Point.Slower) ?? _issues.FirstOrDefault() ?? Points[0];
    }

    private HilBatchHit? Hit(HilStabilityRoundViewModel? point) => point is null || point.Point.IsBaseline
        ? null : _diagnosis?.Data.Hits.FirstOrDefault(hit => hit.Round == point.Number);

    internal void FocusMessage(HilTimingReviewViewModel review)
    {
        if (_diagnosis?.Data.Message is not { } key || Hit(Selected) is not { } hit || Reference is null ||
            Reference.Number != hit.Reference || Reference.Point.IsBaseline != hit.IsBaseline) return;
        if (review.Messages.FirstOrDefault(m => m.Data.Key == key) is { } message)
        {
            review.SelectedMessage = message;
            if (review.PeakCommand.CanExecute(null)) review.PeakCommand.Execute(null);
        }
    }

    public string Summary => (_diagnosis is null ? "" : $"{_diagnosis.Category} · {_diagnosis.Detail} · ") +
        $"{Row.Status} · {Row.Reason}" +
        (Row.Reference is { } ms ? $" · 基线 P50 {ms} ms" : "") +
        (Row.Data.SlowerRuns.HasValue ? $" · 本批超阈 {Row.Slower}" : "") +
        (_changedInputs ? " · 输入指纹不同，不能跨批对照" : "");

    partial void OnSelectedChanged(HilStabilityRoundViewModel? value)
    {
        ReviewCommand.Cancel();
        CloseTiming();
        OnPropertyChanged(nameof(ReviewLabel));
        // 同批按轮号倒序。查看超阈轮时优先使用未超阈的完整通过轮。
        References = value is null ? [] : Points.Where(value.CanCompareTo)
            .OrderBy(p => p.Point.Slower).ThenBy(p => p.Point.IsBaseline).ThenByDescending(p => p.Number).ToArray();
        Reference = Hit(value) is { Reference: > 0 } hit
            ? References.FirstOrDefault(r => r.Number == hit.Reference && r.Point.IsBaseline == hit.IsBaseline)
            : References.FirstOrDefault();
        UpdateDetail();
        ReviewCommand.NotifyCanExecuteChanged();
        PreviousIssueCommand.NotifyCanExecuteChanged();
        NextIssueCommand.NotifyCanExecuteChanged();
    }

    partial void OnReferenceChanged(HilStabilityRoundViewModel? value)
    {
        ReviewCommand.Cancel();
        CloseTiming();
        UpdateDetail();
    }

    partial void OnTimingChanging(HilTimingReviewViewModel? oldValue, HilTimingReviewViewModel? newValue)
        => oldValue?.Cancel();

    [RelayCommand]
    internal void CloseTiming() => Timing = null;

    internal void Cancel()
    {
        ReviewCommand.Cancel();
        CloseTiming();
    }

    private void UpdateDetail()
    {
        if (Selected is not { } point) { Comparison = Hint = ""; return; }
        Comparison = Reference is not { } prior ? "无符合条件的更早通过轮" :
            point.Elapsed is { } ms && prior.Elapsed is { } before
                ? $"耗时变化 {ms - before:+0;-0;0} ms · 实测 {point.Actual} · 对照 {prior.Actual}"
                : $"本轮用例{point.Status} · 对照用例{prior.Status}";
        Hint = !point.Point.Sample.Executed ? "此轮没有可唯一匹配的执行结果，未计入该项失败率。" :
            point.Hidden ? "关键字段已隐藏，无法关联本机明细。" :
            point.IsTimedStep && string.IsNullOrEmpty(point.Record?.CaseLogDirectory) ?
                "本机缺少本轮 ASC 记录。运行前开启「记录每 case 报文」可分析通过步骤的耗时。" :
            point.IsTimedStep && string.IsNullOrEmpty(Reference?.Record?.CaseLogDirectory) ?
                "可分析本轮步骤窗口，缺少对照轮用例日志。" :
            point.IsTimedStep ? "分析两轮的发送调用、响应回调和同端口报文间隔，可定位到原始帧。" :
            !point.IsFailure ? "用例级汇总没有步骤时间边界。" :
            point.Record is null ? "本机没有匹配的运行明细。快照仅含步骤结果，无法打开报文。" :
            Row.Data.Step is null ? "用例级失败没有对应的步骤报文，可复盘失败原因。" :
            Reference is { Record: null } ? "对照轮仅有快照，可查看本轮失败及关联帧。" :
            Reference is null ? "可复盘本轮失败及关联帧，缺少更早的完整通过轮。" :
            string.IsNullOrEmpty(point.Record.CaseLogDirectory) || string.IsNullOrEmpty(Reference.Record.CaseLogDirectory)
                ? "可复盘失败与关联帧。波形对比需要两轮都开启「记录每 case 报文」。"
                : "复盘后选中关联帧，可定位原始报文或对比波形。";
    }

    private bool CanMove() => _issues.Length > 0 && (_issues.Length > 1 || Selected != _issues[0]);

    [RelayCommand(CanExecute = nameof(CanMove))]
    private void PreviousIssue() => Move(-1);

    [RelayCommand(CanExecute = nameof(CanMove))]
    private void NextIssue() => Move(1);

    private void Move(int direction)
    {
        if (!CanMove()) return;
        var points = direction > 0 ? Points : Points.Reverse();
        Selected = points.SkipWhile(p => p != Selected).Skip(1).FirstOrDefault(p => _issues.Contains(p))
            ?? (direction > 0 ? _issues[0] : _issues[^1]);
    }

    private bool CanReview() => Selected is { Record: { } record, Hidden: false } point &&
        (point.IsFailure || point.IsTimedStep && !string.IsNullOrEmpty(record.CaseLogDirectory));

    [RelayCommand(CanExecute = nameof(CanReview))]
    private async Task ReviewAsync(CancellationToken ct)
    {
        if (!CanReview()) return;
        Hint = Selected!.IsTimedStep ? "正在核对步骤边界并读取 ASC…更换轮次可取消。" : "正在核对本机运行明细…";
        try
        {
            await _review(this, ct);
            if (!ct.IsCancellationRequested) UpdateDetail();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            if (!ct.IsCancellationRequested) Hint = $"无法{ReviewLabel} · {ex.Message}";
        }
    }
}
