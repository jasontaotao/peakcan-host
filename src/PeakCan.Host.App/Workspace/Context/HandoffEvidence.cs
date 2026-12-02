namespace PeakCan.Host.App.Workspace.Context;

/// <summary>证据快照来自哪个入口（子 spec §4）。</summary>
public enum HandoffOrigin
{
    Trace,
    Nm,
    Uds,
}

/// <summary>
/// 不可变证据快照（总 spec §7.7）。每次 Handoff 产生一个实例；
/// 之后的选择变化不修改它——消息持有的是这个实例的引用。
/// <para>
/// 与 <see cref="EvidenceRef"/> 的分工：后者只是「坐标」（哪个源、哪个通道、什么时刻、
/// 哪一帧），用于**定位**；本类型承载「当时用户看到了什么」——资源指纹、时间范围、
/// 选中对象摘要。链接反查时 <see cref="Anchor"/> 交给定位链路，其余字段供 AI 引用。
/// </para>
/// </summary>
/// <param name="EvidenceId">稳定 ID，回答里的链接引用它。</param>
/// <param name="Origin">来自哪个入口。</param>
/// <param name="SourceId">实时会话 ID 或文件指纹（与 <see cref="EvidenceRef.SourceId"/> 同域）。</param>
/// <param name="ResourceFingerprint">离线源文件内容的 SHA-256；实时源为 null。</param>
/// <param name="ChannelHandle">选中对象所在通道；NM 聚合视图可为 null。</param>
/// <param name="Range">选中对象的时刻或时间范围。</param>
/// <param name="Selected">各来源自己的选中描述。</param>
/// <param name="Resources">DBC / ODX / A2L 引用。</param>
/// <param name="Anchor">可选：复用 4d 的证据坐标，供 Trace/Uds 链接反查。</param>
public sealed record HandoffEvidence(
    string EvidenceId,
    HandoffOrigin Origin,
    string SourceId,
    string? ResourceFingerprint,
    ushort? ChannelHandle,
    TimeRange? Range,
    HandoffSelectedObject Selected,
    IReadOnlyList<ResourceRef> Resources,
    EvidenceRef? Anchor);

/// <summary>证据覆盖的时间范围（微秒，源时间轴）。</summary>
public sealed record TimeRange(ulong FromMicroseconds, ulong ToMicroseconds);

/// <summary>资源引用。<see cref="Kind"/> ∈ {"dbc","odx","a2l"}。</summary>
public sealed record ResourceRef(string Kind, string? Path, string? Fingerprint);

/// <summary>
/// 各来源的选中对象摘要。用 record 层次而非裸字符串：
/// 拼成文本后再解析会丢类型信息，且解析失败只能静默降级。
/// </summary>
public abstract record HandoffSelectedObject;

/// <summary>Trace 选中：一帧（可选带信号）。</summary>
public sealed record TraceSelected(
    uint FrameIdRaw,
    bool IsExtended,
    ulong TimestampMicroseconds,
    string? MessageName,
    string? SignalName) : HandoffSelectedObject;

/// <summary>NM 选中：一个事件。定位依赖面板重新分析出同一份事件列表。</summary>
public sealed record NmSelected(
    double T,
    string Type,
    string Subject,
    int EpisodeIndex) : HandoffSelectedObject;

/// <summary>UDS 选中：一条事务。</summary>
public sealed record UdsSelected(
    int TransactionIndex,
    byte RequestSid,
    string RequestName,
    string State,
    byte? Nrc) : HandoffSelectedObject;
