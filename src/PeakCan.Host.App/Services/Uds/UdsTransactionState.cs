namespace PeakCan.Host.App.Services.Uds;

/// <summary>一次 UDS 请求-响应的生命周期状态。</summary>
public enum UdsTransactionState
{
    /// <summary>请求已发，响应未到（含收到 0x78 后继续等）。</summary>
    Pending,

    /// <summary>收到正响应。</summary>
    Completed,

    /// <summary>收到 0x7F 终态否定响应（NRC != 0x78）。</summary>
    NegativeResponse,

    /// <summary>超时未闭合。**不是 Orphan**：这条事务有请求，只是响应没来。</summary>
    TimedOut,

    /// <summary>响应无对应请求。只有响应侧数据。</summary>
    Orphan,
}

/// <summary>事务来自哪套 ISO-TP 栈。</summary>
public enum UdsStackOrigin
{
    /// <summary>诊断主栈（0x7E0/0x7E8 那套）。</summary>
    Diagnostic,

    /// <summary>刷写副栈（编程会话那套）。</summary>
    Flash,
}
