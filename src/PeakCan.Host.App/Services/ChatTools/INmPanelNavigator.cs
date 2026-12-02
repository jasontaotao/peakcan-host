using PeakCan.Host.App.Workspace.Context;

namespace PeakCan.Host.App.Services.ChatTools;

/// <summary>
/// NM 面板的「回到某条事件」能力（4e-3 子 spec §5.3）。
/// <para>
/// 由 <c>TraceViewerViewModel</c> 实现，与 <see cref="ITraceViewHost"/> 同一宿主实例，
/// 但语义独立：Host 是 AI 工具的窗口级副作用，Navigator 是证据链接的跳转。
/// </para>
/// </summary>
public interface INmPanelNavigator
{
    /// <summary>
    /// 按 (T, Type, Subject, EpisodeIndex) 在**当前报告**的事件表中查找并选中。
    /// 找不到返回 false，<paramref name="message"/> 说明原因（报告未生成/事件已不在）；
    /// 成功时 <paramref name="message"/> 可为非 null 的**副作用提示**（如「已清除
    /// 事件筛选」）。不跳到近似行。
    /// </summary>
    bool TrySelectEvent(NmSelected selected, out string? message);
}
