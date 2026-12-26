using System.Globalization;
using PeakCan.HIL.Core;

namespace PeakCan.Host.App.Services;

/// <inheritdoc/>
public sealed class ChannelLabelResolver : IChannelLabelResolver
{
    private readonly IConnectedChannelsSource? _connectedChannels;

    /// <summary>无连接列表的回退实例（标签 = <c>ch{Handle}</c>，TryParse 只接受句柄/格式文本）。</summary>
    public static ChannelLabelResolver Fallback { get; } = new();

    public ChannelLabelResolver(IConnectedChannelsSource? connectedChannels = null)
    {
        _connectedChannels = connectedChannels;
    }

    public string Resolve(ChannelId channel)
    {
        if (_connectedChannels is not null)
        {
            foreach (var c in _connectedChannels.Current)
            {
                if (c.Handle == channel.Handle && !string.IsNullOrWhiteSpace(c.Name))
                    return c.Name;
            }
        }
        return channel.ToString();
    }

    public bool TryParse(string text, out ChannelId channel)
    {
        channel = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim();

        if (ushort.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var dec))
        {
            channel = new ChannelId(dec);
            return true;
        }
        if (t.StartsWith("ch", StringComparison.OrdinalIgnoreCase)
            && ushort.TryParse(t.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var ch))
        {
            channel = new ChannelId(ch);
            return true;
        }
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && ushort.TryParse(t.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
        {
            channel = new ChannelId(hex);
            return true;
        }
        if (_connectedChannels is not null)
        {
            ChannelId? found = null;
            foreach (var c in _connectedChannels.Current)
            {
                if (!string.Equals(c.Name, t, StringComparison.OrdinalIgnoreCase)) continue;
                if (found is not null) return false; // 重名歧义
                found = new ChannelId(c.Handle);
            }
            if (found is { } id)
            {
                channel = id;
                return true;
            }
        }
        return false;
    }
}
