using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Trace;

/// <summary>
/// 2c 扇出契约（子 spec §3.2）：一条采集流分发给全部实例，单个实例失败不中断其余。
/// </summary>
public sealed class TraceInstanceHubTests
{
    private static CanFrame Frame(uint id)
        => new(new CanId(id, FrameFormat.Standard), new byte[] { 0x01 },
               FrameFlags.None, new ChannelId(0x51),
               Timestamp.FromMicroseconds(1_000_000UL));

    /// <summary>测试替身：只记 AppendBatchAsync 收到的批次，并可选抛异常。</summary>
    private sealed class RecordingSink : ITraceFrameSink
    {
        public List<IReadOnlyList<CanFrame>> Batches { get; } = new();
        public bool Throw { get; init; }

        public Task AppendBatchAsync(IReadOnlyList<CanFrame> frames)
        {
            if (Throw) throw new InvalidOperationException("boom");
            Batches.Add(frames);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Two_Sinks_Receive_The_Same_Batch()
    {
        var a = new RecordingSink();
        var b = new RecordingSink();
        var hub = new TraceInstanceHub(NullLogger<TraceInstanceHub>.Instance);
        hub.RegisterSink(a);
        hub.RegisterSink(b);

        await hub.AppendBatchAsync(new[] { Frame(0x100), Frame(0x200) });

        a.Batches.Should().ContainSingle().Which.Should().HaveCount(2);
        b.Batches.Should().ContainSingle().Which.Should().HaveCount(2);
    }

    [Fact]
    public async Task One_Sink_Throwing_Does_Not_Stop_The_Others()
    {
        var bad = new RecordingSink { Throw = true };
        var good = new RecordingSink();
        var hub = new TraceInstanceHub(NullLogger<TraceInstanceHub>.Instance);
        hub.RegisterSink(bad);
        hub.RegisterSink(good);

        var act = async () => await hub.AppendBatchAsync(new[] { Frame(0x100) });

        await act.Should().NotThrowAsync("单个实例故障不得中断采集");
        good.Batches.Should().ContainSingle("坏实例之后的实例仍必须收到批次");
    }

    [Fact]
    public void Unregister_Stops_Delivery_To_That_Instance()
    {
        var hub = new TraceInstanceHub(NullLogger<TraceInstanceHub>.Instance);
        var vm = new TraceViewModel();
        hub.Register(vm);

        hub.Unregister(vm);

        hub.Instances.Should().BeEmpty();
    }

    [Fact]
    public void Register_Wires_The_Global_Decoded_Flush()
    {
        var flushes = 0;
        var hub = new TraceInstanceHub(NullLogger<TraceInstanceHub>.Instance);
        hub.SetDecodedFlush(() => flushes++);

        var vm = new TraceViewModel();
        hub.Register(vm);
        vm.FlushDecodedBeforeExport!.Invoke();

        flushes.Should().Be(1, "导出前的 flush 是全局的（§3.2 方案 B）");
    }
}
