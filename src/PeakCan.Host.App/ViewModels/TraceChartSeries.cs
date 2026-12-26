using ScottPlot;
using PeakCan.Host.App.Services.Trace;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// One charted signal in the Trace Viewer.
/// v3.62.0 MINOR: migrated from OxyPlot. The View creates and owns the Plot;
/// this record carries the data needed to populate it (source, signal, color, etc.).
/// Color is assigned at creation — v3.2.0 MINOR
/// moves palette assignment from per-series (TraceChartViewModel) to
/// per-source (ITracePalette), so all series of a given source share
/// the source's color identity.
/// </summary>
public sealed record TraceChartSeries(
    string SignalKey,           // "0x100.EngineRPM" — logical key
    string DisplayName,         // "EngineRPM"
    string Unit,                // "RPM" or "" if DBC not loaded
    Color Color,                // v3.62.0: ScottPlot.Color (was OxyColor)
    Plot? Plot,                 // v3.62.0: usually null; View creates its own Plot
    IReadOnlyList<double> XValues,   // monotonically increasing timestamps
    IReadOnlyList<double> YValues,   // decoded physical values (empty until progressive fill)
    double MinValue,
    double MaxValue,
    bool IsFocused,
    bool IsCollapsed,
    bool IsPlotPending = false,
    string SourceId = "",
    // v3.62.0: data needed by View to populate the WpfPlot's Plot
    TraceSource? Source = null,
    Signal? Signal = null,
    ProgressiveScatterSource? ProgressiveSource = null,
    // 2026-11-27：标准 0x100 与扩展 0x100 的 SignalKey 都是 "0x100.X"，光靠 key
    // 分不出格式。记录报文名，重新解析（PlotSignal）时用名称定位 DBC 报文，
    // 再按它的 IDE 位过滤帧。
    string MessageName = "",
    // 报文接收点序列：X=每帧时间戳，Y=固定车道；不持有 Signal，不参与解码。
    bool IsMessage = false,
    // 离线通道身份；null = 旧 bundle/聚合行（键格式不变）。
    ChannelId? Channel = null)
{
    // v3.62.0 MINOR: callback set by the View code-behind when the WpfPlot
    // control is materialized. The VM calls RefreshCallback?.Invoke() to
    // trigger a re-render after mutating the Plot (moving anchor lines,
    // toggling playback cursor). Replaces OxyPlot's InvalidatePlot(false).
    public Action? RefreshCallback { get; set; }

    /// <summary>
    /// 图表内部操作的唯一身份键（删除 / 折叠 / 聚焦 / 视口持久化 /
    /// 绘图注册 / 渐进填充）。
    /// <para>
    /// 组成：<c>[SourceId.][MessageName|]SignalKey</c>。标准 0x100 与扩展
    /// 0x80000100 的 <see cref="SignalKey"/> 相同（都是裸 hex），必须靠
    /// <see cref="MessageName"/> 区分；<see cref="SourceId"/> 区分多源绘制。
    /// 两个可选项都为空时退化为 <see cref="SignalKey"/>，兼容 v3.0 的测试
    /// 与手工构造的 series。
    /// </para>
    /// </summary>
    public string EffectiveKey =>
        BuildEffectiveKey(SourceId, MessageName, SignalKey, Channel);

    /// <summary>
    /// <see cref="EffectiveKey"/> 的统一构造入口。填充引擎在 series 构造前
    /// 就要用同一个键，不能依赖实例属性。
    /// </summary>
    public static string BuildEffectiveKey(
        string sourceId, string messageName, string signalKey, ChannelId? channel = null)
    {
        var sb = new System.Text.StringBuilder(
            signalKey.Length + sourceId.Length + messageName.Length + 8);
        if (!string.IsNullOrEmpty(sourceId)) sb.Append(sourceId).Append('.');
        if (!string.IsNullOrEmpty(messageName)) sb.Append(messageName).Append('|');
        if (channel is { } c) sb.Append(c.ToString()).Append('#');
        sb.Append(signalKey);
        return sb.ToString();
    }

    /// <summary>
    /// Computed per-instance subplot height in pixels. Bound from XAML
    /// onto <c>PlotView.Height</c>. Updated by
    /// <see cref="TraceChartViewModel"/> whenever <c>ChartAreaHeight</c>,
    /// the series set, or any series' <c>IsFocused</c>/<c>IsCollapsed</c>
    /// flag changes. See spec §3 adaptive-subplot-height algorithm.
    /// </summary>
    public double AdaptiveHeight { get; init; } = 160.0;
}
