using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.Services.HilHistory;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class HilWaveComparisonViewModel : ObservableObject
{
    private readonly HilWaveReader _reader;
    private readonly HilTraceTarget _failed;
    private readonly HilTraceTarget _passed;
    private HilWavePair? _pair;
    private Dictionary<string, string> _units = [];
    private int _focus = -1;

    internal HilWaveComparisonViewModel(HilWaveReader reader, HilTraceTarget failed, HilTraceTarget passed,
        string title, string baseline)
    {
        _reader = reader;
        _failed = failed;
        _passed = passed;
        Title = $"{title}  ·  {failed.Frame.Port}  ·  {failed.Frame.Identifier}";
        Baseline = baseline;
    }

    public string Title { get; }
    public string Baseline { get; }
    public string Logs => $"失败  {_failed.Log.FileName}\n通过  {_passed.Log.FileName}";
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

    internal void Cancel() => ApplyCommand.Cancel();

    [RelayCommand]
    private async Task ApplyAsync(CancellationToken ct)
    {
        var signal = SelectedSignal;
        var alignMessage = Alignment == 1;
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
                var (message, signals) = await _reader.ResolveAsync(_failed, _passed, ct);
                ct.ThrowIfCancellationRequested();
                if (Signals.Count == 0)
                {
                    _units = signals.ToDictionary(s => s.Name, s => s.Unit, StringComparer.Ordinal);
                    Signals = signals.Select(s => s.Name).ToArray();
                }
                var selected = signal is null ? signals[0] : signals.Single(s => s.Name == signal);
                SelectedSignal = selected.Name;
                pair = await Task.Run(() => _reader.ReadAsync(_failed, _passed, message, selected, ct), ct);
            }
            // 仅改时间或容差时复用已经核验的样本。
            var result = await Task.Run(() => pair.Compare(alignMessage, offsetUs, limit, ct), ct);
            ct.ThrowIfCancellationRequested();
            _pair = pair;
            Display(result, -1);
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
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) Status = $"无法比较 · {ex.Message}";
        }
        finally { IsBusy = false; }
    }

    private bool HasDifferences() => Chart?.Result.Differences.Count > 0;
    private bool IsFocused() => _focus >= 0;

    [RelayCommand(CanExecute = nameof(HasDifferences))]
    private void NextDifference() => Move(1);

    [RelayCommand(CanExecute = nameof(HasDifferences))]
    private void PreviousDifference() => Move(-1);

    [RelayCommand(CanExecute = nameof(IsFocused))]
    private void ShowAll() => Display(Chart?.Result, -1);

    private void Move(int direction)
    {
        if (Chart?.Result is not { Differences.Count: > 0 } data) return;
        var n = data.Differences.Count;
        var i = _focus < 0 ? (direction > 0 ? 0 : n - 1) : (_focus + direction + n) % n;
        Display(data, i);
    }

    private void Display(HilWaveResult? data, int focus)
    {
        _focus = focus;
        Chart = data is null ? null : new HilWaveChart(data, focus);
        FocusText = data?.Differences.Count > 0 ? "使用「上一处」「下一处」放大查看超差区间。" : "";
        if (data is not null && focus >= 0)
        {
            var d = data.Differences[focus];
            FocusText = $"{focus + 1}/{data.Differences.Count}   ·   {d.StartUs / 1000.0:0.###} 至 {d.EndUs / 1000.0:0.###} ms   ·   峰值差 {d.Peak:G6} {Unit}";
        }
        NextDifferenceCommand.NotifyCanExecuteChanged();
        PreviousDifferenceCommand.NotifyCanExecuteChanged();
        ShowAllCommand.NotifyCanExecuteChanged();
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
