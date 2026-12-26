using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.Services;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class TraceViewerViewModel
{
    // Watch list + chart plotting (v3.15.0 MINOR + earlier patches).
    // Methods moved verbatim from TraceViewerViewModel.cs.
    //
    // Cross-flow references (all stay as plain calls via partial-class visibility):
    //   - AddToWatch + FinalizePickerAdds → RefreshFrameCounts (Flow C)
    //   - PlotSignalFromTableRow → BuildOneChartSeriesForSource (Flow D helper, stays in main file)
    //   - PlotSignalFromTableRow → ChartViewModel.AddSeries/SyncYAxes/SyncXAxis (TraceChartViewModel members)

    /// <summary>
    /// v3.14.3 PATCH: opt-in/opt-out handler invoked from the DataGrid
    /// checkbox Click handler in <c>TraceViewerView.xaml.cs</c>.
    /// Decides whether to add or remove chart series based on the
    /// new <see cref="TraceSignalRow.IsPlotted"/> value (the binding
    /// updates it before this method fires, thanks to
    /// <c>UpdateSourceTrigger=PropertyChanged</c>).
    /// </summary>
    [RelayCommand]
    public void TogglePlot(WatchedSignalRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.IsPlotted)
            PlotSignalFromTableRow(row);
        else
            UnplotSignalFromTableRow(row);
    }

    /// <summary>
    /// v3.14.3 PATCH: explicit opt-in. Tests and programmatic callers
    /// use this directly (no binding lag concerns). Production XAML
    /// uses <see cref="TogglePlot(WatchedSignalRow)"/> which inspects
    /// the row's <see cref="WatchedSignalRow.IsPlotted"/> after the
    /// binding has updated it.
    /// </summary>
    public void SetPlotOptIn(WatchedSignalRow row, bool optIn)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (optIn)
            PlotSignalFromTableRow(row);
        else
            UnplotSignalFromTableRow(row);
    }

    /// <summary>
    /// v3.14.3 PATCH back-compat: legacy overload accepting the old
    /// <see cref="TraceSignalRow"/> record. Wraps the call by
    /// forwarding via the row's INPC fields (SignalKey / SignalName /
    /// CanIdHex). New code should call the
    /// <see cref="SetPlotOptIn(WatchedSignalRow, bool)"/> overload
    /// directly. The wrapping builds a transient
    /// <see cref="WatchedSignalRow"/> from the legacy row's fields.
    /// </summary>
    public void SetPlotOptIn(TraceSignalRow row, bool optIn)
    {
        ArgumentNullException.ThrowIfNull(row);
        var transient = new WatchedSignalRow(
            canIdHex: row.CanIdHex,
            messageName: "",
            signalName: row.SignalName,
            unit: row.Unit);
        SetPlotOptIn(transient, optIn);
    }

    /// <summary>
    /// v3.15.0 MINOR: add a signal to the user's watch list. Invoked
    /// from the <c>+ Add to watch…</c> toolbar button (which opens a
    /// <c>DbcTreePickerWindow</c> for the user to pick a message +
    /// signal). Creates a new <see cref="WatchedSignalRow"/>,
    /// appends to <see cref="WatchedSignals"/>, and immediately plots
    /// the chart series for the watched source(s). Idempotent on
    /// duplicate (canId, signalName, sourceId) — silently no-ops if
    /// the row already exists.
    /// <para>
    /// Not decorated with <c>[RelayCommand]</c> because the toolkit's
    /// generator does not support 3-arg signatures. Callers (XAML
    /// code-behind, programmatic) invoke this method directly.
    /// </para>
    /// </summary>
    public void AddToWatch(uint canId, string signalName, string sourceId)
    {
        if (_dbcService.Current is null) return;
        var dbc = _dbcService.Current;

        // Lookup the message + signal in the DBC.
        var maskedId = canId & 0x7FFFFFFFu;
        var msg = FindMessageForWatch(dbc, canId);
        if (msg is null) return;
        var sig = msg.Signals.FirstOrDefault(s => s.Name == signalName);
        if (sig is null) return;
        var isExtended = (msg.Id & 0x80000000u) != 0;

        // Treat empty string as "all sources" (cross-source watch).
        string? pinnedSource = string.IsNullOrEmpty(sourceId) ? null : sourceId;

        // Idempotent: dedupe on (canId, signalName, sourceId).
        var canIdHex = FormatCanIdHex(maskedId);
        var existing = WatchedSignals.FirstOrDefault(w =>
            !w.IsPlaceholder
            && w.CanIdHex == canIdHex
            && w.MessageName == msg.Name
            && w.SignalName == signalName
            && w.SourceId == pinnedSource
            && w.Channel is null
            && (w.IsExtended is null || w.IsExtended == isExtended));
        if (existing is not null) return;

        var row = new WatchedSignalRow(
            canIdHex: canIdHex,
            messageName: msg.Name,
            signalName: signalName,
            unit: sig.Unit,
            sourceId: pinnedSource,
            isExtended: isExtended);
        // v3.16.2 PATCH: back to the original single-call semantics —
        // Add + RefreshFrameCounts + Plot + remove placeholder all in
        // one pass. Safe when called once (tests, programmatic) — the
        // ItemContainerGenerator confusion only happens with rapid
        // bursts of multiple AddToWatch calls (the picker flow), which
        // uses the new AddToWatchForPicker + FinalizePickerAdds pair.
        WatchedSignals.Add(row);

        // v3.15.0 MINOR: refresh FrameCount + LatestValue for the new
        // row from the current bucket so the watch list immediately
        // shows how many frames are available.
        RefreshFrameCounts();

        // Auto-plot: the user just added this — show them the data
        // immediately. PlotSignalFromTableRow accepts a WatchedSignalRow.
        PlotSignalFromTableRow(row);

        // Drop any placeholder row when the first real watch entry is added.
        var placeholders = WatchedSignals.Where(w => w.IsPlaceholder).ToList();
        foreach (var ph in placeholders)
            WatchedSignals.Remove(ph);
    }

    /// <summary>
    /// 按通道拆行的 picker 批量添加：显式 <paramref name="channel"/> → 只建/取该通道行；
    /// 未指定 → 从已加载帧取该信号出现的不同通道（无帧 → 建 Channel=null 聚合行）。
    /// </summary>
    public IReadOnlyList<WatchedSignalRow> AddToWatchForPickerAll(
        uint canId, string signalName, string sourceId, ChannelId? channel = null)
    {
        if (_dbcService.Current is null) return Array.Empty<WatchedSignalRow>();
        var dbc = _dbcService.Current;
        var maskedId = canId & 0x7FFFFFFFu;
        var msg = FindMessageForWatch(dbc, canId);
        if (msg is null) return Array.Empty<WatchedSignalRow>();
        var sig = msg.Signals.FirstOrDefault(s => s.Name == signalName);
        if (sig is null) return Array.Empty<WatchedSignalRow>();
        var isExtended = (msg.Id & 0x80000000u) != 0;

        string? pinnedSource = string.IsNullOrEmpty(sourceId) ? null : sourceId;
        var canIdHex = FormatCanIdHex(maskedId);
        IReadOnlyList<ChannelId?> targets;
        if (channel is { } explicitChannel)
        {
            targets = new ChannelId?[] { explicitChannel };
        }
        else
        {
            var channels = FindChannelsForMessage(msg.Id, pinnedSource);
            targets = channels.Count == 0
                ? new ChannelId?[] { null }
                : channels.Select(c => (ChannelId?)c).ToArray();
        }

        var rows = new List<WatchedSignalRow>(targets.Count);
        foreach (var target in targets)
        {
            var existing = WatchedSignals.FirstOrDefault(w =>
                !w.IsPlaceholder
                && w.CanIdHex == canIdHex
                && w.MessageName == msg.Name
                && w.SignalName == signalName
                && w.SourceId == pinnedSource
                && w.Channel == target
                && (w.IsExtended is null || w.IsExtended == isExtended));
            if (existing is not null)
            {
                rows.Add(existing);
                continue;
            }
            var row = new WatchedSignalRow(
                canIdHex: canIdHex, messageName: msg.Name, signalName: signalName,
                unit: sig.Unit, sourceId: pinnedSource, channelId: target,
                isExtended: isExtended);
            WatchedSignals.Add(row);
            rows.Add(row);
        }
        return rows;
    }

    public WatchedSignalRow AddToWatchForPicker(uint canId, string signalName, string sourceId)
    {
        var rows = AddToWatchForPickerAll(canId, signalName, sourceId);
        return rows.Count > 0 ? rows[0] : null!;
    }

    public IReadOnlyList<WatchedSignalRow> AddMessageToWatchForPickerAll(
        uint canId, string messageName, string sourceId)
    {
        if (_dbcService.Current is null) return Array.Empty<WatchedSignalRow>();
        var dbc = _dbcService.Current;
        var maskedId = canId & 0x7FFFFFFFu;
        var msg = FindMessageForWatch(dbc, canId);
        if (msg is null) return Array.Empty<WatchedSignalRow>();
        if (!string.Equals(msg.Name, messageName, StringComparison.Ordinal))
            return Array.Empty<WatchedSignalRow>();

        string? pinnedSource = string.IsNullOrEmpty(sourceId) ? null : sourceId;
        var canIdHex = FormatCanIdHex(maskedId);
        var isExtended = (msg.Id & 0x80000000u) != 0;
        var channels = FindChannelsForMessage(msg.Id, pinnedSource);
        IReadOnlyList<ChannelId?> targets = channels.Count == 0
            ? new ChannelId?[] { null }
            : channels.Select(c => (ChannelId?)c).ToArray();

        var rows = new List<WatchedSignalRow>(targets.Count);
        foreach (var target in targets)
        {
            var existing = WatchedSignals.FirstOrDefault(w =>
                !w.IsPlaceholder && w.IsMessage
                && w.CanIdHex == canIdHex
                && w.MessageName == msg.Name
                && w.SourceId == pinnedSource
                && w.Channel == target
                && (w.IsExtended is null || w.IsExtended == isExtended));
            if (existing is not null)
            {
                rows.Add(existing);
                continue;
            }
            var row = new WatchedSignalRow(
                canIdHex: canIdHex, messageName: msg.Name,
                signalName: WatchedSignalRow.MessageSignalSentinel, unit: "",
                sourceId: pinnedSource, kind: WatchRowKind.Message, channelId: target,
                isExtended: isExtended);
            WatchedSignals.Add(row);
            rows.Add(row);
        }
        return rows;
    }

    public WatchedSignalRow AddMessageToWatchForPicker(
        uint canId, string messageName, string sourceId)
    {
        var rows = AddMessageToWatchForPickerAll(canId, messageName, sourceId);
        return rows.Count > 0 ? rows[0] : null!;
    }

    /// <summary>已加载帧里该报文（按裸 ID + 格式）出现过的不同通道，升序。</summary>
    private List<ChannelId> FindChannelsForMessage(uint messageId, string? sourceId)
    {
        var rawId = messageId & 0x7FFFFFFFu;
        var isExtended = (messageId & 0x80000000u) != 0;
        var found = new SortedSet<ushort>();
        foreach (var source in _registry.Sources)
        {
            if (sourceId is not null && source.SourceId != sourceId) continue;
            foreach (var f in DecodeFramesForSource(source.SourceId))
            {
                if ((f.Id & 0x7FFFFFFFu) == rawId && f.IsExtended == isExtended)
                    found.Add(f.Channel);
            }
        }
        return found.Select(h => new ChannelId(h)).ToList();
    }

    /// <summary>
    /// v3.16.2 PATCH: finalize a batch of picker additions. Drops
    /// any placeholder, refreshes frame counts, and plots each
    /// added row. Designed to be called once after the picker
    /// returns, so the WatchedSignals collection has a single
    /// "add N rows" event followed by a single "remove placeholder"
    /// event (rather than the interleave that caused
    /// ItemContainerGenerator confusion in v3.16.1).
    /// <para>
    /// v3.16.6 PATCH BUGFIX (2-agent root-cause): the v3.16.2 design
    /// still fired N Add + 1 Remove events back-to-back, which races
    /// with the WPF ItemContainerGenerator's Recycling-mode bookkeeping
    /// when DataGrid EnableRowVirtualization=True. With 6+ signals
    /// selected in the picker, the Generator's cumulative count drifted
    /// by 1 from Items.Count ("累计计数 5 与实际计数 6 不相同") and
    /// threw InvalidOperationException on the next Refresh pass.
    /// <b>Fix:</b> collapse the picker finalize to a single Reset
    /// event (Clear) followed by all real rows in a deterministic
    /// order. Clear() forces the Generator to re-sync its cumulative
    /// count to 0 before the N Adds land — the cumulative count then
    /// matches Items.Count exactly. RefreshFrameCounts runs after
    /// the rebuild so FrameCount is correct on the first binding
    /// pass (no stale 0 values).
    /// </para>
    /// </summary>
    public void FinalizePickerAdds(IReadOnlyList<WatchedSignalRow> addedRows)
    {
        if (addedRows is null || addedRows.Count == 0)
        {
            // Even on no-op, ensure placeholder state is correct.
            EnsurePlaceholderRow();
            return;
        }

        // v3.16.6 PATCH: snapshot real rows (skip placeholder), Clear
        // the collection (1 Reset event → Generator re-syncs cumulative
        // count to 0), then re-Add the kept rows + the new picker rows
        // in a deterministic order. This avoids the N-Add + 1-Remove
        // interleave that races with WPF's Recycling generator
        // bookkeeping when DataGrid is virtualized.
        // v3.16.6 PATCH (B1 of this PATCH): dedupe addedRows against
        // `kept` by WatchId. AddToWatchForPicker returns the EXISTING
        // row (not a new one) when the user re-picks an already-watched
        // signal, and FinalizePickerAdds's contract is "addedRows are
        // rows to plot" — adding them all back to the collection would
        // double-list existing watches after the Clear. Match by WatchId
        // (the dedupe key) so the post-Clear state is identical to the
        // pre-Clear state + newly-added rows.
        var kept = WatchedSignals.Where(w => !w.IsPlaceholder).ToList();
        var keptIds = new HashSet<string>(kept.Select(r => r.WatchId), StringComparer.Ordinal);
        WatchedSignals.Clear();
        foreach (var row in kept) WatchedSignals.Add(row);
        foreach (var row in addedRows)
        {
            if (row is null) continue;
            if (keptIds.Contains(row.WatchId)) continue;  // already in kept — no re-add
            WatchedSignals.Add(row);
        }

        // Refresh frame counts for the watch list (now sees all rows).
        RefreshFrameCounts();

        // Plot each newly added row.
        foreach (var row in addedRows)
        {
            if (row is null) continue;
            PlotSignalFromTableRow(row);
        }
    }

    /// <summary>
    /// v3.15.0 MINOR: remove a watch entry. Unplots any chart series
    /// that came from this row, then removes from
    /// <see cref="WatchedSignals"/>.
    /// </summary>
    [RelayCommand]
    public void RemoveFromWatch(WatchedSignalRow row)
    {
        if (row is null) return;
        if (row.IsPlaceholder) return;
        UnplotSignalFromTableRow(row);
        WatchedSignals.Remove(row);
        EnsurePlaceholderRow();
    }

    /// <summary>
    /// v3.15.0 MINOR: ensure the watch list shows a contextual
    /// placeholder row when it's empty. Called from
    /// <see cref="RebuildSignalsCore"/> + <see cref="OnRegistrySourcesChanged"/>
    /// + <see cref="OnDbcLoaded"/> + <see cref="RemoveFromWatch"/>.
    /// </summary>
    private void EnsurePlaceholderRow()
    {
        // Don't add a duplicate placeholder.
        if (WatchedSignals.Any(w => w.IsPlaceholder)) return;
        var dbc = _dbcService.Current;
        var asc = _registry.Sources.Count;
        string msg;
        if (dbc is null && asc == 0)
            msg = "(no DBC and no .asc loaded — open DBC tab + File ▸ Add trace…)";
        else if (dbc is null)
            msg = "(no DBC loaded — open DBC from DBC tab to enable watch list)";
        else if (asc == 0)
            msg = "(no .asc loaded — File ▸ Add trace… to populate)";
        else
            msg = "(no signals in watch list — click + Add to watch…)";
        WatchedSignals.Add(new WatchedSignalRow(
            canIdHex: "—",
            messageName: msg,
            signalName: "",
            unit: "",
            isPlaceholder: true));
    }

    /// <summary>
    /// v3.15.0 MINOR: invoked by <see cref="TogglePlot"/> (legacy
    /// v3.14.3 path) and by <see cref="AddToWatch"/> (new v3.15.0
    /// path). Creates one <see cref="TraceChartSeries"/> per source
    /// that has matching frames. Graceful no-op if no source has
    /// frames (user can still toggle; nothing to chart).
    /// </summary>
    private void PlotSignalFromTableRow(WatchedSignalRow row)
    {
        if (_dbcService.Current is null) return;
        var dbc = _dbcService.Current;
        // 报文行不走信号解码：每个接收帧一个点，画入独立车道。
        if (row.IsMessage)
        {
            PlotMessageFromTableRow(row, dbc);
            return;
        }
        var dot = row.SignalKey.IndexOf('.');
        if (dot <= 0) return;
        var idHexStr = row.SignalKey.Substring(0, dot);
        if (!idHexStr.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return;
        if (!uint.TryParse(idHexStr.AsSpan(2),
                           System.Globalization.NumberStyles.HexNumber,
                           null, out var canId)) return;
        var lookupId = canId & 0x7FFFFFFFu;
        // 行里存着报文名：标准/扩展同数值时靠它定位唯一的报文，
        // 再按该报文的 IDE 位过滤帧（SignalKey 只有裸 hex，分不出格式）。
        var msg = dbc.Messages.FirstOrDefault(m =>
                      string.Equals(m.Name, row.MessageName, StringComparison.Ordinal)
                      && (m.Id & 0x7FFFFFFFu) == lookupId
                      && (row.IsExtended is null || ((m.Id & 0x80000000u) != 0) == row.IsExtended.Value))
                  ?? dbc.Messages.FirstOrDefault(m =>
                      (m.Id & 0x7FFFFFFFu) == lookupId
                      && (row.IsExtended is null || ((m.Id & 0x80000000u) != 0) == row.IsExtended.Value));
        if (msg is null)
        {
            // 静默 return 会让用户看到「勾着、N 有值、没图」而无从判断：
            // N 只按 CAN ID 数帧（不需要 DBC 里有这个报文），绘图却必须有
            // 报文+信号定义。两者口径不同，缺 DBC 定义时必须明确说出来。
            ReportPlotSkipped(
                $"信号 {row.CanIdHex}.{row.SignalName} 不在当前 DBC 中，无法绘制曲线");
            return;
        }
        var sig = msg.Signals.FirstOrDefault(s => s.Name == row.SignalName);
        if (sig is null)
        {
            ReportPlotSkipped(
                $"报文 {msg.Name}（{row.CanIdHex}）中找不到信号 {row.SignalName}，无法绘制曲线");
            return;
        }
        var isExtended = row.IsExtended ?? ((msg.Id & 0x80000000u) != 0);

        var created = 0;
        TraceChartSeries? firstBuilt = null;
        int baseInsertIndex = FindSeriesInsertIndex(row);
        int sourceIndex = 0;
        foreach (var source in _registry.Sources)
        {
            // v3.15.0 MINOR: source-pinned watches only plot against
            // their pinned source; cross-source watches (SourceId null)
            // plot all sources.
            if (row.SourceId is not null && source.SourceId != row.SourceId) continue;

            // 幂等：重复勾选已在 watch 列表的行会再次走绘图路径；已有同身份
            // series 就跳过，否则两条相同 EffectiveKey 会让 CSV 导出字典重复键。
            var seriesKey = TraceChartSeries.BuildEffectiveKey(
                source.SourceId, msg.Name, row.CanIdHex + "." + row.SignalName, row.Channel);
            if (ChartViewModel.Series.Any(s => s.EffectiveKey == seriesKey)) continue;

            var built = BuildOneChartSeriesForSource(
                source, sig, lookupId, row.CanIdHex, row.SignalName, isExtended, msg.Name, row.Channel);
            if (built is null) continue;  // no frames in this source
            // v3.62.0: insert at watch-list order position so re-plotting
            // a signal restores its original chart position (not bottom).
            InsertBuiltSeries(built, baseInsertIndex, ref sourceIndex);
            created++;
            firstBuilt ??= built;
        }
        if (created > 0)
            SynchronizePlottedAxes(firstBuilt!);
    }

    /// <summary>
    /// 报文行绘图：每个接收帧一个点；不要求 DBC 信号定义，只要求报文本身
    /// 存在于当前 DBC（名称/ID 解析标准 vs 扩展）。
    /// </summary>
    private void PlotMessageFromTableRow(WatchedSignalRow row, DbcDocument dbc)
    {
        var dot = row.SignalKey.IndexOf('.');
        if (dot <= 0) return;
        var idHexStr = row.SignalKey.Substring(0, dot);
        if (!idHexStr.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return;
        if (!uint.TryParse(idHexStr.AsSpan(2),
                           System.Globalization.NumberStyles.HexNumber,
                           null, out var canId)) return;
        var lookupId = canId & 0x7FFFFFFFu;
        var msg = dbc.Messages.FirstOrDefault(m =>
                      string.Equals(m.Name, row.MessageName, StringComparison.Ordinal)
                      && (m.Id & 0x7FFFFFFFu) == lookupId
                      && (row.IsExtended is null || ((m.Id & 0x80000000u) != 0) == row.IsExtended.Value))
                  ?? dbc.Messages.FirstOrDefault(m =>
                      (m.Id & 0x7FFFFFFFu) == lookupId
                      && (row.IsExtended is null || ((m.Id & 0x80000000u) != 0) == row.IsExtended.Value));
        if (msg is null)
        {
            ReportPlotSkipped(
                $"报文 {row.MessageName}（{row.CanIdHex}）不在当前 DBC 中，无法绘制接收点");
            return;
        }
        var isExtended = row.IsExtended ?? ((msg.Id & 0x80000000u) != 0);

        int created = 0;
        TraceChartSeries? firstBuilt = null;
        int baseInsertIndex = FindSeriesInsertIndex(row);
        int sourceIndex = 0;
        foreach (var source in _registry.Sources)
        {
            if (row.SourceId is not null && source.SourceId != row.SourceId) continue;

            var seriesKey = TraceChartSeries.BuildEffectiveKey(
                source.SourceId, msg.Name,
                row.CanIdHex + "." + WatchedSignalRow.MessageSignalSentinel, row.Channel);
            if (ChartViewModel.Series.Any(s => s.EffectiveKey == seriesKey)) continue;

            var built = BuildMessageChartSeriesForSource(
                source, lookupId, row.CanIdHex, isExtended, msg.Name, row.Channel);
            if (built is null) continue;  // no frames in this source
            InsertBuiltSeries(built, baseInsertIndex, ref sourceIndex);
            created++;
            firstBuilt ??= built;
        }
        if (created > 0)
            SynchronizePlottedAxes(firstBuilt!);
    }

    /// <summary>按监视列表顺序插入新序列（多源时依次跟随），保持子图顺序稳定。</summary>
    private void InsertBuiltSeries(
        TraceChartSeries built, int baseInsertIndex, ref int sourceIndex)
    {
        if (baseInsertIndex >= 0)
        {
            int idx = baseInsertIndex + sourceIndex;
            if (idx <= ChartViewModel.Series.Count)
                ChartViewModel.InsertSeries(idx, built);
            else
                ChartViewModel.AddSeries(built);
            sourceIndex++;
        }
        else
        {
            ChartViewModel.AddSeries(built);
        }
    }

    /// <summary>
    /// 新序列的共用轴同步：X 用序列自身的帧时间戳范围，Y 走跨源同信号缩放。
    /// </summary>
    private void SynchronizePlottedAxes(TraceChartSeries firstBuilt)
    {
        ChartViewModel.SyncYAxes();
        // v3.16.5 PATCH BUGFIX (4-agent root-cause): use the new
        // series' own XValues range, not the master service's
        // [CurrentTimestamp, TotalDuration]. The previous
        // CurrentTimestamp-based call overwrote EVERY series' X
        // axis (the loop in SyncXAxis iterates Series), and
        // CurrentTimestamp during playback = the live cursor
        // (e.g. 350s into a 650s trace), which narrowed the X
        // range to [350, 650] and pushed xs[0]..xs[N-1] frames
        // with x < 350 outside the viewport — OxyPlot rendered
        // the line off-canvas and the user saw "no chart".
        // Mirrors the working PlotSignal path at line 1725.
        var xMin = firstBuilt.XValues[0];
        var xMax = firstBuilt.XValues[^1];
        // Defensive: if a degenerate series (single point), fall
        // back to master service's full range so OxyPlot has a
        // non-zero axis width.
        if (xMax <= xMin)
        {
            xMin = 0;
            xMax = _masterService?.TotalDuration > 0 ? _masterService.TotalDuration : 1.0;
        }
        ChartViewModel.SyncXAxis(xMin, xMax);
    }

    /// <summary>
    /// 绘图因缺少 DBC 定义而跳过时，把原因写到用户可见的状态栏。
    /// 不抛异常（绘图在 UI 线程的点击路径上），但绝不静默吞掉。
    /// </summary>
    private void ReportPlotSkipped(string reason)
    {
        StatusMessage = reason;
        _logger.LogWarning("Plot skipped: {Reason}", reason);
    }

    /// <summary>
    /// v3.14.3 PATCH + v3.15.0 MINOR: remove all chart series whose
    /// <see cref="TraceChartSeries.SignalKey"/> matches
    /// <paramref name="row"/>.SignalKey. Inverse of
    /// <see cref="PlotSignalFromTableRow"/>.
    /// </summary>
    private void UnplotSignalFromTableRow(WatchedSignalRow row)
    {
        // Snapshot because RemoveSeries mutates the collection. MessageName 必须
        // 一起比：标准/扩展同数值同名信号的 SignalKey 相同，只按 key 会误删
        // 另一条格式的曲线。
        var matches = ChartViewModel.Series
            .Where(s => SeriesKeyMatches(s, row))
            .ToList();
        foreach (var s in matches)
        {
            // 只有真实用户 Unplot 才允许后续捕获删除 original 项（spec §4.7）。
            RecordUserRemoved(s.EffectiveKey);
            ChartViewModel.RemoveSeries(s);
        }
    }

    /// <summary>
    /// 报文名匹配：行里一定有名字；手工构造的 series 可能为空，空值不参与
    /// 过滤（保持旧行为，避免测试/legacy 路径匹配不到）。
    /// </summary>
    private static bool MessageMatches(string? seriesMessageName, string? rowMessageName)
        => string.IsNullOrEmpty(rowMessageName)
           || string.Equals(seriesMessageName, rowMessageName, StringComparison.Ordinal);

    /// <summary>
    /// 行键与 series 键匹配。行键在绑定了源时形如
    /// <c>{idHex}.{signal}.{sourceId}</c>，而 series 的 SignalKey 只有
    /// <c>{idHex}.{signal}</c>；兼容带前缀的历史写法。
    /// </summary>
    private static bool KeysMatch(string seriesKey, string rowKey)
        => string.Equals(seriesKey, rowKey, StringComparison.Ordinal)
           || rowKey.StartsWith(seriesKey + ".", StringComparison.Ordinal)
           || seriesKey.EndsWith("." + rowKey, StringComparison.Ordinal);

    /// <summary>
    /// 按 CAN ID 找报文。入参可能是带 IDE 位的合并 ID（DBC 树选择器 / 测试），
    /// 也可能是裸 ID。同数值的标准/扩展报文同时存在时必须比格式；裸 ID
    /// 没有格式信息时按旧行为回退到"数值相同的第一条"。
    /// </summary>
    private static Message? FindMessageForWatch(DbcDocument dbc, uint canId)
    {
        var rawId = canId & 0x7FFFFFFFu;
        var isExtended = (canId & 0x80000000u) != 0;
        return dbc.Messages.FirstOrDefault(m =>
                   (m.Id & 0x7FFFFFFFu) == rawId
                   && ((m.Id & 0x80000000u) != 0) == isExtended)
               ?? dbc.Messages.FirstOrDefault(m => (m.Id & 0x7FFFFFFFu) == rawId);
    }

    /// <summary>v3.62.0: find the correct insertion index for a new series
    /// based on the row's position in WatchedSignals. Walks backwards from
    /// the row to find the nearest preceding plotted row, then locates its
    /// last matching series — returns the index right after it. Returns -1
    /// if no preceding plotted row exists or the row is not found.</summary>
    private int FindSeriesInsertIndex(WatchedSignalRow row)
    {
        int rowIndex = WatchedSignals.IndexOf(row);
        if (rowIndex < 0) return -1;

        int insertAfter = -1;
        for (int i = 0; i < rowIndex; i++)
        {
            var precedingRow = WatchedSignals[i];
            if (!precedingRow.IsPlotted) continue;
            for (int j = ChartViewModel.Series.Count - 1; j >= 0; j--)
            {
                if (SeriesKeyMatches(ChartViewModel.Series[j], precedingRow))
                {
                    insertAfter = Math.Max(insertAfter, j);
                    break;
                }
            }
        }
        return insertAfter + 1;
    }

    /// <summary>v3.62.0: match a chart series against a row's SignalKey
    /// (same logic as UnplotSignalFromTableRow).</summary>
    private static bool SeriesKeyMatches(TraceChartSeries series, WatchedSignalRow row)
        => MessageMatches(series.MessageName, row.MessageName)
           && KeysMatch(series.SignalKey, row.SignalKey)
           && series.Channel == row.Channel;

    // === 监视列表重排（拖拽 / 右键上移下移） ===

    /// <summary>
    /// 把监视列表的一行移动到目标位置，并让曲线顺序跟着走。
    /// 拖拽与右键菜单共用这一个入口。
    /// <para>
    /// 落点钳制到「最后一个真实行」：placeholder 恒在末尾，拖到它身上等于拖到末尾。
    /// </para>
    /// </summary>
    public void MoveWatchRowTo(int from, int to)
    {
        if (from < 0 || from >= WatchedSignals.Count) return;
        // 提示语行不是真实条目，不可拖也不可作为拖动源。
        if (WatchedSignals[from].IsPlaceholder) return;

        int lastReal = WatchedSignals.Count - 1;
        while (lastReal >= 0 && WatchedSignals[lastReal].IsPlaceholder) lastReal--;
        to = Math.Clamp(to, 0, Math.Max(lastReal, 0));
        if (to == from) return;

        WatchedSignals.Move(from, to);
        ReorderSeriesToMatchWatchList();
    }

    [RelayCommand]
    public void MoveWatchRowUp(WatchedSignalRow row)
    {
        if (row is null || row.IsPlaceholder) return;
        var index = WatchedSignals.IndexOf(row);
        if (index <= 0) return;
        MoveWatchRowTo(index, index - 1);
    }

    [RelayCommand]
    public void MoveWatchRowDown(WatchedSignalRow row)
    {
        if (row is null || row.IsPlaceholder) return;
        var index = WatchedSignals.IndexOf(row);
        if (index < 0) return;
        MoveWatchRowTo(index, index + 1);
    }

    /// <summary>
    /// 按监视列表顺序重排 <see cref="TraceChartViewModel.Series"/>。
    /// <para>
    /// 绝不能 Clear + 重加：那会销毁 View 持有的 Plot、注销锚线、丢掉用户的
    /// 缩放与填充进度。这里只对现有实例做 Move，对象身份不变。
    /// </para>
    /// <para>
    /// 身份一律用 <see cref="ReferenceEquals"/>：<see cref="TraceChartSeries"/>
    /// 是 positional record，默认值相等，用 <c>IndexOf</c> / <c>HashSet</c>
    /// 会把字段恰好相同的两条曲线当成同一条。曲线只有几条，线性扫描足够。
    /// </para>
    /// <para>
    /// 目标顺序：按行分组（一行可认领多条曲线，如跨源行），组内保持原有相对
    /// 顺序；没有任何行认领的曲线（例如源已卸载但尚未清理）稳定留在末尾。
    /// </para>
    /// </summary>
    private void ReorderSeriesToMatchWatchList()
    {
        var series = ChartViewModel.Series;
        if (series.Count == 0) return;

        var before = series.ToList();               // 重排前快照，保住对象引用
        var savedAxes = CaptureXAxes(before);
        var claimed = new List<TraceChartSeries>(before.Count);
        var target = new List<TraceChartSeries>(before.Count);

        foreach (var row in WatchedSignals)
        {
            if (row.IsPlaceholder) continue;
            foreach (var candidate in before)
            {
                if (ContainsReference(claimed, candidate)) continue;
                if (!SeriesClaimsRow(candidate, row)) continue;
                claimed.Add(candidate);
                target.Add(candidate);
            }
        }
        foreach (var candidate in before)
        {
            if (!ContainsReference(claimed, candidate)) target.Add(candidate);
        }

        // 逐位对齐：每项最多一次 Move，容器搬运次数最少。
        for (int i = 0; i < target.Count; i++)
        {
            if (i >= series.Count) break;
            if (ReferenceEquals(series[i], target[i])) continue;
            var current = IndexOfReference(series, target[i]);
            if (current < 0) continue;
            ChartViewModel.MoveSeries(current, i);
        }

        _reorderAxes = savedAxes;
        _reorderAxesStampUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// 重排用的认领谓词：比 <see cref="SeriesKeyMatches"/> 更严格。
    /// <para>
    /// <see cref="SeriesKeyMatches"/> 不看 <see cref="TraceChartSeries.SourceId"/>，
    /// 且 <see cref="KeysMatch"/> 的 <c>rowKey.StartsWith(seriesKey + ".")</c> 让
    /// series <c>0x100.Sig</c> 同时匹配行 <c>0x100.Sig.src-1</c> 与 <c>0x100.Sig.src-2</c>。
    /// 两条固定到不同源的同信号行同时存在时，第一行会把两条 series 全认领，
    /// 第二行一条都拿不到，重排后图表顺序与列表顺序分叉。
    /// </para>
    /// <para>
    /// 所以固定源行只认领自己源下的 series（历史 series 的 SourceId 为空时放行，
    /// 保持兼容）；跨源行（<c>SourceId == null</c>）仍认领全部。
    /// </para>
    /// <para>
    /// 不改 <see cref="SeriesKeyMatches"/> 本身：Unplot 与
    /// <see cref="FindSeriesInsertIndex"/> 共用它，语义已定。
    /// </para>
    /// </summary>
    private static bool SeriesClaimsRow(TraceChartSeries series, WatchedSignalRow row)
    {
        if (!SeriesKeyMatches(series, row)) return false;
        if (row.SourceId is null) return true;
        if (string.IsNullOrEmpty(series.SourceId)) return true;
        return string.Equals(series.SourceId, row.SourceId, StringComparison.Ordinal);
    }

    /// <summary>
    /// 重排前抓下的各曲线 X 轴范围（键为 <see cref="TraceChartSeries.EffectiveKey"/>），
    /// 供 <see cref="PopulatePlot"/> 在容器重建时消费。
    /// <para>
    /// <c>ObservableCollection.Move</c> 可能让 ItemsControl 回收并重建行容器；
    /// 新 Plot 走 <c>OnChartPlotLoaded → PopulatePlot → AutoScale</c>，把用户当前的
    /// 缩放抹掉。这是布局阶段的异步行为，重排当下同步回写没有意义——新 Plot
    /// 那一刻还不存在，所以只能先登记，等重建真的发生时再消费。
    /// </para>
    /// </summary>
    private Dictionary<string, (double Min, double Max)>? _reorderAxes;

    /// <summary>登记时刻。<see cref="PopulatePlot"/> 只消费新鲜登记，避免几天后
    /// 浮动窗口触发重建时，把早已过时的轴范围盖回用户当前的缩放。</summary>
    private DateTime _reorderAxesStampUtc;

    private static readonly TimeSpan ReorderAxesTtl = TimeSpan.FromSeconds(5);

    private Dictionary<string, (double Min, double Max)> CaptureXAxes(
        List<TraceChartSeries> snapshot)
    {
        var saved = new Dictionary<string, (double Min, double Max)>(StringComparer.Ordinal);
        var resolver = ChartViewModel.PlotResolver;
        if (resolver is null) return saved;

        foreach (var series in snapshot)
        {
            var plot = resolver(series.EffectiveKey);
            if (plot is null) continue;
            var min = plot.Axes.Bottom.Min;
            var max = plot.Axes.Bottom.Max;
            if (!double.IsFinite(min) || !double.IsFinite(max) || max <= min) continue;
            saved[series.EffectiveKey] = (min, max);
        }
        return saved;
    }

    /// <summary>
    /// 取走重排前登记的轴范围（消费即删，每项只恢复一次）。
    /// 登记已过期或没有该项时返回 false，调用方回退到正常 AutoScale。
    /// </summary>
    internal bool TryTakeReorderXAxis(string effectiveKey, out (double Min, double Max) range)
    {
        range = default;
        if (_reorderAxes is null) return false;
        if (DateTime.UtcNow - _reorderAxesStampUtc > ReorderAxesTtl)
        {
            _reorderAxes = null;
            return false;
        }
        if (!_reorderAxes.TryGetValue(effectiveKey, out range)) return false;
        _reorderAxes.Remove(effectiveKey);
        // 记录「这条曲线的 X 是重排恢复来的」：填充完成回调紧接着就会跑
        // （ProgressiveSource 早已完成时是同步立即调用），它会 AutoScale 把
        // 刚恢复的 X 抹掉。这里留痕，回调据此跳过 X 拟合。
        _reorderXRestored.Add(effectiveKey);
        return true;
    }

    private readonly HashSet<string> _reorderXRestored = new(StringComparer.Ordinal);

    /// <summary>
    /// 取走并清除「该曲线的 X 由重排恢复」标记。填充完成回调据此传
    /// <c>fitX: false</c>，与恢复管理项走同一条「不动 X」的路径。
    /// </summary>
    internal bool ConsumeReorderXRestore(string effectiveKey)
        => _reorderXRestored.Remove(effectiveKey);

    private static bool ContainsReference(List<TraceChartSeries> list, TraceChartSeries item)
    {
        foreach (var candidate in list)
            if (ReferenceEquals(candidate, item)) return true;
        return false;
    }

    private static int IndexOfReference(
        System.Collections.ObjectModel.ObservableCollection<TraceChartSeries> list,
        TraceChartSeries item)
    {
        for (int i = 0; i < list.Count; i++)
            if (ReferenceEquals(list[i], item)) return i;
        return -1;
    }
}
