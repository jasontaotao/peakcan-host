using PeakCan.Host.Analysis.Evidence;
using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Evidence;
using PeakCan.Host.Mcp.Session;

namespace PeakCan.Host.Mcp.Context;

/// <summary>
/// MCP headless 宿主对 <see cref="IEvidenceQuery"/> 的实现：直接读取
/// <see cref="HeadlessTraceStore"/> 的原始帧生成 Frame 摘要。headless 源加载后
/// 不可变，统一使用 Revision=0；没有 headless 生产者的类别返回空页，不伪造数据。
/// </summary>
public sealed class HeadlessEvidenceQuery : IEvidenceQuery
{
    private readonly HeadlessTraceStore _store;

    public HeadlessEvidenceQuery(HeadlessTraceStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public Task<EvidenceQueryPage> QueryAsync(EvidenceQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ct.ThrowIfCancellationRequested();

        var items = query.Kind == EvidenceKind.Frame
            ? CollectFrames(query, ct)
            : new List<EvidenceSummary>();

        return Task.FromResult(EvidenceQueryPaging.Page(items, query));
    }

    private List<EvidenceSummary> CollectFrames(EvidenceQuery query, CancellationToken ct)
    {
        var items = new List<EvidenceSummary>();
        foreach (var entry in _store.Entries)
        {
            if (query.Source is { } source
                && !string.Equals(source.SourceId, entry.SourceId, StringComparison.Ordinal))
            {
                continue;
            }

            var key = new DataSourceKey(entry.SourceId, 0);
            foreach (var frame in _store.GetFrames(entry.SourceId))
            {
                ct.ThrowIfCancellationRequested();
                var timestamp = (ulong)Math.Max(0, Math.Round(frame.Timestamp * 1_000_000d));
                items.Add(new EvidenceSummary(
                    EvidenceKind.Frame,
                    key,
                    frame.Channel,
                    timestamp,
                    $"0x{frame.Id:X}",
                    null));
            }
        }

        return items;
    }
}
