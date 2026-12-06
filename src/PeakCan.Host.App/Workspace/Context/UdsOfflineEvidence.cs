using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.Core.Analysis.Uds;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>UDS 离线事务的锚点帧坐标（四字段齐全）。</summary>
public readonly record struct UdsOfflineCoordinate(
    ushort ChannelHandle,
    ulong TimestampMicroseconds,
    uint FrameIdRaw,
    bool IsExtended);

/// <summary>
/// UDS 离线证据的坐标规则与不变量。**发布器、定位器、AI 锚点共用这一份**——
/// 三处各写一遍会让「谁指向哪一帧」出现漂移。
/// </summary>
public static class UdsOfflineEvidence
{
    /// <summary>单实例离线视图的固定实例 ID，与 WorkspaceViewCatalog 的注册一致。</summary>
    public const string ViewInstanceId = "uds.logAnalysis";

    /// <summary>
    /// 结论帧优先：<see cref="UdsFinalKind.Positive"/> / <see cref="UdsFinalKind.Negative"/>
    /// 且有响应时取最后一个响应；其余（None / Suppressed / 无响应）取请求帧。
    /// 找不到证据帧或时间戳非法时返回 null——该事务不可发布、不可定位。
    /// </summary>
    public static UdsOfflineCoordinate? CoordinateOf(
        UdsOfflineReport report, UdsOfflineTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(transaction);
        return CoordinateOf(transaction, index => report.Evidence.FirstOrDefault(e => e.Index == index));
    }

    /// <summary>
    /// 按坐标找事务。**不能对每个事务都线性扫 Evidence**：大日志的 Evidence 有
    /// 六十多万条，事务数上千时是十亿级比较。这里只为「事务锚点索引」建小集合，
    /// 再单遍扫描 Evidence 取对应帧。
    /// </summary>
    public static IReadOnlyList<UdsOfflineTransaction> FindByCoordinate(
        UdsOfflineReport report, UdsOfflineCoordinate coordinate)
    {
        ArgumentNullException.ThrowIfNull(report);

        var anchorIndexes = new HashSet<int>();
        foreach (var transaction in report.Transactions)
        {
            if (AnchorEvidenceIndex(transaction) is { } index) anchorIndexes.Add(index);
        }

        var frames = new Dictionary<int, UdsFrameEvidence>();
        if (anchorIndexes.Count > 0)
        {
            foreach (var evidence in report.Evidence)
            {
                if (anchorIndexes.Contains(evidence.Index)) frames[evidence.Index] = evidence;
            }
        }

        var matches = new List<UdsOfflineTransaction>();
        foreach (var transaction in report.Transactions)
        {
            if (CoordinateOf(transaction, index => frames.GetValueOrDefault(index)) is { } candidate
                && candidate == coordinate)
            {
                matches.Add(transaction);
            }
        }
        return matches;
    }

    /// <summary><see cref="EvidenceOrigin.UdsOffline"/> 证据的不变量。</summary>
    public static bool IsValid(EvidenceRef evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        return evidence.Origin == EvidenceOrigin.UdsOffline
            && WorkspaceFingerprint.IsValid(evidence.SourceId)
            && evidence.TransactionIndex is > 0
            && string.Equals(evidence.ViewInstanceId, ViewInstanceId, StringComparison.Ordinal)
            && evidence.FrameIdRaw is not null
            && evidence.FrameIsExtended is not null;
    }

    /// <summary>秒 → 微秒。NaN / 无穷 / 负数 / 溢出都视为非法坐标。</summary>
    public static ulong? ToMicroseconds(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) return null;
        var micros = Math.Round(seconds * 1_000_000.0);
        if (micros > ulong.MaxValue) return null;
        return (ulong)micros;
    }

    private static UdsOfflineCoordinate? CoordinateOf(
        UdsOfflineTransaction transaction, Func<int, UdsFrameEvidence?> frameAt)
    {
        if (AnchorEvidenceIndex(transaction) is not { } index) return null;
        if (frameAt(index) is not { } frame) return null;
        if (ToMicroseconds(frame.Timestamp) is not { } micros) return null;
        return new UdsOfflineCoordinate(frame.Channel, micros, frame.Id, frame.IsExtended);
    }

    private static int? AnchorEvidenceIndex(UdsOfflineTransaction transaction)
    {
        var anchor = transaction.FinalKind is UdsFinalKind.Positive or UdsFinalKind.Negative
                     && transaction.Responses.Count > 0
            ? transaction.Responses[^1]
            : transaction.Request;
        return anchor.FirstEvidenceIndex;
    }
}
