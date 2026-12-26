using PeakCan.HIL.Core;

namespace PeakCan.Host.App.ViewModels;

/// <summary>DBC 实时面板通道选择器的一项。</summary>
public sealed record LiveChannelChoice(ChannelId Channel, string Label);
