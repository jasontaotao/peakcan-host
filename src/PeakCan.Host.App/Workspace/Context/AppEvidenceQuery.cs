using PeakCan.Host.Analysis.Evidence;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Evidence;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 桌面端摘要查询适配器：读取当前 Trace 会话帧并映射为 <see cref="EvidenceSummary"/>；
/// 来源版本不是当前版本时返回空结果，由上层提示旧证据已失效。
/// </summary>
public sealed class AppEvidenceQuery : IEvidenceQuery
{
    private readonly ITraceSessionRegistry? _trace;
    private readonly IDataSourceRegistry? _dataSources;

    public AppEvidenceQuery(
        ITraceSessionRegistry? trace = null,
        IDataSourceRegistry? dataSources = null)
    {
        _trace = trace;
        _dataSources = dataSources;
    }

    public Task<EvidenceQueryPage> QueryAsync(EvidenceQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ct.ThrowIfCancellationRequested();

        if (query.Source is { } key && _dataSources is not null && !_dataSources.IsCurrent(key))
        {
            return Task.FromResult(
                new EvidenceQueryPage(Array.Empty<EvidenceSummary>(), 0, false));
        }

        var items = Collect(query, ct);
        return Task.FromResult(EvidenceQueryPaging.Page(items, query));
    }

    private List<EvidenceSummary> Collect(EvidenceQuery query, CancellationToken ct)
    {
        var items = new List<EvidenceSummary>();
        if (query.Kind != EvidenceKind.Frame || _trace is null) return items;

        foreach (var source in _trace.Sources)
        {
            ct.ThrowIfCancellationRequested();
            if (query.Source is { } key
                && !string.Equals(key.SourceId, source.SourceId, StringComparison.Ordinal))
            {
                continue;
            }

            var revision = query.Source?.Revision ?? 0;
            foreach (var frame in _trace.GetFrames(source.SourceId))
            {
                var timestamp = (ulong)Math.Max(0, Math.Round(frame.Timestamp * 1_000_000d));
                items.Add(new EvidenceSummary(
                    EvidenceKind.Frame,
                    new DataSourceKey(source.SourceId, revision),
                    frame.Channel,
                    timestamp,
                    $"0x{frame.Id:X}",
                    null));
            }
        }

        return items;
    }
}
