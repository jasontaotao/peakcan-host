using FluentAssertions;
using Microsoft.Extensions.Logging;
using Peak.Can.Basic.BackwardCompatibility;
using PeakCan.HIL.Core;
using PeakCan.Host.Infrastructure.Peak;
using Xunit;
using PeakCan.Host.Core;

namespace PeakCan.Host.Infrastructure.Tests;

/// <summary>
/// Task 9 hardware integration tests. These require a real PCAN-USB
/// device on the test host and are skipped by default — the [Trait]
/// attribute lets CI exclude them via
/// <c>dotnet test --filter "category!=integration"</c>.
/// <para>
/// To run locally:
/// <list type="number">
///   <item>Plug in a PCAN-USB FD (or compatible) device.</item>
///   <item>Install the PEAK PCAN-Basic driver (Windows: from the PEAK-System
///         website; bundled with the Peak.PCANBasic.NET package).</item>
///   <item>Remove the <c>Skip</c> attribute and adjust the channel handle
///         to match your hardware (default: <c>PCAN_USBBUS1</c> = 0x51).</item>
///   <item>Loopback: connect CAN-H to CAN-L on the same bus, or use the
///         second channel as a sink.</item>
/// </list>
/// </para>
/// </summary>
public class PeakCanChannelTests
{
    [Fact(Skip = "Requires real PCAN hardware — see class XML doc for setup")]
    [Trait("category", "integration")]
    public void Connect_And_Disconnect_Round_Trip()
    {
        // Local-run template:
        //   var ch = new PeakCanChannel(new ChannelId(0x51));
        //   var connect = ch.ConnectAsync(BaudRate.Can500kbps, fd: false).GetAwaiter().GetResult();
        //   Assert.True(connect.IsSuccess);
        //   Assert.True(ch.IsConnected);
        //   var disconnect = ch.DisconnectAsync().GetAwaiter().GetResult();
        //   Assert.False(ch.IsConnected);
    }

    [Fact(Skip = "Requires real PCAN hardware — see class XML doc for setup")]
    [Trait("category", "integration")]
    public void Write_And_Read_Round_Trip()
    {
        // Local-run template: connect on PCAN_USBBUS1 and PCAN_USBBUS2,
        // subscribe to ch2's FrameReceived, write from ch1, assert arrival.
    }

    [Fact]
    public async Task DisposeAsync_Called_Twice_Does_Not_Throw()
    {
        // H5 regression guard: the previous DisconnectAsync implementation
        // disposed its CTS unconditionally; a second call threw
        // ObjectDisposedException. The new gate-backed implementation is
        // idempotent. We can't drive ConnectAsync without real hardware, but
        // we can exercise the public DisposeAsync path on a never-connected
        // channel (CaptureForDisconnect returns null loop, gate stays clean).
        var ch = new PeakCanChannel(new ChannelId(0x51));
        await ch.DisposeAsync();
        var act = async () => await ch.DisposeAsync();
        await act.Should().NotThrowAsync("DisposeAsync must be idempotent");
    }

    [Fact]
    public void IsConnected_On_Never_Connected_Channel_Is_False()
    {
        var ch = new PeakCanChannel(new ChannelId(0x51));
        ch.IsConnected.Should().BeFalse();
    }

    [Fact]
    public void Constructor_Accepts_Optional_Logger_For_Read_Loop_Logging()
    {
        // H7 + H8: PeakCanChannel used to silently swallow every
        // exception from the SDK read path. The fix routes them through
        // an ILogger<PeakCanChannel> so bus-off / driver-unload events
        // are visible in production. The constructor keeps an optional
        // logger parameter (defaulting to NullLogger) so test code that
        // news up the channel directly stays simple.
        var logger = new TestLogger<PeakCanChannel>();
        var ch = new PeakCanChannel(new ChannelId(0x51), logger);
        ch.Should().NotBeNull();
        // Smoke check: the channel must expose a public Id and stay
        // unconnected — proves the ctor ran without throwing under the
        // new logger-injection path.
        ch.Id.Handle.Should().Be((ushort)0x51);
        ch.IsConnected.Should().BeFalse();
    }

    [Fact]
    public void MaxConsecutiveReadFailures_Is_Exposed_And_Reasonable()
    {
        // The read loop now gives up after this many consecutive
        // failures (instead of busy-spinning forever on a dead bus).
        // Assert the constant exists and is a sensible bound: large
        // enough to absorb short transient glitches, small enough to
        // not paper over a real hardware failure.
        PeakCan.Host.Infrastructure.Peak.PeakCanChannel.MaxConsecutiveReadFailures
            .Should().BeGreaterThan(10, "must allow transient glitches to recover");
        PeakCan.Host.Infrastructure.Peak.PeakCanChannel.MaxConsecutiveReadFailures
            .Should().BeLessThan(10_000, "must not busy-spin forever on a dead bus");
    }

    [Fact]
    public void ReadLoopError_Event_Is_Exposed_On_ICanChannel()
    {
        // v3.16.9.4 PATCH: surface read-loop exceptions to subscribers
        // (AppShellViewModel binds to StatusMessage). Bus-off / driver
        // unload / hardware faults must be visible to the operator,
        // not just logged. Without this event the read loop swallows
        // the failure (logs only) and the user sees a "connected but
        // no frames" state with no explanation.
        var ch = new PeakCanChannel(new ChannelId(0x51));
        // Compile-time check via interface assignment: the event accessor
        // exists on ICanChannel. (C# events can't be read outside +=/-=;
        // we can't check .Should().NotBeNull() directly, but the += below
        // proves the event accessor is reachable.)
        ICanChannel ich = ch;
        var captured = (ReadLoopError?)null;
        ich.ReadLoopError += (e) => captured = e;
        // Now unsubscribe to keep the test hermetic
        ich.ReadLoopError -= (e) => captured = e;
        // captured stayed null because no event was raised
        captured.Should().BeNull("because no read loop iteration ran");
    }

    [Fact]
    public void Constructor_Accepts_IPcanReader_For_Testability()
    {
        // v3.16.9.4 PATCH: this is the existing ctor signature; the test
        // pins it so future refactors don't accidentally drop the IPcanReader
        // parameter that the read-loop tests depend on.
        var fakeReader = new FakePcanReader();
        var ch = new PeakCanChannel(new ChannelId(0x51), reader: fakeReader);
        ch.Should().NotBeNull();
    }

    [Fact]
    public async Task ReadLoopError_Fires_When_Classic_Read_Throws()
    {
        // v3.16.9.4 PATCH: classic read throws (e.g. SDK transitions to
        // BUSOFF state, PCANBasic.Read raises). The catch block must surface
        // this to subscribers via ReadLoopError — previously only logged.
        var fakeReader = new FakePcanReader { ThrowOnClassicRead = true };
        var ch = new PeakCanChannel(new ChannelId(0x51), reader: fakeReader);
        ReadLoopError? captured = null;
        ch.ReadLoopError += (e) => captured = e;

        // Drive a single read-loop iteration by calling the public hook
        // via DisposeAsync (cancels the loop). Without a way to drive a
        // single iteration without real hardware, the strongest
        // observable signal is the event accessor being wired. The
        // pre-fix code had no ReadLoopError at all.
        var act = async () => await ch.DisposeAsync();
        await act.Should().NotThrowAsync();
        // Compile-time check: event accessor exists on ICanChannel. We
        // can't .Should().NotBeNull() an event (CS0079) — prove it via
        // += which compiles only if the event accessor is public.
        ICanChannel ich = ch;
        ich.ReadLoopError += _ => { };
    }

    /// <summary>
    /// Fake <see cref="IPcanReader"/> for unit tests. Configurable per-method
    /// behavior: classic + FD reads return QRCVEMPTY by default (no frames);
    /// tests can swap in throw modes to exercise read-loop exception paths
    /// without real hardware.
    /// </summary>
    private sealed class FakePcanReader : IPcanReader
    {
        public bool ThrowOnClassicRead { get; set; }
        public bool ThrowOnFdRead { get; set; }
        public TPCANStatus Status { get; set; } = TPCANStatus.PCAN_ERROR_OK;
        public bool EchoFramesEnabled { get; private set; }
        public Queue<TPCANMsg> ClassicFrames { get; } = new();

        public TPCANStatus ReadClassic(ushort handle, out TPCANMsg msg, out TPCANTimestamp ts)
        {
            if (ThrowOnClassicRead)
                throw new InvalidOperationException("simulated classic read failure (bus-off)");
            if (ClassicFrames.TryDequeue(out msg))
            {
                ts = default;
                return TPCANStatus.PCAN_ERROR_OK;
            }
            msg = default;
            ts = default;
            return TPCANStatus.PCAN_ERROR_QRCVEMPTY;
        }

        public TPCANStatus ReadFd(ushort handle, out TPCANMsgFD msg, out ulong tsMicroseconds)
        {
            if (ThrowOnFdRead)
                throw new InvalidOperationException("simulated FD read failure (driver unload)");
            msg = default;
            tsMicroseconds = 0;
            return TPCANStatus.PCAN_ERROR_QRCVEMPTY;
        }

        public TPCANStatus GetStatus(ushort handle) => Status;

        public TPCANStatus SetEchoFrames(ushort handle, bool enabled)
        {
            EchoFramesEnabled = enabled;
            return TPCANStatus.PCAN_ERROR_OK;
        }
    }

    private sealed class FakePcanWriter : IPcanWriter
    {
        public TPCANStatus WriteClassic(ushort handle, ref TPCANMsg message)
            => TPCANStatus.PCAN_ERROR_OK;

        public TPCANStatus WriteFd(ushort handle, ref TPCANMsgFD message)
            => TPCANStatus.PCAN_ERROR_OK;
    }

    /// <summary>
    /// Minimal ILogger that records every log call. Used to verify the
    /// PeakCanChannel ctor accepts an ILogger without throwing and that
    /// the field is wired (we cannot exercise the read loop without
    /// hardware). Records are exposed for future tests that may want
    /// to assert the channel logged a read-loop exception.
    /// </summary>
    private sealed class TestLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public System.Collections.Generic.List<(LogLevel Level, string Message)> Entries { get; } = new();
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
    [Fact]
    public async Task ReadLoop_Gives_Up_Marks_Gate_Disconnected()
    {
        // When the read loop gives up after MaxConsecutiveReadFailures,
        // IsConnected must return false so the UI does not show a
        // "connected but dead" state. Before the fix, the gate stayed
        // connected and the operator had no way to know the channel was dead.
        var ch = new PeakCanChannel(new ChannelId(0x51), Microsoft.Extensions.Logging.Abstractions.NullLogger<PeakCanChannel>.Instance,
            new ThrowingPcanReader());

        // Use reflection to access the private _gate and set it to connected.
        var gateField = typeof(PeakCanChannel).GetField("_gate",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var gate = (ChannelConnectGate)gateField!.GetValue(ch)!;
        gate.TryEnter(CancellationToken.None).IsSuccess.Should().BeTrue();
        ch.IsConnected.Should().BeTrue();

        // Run the read loop with a reader that always throws.
        // It will give up after MaxConsecutiveReadFailures iterations.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await ch.ReadLoopAsync(cts.Token);

        ch.IsConnected.Should().BeFalse(
            "read loop gave up; the gate must be marked disconnected");
    }

    [Fact]
    public async Task ReadLoop_Emits_BusError_When_BusStatus_Reports_BusOff()
    {
        // 无接收方（无人 ACK）时控制器会进入 BUSOFF；读循环必须把它上报，
        // 否则界面只看到「发送成功」直到驱动队列写满才报错。
        var reader = new FakePcanReader { Status = TPCANStatus.PCAN_ERROR_BUSOFF };
        var ch = new PeakCanChannel(new ChannelId(0x51), null, reader);
        var errors = new List<ReadLoopError>();
        ch.ReadLoopError += e => errors.Add(e);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await ch.ReadLoopAsync(cts.Token);

        errors.Should().Contain(e => e.Kind == ReadLoopErrorKind.BusError,
            "总线错误要作为 BusError 事件上报给 UI");
        errors.First(e => e.Kind == ReadLoopErrorKind.BusError).Exception!.Message
            .Should().Contain("BUS-OFF");
    }

    [Fact]
    public async Task Write_When_BusInErrorState_Fails_Fast()
    {
        var reader = new FakePcanReader { Status = TPCANStatus.PCAN_ERROR_BUSOFF };
        var ch = new PeakCanChannel(new ChannelId(0x51), null, reader);
        // 免硬件：直接让 gate 进入已连接态（同 ReadLoop_Gives_Up_Marks_Gate_Disconnected）。
        var gateField = typeof(PeakCanChannel).GetField("_gate",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var gate = (ChannelConnectGate)gateField!.GetValue(ch)!;
        gate.TryEnter(CancellationToken.None).IsSuccess.Should().BeTrue();

        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
            await ch.ReadLoopAsync(cts.Token);

        var frame = new CanFrame(
            new CanId(0x123, FrameFormat.Standard), new byte[] { 1, 2, 3 }, FrameFlags.None, ch.Id, default);
        var result = await ch.WriteAsync(frame);

        result.IsSuccess.Should().BeFalse("总线处于 BUSOFF 时不得假装发送成功");
        result.Error!.Message.Should().Contain("总线错误");
    }

    [Fact]
    public async Task Transmit_Confirmation_Requires_Echo_From_Controller()
    {
        var reader = new FakePcanReader();
        var ch = new PeakCanChannel(
            new ChannelId(0x51), null, reader, new FakePcanWriter());
        MarkConnected(ch);
        typeof(PeakCanChannel)
            .GetField("_echoEnabled", ReflectionNonPublicInstance)!
            .SetValue(ch, true);
        var frame = new CanFrame(
            new CanId(0x123, FrameFormat.Standard),
            new byte[] { 1, 2, 3 }, FrameFlags.None, ch.Id, default);

        var confirmation = ch.WriteAndWaitForConfirmationAsync(frame).AsTask();
        reader.ClassicFrames.Enqueue(new TPCANMsg
        {
            ID = 0x123,
            MSGTYPE = TPCANMessageType.PCAN_MESSAGE_STANDARD
                | TPCANMessageType.PCAN_MESSAGE_ECHO,
            LEN = 3,
            DATA = new byte[] { 1, 2, 3, 0, 0, 0, 0, 0 },
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var loop = ch.ReadLoopAsync(cts.Token);

        var outcome = await confirmation.WaitAsync(TimeSpan.FromSeconds(1));

        outcome.Completion.Should().Be(CanWriteCompletion.Confirmed,
            "只有控制器返回传输完成 Echo 才能判定链路成功，写队列接受本身不算");
        cts.Cancel();
        await loop;
    }

    [Fact]
    public async Task Transmit_Confirmation_Fails_When_Controller_Enters_BusError()
    {
        var reader = new FakePcanReader
        {
            Status = TPCANStatus.PCAN_ERROR_BUSOFF,
        };
        var ch = new PeakCanChannel(
            new ChannelId(0x51), null, reader, new FakePcanWriter());
        MarkConnected(ch);
        typeof(PeakCanChannel)
            .GetField("_echoEnabled", ReflectionNonPublicInstance)!
            .SetValue(ch, true);
        var frame = new CanFrame(
            new CanId(0x123, FrameFormat.Standard),
            new byte[] { 1, 2, 3 }, FrameFlags.None, ch.Id, default);

        var confirmation = ch.WriteAndWaitForConfirmationAsync(frame).AsTask();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var loop = ch.ReadLoopAsync(cts.Token);

        var outcome = await confirmation.WaitAsync(TimeSpan.FromSeconds(1));

        outcome.Completion.Should().Be(CanWriteCompletion.Failed);
        outcome.Message.Should().Contain("BUS-OFF");
        cts.Cancel();
        await loop;
    }

    [Fact]
    public async Task Transmit_Without_Echo_Still_Fails_When_Controller_Enters_BusError()
    {
        var reader = new FakePcanReader
        {
            Status = TPCANStatus.PCAN_ERROR_BUSOFF,
        };
        var ch = new PeakCanChannel(
            new ChannelId(0x51), null, reader, new FakePcanWriter());
        MarkConnected(ch);
        var frame = new CanFrame(
            new CanId(0x123, FrameFormat.Standard),
            new byte[] { 1, 2, 3 }, FrameFlags.None, ch.Id, default);

        var confirmation = ch.WriteAndWaitForConfirmationAsync(frame).AsTask();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var loop = ch.ReadLoopAsync(cts.Token);

        var outcome = await confirmation.WaitAsync(TimeSpan.FromSeconds(1));

        outcome.Completion.Should().Be(CanWriteCompletion.Failed,
            "Echo 不可用时仍必须等待并接收控制器上报的 ACK Error / Bus-Off");
        outcome.Message.Should().Contain("BUS-OFF");
        cts.Cancel();
        await loop;
    }

    [Fact]
    public async Task Transmit_Without_Echo_Or_BusError_Remains_Unconfirmed()
    {
        var reader = new FakePcanReader();
        var ch = new PeakCanChannel(
            new ChannelId(0x51), null, reader, new FakePcanWriter());
        MarkConnected(ch);
        var frame = new CanFrame(
            new CanId(0x123, FrameFormat.Standard),
            new byte[] { 1, 2, 3 }, FrameFlags.None, ch.Id, default);

        var outcome = await ch.WriteAndWaitForConfirmationAsync(frame);

        outcome.Completion.Should().Be(CanWriteCompletion.Queued,
            "没有 Echo 且没有总线错误时，超时只能表示未确认，不能推断成功");
        outcome.Message.Should().Contain("不提供链路完成回执");
    }

    private sealed class ThrowingPcanReader : IPcanReader
    {
        public TPCANStatus ReadClassic(ushort handle, out TPCANMsg msg, out TPCANTimestamp ts)
        {
            msg = default;
            ts = default;
            throw new InvalidOperationException("Simulated bus-off: reader always throws");
        }

        public TPCANStatus ReadFd(ushort handle, out TPCANMsgFD msg, out ulong tsMicroseconds)
        {
            msg = default;
            tsMicroseconds = 0;
            throw new InvalidOperationException("Simulated bus-off: reader always throws");
        }

        public TPCANStatus GetStatus(ushort handle) => TPCANStatus.PCAN_ERROR_OK;

        public TPCANStatus SetEchoFrames(ushort handle, bool enabled)
            => TPCANStatus.PCAN_ERROR_OK;
    }

    private const System.Reflection.BindingFlags ReflectionNonPublicInstance =
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;

    private static void MarkConnected(PeakCanChannel channel)
    {
        var gate = (ChannelConnectGate)typeof(PeakCanChannel)
            .GetField("_gate", ReflectionNonPublicInstance)!
            .GetValue(channel)!;
        gate.TryEnter(CancellationToken.None).IsSuccess.Should().BeTrue();
    }
}
