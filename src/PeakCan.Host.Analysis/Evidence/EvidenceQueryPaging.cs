using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Evidence;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.Analysis.Evidence;

/// <summary>证据摘要过滤与分页的纯函数实现；上限钳制防止大结果集拖垮调用方。</summary>
public static class EvidenceQueryPaging
{
    public const int MaxAllowedResults = 1000;

    public static int MaxResultsFor(int requested)
        => requested <= 0 ? 0 : Math.Min(requested, MaxAllowedResults);

    /// <summary>按来源顺序统计全部匹配帧，仅为当前页生成摘要。查询不修改或保留原始数据。</summary>
    public static EvidenceQueryPage PageFrames(
        IEnumerable<(DataSourceKey Key, IReadOnlyList<ReplayFrame> Frames)> sources,
        EvidenceQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(query);
        ct.ThrowIfCancellationRequested();
        if (query.Kind != EvidenceKind.Frame) return new([], 0, false);
        var offset = Math.Max(0, query.Offset);
        var take = MaxResultsFor(query.MaxResults);
        var items = new List<EvidenceSummary>();
        var total = 0;
        foreach (var (key, frames) in sources)
        {
            ct.ThrowIfCancellationRequested();
            if (query.Source is { } requested && requested != key) continue;
            foreach (var frame in frames)
            {
                ct.ThrowIfCancellationRequested();
                if (query.ChannelHandle is { } channel && frame.Channel != channel) continue;
                var timestamp = (ulong)Math.Max(0, Math.Round(frame.Timestamp * 1_000_000d));
                if (query.FromMicroseconds is { } from && timestamp < from) continue;
                if (query.ToMicroseconds is { } to && timestamp > to) continue;
                total++;
                if (total <= offset || items.Count >= take) continue;
                items.Add(new(EvidenceKind.Frame, key, frame.Channel, timestamp, $"0x{frame.Id:X}", null));
            }
        }
        return new(items, total, (long)offset + items.Count < total);
    }

    public static EvidenceQueryPage Page(
        IReadOnlyList<EvidenceSummary> all,
        EvidenceQuery query)
    {
        ArgumentNullException.ThrowIfNull(all);
        ArgumentNullException.ThrowIfNull(query);

        var filtered = new List<EvidenceSummary>();
        foreach (var item in all)
        {
            if (item.Kind != query.Kind) continue;
            if (query.Source is { } source && item.Source != source) continue;
            if (query.ChannelHandle is { } channel && item.ChannelHandle != channel) continue;
            if (query.FromMicroseconds is { } from && item.TimestampMicroseconds < from) continue;
            if (query.ToMicroseconds is { } to && item.TimestampMicroseconds > to) continue;
            filtered.Add(item);
        }

        var offset = Math.Max(query.Offset, 0);
        var take = MaxResultsFor(query.MaxResults);
        var items = filtered.Skip(offset).Take(take).ToList();
        var hasMore = offset + items.Count < filtered.Count;
        return new EvidenceQueryPage(items, filtered.Count, hasMore);
    }
}
