using System.Security.Cryptography;
using PeakCan.HIL.Core;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.Core.HIL;

/// <summary>报文定位、耗时分析和波形对比共用日志校验及端口映射。</summary>
internal sealed record HilTraceFile(string Directory, HilCaseLog Log)
{
    private string LogPath()
    {
        var name = Log.FileName;
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 ||
            !name.EndsWith(".asc", StringComparison.OrdinalIgnoreCase) ||
            !System.IO.Path.IsPathFullyQualified(Directory) || System.IO.Path.GetPathRoot(Directory)?.Length != 3)
            throw new InvalidDataException("用例日志路径无效，仅支持本地 ASC 文件。");
        return System.IO.Path.GetFullPath(System.IO.Path.Combine(Directory, name));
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

    internal const int MaxWindowFrames = 50_000;

    // 单步复盘和批量诊断共享同一套文件、通道和接收时钟校验。每个用例只需解析一次。
    internal async Task VisitAsync(ReplayOptions limits, Func<ushort, bool> include,
        Action<ReplayFrame, ulong> accept, CancellationToken ct)
    {
        await using var stream = await OpenVerifiedAsync(limits, ct).ConfigureAwait(false);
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
            var absolute = (decimal)Log.OriginUs + (decimal)relative;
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

    internal Task ScanAsync(IEnumerable<HilTraceWindow> windows, ReplayOptions limits, CancellationToken ct)
    {
        var ports = windows.GroupBy(w => w.Channel).ToDictionary(g => g.Key, g => new Port(g));
        return VisitAsync(limits, ports.ContainsKey, (frame, us) => ports[frame.Channel].Observe(frame, us), ct);
    }

    // 每个端口独立推进。边界可能共用，必须让所有重叠窗口看到同一帧。
    private sealed class Port(IEnumerable<HilTraceWindow> source)
    {
        private readonly Queue<HilTraceWindow> _pending = new(source.OrderBy(w => w.StartUs));
        private readonly List<HilTraceWindow> _active = [];

        internal void Observe(ReplayFrame frame, ulong us)
        {
            while (_pending.TryPeek(out var window) && window.StartUs <= us)
                _active.Add(_pending.Dequeue());
            for (var i = _active.Count - 1; i >= 0; i--)
            {
                if (_active[i].EndUs < us) _active.RemoveAt(i);
                else _active[i].Observe(frame, us);
            }
        }
    }
}

internal sealed record HilTraceWindow(ushort Channel, ulong StartUs, ulong EndUs, Action<ReplayFrame, ulong> Observe);
