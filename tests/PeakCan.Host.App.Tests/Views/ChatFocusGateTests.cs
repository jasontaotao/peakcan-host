using System.Windows;
using FluentAssertions;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Views;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// 4e-3 子 spec §8.1：双宿主抢焦点的门控。
/// <para>
/// 无头 CI 拿不到真实焦点转移，这里钉住 <c>ShouldFocusNow</c> 的判据与
/// <see cref="ChatFocusGate"/> 的票据状态机；真实双窗口行为留人工验收（§9.3）。
/// </para>
/// <para>
/// 加入 WpfApp 集合：本类会 <c>Show()</c> 真实窗口，必须与其它创建
/// Application/窗口的测试串行，否则「建窗口即活动」的前提会被并行窗口抢走。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class ChatFocusGateTests
{
    private static void RunSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { LeakedApplicationReset.RunWithTokenResources(action); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }

    [Fact]
    public void No_Window_Allows_Focus_And_Invisible_Rejects()
    {
        // null 窗口 = 设计器 / DirectContent 场景，没有可抢的宿主。
        TraceViewerViewChatPanel.ShouldFocusNow(null, isVisible: true).Should().BeTrue();
        TraceViewerViewChatPanel.ShouldFocusNow(null, isVisible: false).Should().BeFalse();
    }

    [Fact]
    public void An_Inactive_Window_Rejects_Focus()
    {
        RunSta(() =>
        {
            // 未 Show 的窗口 IsActive 恒为 false——正是「后台宿主」的判据。
            var inactive = new Window();
            TraceViewerViewChatPanel.ShouldFocusNow(inactive, isVisible: true)
                .Should().BeFalse("后台窗口的宿主不得抢走键盘焦点");
        });
    }

    [Fact]
    public void An_Active_Window_Allows_Focus_Only_When_Visible()
    {
        RunSta(() =>
        {
            var window = new Window();
            window.Show();
            try
            {
                window.IsActive.Should().BeTrue("前置条件：STA 测试里唯一显示的窗口应处于活动态");
                TraceViewerViewChatPanel.ShouldFocusNow(window, isVisible: true).Should().BeTrue();
                TraceViewerViewChatPanel.ShouldFocusNow(window, isVisible: false)
                    .Should().BeFalse("控件不可见时聚焦是空操作，票据应当作废");
            }
            finally
            {
                window.Close();
            }
        });
    }

    // ---- 票据状态机（§9.1 要求的两条竞态反向验证）----

    private sealed class GateRig
    {
        public bool Visible { get; set; } = true;
        public bool ShouldFocus { get; set; } = true;
        public bool Focused { get; private set; }
        public Queue<Action> Scheduled { get; } = new();

        public ChatFocusGate Gate { get; }

        public GateRig()
            => Gate = new ChatFocusGate(
                () => Visible,
                () => ShouldFocus,
                action => Scheduled.Enqueue(action),
                () => Focused = true);

        public void RunScheduled()
        {
            while (Scheduled.Count > 0)
                Scheduled.Dequeue()();
        }
    }

    [Fact]
    public void An_Inactive_Host_Discards_The_Ticket()
    {
        var rig = new GateRig { ShouldFocus = false };

        rig.Gate.Request();

        rig.Focused.Should().BeFalse();
        rig.Scheduled.Should().BeEmpty("非活动窗口的宿主不得抢焦点");

        // 丢弃，而不是留到之后激活再补——否则用户切回窗口时旧 Handoff 会突然抢焦点。
        rig.ShouldFocus = true;
        rig.Gate.TryFocus();
        rig.Scheduled.Should().BeEmpty("票据已丢弃，之后激活不得补聚焦");
        rig.RunScheduled();
        rig.Focused.Should().BeFalse();
    }

    [Fact]
    public void A_Deferred_Focus_Rechecks_Activity()
    {
        var rig = new GateRig();

        rig.Gate.Request();
        rig.Scheduled.Should().ContainSingle("活动且可见时排入一次聚焦");

        // 调度与执行之间窗口失活：回调里必须二次校验。
        rig.ShouldFocus = false;
        rig.RunScheduled();

        rig.Focused.Should().BeFalse("失活后不得再移动键盘焦点");
    }

    [Fact]
    public void A_Visible_Active_Host_Focuses_Once()
    {
        var rig = new GateRig();

        rig.Gate.Request();
        rig.RunScheduled();

        rig.Focused.Should().BeTrue();
        rig.Scheduled.Should().BeEmpty("聚焦动作只能执行一次");
    }

    [Fact]
    public void An_Invisible_Host_Holds_The_Ticket_Until_Visible()
    {
        var rig = new GateRig { Visible = false };

        rig.Gate.Request();
        rig.Scheduled.Should().BeEmpty("Tab 切换完成前不可聚焦");

        rig.Visible = true;
        rig.Gate.TryFocus();
        rig.RunScheduled();

        rig.Focused.Should().BeTrue("控件可见后应消费同一张票据");
    }
}
