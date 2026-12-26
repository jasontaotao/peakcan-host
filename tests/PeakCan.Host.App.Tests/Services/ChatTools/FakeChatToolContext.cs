using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.App.ViewModels;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.Tests.Services.ChatTools;

/// <summary>
/// In-memory fake <see cref="IChatToolContext"/> for unit-testing chat tools
/// without WPF or a real VM. Records every mutating call so tests can assert
/// invocation order and arguments.
/// </summary>
internal sealed class FakeChatToolContext : IChatToolContext
{
    public double AnchorTimestampSeconds { get; set; } = double.NaN;
    public double BlueAnchorTimestampSeconds { get; set; } = double.NaN;
    public DbcDocument? CurrentDbc { get; set; }
    public List<WatchedSignalRow> WatchedSignals { get; } = new();
    IReadOnlyList<WatchedSignalRow> IChatToolContext.WatchedSignals => WatchedSignals;

    public List<WatchedSignalRow> AddedRows { get; } = new();
    public List<double> RefreshAtAnchorCalls { get; } = new();
    public List<double> RefreshAtAnchorBlueCalls { get; } = new();
    public List<double> SeekCalls { get; } = new();
    public bool SeekResult { get; set; } = true;

    public void AddWatchedSignals(IEnumerable<WatchedSignalRow> rows)
    {
        AddedRows.AddRange(rows);
        // v12: mirror the real VM which now refreshes anchors inside
        // AddWatchedSignals (same Dispatcher.Invoke) to avoid DataGrid
        // ItemContainerGenerator count mismatch.
        if (!double.IsNaN(AnchorTimestampSeconds))
            RefreshAtAnchor(AnchorTimestampSeconds);
        if (!double.IsNaN(BlueAnchorTimestampSeconds))
            RefreshAtAnchorBlue(BlueAnchorTimestampSeconds);
    }
    public void RefreshAtAnchor(double timestampSeconds) => RefreshAtAnchorCalls.Add(timestampSeconds);
    public void RefreshAtAnchorBlue(double timestampSeconds) => RefreshAtAnchorBlueCalls.Add(timestampSeconds);
    public bool Seek(double timestampSeconds)
    {
        SeekCalls.Add(timestampSeconds);
        return SeekResult;
    }

    // === v12 new members ===

    public List<string> RemovedSignalKeys { get; } = new();
    public WatchMutationResult RemoveWatchedSignal(
        string signalKey, string? messageName = null, ChannelId? channel = null)
    {
        RemovedSignalKeys.Add(signalKey);
        // 与 VM 共用同一套匹配逻辑，避免 fake 与生产漂移。
        var match = WatchRowMatcher.Find(WatchedSignals, signalKey, messageName, CurrentDbc, channel);
        if (match.IsAmbiguous) return WatchMutationResult.Ambiguous(match.AmbiguousCandidates);
        if (match.Row is null) return WatchMutationResult.NotFound;
        WatchedSignals.Remove(match.Row);
        return WatchMutationResult.Applied;
    }

    public TraceInfo TraceInfoValue { get; set; } = new(0, 0, false, null, 0, null, Array.Empty<TraceSourceInfo>());
    public TraceInfo GetTraceInfo() => TraceInfoValue;

    public DbcInfo DbcInfoValue { get; set; } = new(null, 0, 0, Array.Empty<string>(), null);
    public DbcInfo GetDbcInfo() => DbcInfoValue;

    public List<WatchedSignalGroup> SignalGroups { get; } = new();
    IReadOnlyList<WatchedSignalGroup> IChatToolContext.SignalGroups => SignalGroups;

    public string CreateGroup(string name, IReadOnlyList<string>? signalKeys)
    {
        var g = new WatchedSignalGroup(Guid.NewGuid().ToString("N"), name, null,
            signalKeys is null ? Array.Empty<string>() : signalKeys.ToList());
        SignalGroups.Add(g);
        return g.Id;
    }

    public int AddToGroup(string groupId, IReadOnlyList<string> signalKeys)
    {
        int i = SignalGroups.FindIndex(g => g.Id == groupId);
        if (i < 0) return 0;
        var toAdd = signalKeys.Except(SignalGroups[i].SignalKeys).ToList();
        SignalGroups[i] = SignalGroups[i] with { SignalKeys = SignalGroups[i].SignalKeys.Concat(toAdd).ToList() };
        return toAdd.Count;
    }

    public int RemoveFromGroup(string groupId, IReadOnlyList<string> signalKeys)
    {
        int i = SignalGroups.FindIndex(g => g.Id == groupId);
        if (i < 0) return 0;
        var remaining = SignalGroups[i].SignalKeys.Except(signalKeys).ToList();
        int removed = SignalGroups[i].SignalKeys.Count - remaining.Count;
        SignalGroups[i] = SignalGroups[i] with { SignalKeys = remaining };
        return removed;
    }

    public void SetGroupNotes(string groupId, string notes)
    {
        int i = SignalGroups.FindIndex(g => g.Id == groupId);
        if (i >= 0) SignalGroups[i] = SignalGroups[i] with { Notes = notes };
    }

    public Dictionary<string, string?> AliasSet { get; } = new();
    public WatchMutationResult SetSignalAlias(
        string signalKey, string? alias, string? messageName = null, ChannelId? channel = null)
    {
        var match = WatchRowMatcher.Find(WatchedSignals, signalKey, messageName, CurrentDbc, channel);
        if (match.IsAmbiguous) return WatchMutationResult.Ambiguous(match.AmbiguousCandidates);
        if (match.Row is null) return WatchMutationResult.NotFound;
        AliasSet[signalKey] = alias;
        match.Row.Alias = alias;
        return WatchMutationResult.Applied;
    }

    public List<ReplayFrame> Frames { get; } = new();

    /// <summary>多源测试用：按 source 返回不同帧；为空时回退 <see cref="Frames"/>。</summary>
    public Dictionary<string, List<ReplayFrame>> FramesBySource { get; } = new(StringComparer.Ordinal);

    public IReadOnlyList<ReplayFrame> GetFrames(string sourceId) =>
        FramesBySource.TryGetValue(sourceId, out var frames) ? frames : Frames;

    /// <summary>是否模拟 headless（MCP）宿主；默认 false = 桌面语义。</summary>
    public bool IsHeadless { get; set; }

    /// <summary>4e-3：J1939 重组数据是否存在。默认 false（无宿主场景）。</summary>
    public bool HasJ1939Reassembly { get; set; }

    public NmToolSnapshot? NmSnapshotValue { get; set; }
    public Exception? NmSnapshotException { get; set; }

    /// <summary>每次 <see cref="IChatToolContext.GetNmSnapshotAsync"/> 的入参，
    /// 用于断言工具是否把窗口参数原样透传。</summary>
    public List<NmToolQuery> NmQueries { get; } = new();

    /// <summary>模拟 NmFlow 的按查询缓存：开启后同一 query 只"分析"一次，
    /// 用于断言钻取不会重新扫帧。</summary>
    public bool CacheNmSnapshotsByQuery { get; set; }

    /// <summary>缓存未命中的次数（= 真正取快照/分析的次数）。</summary>
    public int NmAnalysisCount { get; private set; }

    /// <summary>已加载 trace source 的 id 列表（spec §8.1 多源显式校验）。</summary>
    public List<string> LoadedSourceIds { get; } = new();
    IReadOnlyList<string> IChatToolContext.LoadedSourceIds => LoadedSourceIds;

    private readonly Dictionary<NmToolQuery, NmToolSnapshot> _nmByQuery = new();

    Task<NmToolSnapshot> IChatToolContext.GetNmSnapshotAsync(NmToolQuery query, CancellationToken ct)
    {
        NmQueries.Add(query);
        if (NmSnapshotException is not null) throw NmSnapshotException;

        if (CacheNmSnapshotsByQuery && _nmByQuery.TryGetValue(query, out var cached))
            return Task.FromResult(cached);

        NmAnalysisCount++;
        if (NmSnapshotValue is null) throw new InvalidOperationException("NmSnapshotValue not set");
        if (CacheNmSnapshotsByQuery) _nmByQuery[query] = NmSnapshotValue;
        return Task.FromResult(NmSnapshotValue);
    }
}
