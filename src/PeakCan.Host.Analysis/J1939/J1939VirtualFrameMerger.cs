using System.Runtime.CompilerServices;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.HIL.Core.J1939;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.J1939;

namespace PeakCan.Host.Analysis.J1939;

/// <summary>
/// L3 虚拟帧归并 + DBC ID 三级匹配（spec §9.3 + 修订 9）。
/// 虚拟帧 ID 一律经 <see cref="J1939Id.Compose"/>（spec §16.4，禁止手写位运算）。
/// </summary>
public static class J1939VirtualFrameMerger
{
    private static readonly ConditionalWeakTable<DbcDocument, StrongBox<int>> MatchLevelCache = new();

    /// <summary>
    /// 完整重组消息 → 虚拟帧列表（只有 <see cref="ReassemblyStatus.Complete"/> 产帧）。
    /// <see cref="Merge"/> 与 Trace Viewer 的 watch 值刷新共用此入口，保证
    /// 解码帧序列与 watch 取值看到同一批虚拟帧。
    /// </summary>
    public static IReadOnlyList<ReplayFrame> ToVirtualFrames(IReadOnlyList<ReassembledJ1939Message> messages)
        => messages.Where(m => m.Status == ReassemblyStatus.Complete).Select(ToVirtualFrame).ToList();

    /// <summary>
    /// 原始帧 ∪ 完整重组消息的虚拟帧，按 Timestamp 稳定归并（同刻原始帧在前）。
    /// </summary>
    public static IReadOnlyList<ReplayFrame> Merge(
        IReadOnlyList<ReplayFrame> raw, IReadOnlyList<ReassembledJ1939Message> messages)
        => raw.Concat(ToVirtualFrames(messages)).OrderBy(f => f.Timestamp).ToList();

    private static ReplayFrame ToVirtualFrame(ReassembledJ1939Message m)
    {
        // 不变式：仅 Complete 行被调用（上方 Where 过滤），Complete 必有消息。
        // Evicted/Superseded 诊断行（Message=null）不产虚拟帧，永不至此。
        var msg = m.Message ?? throw new InvalidOperationException("Complete 状态的重组行必须有 Message");
        return new ReplayFrame(
            Timestamp: msg.CompletedTimestampSec,
            Id: ComposeVirtualFrameId(msg),
            Dlc: (byte)Math.Min(msg.Payload.Length, 0xFF),   // 解码以 Data.Length 为准，Dlc 仅显示
            Data: msg.Payload,
            Flags: FrameFlags.None,
            IsExtended: true,
            Channel: m.Channel);
    }

    /// <summary>
    /// 重组消息对应的 29 位虚拟帧 ID（与 <see cref="ToVirtualFrame"/> 同源）。
    /// 与 Complete 过滤无关：Truncated/PacketLoss 也会用来匹配 DBC 报文名。
    /// </summary>
    public static uint ComposeVirtualFrameId(J1939Message msg)
    {
        ArgumentNullException.ThrowIfNull(msg);
        return J1939Id.IsPdu1Pgn(msg.Pgn)
            ? J1939Id.Compose(msg.Priority, msg.Pgn, msg.Sa, msg.Da)
            : J1939Id.Compose(msg.Priority, msg.Pgn, msg.Sa);
    }

    /// <summary>
    /// 按当前 DBC 找到重组会话对应的报文定义（Complete/Truncated/PacketLoss 均适用；
    /// 诊断行无消息时返回 null）。与虚拟帧解码路径共用同一套三级回退匹配。
    /// </summary>
    public static Message? FindMessageForReassembled(
        DbcDocument? dbc, ReassembledJ1939Message record)
    {
        if (record.Message is null) return null;
        var match = FindMessage(dbc, ComposeVirtualFrameId(record.Message));
        if (match is null) return null;
        // 第 3 级回退只比较 PF 段（忽略 R/EDP/DP），可能命中不同 PGN 的报文。
        // 「该报文已收到」的判定必须 PGN 相同，不能把别的报文记成已见/已识别。
        return new J1939Id(match.Id & J1939Id.Raw29Mask).Pgn == record.Message.Pgn
            ? match
            : null;
    }

    /// <summary>
    /// 三级回退匹配（首个命中级别即停；命中级别按 DbcDocument 缓存——同一 DBC 的消息 ID 惯例一致，
    /// 未命中不缓存，miss 后续调用重扫）：
    /// ① 精确 29 位（DBC Id 先剥 bit31 IDE 位）；② 掩掉优先级 <c>&amp; 0x03FFFFFF</c>；
    /// ③ PDU1 PF 段 <c>&amp; 0x00FF0000</c>（覆盖 PGN&lt;&lt;8|SA 惯例与 BAM 广播虚拟帧）。
    /// </summary>
    public static Message? FindMessage(DbcDocument? dbc, uint virtualId)
    {
        if (dbc is null)
            return null;

        var box = MatchLevelCache.GetValue(dbc, _ => new StrongBox<int>(0));
        int level = box.Value;
        if (level == 0)
        {
            level = ResolveLevel(dbc, virtualId);
            // 仅缓存命中级别（1/2/3）；未命中（-1）不得缓存——否则首次 miss 永久毒化
            // 该文档的后续匹配（Task 13 review Finding 1；代价：每次 miss 重扫一遍）。
            if (level > 0)
                box.Value = level;
        }

        return level switch
        {
            1 => dbc.Messages.FirstOrDefault(m => (m.Id & J1939Id.Raw29Mask) == virtualId),
            2 => dbc.Messages.FirstOrDefault(m => (m.Id & 0x03FFFFFF) == (virtualId & 0x03FFFFFF)),
            3 => dbc.Messages.FirstOrDefault(m => (m.Id & 0x00FF0000) == (virtualId & 0x00FF0000) && new J1939Id(virtualId).IsPdu1),
            _ => null,
        };
    }

    private static int ResolveLevel(DbcDocument dbc, uint virtualId)
    {
        if (dbc.Messages.Any(m => (m.Id & J1939Id.Raw29Mask) == virtualId))
            return 1;
        if (dbc.Messages.Any(m => (m.Id & 0x03FFFFFF) == (virtualId & 0x03FFFFFF)))
            return 2;
        if (new J1939Id(virtualId).IsPdu1 && dbc.Messages.Any(m => (m.Id & 0x00FF0000) == (virtualId & 0x00FF0000)))
            return 3;
        return -1;
    }
}
