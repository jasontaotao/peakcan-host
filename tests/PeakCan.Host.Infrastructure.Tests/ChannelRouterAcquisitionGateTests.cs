using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.Core;
using PeakCan.Host.Infrastructure.Channel;
using Xunit;

namespace PeakCan.Host.Infrastructure.Tests;

/// <summary>
/// 采集门：门关时测量类 sink 不再收帧，诊断类继续；两个服务层读数可证明分发确实停了。
/// </summary>
public class ChannelRouterAcquisitionGateTests
{
    private sealed class MeasurementFake : IMeasurementSink
    {
        public int Count;
        public void OnFrame(CanFrame f) => Count++;
        public void OnError(Exception ex) { }
    }

    private sealed class DiagnosticFake
    {
        public int Count;
        public void OnFrame(CanFrame f) => Count++;
        public void OnError(Exception ex) { }
    }

    /// <summary>诊断类 sink 的 IFrameSink 包装（不实现 IMeasurementSink）。</summary>
    private sealed class DiagnosticSink : IFrameSink
    {
        private readonly DiagnosticFake _inner;
        public DiagnosticSink(DiagnosticFake inner) => _inner = inner;
        public void OnFrame(CanFrame f) => _inner.OnFrame(f);
        public void OnError(Exception ex) => _inner.OnError(ex);
    }

    private sealed class MeasurementSink : IFrameSink, IMeasurementSink
    {
        private readonly MeasurementFake _inner;
        public MeasurementSink(MeasurementFake inner) => _inner = inner;
        public void OnFrame(CanFrame f) => _inner.OnFrame(f);
        public void OnError(Exception ex) => _inner.OnError(ex);
    }

    private sealed class FakeChannel : ICanChannel
    {
        // 照抄 ChannelRouterTests.FakeChannel 的形状：Id 用 ChannelId.None。
        // 不要自创 `new ChannelId(1)`——该类型没有公开的 int 构造器。
        public ChannelId Id => ChannelId.None;
        public bool IsConnected => true;
        public event Action<CanFrame>? FrameReceived;
        // 与 ChannelRouterTests.FakeChannel 一致：接口要求该事件存在，
        // 但本测试不触发读循环错误，故显式关闭 CS0067（仓库开启 TreatWarningsAsErrors）。
#pragma warning disable CS0067
        public event Action<ReadLoopError>? ReadLoopError;
#pragma warning restore CS0067
        public Task<Result<Unit>> ConnectAsync(BaudRate baud, bool fd, CancellationToken ct = default)
            => Task.FromResult(Result<Unit>.Ok(default));
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask<Result<Unit>> WriteAsync(CanFrame frame, CancellationToken ct = default)
            => ValueTask.FromResult(Result<Unit>.Ok(default));
        public void Raise(CanFrame f) => FrameReceived?.Invoke(f);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static CanFrame Frame() =>
        new(new CanId(0x100, FrameFormat.Standard), new byte[] { 0x01 }, FrameFlags.None, ChannelId.None, default);

    [Fact]
    public void Closed_Gate_Stops_Measurement_Sinks_But_Not_Diagnostic_Sinks()
    {
        var ch = new FakeChannel();
        var measurement = new MeasurementFake();
        var diagnostic = new DiagnosticFake();
        var router = new ChannelRouter();
        router.RegisterChannel(ch);
        router.AttachSink(new MeasurementSink(measurement));
        router.AttachSink(new DiagnosticSink(diagnostic));

        router.CloseAcquisition();
        ch.Raise(Frame());

        measurement.Count.Should().Be(0, "门关后测量类 sink 不得再收到帧——这就是「停止采集」的本体");
        diagnostic.Count.Should().Be(1, "诊断类（ISO-TP / 记录 / 脚本）必须继续，否则 Stop 会打断正在进行的刷写");
    }

    [Fact]
    public void Open_Gate_Delivers_To_Every_Sink()
    {
        var ch = new FakeChannel();
        var measurement = new MeasurementFake();
        var diagnostic = new DiagnosticFake();
        var router = new ChannelRouter();
        router.RegisterChannel(ch);
        router.AttachSink(new MeasurementSink(measurement));
        router.AttachSink(new DiagnosticSink(diagnostic));

        ch.Raise(Frame());

        measurement.Count.Should().Be(1);
        diagnostic.Count.Should().Be(1);
    }

    [Fact]
    public void Counters_Prove_Delivery_And_Drop()
    {
        var ch = new FakeChannel();
        var router = new ChannelRouter();
        router.RegisterChannel(ch);
        router.AttachSink(new MeasurementSink(new MeasurementFake()));

        ch.Raise(Frame());
        ch.Raise(Frame());
        router.DeliveredWhileOpen.Should().Be(2);
        router.DroppedWhileClosed.Should().Be(0);

        router.CloseAcquisition();
        ch.Raise(Frame());
        ch.Raise(Frame());
        ch.Raise(Frame());

        router.DeliveredWhileOpen.Should().Be(2, "门关后不得再计投递");
        router.DroppedWhileClosed.Should().Be(3, "门关时按帧计一次丢弃，不按 sink 计");
    }

    [Fact]
    public void Gate_Is_Open_By_Default()
    {
        new ChannelRouter().IsAcquisitionOpen.Should().BeTrue(
            "宿主启动即开始采集是既有行为；采集门默认必须是开的，否则升级即静默断流");
    }

    [Fact]
    public void Open_And_Close_Are_Idempotent_And_Raise_Change_Event()
    {
        var router = new ChannelRouter();
        var raised = 0;
        router.AcquisitionGateChanged += () => raised++;

        router.OpenAcquisition();   // 门默认已开 → 空操作，不通知
        router.CloseAcquisition();  // 第一次真实翻转 → 通知
        router.CloseAcquisition();  // 幂等 → 不通知

        router.IsAcquisitionOpen.Should().BeFalse();
        // 门默认是开的，Open 是空操作；只有第一次 Close 是真实翻转，
        // 第二次 Close 幂等。故真实翻转次数为 1。
        raised.Should().Be(1, "重复 Close 不重复通知：只有真实状态翻转才通知");
    }

    [Fact]
    public void Reopen_From_Closed_Flips_State_And_Raises_Once()
    {
        // 这条单独立出来，是因为上面的 Open_And_Close 里 Open 是在「门已开」时调的，
        // 属空操作——把 OpenAcquisition 的实现体删空，那条测试照样全绿。
        // 只有从「门关」到「门开」的真实翻转才能钉住 Open 的行为。
        var router = new ChannelRouter();
        var raised = 0;
        router.AcquisitionGateChanged += () => raised++;

        router.CloseAcquisition();          // 真实翻转 1
        router.OpenAcquisition();           // 真实翻转 2
        router.OpenAcquisition();           // 幂等，不通知

        router.IsAcquisitionOpen.Should().BeTrue();
        raised.Should().Be(2, "关→开是第二次真实翻转；重复 Open 不重复通知");
    }

    [Fact]
    public void Closed_Gate_With_Only_Diagnostic_Sinks_Does_Not_Count_As_Delivered()
    {
        // 门关 + 路由器上只有诊断类 sink：帧照常送达诊断 sink，但两个读数都不动。
        // 它们衡量的是测量管线的吞吐/丢弃，不是 router 的总吞吐。
        var ch = new FakeChannel();
        var diagnostic = new DiagnosticFake();
        var router = new ChannelRouter();
        router.RegisterChannel(ch);
        router.AttachSink(new DiagnosticSink(diagnostic));

        router.CloseAcquisition();
        ch.Raise(Frame());

        diagnostic.Count.Should().Be(1, "诊断类 sink 在门关时仍要收帧");
        router.DeliveredWhileOpen.Should().Be(0, "门关时不得计入投递");
        router.DroppedWhileClosed.Should().Be(0, "没有测量类 sink 被跳过，不算丢弃");
    }
}
