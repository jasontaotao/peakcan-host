using OxyPlot;
using OxyPlot.Series;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class SignalChartViewModel
{
    /// <summary>
    /// Raise change notifications for the count-derived properties so the
    /// toolbar buttons (ExportChartCsv / ClearChart CanExecute) and the chart
    /// visibility binding re-evaluate. Before F1-2 these were non-observable,
    /// so the export button stayed disabled after signals were plotted.
    /// </summary>
    private void RaiseSeriesCountChanged()
    {
        OnPropertyChanged(nameof(HasSignals));
        OnPropertyChanged(nameof(SignalCount));
    }

    /// <summary>
    /// Add a signal to the chart. Creates a new <see cref="LineSeries"/>
    /// with the next palette color. No-op if the signal is already
    /// charted.
    /// </summary>
    /// <param name="signalKey">Unique key (channel + message + signal).</param>
    /// <param name="displayName">Legend label (signal name).</param>
    public void AddSignal(SignalRowKey signalKey, string displayName)
    {
        if (_seriesByKey.ContainsKey(signalKey)) return;

        var color = Palette[_nextColorSlot % Palette.Length];
        _nextColorSlot++;

        var series = new SignalLineSeries
        {
            Title = displayName,
            Color = color,
            StrokeThickness = 1.5,
            LineJoin = LineJoin.Round,
            // OxyPlot 的 MarkerSize 是半径，Trace Viewer 的 6 是直径。
            MarkerType = MarkerType.Circle,
            MarkerSize = 3,
            MarkerFill = color,
            MarkerStroke = color,
            MarkerStrokeThickness = 0,
            CanTrackerInterpolatePoints = false,
            MinimumSegmentLength = 0,
        };

        _seriesByKey[signalKey] = series;
        _framesByKey[signalKey] = [];
        lock (_sampleLock) _buffers.Add(signalKey, new SampleBuffer());
        _displayNames[signalKey] = displayName;
        PlotModel.Series.Add(series);
        EnsureTimer();
        PlotModel.InvalidatePlot(false);
        RaiseSeriesCountChanged();
    }

    /// <summary>
    /// Remove a signal from the chart. No-op if the key is unknown.
    /// </summary>
    public void RemoveSignal(SignalRowKey signalKey)
    {
        if (!_seriesByKey.TryGetValue(signalKey, out var series)) return;

        PlotModel.Series.Remove(series);
        _seriesByKey.Remove(signalKey);
        _displayNames.Remove(signalKey);
        lock (_sampleLock) _buffers.Remove(signalKey);
        _framesByKey.Remove(signalKey);

        if (_seriesByKey.Count == 0)
        {
            StopTimer();
            _t0 = null;
        }

        PlotModel.InvalidatePlot(false);
        RaiseSeriesCountChanged();
    }
    /// <summary>
    /// Remove all signals and clear the chart. Called on DBC reload.
    /// </summary>
    public void Reset()
    {
        StopTimer();
        PlotModel.Series.Clear();
        _seriesByKey.Clear();
        _displayNames.Clear();
        lock (_sampleLock) _buffers.Clear();
        _framesByKey.Clear();
        _t0 = null;
        _nextColorSlot = 0;
        PlotModel.InvalidatePlot(false);
        RaiseSeriesCountChanged();
    }

}
