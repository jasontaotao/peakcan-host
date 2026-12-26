using System.Text.Json.Nodes;

namespace PeakCan.Host.Analysis.ChatTools;

/// <summary>信号类工具共享的 <c>channels</c> 平行数组解析（与 signal_keys 对齐）。</summary>
internal static class SignalChannelArgs
{
    public static bool TryReadChannels(
        JsonObject args, int keyCount, out List<ushort?> channels, out string? error)
    {
        channels = new List<ushort?>();
        error = null;
        if (!args.TryGetPropertyValue("channels", out var channelsNode) || channelsNode is null)
        {
            channels.AddRange(Enumerable.Repeat<ushort?>(null, keyCount));
            return true;
        }
        if (channelsNode is not JsonArray nodes || nodes.Count > keyCount)
        {
            error = "'channels' must be an array of integers 0..65535 no longer than signal_keys";
            return false;
        }
        for (var i = 0; i < keyCount; i++)
        {
            if (i >= nodes.Count || nodes[i] is null)
            {
                channels.Add(null);
                continue;
            }
            if (nodes[i] is not JsonValue value
                || !value.TryGetValue<int>(out var channel)
                || channel is < 0 or > 65535)
            {
                error = "'channels' must be an array of integers 0..65535 no longer than signal_keys";
                return false;
            }
            channels.Add((ushort)channel);
        }
        return true;
    }

    /// <summary>单个可选通道参数（scalar <c>channel</c>）的解析与范围校验。</summary>
    public static bool TryReadChannelNode(JsonNode? node, out ushort? channel, out string? error)
    {
        channel = null;
        error = null;
        if (node is null) return true;
        if (node is not JsonValue value
            || !value.TryGetValue<int>(out var handle)
            || handle is < 0 or > 65535)
        {
            error = "'channel' must be an integer 0..65535";
            return false;
        }
        channel = (ushort)handle;
        return true;
    }
}
