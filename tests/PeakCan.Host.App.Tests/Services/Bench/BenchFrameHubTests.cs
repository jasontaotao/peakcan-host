using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Bench;

public class BenchFrameHubTests
{
    private static readonly ChannelId Ch51 = new(0x51);

    private static CanFrame Frame(uint rawId, bool extended, byte[] data, ChannelId channel)
        => new(new CanId(rawId, extended ? FrameFormat.Extended : FrameFormat.Standard),
               data, FrameFlags.None, channel, default);

    private static BenchFrameKey Key(uint rawId, bool extended = false, ChannelId? ch = null)
        => new(ch ?? Ch51, rawId, extended);

    [Fact]
    public void Subscribed_Frame_Is_Readable()
    {
        var hub = new BenchFrameHub();
        hub.SetSubscriptions(new[] { Key(0x3A1) });

        hub.OnFrame(Frame(0x3A1, false, new byte[] { 1, 2, 3 }, Ch51));

        hub.TryRead(Key(0x3A1), out var snap).Should().BeTrue();
        snap.Data.ToArray().Should().Equal(1, 2, 3);
    }

    [Fact]
    public void Unsubscribed_Frame_Is_Ignored()
    {
        var hub = new BenchFrameHub();
        hub.SetSubscriptions(new[] { Key(0x3A1) });

        hub.OnFrame(Frame(0x3A2, false, new byte[] { 9 }, Ch51));

        hub.TryRead(Key(0x3A2), out _).Should().BeFalse();
    }

    [Fact]
    public void Same_Raw_Id_On_Different_Channels_Does_Not_Overwrite()
    {
        var hub = new BenchFrameHub();
        var other = new ChannelId(0x52);
        hub.SetSubscriptions(new[] { Key(0x3A1), Key(0x3A1, ch: other) });

        hub.OnFrame(Frame(0x3A1, false, new byte[] { 1 }, Ch51));
        hub.OnFrame(Frame(0x3A1, false, new byte[] { 2 }, other));

        hub.TryRead(Key(0x3A1), out var a).Should().BeTrue();
        a.Data.ToArray().Should().Equal(1);
        hub.TryRead(Key(0x3A1, ch: other), out var b).Should().BeTrue();
        b.Data.ToArray().Should().Equal(2);
    }

    [Fact]
    public void Standard_And_Extended_With_Same_Raw_Id_Do_Not_Overwrite()
    {
        var hub = new BenchFrameHub();
        hub.SetSubscriptions(new[] { Key(0x100), Key(0x100, extended: true) });

        hub.OnFrame(Frame(0x100, false, new byte[] { 1 }, Ch51));
        hub.OnFrame(Frame(0x100, true, new byte[] { 2 }, Ch51));

        hub.TryRead(Key(0x100), out var std).Should().BeTrue();
        std.Data.ToArray().Should().Equal(1);
        hub.TryRead(Key(0x100, extended: true), out var ext).Should().BeTrue();
        ext.Data.ToArray().Should().Equal(2);
    }

    [Fact]
    public void Clear_Drops_All_Snapshots()
    {
        var hub = new BenchFrameHub();
        hub.SetSubscriptions(new[] { Key(0x3A1) });
        hub.OnFrame(Frame(0x3A1, false, new byte[] { 1 }, Ch51));

        hub.Clear();

        hub.TryRead(Key(0x3A1), out _).Should().BeFalse();
    }

    [Fact]
    public void Replacing_Subscriptions_Stops_Old_Keys()
    {
        var hub = new BenchFrameHub();
        hub.SetSubscriptions(new[] { Key(0x3A1) });
        hub.OnFrame(Frame(0x3A1, false, new byte[] { 1 }, Ch51));

        hub.SetSubscriptions(new[] { Key(0x3A2) });
        hub.OnFrame(Frame(0x3A1, false, new byte[] { 2 }, Ch51));

        hub.TryRead(Key(0x3A1), out var snap).Should().BeTrue();
        snap.Data.ToArray().Should().Equal(new byte[] { 1 }, "旧键不再接收新帧");
        hub.TryRead(Key(0x3A2), out _).Should().BeFalse();
    }

    [Fact]
    public void Snapshot_Sequence_Increments_Per_Frame_And_Records_Monotonic_Clock()
    {
        var hub = new BenchFrameHub();
        hub.SetSubscriptions(new[] { Key(0x3A1) });

        hub.OnFrame(Frame(0x3A1, false, new byte[] { 1 }, Ch51));
        hub.TryRead(Key(0x3A1), out var first).Should().BeTrue();
        hub.OnFrame(Frame(0x3A1, false, new byte[] { 2 }, Ch51));
        hub.TryRead(Key(0x3A1), out var second).Should().BeTrue();

        second.Sequence.Should().BeGreaterThan(first.Sequence);
        second.ReceivedAtTickCount64.Should().BeGreaterThan(0, "时间戳用本机单调钟，不用 CanFrame.Timestamp");
    }

    [Fact]
    public void OnError_Does_Not_Throw()
    {
        var hub = new BenchFrameHub();

        var act = () => hub.OnError(new InvalidOperationException("boom"));

        act.Should().NotThrow("IFrameSink.OnError 抛异常会被 router 自动摘除");
    }
}
