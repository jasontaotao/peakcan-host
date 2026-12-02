using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Uds.IsoTp;
using PeakCan.Host.App.Composition;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.FlashPipeline;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.Host.Infrastructure.Channel;
using Xunit;

namespace PeakCan.Host.App.Tests.Composition;

public sealed class FlashTransactionTrackingTests
{
    private static CanFrame Response(byte[] payload)
        => new(new CanId(0x7E8, FrameFormat.Standard), payload, FrameFlags.None,
               new ChannelId(0x51), Timestamp.FromMicroseconds(5_000_000UL));

    [Fact]
    public void After_Teardown_The_Tracker_Receives_No_More_Flash_Responses()
    {
        var tracker = new UdsTransactionTracker();
        var observer = tracker.CreateObserver(UdsStackOrigin.Flash);

        var iso = new IsoTpLayer(
            new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 },
            _ => Task.CompletedTask,
            NullLogger<IsoTpLayer>.Instance);
        var client = new UdsClient(iso, timer: null, sessionLogger: null,
            timeProvider: null, observer: observer);

        // 副栈还活着：响应进刷写容器。
        iso.ProcessFrame(Response(new byte[] { 0x03, 0x62, 0xF1, 0x90 }));
        tracker.Snapshot(UdsStackOrigin.Flash).Should().HaveCount(1);

        // 拆栈：client.Dispose() 必须退订 MessageReassembled。
        client.Dispose();
        iso.ProcessFrame(Response(new byte[] { 0x03, 0x62, 0xF1, 0x91 }));

        tracker.Snapshot(UdsStackOrigin.Flash).Should().HaveCount(1,
            "副栈拆掉后，迟到的响应不得再灌进刷写容器——否则下一轮刷写会看到上一轮的残留");
    }

    [Fact]
    public void Clearing_The_Flash_Container_Drops_All_Flash_Transactions()
    {
        var tracker = new UdsTransactionTracker();
        var observer = tracker.CreateObserver(UdsStackOrigin.Flash);

        observer.OnRequestSent(0x34, new byte[] { 0x34, 0x00, 0x44 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        tracker.Snapshot(UdsStackOrigin.Flash).Should().HaveCount(1);

        tracker.ClearFlash();

        tracker.Snapshot(UdsStackOrigin.Flash).Should().BeEmpty(
            "刷写结束了，它的中间过程不再是「当前可查的东西」");
    }

    // ---- 生产接线：经 SecondaryFlashStackFactory.Build 建栈，验证真实路径 ----

    /// <summary>
    /// 用真实工厂建一台副栈，追踪器由测试持有。这两条测试走
    /// <see cref="SecondaryFlashStackFactory.Build"/> 与
    /// <see cref="SecondaryFlashStack.Dispose"/> 的生产代码路径——
    /// 删掉 Build 里的 observer 实参或 Dispose 里的 ClearFlash 都会让它们变红。
    /// </summary>
    private static (ISecondaryFlashStack Stack, UdsTransactionTracker Tracker) NewStack()
    {
        var tracker = new UdsTransactionTracker();
        var factory = new SecondaryFlashStackFactory(
            new CoreSendService(NullLogger<PeakCan.Host.App.Services.SendService>.Instance),
            new ChannelRouter(),
            () => new UdsTimer(),
            NullLogger<IsoTpLayer>.Instance,
            NullLogger<UdsSession>.Instance,
            NullLogger<SecondaryFlashStack>.Instance,
            tracker);

        var step = new FlashStepSnapshot
        {
            Kind = FlashStepKind.SecurityAccess,
            IsEnabled = true,
            SecurityLevel = 0x01,
            SecurityMode = SecurityAccessMode.Manual,
            ManualKeyHex = "AABBCCDD",
        };
        var canId = new CanIdConfig { RequestId = 0x714, ResponseId = 0x760 };
        return (factory.Build(step, canId), tracker);
    }

    [Fact]
    public void Build_Wires_The_Flash_Observer_So_Responses_Reach_The_Tracker()
    {
        var (stack, tracker) = NewStack();
        try
        {
            // 驱动副栈真实的 IsoTpLayer（ResponseId 0x760）。
            stack.Transport.ProcessFrame(new CanFrame(
                new CanId(0x760, FrameFormat.Standard),
                new byte[] { 0x03, 0x62, 0xF1, 0x90 },
                FrameFlags.None, new ChannelId(0x51), Timestamp.FromMicroseconds(5_000_000UL)));

            tracker.Snapshot(UdsStackOrigin.Flash).Should().ContainSingle(
                "Build 必须把 Flash origin 的观察者挂到副栈 client 上，否则刷写事务一条都不产生");
        }
        finally
        {
            stack.Dispose();
        }
    }

    [Fact]
    public void Disposing_The_Stack_Clears_Flash_Transactions_And_Stops_Tracking()
    {
        var (stack, tracker) = NewStack();

        stack.Transport.ProcessFrame(new CanFrame(
            new CanId(0x760, FrameFormat.Standard),
            new byte[] { 0x03, 0x62, 0xF1, 0x90 },
            FrameFlags.None, new ChannelId(0x51), Timestamp.FromMicroseconds(5_000_000UL)));
        tracker.Snapshot(UdsStackOrigin.Flash).Should().HaveCount(1);

        stack.Dispose();

        tracker.Snapshot(UdsStackOrigin.Flash).Should().BeEmpty(
            "拆栈必须清空刷写容器，否则下一轮刷写会看到上一轮的残留");

        // 拆栈后再灌帧：已退订，不得再增加条目。
        stack.Transport.ProcessFrame(new CanFrame(
            new CanId(0x760, FrameFormat.Standard),
            new byte[] { 0x03, 0x62, 0xF1, 0x91 },
            FrameFlags.None, new ChannelId(0x51), Timestamp.FromMicroseconds(6_000_000UL)));

        tracker.Snapshot(UdsStackOrigin.Flash).Should().BeEmpty(
            "副栈拆掉后，迟到的响应不得再灌进刷写容器");
    }
}
