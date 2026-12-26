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
        if (HasAnyDbc)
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
        if (WatchedSignals.All(w => w.IsPlaceholder)) return;
        var allowed = CanIdListParser.Parse(CanIdFilter).AllowList;
        var byId = BucketFramesByCanId(allowed);

        foreach (var row in WatchedSignals)
        {
            // Skip the placeholder row (no real canId to decode).
            if (row.IsPlaceholder) continue;
            if (WatchDbc(row.SourceId, row.Channel) is not { } dbc)
            {
                row.FrameCount = 0;
                row.LatestValue = double.NaN;
                row.ChannelHint = "未绑定或存在多个 DBC，请按来源和通道加入监视";
                continue;
            }

            var dot = row.SignalKey.IndexOf('.');
            if (dot <= 0) continue;
            var idHexStr = row.SignalKey.Substring(0, dot);
            if (!idHexStr.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) continue;
            if (!uint.TryParse(idHexStr.AsSpan(2),
                               System.Globalization.NumberStyles.HexNumber,
                               null, out var canId)) continue;
            var lookupId = canId & 0x7FFFFFFFu;
            var rowMsg = ResolveWatchedMessage(dbc, row, lookupId);
            if (rowMsg is null && (row.Channel is not null || HasIndividualBindings))
            {
                row.ChannelHint = "当前 DBC 找不到原报文，请重新添加监视";
                row.FrameCount = 0;
                row.LatestValue = double.NaN;
                continue;
            }
            var isExtended = row.IsExtended ?? (rowMsg is not null && (rowMsg.Id & 0x80000000u) != 0);

            // 在分桶时保留来源。不同文件可以有完全相同的帧，按值反查会误认来源。
            int count = 0;
            ReplayFrame? lastFrame = null;
            var channels = new HashSet<ushort>();
            if (byId.TryGetValue((lookupId, isExtended), out var buckets))
            {
                foreach (var (key, bucket) in buckets)
                {
                    if (row.SourceId is not null && key.Source != row.SourceId) continue;
                    if (row.Channel is { } ch && key.Channel != ch.Handle) continue;
                    channels.Add(key.Channel);
                    count += bucket.Count;
                    if (lastFrame is null || bucket.Latest.Timestamp > lastFrame.Timestamp)
                        lastFrame = bucket.Latest;
                }
            }

            row.ChannelHint = channels.Count > 1 ? $"跨 {channels.Count} 个通道，未固定通道" : "";
            row.FrameCount = count;
            if (lastFrame is null) row.LatestValue = double.NaN;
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

    private sealed class WatchFrameBucket(ReplayFrame first)
    {
        public int Count { get; private set; } = 1;
        public ReplayFrame Latest { get; private set; } = first;

        public void Add(ReplayFrame frame)
        {
            Count++;
            if (frame.Timestamp > Latest.Timestamp) Latest = frame;
        }
    }

    private Dictionary<(uint Id, bool Extended), Dictionary<(string Source, ushort Channel), WatchFrameBucket>>
        BucketFramesByCanId(IReadOnlySet<uint>? globalAllowed)
    {
        var byId = new Dictionary<(uint, bool), Dictionary<(string, ushort), WatchFrameBucket>>();
        foreach (var source in _registry.Sources)
        {
            var allowed = CanIdListParser.Parse(source.CanIdFilter).AllowList ?? globalAllowed;
            foreach (var frame in DecodeFramesForSource(source.SourceId))
            {
                if (allowed is not null && !allowed.Contains(frame.Id)) continue;
                var id = (frame.Id & 0x7FFFFFFFu, frame.IsExtended);
                if (!byId.TryGetValue(id, out var buckets)) byId[id] = buckets = new();
                var key = (source.SourceId, frame.Channel);
                if (buckets.TryGetValue(key, out var bucket)) bucket.Add(frame);
                else buckets[key] = new WatchFrameBucket(frame);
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
