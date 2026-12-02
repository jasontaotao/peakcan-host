namespace PeakCan.Host.App.Services.Uds;

/// <summary>
/// 一条 UDS 事务。不可变——状态变化产生新实例（由追踪器替换）。
/// <para>
/// 四个 <c>Response*</c> 字段是证据坐标，**要么全有要么全无**：定位器按四项精确匹配，
/// 缺任何一项都会退化成「同 ID + 同通道 + 同时间戳」，可能选中同号异格式的帧。
/// </para>
/// </summary>
/// <param name="Index">单调递增序号，用于稳定排序与镜像更新。</param>
/// <param name="RequestSid">请求的 SID（payload 首字节）。</param>
/// <param name="RequestName">中文名，如「读取 DID 0xF190」。</param>
/// <param name="State">当前状态。</param>
/// <param name="Origin">来自哪套栈。</param>
/// <param name="ResponsePendingCount">收到 0x78 的次数。</param>
/// <param name="ResponseTimestampMicroseconds">响应**首帧**的时间戳；证据用它。</param>
/// <param name="ResponseChannelHandle">响应**首帧**的通道；证据用它。</param>
/// <param name="ResponseFrameIdRaw">响应**首帧**的 CAN ID 原始值；证据用它。</param>
/// <param name="ResponseFrameIsExtended">响应首帧是扩展帧还是标准帧；证据用它。</param>
/// <param name="NegativeResponseCode">终态 NRC；非否定响应时为 null。</param>
/// <param name="DeadlineUtc">当前超时截止时刻。UI 不显示，只给扫描器用。</param>
/// <param name="P2StarTimeout">收到 0x78 后切换到的超时值。UI 不显示。</param>
public sealed record UdsTransaction(
    int Index,
    byte RequestSid,
    string RequestName,
    UdsTransactionState State,
    UdsStackOrigin Origin,
    int ResponsePendingCount = 0,
    ulong? ResponseTimestampMicroseconds = null,
    ushort? ResponseChannelHandle = null,
    uint? ResponseFrameIdRaw = null,
    bool? ResponseFrameIsExtended = null,
    byte? NegativeResponseCode = null,
    DateTimeOffset DeadlineUtc = default,
    TimeSpan P2StarTimeout = default);
