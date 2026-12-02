using System.Collections.Generic;
using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Uds.IsoTp;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.Host.Core.Uds.Observation;
using Xunit;

namespace PeakCan.Host.Core.Tests.Uds;

public sealed class UdsClientObserverTests
{
    private const uint ReqId = 0x7E0;
    private const uint RespId = 0x7E8;

    private sealed class RecordingObserver : IUdsTransactionObserver
    {
        public List<(byte Sid, byte[] Payload, TimeSpan P2, TimeSpan P2Star)> Requests { get; } = new();
        public List<(byte[] Payload, CanFrame Frame)> Responses { get; } = new();

        public void OnRequestSent(byte sid, System.ReadOnlyMemory<byte> payload, TimeSpan p2, TimeSpan p2Star)
            => Requests.Add((sid, payload.ToArray(), p2, p2Star));

        public void OnResponseReceived(System.ReadOnlyMemory<byte> payload, CanFrame frame)
            => Responses.Add((payload.ToArray(), frame));
    }

    private static (UdsClient Client, IsoTpLayer Iso, RecordingObserver Observer) NewClient(
        UdsTimer? timer = null)
    {
        var observer = new RecordingObserver();
        var iso = new IsoTpLayer(
            new CanIdConfig { RequestId = ReqId, ResponseId = RespId }, new Action<CanFrame>(_ => { }));
        var client = new UdsClient(iso, timer: timer, sessionLogger: null, timeProvider: null, observer: observer);
        return (client, iso, observer);
    }

    private static CanFrame Response(byte[] payload)
        => new(new CanId(RespId, FrameFormat.Standard), payload, FrameFlags.None,
               new ChannelId(0x51), Timestamp.FromMicroseconds(5_000_000UL));

    [Fact]
    public void Sending_A_Request_Notifies_The_Observer_With_The_Current_Timeouts()
    {
        var timer = new UdsTimer
        {
            P2Timeout = TimeSpan.FromMilliseconds(70),
            P2StarTimeout = TimeSpan.FromSeconds(7),
        };
        var (client, _, observer) = NewClient(timer);

        // 触发一次请求（不 await 响应，P2 超时会让它抛，这里只关心通知）。
        _ = client.SendRequestAsync(0x22, new byte[] { 0xF1, 0x90 }).ContinueWith(_ => { });

        // 发送是异步的，等一小会儿让 OnRequestSent 落地。
        System.Threading.SpinWait.SpinUntil(() => observer.Requests.Count > 0, TimeSpan.FromSeconds(2))
            .Should().BeTrue("请求发出时必须通知观察者");

        var req = observer.Requests[0];
        req.Sid.Should().Be(0x22);
        req.Payload.Should().Equal(0x22, 0xF1, 0x90);
        req.P2.Should().Be(TimeSpan.FromMilliseconds(70), "P2 由 UdsClient 读当前 _timer，跟随用户在通信参数面板的修改");
        req.P2Star.Should().Be(TimeSpan.FromSeconds(7));
    }

    [Fact]
    public void A_Reassembled_Response_Is_Forwarded_To_The_Observer_With_Its_Frame()
    {
        var (_, iso, observer) = NewClient();

        // 直接驱动 ISO-TP 的重组完成路径（等价于 ECU 回了一帧 SF）。
        iso.ProcessFrame(Response(new byte[] { 0x03, 0x62, 0xF1, 0x90 }));

        observer.Responses.Should().HaveCount(1);
        observer.Responses[0].Payload.Should().Equal(0x62, 0xF1, 0x90);
        observer.Responses[0].Frame.Channel.Handle.Should().Be(0x51);
        observer.Responses[0].Frame.Timestamp.TotalMicroseconds.Should().Be(5_000_000UL);
    }

    [Fact]
    public void Without_An_Observer_Nothing_Changes()
    {
        var iso = new IsoTpLayer(new CanIdConfig { RequestId = ReqId, ResponseId = RespId }, new Action<CanFrame>(_ => { }));
        var client = new UdsClient(iso);   // 既有 1 参 ctor，行为必须零变化

        // 不应抛异常，也不应有任何观察者相关状态。
        var act = () => iso.ProcessFrame(Response(new byte[] { 0x03, 0x62, 0xF1, 0x90 }));
        act.Should().NotThrow("observer 为 null 时是纯观测关闭，不得改变既有行为");
        client.Dispose();
    }
}
