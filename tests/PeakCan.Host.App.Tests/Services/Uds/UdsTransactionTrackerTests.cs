using System.Globalization;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Tests.Services;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Uds;

public sealed class UdsTransactionTrackerTests
{
    [Fact]
    public void A_Transaction_Defaults_To_Pending_With_No_Response_Identity()
    {
        var tx = new UdsTransaction(
            Index: 0, RequestSid: 0x22, RequestName: "读取 DID 0xF190",
            State: UdsTransactionState.Pending, Origin: UdsStackOrigin.Diagnostic);

        tx.ResponseFrameIdRaw.Should().BeNull("请求刚发出时还没有响应帧");
        tx.ResponseChannelHandle.Should().BeNull();
        tx.ResponseTimestampMicroseconds.Should().BeNull();
        tx.ResponseFrameIsExtended.Should().BeNull(
            "四个响应字段必须一起为 null——缺一个就会让定位器退化成三项匹配");
        tx.ResponsePendingCount.Should().Be(0);
    }

    private static CanFrame ResponseFrame(byte[] payload, uint id = 0x7E8,
        ushort channel = 0x51, ulong micros = 1_000_000UL)
        => new(new CanId(id, FrameFormat.Standard),
               payload, FrameFlags.None,
               new ChannelId(channel),
               Timestamp.FromMicroseconds(micros));

    [Fact]
    public void A_Request_Followed_By_A_Positive_Response_Closes_As_Completed()
    {
        var tracker = new UdsTransactionTracker();
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        observer.OnRequestSent(0x22, new byte[] { 0x22, 0xF1, 0x90 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        observer.OnResponseReceived(new byte[] { 0x62, 0xF1, 0x90, 0x41 },
            ResponseFrame(new byte[] { 0x62, 0xF1, 0x90, 0x41 }, channel: 0x51, micros: 7_000_000UL));

        var tx = tracker.Snapshot(UdsStackOrigin.Diagnostic).Single();
        tx.State.Should().Be(UdsTransactionState.Completed);
        tx.RequestName.Should().Contain("0xF190");
        tx.ResponseChannelHandle.Should().Be(0x51);
        tx.ResponseTimestampMicroseconds.Should().Be(7_000_000UL);
        tx.ResponseFrameIdRaw.Should().Be(0x7E8);
        tx.ResponseFrameIsExtended.Should().BeFalse();
    }

    [Fact]
    public void Nrc_0x78_Does_Not_Close_The_Transaction()
    {
        var tracker = new UdsTransactionTracker();
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        observer.OnRequestSent(0x31, new byte[] { 0x31, 0x01, 0xFF, 0x00 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        // 先回 0x78（response pending）
        observer.OnResponseReceived(new byte[] { 0x7F, 0x31, 0x78 },
            ResponseFrame(new byte[] { 0x7F, 0x31, 0x78 }, micros: 2_000_000UL));

        var stillPending = tracker.Snapshot(UdsStackOrigin.Diagnostic).Single();
        stillPending.State.Should().Be(UdsTransactionState.Pending,
            "0x78 是「还在处理」，一律当终止会把长响应提前判失败");
        stillPending.ResponsePendingCount.Should().Be(1);
        stillPending.ResponseFrameIdRaw.Should().BeNull("0x78 不是终态，不提供证据坐标");

        // 再回正响应
        observer.OnResponseReceived(new byte[] { 0x71, 0x01, 0xFF, 0x00 },
            ResponseFrame(new byte[] { 0x71, 0x01, 0xFF, 0x00 }, micros: 9_000_000UL));

        var done = tracker.Snapshot(UdsStackOrigin.Diagnostic).Single();
        done.State.Should().Be(UdsTransactionState.Completed);
        done.ResponsePendingCount.Should().Be(1);
        done.ResponseTimestampMicroseconds.Should().Be(9_000_000UL);
    }

    [Fact]
    public void A_Terminal_Nrc_Closes_As_NegativeResponse()
    {
        var tracker = new UdsTransactionTracker();
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        observer.OnRequestSent(0x22, new byte[] { 0x22, 0xF1, 0x90 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        observer.OnResponseReceived(new byte[] { 0x7F, 0x22, 0x31 },
            ResponseFrame(new byte[] { 0x7F, 0x22, 0x31 }, micros: 3_000_000UL));

        var tx = tracker.Snapshot(UdsStackOrigin.Diagnostic).Single();
        tx.State.Should().Be(UdsTransactionState.NegativeResponse);
        tx.NegativeResponseCode.Should().Be(0x31);
        tx.ResponseFrameIdRaw.Should().Be(0x7E8,
            "否定响应同样有响应帧——这是最有价值的证据之一（用户想知道 NRC 从哪帧来）");
    }

    [Fact]
    public void A_Response_With_No_Request_Becomes_An_Orphan()
    {
        var tracker = new UdsTransactionTracker();
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        observer.OnResponseReceived(new byte[] { 0x62, 0xF1, 0x90, 0x41 },
            ResponseFrame(new byte[] { 0x62, 0xF1, 0x90, 0x41 }, micros: 4_000_000UL));

        var tx = tracker.Snapshot(UdsStackOrigin.Diagnostic).Single();
        tx.State.Should().Be(UdsTransactionState.Orphan);
        tx.RequestSid.Should().Be(0x22, "Orphan 的请求 SID 从响应反推（0x62 - 0x40）");
        tx.ResponseFrameIdRaw.Should().Be(0x7E8, "Orphan 恰恰最需要定位：查这帧无主的应答从哪来");
    }

    [Fact]
    public void A_Late_Response_After_Timeout_Becomes_An_Orphan()
    {
        var tracker = new UdsTransactionTracker();
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        observer.OnRequestSent(0x22, new byte[] { 0x22, 0xF1, 0x90 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        // 用「截止时刻之后」驱动扫描，不依赖墙钟：P2=50ms，加 1 分钟必然过期。
        tracker.ScanOnce(tracker.Snapshot(UdsStackOrigin.Diagnostic)[0].DeadlineUtc
            .Add(TimeSpan.FromMinutes(1)));

        observer.OnResponseReceived(new byte[] { 0x62, 0xF1, 0x90, 0x41 },
            ResponseFrame(new byte[] { 0x62, 0xF1, 0x90, 0x41 }, micros: 11_000_000UL));

        var all = tracker.Snapshot(UdsStackOrigin.Diagnostic);
        all.Should().HaveCount(2, "超时的事务不得被改写，迟到的响应只能成为新的一条");
        all[0].State.Should().Be(UdsTransactionState.TimedOut);
        all[0].ResponseFrameIdRaw.Should().BeNull("超时事务没有响应帧，不得被后到的响应补上");
        all[1].State.Should().Be(UdsTransactionState.Orphan);
    }

    [Fact]
    public void Two_Requests_Are_Paired_In_Fifo_Order()
    {
        var tracker = new UdsTransactionTracker();
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        observer.OnRequestSent(0x22, new byte[] { 0x22, 0x00, 0x01 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        observer.OnRequestSent(0x22, new byte[] { 0x22, 0x00, 0x02 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));

        observer.OnResponseReceived(new byte[] { 0x62, 0x00, 0x01, 0xAA },
            ResponseFrame(new byte[] { 0x62, 0x00, 0x01, 0xAA }, micros: 5_000_000UL));

        var all = tracker.Snapshot(UdsStackOrigin.Diagnostic);
        all[0].State.Should().Be(UdsTransactionState.Completed, "最早的 Pending 配最早的响应");
        all[0].ResponseTimestampMicroseconds.Should().Be(5_000_000UL);
        all[1].State.Should().Be(UdsTransactionState.Pending);
    }

    [Fact]
    public void Diagnostic_And_Flash_Transactions_Are_Separate_Containers()
    {
        var tracker = new UdsTransactionTracker();
        var diag = tracker.CreateObserver(UdsStackOrigin.Diagnostic);
        var flash = tracker.CreateObserver(UdsStackOrigin.Flash);

        diag.OnRequestSent(0x22, new byte[] { 0x22, 0xF1, 0x90 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        flash.OnRequestSent(0x34, new byte[] { 0x34, 0x00, 0x44 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));

        tracker.Snapshot(UdsStackOrigin.Diagnostic).Should().HaveCount(1);
        tracker.Snapshot(UdsStackOrigin.Flash).Should().HaveCount(1);
        tracker.Snapshot(UdsStackOrigin.Diagnostic)[0].RequestSid.Should().Be(0x22);
        tracker.Snapshot(UdsStackOrigin.Flash)[0].RequestSid.Should().Be(0x34);
    }

    [Fact]
    public void The_Diagnostic_Ring_Buffer_Evicts_The_Oldest()
    {
        var tracker = new UdsTransactionTracker(diagnosticCapacity: 3);
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        for (var i = 0; i < 5; i++)
        {
            observer.OnRequestSent(0x3E, new byte[] { 0x3E, 0x00 },
                TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
            observer.OnResponseReceived(new byte[] { 0x7E, 0x00 },
                ResponseFrame(new byte[] { 0x7E, 0x00 }, micros: (ulong)(i + 1) * 1_000_000UL));
        }

        var all = tracker.Snapshot(UdsStackOrigin.Diagnostic);
        all.Should().HaveCount(3, "容量 3 的环形缓冲超出后淘汰最旧");
        all.Select(t => t.Index).Should().Equal(2, 3, 4);
    }

    private static FakeTimeProvider NewClock()
        => new(DateTimeOffset.Parse("2026-12-01T00:00:00Z", CultureInfo.InvariantCulture));

    [Fact]
    public void A_Request_Times_Out_At_P2_When_No_Response_Arrives()
    {
        var clock = NewClock();
        var tracker = new UdsTransactionTracker(clock: clock);
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        observer.OnRequestSent(0x22, new byte[] { 0x22, 0xF1, 0x90 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));

        clock.Advance(TimeSpan.FromMilliseconds(49));
        tracker.ScanOnce(clock.GetUtcNow());
        tracker.Snapshot(UdsStackOrigin.Diagnostic).Single().State
            .Should().Be(UdsTransactionState.Pending, "49ms 还没到 P2");

        clock.Advance(TimeSpan.FromMilliseconds(2));
        tracker.ScanOnce(clock.GetUtcNow());
        tracker.Snapshot(UdsStackOrigin.Diagnostic).Single().State
            .Should().Be(UdsTransactionState.TimedOut);
    }

    [Fact]
    public void After_A_0x78_The_Deadline_Switches_To_P2Star()
    {
        var clock = NewClock();
        var tracker = new UdsTransactionTracker(clock: clock);
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        observer.OnRequestSent(0x31, new byte[] { 0x31, 0x01, 0xFF, 0x00 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        observer.OnResponseReceived(new byte[] { 0x7F, 0x31, 0x78 },
            ResponseFrame(new byte[] { 0x7F, 0x31, 0x78 }));

        clock.Advance(TimeSpan.FromMilliseconds(4000));
        tracker.ScanOnce(clock.GetUtcNow());
        tracker.Snapshot(UdsStackOrigin.Diagnostic).Single().State
            .Should().Be(UdsTransactionState.Pending,
                "收到 0x78 后切换到 P2*（5000ms），4 秒时不该超时");

        clock.Advance(TimeSpan.FromMilliseconds(1001));
        tracker.ScanOnce(clock.GetUtcNow());
        tracker.Snapshot(UdsStackOrigin.Diagnostic).Single().State
            .Should().Be(UdsTransactionState.TimedOut);
    }

    [Fact]
    public void Scan_Does_Not_Run_Faster_Than_Fifty_Milliseconds()
    {
        var clock = NewClock();
        var timers = new FakeTimerFactory();
        using var tracker = new UdsTransactionTracker(clock: clock, timers: timers);
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        observer.OnRequestSent(0x22, new byte[] { 0x22, 0xF1, 0x90 },
            TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(5000));

        timers.CreatedTimers.Should().HaveCount(1, "有 Pending 时必须起一个扫描定时器");
        timers.CreatedTimers[0].Period.Should().Be(TimeSpan.FromMilliseconds(50),
            "扫描周期固定 50ms：下界保证 P2=1ms 时也不空转");
    }

    [Fact]
    public void The_Scan_Timer_Stops_When_Nothing_Is_Pending()
    {
        var clock = NewClock();
        var timers = new FakeTimerFactory();
        using var tracker = new UdsTransactionTracker(clock: clock, timers: timers);
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        observer.OnRequestSent(0x22, new byte[] { 0x22, 0xF1, 0x90 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        observer.OnResponseReceived(new byte[] { 0x62, 0xF1, 0x90, 0x41 },
            ResponseFrame(new byte[] { 0x62, 0xF1, 0x90, 0x41 }));

        timers.CreatedTimers[0].IsDisposed.Should()
            .BeTrue("Pending 清空后必须停掉扫描，否则空转");
    }

    [Fact]
    public void The_Scan_Timer_Stops_After_The_Last_Pending_Times_Out()
    {
        var clock = NewClock();
        var timers = new FakeTimerFactory();
        using var tracker = new UdsTransactionTracker(clock: clock, timers: timers);
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        observer.OnRequestSent(0x22, new byte[] { 0x22, 0xF1, 0x90 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        timers.CreatedTimers.Should().HaveCount(1);

        // ECU 不在线：响应永远不来，扫描把它标成 TimedOut。
        clock.Advance(TimeSpan.FromMilliseconds(51));
        tracker.ScanOnce(clock.GetUtcNow());
        tracker.Snapshot(UdsStackOrigin.Diagnostic).Single().State
            .Should().Be(UdsTransactionState.TimedOut);

        timers.CreatedTimers[0].IsDisposed.Should().BeTrue(
            "超时是 Pending 消失的一种路径——只认响应路径会让 50ms 定时器空转到进程结束");
    }

    [Fact]
    public void The_Scan_Timer_Stops_After_ClearFlash_Removes_The_Last_Pending()
    {
        var clock = NewClock();
        var timers = new FakeTimerFactory();
        using var tracker = new UdsTransactionTracker(clock: clock, timers: timers);
        var observer = tracker.CreateObserver(UdsStackOrigin.Flash);

        observer.OnRequestSent(0x34, new byte[] { 0x34, 0x00, 0x44 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        timers.CreatedTimers.Should().HaveCount(1);

        tracker.ClearFlash();

        timers.CreatedTimers[0].IsDisposed.Should().BeTrue(
            "拆栈清空刷写容器后已无 Pending，扫描必须停");
    }

    [Fact]
    public void A_Throwing_TransactionUpdated_Subscriber_Does_Not_Kill_The_Scan_Loop()
    {
        var clock = NewClock();
        var timers = new FakeTimerFactory();
        using var tracker = new UdsTransactionTracker(clock: clock, timers: timers);
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        // 订阅者抛异常：若异常穿出 ScanOnce，fire-and-forget 的扫描循环会 fault，
        // 且 _scanTimer 残留使 EnsureScanRunning 永远不再起循环 —— P2 超时永久失效。
        var thrown = 0;
        tracker.TransactionUpdated += _ =>
        {
            thrown++;
            throw new InvalidOperationException("boom");
        };

        observer.OnRequestSent(0x22, new byte[] { 0x22, 0xF1, 0x90 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        clock.Advance(TimeSpan.FromMilliseconds(51));
        tracker.ScanOnce(clock.GetUtcNow());

        thrown.Should().Be(1, "订阅者确实被通知了");
        tracker.Snapshot(UdsStackOrigin.Diagnostic).Single().State
            .Should().Be(UdsTransactionState.TimedOut,
                "订阅者异常不得阻止超时判定本身");

        // 再发一条请求：扫描能力必须还活着。
        observer.OnRequestSent(0x22, new byte[] { 0x22, 0x00, 0x01 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        clock.Advance(TimeSpan.FromMilliseconds(51));
        tracker.ScanOnce(clock.GetUtcNow());

        tracker.Snapshot(UdsStackOrigin.Diagnostic)
            .Should().HaveCount(2).And.OnlyContain(t => t.State == UdsTransactionState.TimedOut,
                "第一次订阅者异常之后，超时判定必须仍然有效");
    }
}
