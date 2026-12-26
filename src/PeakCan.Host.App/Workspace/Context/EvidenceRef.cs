using PeakCan.Host.Core.Evidence;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 证据引用值对象（总 spec §7.1）。不可变——证据一旦发布就不该被后续选中改写。
/// </summary>
/// <param name="SourceId">来源标识：实时会话 ID 或文件指纹。</param>
/// <param name="ChannelHandle">实际通道。</param>
/// <param name="TimestampMicroseconds">源时间轴上的位置。</param>
/// <param name="ViewInstanceId">发布者实例标识（哪个视图发的），与 SourceId 不同域。</param>
/// <param name="FrameIdRaw">Trace 侧帧标识；Signal 侧证据没有帧引用时为 null。</param>
/// <param name="FrameIsExtended">帧是标准还是扩展格式，配合 FrameIdRaw 定位。</param>
/// <param name="MessageName">Signal 侧证据的 DBC 消息名。</param>
/// <param name="SignalName">Signal 侧证据的信号名。</param>
/// <param name="Origin">证据来自哪一侧。默认 <see cref="EvidenceOrigin.Trace"/> 保证既有构造点零改动。</param>
/// <param name="TransactionIndex">
/// 离线 UDS 事务序号；只做一致性校验与多候选消歧，不是定位主键（主键是帧坐标）。
/// 追加在最后，既有构造点源码兼容。
/// </param>
public sealed record EvidenceRef(
    string SourceId,
    ushort ChannelHandle,
    ulong TimestampMicroseconds,
    string ViewInstanceId,
    uint? FrameIdRaw = null,
    bool? FrameIsExtended = null,
    string? MessageName = null,
    string? SignalName = null,
    EvidenceOrigin Origin = EvidenceOrigin.Trace,
    int? TransactionIndex = null)
{
    /// <summary>来源版本（DataSourceKey.Revision）；0 表示历史未版本化证据。</summary>
    public long SourceRevision { get; init; }

    /// <summary>显式证据类别；null 时由 <see cref="Origin"/> 推导。</summary>
    public EvidenceKind? ExplicitKind { get; init; }

    public EvidenceKind Kind => ExplicitKind ?? EvidenceKindMap.FromOrigin(Origin);
}

/// <summary>证据来源 -> 默认分析类别映射。</summary>
internal static class EvidenceKindMap
{
    public static EvidenceKind FromOrigin(EvidenceOrigin origin) => origin switch
    {
        EvidenceOrigin.Trace => EvidenceKind.Frame,
        EvidenceOrigin.Signal => EvidenceKind.Signal,
        EvidenceOrigin.Uds => EvidenceKind.UdsTransaction,
        EvidenceOrigin.UdsOffline => EvidenceKind.UdsOfflineTransaction,
        _ => EvidenceKind.Frame,
    };
}
