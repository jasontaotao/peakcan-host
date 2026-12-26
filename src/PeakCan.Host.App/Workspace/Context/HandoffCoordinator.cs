using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 构造不可变证据快照（子 spec §4）。三个入口都走这里，保证
/// <see cref="HandoffEvidence.EvidenceId"/> 的生成规则只有一处。
/// </summary>
public static class HandoffCoordinator
{
    /// <summary>
    /// 由来源 + 选中对象算出稳定 ID：<c>ev_</c> + SHA-256 前 12 位十六进制。
    /// <para>
    /// <b>必须幂等</b>：AI 回答里的 <c>[[evidence:&lt;id&gt;]]</c> 靠它反查快照。
    /// 同一帧 Handoff 两次得到两个 ID 时，第二条链接就找不到内容相同的那份快照。
    /// </para>
    /// <para>
    /// <b>不能只哈希选中对象</b>：两个源里的同号同刻帧是两条不同的证据，
    /// 漏了 SourceId 会让它们撞成同一个 ID，链接跳到错的源。
    /// </para>
    /// </summary>
    public static HandoffEvidence CreateEvidence(
        HandoffOrigin origin,
        string sourceId,
        string? resourceFingerprint,
        ushort? channelHandle,
        TimeRange? range,
        HandoffSelectedObject selected,
        IReadOnlyList<ResourceRef> resources,
        EvidenceRef? anchor,
        long sourceRevision = 0)
    {
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(resources);

        return new HandoffEvidence(
            EvidenceId: BuildId(origin, sourceId, channelHandle, selected, sourceRevision),
            Origin: origin,
            SourceId: sourceId,
            ResourceFingerprint: resourceFingerprint,
            ChannelHandle: channelHandle,
            Range: range,
            Selected: selected,
            // 防御性拷贝：调用方传 List 时，后续 Add/Remove 会改掉「不可变快照」，
            // 而 AI 回答里的链接还指着旧内容——这是最难复现的一类不一致。
            Resources: resources.ToArray(),
            Anchor: anchor);
    }

    /// <summary>
    /// 幂等 ID。参与哈希的字段必须与「这是哪一份证据」一一对应：
    /// 入口 + 源 + 选中描述。<see cref="HandoffEvidence.Anchor"/> 不参与——
    /// 它是定位坐标，同一选中重新发布时可能带不带 anchor（无响应帧的 UDS 事务），
    /// 若参与哈希，同一条事务会得到两个 ID。
    /// </summary>
    internal static string BuildId(
        HandoffOrigin origin, string sourceId, ushort? channelHandle, HandoffSelectedObject selected,
        long sourceRevision = 0)
    {
        // ChannelHandle 必须参与哈希：同源两通道上同 ID 同微秒的帧是两条不同的证据。
        // 漏了它，链接会跳到另一个通道的同号帧——用户看不出区别，但数据是错的。
        var key = string.Create(CultureInfo.InvariantCulture,
            $"{origin}|{sourceId}|{channelHandle?.ToString(CultureInfo.InvariantCulture) ?? "-"}|{Describe(selected)}|{sourceRevision}");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return "ev_" + Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    /// <summary>
    /// 选中对象的规范文本。参与哈希的字段必须与「这是哪一份证据」一一对应：
    /// 漏一个会让「同帧不同信号」或「同事务不同状态」撞成同一个 ID。
    /// <para>
    /// <b><see cref="TraceSelected.MessageName"/> 刻意不参与</b>（4e-3）：
    /// 它是描述性补充，不是身份。同一帧在「DBC 已加载」与「未加载」两种状态下
    /// Handoff 会得到两个不同的 ID——违反幂等，同一帧的两条链接只有一条能找到
    /// 快照（内容其实一模一样）。
    /// </para>
    /// </summary>
    private static string Describe(HandoffSelectedObject selected) => selected switch
    {
        TraceSelected t => string.Create(CultureInfo.InvariantCulture,
            $"trace:{t.FrameIdRaw}:{t.IsExtended}:{t.TimestampMicroseconds}:{t.SignalName}"),
        NmSelected n => string.Create(CultureInfo.InvariantCulture,
            $"nm:{n.T}:{n.Type}:{n.Subject}:{n.EpisodeIndex}"),
        UdsSelected u => string.Create(CultureInfo.InvariantCulture,
            $"uds:{u.TransactionIndex}:{u.RequestSid}:{u.RequestName}:{u.State}:{u.Nrc}"),
        // 新增 HandoffSelectedObject 子类型时必须补分支。**这里必须抛**：
        // 用类型名兜底会让同类型的不同选中全部撞成同一个 ID，链接静默指向错快照——
        // 这比「Handoff 当场报错」难发现得多。编译期拦不住（抽象 record 可被继承），
        // 就在第一次 Handoff 时拦。
        _ => throw new ArgumentOutOfRangeException(
            nameof(selected), selected.GetType().Name,
            "新增 HandoffSelectedObject 子类型必须参与 EvidenceId 的哈希，否则 ID 会撞"),
    };
}
