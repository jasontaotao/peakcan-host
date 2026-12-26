using System.Windows;
using System.Windows.Threading;
using OxyPlot;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class SignalChartViewModel
{
    private readonly object _sampleLock = new();
    private readonly Dictionary<SignalRowKey, SampleBuffer> _buffers = new();
    private readonly List<(SignalRowKey Key, SampleBuffer Buffer)> _ready = [];

    // 采集线程只写缓冲，不访问 OxyPlot 或 UI 字典。每帧只进一次锁，
    // 具体的帧身份对象等到 UI 取走快照后再创建。
    internal void AppendDecodedSamples(List<(SignalEntry Entry, double Value)> samples)
    {
        lock (_sampleLock)
        {
            if (_buffers.Count == 0) return;
            foreach (var (entry, value) in samples)
            {
                if (_buffers.TryGetValue(entry.Key, out var buffer))
                    buffer.Add(new Sample(value, entry.TimestampMicroseconds, entry.FrameIdRaw));
            }
        }
    }

    /// <summary>Buffer a sample for the next render tick, preserving extrema.</summary>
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
        lock (_sampleLock)
        {
            if (_buffers.TryGetValue(signalKey, out var buffer))
                buffer.Add(new Sample(physicalValue, timestampMicroseconds, null, frame));
        }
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

    // 同一帧的多条信号具有相同时间戳。双击按屏幕距离拾取，避免总是选中第一路。
    internal bool TryGetMarkerFrame(ScreenPoint cursor, out SignalRowKey key, out SignalSampleFrame frame)
    {
        key = default;
        frame = null!;
        var area = PlotModel.PlotArea;
        if (area.Width <= 0 || area.Height <= 0 || !area.Contains(cursor)) return false;
        double best = 10;
        foreach (var (candidate, series) in _seriesByKey)
        {
            if (series is not SignalLineSeries { IsVisible: true } line ||
                line.GetNearestPoint(cursor, false) is not { } hit || !line.WasDrawn(hit.DataPoint)) continue;
            var distance = hit.Position.DistanceTo(cursor);
            if (distance > best || !area.Contains(hit.Position)) continue;
            best = distance;
            var index = (int)hit.Index;
            var frames = _framesByKey[candidate];
            key = candidate;
            frame = index >= 0 && index < frames.Count ? frames[index]! : null!;
        }
        return frame is not null;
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

    private bool _redrawPending;
    private int _cooldownTicks;

    internal void DrainBufferForTest() => OnRenderTick(null, EventArgs.Empty);

    private void OnRenderTick(object? sender, EventArgs e)
    {
        var changed = DrainSamples();
        var view = PlotModel.PlotView;
        var renderMs = (view as ISignalRenderTiming)?.LastRenderMilliseconds ?? 0;
        if (ShouldRedraw(changed, view is UIElement { IsVisible: true }, renderMs))
            PlotModel.InvalidatePlot(true);
    }

    // 采样始终按 33 ms 分批。多路叠图时降低整张 WPF 画布的重建频率，
    // 延迟的最后一批即使不再有新帧也会画出。隐藏后由视图在重新可见时补画。
    internal bool ShouldRedraw(bool changed, bool visible, double renderMs = 0)
    {
        _redrawPending = visible && (_redrawPending || changed);
        if (_cooldownTicks > 0)
        {
            _cooldownTicks--;
            return false;
        }
        if (!_redrawPending) return false;
        _redrawPending = false;
        // 密集尖峰或高 DPI 会增加绘制耗时。按上一帧估算，绘图目标占用约四分之一
        // 的 UI 时间，最多每 6 个采样周期刷新一次，不影响采样和缓存。
        var interval = SignalCount switch { <= 2 => 1, <= 8 => 2, _ => 3 };
        var byCost = (int)Math.Ceiling(4 * renderMs / RenderIntervalMs);
        _cooldownTicks = Math.Clamp(byCost, interval, 6) - 1;
        return true;
    }

    private bool DrainSamples()
    {
        // 所有信号共用本轮最早时间作为初始零点，与勾选顺序无关。
        ulong earliest = ulong.MaxValue;
        lock (_sampleLock)
        {
            foreach (var (key, buffer) in _buffers)
            {
                if (!buffer.TakeSnapshot()) continue;
                earliest = Math.Min(earliest, buffer.Ready[0].Timestamp);
                _ready.Add((key, buffer));
            }
        }
        if (_ready.Count == 0) return false;

        _t0 ??= earliest;
        var now = -1.0;
        foreach (var (key, buffer) in _ready)
        {
            var series = _seriesByKey[key];
            var points = series.Points;
            var frames = _framesByKey[key];
            foreach (var sample in buffer.Ready)
            {
                // 丢弃迟到的旧帧，避免无符号时间差下溢和折返连线。
                if (sample.Timestamp < _t0.Value) continue;
                double x = (sample.Timestamp - _t0.Value) / 1_000_000.0;
                if (points.Count != 0 && x < points[^1].X) continue;
                now = Math.Max(now, x);
                var frame = sample.FrameId is uint id
                    ? new SignalSampleFrame(key.Channel, id, key.IsExtended == true, sample.Timestamp, key.Message, key.Signal)
                    : sample.Frame;
                if (points.Count != 0 && x == points[^1].X)
                {
                    points[^1] = new DataPoint(x, sample.Value);
                    frames[^1] = frame;
                }
                else
                {
                    points.Add(new DataPoint(x, sample.Value));
                    frames.Add(frame);
                }
            }
            int excess = points.Count - MaxPointsPerSeries;
            if (excess > 0)
            {
                points.RemoveRange(0, excess);
                frames.RemoveRange(0, excess);
            }
        }
        _ready.Clear();
        if (now < 0) return false;
        _timeAxis.Maximum = Math.Max(_timeAxis.Maximum, now);
        _timeAxis.Minimum = _timeAxis.Maximum - WindowSeconds;

        return true;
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
        _cooldownTicks = 0;
        _redrawPending = false;
        _timeAxis.Minimum = 0;
        _timeAxis.Maximum = WindowSeconds;
        _renderTimer?.Stop();
        _renderTimer = null;
    }
}
