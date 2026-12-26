using PeakCan.Host.Analysis.Evidence;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Evidence;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 桌面端摘要查询适配器：读取当前 Trace 会话帧、Replay 帧、信号最新值行与
/// UDS 离线事务并映射为 <see cref="EvidenceSummary"/>；
/// 来源版本不是当前版本时返回空结果，由上层提示旧证据已失效。
/// </summary>
public sealed class AppEvidenceQuery : IEvidenceQuery
{
    private readonly ITraceSessionRegistry? _trace;
    private readonly IDataSourceRegistry? _dataSources;
    private readonly ReplayViewModel? _replay;
    private readonly UdsLogAnalysisViewModel? _udsOffline;
    private readonly SignalViewModel? _signals;

    public AppEvidenceQuery(
        ITraceSessionRegistry? trace = null,
        IDataSourceRegistry? dataSources = null,
        ReplayViewModel? replay = null,
        UdsLogAnalysisViewModel? udsOffline = null,
        SignalViewModel? signals = null)
    {
        _trace = trace;
        _dataSources = dataSources;
        _replay = replay;
        _udsOffline = udsOffline;
        _signals = signals;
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

        if (query.Kind == EvidenceKind.Frame)
            return Task.FromResult(QueryFramePage(query, ct));

        var items = Collect(query, ct);
        return Task.FromResult(EvidenceQueryPaging.Page(items, query));
    }

    private List<EvidenceSummary> Collect(EvidenceQuery query, CancellationToken ct)
    {
        var items = new List<EvidenceSummary>();
        switch (query.Kind)
        {
            case EvidenceKind.Signal:
                CollectSignals(items, ct);
                break;
            case EvidenceKind.UdsOfflineTransaction:
                CollectUdsOffline(items, ct);
                break;
        }

        return items;
    }

    private EvidenceQueryPage QueryFramePage(EvidenceQuery query, CancellationToken ct)
    {
        var offset = Math.Max(0, query.Offset);
        var take = EvidenceQueryPaging.MaxResultsFor(query.MaxResults);
        var items = new List<EvidenceSummary>();
        var total = 0;

        // 保持 Trace、Replay 的顺序。遍历所有匹配帧以统计总数，只为当前页构造摘要和标签。
        void Append(DataSourceKey key, IEnumerable<ReplayFrame> frames)
        {
            foreach (var frame in frames)
            {
                ct.ThrowIfCancellationRequested();
                if (query.ChannelHandle is { } channel && frame.Channel != channel) continue;
                var timestamp = (ulong)Math.Max(0, Math.Round(frame.Timestamp * 1_000_000d));
                if (query.FromMicroseconds is { } from && timestamp < from) continue;
                if (query.ToMicroseconds is { } to && timestamp > to) continue;
                total++;
                if (total <= offset || items.Count >= take) continue;
                items.Add(new EvidenceSummary(
                    EvidenceKind.Frame, key, frame.Channel, timestamp, $"0x{frame.Id:X}", null));
            }
        }

        if (_trace is not null)
        {
            foreach (var source in _trace.Sources)
            {
                ct.ThrowIfCancellationRequested();
                if (query.Source is { } requested && requested.SourceId != source.SourceId) continue;

                var revision = query.Source?.Revision ?? EvidenceSourceVersion.Resolve(_dataSources, source.SourceId);
                var key = new DataSourceKey(source.SourceId, revision);
                var frames = _trace.GetFrames(source.SourceId);
                if (revision != 0 && _dataSources is not null && !_dataSources.IsCurrent(key)) continue;
                Append(key, frames);
            }
        }

        if (_replay is not null)
        {
            var key = new DataSourceKey("replay", _replay.CurrentSourceRevision);
            if (query.Source is null || query.Source == key) Append(key, _replay.Frames);
        }

        return new EvidenceQueryPage(items, total, (long)offset + items.Count < total);
    }

    private void CollectSignals(List<EvidenceSummary> items, CancellationToken ct)
    {
        if (_signals is null) return;
        var key = LiveSourceKey() ?? new DataSourceKey("realtime", 0);
        foreach (var row in _signals.Latest)
        {
            ct.ThrowIfCancellationRequested();
            var detail = string.IsNullOrEmpty(row.Unit)
                ? row.Physical
                : $"{row.Physical} {row.Unit}";
            items.Add(new EvidenceSummary(
                EvidenceKind.Signal,
                key,
                row.Channel.Handle,
                row.TimestampMicroseconds,
                $"{row.Message}.{row.Signal}",
                detail));
        }
    }

    private void CollectUdsOffline(List<EvidenceSummary> items, CancellationToken ct)
    {
        if (_udsOffline?.Report is not { } report) return;
        var revision = _dataSources is null
            ? 0
            : EvidenceSourceVersion.Resolve(_dataSources, report.SourceId);
        var key = new DataSourceKey(report.SourceId, revision);
        foreach (var transaction in report.Transactions)
        {
            ct.ThrowIfCancellationRequested();
            var evidenceIndex = transaction.Request.FirstEvidenceIndex;
            ushort? channel = evidenceIndex >= 0 && evidenceIndex < report.Evidence.Count
                ? report.Evidence[evidenceIndex].Channel
                : null;
            var timestamp = (ulong)Math.Max(
                0, Math.Round(transaction.Request.FirstTimestamp * 1_000_000d));
            var service = transaction.Interpretation?.ServiceDisplay
                ?? (transaction.Request.Payload.Length > 0
                    ? $"0x{transaction.Request.Payload[0]:X2}"
                    : "?");
            var label = transaction.Index > 0 ? $"#{transaction.Index} {service}" : service;
            var detail = transaction.Interpretation?.DecodedValue
                ?? transaction.FinalKind.ToString();
            items.Add(new EvidenceSummary(
                EvidenceKind.UdsOfflineTransaction,
                key,
                channel,
                timestamp,
                label,
                detail));
        }
    }

    private DataSourceKey? LiveSourceKey()
    {
        if (_dataSources is null) return null;
        foreach (var reference in _dataSources.Active)
        {
            if (reference.Kind == DataSourceKind.Realtime) return reference.Key;
        }

        return null;
    }
}
