namespace PeakCan.Host.App.Services.Measurement;

/// <summary>全局测量的宏观状态（总 spec §6.4）。</summary>
public enum MeasurementState
{
    /// <summary>没有任何参与者处于活动状态。</summary>
    Stopped,
    /// <summary>至少一个参与者在跑，且没有 Start/Stop 正在执行。</summary>
    Running,
    /// <summary>全局 Start 执行中。</summary>
    Starting,
    /// <summary>全局 Stop 执行中。</summary>
    Stopping,
    /// <summary>最近一次 Start 或 Stop 有失败项，且用户尚未清除。</summary>
    Faulted,
}
