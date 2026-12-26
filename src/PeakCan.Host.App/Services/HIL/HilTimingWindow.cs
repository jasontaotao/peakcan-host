using System.IO;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Regression;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.Services.HilHistory;

internal readonly record struct HilMessageKey(uint Id, bool Extended, bool Fd)
{
    public override string ToString() =>
        (Extended ? $"0x{Id:X8} EXT" : $"0x{Id:X3} STD") + (Fd ? " FD" : "");
}

internal sealed record HilTimedFrame(HilMessageKey Key, long OffsetUs, long? IntervalUs, HilReviewFrame Frame, byte[] Payload);

internal sealed record HilTimingOrigin(string Suite, string Mode, DateTime CompletedUtc);

internal sealed record HilTimingWindow(string Label, HilTimingOrigin Origin, HilTraceFile? File, HilReviewDbc[]? Dbcs, HilStepTiming Bounds,
    HilReviewStep Step, HilTimedFrame[] Frames)
{
    // 发送计时与响应回调都是主机单调时钟。只用设备时刻核对回调对应的帧，不跨时钟相减。
    internal HilStepTraffic? Traffic => Bounds.Traffic;
    internal long? SendUs => Step.Kind is TestCaseStepKind.SendFrame or TestCaseStepKind.AssertResponseTime &&
        Traffic?.SendUs is >= 0 and { } us && us < (Step.ElapsedMs + 1L) * 1000 ? us : null;

    internal HilTimedFrame? ResponseFrame { get; } = FindResponse(Bounds, Step, Frames);
    internal long? ResponseUs => ResponseFrame is not null && SendUs.HasValue ? Traffic?.Response?.AfterUs : null;
    internal long? WaitUs => ResponseUs >= SendUs ? ResponseUs - SendUs : null;

    internal HilTraceTarget Target(HilTimedFrame frame) => File is { } local
        ? new(local.Directory, local.Log, frame.Frame, Dbcs)
        : throw new InvalidOperationException("离线证据不关联本机日志。");

    private static HilTimedFrame? FindResponse(HilStepTiming bounds, HilReviewStep step, HilTimedFrame[] frames)
    {
        if (step.Kind != TestCaseStepKind.AssertResponseTime || bounds.Traffic is not { Response: { } stamp } traffic ||
            stamp.Handle != bounds.Handle || stamp.AfterUs < 0 || stamp.AfterUs >= (step.ElapsedMs + 1L) * 1000)
            return null;
        var matches = frames.Where(f => f.Key.Id == traffic.Id && f.Key.Extended == traffic.Extended &&
            f.Frame.Microseconds == stamp.TimestampUs).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
}

internal static class HilTimingWindowReader
{
    // 每侧只保留选定步骤内的有效数据帧。超过上限时拒绝用截断窗口诊断周期。
    internal const int MaxFrames = 50_000;

    internal static async Task<HilTimingWindow> ReadAsync(string label, HilRunHistoryDto record, HilRunDetail detail,
        HilRegressionKey row, ReplayOptions limits, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var cases = detail.Cases.Where(c => c.Id == row.CaseId).Take(2).ToArray();
        if (cases.Length != 1 || row.Step is null)
            throw new InvalidDataException("找不到唯一的用例或步骤。");
        var test = cases[0];
        var matches = test.Steps.Select((step, i) => (step, i))
            .Where(x => x.step.Position == row.Step && !test.IsContainerSummary(x.i)).Take(2).ToArray();
        if (matches.Length != 1 || matches[0].step.Status != StepStatus.Passed)
            throw new InvalidDataException("找不到唯一的通过步骤。");
        var (selected, ordinal) = matches[0];
        if (string.IsNullOrWhiteSpace(record.CaseLogDirectory) || test.Log is not { } log)
            throw new InvalidDataException("未找到用例 ASC 记录，请在运行前开启「记录每 case 报文」。");
        if (HilWaveStep.ForStep(test, ordinal) is null || log.Steps is null)
            throw new InvalidDataException("没有可核验的步骤接收边界，或端口不一致。");
        var bounds = log.Steps[ordinal];
        var file = new HilTraceFile(record.CaseLogDirectory, log);
        var channel = file.RequireChannel(bounds.Handle);
        var frames = await ReadFramesAsync(file, channel, bounds, limits, ct).ConfigureAwait(false);
        var origin = new HilTimingOrigin(record.SuiteName, record.Mode, record.CompletedAtUtc.ToUniversalTime());
        return new(label, origin, file, detail.Inputs.Dbcs, bounds, selected, frames);
    }

    // 单步复盘和批量诊断共享同一套文件、通道和接收时钟校验。每个用例只需解析一次。
    internal static async Task VisitAsync(HilTraceFile file, ReplayOptions limits, Func<ushort, bool> include,
        Action<ReplayFrame, ulong> accept, CancellationToken ct)
    {
        await using var stream = await file.OpenVerifiedAsync(limits, ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        var previous = new Dictionary<ushort, ulong>();
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (!AscFormat.TryParseDataLine(line, out var frame, out _))
            {
                if (line.TrimStart() is [>= '0' and <= '9' or '-', ..])
                    throw new InvalidDataException("ASC 中存在无法解析的报文，无法核对接收间隔。");
                continue;
            }
            if (frame.IsTransmit == true || !include(frame.Channel)) continue;
            var relative = Math.Round(frame.Timestamp * 1_000_000);
            if (!double.IsFinite(relative) || Math.Abs(relative) > 9_007_199_254_740_991d)
                throw new InvalidDataException("ASC 时间戳超出可核验范围。");
            var absolute = (decimal)file.Log.OriginUs + (decimal)relative;
            if (absolute is < 0 or > ulong.MaxValue || previous.TryGetValue(frame.Channel, out var last) && absolute < last)
                throw new InvalidDataException("ASC 的端口接收时钟无效或发生回退。");
            var us = (ulong)absolute;
            previous[frame.Channel] = us;
            accept(frame, us);
        }
    }

    internal static bool InWindow(HilStepTiming bounds, ReplayFrame frame, ulong us) =>
        us >= bounds.StartUs && us <= bounds.EndUs && (us != bounds.StartUs || bounds.FromFirstFrame) &&
        (frame.Flags & (FrameFlags.Rtr | FrameFlags.ErrFrame)) == 0;

    private static async Task<HilTimedFrame[]> ReadFramesAsync(HilTraceFile file, ushort channel, HilStepTiming bounds,
        ReplayOptions limits, CancellationToken ct)
    {
        var result = new List<HilTimedFrame>();
        var last = new Dictionary<HilMessageKey, ulong>();
        var starts = 0;
        var ends = 0;
        await VisitAsync(file, limits, ch => ch == channel, (frame, us) =>
        {
            if (us == bounds.StartUs) starts++;
            if (us == bounds.EndUs) ends++;
            // 有前序报文时，起点是步骤开始前最近的帧。只有步骤内首帧作起点时才纳入统计。
            if (!InWindow(bounds, frame, us)) return;
            if (result.Count >= MaxFrames)
                throw new InvalidDataException("单侧窗口超过 50,000 帧，未进行截断对比。");
            var key = new HilMessageKey(frame.Id, frame.IsExtended, (frame.Flags & FrameFlags.Fd) != 0);
            long? interval = last.TryGetValue(key, out var prior) ? checked((long)(us - prior)) : null;
            last[key] = us;
            var raw = new HilReviewFrame(result.Count + 1, us, bounds.Handle, frame.Id, frame.IsExtended,
                frame.Flags.ToString(), BitConverter.ToString(frame.Data).Replace('-', ' '));
            result.Add(new(key, checked((long)(us - bounds.StartUs)), interval, raw, frame.Data));
        }, ct).ConfigureAwait(false);
        if (starts != 1 || ends != 1)
            throw new InvalidDataException("步骤接收边界在该 ASC 通道中缺失或不唯一。");
        return result.ToArray();
    }
}
