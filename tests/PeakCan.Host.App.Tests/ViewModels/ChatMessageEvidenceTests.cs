using FluentAssertions;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Context;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// 消息携带不可变证据快照（子 spec §5.2）。
/// <para>
/// 为什么不能换成新 record：<c>TraceViewerViewChatPanel.xaml</c> 的 DataTemplate
/// 绑 <c>Role</c>/<c>Content</c>/<c>IsUser</c>/<c>IsAssistant</c>/<c>IsToolLog</c>/<c>Tools</c>，
/// 换成 record 会一次性打断这些绑定与流式更新。
/// </para>
/// </summary>
public class ChatMessageEvidenceTests
{
    private static HandoffEvidence Evidence(string id)
        => new(id, HandoffOrigin.Trace, "ses-001", null, 0x51,
               new TimeRange(1UL, 1UL),
               new TraceSelected(0x7E8, false, 1UL, "M", null),
               Array.Empty<ResourceRef>(), null);

    [Fact]
    public void New_Message_Has_No_Evidence()
    {
        var message = new ChatMessageViewModel("user", "hi");

        message.Evidence.Should().NotBeNull("默认是空集合，渲染层不必判空");
        message.Evidence.Should().BeEmpty();
    }

    [Fact]
    public void Evidence_Can_Be_Assigned_After_Construction()
    {
        // 两段式 Handoff：消息由 RunChatLoopAsync 创建，证据在创建之后挂上去。
        // 所以不能是 init。
        var message = new ChatMessageViewModel("user", "hi");
        var snapshot = Evidence("ev_1");

        message.Evidence = [snapshot];

        message.Evidence.Should().ContainSingle().Which.Should().BeSameAs(snapshot);
    }

    [Fact]
    public void Existing_Bindings_Are_Unaffected()
    {
        var message = new ChatMessageViewModel("assistant", "hello") { IsStreaming = true };

        message.Role.Should().Be("assistant");
        message.Content.Should().Be("hello");
        message.IsAssistant.Should().BeTrue();
        message.IsUser.Should().BeFalse();
        message.IsToolLog.Should().BeFalse();
        message.IsStreaming.Should().BeTrue();
        message.Tools.Should().BeEmpty();
    }

    [Fact]
    public void Tool_Log_Still_Carries_Tools()
    {
        var message = new ChatMessageViewModel("tool_log");
        message.Tools.Add(new ToolCallEntry("get_anchor_info", "{}"));

        message.IsToolLog.Should().BeTrue();
        message.Tools.Should().ContainSingle();
    }
}
