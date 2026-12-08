using PeakCan.Host.Core.J1939;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.Analysis.ChatTools;

/// <summary>
/// 4e-3 子 spec §8.2：无 J1939 重组数据时的明确答复。
/// <para>
/// 多帧报文（BRM/BCP 等）的完整载荷只在 TraceViewer 窗口的虚拟帧里；
/// 独立打开的 <c>ai</c> 视图没有它们，四个分析工具会零命中。如果不说明原因，
/// AI 会把「没有数据」说成「总线上没有」——这是本项欠账要修的核心误导。
/// </para>
/// </summary>
internal static class J1939GapNotice
{
    /// <summary>
    /// 满足「本次查询没有任何成功命中」且「查询的帧里确实有 TP.CM/TP.DT」时，
    /// 返回给 AI 的说明；否则返回 null（有正常结果时附加说明是误导，
    /// 没有 TP 帧的空结果与 J1939 无关）。
    /// </summary>
    /// <param name="hasNoEffectiveResult">
    /// 本次查询**没有任何成功命中**。注意不能用结果数组的 Count==0 判定：
    /// overview/trace 对每个无帧信号都会追加一个带 <c>error</c> 的对象，
    /// 只请求多帧报文信号时数组非空但全是错误项——正是要提示的场景。
    /// </param>
    /// <param name="frames">本次实际查询的帧。</param>
    internal static string? BuildMissingReassemblyNotice(
        IChatToolContext context,
        bool hasNoEffectiveResult,
        IReadOnlyList<ReplayFrame> frames)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(frames);

        // 两个条件缺一不可：
        // - 无有效结果：有正常结果时附加「多帧报文查不到」是误导。
        // - 帧里确实有 TP.CM/TP.DT：没有 TP 帧的空结果与 J1939 无关（噪音）。
        if (!hasNoEffectiveResult || context.HasJ1939Reassembly) return null;

        // 用权威解析而非手写掩码：TP.CM = PGN 0x00EC00、TP.DT = PGN 0x00EB00。
        // J1939 的 PGN 位布局还涉及 EDP/DP/PDU1，手抄掩码漏一位就漏报。
        var hasTp = frames.Any(f =>
            f.IsExtended
            && new J1939Id(f.Id & J1939Id.Raw29Mask).Pgn is 0x00EC00u or 0x00EB00u);
        if (!hasTp) return null;

        // headless 会话没有 TraceViewer 窗口，桌面文案「打开 TraceViewer 窗口」
        // 是不可执行的动作；必须换成 agent 能照做的替代路径（spec §6.6）。
        if (context.IsHeadless)
            return "当前没有 J1939 重组数据（headless 会话没有 TraceViewer 窗口的虚拟帧）。" +
                   "多帧报文信号查不到不代表总线上没有；请改用 search_signals 检查单帧信号，" +
                   "或检查 trace 是否包含完整的 TP 会话。";

        return "当前没有 J1939 重组数据（未打开 TraceViewer 窗口，多帧报文不会生成虚拟帧）。" +
               "多帧报文信号查不到不代表总线上没有；打开 TraceViewer 窗口后可重新查询。";
    }
}
