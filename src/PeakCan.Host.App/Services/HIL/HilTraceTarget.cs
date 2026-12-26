using System.IO;
using System.Security.Cryptography;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.Services.HilHistory;

/// <summary>报文定位、耗时分析和波形对比共用日志校验及端口映射。</summary>
internal sealed record HilTraceFile(string Directory, HilCaseLog Log)
{
    private string LogPath()
    {
        var name = Log.FileName;
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !name.EndsWith(".asc", StringComparison.OrdinalIgnoreCase) ||
            !Path.IsPathFullyQualified(Directory) || Path.GetPathRoot(Directory)?.Length != 3)
            throw new InvalidDataException("用例日志路径无效，仅支持本地 ASC 文件。");
        return Path.GetFullPath(Path.Combine(Directory, name));
    }

    internal async Task<FileStream> OpenVerifiedAsync(ReplayOptions limits, CancellationToken ct)
    {
        // 只读锁覆盖校验到解析结束，不能在两者之间换掉文件。
        var stream = new FileStream(LogPath(), FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            if (stream.Length > Math.Min(limits.MaxFileSizeBytes, TraceViewerService.MaxAscFileBytes))
                throw new InvalidDataException("用例日志超过 ASC 文件大小限制。");
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
            if (!string.Equals(hash, Log.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("ASC 内容与运行时不一致，已停止读取。");
            stream.Position = 0;
            return stream;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal ushort RequireChannel(ushort handle)
    {
        if (Log.Channels is null || !Log.Channels.TryGetValue(handle, out var channel))
            throw new InvalidDataException("用例日志中没有该端口的记录。");
        if (Log.Channels.Values.Count(n => n == channel) != 1)
            throw new InvalidDataException("多个端口写入同一 ASC 通道，无法唯一定位。");
        return channel;
    }
}

internal sealed record HilTraceTarget(string Directory, HilCaseLog Log, HilReviewFrame Frame, HilReviewDbc[]? Dbcs)
{
    internal IReadOnlyList<HilWaveStep> Steps { get; init; } = [];
    internal long? SampleUs { get; init; }
    internal ushort RequireChannel() => new HilTraceFile(Directory, Log).RequireChannel(Frame.Handle);
    internal Task<FileStream> OpenVerifiedAsync(ReplayOptions limits, CancellationToken ct) =>
        new HilTraceFile(Directory, Log).OpenVerifiedAsync(limits, ct);

    internal HilReviewDbc? DbcForChannel(ushort channel)
    {
        var handles = Log.Channels.Where(pair => pair.Value == channel).Select(pair => pair.Key).Take(2).ToArray();
        if (handles.Length != 1) return null;
        var matches = (Dbcs ?? []).Where(d => d is not null && (d.Handle is null || d.Handle == handles[0]))
            .Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    internal long AnchorUs => checked((long)HilCaseLog.ElapsedMicroseconds(Frame.Microseconds, Log.OriginUs));

    // 故障帧来自接收端。比较和回跳应按同一帧类型取样，避免同 ID 的经典帧混入 FD 曲线。
    internal bool MatchesSignal(ReplayFrame frame, ushort channel) =>
        frame.IsTransmit != true && frame.Channel == channel && frame.Id == Frame.Id &&
        frame.IsExtended == Frame.Extended && (frame.Flags & (FrameFlags.Rtr | FrameFlags.ErrFrame)) == 0 &&
        Enum.TryParse<FrameFlags>(Frame.Flags, out var flags) && (flags & FrameFlags.Fd) == (frame.Flags & FrameFlags.Fd);

    internal bool Matches(ReplayFrame frame, ushort channel) =>
        frame.IsTransmit != true && frame.Channel == channel && frame.Id == Frame.Id && frame.IsExtended == Frame.Extended &&
        Math.Round(frame.Timestamp * 1_000_000) == AnchorUs && frame.Flags.ToString() == Frame.Flags &&
        BitConverter.ToString(frame.Data).Replace('-', ' ') == Frame.Hex;

    internal int FindFrame(IReadOnlyList<ReplayFrame> frames)
    {
        var channel = RequireChannel();
        var micros = SampleUs ?? AnchorUs;
        // ASC 以微秒为精度，解析器按时间排序。同一微秒内的报文还需核对完整内容。
        var lo = 0;
        var hi = frames.Count;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (Math.Round(frames[mid].Timestamp * 1_000_000) < micros) lo = mid + 1;
            else hi = mid;
        }
        var index = -1;
        for (var i = lo; i < frames.Count && Math.Round(frames[i].Timestamp * 1_000_000) == micros; i++)
        {
            var frame = frames[i];
            // 波形采样来自已核验的 ASC。取保持值的源帧，拒绝同一微秒内的多条候选。
            if (SampleUs is not null)
            {
                if (!MatchesSignal(frame, channel)) continue;
            }
            else if (!Matches(frame, channel)) continue;
            if (index >= 0) throw new InvalidDataException("同一微秒有多条匹配报文，无法唯一定位。");
            index = i;
        }
        return index >= 0 ? index : throw new InvalidDataException("该帧未在本用例的 ASC 中找到，请核对录制范围。");
    }

    internal List<TraceChannelDbc> Bindings(TraceSource source)
    {
        var result = new List<TraceChannelDbc>();
        foreach (var channel in source.ChannelDbcs.Snapshot.Keys)
        {
            var dbc = DbcForChannel(channel);
            result.Add(new(channel, false, dbc?.Path, dbc?.Sha256));
        }
        return result;
    }
}
