using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.Services.ChatTools;

/// <summary>
/// TraceViewer 窗口级副作用的抽象（子 spec §2.2）。
/// <para>
/// AI 工具在无 TraceViewer 窗口时以 null 宿主运行：监视列表集合照常变更
/// （它在 singleton 会话服务里），图表不画、锚点值为 NaN、刷新 no-op——
/// 下次开窗时图表自然重绘。
/// </para>
/// <para>
/// <b>为什么需要这层抽象</b>：对话 VM 变成单例后，工具不能再直接调
/// <c>TraceViewerViewModel</c> 的私有方法（那是 transient，每次开窗新建）。
/// 有窗口时副作用照旧，没窗口时降级——而不是让整个工具不可用。
/// </para>
/// </summary>
public interface ITraceViewHost
{
    /// <summary>当前绿锚点秒数；NaN = 无锚点。无窗口时返回 NaN。</summary>
    double AnchorTimestampSeconds { get; }

    /// <summary>当前蓝锚点秒数；NaN = 无锚点。无窗口时返回 NaN。</summary>
    double BlueAnchorTimestampSeconds { get; }

    /// <summary>把新加入监视列表的行画到图表上。无窗口时 no-op。</summary>
    void PlotSignal(WatchedSignalRow row);

    /// <summary>
    /// 把从监视列表移除的行从图表上撤下。无窗口时 no-op。
    /// <para>
    /// 只给 Plot 不给 Unplot，移除后曲线会留在图上直到重绘——
    /// 用户看到「列表里没了但图里还在」。
    /// </para>
    /// </summary>
    void UnplotSignal(WatchedSignalRow row);

    /// <summary>刷新监视行的帧数/最新值。无窗口时 no-op。</summary>
    void RefreshFrameCounts();

    /// <summary>
    /// J1939 重组虚拟帧（无窗口时为空）。
    /// <para>
    /// <c>GetFrames</c> 必须并入它们，否则多帧报文（BRM/BCP 等）的信号
    /// 在 AI 工具里零命中——原始帧里只有 TP.CM/TP.DT，完整载荷只在虚拟帧里。
    /// </para>
    /// </summary>
    IReadOnlyList<ReplayFrame> J1939VirtualFrames { get; }

    /// <summary>
    /// 当前是否有 J1939 重组数据。无窗口时为 false——工具层据此给出
    /// 「无重组数据」的明确答复，而不是静默返回空列表。
    /// <para>
    /// 虚拟帧由窗口的 <c>_masterService.LoadedFrames</c> 重组，纯窗口级。
    /// 独立打开的 AI 视图查不到它们是事实，不该假装能查到。
    /// </para>
    /// </summary>
    bool HasJ1939Reassembly { get; }

    /// <summary>按绿锚点重算监视行值。无窗口时 no-op。</summary>
    void RefreshAtAnchor(double timestampSeconds);

    /// <summary>蓝锚点版本。</summary>
    void RefreshAtAnchorBlue(double timestampSeconds);

    // ---- 以下为 BuildSystemMessage 需要的窗口级上下文 ----

    /// <summary>主源当前播放时间戳（秒）；无窗口/无主源时为 0。</summary>
    double MasterCurrentTimestamp { get; }

    /// <summary>图表当前视口范围（XMin~XMax）；无图表时为空。</summary>
    IReadOnlyList<(double XMin, double XMax)> CaptureChartViewports();
}
