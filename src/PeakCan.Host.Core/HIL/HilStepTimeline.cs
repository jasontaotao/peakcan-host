using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;

namespace PeakCan.Host.Core.HIL;

/// <summary>Bus timestamps at step boundaries, keyed in the finalized log by StepResults ordinal.</summary>
public sealed record HilStepTiming(ushort Handle, ulong StartUs, ulong EndUs, bool FromFirstFrame = false)
{
    public HilStepTraffic? Traffic { get; init; }
}

/// <summary>Message identity and monotonic host timings in microseconds. No CAN payload is persisted here.</summary>
public sealed record HilStepTraffic(uint Id, bool Extended, long? SendUs = null, HilResponseStamp? Response = null);

/// <summary>AfterUs is relative to send invocation. TimestampUs is the receiving port's clock.</summary>
public sealed record HilResponseStamp(uint RequestId, bool RequestExtended, long AfterUs, ushort Handle, ulong TimestampUs);

/// <summary>按用例记录各端口最近一次接收时刻，不用主机耗时推算设备时钟。</summary>
public sealed class HilStepTimeline
{
    private readonly Lock _gate = new();
    private readonly Dictionary<ushort, (ulong First, ulong Last)> _clocks = [];
    private readonly HashSet<ushort> _rewound = [];
    private readonly Dictionary<StepResult, HilStepTiming> _pending = new(ReferenceEqualityComparer.Instance);

    public IReadOnlyDictionary<int, HilStepTiming>? Steps { get; private set; }

    // 在接收端推进时钟。不能等到后台解码队列写入 ASC，队列此时可能仍在处理上一步。
    public void Observe(CanFrame frame)
    {
        var handle = frame.Channel.Handle;
        var us = frame.Timestamp.TotalMicroseconds;
        lock (_gate)
        {
            if (_clocks.TryGetValue(handle, out var clock))
            {
                if (us < clock.Last) _rewound.Add(handle);
                _clocks[handle] = (clock.First, us);
            }
            else _clocks.Add(handle, (us, us));
        }
    }

    internal readonly record struct Boundary(HilStepTimeline Timeline, ushort? Handle, ulong? Start)
    {
        internal void End(StepResult result, HilStepTraffic? traffic = null) => Timeline.Record(this, result, traffic);
    }

    internal Boundary Begin(ushort? handle)
    {
        lock (_gate)
        {
            var id = handle ?? OnlyHandle();
            return new(this, handle, id is { } h && _clocks.TryGetValue(h, out var clock) ? clock.Last : null);
        }
    }

    private ushort? OnlyHandle() => _clocks.Count == 1 ? _clocks.Keys.First() : null;

    private void Record(Boundary start, StepResult result, HilStepTraffic? traffic)
    {
        lock (_gate)
        {
            if ((start.Handle ?? OnlyHandle()) is not { } handle || !_clocks.TryGetValue(handle, out var clock))
                return;
            // 若进步骤时尚未收到该端口的首帧，仅标记可观测的起点。
            _pending[result] = new(handle, start.Start ?? clock.First, clock.Last, start.Start is null) { Traffic = traffic };
        }
    }

    internal void Complete(IReadOnlyList<StepResult> results)
    {
        // 控制流容器结束时会插入子步骤之前，等结果顺序最终确定后再编号。
        var entries = new Dictionary<int, HilStepTiming>();
        lock (_gate)
        {
            for (var i = 0; i < results.Count; i++)
                if (_pending.TryGetValue(results[i], out var step) && !_rewound.Contains(step.Handle))
                    entries.Add(i, step);
            _pending.Clear();
        }
        Steps = entries.Count == 0 ? null : entries;
    }
}
