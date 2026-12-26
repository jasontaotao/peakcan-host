using System.Security.Cryptography;
using PeakCan.HIL.Core;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.Core.HIL.Regression;

internal sealed record HilCiInput(HilRegressionBatch Batch, string Folder, HilCiCapture? Capture)
{
    internal static HilCiInput Load(string path, bool withLogs)
    {
        path = System.IO.Path.GetFullPath(path);
        using var file = File.OpenRead(path);
        var batch = HilRegressionBatch.Read(file);
        var folder = path + ".logs";
        if (!withLogs || !Directory.Exists(folder)) return new(batch, folder, null);
        if (System.IO.Path.GetPathRoot(folder)?.Length != 3 || File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("请选择本地快照和原始日志目录。");
        var indexPath = System.IO.Path.Combine(folder, HilCiCapture.IndexName);
        if (File.GetAttributes(indexPath).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("报文索引不能是链接。");
        file.Position = 0;
        using var index = File.OpenRead(indexPath);
        return new(batch, folder, HilCiCapture.Read(index, batch, Convert.ToHexString(SHA256.HashData(file))));
    }

    internal static void CheckLog(string folder, HilCaseLog log)
    {
        var path = System.IO.Path.Combine(folder, log.FileName);
        if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint) ||
            File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("请使用原始 ASC 文件和目录，不能通过链接读取。");
    }
}

internal readonly record struct HilCiFrame(ulong Us, ushort Handle, uint Id, bool Extended, FrameFlags Flags, string? Hex)
{
    internal static HilCiFrame From(ReplayFrame frame, ulong us, ushort handle, bool payloads) =>
        new(us, handle, frame.Id, frame.IsExtended, frame.Flags,
            payloads ? BitConverter.ToString(frame.Data).Replace('-', ' ') : null);
}

// 只对失败当时记录的帧做精确匹配。端口各有自己的时钟，结果按失败记录顺序保留。
internal sealed class HilCiFailureMatch
{
    private readonly HilCiFrameStamp[] _recent;
    private readonly Dictionary<HilCiFrameStamp, HilCiFrame> _found = [];
    internal HilCiFailureInfo Info { get; }

    internal HilCiFailureMatch(HilCiFailure failure, string? port)
    {
        var handle = HilStepPosition.ParseHandle(port);
        _recent = failure.Recent.Where(f => handle is null || f.Handle == handle).ToArray();
        if (_recent.Distinct().Count() != _recent.Length)
            throw new InvalidDataException("失败帧记录有重复，无法唯一定位。");
        Info = new(failure.Timeout, _recent.Length, _recent.Length < failure.Recent.Length);
    }

    internal IEnumerable<HilTraceWindow> Windows(HilTraceFile file, bool payloads)
    {
        foreach (var group in _recent.GroupBy(f => (f.Handle, f.Us)))
        {
            var (handle, us) = group.Key;
            var stamps = group.ToHashSet();
            yield return new(file.RequireChannel(handle), us, us, (frame, _) =>
            {
                var key = HilCiFrameStamp.From(us, handle, frame.Id, frame.IsExtended, frame.Flags, frame.Data);
                if (stamps.Contains(key) && !_found.TryAdd(key, HilCiFrame.From(frame, us, handle, payloads)))
                    throw new InvalidDataException("同一时刻存在多条相同的候选帧，无法唯一定位。");
            });
        }
    }

    internal HilCiFrame[] Frames() => _recent.Where(_found.ContainsKey).Select(key => _found[key]).ToArray();
}

internal sealed record HilCiFailureInfo(bool Timeout, int Requested, bool Excluded)
{
    internal string Describe(int count) => (Timeout ? "CI 记录确认超时" : "CI 快照未附失败消息") +
        $" · 本用例 ASC 已核对 {count}/{Requested} 帧";
}
