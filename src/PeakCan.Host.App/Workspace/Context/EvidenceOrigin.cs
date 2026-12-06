namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 证据来自哪一侧。**显式标记**而不是靠字段有无去猜：
/// 靠「有没有 SignalName」猜来源会把 UDS 送错分支；靠「有没有 FrameIdRaw」猜
/// 会改变 Trace 的既有行为（它本来就只带帧坐标）。
/// </summary>
public enum EvidenceOrigin
{
    /// <summary>帧侧证据（默认）：带 FrameIdRaw + FrameIsExtended，定位到信号。</summary>
    Trace,

    /// <summary>信号侧证据：带 MessageName + SignalName，定位到帧。</summary>
    Signal,

    /// <summary>UDS 事务证据：带完整响应帧身份（四项），定位到 Trace 里的那一行。</summary>
    Uds,

    /// <summary>离线 UDS 事务证据：定位到 UDS 离线分析页的事务行，不进实时 Trace。</summary>
    UdsOffline,
}
