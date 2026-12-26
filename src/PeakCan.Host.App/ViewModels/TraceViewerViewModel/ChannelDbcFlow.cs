using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Services.Trace;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class TraceViewerViewModel
{
    private bool HasIndividualBindings => Sources.Any(s => s.ChannelDbcs.Snapshot.Values.Any(b => !b.Shared));
    private bool HasAnyDbc => _dbcService.Current is not null ||
        Sources.Any(s => s.ChannelDbcs.Snapshot.Values.Any(b => b.Document is not null));

    // 只在候选通道全部使用同一份定义时允许聚合。旧工作区无法判定归属时保留原始数据。
    private DbcDocument? WatchDbc(string? sourceId, ChannelId? channel)
    {
        DbcDocument? result = null;
        var matched = false;
        foreach (var source in Sources)
        {
            if (!string.IsNullOrEmpty(sourceId) && source.SourceId != sourceId) continue;
            foreach (var (handle, binding) in source.ChannelDbcs.Snapshot)
            {
                if (channel is { } ch && ch.Handle != handle) continue;
                var doc = binding.Resolve(_dbcService.Current);
                if (matched && !ReferenceEquals(doc, result)) return null;
                result = doc;
                matched = true;
            }
        }
        if (matched) return result;
        return HasIndividualBindings ? null : _dbcService.Current;
    }

    private IEnumerable<(string SourceId, ChannelId Channel)> WatchTargets(string sourceId, ChannelId? channel)
    {
        foreach (var source in Sources)
        {
            if (sourceId.Length > 0 && source.SourceId != sourceId) continue;
            foreach (var (handle, binding) in source.ChannelDbcs.Snapshot.OrderBy(p => p.Key))
            {
                if (channel is { } ch && ch.Handle != handle) continue;
                if (binding.Resolve(_dbcService.Current) is not null)
                    yield return (source.SourceId, new ChannelId(handle));
            }
        }
    }

    private Message? ResolveWatchedMessage(DbcDocument doc, WatchedSignalRow row, uint rawId)
    {
        bool MatchesFormat(Message m) => (m.Id & 0x7FFF_FFFFu) == rawId
            && (row.IsExtended is null || row.IsExtended == ((m.Id & 0x8000_0000u) != 0));
        var message = doc.Messages.FirstOrDefault(m => m.Name == row.MessageName && MatchesFormat(m));
        // 已固定通道的关注行不能在换网后用同 ID 的另一条报文延续旧曲线。
        if (message is not null || (!string.IsNullOrEmpty(row.MessageName)
            && (row.Channel is not null || HasIndividualBindings))) return message;
        return doc.Messages.FirstOrDefault(MatchesFormat);
    }

    private void OnSourceDbcChanged(TraceSource source)
    {
        if (_disposed || !Sources.Contains(source)) return;
        RefreshRowSignalBindings();
        ReplotWatchRowsWithChangedDefinitions();
        RefreshFrameCounts();
        if (WatchedSignals.All(row => row.IsPlaceholder))
        {
            WatchedSignals.Clear();
            EnsurePlaceholderRow();
        }
        if (IsGreenLineAnchorActive) RefreshAtAnchor(_anchorTimestampSeconds);
        if (IsBlueLineAnchorActive) RefreshAtAnchorBlue(_blueAnchorTimestampSeconds);
        if (source.SourceId != MasterSourceId) return;
        ChannelDbc.Refresh();
        RebuildReassembledRows();
        ScheduleRawFrameRefresh(immediate: true);
    }
}
