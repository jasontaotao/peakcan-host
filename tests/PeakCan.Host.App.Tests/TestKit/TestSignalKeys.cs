using PeakCan.HIL.Core;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Tests.TestKit;

/// <summary>测试用强类型信号键构造器（默认通道 0x51，与各测试夹具的帧一致）。</summary>
internal static class TestSignalKeys
{
    public const ushort DefaultChannel = 0x51;

    public static SignalRowKey Key(string message, string signal, ushort channel = DefaultChannel)
        => new(new ChannelId(channel), message, signal, IsExtended: false);

    public static WatchedSignalKey Watched(
        string? sourceId, string canIdHex, string signalName, ushort? channel = null)
        => new(sourceId, channel is { } c ? new ChannelId(c) : null, canIdHex, signalName);
}
