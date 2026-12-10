namespace PeakCan.Host.Analysis.ViewModels;

/// <summary>watch 行类型。</summary>
public enum WatchRowKind
{
    /// <summary>信号行：按信号值解码绘图（既有行为）。</summary>
    Signal,

    /// <summary>报文行：每个接收帧一个点，用于观察报文是否在发送及其节奏。</summary>
    Message,
}
