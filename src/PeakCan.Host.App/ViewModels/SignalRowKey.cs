using PeakCan.HIL.Core;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// 实时信号行的强类型身份：通道 + DBC 报文名 + 信号名。
/// <see cref="ChannelId.None"/>（handle 0）也是合法通道身份，不与其它通道合并。
/// </summary>
public readonly record struct SignalRowKey(
    ChannelId Channel,
    string Message,
    string Signal,
    bool? IsExtended = null);
