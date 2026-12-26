using System.Windows;
using System.Windows.Threading;
using OxyPlot;
using OxyPlot.Axes;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class SignalChartViewModel
{
    /// <summary>
    /// Append a decoded sample for the given signal. The value is
    /// buffered and rendered on the next timer tick.
    /// <para>
    /// <b>Coalescing:</b> between two render ticks only the latest
    /// value per signal is kept. At ~8 kfps this discards ~265
    /// intermediate values per 33 ms window — visually
    /// indistinguishable on a 30-second chart.
    /// </para>
    /// </summary>
    /// <param name="signalKey">Unique key (channel + message + signal).</param>
    /// <param name="physicalValue">Decoded engineering value.</param>
    /// <param name="timestampMicroseconds">
    /// Frame timestamp in microseconds (monotonic).
    /// </param>
    public void AppendSample(
        SignalRowKey signalKey,
        double physicalValue,
        ulong timestampMicroseconds,
        SignalSampleFrame? frame = null)
    {
        if (!_seriesByKey.ContainsKey(signalKey)) return;

        _t0 ??= timestampMicroseconds;
        var relativeSeconds = (double)(timestampMicroseconds - _t0.Value) / 1_000_000.0;

        // Overwrite: only the latest value per signal survives between ticks.
        _pendingPoints[signalKey] = (relativeSeconds, physicalValue, frame);
    }

    /// <summary>按 series 与 X 坐标找最近带来源帧身份的样本。</summary>
    public bool TryGetNearestFrame(SignalRowKey key, double x, out SignalSampleFrame frame)
    {
        if (_seriesByKey.TryGetValue(key, out var series)
            && _framesByKey.TryGetValue(key, out var frames))
        {
            var bestIndex = -1;
            var bestDistance = double.MaxValue;
            for (var i = 0; i < series.Points.Count && i < frames.Count; i++)
            {
                if (frames[i] is null) continue;
                var distance = Math.Abs(series.Points[i].X - x);
                if (distance >= bestDistance) continue;
                bestDistance = distance;
                bestIndex = i;
            }
            if (bestIndex >= 0 && frames[bestIndex] is { } found)
            {
                frame = found;
                return true;
            }
        }
        frame = null!;
        return false;
    }

    /// <summary>在所有已绘曲线中找 X 最近的带来源帧身份样本。</summary>
    public bool TryGetNearestFrame(double x, out SignalRowKey key, out SignalSampleFrame frame)
    {
        var found = false;
        var bestDistance = double.MaxValue;
        key = default;
        frame = null!;
        foreach (var (candidate, series) in _seriesByKey)
        {
            if (!_framesByKey.TryGetValue(candidate, out var frames)) continue;
            var limit = Math.Min(series.Points.Count, frames.Count);
            for (var i = 0; i < limit; i++)
            {
                if (frames[i] is not { } candidateFrame) continue;
                var distance = Math.Abs(series.Points[i].X - x);
                if (distance >= bestDistance) continue;
                bestDistance = distance;
                key = candidate;
                frame = candidateFrame;
                found = true;
            }
        }
        return found;
    }

    /// <summary>
    /// Drain the sample buffer and append points to the
    /// <see cref="LineSeries"/>. Called by the render timer tick.
    /// Exposed as <c>internal</c> for direct invocation in tests.
    /// </summary>
    internal void DrainBufferForTest() => OnRenderTick(null, EventArgs.Empty);

    private void OnRenderTick(object? sender, EventArgs e)
    {
        if (_pendingPoints.Count == 0) return;

        // Snapshot and clear the buffer.
        var snapshot = new List<(SignalRowKey key, double x, double y, SignalSampleFrame? frame)>(_pendingPoints.Count);
        foreach (var (key, (x, y, frame)) in _pendingPoints)
            snapshot.Add((key, x, y, frame));
        _pendingPoints.Clear();

        foreach (var (key, x, y, frame) in snapshot)
        {
            if (!_seriesByKey.TryGetValue(key, out var series)) continue;

            series.Points.Add(new DataPoint(x, y));
            if (!_framesByKey.TryGetValue(key, out var frames))
            {
                frames = new List<SignalSampleFrame?>(series.Points.Count);
                _framesByKey[key] = frames;
            }
            while (frames.Count < series.Points.Count - 1) frames.Add(null);
            frames.Add(frame);

            // Trim oldest points if over cap.
            while (series.Points.Count > MaxPointsPerSeries)
            {
                series.Points.RemoveAt(0);
                if (frames.Count > 0) frames.RemoveAt(0);
            }
        }

        // Auto-scroll X axis to the rolling window.
        var now = snapshot.Max(s => s.x);
        var xAxis = PlotModel.Axes.FirstOrDefault(a => a.Position == AxisPosition.Bottom);
        if (xAxis != null)
        {
            xAxis.Minimum = Math.Max(0, now - WindowSeconds);
            xAxis.Maximum = Math.Max(WindowSeconds, now);
        }

        PlotModel.InvalidatePlot(true);
    }

    private void EnsureTimer()
    {
        if (_renderTimer != null) return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return; // test context — no timer

        _renderTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(RenderIntervalMs),
            DispatcherPriority.Normal,
            OnRenderTick,
            dispatcher);
    }

    private void StopTimer()
    {
        if (_renderTimer is null) return;
        _renderTimer.Stop();
        _renderTimer = null;
    }
}