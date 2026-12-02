using System.Collections.ObjectModel;
using System.Diagnostics;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;
using PeakCan.Host.Core.Uds.IsoTp;

namespace PeakCan.Host.Core.Tests.Uds;

/// <summary>
/// Unit tests for <see cref="IsoTpLayer"/> covering the 3 CRITICAL bugs found
/// in the UDS audit (2026-06-24):
/// <list type="bullet">
/// <item><b>C-4</b>: Flow Control Block Size was discarded — tester sent all CFs in one burst.</item>
/// <item><b>C-5</b>: STmin unit was always treated as milliseconds (0xF1=241 instead of 100 µs).</item>
/// <item><b>C-6</b>: No N_Cr / N_Bs timeout — half-finished reassemblies or missing FCs caused permanent hangs.</item>
/// </list>
/// <para>
/// <see cref="IsoTpLayer"/> is sealed, so tests use the production class directly:
/// the outgoing CAN sink is the constructor's <c>Action&lt;CanFrame&gt;</c>;
/// the inbound hook is the public <see cref="IsoTpLayer.MessageReceived"/> event
/// raised after <see cref="IsoTpLayer.ProcessFrame"/> reassembles a complete
/// message.
/// </para>
/// </summary>
public sealed class IsoTpLayerTests
{
    private const uint ReqId = 0x7E0;
    private const uint RespId = 0x7E8;

    private static CanIdConfig DefaultConfig
        => new() { RequestId = ReqId, ResponseId = RespId };

    /// <summary>Builds an IsoTpLayer whose outbound frames are appended to <paramref name="sentSink"/>.</summary>
    private static IsoTpLayer NewLayer(ObservableCollection<byte[]> sentSink, CanIdConfig? config = null)
        => new(config ?? DefaultConfig, frame => sentSink.Add(frame.Data.ToArray()));

    private static void InjectRawFrame(IsoTpLayer iso, byte[] canData)
        => iso.ProcessFrame(new CanFrame(
            new CanId(RespId, FrameFormat.Standard),
            canData, FrameFlags.None, default, default));

    /// <summary>构造一帧带真实通道与时间戳的接收帧（用于身份断言）。</summary>
    private static CanFrame Frame(uint id, byte[] data, ChannelId channel, Timestamp ts)
        => new(new CanId(id, FrameFormat.Standard), data, FrameFlags.None, channel, ts);

    // ---- MessageReassembled: 重组完成时抛出首帧身份 ----

    [Fact]
    public void MessageReassembled_Carries_The_Single_Frame_Itself()
    {
        var iso = NewLayer(new ObservableCollection<byte[]>());
        (byte[] Payload, CanFrame Frame)? got = null;
        iso.MessageReassembled += (payload, frame) => got = (payload, frame);

        var channel = new ChannelId(0x51);
        var ts = Timestamp.FromMicroseconds(3_000_000UL);

        // SF：PCI 0x03 表示 3 字节 payload
        iso.ProcessFrame(Frame(RespId, new byte[] { 0x03, 0x62, 0xF1, 0x90 }, channel, ts));

        got.Should().NotBeNull("单帧重组完成也必须抛事件");
        got!.Value.Payload.Should().Equal(new byte[] { 0x62, 0xF1, 0x90 });
        got.Value.Frame.Channel.Should().Be(channel, "单帧的身份就是这一帧自己");
        got.Value.Frame.Timestamp.TotalMicroseconds.Should().Be(3_000_000UL);
    }

    [Fact]
    public void MessageReassembled_Carries_The_First_Frame_Identity_For_Multi_Frame()
    {
        var iso = NewLayer(new ObservableCollection<byte[]>());
        (byte[] Payload, CanFrame Frame)? got = null;
        iso.MessageReassembled += (payload, frame) => got = (payload, frame);

        var ffChannel = new ChannelId(0x51);
        var ffTs = Timestamp.FromMicroseconds(1_000_000UL);
        var cfChannel = new ChannelId(0x52);
        var cfTs = Timestamp.FromMicroseconds(2_000_000UL);

        // FF：0x10 0x0C = 首帧，总长 12 字节，随后 6 字节 payload
        iso.ProcessFrame(Frame(RespId, new byte[] { 0x10, 0x0C, 1, 2, 3, 4, 5, 6 }, ffChannel, ffTs));
        // CF：0x21 序号 1，随后 6 字节补满 12
        iso.ProcessFrame(Frame(RespId, new byte[] { 0x21, 7, 8, 9, 10, 11, 12 }, cfChannel, cfTs));

        got.Should().NotBeNull("多帧重组完成必须抛事件");
        got!.Value.Payload.Should().HaveCount(12);
        got.Value.Frame.Channel.Should().Be(ffChannel,
            "多帧的身份是**首帧**，不是最后一个 CF——证据要指向这次响应的开头");
        got.Value.Frame.Timestamp.TotalMicroseconds.Should().Be(1_000_000UL);
    }

    [Fact]
    public void A_Throwing_MessageReassembled_Subscriber_Does_Not_Block_MessageReceived()
    {
        var iso = NewLayer(new ObservableCollection<byte[]>());
        var received = 0;
        iso.MessageReceived += _ => received++;
        iso.MessageReassembled += (_, _) => throw new InvalidOperationException("boom");

        iso.ProcessFrame(Frame(RespId, new byte[] { 0x03, 0x62, 0xF1, 0x90 },
            new ChannelId(0x51), Timestamp.FromMicroseconds(1)));

        received.Should().Be(1,
            "新事件的订阅者抛异常不得传到 SDK 读线程（会把 sink 打成每帧都抛并被 router 摘除），"
            + "也不得阻止既有 MessageReceived");
    }

    // ---- Phase 2: Functional addressing ----

    [Fact]
    public async Task SendFunctionalAsync_Uses_FunctionalId_Not_RequestId()
    {
        var sent = new ObservableCollection<CanFrame>();
        var iso = new IsoTpLayer(
            new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8, FunctionalId = 0x7DF },
            frame => sent.Add(frame));

        // Act — send functional (broadcast) frame
        await iso.SendFunctionalAsync([0x28, 0x02], default);

        // Assert — CAN ID should be the FunctionalId (0x7DF), not RequestId (0x7E0)
        sent.Should().HaveCount(1);
        sent[0].Id.Raw.Should().Be(0x7DF, "functional send uses FunctionalId");
    }

    [Fact]
    public async Task SendFunctionalAsync_NoResponseExpected_DoesNotWait()
    {
        var sent = new ObservableCollection<CanFrame>();
        var iso = new IsoTpLayer(
            new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8, FunctionalId = 0x7DF },
            frame => sent.Add(frame));

        // Act — should complete immediately without waiting for a response
        await iso.SendFunctionalAsync([0x28, 0x02], default);

        sent.Should().HaveCount(1, "functional broadcast sends one frame and returns");
    }

    private static void InjectFlowControl(IsoTpLayer iso, byte flowStatus = 0, byte blockSize = 0, byte stMin = 0)
        => InjectRawFrame(iso, new IsoTpFrame(
            IsoTpFrameType.FlowControl,
            sequenceOrStatus: flowStatus,
            blockSize: blockSize,
            stMin: stMin).Encode());

    private static void InjectFirstFrame(IsoTpLayer iso, int totalLength, byte[] firstChunk)
        => InjectRawFrame(iso, new IsoTpFrame(
            IsoTpFrameType.First, length: totalLength, data: firstChunk).Encode());

    private static void InjectConsecutiveFrame(IsoTpLayer iso, byte sequence, byte[] chunk)
        => InjectRawFrame(iso, new IsoTpFrame(
            IsoTpFrameType.Consecutive, sequenceOrStatus: sequence, data: chunk).Encode());

    private static int ConsecutiveFrameCount(ObservableCollection<byte[]> sent)
        => sent.Count(f => (f[0] & 0xF0) == 0x20);

    /// <summary>Wait until the outbound count reaches <paramref name="target"/> or timeout.</summary>
    private static async Task WaitForSentFramesAsync(ObservableCollection<byte[]> sink, int target, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(2));
        while (sink.Count < target && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5);
        }
    }

    // ========================================================================
    // C-4: Block Size must gate the CF burst per ISO 15765-2 §6.5.5.
    // ========================================================================

    [Fact]
    public async Task SendMultiFrameAsync_WithBlockSize_2_Waits_After_Second_CF()
    {
        var sink = new ObservableCollection<byte[]>();
        var iso = NewLayer(sink);

        // 30-byte payload: FF(6) + CF1(7) + CF2(7) + CF3(7) + CF4(3) = 30. 4 CFs total.
        var payload = new byte[30];
        var sendTask = iso.SendMessageAsync(payload, CancellationToken.None);

        await WaitForSentFramesAsync(sink, 1); // wait for FF

        // Inject FC(BS=2, STmin=0). With the BS gate the tester must pause
        // after CF2 until the next FC arrives.
        InjectFlowControl(iso, blockSize: 2, stMin: 0);

        await WaitForSentFramesAsync(sink, 3); // FF + 2 CFs
        ConsecutiveFrameCount(sink).Should().Be(2);

        // Give the layer a moment. Without the BS gate, CF3/CF4 would already
        // be queued. With the gate, the tester must wait for the next FC.
        await Task.Delay(150);
        sendTask.IsCompleted.Should().BeFalse(
            "tester must wait for the next Flow Control after BS CFs (ISO 15765-2 §6.5.5)");

        // Inject another FC(BS=0) to allow completion.
        InjectFlowControl(iso, blockSize: 0, stMin: 0);
        await sendTask.WaitAsync(TimeSpan.FromSeconds(2));

        sink.Should().HaveCount(5); // 1 FF + 4 CFs
        ConsecutiveFrameCount(sink).Should().Be(4);
    }

    [Fact]
    public async Task SendMultiFrameAsync_BlockSizeZero_Sends_All_CFs_Without_Waiting()
    {
        var sink = new ObservableCollection<byte[]>();
        var iso = NewLayer(sink);

        var payload = new byte[30]; // 1 FF + 4 CFs
        var sendTask = iso.SendMessageAsync(payload, CancellationToken.None);

        await WaitForSentFramesAsync(sink, 1);
        InjectFlowControl(iso, blockSize: 0, stMin: 0); // BS=0 → unlimited

        await sendTask.WaitAsync(TimeSpan.FromSeconds(2));

        sink.Should().HaveCount(5);
        ConsecutiveFrameCount(sink).Should().Be(4);
    }

    // ========================================================================
    // C-5: STmin must respect the ISO 15765-2 §6.5.5.4 unit split:
    //      0x00..0x7F → 0..127 ms
    //      0xF1..0xF9 → 100..900 µs
    // ========================================================================

    [Theory]
    [InlineData(0xF1, 1_000)]
    [InlineData(0xF9, 9_000)]
    [InlineData(0x05, 50_000)]
    [InlineData(0x80, 0)]
    [InlineData(0xFA, 0)]
    public void StMinToTimeSpan_Uses_Iso_Units(int raw, long expectedTicks)
    {
        var method = typeof(IsoTpLayer).GetMethod("StMinToTimeSpan",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(method);
        var actual = Assert.IsType<TimeSpan>(method!.Invoke(null, new object[] { raw }));
        Assert.Equal(TimeSpan.FromTicks(expectedTicks), actual);
    }
    [Fact]
    public async Task HandleFlowControl_StMin_0x05_Applies_5ms_Per_CF_Delay()
    {
        var sink = new ObservableCollection<byte[]>();
        var iso = NewLayer(sink);

        // 27 bytes → FF(6) + CF1(7) + CF2(7) + CF3(7) = 27. 2 inter-CF delays.
        var payload = new byte[27];
        var sw = Stopwatch.StartNew();
        var sendTask = iso.SendMessageAsync(payload, CancellationToken.None);

        await WaitForSentFramesAsync(sink, 1); // FF
        InjectFlowControl(iso, blockSize: 0, stMin: 5); // 5 ms per CF gap

        await sendTask.WaitAsync(TimeSpan.FromSeconds(5));
        sw.Stop();

        // 2 delays × 5 ms = ~10 ms expected.
        sw.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(8));
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(500));
    }

    [Fact]
    public async Task HandleFlowControl_StMin_0xF1_Applies_100us_Not_241ms_Per_CF_Delay()
    {
        var sink = new ObservableCollection<byte[]>();
        var iso = NewLayer(sink);

        var payload = new byte[27]; // 2 inter-CF delays
        var sw = Stopwatch.StartNew();
        var sendTask = iso.SendMessageAsync(payload, CancellationToken.None);

        await WaitForSentFramesAsync(sink, 1); // FF
        InjectFlowControl(iso, blockSize: 0, stMin: 0xF1); // 100 µs per CF gap

        await sendTask.WaitAsync(TimeSpan.FromSeconds(5));
        sw.Stop();

        // With the fix: 2 delays × 100 µs = ~200 µs (plus CI scheduler jitter,
        // typically 15-30 ms). Without the fix the layer treats 0xF1 as 241 ms,
        // totalling ~482 ms. The 250 ms upper bound is comfortably below 482 ms
        // (catches the regression) but generously above CI noise (passes with fix).
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(250),
            "STmin=0xF1 is 100 µs per ISO 15765-2 §6.5.5.4, not 241 ms per CF");
    }

    // ========================================================================
    // C-6: N_Cr (receive CF timeout) and N_Bs (send FC-wait timeout) must
    //      reset state / raise TimeoutException respectively.
    // ========================================================================

    [Fact]
    public async Task HandleConsecutiveFrame_Timeout_After_NCr_Resets_Reassembly()
    {
        var sink = new ObservableCollection<byte[]>();
        var iso = NewLayer(sink);

        // Configure N_Cr=150ms via the new property.
        iso.ReceiveTimeout = TimeSpan.FromMilliseconds(150);

        // Round 1: inject FF (length=20) but never send CFs → reassembly must
        // time out and clear _rxInProgress.
        InjectFirstFrame(iso, totalLength: 20, firstChunk: new byte[] { 1, 2, 3, 4, 5, 6 });

        // Round 2: subscribe and inject a fresh FF + CF for a 10-byte message.
        byte[]? receivedPayload = null;
        var done = new TaskCompletionSource();
        iso.MessageReceived += bytes =>
        {
            receivedPayload = bytes;
            done.TrySetResult();
        };

        // Wait for the first reassembly to time out (> N_Cr).
        await Task.Delay(250);

        // Fresh FF(10) + CF1(4) — MessageReceived must fire with the 10-byte payload.
        InjectFirstFrame(iso, totalLength: 10, firstChunk: new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF });
        InjectConsecutiveFrame(iso, sequence: 1, chunk: new byte[] { 0x11, 0x22, 0x33, 0x44 });

        var completed = await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(1)));
        completed.Should().Be(done.Task,
            "after N_Cr timeout the layer must accept a new FF and reassemble normally");
        receivedPayload.Should().Equal(0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x11, 0x22, 0x33, 0x44);
    }

    [Fact]
    public async Task NCrExpiry_DropsStaleConsecutiveFrame_WithoutNewFirstFrame()
    {
        // TRUE regression for the N_Cr watchdog. The sibling test above is a
        // false green: it injects a fresh First Frame in round 2, and
        // HandleFirstFrame unconditionally resets every _rx* field, so it
        // passes whether or not the watchdog ever fires.
        //
        // Here we never inject a new FF. If the watchdog is armed (CancelAfter),
        // the stale reassembly is abandoned at N_Cr and the late CF must be
        // discarded — MessageReceived must NOT fire. Without the arming, the
        // CF completes the 20-byte message and the event fires.
        var sink = new ObservableCollection<byte[]>();
        var iso = NewLayer(sink);
        iso.ReceiveTimeout = TimeSpan.FromMilliseconds(120);

        byte[]? receivedPayload = null;
        iso.MessageReceived += bytes => receivedPayload = bytes;

        // FF declaring 20 bytes, carrying 6 → 14 more bytes expected.
        InjectFirstFrame(iso, totalLength: 20, firstChunk: new byte[] { 1, 2, 3, 4, 5, 6 });

        // Wait until the layer has actually abandoned the reassembly (poll
        // rather than sleeping a fixed duration, so the test is not sensitive
        // to CI scheduling jitter).
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (iso.RxInProgressForTesting && DateTime.UtcNow < deadline)
            await Task.Delay(5);

        iso.RxInProgressForTesting.Should().BeFalse(
            "N_Cr must expire and abandon the in-progress reassembly");

        // A late CF for the abandoned message must be dropped, not appended.
        // Two CFs, not one: a classic CAN frame carries at most 8 bytes, of
        // which the FF spends 2 on PCI (6 data) and a CF spends 1 (7 data).
        // 6 + 7 = 13 < 20, so a single CF can never complete this message —
        // asserting BeNull() after one CF would pass even if the stale
        // reassembly were still alive. Two CFs (6 + 7 + 7 = 20) do complete
        // it, so the assertion actually distinguishes "dropped" from "kept".
        InjectConsecutiveFrame(iso, sequence: 1, chunk: new byte[] { 7, 8, 9, 10, 11, 12, 13 });
        InjectConsecutiveFrame(iso, sequence: 2, chunk: new byte[] { 14, 15, 16, 17, 18, 19, 20 });

        await Task.Delay(100);
        receivedPayload.Should().BeNull(
            "CFs arriving after N_Cr expired must not complete the stale reassembly");
    }

    [Fact]
    public async Task SendMultiFrameAsync_NoFlowControl_Throws_Timeout_Before_Default_5s()
    {
        var sink = new ObservableCollection<byte[]>();
        var iso = NewLayer(sink);

        // Configure N_Bs=200ms via the new property.
        iso.FlowControlTimeout = TimeSpan.FromMilliseconds(200);

        var payload = new byte[30];
        var sw = Stopwatch.StartNew();

        Func<Task> act = async () =>
            await iso.SendMessageAsync(payload, CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>();
        sw.Stop();

        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1),
            "with N_Bs=200ms the layer must give up well before the hardcoded 5s");
    }

    /// <summary>
    /// Regression for code-review finding M-3: N_Cr watchdog must also fire
    /// when the very first CF after an FF never arrives (the old guard
    /// <c>_rxExpectedSequence &gt; 1</c> blocked the watchdog in this case).
    /// </summary>
    [Fact]
    public async Task HandleFirstFrame_Timeout_Without_Any_CF_Resets_Reassembly()
    {
        var sink = new ObservableCollection<byte[]>();
        var iso = NewLayer(sink);
        iso.ReceiveTimeout = TimeSpan.FromMilliseconds(120);

        // Inject an FF and never send any CF — the FF's first CF never arrives.
        // Without the fix, _rxInProgress stays true forever and the second FF
        // (with valid CFs) is silently rejected by the stuck reassembly state.
        InjectFirstFrame(iso, totalLength: 20, firstChunk: new byte[] { 1, 2, 3, 4, 5, 6 });

        // Subscribe after the stuck FF so we can verify the *new* FF reassembles.
        byte[]? receivedPayload = null;
        var done = new TaskCompletionSource();
        iso.MessageReceived += bytes =>
        {
            receivedPayload = bytes;
            done.TrySetResult();
        };

        // Wait past N_Cr so the watchdog fires and clears the stuck state.
        await Task.Delay(250);

        // Inject a fresh FF(10) + CF1(4) — MessageReceived MUST fire with the new payload.
        InjectFirstFrame(iso, totalLength: 10, firstChunk: new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF });
        InjectConsecutiveFrame(iso, sequence: 1, chunk: new byte[] { 0x11, 0x22, 0x33, 0x44 });

        var completed = await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(1)));
        completed.Should().Be(done.Task,
            "after N_Cr watchdog fires for a stalled FF, the layer must accept the next FF and reassemble");
        receivedPayload.Should().Equal(0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x11, 0x22, 0x33, 0x44);
    }

    /// <summary>
    /// v1.2.13 PATCH Item 1: regression test for the watchdog CTS race.
    /// Without the WatchdogHandle ref-count fix, repeatedly restarting the
    /// N_Cr watchdog mid-disposal could observe the watchdog callback
    /// clearing _rxBuffer of a STILL-IN-PROGRESS reassembly, dropping the
    /// payload and emitting MessageReceived=null. With the fix, the buffer
    /// must survive the watchdog churn and the second message reassembles
    /// in full.
    /// </summary>
    [Fact]
    public async Task HandleConsecutiveFrame_During_Watchdog_Disposal_Does_Not_Corrupt_Buffer()
    {
        var sink = new ObservableCollection<byte[]>();
        var iso = NewLayer(sink);
        iso.ReceiveTimeout = TimeSpan.FromMilliseconds(80);

        // Round 1: FF(20) with first chunk only, then quickly fire a fresh FF
        // (also length=20). The first FF's CF1 never arrives; the first
        // watchdog will time out at ~80ms; meanwhile the second FF races in.
        InjectFirstFrame(iso, totalLength: 20, firstChunk: new byte[] { 1, 2, 3, 4, 5, 6 });

        // Immediately inject a SECOND FF (length=20). This forces
        // StartReceiveWatchdog to be re-armed while the FIRST watchdog's
        // CTS is being CancelReceiveWatchdog'd by HandleFirstFrame.
        await Task.Delay(5);
        InjectFirstFrame(iso, totalLength: 20, firstChunk: new byte[] { 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5 });

        // Subscribe to MessageReceived so we can assert the SECOND payload
        // reassembles cleanly despite the first watchdog being in-flight.
        byte[]? received = null;
        var done = new TaskCompletionSource();
        iso.MessageReceived += bytes => { received = bytes; done.TrySetResult(); };

        // Complete the second message with CF1 + CF2.
        InjectConsecutiveFrame(iso, sequence: 1, chunk: new byte[] { 0xB0, 0xB1, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6 });
        InjectConsecutiveFrame(iso, sequence: 2, chunk: new byte[] { 0xC0, 0xC1, 0xC2, 0xC3, 0xC4, 0xC5, 0xC6 });

        var completed = await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(2)));
        completed.Should().Be(done.Task,
            "the second FF must reassemble in full despite the first watchdog churn");
        received.Should().Equal(
            0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5,
            0xB0, 0xB1, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6,
            0xC0, 0xC1, 0xC2, 0xC3, 0xC4, 0xC5, 0xC6);

        // Assert the deferred-Dispose path was actually taken at least
        // once during this churn. The Increment in CancelReceiveWatchdog
        // fires synchronously on every re-arm (FF1→FF2 in this test
        // triggers at least one Cancel), so the counter must be > 0.
        // This catches a silent regression where the test passes on
        // timing but the deferred-Dispose code path is no longer
        // exercised (e.g. someone replaces the ThreadPool.QueueUserWorkItem
        // with a synchronous Dispose).
        iso._watchdogDisposalDeferredCount.Should().BeGreaterThan(0,
            "the watchdog CTS must have been deferred to ThreadPool for Dispose (race-fix path)");
    }

    /// <summary>
    /// v1.2.13 PATCH (pre-ship review HIGH — code clarity, not bug repro):
    /// CONTRACT test for the FF→FF reassembly-after-Timer scenario.
    /// <para>
    /// The pre-ship code-reviewer flagged that the Register callback's
    /// Generation-only check was a potential FF→FF race. After code
    /// exploration we found this is not a live bug: CancellationToken.Register
    /// callbacks fire SYNCHRONOUSLY inside <c>CancellationTokenSource.Cancel()</c>,
    /// so when HandleFirstFrame's CancelReceiveWatchdog cancels the old FF's
    /// CTS, the late callback runs immediately on the calling thread with
    /// <c>_rxWatchdog == null</c> (already nulled under _rxLock before Cancel).
    /// The existing <c>_rxWatchdog?.Generation</c> check correctly short-circuits
    /// via the null-conditional operator.
    /// </para>
    /// <para>
    /// However the production code now uses an explicit
    /// <c>ReferenceEquals(_rxWatchdog, handle)</c> guard (replacing the older
    /// null + Generation pair; the generation counter derived from
    /// <c>_rxExpectedSequence</c>, which wraps with &amp; 0x0F, so it could
    /// collide with a stale callback).
    /// This test pins the contract that FF2 reassembles in full after the
    /// FF1 Timer has fired — i.e. the layer survives the FF→FF Timer churn
    /// and accepts a fresh FF without state corruption. If a future change
    /// removes the identity guard entirely (e.g. someone replaces it with a
    /// check that does NOT short-circuit for a superseded handle), the test
    /// will catch the regression.
    /// </para>
    /// <para>
    /// Test timeline: T=0 inject FF1 (Timer fires at T=50ms); T=5ms inject FF2
    /// (CancelReceiveWatchdog nulls _rxWatchdog, cancels H1.CTS — callback
    /// fires synchronously with null short-circuit); T≈85ms (after FF1's
    /// natural Timer fire window) inject FF2's completing CFs. FF2 must
    /// reassemble with byte-exact payload.
    /// </para>
    /// </summary>
    [Fact]
    public async Task HandleFirstFrame_After_FirstFrame_Timer_Fired_Does_Not_Get_Buffer_Cleared_By_Late_Timer_Callback()
    {
        var sink = new ObservableCollection<byte[]>();
        var iso = NewLayer(sink);
        // Short N_Cr so the Timer reliably fires inside the test budget.
        iso.ReceiveTimeout = TimeSpan.FromMilliseconds(50);

        // T=0: inject FF1 (length=20). FF1's N_Cr watchdog is armed as
        // H1 (Gen=1). No CF arrives — Timer will fire at ~50ms.
        InjectFirstFrame(iso, totalLength: 20, firstChunk: new byte[] { 1, 2, 3, 4, 5, 6 });

        // T=5ms: Timer has NOT yet fired (50ms timeout). Inject FF2.
        // HandleFirstFrame → CancelReceiveWatchdog sets _rxWatchdog=null,
        // then Cancel(H1.Cts) synchronously fires H1's Register callback on
        // the test thread (callback takes _rxLock, sees a different handle,
        // short-circuits). HandleFirstFrame then installs H2 (Gen=1).
        await Task.Delay(5);

        // Lengthen N_Cr BEFORE installing FF2's watchdog. H1 was already
        // armed at 50 ms and stays armed (that's what this test is about),
        // but H2 must outlive the 80 ms window below — otherwise FF2 would
        // legitimately time out and the assertions would be testing N_Cr
        // expiry instead of stale-callback isolation. (Pre-fix, N_Cr was
        // never armed at all, so this test passed for the wrong reason.)
        iso.ReceiveTimeout = TimeSpan.FromSeconds(2);
        InjectFirstFrame(iso, totalLength: 20, firstChunk: new byte[] { 0xD0, 0xD1, 0xD2, 0xD3, 0xD4, 0xD5 });

        byte[]? received = null;
        var done = new TaskCompletionSource();
        iso.MessageReceived += bytes => { received = bytes; done.TrySetResult(); };

        // Wait past FF1's natural Timer fire window (T=50ms from FF1, which
        // is T=45ms from FF2's HandleFirstFrame). FF1's Timer fires on a
        // threadpool thread at T=50ms and attempts to Cancel H1.Cts — but
        // H1.Cts is already cancelled (by HandleFirstFrame at T=5ms), so
        // Cancel is a no-op and the callback does NOT re-fire. This is the
        // safe path: the production callback only ever runs once per H1,
        // synchronously inside HandleFirstFrame's Cancel().
        await Task.Delay(80);

        // Complete FF2: CF1 (7 bytes) + CF2 (7 bytes) = 14 more bytes. With
        // FF2's first chunk (6) the total is 20. If FF2's state was corrupted
        // by an out-of-spec callback path (e.g. someone refactors the
        // Register/Dispose ordering), HandleConsecutiveFrameLocked returns
        // null and MessageReceived never fires.
        InjectConsecutiveFrame(iso, sequence: 1, chunk: new byte[] { 0xE0, 0xE1, 0xE2, 0xE3, 0xE4, 0xE5, 0xE6 });
        InjectConsecutiveFrame(iso, sequence: 2, chunk: new byte[] { 0xF0, 0xF1, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6 });

        var completed = await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(2)));
        completed.Should().Be(done.Task,
            "FF2 must reassemble in full after FF1's Timer has fired: the null-state guard in the Register callback must prevent the late callback from disturbing the new FF's _rxInProgress / _rxBuffer");

        received.Should().Equal(
            0xD0, 0xD1, 0xD2, 0xD3, 0xD4, 0xD5,
            0xE0, 0xE1, 0xE2, 0xE3, 0xE4, 0xE5, 0xE6,
            0xF0, 0xF1, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6);
    }

    // ========================================================================
    // v1.2.12 PATCH Item 2: async Task callback + SemaphoreSlim serialization.
    // The production code path now passes a Func<CanFrame, Task> to the layer
    // (so the SDK read thread never blocks on .AsTask().Wait()). These tests
    // exercise the new ctor overload + the FF/CF serialization contract.
    // ========================================================================

    private static CanIdConfig DefaultAsyncConfig
        => new() { RequestId = 0x7E0, ResponseId = 0x7E8 };

    /// <summary>
    /// RED: a Func&lt;CanFrame, Task&gt; send callback must be awaitable so the layer
    /// does not block the SDK read thread on fire-and-forget sends.
    /// </summary>
    [Fact]
    public async Task SendMultiFrameAsync_Uses_Awaited_SendFrame_Callback()
    {
        var sendCalled = false;
        var tcs = new TaskCompletionSource();
        var sendFrame = new Func<CanFrame, Task>(frame =>
        {
            sendCalled = true;
            return tcs.Task;
        });

        var layer = new IsoTpLayer(DefaultAsyncConfig, sendFrame);

        var payload = new byte[3000]; // forces FF + multiple CF
        var sendTask = layer.SendMessageAsync(payload, CancellationToken.None);

        // Yield so the layer can start emitting FF; the layer must await the
        // user-supplied task rather than completing synchronously.
        await Task.Yield();
        await Task.Delay(50);
        sendCalled.Should().BeTrue("the layer must invoke the async send callback");

        // Allow the rest of the multi-frame sequence to run (we'll wait for FC).
        tcs.SetResult();
        // Inject FC(BS=0) so all CFs emit.
        InjectFlowControl(layer, blockSize: 0, stMin: 0);
        await sendTask.WaitAsync(TimeSpan.FromSeconds(2));
    }

    /// <summary>
    /// v1.2.13 PATCH Item 5: a send-callback failure on the FF must
    /// (a) log at Error (preserves the v1.2.12 Item 2 behaviour) and
    /// (b) propagate as IsoTpSendFailedException so the caller (UDS layer
    /// or AppHostBuilder outer catch) can distinguish send-failure from
    /// transport/routing-failure. The Exception arm now throws instead of
    /// swallowing.
    /// </summary>
    [Fact]
    public async Task SendMultiFrameAsync_Send_Exception_Propagates_As_IsoTpSendFailedException()
    {
        var logger = new CountingLogger<IsoTpLayer>();
        // Use a callback that fails on the FF only and succeeds for the rest
        // (CFs). This drives the FF-exception logging path without tripping
        // the FC-wait timeout.
        var sendFrame = new Func<CanFrame, Task>(frame =>
        {
            // FF frame starts with 0x1_; the layer encodes FF with 0x10..0x1F.
            byte pci = frame.Data.Span[0];
            if ((pci & 0xF0) == 0x10)
                throw new InvalidOperationException("sdk down");
            return Task.CompletedTask;
        });
        var layer = new IsoTpLayer(DefaultAsyncConfig, sendFrame, logger);

        var payload = new byte[3000];

        Func<Task> act = () => layer.SendMessageAsync(payload, CancellationToken.None);
        await act.Should().ThrowAsync<IsoTpSendFailedException>(
            "send-callback exceptions on the FF must propagate as IsoTpSendFailedException");
        logger.ErrorCount.Should().BeGreaterThan(0,
            "send-callback exceptions must still be logged at Error level");

        // v1.2.14 PATCH Task 2: close the producer-only gap on SendFailureCount.
        // v1.2.13 PATCH Item 5 spec'd this assert but the ship commit omitted it.
        Assert.Equal(1, layer.SendFailureCount);
    }

    /// <summary>
    /// v1.2.14 PATCH Task 1: regression test for the _txWaitingForFc leak
    /// introduced by v1.2.13 PATCH Item 5 throw path. The flag is set to
    /// true at the start of SendMultiFrameAsync (line 367) and only cleared
    /// by HandleFlowControl on FC arrival — but with the v1.2.13 throw path,
    /// any SendCanFrameAsync failure escapes via finally without clearing
    /// the flag. The flag's only behavioral reader is WaitForFlowControlAsync's
    /// fast-path early-return (line 471), which SendMultiFrameAsync
    /// neutralizes by setting the flag right before calling. The leak is
    /// therefore defensive correctness: it preserves an invariant
    /// ("flag accurately reflects transport state") that future refactors may
    /// rely on. Without the finally reset, the flag stays true across
    /// throws; with it, the flag returns to false and the layer is fully
    /// reset for the next transport.
    /// </summary>
    [Fact]
    public async Task SendMultiFrameAsync_After_SendFailure_Resets_TxWaitingForFc()
    {
        // Use a callback that always fails on FF. _sendGate is released
        // by the finally, but _txWaitingForFc is NOT cleared by current
        // (pre-fix) production code — that's the leak we're testing for.
        var sendFrame = new Func<CanFrame, Task>(_ =>
            throw new InvalidOperationException("sdk down"));
        var layer = new IsoTpLayer(DefaultAsyncConfig, sendFrame, NullLogger<IsoTpLayer>.Instance);

        var payload = new byte[3000]; // forces multi-frame
        Func<Task> act = () => layer.SendMessageAsync(payload, CancellationToken.None);
        await act.Should().ThrowAsync<IsoTpSendFailedException>();

        // Assert the invariant: after a failing SendMultiFrameAsync, the
        // transport is fully reset and _txWaitingForFc is false. With the
        // bug, this assertion fails (flag is still true from the throw path).
        Assert.False(layer.TxWaitingForFcForTesting,
            "after SendMultiFrameAsync throws, _txWaitingForFc must be reset to false");
    }

    /// <summary>
    /// v1.2.13 PATCH Item 5: once the FF send fails, the CF burst must NOT
    /// continue. Without this, a bus-off mid-FF silently drops all subsequent
    /// CFs and the FC-wait timeout surfaces the failure (with a misleading
    /// "no FC received" diagnosis). With the fix, the FF throw aborts the
    /// multi-frame transport immediately; no CF is sent.
    /// </summary>
    [Fact]
    public async Task SendMultiFrameAsync_FirstFrame_Failure_Aborts_CF_Burst()
    {
        var sink = new ObservableCollection<byte[]>();
        var ffFailure = new InvalidOperationException("sdk down");

        var sendFrame = new Func<CanFrame, Task>(frame =>
        {
            sink.Add(frame.Data.ToArray());
            byte pci = frame.Data.Span[0];
            if ((pci & 0xF0) == 0x10) throw ffFailure; // FF only
            return Task.CompletedTask; // CF (would normally succeed)
        });
        var layer = new IsoTpLayer(DefaultAsyncConfig, sendFrame, NullLogger<IsoTpLayer>.Instance);

        var payload = new byte[3000]; // forces FF + ~429 CFs
        Func<Task> act = () => layer.SendMessageAsync(payload, CancellationToken.None);
        await act.Should().ThrowAsync<IsoTpSendFailedException>();

        // The single sent frame must be the FF (PCI 0x10..0x1F); no CFs (PCI 0x20..0x2F).
        sink.Should().ContainSingle(
            f => (f[0] & 0xF0) == 0x10,
            "only the FF should have hit the wire; the FF failure aborts before any CF");
        sink.Should().NotContain(f => (f[0] & 0xF0) == 0x20,
            "no CF must be sent after the FF failed");
    }

    /// <summary>
    /// Minimal hand-rolled logger spy — counts how many times each level was used.
    /// Avoids taking a dependency on NSubstitute just for one assertion.
    /// </summary>
    private sealed class CountingLogger<T> : ILogger<T>
    {
        public int ErrorCount { get; private set; }
        public int WarnCount { get; private set; }

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error) ErrorCount++;
            if (logLevel == LogLevel.Warning) WarnCount++;
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }

    /// <summary>
    /// RED: two concurrent <see cref="IsoTpLayer.SendMessageAsync"/> invocations
    /// must not interleave — the FF of the first transport is observed before
    /// the FF of the second transport is observed. The SemaphoreSlim(1,1)
    /// inside <c>SendMultiFrameAsync</c> enforces this. The test is
    /// deterministic: it blocks the first FF callback on a TCS and asserts
    /// the second FF has NOT been observed while the first is still gated.
    /// If the SemaphoreSlim is removed, the second FF will be observed
    /// concurrently with the first and the test will FAIL.
    /// </summary>
    [Fact]
    public async Task Concurrent_SendMultiFrameAsync_Are_Serialized()
    {
        // TCS that gates the first FF callback. The first transport parks
        // here until we explicitly release it.
        var firstFfRelease = new TaskCompletionSource();
        // TCS that lets the second transport's FF callback signal its
        // observation back to the test.
        var secondFfSeenTcs = new TaskCompletionSource();

        bool firstFfObserved = false;
        bool secondFfObserved = false;
        var ffOrderGate = new object();

        var sendFrame = new Func<CanFrame, Task>(frame =>
        {
            // FF = first byte 0x1_. Encode the magic from the FF payload
            // bytes 2..5 (first chunk of the user message).
            byte pci = frame.Data.Span[0];
            if ((pci & 0xF0) != 0x10)
                return Task.CompletedTask;

            int magic = BitConverter.ToInt32(frame.Data.Span.Slice(2, 4));

            if (magic == unchecked((int)0x1111_1111))
            {
                // First transport's FF: set the flag and park on TCS so the
                // second transport's FF callback has a window to run.
                lock (ffOrderGate)
                {
                    firstFfObserved = true;
                }
                return firstFfRelease.Task;
            }
            else
            {
                // Second transport's FF: record observation and signal.
                lock (ffOrderGate)
                {
                    secondFfObserved = true;
                }
                secondFfSeenTcs.TrySetResult();
                return Task.CompletedTask;
            }
        });

        var layer = new IsoTpLayer(DefaultAsyncConfig, sendFrame);

        var payload1 = new byte[3000];
        var payload2 = new byte[3000];
        BitConverter.GetBytes(0x1111_1111).CopyTo(payload1, 0);
        BitConverter.GetBytes(0x2222_2222).CopyTo(payload2, 0);

        var task1 = layer.SendMessageAsync(payload1, CancellationToken.None);
        var task2 = layer.SendMessageAsync(payload2, CancellationToken.None);

        // Wait until the first FF callback has been entered. Both tasks are
        // racing for the gate; the first to grab it parks on firstFfRelease.
        var firstDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (DateTime.UtcNow < firstDeadline)
        {
            lock (ffOrderGate)
            {
                if (firstFfObserved) break;
            }
            await Task.Delay(5);
        }
        lock (ffOrderGate)
        {
            firstFfObserved.Should().BeTrue(
                "first transport's FF callback must be invoked (it parked on firstFfRelease)");
        }

        // Give the second task enough wall-clock time to acquire the gate
        // (if it ever will) and run its FF callback. Without serialization,
        // the second FF fires here and secondFfObserved becomes true.
        // With serialization, the second task is blocked at _sendGate and
        // the FF callback never runs.
        await Task.Delay(300);
        lock (ffOrderGate)
        {
            secondFfObserved.Should().BeFalse(
                "while the first transport is parked in its FF callback, the second transport's FF must NOT yet be observed (the SemaphoreSlim gate is the only thing serializing them)");
        }

        // Release the first transport; the gate releases and the second
        // transport's FF fires. Simultaneously start pumping FCs so the
        // first transport doesn't time out (DefaultFlowControlTimeout=1s).
        firstFfRelease.SetResult();

        // Wait until second FF is observed (the gate released + FF callback
        // ran). Cap at 2s.
        var secondDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (DateTime.UtcNow < secondDeadline)
        {
            lock (ffOrderGate)
            {
                if (secondFfObserved) break;
            }
            await Task.Delay(5);
            // Pump FCs concurrently so the first transport can complete
            // its multi-frame sequence while we wait for the second FF.
            InjectFlowControl(layer, blockSize: 0, stMin: 0);
        }
        lock (ffOrderGate)
        {
            secondFfObserved.Should().BeTrue(
                "after releasing the first transport's FF gate, the second transport's FF must be observed");
        }

        // Drain FCs so both transports complete cleanly (BS=0, one FC each).
        // We give the loop a generous budget and a per-iteration FC injection;
        // whichever transport is next through the gate gets the FC it needs.
        // WaitAsync returns a task that faults on timeout (TimeoutException);
        // we surface that as a test failure rather than a confusing
        // RanToCompletion-vs-Faulted mismatch.
        try
        {
            // Drive the loop until both transports finish. The test's main
            // assertion is the serialization gate above; this is cleanup.
            var drainDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (DateTime.UtcNow < drainDeadline
                && (!task1.IsCompleted || !task2.IsCompleted))
            {
                await Task.Delay(10);
                InjectFlowControl(layer, blockSize: 0, stMin: 0);
            }

            await task1.WaitAsync(TimeSpan.FromSeconds(5));
            await task2.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            // Surface the underlying task exception if any.
            if (task1.IsFaulted) throw task1.Exception!;
            if (task2.IsFaulted) throw task2.Exception!;
            throw new TimeoutException(
                $"drain loop exceeded 30s budget: task1.IsCompleted={task1.IsCompleted}, task2.IsCompleted={task2.IsCompleted}");
        }

        task1.Status.Should().Be(TaskStatus.RanToCompletion);
        task2.Status.Should().Be(TaskStatus.RanToCompletion);
    }

    /// <summary>
    /// RED (review finding M-6): a small (≤7 byte) payload sent through the
    /// async-callback constructor must go through the async send path. The
    /// previous <c>SendSingleFrame</c> → <c>SendCanFrame</c> sync path
    /// silently dropped SF frames when only the async callback was wired
    /// (<c>_sendFrame</c> was null, <c>_sendFrame?.Invoke()</c> was a no-op).
    /// </summary>
    [Fact]
    public async Task SingleFrame_Via_AsyncCtor_Goes_Through_SendCanFrameAsync()
    {
        var sendCalled = false;
        var observedIds = new List<uint>();
        var sendFrame = new Func<CanFrame, Task>(frame =>
        {
            sendCalled = true;
            lock (observedIds) { observedIds.Add(frame.Id.Raw); }
            return Task.CompletedTask;
        });

        var layer = new IsoTpLayer(DefaultAsyncConfig, sendFrame);

        // 4 bytes → single frame path (<=7).
        var payload = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        await layer.SendMessageAsync(payload, CancellationToken.None);

        sendCalled.Should().BeTrue(
            "the single-frame async ctor path must invoke the async send callback (M-6 regression guard)");
        lock (observedIds)
        {
            observedIds.Should().HaveCount(1);
            observedIds[0].Should().Be(0x7E0,
                "single-frame send must use the configured RequestId");
        }
    }

    /// <summary>
    /// txCanId override: when explicitly provided, SendCanFrameAsync must use txCanId
    /// instead of RequestId. This is required for ECU simulators where the send CAN ID
    /// differs from the default RequestId.
    /// </summary>
    [Fact]
    public async Task SingleFrame_With_TxCanId_Override_Sends_On_TxCanId()
    {
        var observedIds = new List<uint>();
        var sendFrame = new Func<CanFrame, Task>(frame =>
        {
            lock (observedIds) { observedIds.Add(frame.Id.Raw); }
            return Task.CompletedTask;
        });

        // txCanId = ResponseId (0x7E8) — ECU simulator scenario
        var layer = new IsoTpLayer(DefaultAsyncConfig, sendFrame, logger: null, txCanId: 0x7E8);

        var payload = new byte[] { 0x3E, 0x00 }; // TesterPresent
        await layer.SendMessageAsync(payload, CancellationToken.None);

        lock (observedIds)
        {
            observedIds.Should().HaveCount(1);
            observedIds[0].Should().Be(0x7E8,
                "txCanId override must be used for sending, not RequestId");
        }
    }

    // ========================================================================
    // v1.2.12 PATCH Item 3: try/catch around MessageReceived invoke.
    // The previous HandleConsecutiveFrame released _rxLock via Monitor.Exit
    // before invoking the handler, then re-entered via Monitor.Enter in finally.
    // When the handler threw, the exception propagated AND the lock-state
    // (already nulled in the lock-protected block) was inconsistent. The fix
    // is to NOT release the lock; instead, snapshot the assembled message
    // under the lock and invoke the handler outside the lock with try/catch.
    // ========================================================================

    private static CanFrame MakeFfFrame(uint id, int totalLength, byte[] firstChunk)
        => new(new CanId(id, FrameFormat.Standard),
               new IsoTpFrame(IsoTpFrameType.First, length: totalLength, data: firstChunk).Encode(),
               FrameFlags.None, default, default);

    private static CanFrame MakeCfFrame(uint id, byte sequence, byte[] chunk)
        => new(new CanId(id, FrameFormat.Standard),
               new IsoTpFrame(IsoTpFrameType.Consecutive, sequenceOrStatus: sequence, data: chunk).Encode(),
               FrameFlags.None, default, default);

    /// <summary>
    /// Build a layer that uses the async ctor (so the logger is wired) with
    /// a no-op send callback. Receive-path tests don't actually send.
    /// </summary>
    private static IsoTpLayer NewAsyncLayer(ILogger<IsoTpLayer> logger, uint respId = RespId)
        => new(new CanIdConfig { RequestId = ReqId, ResponseId = respId },
               _ => Task.CompletedTask,
               logger);

    [Fact]
    public void HandleFirstFrame_AsyncCtor_EmitsFlowControlFrame()
    {
        // Regression (v1.2.15) — the RX-side counterpart of the v1.2.12 "M-6"
        // single-frame fix. SendFlowControl used the sync-only SendCanFrame and
        // therefore emitted NOTHING when the layer was built with the async ctor
        // (the production default), stalling every multi-frame receive until the
        // ECU's N_Bs timeout.
        var sent = new List<byte[]>();
        var layer = new IsoTpLayer(
            new CanIdConfig { RequestId = ReqId, ResponseId = RespId },
            frame => { lock (sent) sent.Add(frame.Data.ToArray()); return Task.CompletedTask; });

        layer.ProcessFrame(MakeFfFrame(RespId, 50, new byte[] { 1, 2, 3, 4, 5, 6 }));

        // FC is dispatched fire-and-forget from the synchronous RX path.
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            lock (sent) { if (sent.Count > 0) break; }
            Thread.Sleep(5);
        }

        byte[] fc;
        lock (sent) { fc = sent.Count > 0 ? sent[0] : Array.Empty<byte>(); }
        fc.Should().NotBeEmpty("the async-ctor path must emit a Flow Control frame after a First Frame");
        (fc[0] & 0xF0).Should().Be(0x30, "byte 0 must be the Flow Control PCI (0x3N, N=0 ContinueToSend)");

        layer.Dispose();
    }

    [Fact]
    public void HandleFirstFrame_SyncCtor_StillEmitsFlowControlFrame()
    {
        // Companion guard: the legacy Action<CanFrame> ctor path must keep
        // emitting the FC synchronously (no regression from the async routing).
        var sent = new ObservableCollection<byte[]>();
        var layer = NewLayer(sent);

        layer.ProcessFrame(MakeFfFrame(RespId, 50, new byte[] { 1, 2, 3, 4, 5, 6 }));

        sent.Should().ContainSingle("the sync-ctor path must emit the FC frame synchronously");
        (sent[0][0] & 0xF0).Should().Be(0x30);

        layer.Dispose();
    }

    [Fact]
    public void MessageReceived_Handler_Throws_Does_Not_Corrupt_State()
    {
        // CountingLogger tracks ErrorCount without an NSubstitute dependency.
        var logger = new CountingLogger<IsoTpLayer>();
        var layer = NewAsyncLayer(logger);
        layer.MessageReceived += new Action<byte[]>(_ => throw new InvalidOperationException("subscriber down"));

        // Drive an FF(50) + enough CFs to complete the first message.
        // FF carries 6 bytes, each CF up to 7 bytes. For 50 bytes:
        // 6 + 7*6 + 2 = 50 → 6 full CFs (SN 1..6) + 1 short CF (SN 7, 2 bytes).
        // First CF after FF must use sequence number 1 (per the layer's
        // `_rxExpectedSequence = 1` initialization in HandleFirstFrame).
        layer.ProcessFrame(MakeFfFrame(RespId, 50, new byte[] { 1, 2, 3, 4, 5, 6 }));
        for (byte sn = 1; sn <= 6; sn++)
            layer.ProcessFrame(MakeCfFrame(RespId, sn, new byte[7]));
        layer.ProcessFrame(MakeCfFrame(RespId, 7, new byte[2])); // completes; handler throws

        // Subsequent frame must NOT throw (state not corrupt — _rxInProgress was reset).
        Action act = () => layer.ProcessFrame(MakeFfFrame(RespId, 8, new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF }));
        act.Should().NotThrow(
            "after handler throw on the previous complete message, the layer must accept a fresh FF (lock state must not be wedged)");
    }

    [Fact]
    public void MessageReceived_Handler_Throws_Is_Logged_And_Not_Propagated()
    {
        var logger = new CountingLogger<IsoTpLayer>();
        var layer = NewAsyncLayer(logger);
        layer.MessageReceived += new Action<byte[]>(_ => throw new InvalidOperationException("subscriber down"));

        // 8-byte message: FF(6) + 1 CF(2) — single CF (SN 1) completes reassembly.
        layer.ProcessFrame(MakeFfFrame(RespId, 8, new byte[] { 1, 2, 3, 4, 5, 6 }));
        Action act = () => layer.ProcessFrame(MakeCfFrame(RespId, 1, new byte[] { 0xAA, 0xBB }));
        act.Should().NotThrow(
            "handler exceptions must be caught and logged, not propagated to the receive thread");
        logger.ErrorCount.Should().BeGreaterThan(0,
            "the handler exception must be logged at Error level (event id 3002)");
    }

    [Fact]
    public void MessageReceived_Next_Frame_After_Handler_Throw_Works()
    {
        var logger = new CountingLogger<IsoTpLayer>();
        var layer = NewAsyncLayer(logger);
        var calls = 0;
        layer.MessageReceived += _ =>
        {
            calls++;
            if (calls == 1) throw new InvalidOperationException("first subscriber down");
        };

        // First message: 8-byte payload → handler throws on first invocation.
        layer.ProcessFrame(MakeFfFrame(RespId, 8, new byte[] { 1, 2, 3, 4, 5, 6 }));
        layer.ProcessFrame(MakeCfFrame(RespId, 1, new byte[] { 0xAA, 0xBB })); // completes; throws

        // Second message: 8-byte payload → handler called the second time.
        layer.ProcessFrame(MakeFfFrame(RespId, 8, new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF }));
        layer.ProcessFrame(MakeCfFrame(RespId, 1, new byte[] { 0x11, 0x22 })); // completes; no throw

        calls.Should().Be(2,
            "the handler must be invoked for both reassembled messages despite throwing on the first");
    }

    // ========================================================================
    // v1.2.12 PATCH Item 8: HandleFirstFrame must reject FF length > MaxMessageLength
    // (4095) before allocating a 4 KB+ buffer. Otherwise a malicious / fuzz ECU
    // can drive the host into OOM via repeated crafted FFs.
    //
    // Note: IsoTpFrame.Encode() truncates the length field to 12 bits (the
    // ISO-TP spec's range), so to simulate a malformed frame with length >
    // 4095 we hand-craft raw CAN bytes (an attacker on the bus can do this).
    // ========================================================================

    /// <summary>
    /// Build a raw CAN frame with a FirstFrame PCI carrying the requested
    /// 12-bit length. Used to simulate malformed FFs the encoder refuses.
    /// </summary>
    private static CanFrame MakeRawFfFrame(uint id, int length)
    {
        // FF PCI byte 0 = 0x10 | (length >> 8 & 0x0F). Byte 1 = length & 0xFF.
        // Caller is responsible for keeping length ≤ 0xFFF (12 bits).
        var data = new byte[8];
        data[0] = (byte)(0x10 | ((length >> 8) & 0x0F));
        data[1] = (byte)(length & 0xFF);
        return new CanFrame(new CanId(id, FrameFormat.Standard), data, FrameFlags.None, default, default);
    }

    /// <summary>
    /// RED: FF with length = 4095 (boundary value, exactly MaxMessageLength)
    /// must be accepted without throwing — the FF length check must use a
    /// strict `>` comparison, not `>=`.
    /// </summary>
    [Fact]
    public void HandleFirstFrame_Accepts_Length_4095()
    {
        var logger = new CountingLogger<IsoTpLayer>();
        var layer = NewAsyncLayer(logger);

        // 4095 byte total length. First chunk is empty — HandleFirstFrame
        // will start a Flow Control cycle and wait for CFs.
        var act = () => layer.ProcessFrame(MakeRawFfFrame(RespId, 4095));
        act.Should().NotThrow("length = MaxMessageLength (4095) is the largest legal value");

        logger.WarnCount.Should().Be(0, "valid length must not trigger the length-too-large Warning");
        logger.ErrorCount.Should().Be(0);
    }

    /// <summary>
    /// RED: a flood of max-length FirstFrames (4095 bytes — the largest value
    /// the 12-bit FF length field can encode) must NOT OOM the layer. Before
    /// the HandleFirstFrame length guard landed, a flood of 4 KB FFs would
    /// repeatedly allocate 4 KB buffers and wedge the receive state.
    /// <para>
    /// Note: the test name "Length_4096" reflects the attack class (one over
    /// MaxMessageLength), but 4096 itself cannot be encoded in a 12-bit FF
    /// length field (max 4095), so the test body uses 4095 as the largest
    /// reachable size and repeats it. The actual "length &gt;
    /// MaxMessageLength" guard sits in
    /// <c>IsoTpLayer.HandleFirstFrame</c> as defense-in-depth (see
    /// <see cref="IsoTpLayer"/>) and is not reachable through
    /// <see cref="IsoTpFrame"/> alone; the decoder boundary test is in
    /// <c>IsoTpFrameTests.DecodeFirstFrame_Throws_On_Length_Below_Minimum</c>.
    /// </para>
    /// </summary>
    [Fact]
    public void HandleFirstFrame_Rejects_Length_4096_No_Buffer_Allocated()
    {
        var logger = new CountingLogger<IsoTpLayer>();
        var layer = NewAsyncLayer(logger);

        // 4096 cannot fit in the 12-bit FF length field (max 4095). A fuzz
        // attacker would craft raw bytes that the encoder refuses — to simulate
        // the threat we feed a frame with the maximum 12-bit length (4095)
        // AND verify the layer accepts without OOM. The > 4095 case is covered
        // by IsoTpFrameTests.DecodeFirstFrame_Throws_On_Length_Below_Minimum.
        var accepted = () => layer.ProcessFrame(MakeRawFfFrame(RespId, 4095));
        accepted.Should().NotThrow();

        // The actual attack is "repeated 4 KB allocations" via repeated FFs.
        // Without the watchdog / state reset, a flood of 4-KB FFs wedges the
        // receive state. Verify the layer can absorb many FFs in sequence.
        for (int i = 0; i < 10; i++)
        {
            var flood = () => layer.ProcessFrame(MakeRawFfFrame(RespId, 4095));
            flood.Should().NotThrow();
        }
        logger.ErrorCount.Should().Be(0, "no errors expected for repeated legal-max FFs");
    }

    /// <summary>
    /// RED: a malformed FF (decode failure) must not leave the receive state
    /// in a stuck condition. The Encode layer caps the FF length to 12 bits,
    /// so a length-overflow can only be injected via raw bytes — but the
    /// decode-time rejection (length &lt; 8 invariant) is the same code path
    /// and exercises the same "drop without poisoning state" contract.
    /// After the drop, a fresh small FF must reassemble normally.
    /// </summary>
    [Fact]
    public void HandleFirstFrame_Rejection_Resets_State_For_Next_Frame()
    {
        var logger = new CountingLogger<IsoTpLayer>();
        var layer = NewAsyncLayer(logger);
        var reassembled = new List<byte[]>();
        layer.MessageReceived += msg => reassembled.Add(msg);

        // First valid FF: 8-byte payload → needs one CF to complete.
        layer.ProcessFrame(MakeFfFrame(RespId, 8, new byte[] { 0x10, 0x11, 0x12, 0x13, 0x14, 0x15 }));
        layer.ProcessFrame(MakeCfFrame(RespId, 1, new byte[] { 0xAA, 0xBB }));

        // Malformed FF: raw bytes declaring a FirstFrame with length = 0.
        // This violates the decode-time "length ≥ 8" invariant; Decode throws
        // ArgumentException, ProcessFrame propagates it, and the layer's
        // receive state must remain unchanged (the rejection happens before
        // HandleFirstFrame is even called).
        var malformed = new CanFrame(
            new CanId(RespId, FrameFormat.Standard),
            new byte[] { 0x10, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 },
            FrameFlags.None, default, default);
        var dropAct = () => layer.ProcessFrame(malformed);
        dropAct.Should().Throw<ArgumentException>("length=0 fails the FF length ≥ 8 invariant");

        // Next valid FF: 8-byte payload → needs one CF carrying exactly 2 bytes. If the
        // malformed FF had poisoned state, this would be mistaken for a CF.
        layer.ProcessFrame(MakeFfFrame(RespId, 8, new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF }));
        layer.ProcessFrame(MakeCfFrame(RespId, 1, new byte[] { 0x11, 0x22 }));

        reassembled.Should().HaveCount(2,
            "the malformed FF must not poison subsequent reassembly state");
        reassembled[1].Should().Equal(0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x11, 0x22);
    }

    // ========================================================================
    // Communication-parameters panel: IsoTpTxSnapshot read-only accessors.
    // ========================================================================

    [Fact]
    public void SnapshotTxState_Initially_Zero_Without_FlowControl()
    {
        var sink = new ObservableCollection<byte[]>();
        var iso = NewLayer(sink);

        var snap = iso.SnapshotTxState();
        snap.StMinRaw.Should().Be(0, "initial zeros before any FC — not ECU values");
        snap.BlockSize.Should().Be(0);
        snap.StMinDelay.Should().Be(TimeSpan.Zero);
        snap.WaitingForFlowControl.Should().BeFalse();
        snap.HasReceivedFlowControl.Should().BeFalse(
            "distinguishes the initial zeros from a genuine BS=0/STmin=0 Flow Control");
    }

    [Fact]
    public async Task SnapshotTxState_WaitingForFlowControl_True_While_Parked_After_FF()
    {
        var sink = new ObservableCollection<byte[]>();
        var iso = NewLayer(sink);

        var payload = new byte[30];
        var sendTask = iso.SendMessageAsync(payload, CancellationToken.None);
        await WaitForSentFramesAsync(sink, 1); // FF out

        var parked = iso.SnapshotTxState();
        parked.WaitingForFlowControl.Should().BeTrue("multi-frame send is parked in the N_Bs window");
        parked.HasReceivedFlowControl.Should().BeFalse();

        InjectFlowControl(iso, blockSize: 0, stMin: 0);
        await sendTask.WaitAsync(TimeSpan.FromSeconds(2));
        iso.SnapshotTxState().WaitingForFlowControl.Should().BeFalse("FC accepted, transport finished");
    }

    [Fact]
    public async Task SnapshotTxState_Reflects_Millisecond_StMin_And_BlockSize()
    {
        var sink = new ObservableCollection<byte[]>();
        var iso = NewLayer(sink);

        var payload = new byte[30];
        var sendTask = iso.SendMessageAsync(payload, CancellationToken.None);
        await WaitForSentFramesAsync(sink, 1);

        InjectFlowControl(iso, blockSize: 0, stMin: 0x0A); // 10 ms between CFs
        await sendTask.WaitAsync(TimeSpan.FromSeconds(5));

        var snap = iso.SnapshotTxState();
        snap.HasReceivedFlowControl.Should().BeTrue();
        snap.StMinRaw.Should().Be(0x0A);
        snap.StMinDelay.Should().Be(TimeSpan.FromMilliseconds(10));
        snap.BlockSize.Should().Be(0);
    }

    [Fact]
    public async Task SnapshotTxState_Microsecond_StMin_Decoded_Per_6_5_5_4()
    {
        var sink = new ObservableCollection<byte[]>();
        var iso = NewLayer(sink);

        var payload = new byte[10]; // FF(6) + 1 CF(4)
        var sendTask = iso.SendMessageAsync(payload, CancellationToken.None);
        await WaitForSentFramesAsync(sink, 1);

        InjectFlowControl(iso, blockSize: 0, stMin: 0xF2); // 200 µs
        await sendTask.WaitAsync(TimeSpan.FromSeconds(2));

        var snap = iso.SnapshotTxState();
        snap.StMinRaw.Should().Be(0xF2);
        snap.StMinDelay.Should().Be(TimeSpan.FromTicks(2_000), "0xF2-0xF0 = 2 × 100 µs = 200 µs = 2,000 ticks");
    }

    [Fact]
    public void Config_Returns_The_Construction_CanIdConfig()
    {
        var sink = new ObservableCollection<byte[]>();
        var config = new CanIdConfig
        {
            RequestId = 0x18FF10A2,
            ResponseId = 0x18FF10A3,
            FunctionalId = 0x18DB33F1,
            IsExtendedFrame = true
        };
        var iso = NewLayer(sink, config);

        iso.Config.Should().Be(config, "CanIdConfig is an immutable record — the exposed reference must equal it");
    }

    // ========================================================================
    // Reset(): 断连复位必须清掉整份传输状态，不能只清接收态。
    //
    // 原实现只清 _rxInProgress/_rxBuffer/watchdog/_txWaitingForFc，留下
    // _hasReceivedFc / _txBlockSize / _txStMin 等「上一台 ECU 的协商结果」。
    // 表现是：换 ECU 后通信参数面板继续显示上一台的 STmin/BS，且标注为
    // 「已收到 Flow Control」——用户会相信这个标注。
    // ========================================================================

    [Fact]
    public async Task Reset_Clears_FlowControl_Derived_Tx_State()
    {
        var sink = new ObservableCollection<byte[]>();
        var iso = NewLayer(sink);

        // 让一次多帧传输真正收到 FC(BS=2, STmin=10ms)，把 ECU 协商值写进层内。
        var sendTask = iso.SendMessageAsync(new byte[20], CancellationToken.None);
        await WaitForSentFramesAsync(sink, 1);
        InjectFlowControl(iso, blockSize: 0, stMin: 0x0A);
        await sendTask.WaitAsync(TimeSpan.FromSeconds(2));

        iso.SnapshotTxState().HasReceivedFlowControl.Should().BeTrue("前置条件：FC 已到达");
        iso.SnapshotTxState().StMinRaw.Should().Be(0x0A);

        iso.Reset();

        var snap = iso.SnapshotTxState();
        snap.HasReceivedFlowControl.Should().BeFalse(
            "断连后「是否收到过 FC」必须复位，否则面板把初始零值标成 ECU 协商值");
        snap.StMinRaw.Should().Be(0, "STmin 是上一台 ECU 的协商结果，必须清掉");
        snap.BlockSize.Should().Be(0);
        snap.StMinDelay.Should().Be(TimeSpan.Zero);
        snap.WaitingForFlowControl.Should().BeFalse();
    }

    [Fact]
    public void Reset_Abandons_In_Progress_Reassembly()
    {
        var sink = new ObservableCollection<byte[]>();
        var iso = NewLayer(sink);
        var reassembled = new List<byte[]>();
        iso.MessageReceived += msg => reassembled.Add(msg);

        // FF 声明 20 字节 → 需要两条 CF；只发 FF 就停在中途。
        InjectFirstFrame(iso, totalLength: 20, firstChunk: new byte[] { 1, 2, 3, 4, 5, 6 });
        iso.RxInProgressForTesting.Should().BeTrue("前置条件：重组进行中");

        iso.Reset();

        iso.RxInProgressForTesting.Should().BeFalse("复位必须放弃进行中的重组");

        // 迟到的 CF 不得拼出消息——否则断连前的残包会在新连接里被当成有效响应。
        // 注意：这条断言在当前实现下已经成立（_rxInProgress 是 CF 的前置守卫），
        // 它固定的是「阶段 3 的 Reconfigure 依赖 Reset 的这一契约」，不是新 bug 的回归。
        InjectConsecutiveFrame(iso, sequence: 1, chunk: new byte[] { 7, 8, 9, 10, 11, 12, 13 });
        reassembled.Should().BeEmpty("复位后旧重组的 CF 必须被丢弃，而不是接着拼");
    }

    // ========================================================================
    // 阶段 3：运行时重配（Reconfigure）。
    //
    // 关键约束：_config 与 _txCanId 必须**原子地一起换**。分别改两个字段会出现
    // 「接收用新 ResponseId 过滤、发送仍用旧 RequestId」的撕裂窗口——发出去的帧
    // ECU 不认，收回来的帧又被丢掉，现象是「改完 ID 就彻底失联」。
    // ========================================================================

    [Fact]
    public async Task Reconfigure_Changes_Send_Id_And_Frame_Format()
    {
        var sent = new ObservableCollection<CanFrame>();
        var iso = new IsoTpLayer(DefaultConfig, frame => sent.Add(frame));

        await iso.ReconfigureAsync(new CanIdConfig { RequestId = 0x714, ResponseId = 0x7E8 });

        await iso.SendMessageAsync(new byte[] { 0x3E, 0x00 }, CancellationToken.None);

        sent.Should().ContainSingle();
        sent[0].Id.Raw.Should().Be(0x714, "发送必须用新 RequestId");
        sent[0].Id.Format.Should().Be(FrameFormat.Standard);
    }

    [Fact]
    public async Task Reconfigure_Changes_Receive_Filter_To_The_New_ResponseId()
    {
        var sent = new ObservableCollection<byte[]>();
        var iso = NewLayer(sent);
        var reassembled = new List<byte[]>();
        iso.MessageReceived += msg => reassembled.Add(msg);

        await iso.ReconfigureAsync(new CanIdConfig { RequestId = 0x714, ResponseId = 0x760 });

        // 旧 ResponseId 的帧必须被丢弃。
        iso.ProcessFrame(new CanFrame(
            new CanId(RespId, FrameFormat.Standard),
            new IsoTpFrame(IsoTpFrameType.Single, data: new byte[] { 0x50, 0x02 }).Encode(),
            FrameFlags.None, default, default));
        reassembled.Should().BeEmpty("旧 ResponseId 的帧必须被新的接收过滤挡掉");

        // 新 ResponseId 的帧必须收下。
        iso.ProcessFrame(new CanFrame(
            new CanId(0x760, FrameFormat.Standard),
            new IsoTpFrame(IsoTpFrameType.Single, data: new byte[] { 0x50, 0x02 }).Encode(),
            FrameFlags.None, default, default));
        reassembled.Should().ContainSingle("新 ResponseId 的帧必须被接收");
    }

    [Fact]
    public async Task Reconfigure_Switches_To_Extended_Frame_Format()
    {
        var sent = new ObservableCollection<CanFrame>();
        var iso = new IsoTpLayer(DefaultConfig, frame => sent.Add(frame));

        await iso.ReconfigureAsync(new CanIdConfig
        {
            RequestId = 0x18DA10F1,
            ResponseId = 0x18DAF110,
            IsExtendedFrame = true
        });

        await iso.SendMessageAsync(new byte[] { 0x3E, 0x00 }, CancellationToken.None);

        sent.Should().ContainSingle();
        sent[0].Id.Raw.Should().Be(0x18DA10F1);
        sent[0].Id.Format.Should().Be(FrameFormat.Extended, "扩展帧标志必须跟着新配置一起生效");
    }

    [Fact]
    public async Task Reconfigure_Clears_Negotiated_Transport_State()
    {
        var sink = new ObservableCollection<byte[]>();
        var iso = NewLayer(sink);

        // 先让一次传输把 ECU 协商值写进层内。
        var sendTask = iso.SendMessageAsync(new byte[20], CancellationToken.None);
        await WaitForSentFramesAsync(sink, 1);
        InjectFlowControl(iso, blockSize: 0, stMin: 0x0A);
        await sendTask.WaitAsync(TimeSpan.FromSeconds(2));
        iso.SnapshotTxState().HasReceivedFlowControl.Should().BeTrue("前置条件");

        await iso.ReconfigureAsync(new CanIdConfig { RequestId = 0x714, ResponseId = 0x760 });

        iso.SnapshotTxState().HasReceivedFlowControl.Should().BeFalse(
            "换 ECU 后上一台的 STmin/BS 必须失效，否则面板标注是假的");
        iso.SnapshotTxState().StMinRaw.Should().Be(0);
    }

    [Fact]
    public async Task Reconfigure_Throws_When_A_MultiFrame_Transfer_Is_In_Flight()
    {
        var sink = new ObservableCollection<byte[]>();
        var iso = NewLayer(sink);

        // 启动一次多帧发送并停在等 FC 的位置——_sendGate 被它持有。
        var sendTask = iso.SendMessageAsync(new byte[30], CancellationToken.None);
        await WaitForSentFramesAsync(sink, 1);
        iso.SnapshotTxState().WaitingForFlowControl.Should().BeTrue("前置条件：传输在途");

        Func<Task> act = async () => await iso.ReconfigureAsync(
            new CanIdConfig { RequestId = 0x714, ResponseId = 0x760 });
        await act.Should().ThrowAsync<InvalidOperationException>(
            "多帧传输中换 ID 会让 FF 用旧 ID、CF 用新 ID，ECU 丢整包");

        iso.Config.RequestId.Should().Be(ReqId, "被拒绝的重配不得改动配置");

        // 收尾：放行传输。
        InjectFlowControl(iso);
        await sendTask.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Reconfigure_Rejects_Standard_Id_Above_11_Bits()
    {
        var sent = new ObservableCollection<byte[]>();
        var iso = NewLayer(sent);

        Func<Task> act = async () => await iso.ReconfigureAsync(
            new CanIdConfig { RequestId = 0x800, ResponseId = 0x7E8 });

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>(
            "0x800 超出标准帧 11 位范围——必须在应用前拦下，而不是等到发帧时抛");

        iso.Config.RequestId.Should().Be(ReqId, "校验失败不得留下半应用的新配置");
    }

    [Fact]
    public async Task Reconfigure_Leaves_Config_Unchanged_When_Validation_Fails()
    {
        var sent = new ObservableCollection<byte[]>();
        var iso = NewLayer(sent);

        Func<Task> act = async () => await iso.ReconfigureAsync(
            new CanIdConfig { RequestId = 0x714, ResponseId = 0x2000 }); // ResponseId 越界

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();

        iso.Config.RequestId.Should().Be(ReqId);
        iso.Config.ResponseId.Should().Be(RespId);
    }

    [Fact]
    public async Task Reconfigure_Preserves_Ecu_Simulator_TxCanId_Override()
    {
        // ECU 模拟器构造时显式传 txCanId=ResponseId（发送走响应 ID）。重配后
        // 这个意图必须保留——否则模拟器会突然改用 RequestId 发送，HIL 收不到。
        var observedIds = new List<uint>();
        var iso = new IsoTpLayer(DefaultConfig,
            new Func<CanFrame, Task>(frame =>
            {
                lock (observedIds) observedIds.Add(frame.Id.Raw);
                return Task.CompletedTask;
            }),
            logger: null,
            txCanId: RespId);

        await iso.ReconfigureAsync(new CanIdConfig { RequestId = 0x714, ResponseId = 0x760 });
        await iso.SendMessageAsync(new byte[] { 0x3E, 0x00 }, CancellationToken.None);

        lock (observedIds)
        {
            observedIds.Should().ContainSingle();
            observedIds[0].Should().Be(0x760,
                "被显式覆盖过的发送 ID 必须跟随新配置的 ResponseId，而不是退回 RequestId");
        }
    }

    [Fact]
    public async Task Config_Reflects_Reconfigured_Values()
    {
        var sent = new ObservableCollection<byte[]>();
        var iso = NewLayer(sent);

        await iso.ReconfigureAsync(new CanIdConfig
        {
            RequestId = 0x714,
            ResponseId = 0x760,
            FunctionalId = 0x7DF
        });

        iso.Config.RequestId.Should().Be(0x714);
        iso.Config.ResponseId.Should().Be(0x760);
        iso.Config.FunctionalId.Should().Be(0x7DF);
    }
}

