using FluentAssertions;
using PeakCan.Host.App.Workspace.Context;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Context;

/// <summary>
/// 2b Task 3：<see cref="EvidenceSourceIdProvider"/> 的会话标识语义。
/// </summary>
public class EvidenceSourceIdProviderTests
{
    /// <summary>
    /// 2b Task 3：sourceId 是「会话」标识，不是通道标识。
    /// 一个会话可跨多通道；用通道 ID 会让同一会话的不同通道被当成不同源，
    /// 多通道联动直接失效（子 spec §6.4 sourceId 小节）。
    /// </summary>
    [Fact]
    public void Source_Id_Is_Session_Scoped_Not_Channel_Scoped()
    {
        var provider = new EvidenceSourceIdProvider();
        provider.BeginSession();
        var first = provider.Current;

        // 同一会话内反复取，值不变——它不随通道或时间变化
        provider.Current.Should().Be(first);
        provider.Current.Should().Be(first);

        provider.EndSession();
        provider.BeginSession();
        provider.Current.Should().NotBe(first, "重连是新会话，旧证据因此进 unresolved");
    }

    [Fact]
    public void Current_Is_Empty_Before_Session_Begins()
    {
        new EvidenceSourceIdProvider().Current.Should().BeEmpty();
    }
}
