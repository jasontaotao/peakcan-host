using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services;
using Xunit;

namespace PeakCan.Host.App.Tests.Services;

/// <summary>
/// 多通道单槽缓存契约：按 (ChannelId, messageId) 寻址；只缓存目标通道+消息的最新帧；
/// 同时记录每条消息最近收到帧的通道（供 DBC 面板默认选择）。
/// </summary>
public class LiveFrameSlotTests
{
    private static readonly ChannelId Ch51 = new(0x51);
    private static readonly ChannelId Ch52 = new(0x52);
    private static readonly byte[] TwoBytePayload = { 0x11, 0x22 };
    private static readonly byte[] OneBytePayload = { 0xAA };

    private static LiveFrameSlot NewTargetedSlot(uint id, ChannelId? channel = null)
    {
        var slot = new LiveFrameSlot();
        slot.SetTarget(channel ?? Ch51, id);
        return slot;
    }

    [Fact]
    public void Publish_Without_Target_Keeps_Slot_Empty()
    {
        var slot = new LiveFrameSlot();
        slot.Publish(Ch51, 0x100, TwoBytePayload);
        slot.TryRead(Ch51, 0x100, out _).Should().BeFalse("没有选中消息时后台 worker 不应缓存任何帧");
    }

    [Fact]
    public void Publish_For_Other_Message_Is_Ignored()
    {
        var slot = NewTargetedSlot(0x100);
        slot.Publish(Ch51, 0x200, TwoBytePayload);
        slot.TryRead(Ch51, 0x100, out _).Should().BeFalse();
    }

    [Fact]
    public void Publish_For_Other_Channel_Is_Ignored()
    {
        var slot = NewTargetedSlot(0x100, Ch51);
        slot.Publish(Ch52, 0x100, TwoBytePayload);
        slot.TryRead(Ch51, 0x100, out _).Should().BeFalse();
        slot.TryRead(Ch52, 0x100, out _).Should().BeFalse("目标固定在 Ch51");
    }

    [Fact]
    public void Two_Channels_Same_Message_Are_Isolated()
    {
        var slot = NewTargetedSlot(0x100, Ch51);
        slot.Publish(Ch51, 0x100, OneBytePayload);
        slot.Publish(Ch52, 0x100, TwoBytePayload);

        slot.TryRead(Ch51, 0x100, out var a).Should().BeTrue();
        a.Data.Span.ToArray().Should().Equal(OneBytePayload);
        a.Channel.Should().Be(Ch51);
        slot.TryRead(Ch52, 0x100, out _).Should().BeFalse();
    }

    [Fact]
    public void Publish_Stores_Latest_Payload_For_Target()
    {
        var slot = NewTargetedSlot(0x100);
        slot.Publish(Ch51, 0x100, TwoBytePayload);
        slot.Publish(Ch51, 0x100, OneBytePayload);

        slot.TryRead(Ch51, 0x100, out var payload).Should().BeTrue();
        payload.Data.Span.ToArray().Should().Equal(OneBytePayload);
        payload.Sequence.Should().BeGreaterThan(0);
    }

    [Fact]
    public void Second_Publish_Has_Higher_Sequence()
    {
        var slot = NewTargetedSlot(0x100);
        slot.Publish(Ch51, 0x100, TwoBytePayload);
        slot.TryRead(Ch51, 0x100, out var first).Should().BeTrue();

        slot.Publish(Ch51, 0x100, OneBytePayload);
        slot.TryRead(Ch51, 0x100, out var second).Should().BeTrue();

        second.Sequence.Should().BeGreaterThan(first.Sequence);
    }

    [Fact]
    public void Publish_Copies_The_Caller_Buffer()
    {
        var slot = NewTargetedSlot(0x100);
        var source = new byte[] { 0x01, 0x02 };
        slot.Publish(Ch51, 0x100, source);
        source[0] = 0xFF;

        slot.TryRead(Ch51, 0x100, out var payload).Should().BeTrue();
        payload.Data.Span[0].Should().Be(0x01, "SDK 的缓冲区可能在 OnFrame 返回后被复用");
    }

    [Fact]
    public void Target_Change_Drops_The_Previous_Message_Payload()
    {
        var slot = NewTargetedSlot(0x100);
        slot.Publish(Ch51, 0x100, TwoBytePayload);

        slot.SetTarget(Ch51, 0x200);

        slot.TryRead(Ch51, 0x100, out _).Should().BeFalse("切到另一条消息时不能把上一条的帧喂给新消息");
        slot.TryRead(Ch51, 0x200, out _).Should().BeFalse("新目标还没收到帧");
    }

    [Fact]
    public void Target_Change_To_Other_Channel_Drops_Payload()
    {
        var slot = NewTargetedSlot(0x100, Ch51);
        slot.Publish(Ch51, 0x100, TwoBytePayload);

        slot.SetTarget(Ch52, 0x100);

        slot.TryRead(Ch52, 0x100, out _).Should().BeFalse("切通道同样不能沿用旧载荷");
    }

    [Fact]
    public void ClearTarget_Drops_Payload_But_Keeps_LastChannel()
    {
        var slot = NewTargetedSlot(0x100);
        slot.Publish(Ch51, 0x100, TwoBytePayload);

        slot.ClearTarget();

        slot.TryRead(Ch51, 0x100, out _).Should().BeFalse();
        slot.TryGetLastChannel(0x100, out var last).Should().BeTrue();
        last.Should().Be(Ch51);
    }

    [Fact]
    public void Clear_Drops_Payload_Target_And_LastChannel()
    {
        var slot = NewTargetedSlot(0x100);
        slot.Publish(Ch51, 0x100, TwoBytePayload);

        slot.Clear();

        slot.TryRead(Ch51, 0x100, out _).Should().BeFalse();
        slot.TryGetLastChannel(0x100, out _).Should().BeFalse();
    }

    [Fact]
    public void TryGetLastChannel_Records_Most_Recent_Channel_Even_Without_Target()
    {
        var slot = new LiveFrameSlot();
        slot.Publish(Ch51, 0x100, OneBytePayload);
        slot.TryGetLastChannel(0x100, out var first).Should().BeTrue();
        first.Should().Be(Ch51);

        slot.Publish(Ch52, 0x100, TwoBytePayload);
        slot.TryGetLastChannel(0x100, out var last).Should().BeTrue();
        last.Should().Be(Ch52);
    }

    [Fact]
    public void Sixty_Four_Byte_Payload_Is_Preserved()
    {
        var slot = NewTargetedSlot(0x100);
        var buffer = new byte[64];
        buffer[63] = 0x80;
        slot.Publish(Ch51, 0x100, buffer);

        slot.TryRead(Ch51, 0x100, out var payload).Should().BeTrue();
        payload.Data.Length.Should().Be(64);
        payload.Data.Span[63].Should().Be(0x80);
    }
}
