using System.IO;
using System.Security.Cryptography;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.App.Services.HilHistory;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.ViewModels;

/// <summary>将失败帧还原到该用例的 ASC 时钟和通道。任何一步无法唯一核对时均留在复盘页。</summary>
internal sealed record HilTraceTarget(string Directory, HilCaseLog Log, HilReviewFrame Frame, HilReviewDbc[]? Dbcs)
{
    internal string LogPath()
    {
        var name = Log.FileName;
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !name.EndsWith(".asc", StringComparison.OrdinalIgnoreCase) ||
            !Path.IsPathFullyQualified(Directory) || Path.GetPathRoot(Directory)?.Length != 3)
            throw new InvalidDataException("用例日志路径无效，仅支持本地 ASC 文件。");
        return Path.GetFullPath(Path.Combine(Directory, name));
    }

    internal int FindFrame(IReadOnlyList<ReplayFrame> frames)
    {
        if (Log.Channels is null || !Log.Channels.TryGetValue(Frame.Handle, out var channel))
            throw new InvalidDataException("用例日志中没有该端口的记录。");
        if (Log.Channels.Values.Count(n => n == channel) != 1)
            throw new InvalidDataException("多个端口写入同一 ASC 通道，无法唯一定位。");
        var micros = HilCaseLog.ElapsedMicroseconds(Frame.Microseconds, Log.OriginUs);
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
            var f = frames[i];
            if (f.Channel != channel || f.Id != Frame.Id || f.IsExtended != Frame.Extended ||
                f.Flags.ToString() != Frame.Flags || TraceViewModel.FormatHexWithSpaces(f.Data) != Frame.Hex) continue;
            if (index >= 0) throw new InvalidDataException("同一微秒有多条完全相同的报文，无法唯一定位。");
            index = i;
        }
        return index >= 0 ? index : throw new InvalidDataException("该帧未在本用例的 ASC 中找到，请核对录制范围。");
    }

    internal List<TraceChannelDbc> Bindings(TraceSource source)
    {
        var channels = Log.Channels.ToLookup(p => p.Value, p => p.Key);
        var result = new List<TraceChannelDbc>();
        foreach (var channel in source.ChannelDbcs.Snapshot.Keys)
        {
            var handles = channels[channel];
            var matches = (Dbcs ?? []).Where(d => d is not null &&
                (d.Handle is not { } handle || handles.Contains(handle))).Take(2).ToArray();
            var dbc = handles.Count() == 1 && matches.Length == 1 ? matches[0] : null;
            result.Add(new(channel, false, dbc?.Path, dbc?.Sha256));
        }
        return result;
    }
}

internal sealed class HilTraceNavigator(TraceSessionRegistry registry, DbcService dbc,
    Func<TraceViewerViewModel?> present, Func<bool> busy)
{
    internal async Task<string> OpenAsync(HilTraceTarget target, CancellationToken ct)
    {
        var path = target.LogPath();
        var before = registry.Sources;
        if (busy()) throw new InvalidOperationException("工作区正在加载，请稍后重试。");
        // 校验期间禁止改写或替换文件，直到查看器完成解析。路径相同不能证明内存中的来源相同。
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length > TraceViewerService.MaxAscFileBytes)
            throw new InvalidDataException("用例日志超过 Trace Viewer 的 200 MiB 限制。");
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
        if (!string.Equals(hash, target.Log.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("ASC 内容与运行时不一致，已停止定位。");

        TraceViewerViewModel ShowViewer()
        {
            ct.ThrowIfCancellationRequested();
            if (busy() || !registry.Sources.SequenceEqual(before))
                throw new InvalidOperationException("工作区来源已变化或正在加载，请重试。");
            var viewer = present() ?? throw new InvalidOperationException("暂时无法打开 Trace Viewer，请稍后重试。");
            if (busy() || !registry.Sources.SequenceEqual(before))
                throw new InvalidOperationException("查看器正在恢复会话，请稍后重试。");
            return viewer;
        }

        TraceViewerViewModel? viewer = null;
        var index = -1;
        // 保留用户另行修改过的解码配置，只有仍匹配运行时版本的来源才能直接复用。
        var source = before.FirstOrDefault(s => s.VerifiedSha256 == hash &&
            string.Equals(s.Path, path, StringComparison.OrdinalIgnoreCase) &&
            target.Bindings(s).All(b => s.ChannelDbcs[b.Channel] is { Shared: false } current &&
                string.Equals(current.Hash, b.Hash, StringComparison.OrdinalIgnoreCase)));
        if (source is not null)
        {
            var service = registry.GetService(source.SourceId)
                ?? throw new InvalidOperationException("日志已卸载，请重试。");
            index = target.FindFrame(service.LoadedFrames);
            viewer = ShowViewer();
        }
        else
        {
            source = await registry.LoadPreparedAsync(path, async (meta, frames) =>
            {
                index = target.FindFrame(frames);
                await TraceChannelDbcs.RestoreAsync(registry, meta, target.Bindings(meta),
                    dbc.CreateStagingClone(), [], ct);
                meta.VerifiedSha256 = hash;
                viewer = ShowViewer();
            }, ct);
        }
        return await viewer!.LocateRawFrameAsync(source, index, ct);
    }
}
