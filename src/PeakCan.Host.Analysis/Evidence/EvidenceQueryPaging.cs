using PeakCan.Host.Core.Evidence;

namespace PeakCan.Host.Analysis.Evidence;

/// <summary>证据摘要过滤与分页的纯函数实现；上限钳制防止大结果集拖垮调用方。</summary>
public static class EvidenceQueryPaging
{
    public const int MaxAllowedResults = 1000;

    public static int MaxResultsFor(int requested)
        => requested <= 0 ? 0 : Math.Min(requested, MaxAllowedResults);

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
