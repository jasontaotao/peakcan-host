using PeakCan.Host.Analysis.Evidence;
using PeakCan.Host.Core.DataSources;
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

        // Entries 还会遍历全部帧统计通道，这里只需要来源 ID。
        var sources = _store.SourceIds.Select(id => (new DataSourceKey(id, 0), _store.GetFrames(id)));
        return Task.FromResult(EvidenceQueryPaging.PageFrames(sources, query, ct));
    }
}
