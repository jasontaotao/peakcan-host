using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.Services;

/// <summary>
/// 唯一的「DBC 报文 + 已编码载荷 → CAN 帧」构造点。三处共用
/// （DBC 发送面板 / 周期发送 / 台架面板），不复制第三份 bit31 / FD 判定。
/// </summary>
public static class DbcFrameFactory
{
    /// <summary>
    /// 构造一帧。DBC 的 <see cref="Message.Id"/> 用 bit31 表示扩展帧
    /// （PEAK 约定）；<c>Dlc &gt; 8</c> 判为 CAN FD（DBC 无 FD 标志，见 spec §14）。
    /// </summary>
    /// <exception cref="ArgumentException">
    /// DLC 超过 64，或 payload 长于 DLC（截断会让台架收到的帧与预期不符，不静默处理）。
    /// </exception>
    public static CanFrame Create(Message message, byte[] payload, ChannelId channel = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(payload);
        if (message.Dlc > 64)
        {
            throw new ArgumentException(
                $"Message '{message.Name}' declares DLC {message.Dlc}; CAN FD max is 64 bytes.", nameof(message));
        }
        if (payload.Length > message.Dlc)
        {
            throw new ArgumentException(
                $"Payload is {payload.Length} bytes but message '{message.Name}' DLC is {message.Dlc}.",
                nameof(payload));
        }

        var isExtended = (message.Id & 0x80000000u) != 0u;
        var raw = isExtended ? (message.Id & 0x1FFFFFFFu) : (message.Id & 0x7FFu);
        var canId = new CanId(raw, isExtended ? FrameFormat.Extended : FrameFormat.Standard);
        var flags = message.Dlc > 8 ? FrameFlags.Fd : FrameFlags.None;

        return new CanFrame(canId, payload, flags, channel, default);
    }
}
