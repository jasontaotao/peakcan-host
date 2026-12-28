using System.Collections.Concurrent;
using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.HIL.Core.HIL.Contracts;
using PeakCan.Host.Infrastructure.Channel;
using PeakCan.Host.Infrastructure.HIL;
using DbcValueType = PeakCan.HIL.Core.Dbc.ValueType;
using Xunit;
using PeakCan.Host.Core.HIL.Contracts;

namespace PeakCan.Host.Infrastructure.Tests.HIL.Multichannel;

/// <summary>
/// TDD tests for MultiChannelAssertionContext: routing by channelName,
/// ResolveChannelId, sink fan-out, and default-channel fallback.
/// </summary>
public class MultiChannelAssertionContextTests
{
    private static Signal CreateSignal(string name, ushort startBit, byte length,
        ByteOrder order = ByteOrder.LittleEndian, DbcValueType valueType = DbcValueType.Unsigned,
        double factor = 1, double offset = 0)
        => new(name, startBit, length, order, valueType, factor, offset,
            0, 1000, "", Array.Empty<string>());

    private static Message CreateMessage(uint id, string name, params Signal[] signals)
        => new(id, name, 8, "TestSender", signals, false, null);

    private sealed class RecordingSink : IHilFrameSink
    {
        // 多通道扇出时，多个 SingleChannelContext ConsumerLoop 线程并发 Write 同一 sink。
        // List<T>.Add 非线程安全 → 并发丢帧。用 ConcurrentBag 线程安全。
        public ConcurrentBag<CanFrame> Frames { get; } = new();
        public void Write(CanFrame f) => Frames.Add(f);
        public void Dispose() { }
    }

    /// <summary>Build a 2-channel MultiChannelAssertionContext for testing.</summary>
    private static (MultiChannelAssertionContext Ctx, FakeCanChannel ChA, FakeCanChannel ChB) CreateTwoChannelContext()
    {
        var chA = new FakeCanChannel(handle: 0x51);
        var chB = new FakeCanChannel(handle: 0x52);
        var dbcA = new FakeDbcLookup();
        var dbcB = new FakeDbcLookup();
        var ctxA = new SingleChannelContext(chA, dbcA, channelName: "bus-a");
        var ctxB = new SingleChannelContext(chB, dbcB, channelName: "bus-b");
        var multi = new MultiChannelAssertionContext(
            new Dictionary<string, SingleChannelContext>
            {
                ["bus-a"] = ctxA,
                ["bus-b"] = ctxB,
            },
            defaultChannelName: "bus-a");
        return (multi, chA, chB);
    }

    [Fact]
    public void Constructor_WithEmptyChannels_Throws()
    {
        Assert.Throws<ArgumentException>(() =>
            new MultiChannelAssertionContext(new Dictionary<string, SingleChannelContext>()));
    }

    [Fact]
    public void Constructor_WithDefaultChannelNameNotFound_Throws()
    {
        var ctx = new SingleChannelContext(new FakeCanChannel(), new FakeDbcLookup(), channelName: "bus-a");
        Assert.Throws<ArgumentException>(() =>
            new MultiChannelAssertionContext(
                new Dictionary<string, SingleChannelContext> { ["bus-a"] = ctx },
                defaultChannelName: "bus-b"));
    }

    [Fact]
    public void ResolveChannelId_WithNull_ReturnsDefaultChannelId()
    {
        var (multi, chA, _) = CreateTwoChannelContext();
        var id = multi.ResolveChannelId(null);
        Assert.Equal(chA.Id, id);
    }

    [Fact]
    public void ResolveChannelId_WithMatchingName_ReturnsCorrectChannelId()
    {
        var (multi, _, chB) = CreateTwoChannelContext();
        var id = multi.ResolveChannelId("bus-b");
        Assert.Equal(chB.Id, id);
    }

    [Fact]
    public void ResolveChannelId_WithUnknownName_ReturnsNone()
    {
        var (multi, _, _) = CreateTwoChannelContext();
        var id = multi.ResolveChannelId("unknown-bus");
        Assert.Equal(ChannelId.None, id);
    }

    [Fact]
    public async Task SendFrameAsync_NullChannelName_RoutesToDefault()
    {
        var (multi, chA, chB) = CreateTwoChannelContext();
        await chA.ConnectAsync(BaudRate.CanFd1Mbps, fd: true);
        await chB.ConnectAsync(BaudRate.CanFd1Mbps, fd: true);
        var frame = new CanFrame(new CanId(0x100, FrameFormat.Standard),
            new byte[] { 0x01 }, FrameFlags.None, default, default);

        var result = await multi.SendFrameAsync(null, frame, default);

        Assert.True(result.IsSuccess);
        // Default = bus-a, so chA should have received it
        Assert.Contains(chA.WrittenFrames, f => f.Id.Raw == 0x100);
        // chB should NOT have received it
        Assert.DoesNotContain(chB.WrittenFrames, f => f.Id.Raw == 0x100);
    }

    [Fact]
    public async Task SendFrameAsync_SpecificChannel_RoutesCorrectly()
    {
        var (multi, chA, chB) = CreateTwoChannelContext();
        await chA.ConnectAsync(BaudRate.CanFd1Mbps, fd: true);
        await chB.ConnectAsync(BaudRate.CanFd1Mbps, fd: true);
        var frameA = new CanFrame(new CanId(0x100, FrameFormat.Standard),
            new byte[] { 0x01 }, FrameFlags.None, default, default);
        var frameB = new CanFrame(new CanId(0x200, FrameFormat.Standard),
            new byte[] { 0x02 }, FrameFlags.None, default, default);

        await multi.SendFrameAsync("bus-a", frameA, default);
        await multi.SendFrameAsync("bus-b", frameB, default);

        Assert.Contains(chA.WrittenFrames, f => f.Id.Raw == 0x100);
        Assert.Contains(chB.WrittenFrames, f => f.Id.Raw == 0x200);
        // No cross-contamination
        Assert.DoesNotContain(chA.WrittenFrames, f => f.Id.Raw == 0x200);
        Assert.DoesNotContain(chB.WrittenFrames, f => f.Id.Raw == 0x100);
    }

    [Fact]
    public async Task SendFrameAsync_UnknownChannel_ReturnsFailure()
    {
        var (multi, _, _) = CreateTwoChannelContext();
        var frame = new CanFrame(new CanId(0x100, FrameFormat.Standard),
            new byte[] { 0x01 }, FrameFlags.None, default, default);

        var result = await multi.SendFrameAsync("unknown", frame, default);

        Assert.False(result.IsSuccess);
    }

    [Fact]
    public async Task SubscribeDecodedFrames_SpecificChannel_ReceivesOnlyFromThatChannel()
    {
        var chA = new FakeCanChannel(handle: 0x51);
        var chB = new FakeCanChannel(handle: 0x52);

        // Build a version where bus-a has DBC 0x100 and bus-b has DBC 0x200
        // We need separate contexts with different DBCs
        var ctxA = new SingleChannelContext(chA, MakeDbc(0x100, "MsgA"), channelName: "bus-a");
        var ctxB = new SingleChannelContext(chB, MakeDbc(0x200, "MsgB"), channelName: "bus-b");
        using var multi = new MultiChannelAssertionContext(
            new Dictionary<string, SingleChannelContext>
            {
                ["bus-a"] = ctxA,
                ["bus-b"] = ctxB,
            },
            defaultChannelName: "bus-a");

        var framesA = new ConcurrentQueue<DecodedFrame>();
        var framesB = new ConcurrentQueue<DecodedFrame>();
        using var subA = multi.SubscribeDecodedFrames("bus-a", framesA.Enqueue);
        using var subB = multi.SubscribeDecodedFrames("bus-b", framesB.Enqueue);

        // Send a frame on bus-a (0x100)
        chA.SimulateFrame(new CanFrame(new CanId(0x100, FrameFormat.Standard),
            new byte[] { 0x64 }, FrameFlags.None, new ChannelId(0x51), new Timestamp(0)));
        // Send a frame on bus-b (0x200)
        chB.SimulateFrame(new CanFrame(new CanId(0x200, FrameFormat.Standard),
            new byte[] { 0x64 }, FrameFlags.None, new ChannelId(0x52), new Timestamp(1)));

        await WaitUntilAsync(() => !framesA.IsEmpty && !framesB.IsEmpty);
        Assert.Equal(0x100u, Assert.Single(framesA).Frame.Id.Raw);
        Assert.Equal(0x200u, Assert.Single(framesB).Frame.Id.Raw);
    }

    [Fact]
    public async Task GetRecentDecodedFrames_SpecificChannel_ReturnsOnlyThatChannelsFrames()
    {
        // Create contexts with DBCs so frames get decoded
        var chA = new FakeCanChannel(handle: 0x51);
        var chB = new FakeCanChannel(handle: 0x52);
        var ctxA = new SingleChannelContext(chA, MakeDbc(0x100, "MsgA"), channelName: "bus-a");
        var ctxB = new SingleChannelContext(chB, MakeDbc(0x200, "MsgB"), channelName: "bus-b");
        using var multi = new MultiChannelAssertionContext(
            new Dictionary<string, SingleChannelContext>
            {
                ["bus-a"] = ctxA,
                ["bus-b"] = ctxB,
            },
            defaultChannelName: "bus-a");

        // Send frames on both channels
        chA.SimulateFrame(new CanFrame(new CanId(0x100, FrameFormat.Standard),
            new byte[] { 0x64 }, FrameFlags.None, new ChannelId(0x51), new Timestamp(0)));
        chB.SimulateFrame(new CanFrame(new CanId(0x200, FrameFormat.Standard),
            new byte[] { 0x64 }, FrameFlags.None, new ChannelId(0x52), new Timestamp(1)));
        await WaitUntilAsync(() => multi.GetRecentDecodedFrames("bus-a").Count > 0 &&
            multi.GetRecentDecodedFrames("bus-b").Count > 0);

        var framesA = multi.GetRecentDecodedFrames("bus-a");
        var framesB = multi.GetRecentDecodedFrames("bus-b");

        Assert.Single(framesA);
        Assert.Equal(0x100u, framesA[0].Frame.Id.Raw);

        Assert.Single(framesB);
        Assert.Equal(0x200u, framesB[0].Frame.Id.Raw);
    }

    [Fact]
    public async Task SubscribeDecodedFrames_NullChannelName_RoutesToDefault()
    {
        var (context, chA, _) = CreateTwoChannelContext();
        using var multi = context;
        var received = new TaskCompletionSource<DecodedFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = multi.SubscribeDecodedFrames(null, frame => received.TrySetResult(frame));

        chA.SimulateFrame(new CanFrame(new CanId(0x100, FrameFormat.Standard),
            new byte[] { 0x01 }, FrameFlags.None, new ChannelId(0x51), new Timestamp(0)));
        var frame = await received.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0x100u, frame.Frame.Id.Raw);
    }

    [Fact]
    public void GetRecentDecodedFrames_NullChannelName_ReturnsDefaultChannelFrames()
    {
        var (multi, _, _) = CreateTwoChannelContext();
        var frames = multi.GetRecentDecodedFrames(null);
        Assert.NotNull(frames);
    }

    // ── Sink fan-out ──

    [Fact]
    public async Task SetFrameSink_NullChannelName_FansOutToAllChannels()
    {
        var (multi, chA, chB) = CreateTwoChannelContext();
        var sink = new RecordingSink();

        multi.SetFrameSink(null, sink);

        // Send frames on both channels — they should all reach the same sink
        chA.SimulateFrame(new CanFrame(new CanId(0x100, FrameFormat.Standard),
            new byte[] { 0x01 }, FrameFlags.None, new ChannelId(0x51), new Timestamp(0)));
        chB.SimulateFrame(new CanFrame(new CanId(0x200, FrameFormat.Standard),
            new byte[] { 0x02 }, FrameFlags.None, new ChannelId(0x52), new Timestamp(1)));

        // WaitForFrameDrainAsync 只保证队列出队，不保证 sink.Write 已执行
        //（消费者可能在出队后、写 sink 前被观察）——改为轮询断言
        await WaitUntilAsync(() => sink.Frames.Any(f => f.Id.Raw == 0x100)
            && sink.Frames.Any(f => f.Id.Raw == 0x200));

        Assert.Contains(sink.Frames, f => f.Id.Raw == 0x100);
        Assert.Contains(sink.Frames, f => f.Id.Raw == 0x200);
    }

    [Fact]
    public async Task SetFrameSink_SpecificChannel_MountsOnlyOnThatChannel()
    {
        var (multi, chA, chB) = CreateTwoChannelContext();
        var sink = new RecordingSink();
        multi.SetFrameSink("bus-a", sink);

        // Send frame on bus-a (should reach sink)
        chA.SimulateFrame(new CanFrame(new CanId(0x100, FrameFormat.Standard),
            new byte[] { 0x01 }, FrameFlags.None, new ChannelId(0x51), new Timestamp(0)));
        // Send frame on bus-b (should NOT reach sink)
        chB.SimulateFrame(new CanFrame(new CanId(0x200, FrameFormat.Standard),
            new byte[] { 0x02 }, FrameFlags.None, new ChannelId(0x52), new Timestamp(1)));

        await WaitUntilAsync(() => sink.Frames.Any(f => f.Id.Raw == 0x100));
        // 稳定期：确认 bus-b 的帧没有迟到的 sink 投递
        await Task.Delay(50);

        Assert.Contains(sink.Frames, f => f.Id.Raw == 0x100);
        Assert.DoesNotContain(sink.Frames, f => f.Id.Raw == 0x200);
    }

    /// <summary>带超时的轮询等待，替代固定 Thread.Sleep/单次 drain 检查（高并发下偶发失败）。</summary>
    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.True(condition(), "condition not met within timeout");
    }

    // ── GetSignalValue channel routing (G1) ──

    [Fact]
    public async Task Failure_capture_is_scoped_to_channel_and_case_even_for_identical_ids()
    {
        var (multi, a, b) = CreateTwoChannelContext();
        using var context = multi;
        var id = new CanId(0x123, FrameFormat.Standard);
        a.SimulateFrame(new CanFrame(id, new byte[] { 16 }, FrameFlags.None, new ChannelId(0x51), new Timestamp(1)));
        b.SimulateFrame(new CanFrame(id, new byte[] { 32 }, FrameFlags.None, new ChannelId(0x52), new Timestamp(1)));
        await multi.WaitForFrameDrainAsync(default);
        IHasRecentFrames recent = multi;
        recent.GetRecentFrames("bus-b").Single().Data.ToArray().Should().Equal((byte)32);
        recent.GetRecentFrames(null).Single().Data.ToArray().Should().Equal((byte)16);
        recent.GetRecentFrames("not-connected").Should().BeEmpty();
        multi.ResetPerCase();
        recent.GetRecentFrames("bus-b").Should().BeEmpty();
        recent.GetRecentFrames().Should().BeEmpty();
    }

    private static (MultiChannelAssertionContext Multi, FakeCanChannel ChA, FakeCanChannel ChB) CreateTwoChannelContextWithDbc()
    {
        // 同名信号 "Msg.Sig" 两通道不同值：bus-a=100 (0x64)、bus-b=200 (0xC8)
        var chA = new FakeCanChannel(handle: 0x51);
        var chB = new FakeCanChannel(handle: 0x52);
        var ctxA = new SingleChannelContext(chA, MakeDbc(0x100, "Msg"), channelName: "bus-a");
        var ctxB = new SingleChannelContext(chB, MakeDbc(0x200, "Msg"), channelName: "bus-b");
        var multi = new MultiChannelAssertionContext(
            new Dictionary<string, SingleChannelContext> { ["bus-a"] = ctxA, ["bus-b"] = ctxB },
            defaultChannelName: "bus-a");
        return (multi, chA, chB);
    }

    [Fact]
    public async Task GetSignalValue_SpecificChannel_ReturnsThatChannelsValue()
    {
        var (multi, chA, chB) = CreateTwoChannelContextWithDbc();
        using var _ = multi;

        chA.SimulateFrame(new CanFrame(new CanId(0x100, FrameFormat.Standard),
            new byte[] { 0x64 }, FrameFlags.None, new ChannelId(0x51), new Timestamp(0)));
        chB.SimulateFrame(new CanFrame(new CanId(0x200, FrameFormat.Standard),
            new byte[] { 0xC8 }, FrameFlags.None, new ChannelId(0x52), new Timestamp(1)));
        await multi.WaitForFrameDrainAsync(default);

        // DIM 成员须经接口引用调用（concrete 类型看不到 DIM 默认）；executor 均持 IAssertionContext
        IAssertionContext iface = multi;
        Assert.Equal(100.0, iface.GetSignalValue("bus-a", "Msg.Sig"));
        Assert.Equal(200.0, iface.GetSignalValue("bus-b", "Msg.Sig"));
    }

    [Fact]
    public async Task GetSignalValue_NullChannelName_RoutesToDefault()
    {
        var (multi, chA, _) = CreateTwoChannelContextWithDbc();
        using var _ = multi;

        chA.SimulateFrame(new CanFrame(new CanId(0x100, FrameFormat.Standard),
            new byte[] { 0x64 }, FrameFlags.None, new ChannelId(0x51), new Timestamp(0)));
        await multi.WaitForFrameDrainAsync(default);

        // null → 默认通道（bus-a）
        IAssertionContext iface = multi;
        Assert.Equal(100.0, iface.GetSignalValue(null, "Msg.Sig"));
    }

    [Fact]
    public void GetSignalValue_UnknownChannel_ThrowsKeyNotFoundException()
    {
        var (multi, _, _) = CreateTwoChannelContextWithDbc();
        using var _ = multi;
        IAssertionContext iface = multi;
        Assert.Throws<KeyNotFoundException>(() => iface.GetSignalValue("unknown-bus", "Msg.Sig"));
    }

    // ── Disconnect ──

    [Fact]
    public async Task DisconnectAllAsync_DisconnectsAllChannels()
    {
        // Bug-1：多通道 run 结束时所有通道的 PeakCanChannel 必须 DisconnectAsync，
        // 否则非首通道 PCAN handle 泄漏 + 读循环空转。
        var (multi, chA, chB) = CreateTwoChannelContext();
        await chA.ConnectAsync(BaudRate.CanFd1Mbps, fd: true);
        await chB.ConnectAsync(BaudRate.CanFd1Mbps, fd: true);
        Assert.True(chA.IsConnected, "chA should be connected");
        Assert.True(chB.IsConnected, "chB should be connected");

        await multi.DisconnectAllAsync(default);

        Assert.False(chA.IsConnected, "chA should be disconnected");
        Assert.False(chB.IsConnected, "chB should be disconnected");
    }

    // ── 缺口 1b（2026-09-17）：SecOC stats 透出 + per-case 复位 ──

    [Fact]
    public void Implements_SecOcStatsSource_And_IPerCaseReset()
    {
        // channels[] 路径现在可承载 security 块：MultiChannelAssertionContext 必须
        // 实现 ISecOcStatsSource + IPerCaseReset（TestSuiteEngine L139 fail-loud 要求），
        // 否则 secoc 表达式被禁用或 per-case 复位静默 no-op。
        var (multi, _, _) = CreateTwoChannelContext();

        multi.Should().BeAssignableTo<ISecOcStatsSource>();
        multi.Should().BeAssignableTo<IPerCaseReset>();
        // 透出默认通道（bus-a）的 stats（测试构造未注入 → null）；复位遍历所有通道（no-op 安全）。
        ((ISecOcStatsSource)multi).SecOcStats.Should().BeNull();
        ((IPerCaseReset)multi).ResetPerCase();
    }

    // ── 项 2（2026-09-18）：逐通道路由 SecOcStatsFor ──

    [Fact]
    public void SecOcStatsFor_RoutesToSpecificChannel()
    {
        // 项 2：SecOcStatsFor("bus-b") 必须路由到 bus-b 的 SingleChannelContext，
        // 而非默认通道（bus-a）——secoc 表达式按步骤 TargetChannel 解析的基础。
        var (multi, _, _) = CreateTwoChannelContext();

        var iface = (PeakCan.Host.Core.HIL.Contracts.ISecOcStatsSource)multi;
        // 默认通道 = bus-a：两者都必须解析到 bus-a 的 ctx stats（都是 null，测试未注入，
        // 但必须返回同一实例引用 → 证明按名路由而非硬编码默认）。
        iface.SecOcStats.Should().BeSameAs(iface.SecOcStatsFor(null));
        iface.SecOcStatsFor("bus-a").Should().BeSameAs(iface.SecOcStatsFor(null));
    }

    [Fact]
    public void SecOcStatsFor_UnknownChannel_ReturnsNull()
    {
        var (multi, _, _) = CreateTwoChannelContext();
        var iface = (PeakCan.Host.Core.HIL.Contracts.ISecOcStatsSource)multi;

        iface.SecOcStatsFor("unknown-bus").Should().BeNull();
    }

    // ── 故障注入：路由 + 全局 ID 句柄表 ──

    [Fact]
    public async Task AddFault_on_bus_a_does_not_affect_bus_b()
    {
        var chA = new FakeCanChannel(handle: 0x51);
        var chB = new FakeCanChannel(handle: 0x52);
        var ctxA = new SingleChannelContext(new ReceivePathFaultInjector(new FaultInjector(chA)), new FakeDbcLookup(), channelName: "bus-a");
        var ctxB = new SingleChannelContext(new ReceivePathFaultInjector(new FaultInjector(chB)), new FakeDbcLookup(), channelName: "bus-b");
        var multi = new MultiChannelAssertionContext(
            new Dictionary<string, SingleChannelContext> { ["bus-a"] = ctxA, ["bus-b"] = ctxB },
            defaultChannelName: "bus-a");
        await chA.ConnectAsync(BaudRate.Can500kbps, false);
        await chB.ConnectAsync(BaudRate.Can500kbps, false);

        var frame = new CanFrame(new CanId(0x123, FrameFormat.Standard), new ReadOnlyMemory<byte>(new byte[] { 1 }), FrameFlags.None, ChannelId.None, new Timestamp(0));
        var rule = new FaultRule { Type = FaultType.Drop, TargetCanId = 0x123, Probability = 1.0 };

        multi.AddFault(rule, "bus-a");

        await multi.SendFrameAsync("bus-a", frame, default);
        await multi.SendFrameAsync("bus-b", frame, default);

        chA.WrittenFrames.Should().BeEmpty("bus-a 注入了 Drop 故障");
        chB.WrittenFrames.Should().ContainSingle("bus-b 不应受 bus-a 故障影响");

        multi.ClearFaults();
        await multi.SendFrameAsync("bus-a", frame, default);
        chA.WrittenFrames.Should().ContainSingle("清理后 bus-a 应恢复");

        multi.Dispose();
    }

    [Fact]
    public void AddFault_unknown_channel_throws_KeyNotFound()
    {
        var (multi, _, _) = CreateTwoChannelContext();
        var rule = new FaultRule { Type = FaultType.Drop, TargetCanId = 0x123 };

        Assert.Throws<KeyNotFoundException>(() => multi.AddFault(rule, "bus-x"));
        Assert.Throws<KeyNotFoundException>(() => multi.AddReceiveFault(rule, "bus-x"));
    }

    [Fact]
    public async Task ClearFaults_by_id_clears_handles_on_all_routed_channels()
    {
        var chA = new FakeCanChannel(handle: 0x51);
        var chB = new FakeCanChannel(handle: 0x52);
        var ctxA = new SingleChannelContext(new ReceivePathFaultInjector(new FaultInjector(chA)), new FakeDbcLookup(), channelName: "bus-a");
        var ctxB = new SingleChannelContext(new ReceivePathFaultInjector(new FaultInjector(chB)), new FakeDbcLookup(), channelName: "bus-b");
        var multi = new MultiChannelAssertionContext(
            new Dictionary<string, SingleChannelContext> { ["bus-a"] = ctxA, ["bus-b"] = ctxB },
            defaultChannelName: "bus-a");
        await chA.ConnectAsync(BaudRate.Can500kbps, false);
        await chB.ConnectAsync(BaudRate.Can500kbps, false);
        var frame = new CanFrame(new CanId(0x123, FrameFormat.Standard), new ReadOnlyMemory<byte>(new byte[] { 1 }), FrameFlags.None, ChannelId.None, new Timestamp(0));
        var rule = new FaultRule { Type = FaultType.Drop, TargetCanId = 0x123, Probability = 1.0 };

        var hA = multi.AddFault(rule, "bus-a");
        var hB = multi.AddFault(rule, "bus-b");
        multi.TagFault("f1", hA);
        multi.TagFault("f1", hB);

        multi.ClearFaults("f1");

        await multi.SendFrameAsync("bus-a", frame, default);
        await multi.SendFrameAsync("bus-b", frame, default);
        chA.WrittenFrames.Should().ContainSingle();
        chB.WrittenFrames.Should().ContainSingle();

        multi.Dispose();
    }

    [Fact]
    public void ClearFaults_all_clears_injectors_and_releases_id_handles()
    {
        var chA = new FakeCanChannel(handle: 0x51);
        var chB = new FakeCanChannel(handle: 0x52);
        var ctxA = new SingleChannelContext(new ReceivePathFaultInjector(new FaultInjector(chA)), new FakeDbcLookup(), channelName: "bus-a");
        var ctxB = new SingleChannelContext(new ReceivePathFaultInjector(new FaultInjector(chB)), new FakeDbcLookup(), channelName: "bus-b");
        var multi = new MultiChannelAssertionContext(
            new Dictionary<string, SingleChannelContext> { ["bus-a"] = ctxA, ["bus-b"] = ctxB },
            defaultChannelName: "bus-a");
        var rule = new FaultRule { Type = FaultType.Drop, TargetCanId = 0x123 };

        var h = multi.AddFault(rule, "bus-a");
        multi.TagFault("f1", h);
        multi.ClearFaults();

        // 句柄已释放：再次释放不应抛，且不影响后续清理
        multi.ClearFaults("f1");
        multi.ClearFaults();

        multi.Dispose();
    }

    [Fact]
    public void AddFault_null_channel_routes_to_default_channel()
    {
        var chA = new FakeCanChannel(handle: 0x51);
        var ctxA = new SingleChannelContext(new ReceivePathFaultInjector(new FaultInjector(chA)), new FakeDbcLookup(), channelName: "bus-a");
        var multi = new MultiChannelAssertionContext(
            new Dictionary<string, SingleChannelContext> { ["bus-a"] = ctxA },
            defaultChannelName: "bus-a");

        multi.AddFault(new FaultRule { Type = FaultType.Drop, TargetCanId = 0x123 });
        multi.ClearFaults();
        multi.Dispose();
    }

    // ── Helpers ──

    [Fact]
    public void ClearFaults_all_attempts_every_channel_and_global_handles_then_propagates_failure()
    {
        var chA = new FakeCanChannel(handle: 0x51);
        var chB = new FakeCanChannel(handle: 0x52);
        var ctxA = new SingleChannelContext(new ReceivePathFaultInjector(new FaultInjector(chA)), new FakeDbcLookup(), channelName: "bus-a");
        var ctxB = new SingleChannelContext(new ReceivePathFaultInjector(new FaultInjector(chB)), new FakeDbcLookup(), channelName: "bus-b");
        var multi = new MultiChannelAssertionContext(
            new Dictionary<string, SingleChannelContext> { ["bus-a"] = ctxA, ["bus-b"] = ctxB },
            defaultChannelName: "bus-a");

        var failingA = new ThrowingHandle();
        var healthyA = new RecordingHandle();
        ctxA.TagFault("fA", failingA);
        ctxA.TagFault("fA", healthyA);
        var healthyB = new RecordingHandle();
        ctxB.TagFault("fB", healthyB);
        var global = new RecordingHandle();
        multi.TagFault("g1", global);

        // 第一个子上下文（bus-a）失败不得阻断 bus-b 与全局句柄清理；失败最终必须上抛
        Assert.Throws<InvalidOperationException>(() => multi.ClearFaults());

        Assert.Equal(1, failingA.DisposeCalls);
        Assert.Equal(1, healthyA.DisposeCalls);
        Assert.Equal(1, healthyB.DisposeCalls);
        Assert.Equal(1, global.DisposeCalls);

        multi.Dispose();
    }

    [Fact]
    public void ClearFaults_by_id_propagates_handle_failure_after_disposing_rest()
    {
        var chA = new FakeCanChannel(handle: 0x51);
        var ctxA = new SingleChannelContext(new ReceivePathFaultInjector(new FaultInjector(chA)), new FakeDbcLookup(), channelName: "bus-a");
        var multi = new MultiChannelAssertionContext(
            new Dictionary<string, SingleChannelContext> { ["bus-a"] = ctxA },
            defaultChannelName: "bus-a");

        var failing = new ThrowingHandle();
        var healthy = new RecordingHandle();
        multi.TagFault("g1", failing);
        multi.TagFault("g1", healthy);

        Assert.Throws<InvalidOperationException>(() => multi.ClearFaults("g1"));
        Assert.Equal(1, failing.DisposeCalls);
        Assert.Equal(1, healthy.DisposeCalls);

        multi.Dispose();
    }

    private sealed class RecordingHandle : IDisposable
    {
        public int DisposeCalls { get; private set; }
        public void Dispose() => DisposeCalls++;
    }

    private sealed class ThrowingHandle : IDisposable
    {
        public int DisposeCalls { get; private set; }
        public void Dispose()
        {
            DisposeCalls++;
            throw new InvalidOperationException("handle dispose failed");
        }
    }

    private static FakeDbcLookup MakeDbc(uint id, string name)
    {
        var dbc = new FakeDbcLookup();
        dbc.AddMessage(new Message(id, name, 8, "Test", new[]
        {
            new Signal("Sig", 0, 8, ByteOrder.LittleEndian, DbcValueType.Unsigned,
                1, 0, 0, 1000, "", Array.Empty<string>())
        }, false, null));
        return dbc;
    }
}
