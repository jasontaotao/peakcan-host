// src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/GreenLineAnchorFlow.cs — v3.50.0 MINOR T2
// v3.62.0 MINOR: migrated from OxyPlot LineAnnotation → ScottPlot VerticalLine.

using System;
using ScottPlot;
using ScottPlot.Plottables;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class TraceViewerViewModel
{
    private const float GreenLineWidth = 2.0f;

    /// <summary>v3.50.2 PATCH T1: soft-toggle state for green line
    /// visibility. Default true (green line shown). Toggled via
    /// <see cref="SetGreenLinesVisible"/> (sister method in
    /// BlueLineAnchorFlow.cs) bound to a toolbar ToggleButton.</summary>
    private bool _isGreenLineVisible = true;

    /// <summary>v3.50.2 PATCH T3: public XAML-bindable accessor.</summary>
    public bool IsGreenLineVisible
    {
        get => _isGreenLineVisible;
        set => SetGreenLinesVisible(value);
    }

    /// <summary>v3.50.0 MINOR T2: single anchor timestamp driving all
    /// per-chart green VerticalLine X positions and all WatchedSignals
    /// row Latest/FrameCount recomputes. NaN means "no anchor set".</summary>
    private double _anchorTimestampSeconds = double.NaN;

    public bool IsGreenLineAnchorActive => !double.IsNaN(_anchorTimestampSeconds);

    public double AnchorTimestampSeconds => _anchorTimestampSeconds;

    public void RefreshAtAnchor(double timestampSeconds)
    {
        // 任何一次锚点移动（拖绿线、会话恢复、面板点击）都让上一次的
        // 「已把绿色锚点移到 X」失效；点击路径随后会重新写它。
        NmSeekStatus = "";
        _anchorTimestampSeconds = timestampSeconds;
        OnPropertyChanged(nameof(IsGreenLineAnchorActive));
        OnPropertyChanged(nameof(AnchorDeltaMilliseconds));
        OnPropertyChanged(nameof(AnchorDeltaText));
        RecomputeAllLatestAtAnchor();
        UpdateAllGreenLines();
    }

    /// <summary>
    /// Walk every registered WpfPlot.Plot and either remove its existing
    /// green-anchor VerticalLine (when anchor is NaN) or reposition / add one
    /// at the anchor X. v3.62.0: uses _activePlots (View-owned WpfPlot.Plot).
    /// </summary>
    private void UpdateAllGreenLines()
    {
        foreach (var (effectiveKey, plot) in _activePlots)
            ApplyGreenLineToPlot(effectiveKey, plot);

        // Trigger refresh on all active series
        foreach (var chart in ChartViewModel.Series)
            chart.RefreshCallback?.Invoke();
    }

    /// <summary>
    /// 把绿锚线画到单个 Plot 上（先删同色旧线，保证幂等；锚点未激活时只删不加）。
    /// <para>
    /// 抽出来是因为锚线有两个入口：<see cref="UpdateAllGreenLines"/>（锚点移动时
    /// 刷所有图）和 <see cref="RegisterPlot"/>（新图登记时补画当前锚线）。
    /// 只有前者时，换 trace 或追加信号产生的新子图永远不会带上已有的锚线——
    /// 用户看到「锚还在、新图上没线」。
    /// </para>
    /// </summary>
    private void ApplyGreenLineToPlot(string effectiveKey, Plot? plot)
    {
        if (plot is null) return;

        // Idempotent removal: drop any existing green line (by color).
        var existingGreen = plot.GetPlottables()
            .OfType<VerticalLine>()
            .FirstOrDefault(vl => vl.LineColor == Colors.Green);
        if (existingGreen != null)
            plot.Remove(existingGreen);

        if (!IsGreenLineAnchorActive) return;

        // v3.62.0 MINOR: ScottPlot VerticalLine at X = anchor.
        var vline = plot.Add.VerticalLine(
            _anchorTimestampSeconds,
            _isGreenLineVisible ? GreenLineWidth : 0.01f,
            Colors.Green,
            LinePattern.Solid);

        // 标签：值 单位 @ 时刻（顶部，白色背景，偏移 20px 避免被裁切）
        var row = FindRowForEffectiveKey(effectiveKey);
        if (row != null && !double.IsNaN(row.GreenAnchorValue))
        {
            var unit = string.IsNullOrEmpty(row.Unit) ? "" : $" {row.Unit}";
            vline.LabelText = $"{row.GreenAnchorText}{unit} @ {_anchorTimestampSeconds:F3}s";
        }
        else
        {
            vline.LabelText = $"@ {_anchorTimestampSeconds:F3}s";
        }
        vline.LabelOppositeAxis = true;
        vline.ManualLabelAlignment = Alignment.UpperLeft;
        vline.LabelOffsetY = 20f;
        vline.LabelFontSize = 12f;
        vline.LabelFontColor = Colors.Black;
        vline.LabelBold = true;
        vline.LabelBackgroundColor = Colors.White;
        vline.LabelPadding = 4f;
    }

    /// <summary>
    /// 按图表的 <see cref="TraceChartSeries.EffectiveKey"/> 找行：先定位 series，
    /// 再用它的 SignalKey + MessageName 匹配。不能反解 key 字符串——它带
    /// SourceId 与 "MessageName|" 前缀，格式与行键不同。
    /// </summary>
    private WatchedSignalRow? FindRowForEffectiveKey(string effectiveKey)
    {
        var series = ChartViewModel.Series.FirstOrDefault(
            s => string.Equals(s.EffectiveKey, effectiveKey, StringComparison.Ordinal));
        if (series is null) return null;
        return WatchedSignals.FirstOrDefault(row =>
            !row.IsPlaceholder
            && row.Channel == series.Channel
            && KeysMatch(series.SignalKey, row.SignalKey)
            && (string.IsNullOrEmpty(series.MessageName)
                || string.Equals(row.MessageName, series.MessageName, StringComparison.Ordinal)));
    }

    private void RecomputeAllLatestAtAnchor()
    {
        if (!IsGreenLineAnchorActive) return;
        if (WatchedSignals.Count == 0) return;

        var masterSource = Sources.FirstOrDefault(s => s.SourceId == MasterSourceId);
        if (masterSource is null && Sources.Count > 0)
            masterSource = Sources[0];
        var allFrames = masterSource is null
            ? null
            : _registry.GetFrames(masterSource.SourceId);
        // J1939 重组虚拟帧并入取值帧源：多帧报文（BRM/BCP）完整载荷仅存在于虚拟帧，
        // 不并入则多帧信号锚线值恒 NaN（与 BlueLineAnchorFlow / RefreshFrameCounts
        // 同款 L3 并入）。OrderBy 保持升序：二分前提（review F1，同 BlueLineAnchorFlow）。
        var frames = allFrames is null || allFrames.Count == 0
            ? _j1939VirtualFrames
            : allFrames.Concat(_j1939VirtualFrames).OrderBy(f => f.Timestamp).ToList();
        foreach (var row in WatchedSignals)
        {
            if (row.IsPlaceholder) continue;
            if (frames.Count == 0) continue;
            if (row.Signal is null) continue;

            // Fix #3: Filter frames by CAN ID before decoding
            var filteredFrames = FilterFramesByCanId(frames, row, _dbcService.Current);
            if (filteredFrames.Count == 0) continue;

            // Fix #2: SNAP to nearest sample point
            int frameIdx = BinarySearchNearestFrame(filteredFrames, _anchorTimestampSeconds);
            if (frameIdx < 0)
            {
                row.GreenAnchorValue = double.NaN;
                row.FrameCount = 0;
                continue;
            }
            // v3.62.0: store in GreenAnchorValue (not LatestValue) to preserve live value
            row.GreenAnchorValue = global::PeakCan.HIL.Core.Dbc.SignalDecoder.Decode(
                filteredFrames[frameIdx].Data.AsSpan(), row.Signal);
            row.FrameCount = frameIdx + 1;
        }

        OnPropertyChanged(nameof(WatchedSignals));
    }

    /// <summary>
    /// Fix #3: Filter frames to only those matching the target signal's CAN ID
    /// (and frame format). SignalKey 只有裸 hex，格式靠行里的报文名从 DBC
    /// 反查；查不到时保持旧行为（同数值两种格式都收），避免误清空。
    /// </summary>
    private static List<global::PeakCan.Host.Core.Replay.ReplayFrame> FilterFramesByCanId(
        IReadOnlyList<global::PeakCan.Host.Core.Replay.ReplayFrame> frames,
        WatchedSignalRow row,
        DbcDocument? dbc)
    {
        var (idHex, _, _) = ParseSignalKey(row.SignalKey);
        if (idHex is null) return frames.ToList();
        if (!uint.TryParse(idHex.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out var canId))
            return frames.ToList();
        var maskedId = canId & 0x7FFFFFFFu;

        bool? isExtended = null;
        var msg = dbc?.Messages.FirstOrDefault(m =>
            string.Equals(m.Name, row.MessageName, StringComparison.Ordinal)
            && (m.Id & 0x7FFFFFFFu) == maskedId);
        if (msg is not null) isExtended = (msg.Id & 0x80000000u) != 0;

        return frames
            .Where(f => (f.Id & 0x7FFFFFFFu) == maskedId
                        && (isExtended is null || f.IsExtended == isExtended)
                        && (row.Channel is not { } channel || f.Channel == channel.Handle))
            .ToList();
    }

    private static int BinarySearchLatestAtOrBeforeAnchorFrames(
        IReadOnlyList<global::PeakCan.Host.Core.Replay.ReplayFrame> frames, double targetTs)
    {
        int lo = 0, hi = frames.Count - 1, result = -1;
        while (lo <= hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (frames[mid].Timestamp <= targetTs) { result = mid; lo = mid + 1; }
            else { hi = mid - 1; }
        }
        return result;
    }

    /// <summary>v3.62.0: binary search for the nearest frame index (closest timestamp).</summary>
    private static int BinarySearchNearestFrame(
        IReadOnlyList<global::PeakCan.Host.Core.Replay.ReplayFrame> frames, double target)
    {
        if (frames.Count == 0) return -1;
        if (frames.Count == 1) return 0;
        int lo = 0, hi = frames.Count - 1;
        while (lo < hi - 1)
        {
            int mid = lo + (hi - lo) / 2;
            if (frames[mid].Timestamp <= target) lo = mid;
            else hi = mid;
        }
        return Math.Abs(frames[lo].Timestamp - target) <= Math.Abs(frames[hi].Timestamp - target) ? lo : hi;
    }

    // === v3.62.0 MINOR: 绿蓝锚点线时间差（ms） ===
    /// <summary>绿蓝线时间差（毫秒）。仅双锚均激活时有效。</summary>
    public double AnchorDeltaMilliseconds =>
        IsGreenLineAnchorActive && IsBlueLineAnchorActive
            ? (_blueAnchorTimestampSeconds - _anchorTimestampSeconds) * 1000.0
            : double.NaN;

    /// <summary>格式化的 ΔT 文本，用于状态栏绑定。</summary>
    public string AnchorDeltaText =>
        double.IsNaN(AnchorDeltaMilliseconds) ? string.Empty : $"ΔT: {AnchorDeltaMilliseconds:F1}ms";

    private TraceChartSeries? FindChartSeriesForRow(WatchedSignalRow row)
    {
        var (rowIdHex, rowSigName, _) = ParseSignalKey(row.SignalKey);
        if (rowIdHex is null || rowSigName is null) return null;
        TraceChartSeries? best = null;
        var bestNonNaN = -1;
        foreach (var s in ChartViewModel.Series)
        {
            if (s.Channel != row.Channel) continue;
            // 标准/扩展同数值同名信号的 SignalKey 相同，必须用报文名区分。
            if (!string.IsNullOrEmpty(row.MessageName)
                && !string.Equals(s.MessageName, row.MessageName, StringComparison.Ordinal))
                continue;
            var (sIdHex, sSigName, _) = ParseSignalKey(s.SignalKey);
            if (!string.Equals(sIdHex, rowIdHex, StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.Equals(sSigName, rowSigName, StringComparison.Ordinal)) continue;
            var nonNaN = s.YValues.Count(y => !double.IsNaN(y));
            if (nonNaN > bestNonNaN) { best = s; bestNonNaN = nonNaN; }
        }
        return best;
    }

    private static (string? idHex, string? signalName, string? sourceId)
        ParseSignalKey(string key)
    {
        var dot1 = key.IndexOf('.');
        if (dot1 <= 0) return (null, null, null);
        var idHex = key.Substring(0, dot1);
        var rest = key.Substring(dot1 + 1);
        var dot2 = rest.IndexOf('.');
        if (dot2 < 0) return (idHex, rest, null);
        return (idHex, rest.Substring(0, dot2), rest.Substring(dot2 + 1));
    }

    private static int BinarySearchLatestAtOrBefore(
        IReadOnlyList<double> xs, double target)
    {
        int lo = 0, hi = xs.Count - 1, result = -1;
        while (lo <= hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (xs[mid] <= target) { result = mid; lo = mid + 1; }
            else { hi = mid - 1; }
        }
        return result;
    }
}
