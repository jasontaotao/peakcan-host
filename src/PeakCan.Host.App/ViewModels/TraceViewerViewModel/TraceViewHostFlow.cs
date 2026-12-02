using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// TraceViewer 窗口作为 AI 工具宿主的实现（子 spec §2.2）。
/// <para>
/// 注册/注销都在构造与 <see cref="Dispose"/>：<see cref="ITraceViewHost"/>
/// 是给 AI 工具用的窗口级副作用。
/// </para>
/// <para>
/// 4e-3 删除了 <c>ITraceFrameNavigator</c>：TraceViewer 窗口没有帧表，
/// 且实时证据的 SourceId 与窗口 registry 的离线源不同域——它没有真实生产者。
/// 证据链接的 Trace 落点改为工作台 Trace 视图（<c>EvidenceLocator.TryLocateFrame</c>）。
/// </para>
/// </summary>
public sealed partial class TraceViewerViewModel : ITraceViewHost
{
    private readonly TraceChatToolContext? _chatToolContext;

    /// <summary>
    /// 测试接缝：窗口侧工具上下文（ctor 已把本 VM 注册为宿主）。
    /// 4e-4 删除转发层后，NM 面板与测试都走这一实例，不另建未 Attach 的上下文。
    /// </summary>
    internal TraceChatToolContext ChatToolContext => _chatToolContext!;

    // ---- ITraceViewHost ----

    double ITraceViewHost.AnchorTimestampSeconds => _anchorTimestampSeconds;

    double ITraceViewHost.BlueAnchorTimestampSeconds => _blueAnchorTimestampSeconds;

    void ITraceViewHost.PlotSignal(WatchedSignalRow row) => PlotSignalFromTableRow(row);

    void ITraceViewHost.UnplotSignal(WatchedSignalRow row) => UnplotSignalFromTableRow(row);

    void ITraceViewHost.RefreshFrameCounts() => RefreshFrameCounts();

    IReadOnlyList<ReplayFrame> ITraceViewHost.J1939VirtualFrames => _j1939VirtualFrames;

    bool ITraceViewHost.HasJ1939Reassembly => _j1939VirtualFrames.Count > 0;

    void ITraceViewHost.RefreshAtAnchor(double timestampSeconds) => RefreshAtAnchor(timestampSeconds);

    void ITraceViewHost.RefreshAtAnchorBlue(double timestampSeconds) => RefreshAtAnchorBlue(timestampSeconds);

    double ITraceViewHost.MasterCurrentTimestamp => _masterService?.CurrentTimestamp ?? 0.0;

    IReadOnlyList<(double XMin, double XMax)> ITraceViewHost.CaptureChartViewports()
        => ChartViewModel.CaptureViewports()
            .Select(v => (v.XMin, v.XMax))
            .ToList();
}
