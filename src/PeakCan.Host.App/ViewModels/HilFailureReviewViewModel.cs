using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.App.Services.HilHistory;

namespace PeakCan.Host.App.ViewModels;

public sealed class HilFailedStep
{
    internal HilFailedStep(int caseIndex, int stepIndex, HilReviewCase test, HilReviewStep? step,
        HilEvidenceBoundary? boundary = null)
    {
        CaseIndex = caseIndex;
        StepIndex = stepIndex;
        Test = test;
        Step = step;
        Boundary = boundary ?? HilEvidenceBoundary.From(HilWaveStep.ForStep(test, stepIndex));
    }

    internal int CaseIndex { get; }
    internal int StepIndex { get; }
    internal HilReviewCase Test { get; }
    internal HilReviewStep? Step { get; }
    public string Title => Step is { } s
        ? $"{Test.Name}  ·  路径 {s.Path ?? s.Index.ToString(CultureInfo.InvariantCulture)}  ·  {s.Label ?? s.Kind.ToString()}" +
          (s.Iteration is { } n ? $"  ·  迭代 {n}" : "")
        : $"{Test.Name}  ·  用例级失败";
    public string Location => Step is { } s
        ? $"用例 {Test.Id}  ·  {s.Kind}  ·  {s.Channel ?? "默认通道"}" +
          (s.Port is null ? "" : $" → {s.Port}") + TimeRange
        : $"用例 {Test.Id}";
    internal HilEvidenceBoundary? Boundary { get; }
    private string TimeRange => Boundary is { } span
        ? $"  ·  ASC 接收边界 {span.StartUs / 1000.0:0.###} 至 {span.EndUs / 1000.0:0.###} ms" +
          (span.FromFirstFrame ? "（步骤内首帧起）" : "")
        : "";
    public string Reason => Step?.Message ?? Test.Reason ?? "未记录失败原因";
    public string Actual => Step?.Actual ?? "—";
    public string Expected => Step?.Expected ?? "—";
    public string Duration => Step is { } s ? $"{s.ElapsedMs} ms" : "—";
    public IReadOnlyList<HilReviewFrame> Frames => Step?.Frames ?? [];
    public string FramesHint => (Frames.Count == 0 ? "没有可核对的原始帧" :
        $"失败前最近 {Frames.Count} 帧  ·  按接收顺序排列，时间为通道时钟") +
        (Step?.FramesExcluded == true ? "  ·  已排除端口不匹配的报文" : "");
}

public sealed partial class HilFailureReviewViewModel : ObservableObject
{
    private readonly HilRunDetail? _current;
    private readonly HilRunDetail? _previous;
    private readonly string? _blocked;
    private readonly HilTraceNavigator? _navigator;
    private readonly string? _directory;
    private readonly string? _baselineDirectory;
    private HilReviewCase? _matchedCase;
    private HilReviewStep? _matchedStep;
    private string? _waveIssue;

    internal HilFailureReviewViewModel(HilRunHistoryDto record, HilRunDetail? detail,
        HilRunHistoryDto? baseline, HilRunDetail? previous, StepNode? target, HilTraceNavigator? navigator = null)
    {
        _record = record;
        _baselineRecord = baseline;
        _navigator = navigator;
        _directory = record.CaseLogDirectory;
        _baselineDirectory = baseline?.CaseLogDirectory;
        _current = detail;
        _previous = previous;
        Source = $"{record.SuiteName}  ·  {record.Mode}  ·  {record.CompletedLocal:yyyy-MM-dd HH:mm:ss.fff}";
        Baseline = baseline is null ? "上次通过" :
            $"上次通过  ·  {baseline.CompletedLocal:yyyy-MM-dd HH:mm:ss.fff}";
        _blocked = record.Cancelled || record.ErrorMessage is not null ? "本次运行取消或未正常结束" :
            detail?.Inputs.Issue is { } issue ? issue :
            baseline is null ? "没有同套件、同模式的更早通过记录" :
            previous is null ? "上次通过的步骤明细缺失或损坏" :
            previous.Cases.Length != baseline.TotalCases || previous.Cases.Any(c => !c.Passed) ? "基线用例不完整" :
            previous.Inputs.Issue is { } priorIssue ? $"上次通过时{priorIssue}" :
            string.IsNullOrEmpty(detail?.Inputs.Fingerprint) || detail.Inputs.Fingerprint != previous.Inputs.Fingerprint
                ? "套件、输入文件或通道配置发生变化" : null;

        var failures = new List<HilFailedStep>();
        if (detail is not null)
        {
            for (var i = 0; i < detail.Cases.Length; i++)
            {
                var test = detail.Cases[i];
                if (test.Passed) continue;
                var start = failures.Count;
                for (var j = 0; j < test.Steps.Length; j++)
                {
                    var step = test.Steps[j];
                    if (step.Status != StepStatus.Failed) continue;
                    // 容器把子步骤失败向上汇总，优先定位真实失败的叶步骤。
                    if (step.Kind is TestCaseStepKind.If or TestCaseStepKind.Repeat or TestCaseStepKind.Loop
                        && j + 1 < test.Steps.Length && test.Steps[j + 1].Index == step.Index
                        && test.Steps[j + 1].Path is { } next &&
                        next.StartsWith((step.Path ?? step.Index.ToString(CultureInfo.InvariantCulture)) + ".", StringComparison.Ordinal))
                        continue;
                    failures.Add(new(i, j, test, step));
                }
                if (failures.Count == start) failures.Add(new(i, -1, test, null));
            }
        }
        Failures = failures;
        EmptyReason = record.DetailIssue ?? record.ErrorMessage ?? (record.Cancelled ? "运行已取消。" :
            record.Passed ? "该次运行全部通过。" :
            record.DetailId is null ? "此条历史仅保留汇总，请打开原报告查看。" :
            detail is null ? "本次运行的步骤明细缺失或损坏。" : "没有可定位的失败步骤。");
        Selected = target is null ? failures.FirstOrDefault() :
            failures.FirstOrDefault(f => f.CaseIndex == target.CaseOrdinal && f.StepIndex == target.StepOrdinal)
            ?? failures.FirstOrDefault(f => f.CaseIndex == target.CaseOrdinal &&
                f.StepIndex > target.StepOrdinal && f.Step?.Index == target.RootStepIndex)
            ?? failures.FirstOrDefault(f => f.CaseIndex == target.CaseOrdinal);
    }

    public string Source { get; }
    public string Baseline { get; }
    public string EmptyReason { get; }
    public IReadOnlyList<HilFailedStep> Failures { get; }

    [ObservableProperty] private HilFailedStep? _selected;
    [ObservableProperty] private string _comparison = "";
    [ObservableProperty] private string _previousActual = "—";
    [ObservableProperty] private string _previousExpected = "—";
    [ObservableProperty] private string _previousDuration = "—";

    [ObservableProperty] private HilReviewFrame? _selectedFrame;
    [ObservableProperty] private string _traceHint = "";

    partial void OnSelectedFrameChanged(HilReviewFrame? value) => UpdateFrameTarget();

    private void UpdateFrameTarget()
    {
        LocateFrameCommand.Cancel();
        LocateFrameCommand.NotifyCanExecuteChanged();
        UpdateWaveTarget();
        TraceHint = Selected?.Frames.Count is not > 0 ? "" :
            IsOffline ? _waveIssue ?? "证据包含当前信号，可重新打开离线波形。" :
            string.IsNullOrWhiteSpace(_directory) ? "没有用例日志。运行前请勾选「记录每 case 报文」。" :
            Selected.Test.Log is null ? "本条历史没有可核验的 ASC 记录。" :
            _navigator is null ? "Trace Viewer 暂不可用。" :
            SelectedFrame is null ? "选中一帧，定位原始报文或对比波形。" :
            _waveIssue ?? $"对比上次通过的同名信号  ·  {Selected.Test.Log.FileName}";
    }

    private bool CanLocateFrame() => _navigator is not null && !string.IsNullOrWhiteSpace(_directory) &&
        Selected is { Test.Log: not null } step && SelectedFrame is { } frame &&
        step.Frames.Any(item => ReferenceEquals(item, frame));

    [RelayCommand(CanExecute = nameof(CanLocateFrame))]
    private async Task LocateFrameAsync(CancellationToken ct)
    {
        if (!CanLocateFrame()) return;
        var target = new HilTraceTarget(_directory!, Selected!.Test.Log!, SelectedFrame!, _current?.Inputs.Dbcs);
        TraceHint = "正在核对用例日志…";
        try
        {
            var status = await _navigator!.OpenAsync(target, ct);
            if (!ct.IsCancellationRequested) TraceHint = status;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                TraceHint = ex is FileNotFoundException or DirectoryNotFoundException
                    ? "找不到运行时的 ASC 文件，请检查用例日志目录。"
                    : $"无法定位 · {ex.Message}";
        }
    }

    [ObservableProperty] private HilWaveComparisonViewModel? _waveComparison;

    public string WaveHint => _waveIssue ?? "对比上次通过时同一通道、同一报文的信号，并标记超差区间。";

    private void UpdateWaveTarget()
    {
        CloseWaves();
        _waveIssue = IsOffline ? OfflineWaveIssue() :
            !CanLocateFrame() ? "请选择有用例日志的失败帧。" :
            _matchedCase is null ? "当前步骤没有可比较的通过基线。" :
            _matchedCase.Log is null || string.IsNullOrWhiteSpace(_baselineDirectory)
                ? "上次通过没有可核验的 ASC。请在开启报文记录后保留一次完整通过结果。" : null;
        OnPropertyChanged(nameof(WaveHint));
        CompareWavesCommand.NotifyCanExecuteChanged();
    }

    private bool CanCompareWaves() => _waveIssue is null &&
        (IsOffline ? OfflineWaveIssue() is null : CanLocateFrame() && _matchedCase?.Log is not null);

    [RelayCommand(CanExecute = nameof(CanCompareWaves))]
    private async Task CompareWavesAsync()
    {
        if (!CanCompareWaves()) return;
        LocateFrameCommand.Cancel();
        if (IsOffline)
        {
            OpenOfflineWaves();
            return;
        }
        var frame = SelectedFrame!;
        var failed = new HilTraceTarget(_directory!, Selected!.Test.Log!, frame, _current!.Inputs.Dbcs)
        {
            Steps = HilWaveStep.ForCase(Selected.Test, Selected.Step!, frame.Handle)
        };
        var passed = new HilTraceTarget(_baselineDirectory!, _matchedCase!.Log!, frame, _previous!.Inputs.Dbcs)
        {
            Steps = HilWaveStep.ForCase(_matchedCase, _matchedStep!, frame.Handle)
        };
        var vm = new HilWaveComparisonViewModel(_navigator!, failed, passed, Selected.Title, Baseline);
        WaveComparison = vm;
        await vm.ApplyCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private void CloseWaves()
    {
        WaveComparison?.Cancel();
        WaveComparison = null;
    }

    internal void CancelPending()
    {
        LocateFrameCommand.Cancel();
        CloseWaves();
    }

    partial void OnSelectedChanged(HilFailedStep? value)
    {
        _matchedCase = null;
        _matchedStep = null;
        var issue = value is null ? null : Match(value, out _matchedCase, out _matchedStep);
        var previous = _matchedStep;
        if (SelectedFrame is null) UpdateFrameTarget();
        else SelectedFrame = null;
        PreviousActual = PreviousExpected = PreviousDuration = "—";
        if (value is null) { Comparison = ""; return; }
        if (issue is not null || previous is null)
        {
            Comparison = $"不可比较 · {issue}";
            return;
        }
        PreviousActual = previous.Actual ?? "—";
        PreviousExpected = previous.Expected ?? "—";
        PreviousDuration = $"{previous.ElapsedMs} ms";
        long delta = (long)value.Step!.ElapsedMs - previous.ElapsedMs;
        Comparison = $"步骤耗时变化 {delta:+0;-0;0} ms  ·  " +
            (IsOffline ? "离线复盘，时间以证据包中的记录为准" :
             value.Test.Log?.Steps is not null && _matchedCase?.Log?.Steps is not null
                ? "选中报文后可在波形对比中核验步骤边界"
                : "仅比较同一步骤，未对齐两次运行的总线时钟");
    }

    private string? Match(HilFailedStep failure, out HilReviewCase? matchedCase, out HilReviewStep? matchedStep)
    {
        matchedCase = null;
        matchedStep = null;
        if (_offline is not null)
        {
            var item = _offline.Session.Failures[failure.CaseIndex];
            matchedStep = item.Previous;
            return item.Issue;
        }
        if (failure.Step is not { } step) return "用例没有失败步骤记录";
        if (_blocked is not null) return _blocked;
        var id = failure.Test.Id;
        if (string.IsNullOrWhiteSpace(id) || _current!.Cases.Count(c => c.Id == id) != 1)
            return "本次用例 ID 缺失或重复";
        var cases = _previous!.Cases.Where(c => c.Id == id).Take(2).ToArray();
        if (cases.Length != 1 || !cases[0].Passed) return "上次通过记录中没有唯一匹配的用例";
        var candidates = cases[0].Steps.Where(step.SamePosition).Take(2).ToArray();
        if (candidates.Length != 1 || failure.Test.Steps.Count(step.SamePosition) != 1)
            return "步骤路径、迭代或通道不能唯一匹配";
        if (candidates[0].Status != StepStatus.Passed) return "基线步骤未执行或未通过";
        if (candidates[0].Expected != step.Expected) return "两次步骤的期望值不同";
        matchedCase = cases[0];
        matchedStep = candidates[0];
        return null;
    }
}
