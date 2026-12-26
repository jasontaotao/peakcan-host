using System.Collections.ObjectModel;
using PeakCan.Host.App.Services.Nm;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.Services.ChatTools;

/// <summary>
/// 单例 <see cref="IChatToolContext"/>（子 spec §2.2）。
/// <para>
/// <b>为什么不能继续由 TraceViewerViewModel 实现</b>：对话 VM 变成单例后，
/// 工具若还绑在 transient 的窗口 VM 上，单例会钉住一个已关闭窗口的实例——
/// 泄漏，且「AI 视图独立打开」时全部工具失效。
/// </para>
/// <para>
/// <b>三类成员的归属</b>：
/// <list type="bullet">
///   <item>会话级（监视列表、分组、DBC、NM 分析）→ 直接委托 singleton 服务，永远可用。</item>
///   <item>窗口级（图表、锚点、J1939 虚拟帧）→ 通过可选 <see cref="CurrentTraceViewHost"/>，
///     无窗口时降级。</item>
///   <item>混合（Seek / GetTraceInfo / GetFrames）→ 主体走 registry，可选并入窗口数据。</item>
/// </list>
/// </para>
/// </summary>
public sealed class TraceChatToolContext : IChatToolContext, ITraceViewHostAccessor
{
    private readonly ITraceSessionService _session;
    private readonly ITraceSessionRegistry _registry;
    private readonly DbcService _dbcService;
    private readonly NmAnalysisService _nmAnalysis;

    public TraceChatToolContext(
        ITraceSessionService session,
        ITraceSessionRegistry registry,
        DbcService dbcService,
        NmAnalysisService nmAnalysis)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _dbcService = dbcService ?? throw new ArgumentNullException(nameof(dbcService));
        _nmAnalysis = nmAnalysis ?? throw new ArgumentNullException(nameof(nmAnalysis));
    }

    /// <summary>
    /// 当前 TraceViewer 窗口的宿主；无窗口时为 null。**调用方不得缓存**——
    /// 它随窗口开关变化。注册/注销都在 UI 线程。
    /// </summary>
    public ITraceViewHost? CurrentTraceViewHost { get; private set; }

    public void AttachTraceViewHost(ITraceViewHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        CurrentTraceViewHost = host;
    }

    public void DetachTraceViewHost(ITraceViewHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        // 只有仍是自己时才清空：避免「新窗口已注册 → 旧窗口晚到的 Detach 把它抹掉」。
        // TraceViewer 是 transient，快速开关窗口时这个时序真实存在。
        if (ReferenceEquals(CurrentTraceViewHost, host)) CurrentTraceViewHost = null;
    }

    /// <summary>桌面宿主永远有（或可以打开）TraceViewer 窗口。</summary>
    public bool IsHeadless => false;

    /// <summary>当前宿主是否有 J1939 重组数据（无宿主为 false）。</summary>
    public bool HasJ1939Reassembly => CurrentTraceViewHost?.HasJ1939Reassembly ?? false;

    // ---- 窗口级读数（无宿主降级） ----

    public double AnchorTimestampSeconds
        => CurrentTraceViewHost?.AnchorTimestampSeconds ?? double.NaN;

    public double BlueAnchorTimestampSeconds
        => CurrentTraceViewHost?.BlueAnchorTimestampSeconds ?? double.NaN;

    // ---- 会话级 ----

    public DbcDocument? CurrentDbc => _dbcService.Current;

    public IReadOnlyList<WatchedSignalRow> WatchedSignals => _session.WatchedSignals;

    public IReadOnlyList<WatchedSignalGroup> SignalGroups => _session.SignalGroups;

    public IReadOnlyList<string> LoadedSourceIds
        => _registry.Sources.Select(s => s.SourceId).ToArray();

    public void AddWatchedSignals(IEnumerable<WatchedSignalRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var rowList = rows.ToList();
        if (rowList.Count == 0) return;

        // 集合变更 + 画图 + 刷新必须在同一次 UI 封送里：
        // 监视列表页不可见时，DataGrid 的容器生成器会漏掉批量 Add 事件，
        // 强制 Refresh 让它在可见时从真实集合重新同步。
        ((Action)(() =>
        {
            foreach (var row in rowList)
                _session.WatchedSignals.Add(row);

            if (CurrentTraceViewHost is { } host)
            {
                foreach (var row in rowList)
                    host.PlotSignal(row);
                host.RefreshFrameCounts();
                if (!double.IsNaN(host.AnchorTimestampSeconds))
                    host.RefreshAtAnchor(host.AnchorTimestampSeconds);
                if (!double.IsNaN(host.BlueAnchorTimestampSeconds))
                    host.RefreshAtAnchorBlue(host.BlueAnchorTimestampSeconds);
            }

            System.Windows.Data.CollectionViewSource
                .GetDefaultView(_session.WatchedSignals).Refresh();
        })).RunOnUi();
    }

    public WatchMutationResult RemoveWatchedSignal(
        string signalKey, string? messageName = null, ChannelId? channel = null)
    {
        var result = WatchMutationResult.NotFound;
        ((Action)(() =>
        {
            // 同数值 ID 的标准/扩展报文同名信号时，裸键会命中两行——报 ambiguous，
            // 不猜（删错对象比报错更难发现）。
            var match = WatchRowMatcher.Find(
                _session.WatchedSignals, signalKey, messageName, _dbcService.Current, channel);
            if (match.IsAmbiguous)
            {
                result = WatchMutationResult.Ambiguous(match.AmbiguousCandidates);
                return;
            }
            if (match.Row is null) return;

            // 先撤图表曲线再删行，否则 AI 删掉的信号曲线会残留在图上。
            CurrentTraceViewHost?.UnplotSignal(match.Row);
            _session.WatchedSignals.Remove(match.Row);
            result = WatchMutationResult.Applied;

            if (CurrentTraceViewHost is { } host)
            {
                if (!double.IsNaN(host.AnchorTimestampSeconds))
                    host.RefreshAtAnchor(host.AnchorTimestampSeconds);
                if (!double.IsNaN(host.BlueAnchorTimestampSeconds))
                    host.RefreshAtAnchorBlue(host.BlueAnchorTimestampSeconds);
            }
            System.Windows.Data.CollectionViewSource
                .GetDefaultView(_session.WatchedSignals).Refresh();
        })).RunOnUi();
        return result;
    }

    public void RefreshAtAnchor(double timestampSeconds)
        => ((Action)(() => CurrentTraceViewHost?.RefreshAtAnchor(timestampSeconds))).RunOnUi();

    public void RefreshAtAnchorBlue(double timestampSeconds)
        => ((Action)(() => CurrentTraceViewHost?.RefreshAtAnchorBlue(timestampSeconds))).RunOnUi();

    // ---- 混合：主体在 registry，可选并入窗口数据 ----

    /// <summary>
    /// 主源的播放服务。**不需要窗口**：<c>_masterService</c> 只是
    /// <c>registry.GetService(MasterSourceId)</c> 的缓存（窗口 VM 的 SourceFlow 里
    /// 就是这么赋值的）。AI 视图独立打开时 seek 仍然可用。
    /// </summary>
    private ITraceViewerService? ResolveMasterService()
    {
        var sources = _registry.Sources;
        if (sources.Count == 0) return null;

        var masterId = _session.MasterSourceId;
        var master = string.IsNullOrEmpty(masterId)
            ? null
            : sources.FirstOrDefault(s => string.Equals(s.SourceId, masterId, StringComparison.Ordinal));
        // 与窗口 VM 的 master 不变式一致：MasterSourceId 失效时回退第一个源。
        return _registry.GetService((master ?? sources[0]).SourceId);
    }

    public bool Seek(double timestampSeconds)
    {
        var service = ResolveMasterService();
        if (service is null) return false;
        ((Action)(() => service.Seek(timestampSeconds))).RunOnUi();
        return true;
    }

    public TraceInfo GetTraceInfo()
    {
        var sources = _registry.Sources;
        var sourceInfos = new List<TraceSourceInfo>(sources.Count);
        foreach (var s in sources)
        {
            var frames = _registry.GetFrames(s.SourceId);
            sourceInfos.Add(new TraceSourceInfo(
                s.SourceId,
                s.DisplayName,
                s.Path,
                frames.Count,
                string.IsNullOrEmpty(s.CanIdFilter) ? null : s.CanIdFilter));
        }
        var master = ResolveMasterService();
        return new TraceInfo(
            TotalDuration: master?.TotalDuration ?? 0.0,
            SourceCount: sources.Count,
            DbcLoaded: _dbcService.Current is not null,
            DbcPath: string.IsNullOrEmpty(_dbcService.Current?.SourcePath)
                ? null
                : _dbcService.Current!.SourcePath,
            CurrentTimestamp: master?.CurrentTimestamp ?? 0.0,
            WallClockOrigin: sources.Count > 0 ? sources[0].WallClockOrigin : null,
            Sources: sourceInfos);
    }

    /// <summary>
    /// 取帧并并入 J1939 重组虚拟帧。多帧报文（BRM/BCP）在原始帧里只有 TP.CM/TP.DT，
    /// 不并入则 <c>get_signal_overview</c> / <c>search_signal_trace</c> /
    /// <c>anomaly_scan</c> / <c>analyze_timing_sequence</c> 全部零命中。
    /// </summary>
    public IReadOnlyList<ReplayFrame> GetFrames(string sourceId)
    {
        var raw = _registry.GetFrames(sourceId);
        if (CurrentTraceViewHost is not { } host || host.J1939VirtualFrames.Count == 0)
            return raw;
        return raw.Concat(host.J1939VirtualFrames).ToList();
    }

    // ---- 会话级查询 ----

    public DbcInfo GetDbcInfo()
    {
        var dbc = _dbcService.Current;
        if (dbc is null)
            return new DbcInfo(null, 0, 0, Array.Empty<string>(), null);
        return new DbcInfo(
            Version: dbc.Version,
            MessageCount: dbc.Messages.Count,
            SignalCount: dbc.Messages.Sum(m => m.Signals.Count),
            Nodes: dbc.Nodes.Select(n => n.Name).ToList(),
            SourcePath: string.IsNullOrEmpty(dbc.SourcePath) ? null : dbc.SourcePath);
    }

    // ---- 分组（会话级） ----

    public string CreateGroup(string name, IReadOnlyList<string>? signalKeys)
    {
        var group = new WatchedSignalGroup(
            Id: Guid.NewGuid().ToString("N"),
            Name: name,
            Notes: null,
            SignalKeys: signalKeys is null || signalKeys.Count == 0
                ? Array.Empty<string>()
                : signalKeys.ToList());
        ((Action)(() => _session.SignalGroups.Add(group))).RunOnUi();
        return group.Id;
    }

    public int AddToGroup(string groupId, IReadOnlyList<string> signalKeys)
    {
        var added = 0;
        ((Action)(() =>
        {
            var groups = _session.SignalGroups;
            for (int i = 0; i < groups.Count; i++)
            {
                if (groups[i].Id != groupId) continue;
                var existing = groups[i].SignalKeys;
                var toAdd = signalKeys.Except(existing).ToList();
                if (toAdd.Count > 0)
                {
                    groups[i] = groups[i] with { SignalKeys = existing.Concat(toAdd).ToList() };
                }
                added = toAdd.Count;
                return;
            }
        })).RunOnUi();
        return added;
    }

    public int RemoveFromGroup(string groupId, IReadOnlyList<string> signalKeys)
    {
        var removed = 0;
        ((Action)(() =>
        {
            var groups = _session.SignalGroups;
            for (int i = 0; i < groups.Count; i++)
            {
                if (groups[i].Id != groupId) continue;
                var existing = groups[i].SignalKeys;
                var remaining = existing.Except(signalKeys).ToList();
                removed = existing.Count - remaining.Count;
                if (removed > 0)
                {
                    groups[i] = groups[i] with { SignalKeys = remaining };
                }
                return;
            }
        })).RunOnUi();
        return removed;
    }

    public void SetGroupNotes(string groupId, string notes)
    {
        ((Action)(() =>
        {
            var groups = _session.SignalGroups;
            for (int i = 0; i < groups.Count; i++)
            {
                if (groups[i].Id != groupId) continue;
                groups[i] = groups[i] with { Notes = notes };
                return;
            }
        })).RunOnUi();
    }

    public WatchMutationResult SetSignalAlias(
        string signalKey, string? alias, string? messageName = null, ChannelId? channel = null)
    {
        var result = WatchMutationResult.NotFound;
        ((Action)(() =>
        {
            var match = WatchRowMatcher.Find(
                _session.WatchedSignals, signalKey, messageName, _dbcService.Current, channel);
            if (match.IsAmbiguous)
            {
                result = WatchMutationResult.Ambiguous(match.AmbiguousCandidates);
                return;
            }
            if (match.Row is null) return;

            match.Row.Alias = alias;
            result = WatchMutationResult.Applied;
        })).RunOnUi();
        return result;
    }

    public async Task<NmToolSnapshot> GetNmSnapshotAsync(NmToolQuery query, CancellationToken ct)
        => await _nmAnalysis.GetSnapshotAsync(query, ct).ConfigureAwait(true);
}
