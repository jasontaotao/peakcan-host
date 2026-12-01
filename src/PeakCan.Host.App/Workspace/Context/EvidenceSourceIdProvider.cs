namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 实时会话标识（子 spec §6.4「sourceId 与 viewInstanceId 的区别」）。
/// <para>
/// 一次连接 = 一个会话 = 一个 sourceId，跨该会话的全部通道。断连重连产生新
/// sourceId，旧证据因此进 unresolved（§7.1 的「源卸载」语义）。
/// </para>
/// <para>
/// <b>不得用 channelId 冒充。</b>一个会话可跨多通道，用通道 ID 会把同一会话的
/// 不同通道当成不同源，多通道联动直接失效。
/// </para>
/// </summary>
public sealed class EvidenceSourceIdProvider
{
    private string _current = "";

    /// <summary>当前会话标识；未开始会话时为空串。</summary>
    public string Current => _current;

    /// <summary>开始一次新会话，生成新的标识。</summary>
    public void BeginSession() => _current = Guid.NewGuid().ToString("N");

    /// <summary>结束当前会话。之后的证据引用因 sourceId 不再匹配而进 unresolved。</summary>
    public void EndSession() => _current = "";
}
