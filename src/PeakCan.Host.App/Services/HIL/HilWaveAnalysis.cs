namespace PeakCan.Host.App.Services.HilHistory;

internal readonly record struct HilSample(long Us, double Value);
internal readonly record struct HilDifference(long StartUs, long EndUs, double Peak);

/// <summary>保留 ASC 原始坐标。改变对齐方式时只平移时间轴，不重新采样。</summary>
internal sealed record HilWaveSeries(IReadOnlyList<HilSample> Points, long ShiftUs = 0)
{
    internal long Time(int i) => checked(Points[i].Us + ShiftUs);
    internal long First => Time(0);
    internal long Last => Time(Points.Count - 1);

    internal int AtOrBefore(long time)
    {
        var lo = 0;
        var hi = Points.Count;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (Time(mid) <= time) lo = mid + 1;
            else hi = mid;
        }
        return lo - 1;
    }

    internal double? ValueAt(long time)
    {
        if (time < First || time > Last) return null;
        var value = Points[AtOrBefore(time)].Value;
        return double.IsFinite(value) ? value : null;
    }
}

internal sealed record HilWavePair(string Signal, long AnchorUs, HilWaveSeries Failed, HilWaveSeries Passed)
{
    internal HilWaveResult Compare(bool alignMessage, long offsetUs, double tolerance, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var shift = checked((alignMessage ? Failed.First - Passed.First : 0L) + offsetUs);
        var a = Failed with { ShiftUs = checked(-AnchorUs) };
        var b = Passed with { ShiftUs = checked(shift - AnchorUs) };
        // 横轴零点为用户选中的失败帧。只在两条阶梯曲线共同覆盖的部分比较，
        // 任一侧出现缺口便中断区间。最后一个采样点也要核对，但不向后延伸。
        var time = Math.Max(a.First, b.First);
        var end = Math.Min(a.Last, b.Last);
        int i = a.AtOrBefore(time), j = b.AtOrBefore(time);
        var spans = new List<HilDifference>();
        double? peak = null;
        while (time <= end)
        {
            ct.ThrowIfCancellationRequested();
            var next = Math.Min(i + 1 < a.Points.Count ? a.Time(i + 1) : end,
                j + 1 < b.Points.Count ? b.Time(j + 1) : end);
            var delta = Math.Abs(a.Points[i].Value - b.Points[j].Value);
            if (double.IsFinite(delta))
            {
                peak = Math.Max(peak ?? 0, delta);
                if (delta > tolerance)
                {
                    if (spans.Count > 0 && spans[^1].EndUs == time)
                        spans[^1] = new(spans[^1].StartUs, next, Math.Max(spans[^1].Peak, delta));
                    else
                        spans.Add(new(time, next, delta));
                }
            }
            if (time == end) break;
            time = next;
            if (a.Time(i + 1) == time) i++;
            if (b.Time(j + 1) == time) j++;
        }
        return new(a, b, shift, peak, spans);
    }
}

internal sealed record HilWaveResult(HilWaveSeries Failed, HilWaveSeries Passed, long BaselineShiftUs,
    double? MaxDelta, IReadOnlyList<HilDifference> Differences);
