using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.Core.HIL.Regression;
using PeakCan.Host.Infrastructure.HIL;

namespace PeakCan.Host.App.ViewModels;

public sealed class HilStabilityRowViewModel
{
    private readonly HilStabilityRow _row;
    internal HilStabilityRow Data => _row;
    internal HilStabilityRowViewModel(HilStabilityRow row) => _row = row;

    public string Title => _row.Step is { } step ? $"{_row.CaseId} · {step.Label ?? step.Kind.ToString()}" : _row.CaseId;
    public string Location => _row.Step is { } step
        ? $"步骤 {step.Path ?? step.Index.ToString(System.Globalization.CultureInfo.InvariantCulture)}" +
            (step.Iteration is { } n ? $" · 迭代 {n}" : "") + (step.Channel is { } ch ? $" · {ch}" : "") +
            (step.Port is { } port ? $" → {port}" : "")
        : "用例级结果";
    public string Status => _row switch
    {
        { Issue: not null } => "待核对",
        { Worsened: true } => "失败率上升",
        { Target.Intermittent: true } => "偶发失败",
        { Kind: HilRegressionKind.NewFailure } => "新增失败",
        { Kind: HilRegressionKind.StillFailing } => "持续失败",
        { Kind: HilRegressionKind.Fixed } => "已修复",
        { Kind: HilRegressionKind.Slower } => "持续退化",
        { SlowerRuns: > 0 } => "耗时波动",
        _ => "通过"
    };
    public string Reason => _row.Issue switch
    {
        HilStabilityIssue.Ambiguous => "用例或步骤定位不唯一",
        HilStabilityIssue.MissingOrSkipped => "部分轮次未执行或步骤缺失，仅统计实际执行的样本",
        HilStabilityIssue.ChangedExpectation => "期望值不一致",
        HilStabilityIssue.Hidden => "关键字段已隐藏",
        HilStabilityIssue.ZeroBaseline => "基线 P50 为零，无法计算相对增幅",
        _ => _row.Baseline is { } b ? $"基线失败 {b.Failed}/{b.Executed} · 本批失败 {_row.Target.Failed}/{_row.Target.Executed}" :
            $"本批失败 {_row.Target.Failed}/{_row.Target.Executed}"
    };
    public decimal? FailureRate => _row.Target.FailureRatePercent;
    public string Failures => FailureRate is { } p ? $"{_row.Target.Failed}/{_row.Target.Executed} · {p:0.##}%" : "—";
    public double? Mean => _row.Target.Timing?.MeanMs;
    public int? P95 => _row.Target.Timing?.P95Ms;
    public int? Reference => _row.Baseline?.Timing?.P50Ms;
    public string Span => _row.Target.Timing is { } t ? $"{t.MinMs}–{t.MaxMs}" : "—";
    public string Slower => _row.SlowerRuns is { } n ? $"{n}/{_row.Target.Runs}" : "—";
}

public sealed partial class HilStabilityViewModel : ObservableObject, IDisposable
{
    private const string Filter = "HIL 回归快照 (*.json)|*.json";
    private const string Instructions = "选择 2–50 轮后运行，或打开已有批次。平均值和 P95 只统计通过的样本。";
    private readonly IFileDialogService _dialogs;
    private readonly Action _onBusy;
    private readonly CancellationTokenSource _lifetime = new();
    private HilStabilityResult? _analysis;
    private bool _disposed;

    private readonly HilRunHistoryStore? _history;
    private readonly Func<HilStabilityRoundsViewModel, CancellationToken, Task> _review;

    internal HilStabilityViewModel(IFileDialogService dialogs, Action onBusy, HilRunHistoryStore? history,
        Func<HilStabilityRoundsViewModel, CancellationToken, Task> review)
        => (_dialogs, _onBusy, _history, _review) = (dialogs, onBusy, history, review);

    [ObservableProperty] private string _summary = "多轮稳定性";
    [ObservableProperty] private string _notice = Instructions;
    [ObservableProperty] private string _feedback = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private IReadOnlyList<HilStabilityRowViewModel> _rows = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsInspecting)), NotifyPropertyChangedFor(nameof(IsDiagnosisVisible))]
    private HilStabilityRoundsViewModel? _rounds;
    public bool IsInspecting => Rounds is not null;
    public bool HasBaseline => _analysis?.Baseline is not null;
    public bool CanTrackIssues => HasTarget() && _history is not null;
    public string ContextText => "多轮运行 · 平均值和 P95 只统计可比样本";

    internal HilIssueContext? IssueContext() => CanTrackIssues && _analysis is { } analysis
        ? new("稳定性", ct => HilIssueSource.FromStability(analysis, ct)) : null;

    private bool Ready() => !_disposed && !IsBusy;
    private bool HasTarget() => Ready() && _analysis is not null;
    private bool CanClear() => Ready() && HasBaseline;

    partial void OnIsBusyChanged(bool value)
    {
        NotifyCommands();
        _onBusy();
    }

    private void NotifyCommands()
    {
        OnPropertyChanged(nameof(HasBaseline));
        OnPropertyChanged(nameof(CanTrackIssues));
        OpenBatchCommand.NotifyCanExecuteChanged();
        CompareCommand.NotifyCanExecuteChanged();
        SaveCommand.NotifyCanExecuteChanged();
        ClearCommand.NotifyCanExecuteChanged();
        InspectCommand.NotifyCanExecuteChanged();
        DiagnoseCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(HasTarget))]
    private void Inspect(HilStabilityRowViewModel? row)
    {
        if (!HasTarget() || row is null || !Rows.Contains(row)) return;
        Rounds = new(_analysis!, row, _history?.Get() ?? [], _review);
    }

    partial void OnRoundsChanging(HilStabilityRoundsViewModel? oldValue, HilStabilityRoundsViewModel? newValue)
        => oldValue?.Cancel();

    [RelayCommand]
    internal void CloseRounds() => Rounds = null;

    internal void Reset()
    {
        CloseDiagnosis();
        CloseRounds();
        _analysis = null;
        Rows = [];
        Summary = "多轮稳定性";
        Notice = Instructions;
        Feedback = "";
        NotifyCommands();
    }

    internal void Display(HilStabilityResult result)
    {
        CloseDiagnosis();
        CloseRounds();
        _analysis = result;
        var target = result.Target;
        var stats = HilStabilityStats.ForRuns(target.Runs);
        var timing = stats.Timing is { } t ? $"平均 {t.MeanMs:0.##} ms · P95 {t.P95Ms} ms · {t.MinMs}–{t.MaxMs} ms" : "无通过轮次";
        Feedback = "";
        Summary = $"{VersionLabel(target)}  ·  {stats.Passed}/{stats.Runs} 轮通过  ·  {timing}";
        var findings = $"偶发失败 {result.Intermittent} · 待核对 {result.Counts.Review}";
        Notice = result.Baseline is { } baseline
            ? $"基线 {VersionLabel(baseline)}（{baseline.Runs.Length} 轮） · 新增失败 {result.Counts.NewFailures} · " +
                $"持续退化 {result.Counts.Slower} · {findings}" + (result.ChangedInputs ? " · 输入指纹不同，请核对测试条件" : "")
            : findings + " · 可选用先前的单轮或多轮快照作为基线。";
        Rows = result.Rows.Select(r => new HilStabilityRowViewModel(r)).ToArray();
        NotifyCommands();
    }

    private static string VersionLabel(HilRegressionBatch batch) =>
        string.IsNullOrWhiteSpace(batch.Version) ? "未标注版本" : batch.Version;

    [RelayCommand(CanExecute = nameof(Ready))]
    private Task OpenBatchAsync() => LoadAsync(asBaseline: false);

    [RelayCommand(CanExecute = nameof(HasTarget))]
    private Task CompareAsync() => LoadAsync(asBaseline: true);

    [RelayCommand(CanExecute = nameof(CanClear))]
    private Task ClearAsync() => LoadAsync(asBaseline: false, clear: true);

    private Task LoadAsync(bool asBaseline, bool clear = false) => ExecuteAsync(async ct =>
    {
        var path = clear ? null : _dialogs.ShowOpenDialog(Filter);
        if (!clear && string.IsNullOrWhiteSpace(path)) return;
        var current = _analysis?.Target;
        var result = await Task.Run(() =>
        {
            if (clear) return HilStabilityResult.Analyze(null, current!, HilRegressionPolicy.Default, ct);
            using var stream = File.OpenRead(path!);
            var input = HilRegressionBatch.Read(stream);
            return HilStabilityResult.Analyze(asBaseline ? input : null, asBaseline ? current! : input,
                HilRegressionPolicy.Default, ct);
        }, ct);
        if (!ct.IsCancellationRequested) Display(result);
    });

    [RelayCommand(CanExecute = nameof(HasTarget))]
    private Task SaveAsync() => ExecuteAsync(async ct =>
    {
        var path = _dialogs.ShowSaveDialog(Filter, ".json", null);
        if (string.IsNullOrWhiteSpace(path)) return;
        var target = _analysis!.Target;
        await Task.Run(() => HilAtomicFile.Write(path, target.Write, overwrite: false, ct), ct);
        Feedback = $"已保存本批快照 · {Path.GetFileName(path)}";
    });

    private async Task ExecuteAsync(Func<CancellationToken, Task> action)
    {
        if (!Ready()) return;
        IsBusy = true;
        try { await action(_lifetime.Token); }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception ex)
        {
            Feedback = $"操作失败 · {ex.Message}" + (_analysis is not null ? " · 保留原结果" : "");
        }
        finally { IsBusy = false; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseDiagnosis();
        CloseRounds();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
