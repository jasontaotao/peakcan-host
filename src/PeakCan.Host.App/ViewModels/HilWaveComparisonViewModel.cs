using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.Services.HilHistory;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class HilWaveComparisonViewModel : ObservableObject
{
    private readonly HilTraceNavigator? _navigator;
    private bool _initialAlignment = true;
    private readonly HilTraceTarget? _failed;
    private readonly HilTraceTarget? _passed;
    private long _appliedOffsetUs;
    private double _appliedTolerance;
    private HilWavePair? _pair;
    private Dictionary<string, string> _units = [];
    private int _focus = -1;

    internal HilWaveComparisonViewModel(HilTraceNavigator navigator, HilTraceTarget failed, HilTraceTarget passed,
        string title, string baseline)
    {
        _navigator = navigator;
        _failed = failed;
        _passed = passed;
        Title = $"{title}  ·  {failed.Frame.Port}  ·  {failed.Frame.Identifier}";
        Baseline = baseline;
    }

    internal HilWaveComparisonViewModel(HilEvidenceDocument document, string title, HilReviewFrame frame, string baseline)
    {
        var wave = document.Session.Wave!;
        Title = $"{title}  ·  {frame.Port}  ·  {frame.Identifier}";
        Baseline = baseline;
        IsBusy = true;
        Signals = [wave.Signal];
        SelectedSignal = wave.Signal;
        Unit = wave.Unit;
        CanAlignStep = document.Result!.Failed.Target is not null && document.Result.Passed.Target is not null;
        Alignment = (int)wave.Alignment;
        OffsetMs = (wave.OffsetUs / 1000m).ToString(CultureInfo.InvariantCulture);
        Tolerance = wave.Tolerance.ToString(CultureInfo.InvariantCulture);
        IsBusy = false;
        Present(document.Result!, wave.Focus);
    }

    internal HilEvidenceWave CaptureEvidence()
    {
        if (IsBusy || Chart is null || _pair is null || SelectedSignal != _pair.Signal)
            throw new InvalidOperationException("请先应用波形设置，或返回报文后只导出步骤和关联帧。");
        return new(HilEvidenceSession.Safe(_pair.Signal)!, HilEvidenceSession.Safe(Unit)!, _pair.AnchorUs,
            (HilWaveAlignment)Alignment, _appliedOffsetUs, _appliedTolerance, _focus,
            HilEvidenceSeries.Capture(_pair.Failed), HilEvidenceSeries.Capture(_pair.Passed));
    }

    public bool IsOffline => _navigator is null;
    public bool IsLocal => !IsOffline;
    public string? OfflineParameters => IsOffline
        ? $"{SelectedSignal} {Unit}  ·  {((HilWaveAlignment)Alignment).Caption()}对齐  ·  通过偏移 {OffsetMs} ms  ·  容差 {Tolerance} {Unit}"
        : null;
    public string Title { get; }
    public string Baseline { get; }
    public string Logs => IsOffline ? "离线样本，不依赖原始日志" :
        $"失败  {_failed!.Log.FileName}\n通过  {_passed!.Log.FileName}";
    [ObservableProperty] private IReadOnlyList<string> _signals = [];
    [ObservableProperty] private string? _selectedSignal;
    [ObservableProperty] private int _alignment;
    [ObservableProperty] private string _offsetMs = "0";
    [ObservableProperty] private string _tolerance = "0";
    [ObservableProperty] private string _unit = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _readout = "";
    [ObservableProperty] private string _focusText = "";
    [ObservableProperty] private HilWaveChart? _chart;
    [ObservableProperty] private bool _canAlignStep;
    [ObservableProperty] private HilWaveEvidence? _evidence;
    [ObservableProperty] private string _navigationHint = "";
    [ObservableProperty] private string _timelineHint = "";

    partial void OnSelectedSignalChanged(string? value)
    {
        Unit = value is not null && _units.TryGetValue(value, out var unit) ? unit : "";
        if (IsBusy) return;
        // 不把上一信号的工程量容差带到另一信号。
        Tolerance = "0";
        MarkEdited();
    }

    partial void OnAlignmentChanged(int value) => MarkEdited();
    partial void OnOffsetMsChanged(string value) => MarkEdited();
    partial void OnToleranceChanged(string value) => MarkEdited();

    private void MarkEdited()
    {
        if (IsBusy) return;
        Display(null, -1);
        Status = "设置已更改，点击「应用」重新比较。";
        Readout = "";
    }

    internal void Cancel()
    {
        ApplyCommand.Cancel();
        LocateSampleCommand.Cancel();
    }

    [RelayCommand(CanExecute = nameof(IsLocal))]
    private async Task ApplyAsync(CancellationToken ct)
    {
        if (_navigator is null || _failed is null || _passed is null) return;
        var reader = _navigator.WaveReader;
        var signal = SelectedSignal;
        Display(null, -1);
        Readout = "";
        if (!decimal.TryParse(OffsetMs, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) ||
            Math.Abs(ms) > 1_000_000_000_000m || decimal.Round(ms, 3) != ms)
        {
            Status = "通过偏移请输入毫秒数，最多三位小数。";
            return;
        }
        if (!double.TryParse(Tolerance, NumberStyles.Float, CultureInfo.InvariantCulture, out var limit)
            || !double.IsFinite(limit) || limit < 0)
        {
            Status = "容差须为非负数，单位与信号相同。";
            return;
        }
        var offsetUs = (long)(ms * 1000);
        IsBusy = true;
        Status = "正在核对两个用例的日志和 DBC…";
        try
        {
            var pair = _pair;
            if (pair is null || pair.Signal != signal)
            {
                _pair = null;
                // 先列出可选信号。即使通过日志没有当前复用分支，仍能切到其他信号。
                var (message, signals) = await reader.ResolveAsync(_failed, _passed, ct);
                ct.ThrowIfCancellationRequested();
                if (Signals.Count == 0)
                {
                    _units = signals.ToDictionary(s => s.Name, s => s.Unit, StringComparer.Ordinal);
                    Signals = signals.Select(s => s.Name).ToArray();
                }
                var selected = signal is null ? signals[0] : signals.Single(s => s.Name == signal);
                SelectedSignal = selected.Name;
                pair = await Task.Run(() => reader.ReadAsync(_failed, _passed, message, selected, ct), ct);
            }
            ct.ThrowIfCancellationRequested();
            CanAlignStep = pair.CanAlignStep;
            if (_initialAlignment)
            {
                if (CanAlignStep) Alignment = (int)HilWaveAlignment.Step;
                _initialAlignment = false;
            }
            // 仅改时间或容差时复用已经核验的样本。
            var alignment = (HilWaveAlignment)Alignment;
            var result = await Task.Run(() => pair.Compare(alignment, offsetUs, limit, ct), ct);
            ct.ThrowIfCancellationRequested();
            _pair = pair;
            _appliedOffsetUs = offsetUs;
            _appliedTolerance = limit;
            Present(result, -1);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) Status = $"无法比较 · {ex.Message}";
        }
        finally { IsBusy = false; }
    }

    private void Present(HilWaveResult result, int focus)
    {
        Display(result, focus);
        var suffix = string.IsNullOrEmpty(Unit) ? "" : " " + Unit;
        var shift = result.BaselineShiftUs / 1000.0;
        Status = result.MaxDelta is { } peak
            ? $"超差 {result.Differences.Count} 处  ·  最大绝对差 {peak:G6}{suffix}  ·  通过曲线总偏移 {shift:+0.###;-0.###;0} ms"
            : "没有重叠的有效样本，请调整对齐方式或通过偏移。";
        static string Format(double? value) => value?.ToString("G6", CultureInfo.CurrentCulture) ?? "—";
        var a = result.Failed.ValueAt(0);
        var b = result.Passed.ValueAt(0);
        Readout = $"所选帧 0 ms   ·   失败 {Format(a)}   ·   通过 {Format(b)}   ·   失败 − 通过 {Format(a - b)}{suffix}";
    }

    private bool HasDifferences() => Chart?.Result.Differences.Count > 0;
    private bool IsFocused() => _focus >= 0;

    [RelayCommand(CanExecute = nameof(HasDifferences))]
    private void NextDifference() => Move(1);

    [RelayCommand(CanExecute = nameof(HasDifferences))]
    private void PreviousDifference() => Move(-1);

    [RelayCommand(CanExecute = nameof(IsFocused))]
    private void ShowAll() => Display(Chart?.Result, -1);

    [RelayCommand]
    private void FocusDifference(int index)
    {
        if (Chart?.Result is { } result && index >= 0 && index < result.Differences.Count)
            Display(result, index);
    }

    private bool CanLocateSample(string? run) => !IsOffline && Evidence is not null && run is "failed" or "passed";

    [RelayCommand(CanExecute = nameof(CanLocateSample))]
    private async Task LocateSampleAsync(string? run, CancellationToken ct)
    {
        if (!CanLocateSample(run) || Evidence is not { } evidence ||
            _navigator is null || _failed is null || _passed is null) return;
        var target = run == "failed" ? _failed with { SampleUs = evidence.FailedUs }
            : _passed with { SampleUs = evidence.PassedUs };
        NavigationHint = "正在核对原始帧…";
        try
        {
            var status = await _navigator.OpenAsync(target, ct);
            if (!ct.IsCancellationRequested) NavigationHint = status;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) NavigationHint = $"无法定位 · {ex.Message}";
        }
    }

    private void Move(int direction)
    {
        if (Chart?.Result is not { Differences.Count: > 0 } data) return;
        var n = data.Differences.Count;
        var i = _focus < 0 ? (direction > 0 ? 0 : n - 1) : (_focus + direction + n) % n;
        Display(data, i);
    }

    private void Display(HilWaveResult? data, int focus)
    {
        LocateSampleCommand.Cancel();
        NavigationHint = "";
        _focus = focus;
        Chart = data is null ? null : new HilWaveChart(data, focus);
        Evidence = null;
        TimelineHint = data is null ? "" : !CanAlignStep ? "缺少两侧可核验的步骤边界，可按首帧对齐。" :
            data.Failed.Target!.FromFirstFrame || data.Passed.Target!.FromFirstFrame
                ? "步骤开始前未收到报文，起点取步骤内首帧。"
                : "步骤边界取执行开始、结束时同通道最近的接收帧。";
        FocusText = data?.Differences.Count > 0 ? "点击超差区间，或用「上一处」「下一处」查看报文与步骤。" : "";
        if (data is not null && focus >= 0)
        {
            var d = data.Differences[focus];
            Evidence = new HilWaveEvidence(data, d.StartUs, Unit);
            FocusText = $"{focus + 1}/{data.Differences.Count}   ·   {d.StartUs / 1000.0:0.###} 至 {d.EndUs / 1000.0:0.###} ms   ·   峰值差 {d.Peak:G6} {Unit}";
        }
        NextDifferenceCommand.NotifyCanExecuteChanged();
        PreviousDifferenceCommand.NotifyCanExecuteChanged();
        ShowAllCommand.NotifyCanExecuteChanged();
        LocateSampleCommand.NotifyCanExecuteChanged();
    }
}

public sealed class HilWaveChart
{
    internal HilWaveResult Result { get; }
    internal double LeftUs { get; }
    internal double RightUs { get; }

    internal HilWaveChart(HilWaveResult result, int focus)
    {
        Result = result;
        double left = Math.Min(result.Failed.First, result.Passed.First);
        double right = Math.Max(result.Failed.Last, result.Passed.Last);
        foreach (var series in new[] { result.Failed, result.Passed })
        {
            foreach (var step in series.Steps)
            {
                left = Math.Min(left, step.StartUs + series.ShiftUs);
                right = Math.Max(right, step.EndUs + series.ShiftUs);
            }
        }
        var padding = Math.Max(1, (right - left) * 0.035);
        if (focus >= 0)
        {
            var span = result.Differences[focus];
            left = span.StartUs;
            right = span.EndUs;
            if (right > left) padding = Math.Max(1, (right - left) * 0.3);
        }
        LeftUs = left - padding;
        RightUs = right + padding;
    }
}
