using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Evidence;

namespace PeakCan.Host.Analysis.Evidence;

/// <summary>分析层摘要查询：按类别/来源版本/通道/时间窗过滤并分页。</summary>
public sealed record EvidenceQuery(
    EvidenceKind Kind,
    DataSourceKey? Source = null,
    ushort? ChannelHandle = null,
    ulong? FromMicroseconds = null,
    ulong? ToMicroseconds = null,
    int Offset = 0,
    int MaxResults = 200);

public sealed record EvidenceQueryPage(
    IReadOnlyList<EvidenceSummary> Items,
    int TotalCount,
    bool HasMore);

public interface IEvidenceQuery
{
    Task<EvidenceQueryPage> QueryAsync(EvidenceQuery query, CancellationToken ct);
}
