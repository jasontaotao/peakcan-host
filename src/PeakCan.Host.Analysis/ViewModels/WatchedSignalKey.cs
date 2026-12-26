using PeakCan.HIL.Core;

namespace PeakCan.Host.Analysis.ViewModels;

/// <summary>
/// 离线 watch 行的强类型身份：源 + 通道 + CAN ID + 信号名。
/// <see cref="Channel"/> 为 null 只用于旧 .tmtrace 或无帧先建行的聚合态；
/// 不得用 <see cref="ChannelId.None"/> 当哨兵（ch0 是合法通道）。
/// </summary>
public readonly record struct WatchedSignalKey(
    string? SourceId,
    ChannelId? Channel,
    string CanIdHex,
    string SignalName,
    bool? IsExtended = null);
