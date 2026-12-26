using PeakCan.HIL.Core;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Regression;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.Services.HilHistory;

/// <summary>只收集每个步骤的报文间隔，不为批量扫描保留原始字节。</summary>
internal sealed class HilBatchWindow(HilStabilityRow row, HilStepTiming bounds, ushort channel)
{
    internal HilStabilityRow Row { get; } = row;
    internal HilStepTiming Bounds { get; } = bounds;
    internal ushort Channel { get; } = channel;
    private readonly Dictionary<HilMessageKey, Intervals> _messages = [];
    private int _starts, _ends, _count;
    internal bool Verified => _starts == 1 && _ends == 1 && _count <= HilTimingWindowReader.MaxFrames;

    internal IEnumerable<(HilMessageKey Key, long Maximum)> Maxima()
    {
        foreach (var (key, stats) in _messages)
            if (stats.Count >= 3 && !stats.Duplicate) yield return (key, stats.Maximum);
    }

    private sealed class Intervals
    {
        internal int Count;
        internal bool Duplicate;
        internal long Maximum;
        internal ulong Previous;

        internal void Add(ulong us)
        {
            if (Count++ > 0)
            {
                Duplicate |= us == Previous;
                Maximum = Math.Max(Maximum, checked((long)(us - Previous)));
            }
            Previous = us;
        }
    }

    private void Observe(ReplayFrame frame, ulong us)
    {
        if (us == Bounds.StartUs) _starts++;
        if (us == Bounds.EndUs) _ends++;
        if (!HilTraceFile.InWindow(Bounds, frame, us) || ++_count > HilTimingWindowReader.MaxFrames) return;
        var key = new HilMessageKey(frame.Id, frame.IsExtended, (frame.Flags & FrameFlags.Fd) != 0);
        if (!_messages.TryGetValue(key, out var stats)) _messages.Add(key, stats = new());
        stats.Add(us);
    }

    internal static Task ScanAsync(HilTraceFile file, IEnumerable<HilBatchWindow> windows,
        ReplayOptions limits, CancellationToken ct) =>
        file.ScanAsync(windows.Select(w => new HilTraceWindow(w.Channel, w.Bounds.StartUs, w.Bounds.EndUs, w.Observe)), limits, ct);
}
