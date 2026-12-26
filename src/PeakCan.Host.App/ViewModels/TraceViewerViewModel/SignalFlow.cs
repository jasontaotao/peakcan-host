using System.Globalization;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Services;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class TraceViewerViewModel
{
    // 信号表重建与帧计数（Signal table rebuild + frame counts）。

    // v3.4.2 PATCH: filter changes trigger a synchronous rebuild via the
    // extracted core. Property change notifications fire on the UI thread,
    // and the core is fully synchronous — no Task continuation race.
    partial void OnCanIdFilterChanged(string value)
    {
        RebuildSignalsCore();
    }

    /// <summary>
    /// v3.15.0 MINOR: rebuild only re-runs the per-watch-list frame
    /// refresh; WatchedSignals is NOT cleared (user's watch list
    /// is the source of truth, survives rebuild). The legacy
    /// v3.14.3 `Signals` collection is left in place but no longer
    /// populated — it will be removed when the v3.14.3 tests are
    /// migrated to WatchedSignals. BuildChartSeries (v3.14.3 stub)
    /// stays as no-op since chart rows are still user opt-in via
    /// TogglePlot.
    /// </summary>
    private void RebuildSignalsCore()
    {
        var placeholders = WatchedSignals.Where(w => w.IsPlaceholder).ToList();
        foreach (var ph in placeholders)
            WatchedSignals.Remove(ph);
        if (_dbcService.Current is not null)
        {
            RefreshFrameCounts();
        }
        EnsurePlaceholderRow();
        ChartViewModel.SyncYAxes();
        ChartViewModel.SyncXAxis(0, _masterService?.TotalDuration ?? 0);
    }

    /// <summary>
    /// v3.14.3 PATCH + v3.15.0 MINOR: re-walk every loaded source's
    /// frames, count matches per (CAN ID, signal name) pair, and
    /// update each existing <see cref="WatchedSignalRow.FrameCount"/>
    /// + <see cref="WatchedSignalRow.LatestValue"/> in place. Iterates
    /// <see cref="WatchedSignals"/> (the user's explicit watch list),
    /// NOT the v3.14.3 DBC 全列. Does NOT clear WatchedSignals or
    /// <see cref="TraceChartViewModel.Series"/> — user watch entries
    /// (chart rows) survive.
    /// </summary>
    private void RefreshFrameCounts()
    {
        if (_dbcService.Current is null) return;
        var dbc = _dbcService.Current;
        var allowed = CanIdListParser.Parse(CanIdFilter).AllowList;
        var byId = BucketFramesByCanId(allowed);

        // J1939 重组虚拟帧并入分组：多帧报文（BRM/BCP 等）在原始帧里只有 TP.CM/TP.DT，
        // 完整载荷仅存在于重组虚拟帧——不并入则 watch 行 FrameCount/LatestValue 恒 0/NaN。
        // SourceId 固定的 watch 天然忽略虚拟帧（虚拟帧不属于任何 registry 源，见下方过滤）。
        foreach (var vf in _j1939VirtualFrames)
        {
            if (allowed is not null && !allowed.Contains(vf.Id)) continue;
            var vfKey = (vf.Channel, vf.Id & 0x7FFFFFFFu, vf.IsExtended);
            if (!byId.TryGetValue(vfKey, out var vfList))
            {
                vfList = new List<ReplayFrame>();
                byId[vfKey] = vfList;
            }
            vfList.Add(vf);
        }

        foreach (var row in WatchedSignals)
        {
            // Skip the placeholder row (no real canId to decode).
            if (row.IsPlaceholder) continue;

            var dot = row.SignalKey.IndexOf('.');
            if (dot <= 0) continue;
            var idHexStr = row.SignalKey.Substring(0, dot);
            if (!idHexStr.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) continue;
            if (!uint.TryParse(idHexStr.AsSpan(2),
                               System.Globalization.NumberStyles.HexNumber,
                               null, out var canId)) continue;
            var lookupId = canId & 0x7FFFFFFFu;
            // SignalKey 只存裸 hex，格式靠行里的报文名定位；找不到名字时
            // 退化到"数值相同的第一条"（旧行为）。
            var rowMsg = dbc.Messages.FirstOrDefault(m =>
                             string.Equals(m.Name, row.MessageName, StringComparison.Ordinal)
                             && (m.Id & 0x7FFFFFFFu) == lookupId)
                         ?? dbc.Messages.FirstOrDefault(m => (m.Id & 0x7FFFFFFFu) == lookupId);
            var isExtended = rowMsg is not null && (rowMsg.Id & 0x80000000u) != 0;

            List<ReplayFrame>? matching;
            if (row.Channel is { } rowChannel)
            {
                matching = byId.TryGetValue((rowChannel.Handle, lookupId, isExtended), out var list)
                    ? list
                    : null;
                row.ChannelHint = "";
            }
            else
            {
                var all = new List<ReplayFrame>();
                var channelCount = 0;
                foreach (var kv in byId)
                {
                    if (kv.Key.RawId != lookupId || kv.Key.IsExtended != isExtended) continue;
                    all.AddRange(kv.Value);
                    channelCount++;
                }
                matching = all.Count == 0 ? null : all;
                row.ChannelHint = channelCount > 1 ? $"跨 {channelCount} 个通道，未固定通道" : "";
            }

            // v3.15.0 MINOR: source-pinned watches filter the frame
            // count by that specific SourceId. Cross-source watches
            // (SourceId == null) see all-source totals.
            int count;
            ReplayFrame? lastFrame = null;
            if (row.SourceId is null)
            {
                count = matching?.Count ?? 0;
                lastFrame = matching is { Count: > 0 }
                    ? matching.MaxBy(f => f.Timestamp)
                    : null;
            }
            else
            {
                var perSourceFrames = matching?.Where(f =>
                {
                    // Look up which source this frame belongs to by
                    // walking _registry.Sources — ReplayFrame doesn't
                    // carry SourceId. For now, count by per-source
                    // registry lookup.
                    var src = _registry.Sources.FirstOrDefault(s =>
                        _registry.GetFrames(s.SourceId).Contains(f));
                    return src?.SourceId == row.SourceId;
                }).ToList();
                count = perSourceFrames?.Count ?? 0;
                lastFrame = perSourceFrames is { Count: > 0 }
                    ? perSourceFrames.MaxBy(f => f.Timestamp)
                    : null;
            }

            row.FrameCount = count;
            if (lastFrame is not null)
            {
                // v3.50.2 PATCH (ChartSourceCoupling): prefer the
                // pre-decoded Y value from the chart series'
                // YValues[Count-1] (the rightmost data point on
                // the subplot, which corresponds to the last
                // loaded frame for this signal). This way the
                // watch list's default Latest is the same value
                // the chart subplot's rightmost point already
                // shows — no second SignalDecoder.Decode path
                // that could pick a different signal ref, source,
                // or frame.
                //
                // Fallback: if the row hasn't been plotted (Plot
                // checkbox unchecked), no chart series exists —
                // fall back to the prior SignalDecoder.Decode path
                // so the watch list still has a Latest value.
                var series = FindChartSeriesForRow(row);
                if (series is not null && series.YValues.Count > 0)
                {
                    row.LatestValue = series.YValues[^1];
                }
                else if (lastFrame is not null)
                {
                    var sig = row.Signal
                        ?? rowMsg?.Signals.FirstOrDefault(s => s.Name == row.SignalName);
                    if (sig is not null)
                    {
                        row.LatestValue = SignalDecoder.Decode(lastFrame.Data, sig);
                    }
                }
            }
        }
    }

    /// <summary>
    /// v3.11.0 MINOR T4 (H8): bucket all loaded frames by CAN ID across
    /// every registered source, applying per-source overrides of the
    /// global allow-list. Returns a dict from CAN ID → ordered list of
    /// matching <see cref="ReplayFrame"/>s (insertion order = source
    /// iteration order, which matches the registry's order). Replaces
    /// the first half of the original 145-LoC <c>RebuildSignalsCore</c>
    /// body.
    /// </summary>
    private Dictionary<(ushort ChannelHandle, uint RawId, bool IsExtended), List<ReplayFrame>> BucketFramesByCanId(
        IReadOnlySet<uint>? globalAllowed)
    {
        // v3.2.0 MINOR: bucket frames from all loaded sources by (通道, 裸 ID, 格式)。
        // 标准 0x100 与扩展 0x100 是两条报文，只按裸数值分桶会把它们混在一起；
        // 同 ID 不同通道也各自成桶。
        var byId = new Dictionary<(ushort ChannelHandle, uint RawId, bool IsExtended), List<ReplayFrame>>();
        foreach (var source in _registry.Sources)
        {
            // v3.4.3 PATCH: per-source filter overrides the global one. Empty
            // per-source → fall through to globalAllowed (inherit). Non-empty
            // → use the per-source parse result exclusively.
            var perSourceAllowed = CanIdListParser.Parse(source.CanIdFilter).AllowList;
            var effective = perSourceAllowed ?? globalAllowed;
            foreach (var f in _registry.GetFrames(source.SourceId))
            {
                if (effective is not null && !effective.Contains(f.Id)) continue;
                var key = (f.Channel, f.Id & 0x7FFFFFFFu, f.IsExtended);
                if (!byId.TryGetValue(key, out var list))
                {
                    list = new List<ReplayFrame>();
                    byId[key] = list;
                }
                list.Add(f);
            }
        }
        return byId;
    }

    /// <summary>
    /// v3.14.3 PATCH: DBC-driven signal row builder. Walks every
    /// message + every signal in <paramref name="dbc"/> and emits
    /// exactly one row per signal — even if no frames match. The
    /// <see cref="TraceSignalRow.FrameCount"/> and
    /// <see cref="TraceSignalRow.LatestValue"/> columns are populated
    /// from the bucket (default 0 / NaN when no frames exist).
    /// <para>
    /// The signal catalog is independent of whether data has been
    /// loaded: the user sees every DBC signal the moment a DBC is
    /// loaded, and <see cref="RefreshFrameCounts"/> updates the
    /// <c>N</c> + <c>Latest</c> columns in place when an .asc arrives.
    /// </para>
    /// <para>
    /// Rows are sorted by (CanIdHex, SignalName) ordinal order,
    /// preserving the pre-v3.14.3 sort key.
    /// </para>
    /// </summary>
    private List<TraceSignalRow> BuildSignalRowsFromDbcOnly(
        Dictionary<(ushort ChannelHandle, uint RawId, bool IsExtended), List<ReplayFrame>> byId,
        DbcDocument dbc)
    {
        var rows = new List<TraceSignalRow>();
        foreach (var msg in dbc.Messages)
        {
            // 桶键是 (通道, 裸 29 位 ID, 格式)：标准 0x100 与扩展 0x100 各自独立，
            // 不会拿错帧去解信号。
            var maskedId = msg.Id & 0x7FFFFFFFu;
            var isExtended = (msg.Id & 0x80000000u) != 0;
            var matching = byId
                .Where(kv => kv.Key.RawId == maskedId && kv.Key.IsExtended == isExtended)
                .SelectMany(kv => kv.Value)
                .OrderBy(f => f.Timestamp)
                .ToList();
            var frameCount = matching.Count;
            var idHex = FormatCanIdHex(maskedId);
            foreach (var sig in msg.Signals)
            {
                double latest = double.NaN;
                if (matching.Count > 0)
                {
                    latest = SignalDecoder.Decode(matching[^1].Data, sig);
                }
                rows.Add(new TraceSignalRow(
                    canIdHex: idHex,
                    messageName: msg.Name,
                    signalName: sig.Name,
                    unit: sig.Unit,
                    isPlotted: false,
                    frameCount: frameCount,
                    latestValue: latest));
            }
        }

        rows.Sort(static (a, b) =>
        {
            var byId2 = string.CompareOrdinal(a.CanIdHex, b.CanIdHex);
            return byId2 != 0 ? byId2 : string.CompareOrdinal(a.SignalName, b.SignalName);
        });
        return rows;
    }
}