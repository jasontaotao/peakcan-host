using PeakCan.HIL.Core;

namespace PeakCan.Host.App.Services;

/// <summary>通道显示标签解析与脚本侧通道参数解析。</summary>
public interface IChannelLabelResolver
{
    /// <summary>连接名优先，未连接/无名回退 <c>ch{Handle}</c>。</summary>
    string Resolve(ChannelId channel);

    /// <summary>接受十进制 handle、<c>ch{N}</c>、<c>0x{hex}</c>、连接名（忽略大小写）；重名或无法解析返回 false。</summary>
    bool TryParse(string text, out ChannelId channel);
}
