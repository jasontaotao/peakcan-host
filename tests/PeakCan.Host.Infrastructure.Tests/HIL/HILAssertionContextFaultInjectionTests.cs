using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL.Contracts;
using PeakCan.Host.Infrastructure.CanChannels;
using PeakCan.Host.Infrastructure.Channel;
using PeakCan.Host.Infrastructure.HIL;
using PeakCan.Host.Infrastructure.Tests.HIL.Environment;

namespace PeakCan.Host.Infrastructure.Tests.HIL;

public class HILAssertionContextFaultInjectionTests
{
    [Fact]
    public async Task SendFrameAsync_goes_through_FaultInjector_when_enabled()
    {
        var channel = new VirtualChannel();
        // Spec §5-D1: the chain is composed at the assembly point, not by the context.
        var composed = new ReceivePathFaultInjector(new FaultInjector(channel));
        var ctx = new HILAssertionContext(composed, new FakeDbcLookup());

        // Add a Drop fault for CAN ID 0x123
        ctx.AddFault(new FaultRule { Type = FaultType.Drop, TargetCanId = 0x123 });

        var received = new SentList();
        channel.FrameReceived += f => received.Add(f);

        await channel.ConnectAsync(BaudRate.Can500kbps, false);

        var frame = new CanFrame(new CanId(0x123, FrameFormat.Standard), new ReadOnlyMemory<byte>(new byte[] { 1 }), FrameFlags.None, ChannelId.None, new Timestamp(0));
        var result = await ctx.SendFrameAsync(frame);

        Assert.True(result.IsSuccess);
        await Task.Delay(100);
        Assert.Empty(received); // Frame was dropped by FaultInjector

        await channel.DisposeAsync();
    }

    [Fact]
    public async Task SendFrameAsync_bypasses_FaultInjector_when_disabled()
    {
        var channel = new VirtualChannel();
        var ctx = new HILAssertionContext(channel, new FakeDbcLookup());

        var received = new SentList();
        channel.FrameReceived += f => received.Add(f);

        await channel.ConnectAsync(BaudRate.Can500kbps, false);

        var frame = new CanFrame(new CanId(0x123, FrameFormat.Standard), new ReadOnlyMemory<byte>(new byte[] { 1 }), FrameFlags.None, ChannelId.None, new Timestamp(0));
        var result = await ctx.SendFrameAsync(frame);

        Assert.True(result.IsSuccess);
        await Task.Delay(100);
        Assert.Single(received); // Frame passed through

        await channel.DisposeAsync();
    }

    [Fact]
    public void SingleChannelContext_AddAndClearFaults_OnComposedChain()
    {
        var channel = new VirtualChannel();
        var composed = new ReceivePathFaultInjector(new FaultInjector(channel));
        var ctx = new SingleChannelContext(composed, new FakeDbcLookup(), channelName: "bus-a");

        var tx = ctx.AddFault(new FaultRule { Type = FaultType.Drop, TargetCanId = 0x123 });
        var rx = ctx.AddReceiveFault(new FaultRule { Type = FaultType.Drop, TargetCanId = 0x456 });
        ctx.TagFault("f1", tx);
        ctx.TagFault("f1", rx);

        ctx.ClearFaults("f1");
        // 重复清理应幂等
        ctx.ClearFaults("f1");
        ctx.ClearFaults();

        ctx.Dispose();
    }

    [Fact]
    public void SingleChannelContext_rejects_non_empty_channelName()
    {
        var channel = new VirtualChannel();
        var composed = new ReceivePathFaultInjector(new FaultInjector(channel));
        var ctx = new SingleChannelContext(composed, new FakeDbcLookup(), channelName: "bus-a");
        var rule = new FaultRule { Type = FaultType.Drop, TargetCanId = 0x123 };

        Assert.Throws<ArgumentException>(() => ctx.AddFault(rule, "bus-b"));
        Assert.Throws<ArgumentException>(() => ctx.AddFault(rule, "bus-a"));
        Assert.Throws<ArgumentException>(() => ctx.AddReceiveFault(rule, "bus-b"));
        // null/空 允许
        ctx.AddFault(rule, null).Dispose();
        ctx.AddFault(rule, "").Dispose();

        ctx.Dispose();
    }

    [Fact]
    public void SingleChannelContext_AddFault_throws_when_injector_missing()
    {
        var channel = new VirtualChannel();
        var ctx = new SingleChannelContext(channel, new FakeDbcLookup());

        var tx = Assert.Throws<InvalidOperationException>(() => ctx.AddFault(new FaultRule { Type = FaultType.Drop }));
        var rx = Assert.Throws<InvalidOperationException>(() => ctx.AddReceiveFault(new FaultRule { Type = FaultType.Drop }));
        Assert.Contains("FaultInjector", tx.Message);
        Assert.Contains("ReceivePathFaultInjector", rx.Message);
        // 缺失注入器时 ClearFaults 不得抛
        ctx.ClearFaults();

        ctx.Dispose();
    }

    [Fact]
    public async Task SingleChannelContext_ClearFaults_removes_rule_from_injector()
    {
        var channel = new VirtualChannel();
        var composed = new ReceivePathFaultInjector(new FaultInjector(channel));
        var ctx = new SingleChannelContext(composed, new FakeDbcLookup());
        ctx.AddFault(new FaultRule { Type = FaultType.Drop, TargetCanId = 0x123, Probability = 1.0 });

        await channel.ConnectAsync(BaudRate.Can500kbps, false);
        var received = new SentList();
        channel.FrameReceived += f => received.Add(f);

        var frame = new CanFrame(new CanId(0x123, FrameFormat.Standard), new ReadOnlyMemory<byte>(new byte[] { 1 }), FrameFlags.None, ChannelId.None, new Timestamp(0));
        await ctx.SendFrameAsync(frame);
        await Task.Delay(100);
        Assert.Empty(received);

        ctx.ClearFaults();
        await ctx.SendFrameAsync(frame);
        await Task.Delay(100);
        Assert.Single(received);

        ctx.Dispose();
        await channel.DisposeAsync();
    }

    /// <summary>Minimal IDbcLookup stub for testing.</summary>
    private sealed class FakeDbcLookup : IDbcLookup
    {
        public PeakCan.HIL.Core.Dbc.Message? FindMessage(uint canId) => null;
        public IEnumerable<PeakCan.HIL.Core.Dbc.Message> GetAllMessages() =>
            Array.Empty<PeakCan.HIL.Core.Dbc.Message>();
    }

    [Fact]
    public void SingleChannelContext_ClearFaults_propagates_handle_dispose_failure_after_disposing_rest()
    {
        var channel = new VirtualChannel();
        var composed = new ReceivePathFaultInjector(new FaultInjector(channel));
        var ctx = new SingleChannelContext(composed, new FakeDbcLookup(), channelName: "bus-a");

        var throwing = new RecordingHandle(throwOnDispose: true);
        var healthy = new RecordingHandle(throwOnDispose: false);
        ctx.TagFault("f1", throwing);
        ctx.TagFault("f1", healthy);
        var other = new RecordingHandle(throwOnDispose: false);
        ctx.TagFault("f2", other);

        // 指定 ID：失败必须上抛，且同 ID 其余句柄仍被释放
        var ex = Assert.Throws<InvalidOperationException>(() => ctx.ClearFaults("f1"));
        Assert.Equal("handle dispose failed", ex.Message);
        Assert.Equal(1, throwing.DisposeCalls);
        Assert.Equal(1, healthy.DisposeCalls);
        Assert.Equal(0, other.DisposeCalls);

        // 全量清理：同样上抛，且其他 ID 的句柄仍被释放
        var otherThrowing = new RecordingHandle(throwOnDispose: true);
        ctx.TagFault("f3", otherThrowing);
        Assert.Throws<InvalidOperationException>(() => ctx.ClearFaults());
        Assert.Equal(1, other.DisposeCalls);
        Assert.Equal(1, otherThrowing.DisposeCalls);

        ctx.Dispose();
    }

    [Fact]
    public void HILAssertionContext_ClearFaults_propagates_handle_dispose_failure_after_disposing_rest()
    {
        var channel = new VirtualChannel();
        var composed = new ReceivePathFaultInjector(new FaultInjector(channel));
        var ctx = new HILAssertionContext(composed, new FakeDbcLookup());

        var throwing = new RecordingHandle(throwOnDispose: true);
        var healthy = new RecordingHandle(throwOnDispose: false);
        ctx.TagFault("f1", throwing);
        ctx.TagFault("f1", healthy);

        Assert.Throws<InvalidOperationException>(() => ctx.ClearFaults("f1"));
        Assert.Equal(1, throwing.DisposeCalls);
        Assert.Equal(1, healthy.DisposeCalls);

        ctx.Dispose();
    }

    private sealed class RecordingHandle : IDisposable
    {
        private readonly bool _throwOnDispose;
        public int DisposeCalls { get; private set; }
        public RecordingHandle(bool throwOnDispose) => _throwOnDispose = throwOnDispose;

        public void Dispose()
        {
            DisposeCalls++;
            if (_throwOnDispose) throw new InvalidOperationException("handle dispose failed");
        }
    }
}
