using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Services.HilHistory;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class HilTimingReviewViewModel
{
    private Message? _message;
    public string CurrentLabel => _analysis.Current.Label;
    public string? ReferenceLabel => _analysis.Reference?.Label;
    [ObservableProperty] private bool _signalsOpen;
    [ObservableProperty] private IReadOnlyList<Signal> _signals = [];
    [ObservableProperty] private Signal? _selectedSignal;
    [ObservableProperty] private string _tolerance = "0";
    [ObservableProperty] private string _signalStatus = "";
    [ObservableProperty] private HilWaveChart? _chart;

    public string SignalHint => SignalIssue() ?? "按步骤接收起点对齐，只比较当前窗口内的同名信号。";

    private string? SignalIssue()
    {
        if (_navigator is null || _analysis.Reference is not { } prior) return "需要可核验的对照轮。";
        if (SelectedFrame is not { Primary: true } anchor) return "请选择本轮帧，以确定信号复用分支。";
        if (SelectedMessage?.Data is not { Current.Frames.Length: >= 2, Reference.Frames.Length: >= 2 } message)
            return "两侧窗口至少各需两帧同格式的该报文。";
        var a = _analysis.Current.Target(anchor.Item);
        var b = prior.Target(message.Reference.Frames[0]);
        var hash = a.DbcForChannel(a.RequireChannel())?.Sha256;
        return hash is { Length: 64 } && b.DbcForChannel(b.RequireChannel())?.Sha256 == hash
            ? null : "两轮需要同一版本的通道 DBC。";
    }

    private bool CanOpenSignals() => SignalIssue() is null;

    [RelayCommand(CanExecute = nameof(CanOpenSignals))]
    private async Task OpenSignalsAsync(CancellationToken ct)
    {
        if (!CanOpenSignals() || _navigator is null || SelectedFrame is not { } frame ||
            _analysis.Reference is not { } prior || SelectedMessage is not { } message) return;
        LocateCommand.Cancel();
        Navigation = "正在核对通道 DBC…";
        try
        {
            var (definition, signals) = await _navigator.WaveReader.ResolveAsync(
                _analysis.Current.Target(frame.Item), prior.Target(message.Data.Reference.Frames[0]), ct);
            ct.ThrowIfCancellationRequested();
            _message = definition;
            Navigation = "";
            Signals = signals;
            SelectedSignal = signals[0];
            SignalsOpen = true;
            await ApplySignalCommand.ExecuteAsync(null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) Navigation = $"无法打开信号 · {ex.Message}";
        }
    }

    partial void OnSelectedSignalChanged(Signal? value)
    {
        Tolerance = "0";
        ClearChart();
    }

    partial void OnToleranceChanged(string value) => ClearChart();

    private void ClearChart()
    {
        ApplySignalCommand.Cancel();
        Chart = null;
        SignalStatus = "点击「应用」更新曲线。";
    }

    [RelayCommand]
    private async Task ApplySignalAsync(CancellationToken ct)
    {
        if (!SignalsOpen || SelectedSignal is not { } signal || _message is not { } message ||
            SelectedMessage is not { } frames || _analysis.Reference is not { } prior) return;
        if (!double.TryParse(Tolerance, NumberStyles.Float, CultureInfo.InvariantCulture, out var tolerance) ||
            !double.IsFinite(tolerance) || tolerance < 0)
        {
            SignalStatus = "请输入非负数作为信号容差。";
            return;
        }
        SignalStatus = "正在比较窗口内的信号…";
        try
        {
            var result = await Task.Run(() => HilWaveReader.CompareWindows(_analysis.Current, prior, frames.Data,
                message, signal, tolerance, ct), ct);
            ct.ThrowIfCancellationRequested();
            Chart = new HilWaveChart(result, -1);
            SignalStatus = result.MaxDelta is { } peak
                ? $"最大绝对差 {peak:G6} {signal.Unit} · 超差 {result.Differences.Count} 处" +
                    (result.Differences.Count > 0 ? " · 点击超差区间可返回本轮源帧。" : "")
                : "窗口内没有重叠的有效信号样本。";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) SignalStatus = $"无法比较 · {ex.Message}";
        }
    }

    [RelayCommand]
    private void LocateDifference(int index)
    {
        if (Chart?.Result is not { } result || index < 0 || index >= result.Differences.Count) return;
        var series = result.Failed;
        var at = series.AtOrBefore(result.Differences[index].StartUs);
        if (at < 0) return;
        var offset = series.Time(at);
        var hits = Frames.Where(f => f.Primary && f.Item.OffsetUs == offset).Take(2).ToArray();
        if (hits.Length != 1)
        {
            SignalStatus = "同一时刻的源帧不唯一，请返回报文手动核对。";
            return;
        }
        CloseSignals();
        SelectedFrame = hits[0];
    }

    [RelayCommand]
    private void CloseSignals()
    {
        OpenSignalsCommand.Cancel();
        ApplySignalCommand.Cancel();
        SignalsOpen = false;
        SelectedSignal = null;
        Signals = [];
        Chart = null;
        _message = null;
    }
}
