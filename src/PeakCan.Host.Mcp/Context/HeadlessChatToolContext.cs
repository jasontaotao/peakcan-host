using PeakCan.Host.Analysis.ChatTools;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Analysis.J1939;
using PeakCan.Host.Analysis.Nm;
using PeakCan.Host.Analysis.ViewModels;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Mcp.Session;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.Mcp.Context;

public sealed class HeadlessChatToolContext : IChatToolContext, IDisposable
{
    private readonly HeadlessTraceStore _store;
    private readonly DbcService _dbc;
    private readonly NmAnalysisService _nm;
    private readonly J1939ReassemblyService _j1939 = new();
    private readonly Dictionary<string, IReadOnlyList<ReplayFrame>> _composedCache = new(StringComparer.Ordinal);

    public HeadlessChatToolContext(HeadlessTraceStore store, DbcService dbc, NmAnalysisService nm)
    {
        _store = store;
        _dbc = dbc;
        _nm = nm;
    }

    public double AnchorTimestampSeconds => double.NaN;
    public double BlueAnchorTimestampSeconds => double.NaN;
    public bool IsHeadless => true;
    public DbcDocument? CurrentDbc => _dbc.Current;
    public IReadOnlyList<WatchedSignalRow> WatchedSignals => [];
    public bool HasJ1939Reassembly =>
        _store.SourceIds.Any(id => GetFrames(id).Count > _store.GetFrames(id).Count);
    public IReadOnlyList<string> LoadedSourceIds => _store.SourceIds;

    public IReadOnlyList<ReplayFrame> GetFrames(string sourceId)
    {
        if (_composedCache.TryGetValue(sourceId, out var cached)) return cached;
        var composed = SessionFrameComposer.Compose(_store.GetFrames(sourceId), _j1939);
        _composedCache[sourceId] = composed;
        return composed;
    }

    public void InvalidateFrames(string sourceId) => _composedCache.Remove(sourceId);
    public void ClearFrameCache() => _composedCache.Clear();
    public void InvalidateNmCache() => _nm.InvalidateCache();

    public TraceInfo GetTraceInfo()
    {
        var sources = _store.Entries
            .Select(e => new TraceSourceInfo(e.SourceId, e.DisplayName, e.Path, e.FrameCount, null))
            .ToArray();
        return new TraceInfo(
            sources.Select(e => _store.GetService(e.SourceId)?.TotalDuration ?? 0).DefaultIfEmpty(0).Max(),
            sources.Length,
            _dbc.Current is not null,
            _dbc.Current?.SourcePath,
            0,
            null,
            sources);
    }

    public DbcInfo GetDbcInfo()
    {
        var doc = _dbc.Current;
        return doc is null
            ? new DbcInfo(null, 0, 0, [], null)
            : new DbcInfo(
                doc.Version,
                doc.Messages.Count,
                doc.Messages.Sum(m => m.Signals.Count),
                doc.Nodes.Select(n => n.Name).ToArray(),
                string.IsNullOrEmpty(doc.SourcePath) ? null : doc.SourcePath);
    }

    public Task<NmToolSnapshot> GetNmSnapshotAsync(NmToolQuery query, CancellationToken ct) =>
        _nm.GetSnapshotAsync(query, ct);

    public void AddWatchedSignals(IEnumerable<WatchedSignalRow> rows) => throw new NotSupportedException();
    public WatchMutationResult RemoveWatchedSignal(
        string signalKey, string? messageName = null, ChannelId? channel = null) => throw new NotSupportedException();
    public void RefreshAtAnchor(double timestampSeconds) => throw new NotSupportedException();
    public void RefreshAtAnchorBlue(double timestampSeconds) => throw new NotSupportedException();
    public bool Seek(double timestampSeconds) => throw new NotSupportedException();
    public string CreateGroup(string name, IReadOnlyList<string>? signalKeys) => throw new NotSupportedException();
    public int AddToGroup(string groupId, IReadOnlyList<string> signalKeys) => throw new NotSupportedException();
    public int RemoveFromGroup(string groupId, IReadOnlyList<string> signalKeys) => throw new NotSupportedException();
    public void SetGroupNotes(string groupId, string notes) => throw new NotSupportedException();
    public WatchMutationResult SetSignalAlias(
        string signalKey, string? alias, string? messageName = null, ChannelId? channel = null) => throw new NotSupportedException();
    public IReadOnlyList<WatchedSignalGroup> SignalGroups => [];

    public void Dispose() => ClearFrameCache();
}
