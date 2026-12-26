using System.Globalization;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.ViewModels;

/// <summary>一次 viewport 恢复的结果：告警、重建数、仍未落定（Pending/Built/PlotReady）的项数。</summary>
public sealed record TraceViewerRestoreReport(
    IReadOnlyList<string> Warnings, int Rebuilt, int Pending);

/// <summary>单个 series 的 viewport 恢复状态（spec §4.3）。</summary>
internal enum TraceSeriesRestoreState
{
    /// <summary>已解析身份，等待源/Plot；仍在当前恢复事务内。</summary>
    Pending,
    /// <summary>series 已加入 <see cref="TraceChartViewModel.Series"/>。</summary>
    Built,
    /// <summary>View 已创建 Plot 并完成 <see cref="TraceViewerViewModel.PopulatePlot"/>。</summary>
    PlotReady,
    /// <summary>保存的 viewport 已应用到该 series 的 Plot。</summary>
    Applied,
    /// <summary>本次会话已成功保存，但源仍未恢复（spec §4.8）；不再抑制轴同步。</summary>
    DeferredOriginal,
}

public sealed partial class TraceViewerViewModel
{
    /// <summary>
    /// 每 series 的恢复会话：状态、稳定身份→生效键映射、待应用轴与用户移除记录。
    /// 用按项状态而非全局布尔，允许多个来源的项同时处于不同阶段。
    /// </summary>
    private sealed class ViewportRestoreSession
    {
        public Dictionary<string, TraceSeriesRestoreState> States { get; } =
            new(StringComparer.Ordinal);

        public Dictionary<string, string> SavedToEffective { get; } =
            new(StringComparer.Ordinal);

        public Dictionary<string, TraceViewerViewportEntry> Viewports { get; } =
            new(StringComparer.Ordinal);

        public HashSet<string> UserRemoved { get; } = new(StringComparer.Ordinal);

        /// <summary>存在未 Applied 的项：视图交互（填充完成等）继续按 pending 处理。</summary>
        public bool Active => States.Values.Any(s =>
            s is TraceSeriesRestoreState.Pending or TraceSeriesRestoreState.Built
                or TraceSeriesRestoreState.PlotReady);

        /// <summary>
        /// SourcesChanged 期间的轴重置抑制（spec §4.6 / Ruling P43）：只有仍在恢复中
        /// （Pending/Built/PlotReady）的项才抑制；全部 Applied 或转 DeferredOriginal 后
        /// 恢复用户触发的 X 同步。Applied 项本身的保存轴在 PlotReady 时已应用，
        /// 正常同步不会重放它。
        /// </summary>
        public bool SuppressAxisSync => Active;
    }

    // codec / coordinator 与恢复流共用的稳定视图实例身份（spec §4.1）。
    private const string ViewportViewInstanceId = "traceviewer";

    private ViewportRestoreSession? _viewportRestore;

    public bool IsViewportRestoreActive => _viewportRestore?.Active == true;

    public IReadOnlySet<string> UserRemovedViewportKeys =>
        _viewportRestore?.UserRemoved ?? new HashSet<string>(StringComparer.Ordinal);

    /// <summary>测试探针：成功 Apply 的次数（重复 Loaded 幂等重放会计多次）。</summary>
    internal int AppliedViewportCountForTest { get; private set; }

    /// <summary>
    /// 按持久身份重建 series，并为每个项登记恢复状态。Resolver 未解析 / 源缺失 /
    /// DBC 报文或信号缺失 / 零帧一律 warning + Pending，绝不伪造 series。
    /// <para>
    /// 本方法不自动应用保存轴：延迟 Apply 只经 View 的
    /// <c>OnChartPlotLoaded → <see cref="NotifyPlotReady"/></c>（spec §4.4）。
    /// </para>
    /// </summary>
    public TraceViewerRestoreReport RestoreViewports(
        TraceViewerViewportState state, WorkspaceViewStateContext context)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(context);

        var session = _viewportRestore ??= new ViewportRestoreSession();
        var warnings = new List<string>(state.Warnings);
        var rebuilt = 0;

        foreach (var key in state.PlottedSeries)
        {
            // 每项最多重建一次：重复 Apply 不得重复添加 series 或重复触发填充。
            if (session.States.TryGetValue(key.StableKey, out var existing)
                && existing is not TraceSeriesRestoreState.Pending)
            {
                continue;
            }

            if (context.Sources.ToRuntimeSourceId(
                    WorkspaceSourceDomain.TraceViewer, ViewportViewInstanceId,
                    key.PersistedSourceId) is not { } runtimeSourceId)
            {
                warnings.Add($"ViewportSourceUnresolved:{key.PersistedSourceId}");
                session.States[key.StableKey] = TraceSeriesRestoreState.Pending;
                continue;
            }

            var source = _registry.Sources.FirstOrDefault(s => s.SourceId == runtimeSourceId);
            if (source is null || WatchDbc(runtimeSourceId, key.Channel) is not { } dbc)
            {
                warnings.Add($"ViewportSourceMissing:{runtimeSourceId}");
                session.States[key.StableKey] = TraceSeriesRestoreState.Pending;
                continue;
            }

            if (!TryParseCanIdHex(key.CanIdHex, out var lookupId))
            {
                warnings.Add($"ViewportSignalMissing:{key.CanIdHex}.{key.SignalName}");
                session.States[key.StableKey] = TraceSeriesRestoreState.Pending;
                continue;
            }

            // 先按报文名（标准/扩展同数值时唯一可靠），再按裸 ID 数值回退——
            // 与 PlotSignalFromTableRow 的现有两段式查找同口径。
            var msg = ResolveMessageForSavedKey(dbc, key, lookupId);
            if (msg is null)
            {
                warnings.Add($"ViewportSignalMissing:{key.CanIdHex}.{key.SignalName}");
                session.States[key.StableKey] = TraceSeriesRestoreState.Pending;
                continue;
            }

            // 格式位以解析出的 DBC 报文为准（spec §4.1 的 canIdHex 是裸 ID，
            // 现有 AddToWatch 的 3 位形态也分不出标准/扩展）。用 key 长度推断会把
            // 扩展帧画到标准报文信号上，或让同数值的扩展报文恢复失败。
            var isExtended = (msg.Id & 0x80000000u) != 0;
            var buildLookupId = msg.Id & 0x7FFFFFFFu;

            // 报文接收点车道：保存键的信号名是哨兵 "*"。不解析信号定义，
            // 直接重建整条报文的接收点序列；否则永远解析不到信号 → 永久 Pending，
            // 恢复期抑制全局轴同步并残留孤儿序列。
            if (string.Equals(
                    key.SignalName, WatchedSignalRow.MessageSignalSentinel,
                    StringComparison.Ordinal))
            {
                var builtLane = BuildMessageChartSeriesForSource(
                    source, buildLookupId, key.CanIdHex, isExtended, msg.Name, key.Channel);
                if (builtLane is null)
                {
                    warnings.Add($"ViewportZeroFrame:{key.CanIdHex}.{key.SignalName}");
                    session.States[key.StableKey] = TraceSeriesRestoreState.Pending;
                    continue;
                }
                RegisterRestoredSeries(key, builtLane, state, session);
                rebuilt++;
                continue;
            }

            var sig = msg.Signals.FirstOrDefault(s => s.Name == key.SignalName);
            if (sig is null)
            {
                warnings.Add($"ViewportSignalMissing:{key.CanIdHex}.{key.SignalName}");
                session.States[key.StableKey] = TraceSeriesRestoreState.Pending;
                continue;
            }

            var built = BuildOneChartSeriesForSource(
                source, sig, buildLookupId, key.CanIdHex, key.SignalName, isExtended, msg.Name,
                key.Channel);
            if (built is null)
            {
                warnings.Add($"ViewportZeroFrame:{key.CanIdHex}.{key.SignalName}");
                session.States[key.StableKey] = TraceSeriesRestoreState.Pending;
                continue;
            }

            RegisterRestoredSeries(key, built, state, session);
            rebuilt++;
        }

        return new TraceViewerRestoreReport(
            warnings, rebuilt, session.States.Count(s => s.Value is
                TraceSeriesRestoreState.Pending or TraceSeriesRestoreState.Built
                or TraceSeriesRestoreState.PlotReady));
    }

    /// <summary>
    /// View 在 <c>OnChartPlotLoaded</c>（RegisterPlot + PopulatePlot 之后）调用。
    /// Built→PlotReady 只发生一次；已 Applied 的项允许幂等重放保存轴（浮动/重挂载）。
    /// 没有保存轴可应用的项直接置 Applied，避免永久停在 PlotReady 抑制全局同步。
    /// </summary>
    public void NotifyPlotReady(string effectiveKey)
    {
        var session = _viewportRestore;
        if (session is null) return;

        var savedKey = FindSavedKey(session, effectiveKey);
        if (savedKey is null) return;

        var state = session.States.GetValueOrDefault(savedKey);
        if (state is not (TraceSeriesRestoreState.Built
            or TraceSeriesRestoreState.PlotReady or TraceSeriesRestoreState.Applied))
        {
            return;
        }

        if (state == TraceSeriesRestoreState.Built)
            session.States[savedKey] = TraceSeriesRestoreState.PlotReady;

        if (!session.Viewports.TryGetValue(savedKey, out var viewport))
        {
            // Ruling P7c：没有对应 viewport 条目时无轴可应用，直接完成本项。
            session.States[savedKey] = TraceSeriesRestoreState.Applied;
            return;
        }

        if (ChartViewModel.ApplyViewportTo(
                effectiveKey, viewport.XMin, viewport.XMax,
                viewport.IsFocused, viewport.IsCollapsed))
        {
            session.States[savedKey] = TraceSeriesRestoreState.Applied;
            AppliedViewportCountForTest++;
        }
    }

    public bool IsViewportRestorePending(string effectiveKey)
    {
        var session = _viewportRestore;
        if (session is null) return false;
        var savedKey = FindSavedKey(session, effectiveKey);
        return savedKey is not null
               && session.States.GetValueOrDefault(savedKey)
                   is TraceSeriesRestoreState.Pending or TraceSeriesRestoreState.Built
                   or TraceSeriesRestoreState.PlotReady;
    }

    /// <summary>该 series 是否来自保存的 viewport（含 Deferred/Applied）；决定完成回调是否允许改 X。</summary>
    public bool IsViewportRestoreManaged(string effectiveKey)
        => _viewportRestore?.SavedToEffective.Values
            .Contains(effectiveKey, StringComparer.Ordinal) == true;

    /// <summary>
    /// 成功保存后调用：仍未解析/未建 series 的 Pending 项转 DeferredOriginal。
    /// Built/PlotReady 不降级——它们的 Plot 可能晚到，保存轴仍须能应用（Ruling P22）。
    /// Deferred 不再抑制用户触发的轴同步，也仍保留原文（spec §4.8）。
    /// </summary>
    public void MarkSavedAndDeferPending()
    {
        if (_viewportRestore is not { } session) return;
        foreach (var key in session.States.Keys.ToList())
        {
            if (session.States[key] == TraceSeriesRestoreState.Pending)
                session.States[key] = TraceSeriesRestoreState.DeferredOriginal;
        }
    }

    /// <summary>
    /// 清空本次恢复会话（状态/映射/待应用轴/用户移除记录）。Task 13 在 codec.Apply
    /// 进入新文档或重放重建时调用，Task 15 在 Remove→Create 复用时调用；防止旧文档的
    /// Deferred/Applied/UserRemoved 泄漏到新文档。
    /// </summary>
    internal void ResetViewportRestoreSession()
        => _viewportRestore = null;

    /// <summary>记录真实用户 Unplot/Remove；只有已 Applied 的项才允许在后续捕获中删除。</summary>
    internal void RecordUserRemoved(string effectiveKey)
    {
        if (_viewportRestore is not { } session) return;
        var savedKey = FindSavedKey(session, effectiveKey);
        if (savedKey is not null
            && session.States.GetValueOrDefault(savedKey) == TraceSeriesRestoreState.Applied)
        {
            session.UserRemoved.Add(savedKey);
        }
    }

    /// <summary>
    /// 捕获当前 live series 的 viewport（spec §4.7 的 live 侧）。运行时 ID 永不作为
    /// 持久身份：resolver 无法给出 persisted id 时 Key/PersistedSourceId 均为 null，
    /// 由 codec 保留 original 原文。
    /// </summary>
    public IReadOnlyList<TraceViewerLiveViewport> CaptureViewportSeries(
        WorkspaceViewStateContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var items = new List<TraceViewerLiveViewport>(ChartViewModel.Series.Count);
        foreach (var series in ChartViewModel.Series)
        {
            var persisted = context.Sources.ToPersistedSourceId(
                WorkspaceSourceDomain.TraceViewer, ViewportViewInstanceId, series.SourceId);
            if (persisted is null)
            {
                // spec §4.7 warning 通道：无法解析持久身份时保留 original，
                // 不得把运行时 ID 写盘，也不得静默。
                _logger.LogWarning(
                    "Viewport capture cannot resolve persisted identity for " +
                    "runtime source {SourceId} (series {EffectiveKey}); original state will be kept",
                    series.SourceId, series.EffectiveKey);
            }
            var plot = ChartViewModel.PlotResolver?.Invoke(series.EffectiveKey);
            double? xMin = null, xMax = null;
            if (plot is not null)
            {
                var min = plot.Axes.Bottom.Min;
                var max = plot.Axes.Bottom.Max;
                if (double.IsFinite(min) && double.IsFinite(max))
                {
                    xMin = min;
                    xMax = max;
                }
            }

            var key = persisted is null
                ? null
                : new TraceViewerPlottedSeriesKey(
                    persisted,
                    series.MessageName,
                    CanIdHexOf(series.SignalKey),
                    SignalNameOf(series.SignalKey),
                    series.Channel);
            items.Add(new TraceViewerLiveViewport(
                key, persisted, xMin, xMax, series.IsFocused, series.IsCollapsed));
        }

        return items;
    }

    /// <summary>把重建出的序列登记进恢复会话：建 series、记映射、挂待应用视口。</summary>
    private void RegisterRestoredSeries(
        TraceViewerPlottedSeriesKey key, TraceChartSeries built,
        TraceViewerViewportState state, ViewportRestoreSession session)
    {
        if (!ChartViewModel.Series.Any(s => s.EffectiveKey == built.EffectiveKey))
            ChartViewModel.AddSeries(built);

        session.SavedToEffective[key.StableKey] = built.EffectiveKey;
        var viewport = state.Viewports.FirstOrDefault(v => v.Key.StableKey == key.StableKey);
        if (viewport is not null)
            session.Viewports[key.StableKey] = viewport;
        session.States[key.StableKey] = TraceSeriesRestoreState.Built;
    }

    /// <summary>内部同步抑制探针：恢复会话仍有未 Applied 的项（Pending/Built/PlotReady）。</summary>
    private bool IsViewportRestoreSyncSuppressed =>
        _viewportRestore?.SuppressAxisSync == true;

    /// <summary>反向查找生效键对应的稳定身份；未管理项返回 null。</summary>
    private static string? FindSavedKey(ViewportRestoreSession session, string effectiveKey)
    {
        foreach (var pair in session.SavedToEffective)
        {
            if (string.Equals(pair.Value, effectiveKey, StringComparison.Ordinal))
                return pair.Key;
        }
        return null;
    }

    /// <summary>
    /// 解析保存的 canIdHex。只取裸数值并掩掉可能的 IDE 位；标准/扩展格式由
    /// 解析出的 DBC 报文决定，不再从字符串长度推断（J1939/既有 3 位形态都不 lose）。
    /// </summary>
    private static bool TryParseCanIdHex(string canIdHex, out uint rawId)
    {
        rawId = 0;
        if (string.IsNullOrEmpty(canIdHex)
            || !canIdHex.StartsWith("0x", StringComparison.Ordinal))
        {
            return false;
        }

        if (!uint.TryParse(
                canIdHex.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture,
                out var parsed))
        {
            return false;
        }

        rawId = parsed & 0x7FFFFFFFu;
        return true;
    }

    /// <summary>按保存的报文名优先、裸 ID 数值回退的顺序定位 DBC 报文。</summary>
    private static Message? ResolveMessageForSavedKey(
        DbcDocument dbc, TraceViewerPlottedSeriesKey key, uint lookupId)
    {
        if (!string.IsNullOrEmpty(key.MessageName))
        {
            var byName = dbc.Messages.FirstOrDefault(m =>
                string.Equals(m.Name, key.MessageName, StringComparison.Ordinal)
                && (m.Id & 0x7FFFFFFFu) == lookupId);
            if (byName is not null) return byName;
        }

        return FindMessageForWatch(dbc, lookupId);
    }

    private static string CanIdHexOf(string signalKey) => SplitSignalKey(signalKey).CanIdHex;

    private static string SignalNameOf(string signalKey) => SplitSignalKey(signalKey).SignalName;

    /// <summary>从 <see cref="TraceChartSeries.SignalKey"/>（<c>0x100.RPM</c>）派生；
    /// 派生失败返回空串，不得抛。</summary>
    private static (string CanIdHex, string SignalName) SplitSignalKey(string signalKey)
    {
        if (string.IsNullOrEmpty(signalKey)) return ("", "");
        var dot = signalKey.IndexOf('.');
        if (dot <= 0) return ("", "");
        return (signalKey[..dot], signalKey[(dot + 1)..]);
    }
}
