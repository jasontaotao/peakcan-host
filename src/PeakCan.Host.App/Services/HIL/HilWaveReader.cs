using System.IO;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.Services.HilHistory;

/// <summary>独立读取两个用例的选定信号，不向 Trace Viewer 注册来源，也不改变全局 DBC。</summary>
internal sealed class HilWaveReader(DbcService dbc, ReplayOptions limits)
{
    internal async Task<(Message Message, Signal[] Signals)> ResolveAsync(
        HilTraceTarget failed, HilTraceTarget passed, CancellationToken ct)
    {
        var channel = failed.RequireChannel();
        var baselineChannel = passed.RequireChannel();
        var entry = failed.DbcForChannel(channel);
        var baseline = passed.DbcForChannel(baselineChannel);
        if (entry?.Sha256 is not { Length: 64 } || baseline?.Sha256 != entry.Sha256)
            throw new InvalidDataException("两次运行缺少同版本的通道 DBC，无法比较信号。");
        var path = entry.Path;
        if (!Path.IsPathFullyQualified(path) || Path.GetPathRoot(path)?.Length != 3 ||
            !string.Equals(Path.GetExtension(path), ".dbc", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("通道 DBC 路径无效。");
        var loader = dbc.CreateStagingClone();
        await loader.LoadAsync(path, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (loader.Current is not { } doc || loader.ContentHash != entry.Sha256)
            throw new InvalidDataException("运行时 DBC 缺失、已变化或无法解析。");

        var frame = failed.Frame;
        var id = frame.Extended ? frame.Id | 0x8000_0000u : frame.Id;
        if (!doc.MessagesById.TryGetValue(id, out var message))
            throw new InvalidDataException("通道 DBC 未定义该 CAN ID 和帧格式。");
        var data = Convert.FromHexString(frame.Hex.Replace(" ", "", StringComparison.Ordinal));
        if (!Enum.TryParse<FrameFlags>(frame.Flags, out var flags) || !ValidPayload(message, flags, data))
            throw new InvalidDataException("所选帧没有有效数据或 DLC 与 DBC 不符。");
        var signals = message.Signals.Where(s => IsActive(message, s, data)).ToArray();
        if (signals.Length == 0) throw new InvalidDataException("该帧没有可比较的有效信号。");
        return (message, signals);
    }

    internal async Task<HilWavePair> ReadAsync(HilTraceTarget failed, HilTraceTarget passed,
        Message message, Signal signal, CancellationToken ct)
    {
        var a = await ReadSeriesAsync(failed, failed.RequireChannel(), message, signal, true, ct).ConfigureAwait(false);
        var b = await ReadSeriesAsync(passed, passed.RequireChannel(), message, signal, false, ct).ConfigureAwait(false);
        return new(signal.Name, failed.AnchorUs, a, b);
    }

    private async Task<HilWaveSeries> ReadSeriesAsync(HilTraceTarget target, ushort channel, Message message,
        Signal signal, bool isFailure, CancellationToken ct)
    {
        var label = isFailure ? "本次失败" : "上次通过";
        try
        {
            await using var file = await target.OpenVerifiedAsync(limits, ct).ConfigureAwait(false);
            using var reader = new StreamReader(file);
            var points = new List<HilSample>();
            // 只存待核对的边界，避免为整份 ASC 建时间戳索引。边界帧可以是该总线的其他 ID。
            // 多个步骤可以共用同一帧。同一端口有多帧落在该微秒时无法唯一核验边界。
            var boundaries = new Dictionary<long, int>();
            foreach (var step in target.Steps)
            {
                boundaries.TryAdd(step.StartUs, 0);
                boundaries.TryAdd(step.EndUs, 0);
            }
            var anchors = 0;
            var ordered = true;
            // 逐行解码，仅保留选定信号，避免在 32 位宿主中同时保留两个完整帧表。
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                ct.ThrowIfCancellationRequested();
                if (!AscFormat.TryParseDataLine(line, out var frame, out _) ||
                    frame.Channel != channel || frame.IsTransmit == true) continue;
                var us = checked((long)Math.Round(frame.Timestamp * 1_000_000));
                if (boundaries.TryGetValue(us, out var count)) boundaries[us] = count + 1;
                if (!target.MatchesSignal(frame, channel)) continue;
                if (isFailure && target.Matches(frame, channel)) anchors++;
                var value = Decode(message, signal, frame.Flags, frame.Data);
                if (points.Count > 0 && points[^1].Us > us) ordered = false;
                points.Add(new(us, value));
            }
            if (isFailure && anchors != 1)
                throw new InvalidDataException("所选帧在日志中缺失或不唯一。");
            if (!ordered) points.Sort(static (a, b) => a.Us.CompareTo(b.Us));
            var series = Normalize(points, message.GenMsgCycleTimeMs, ct);
            if (isFailure && series.ValueAt(target.AnchorUs) is null)
                throw new InvalidDataException("所选时刻存在冲突或无有效值。");
            return series with
            {
                Steps = target.Steps.Where(s => boundaries[s.StartUs] == 1 && boundaries[s.EndUs] == 1).ToArray()
            };
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"{label} · {target.Log.FileName} · {ex.Message}", ex);
        }
    }

    // 耗时复盘复用已核验的帧。两侧都已换算到各自的步骤起点，不引入窗口外的保持值。
    internal static HilWaveResult CompareWindows(HilTimingWindow current, HilTimingWindow prior, HilTimingMessage frames,
        Message message, Signal signal, double tolerance, CancellationToken ct)
    {
        HilWaveSeries Read(HilTimingWindow window, HilTimedFrame[] source)
        {
            var samples = new List<HilSample>(source.Length);
            foreach (var frame in source)
            {
                ct.ThrowIfCancellationRequested();
                var flags = frame.Key.Fd ? FrameFlags.Fd : FrameFlags.None;
                samples.Add(new(frame.OffsetUs, Decode(message, signal, flags, frame.Payload)));
            }
            var series = Normalize(samples, message.GenMsgCycleTimeMs, ct);
            var end = checked((long)(window.Bounds.EndUs - window.Bounds.StartUs));
            return series with { Steps = [new(window.Step, 0, end, true, window.Bounds.FromFirstFrame)] };
        }

        var pair = new HilWavePair(signal.Name, 0, Read(current, frames.Current.Frames), Read(prior, frames.Reference.Frames));
        return pair.Compare(HilWaveAlignment.Step, 0, tolerance, ct);
    }

    private static double Decode(Message message, Signal signal, FrameFlags flags, byte[] data) =>
        ValidPayload(message, flags, data) && IsActive(message, signal, data)
            ? SignalDecoder.Decode(data, signal) : double.NaN;

    private static bool ValidPayload(Message message, FrameFlags flags, byte[] data) =>
        (flags & (FrameFlags.ErrFrame | FrameFlags.Rtr)) == 0 && data.Length >= message.Dlc &&
        (data.Length == message.Dlc || (flags & FrameFlags.Fd) != 0);

    private static bool IsActive(Message message, Signal signal, byte[] data) =>
        !signal.IsMultiplexed || (message.MultiplexorSignalIndex is { } index &&
            index < message.Signals.Count && signal.MultiplexValue is { } branch &&
            SignalDecoder.DecodeRaw(data, message.Signals[index]) == branch);

    internal static HilWaveSeries Normalize(List<HilSample> points, uint? cycleMs, CancellationToken ct)
    {
        // 同一微秒内的冲突值无法确定先后，按缺口处理。超过三个标称周期停止保持旧值。
        var limit = cycleMs is > 0 ? cycleMs.Value * 3000L : long.MaxValue;
        // 常规日志已经有序且采样连续，无需再复制整条曲线。
        List<HilSample>? adjusted = null;
        for (var i = 1; i < points.Count; i++)
        {
            if ((i & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
            var point = points[i];
            var last = adjusted is null ? points[i - 1] : adjusted[^1];
            if (point.Us == last.Us)
            {
                adjusted ??= points.GetRange(0, i);
                if (point.Value != last.Value) adjusted[^1] = new(last.Us, double.NaN);
                continue;
            }
            if (double.IsFinite(last.Value) && point.Us - last.Us > limit)
            {
                adjusted ??= points.GetRange(0, i);
                adjusted.Add(new(last.Us + limit, double.NaN));
            }
            adjusted?.Add(point);
        }
        var samples = adjusted ?? points;
        if (!samples.Any(p => double.IsFinite(p.Value)))
            throw new InvalidDataException("没有同通道、同帧格式的有效信号样本。");
        return new(samples);
    }
}
