using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class TraceViewerViewModel
{
    [ObservableProperty] private int _selectedRawFrameIndex = -1;
    [ObservableProperty] private bool _isRawFrameDetailsVisible = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasRawFrameSignals))]
    private IReadOnlyList<string> _rawFrameSignals = [];
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(PlotRawFrameSignalCommand))]
    private string? _rawFrameSignal;
    private (string Key, double Timestamp)? _pendingFramePlot;

    public bool HasRawFrameSignals => RawFrameSignals.Count > 0;

    private ReplayFrame? SelectedRawFrame()
    {
        var offset = (RawFramePageNumber - 1) * RawFramePageSize + SelectedRawFrameIndex;
        if (SelectedRawFrameIndex < 0 || offset >= _rawFilteredIndexes.Count ||
            !ReferenceEquals(_rawFrames, _masterService?.LoadedFrames)) return null;
        return _rawFrames[_rawFilteredIndexes[offset]];
    }

    partial void OnRawFrameRowsChanging(System.Collections.ObjectModel.ObservableCollection<RawFrameRow> value)
        => SelectedRawFrameIndex = -1;

    partial void OnSelectedRawFrameIndexChanged(int value)
    {
        var message = SelectedRawFrame() is { } frame
            ? _rawDbcs[frame.Channel].Find(frame.Id, frame.IsExtended) : null;
        RawFrameSignals = message?.Signals.Select(s => s.Name).ToArray() ?? [];
        RawFrameSignal = RawFrameSignals.Count > 0 ? RawFrameSignals[0] : null;
    }

    private bool CanPlotRawFrameSignal() => RawFrameSignal is not null && !IsRawFrameScanning;

    [RelayCommand(CanExecute = nameof(CanPlotRawFrameSignal))]
    private void PlotRawFrameSignal()
    {
        if (IsRawFrameScanning || SelectedRawFrame() is not { } frame || RawFrameSignal is not { } signal) return;
        var channel = new ChannelId(frame.Channel);
        var dbc = _rawDbcs[frame.Channel];
        if (!ReferenceEquals(dbc.Document, WatchDbc(MasterSourceId, channel)) ||
            dbc.Find(frame.Id, frame.IsExtended) is not { } message) return;
        var rows = AddToWatchForPickerAll(message.Id, signal, MasterSourceId, channel);
        if (rows.Count == 0) return;
        // 新曲线的 Plot 到 Loaded 才存在，先记下它应当显示的时间范围。
        var key = TraceChartSeries.BuildEffectiveKey(MasterSourceId, message.Name, rows[0].SignalKey, channel);
        _pendingFramePlot = TryGetPlot(key, out _) ? null : (key, frame.Timestamp);
        FinalizePickerAdds(rows);
        RightPanelSelectedIndex = 0;
        FocusFrameTime(frame.Timestamp);
    }

    private void FocusFrameTime(double timestamp)
    {
        IsGreenLineVisible = true;
        RefreshAtAnchor(timestamp);
        var (min, max) = FrameRange(timestamp);
        ChartViewModel.SyncXAxis(min, max);
    }

    private (double Min, double Max) FrameRange(double timestamp)
    {
        var first = _rawFrames[0].Timestamp;
        var last = _rawFrames[^1].Timestamp;
        var margin = Math.Clamp((last - first) * 0.04, 0.001, 0.1);
        return (Math.Max(timestamp - 1, first - margin), Math.Min(timestamp + 1, last + margin));
    }

    internal bool ApplyPendingFrameFocus(string key, ScottPlot.Plot plot)
    {
        if (_pendingFramePlot is not { } pending || pending.Key != key) return false;
        _pendingFramePlot = null;
        if (AnchorTimestampSeconds != pending.Timestamp || SelectedRawFrame()?.Timestamp != pending.Timestamp)
            return false;
        var (min, max) = FrameRange(pending.Timestamp);
        plot.Axes.SetLimitsX(min, max);
        return true;
    }

    internal async Task<string> LocateRawFrameAsync(TraceSource source, int index, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_disposed || !Sources.Contains(source))
            throw new InvalidOperationException("日志已卸载，请重试。");
        // 切换主时钟、清除筛选和展开面板只触发一次扫描。保留其他来源和关注行。
        CancelRawFrameWorkAndClear();
        _rawSuppressSchedule = true;
        try
        {
            if (MasterSourceId != source.SourceId) SetMaster(source.SourceId);
            else RebuildJ1939ViewsCommand.Execute(null);
            ClearRawFrameFilter();
            IsRawFrameDetailsVisible = false;
            IsRawFramesExpanded = true;
        }
        finally { _rawSuppressSchedule = false; }

        var applied = await RefreshRawFramesAsync(ct, index);
        ct.ThrowIfCancellationRequested();
        if (!applied || _disposed || MasterSourceId != source.SourceId)
            return "查看器状态已变化，请重新定位。";

        SelectedRawFrameIndex = index % RawFramePageSize;
        var frame = _rawFrames[index];
        ChannelDbc.Selected = ChannelDbc.Choices.FirstOrDefault(c => c.Handle == frame.Channel);
        FocusFrameTime(frame.Timestamp);
        ErrorMessage = null;
        var hint = HasRawFrameSignals ? "可选择信号查看曲线" :
            _rawDbcs[frame.Channel].Document is null ? "运行时 DBC 缺失或已变化，仅显示原始帧" : "该帧无可用信号";
        StatusMessage = $"HIL · 已定位第 {index + 1} 帧 · {FormatRawFrameChannel(frame.Channel)} · {frame.Timestamp:F6} s · {hint}";
        return StatusMessage;
    }
}
