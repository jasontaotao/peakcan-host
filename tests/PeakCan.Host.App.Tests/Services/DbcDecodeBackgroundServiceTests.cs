using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.ViewModels;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using DbcValueType = PeakCan.HIL.Core.Dbc.ValueType;
using Xunit;

namespace PeakCan.Host.App.Tests.Services;

/// <summary>
/// Verifies that the DBC decode path runs OFF the SDK read thread.
/// The contract: <see cref="DbcDecodeBackgroundService.OnFrame"/> must
/// return quickly (no DBC lookup, no SignalEntry construction). The
/// decoded-signal observable in <see cref="SignalViewModel.Latest"/> is
/// updated asynchronously on the service's own worker.
/// <para>
/// <b>v1.2.1 PATCH (Task 6):</b> the ctor calls
/// <see cref="LeakedApplicationReset.CleanupLeakedApplication"/> to null
/// out any leaked <see cref="System.Windows.Application.Current"/> from a
/// sibling test class (xUnit runs test classes in parallel). Without this,
/// the inline path inside <see cref="SignalViewModel.ApplyFrame"/> would
/// route through <c>Dispatcher.InvokeAsync</c> on a dead dispatcher and
/// <see cref="SignalViewModel.Latest"/> would stay empty — same root cause
/// as the v1.2.0 §9.1 SignalViewModel flake closed in Task 5
/// (commit <c>23e7d7c</c>).
/// </para>
/// </summary>
public class DbcDecodeBackgroundServiceTests
{
    // v1.2.1 PATCH Task 6: defensive cleanup of leaked Application.Current
    // before each test (ctor runs once per test instance in xUnit).
    public DbcDecodeBackgroundServiceTests() => LeakedApplicationReset.CleanupLeakedApplication();

    /// <summary>
    /// Build a one-signal DBC matching id 0x100. Uses the actual record
    /// signatures (5-arg <see cref="DbcDocument"/>, 11-arg <see cref="Signal"/>,
    /// 5-arg <see cref="Message"/>) — the brief's helper used shorthand
    /// positional args that no longer compile against the current Core types.
    /// </summary>
    private static DbcDocument DocWithOneSignal()
    {
        var sig = new Signal(
            Name: "S1", StartBit: 0, Length: 8,
            Order: ByteOrder.LittleEndian,
            ValueType: DbcValueType.Unsigned,
            Factor: 1.0, Offset: 0.0,
            Min: 0, Max: 255, Unit: "u", Receivers: Array.Empty<string>());
        var msg = new Message(
            Id: 0x100, Name: "M1", Dlc: 8, Sender: "n1",
            Signals: new[] { sig },
            IsMultiplexed: false, MultiplexorSignalIndex: null);
        var dict = new Dictionary<uint, Message> { [0x100] = msg };
        return new DbcDocument(
            Version: "",
            Nodes: Array.Empty<Node>(),
            Messages: new[] { msg },
            MessagesById: dict,
            ValueTables: new Dictionary<string, ValueTable>());
    }

    [Fact]
    public async Task LiveBinding_SameId_UsesSelectedChannel_AndInvalidatesOnlyThatChannel()
    {
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        var doc = DocWithOneSignal();
        dbc.SetCurrentForTests(doc);
        var original = doc.Messages[0];
        var msg = original with { Signals = new[] { original.Signals[0] with { Factor = 2 } } };
        var other = doc with { Messages = new[] { msg }, MessagesById = new Dictionary<uint, Message> { [msg.Id] = msg } };
        var channels = new ConnectedChannelsSource();
        channels.Publish([new(0x51, BaudRate.Can1Mbps, false), new(0x52, BaudRate.Can1Mbps, false)]);
        var signals = new SignalViewModel();
        var trace = new TraceViewModel(dbc);
        using var worker = new DbcDecodeBackgroundService(dbc, signals, trace, new LiveFrameSlot(),
            NullLogger<DbcDecodeBackgroundService>.Instance, channels);
        var frame = new CanFrame(new CanId(0x100, FrameFormat.Standard), new byte[] { 16 },
            FrameFlags.None, new ChannelId(0x51), Timestamp.FromMicroseconds(1));
        worker.OnFrame(frame);
        dbc.LiveChannels.ShareDefault(0x51);
        dbc.LiveChannels.Bind(0x52, other);
        worker.OnFrame(frame with { Channel = new ChannelId(0x52) });
        await worker.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (signals.Latest.Count < 1 && DateTime.UtcNow < deadline) await Task.Delay(15);
            signals.Latest.Should().ContainSingle("绑定之前的帧不能被新 DBC 解码").Which.Physical.Should().Be("32");
            worker.OnFrame(frame);
            while (signals.Latest.Count < 2 && DateTime.UtcNow < deadline) await Task.Delay(15);
            signals.Latest.Single(r => r.Channel.Handle == 0x51).Physical.Should().Be("16");
            dbc.LiveChannels.Unbind(0x52);
            signals.Latest.Should().ContainSingle().Which.Channel.Handle.Should().Be(0x51);
            trace.TryResolveMessage(0x100, false, out _, out _, 0x52).Should().BeFalse();
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task OnFrame_With_Matching_Dbc_Decodes_Eventually()
    {
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(DocWithOneSignal());
        var sigVm = new SignalViewModel();
        var traceVm = new TraceViewModel();
        var svc = new DbcDecodeBackgroundService(dbc, sigVm, traceVm, new LiveFrameSlot(), NullLogger<DbcDecodeBackgroundService>.Instance);

        using var startCts = new System.Threading.CancellationTokenSource();
        await svc.StartAsync(startCts.Token);
        try
        {
            var frame = new CanFrame(
                new CanId(0x100, FrameFormat.Standard),
                new byte[] { 0x42 },
                FrameFlags.None,
                new ChannelId(0x51),
                Timestamp.FromMicroseconds(0));
            svc.OnFrame(frame);

            // Wait up to 5 s for the service to drain. CI Windows runners
            // under load can take several seconds for the BackgroundService
            // worker to dequeue and decode; 1 s is too aggressive and flakes
            // the PR build (pre-existing on main).
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (sigVm.Latest.Count == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            sigVm.Latest.Should().HaveCount(1, "the matching DBC message must produce one decoded-signal row");
            sigVm.Latest[0].Signal.Should().Be("S1");
            sigVm.Latest[0].Message.Should().Be("M1");
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task OnFrame_Without_Dbc_Loaded_Is_NoOp()
    {
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        var sigVm = new SignalViewModel();
        var traceVm = new TraceViewModel();
        var svc = new DbcDecodeBackgroundService(dbc, sigVm, traceVm, new LiveFrameSlot(), NullLogger<DbcDecodeBackgroundService>.Instance);

        using var startCts = new System.Threading.CancellationTokenSource();
        await svc.StartAsync(startCts.Token);
        try
        {
            var frame = new CanFrame(
                new CanId(0x100, FrameFormat.Standard),
                new byte[] { 0x42 },
                FrameFlags.None,
                new ChannelId(0x51),
                Timestamp.FromMicroseconds(0));
            svc.OnFrame(frame); // must not throw, must not enqueue work that loops forever

            await Task.Delay(50);
            sigVm.Latest.Should().BeEmpty();
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Build a one-signal DBC matching an Extended message id. The
    /// <see cref="Message.Id"/> and the <see cref="DbcDocument.MessagesById"/>
    /// key are in the same domain: both carry the merged IDE bit (bit 31).
    /// </summary>
    private static DbcDocument DocWithOneExtendedSignal()
    {
        var sig = new Signal(
            Name: "Ext1", StartBit: 0, Length: 8,
            Order: ByteOrder.LittleEndian,
            ValueType: DbcValueType.Unsigned,
            Factor: 1.0, Offset: 0.0,
            Min: 0, Max: 255, Unit: "u", Receivers: Array.Empty<string>());
        var mergedId = 0x80000100u;
        var msg = new Message(
            Id: mergedId, Name: "MExt", Dlc: 8, Sender: "n1",
            Signals: new[] { sig },
            IsMultiplexed: false, MultiplexorSignalIndex: null);
        var dict = new Dictionary<uint, Message> { [mergedId] = msg };
        return new DbcDocument(
            Version: "",
            Nodes: Array.Empty<Node>(),
            Messages: new[] { msg },
            MessagesById: dict,
            ValueTables: new Dictionary<string, ValueTable>());
    }

    /// <summary>
    /// Regression test for the "extended frames never decode" bug: the
    /// host looked up <see cref="DbcDocument.MessagesById"/> with a bare
    /// 29-bit id after an earlier parser revision had stripped the IDE
    /// bit, so every Extended message missed. Keys are now merged again;
    /// this test goes through the REAL <see cref="DbcParser"/> so the
    /// fixture can never drift from the parser's actual output.
    /// </summary>
    [Fact]
    public async Task OnFrame_With_Extended_Id_From_Real_Parser_Decodes()
    {
        const string dbcText = """
            VERSION ""
            BO_ 2147483904 ExtMsg: 8 ECU
             SG_ Ext1 : 0|8@1+ (1,0) [0|255] "u" ECU
            """;
        var parsed = DbcParser.Parse(dbcText);
        parsed.IsSuccess.Should().BeTrue($"test DBC must parse; error: {parsed.Error?.Message}");
        var document = parsed.Value!;
        // 0x80000100 (BO_ 2147483904) keeps the IDE bit in MessagesById.
        document.MessagesById.Keys.Should().Contain(0x80000100u);

        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(document);
        var sigVm = new SignalViewModel();
        var traceVm = new TraceViewModel();
        var svc = new DbcDecodeBackgroundService(dbc, sigVm, traceVm, new LiveFrameSlot(), NullLogger<DbcDecodeBackgroundService>.Instance);

        using var startCts = new System.Threading.CancellationTokenSource();
        await svc.StartAsync(startCts.Token);
        try
        {
            svc.OnFrame(new CanFrame(
                new CanId(0x100, FrameFormat.Extended),
                new byte[] { 0x42 },
                FrameFlags.None,
                new ChannelId(0x51),
                Timestamp.FromMicroseconds(0)));

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (sigVm.Latest.Count == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            sigVm.Latest.Should().HaveCount(1, "an Extended frame must decode against the parser's bare-ID keys");
            sigVm.Latest[0].Signal.Should().Be("Ext1");
            sigVm.Latest[0].Message.Should().Be("ExtMsg");
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task OnFrame_With_Extended_Id_Decodes_With_Merged_Key_Document()
    {
        // 手工构造的合并键文档（与真实解析器输出一致），用于不依赖解析器的
        // 快速单元测试；真实解析器路径由
        // OnFrame_With_Extended_Id_From_Real_Parser_Decodes 守卫，两者都保留。
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(DocWithOneExtendedSignal());
        var sigVm = new SignalViewModel();
        var traceVm = new TraceViewModel();
        var svc = new DbcDecodeBackgroundService(dbc, sigVm, traceVm, new LiveFrameSlot(), NullLogger<DbcDecodeBackgroundService>.Instance);

        using var startCts = new System.Threading.CancellationTokenSource();
        await svc.StartAsync(startCts.Token);
        try
        {
            // Pure 29-bit ID in Extended format — bit 31 must be 0 per
            // CanId ctor validation (>0x1FFFFFFF throws).
            var frame = new CanFrame(
                new CanId(0x100, FrameFormat.Extended),
                new byte[] { 0x42 },
                FrameFlags.None,
                new ChannelId(0x51),
                Timestamp.FromMicroseconds(0));
            svc.OnFrame(frame);

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (sigVm.Latest.Count == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            sigVm.Latest.Should().HaveCount(1, "the matching DBC Extended message must produce one decoded-signal row");
            sigVm.Latest[0].Signal.Should().Be("Ext1");
            sigVm.Latest[0].Message.Should().Be("MExt");
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Extended_Frame_Does_Not_Borrow_Same_Numeric_Standard_Message()
    {
        // DBC 只有标准 0x100。总线上来一帧扩展 0x100（裸 ID 相同、格式不同）
        // 时，裸键回退不能把它错配成标准报文——那会用另一条报文的信号表
        // 显示出看似有效的值。只有旧式裸键文档才允许回退。
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(DocWithOneSignal());   // standard 0x100 only
        var sigVm = new SignalViewModel();
        var traceVm = new TraceViewModel();
        var svc = new DbcDecodeBackgroundService(dbc, sigVm, traceVm, new LiveFrameSlot(), NullLogger<DbcDecodeBackgroundService>.Instance);

        using var startCts = new System.Threading.CancellationTokenSource();
        await svc.StartAsync(startCts.Token);
        try
        {
            svc.OnFrame(new CanFrame(
                new CanId(0x100, FrameFormat.Extended),
                new byte[] { 0x42 },
                FrameFlags.None,
                new ChannelId(0x51),
                Timestamp.FromMicroseconds(0)));

            await Task.Delay(200);
            sigVm.Latest.Should().BeEmpty(
                "an Extended frame must not be decoded with a same-numeric Standard message's signal table");
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    // --- v1.2.11 PATCH Item 2: DbcDecodeBackgroundService fills TraceEntry.Decoded ---

    [Fact]
    public async Task Worker_Fills_Decoded_Of_Pending_TraceEntry()
    {
        // v1.2.11: when a frame matches DBC AND a pending TraceEntry exists
        // with the same (IdRaw, TimestampMicroseconds, ChannelHandle), the
        // worker must fill entry.Decoded with a "Name=Value, ..." string.
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(DocWithOneSignal());
        var sigVm = new SignalViewModel();
        var traceVm = new TraceViewModel();
        var entry = new TraceEntry
        {
            Id = new CanId(0x100, FrameFormat.Standard),
            Timestamp = Timestamp.FromMicroseconds(0UL),
            Channel = new ChannelId(0x51),
            DataHex = "42",
        };
        // Inject pending entry directly — RegisterForTesting bypasses the
        // AppendBatchAsync dispatcher path that no-ops without WPF Application.
        traceVm.RegisterForTesting(
            new TraceEntryKey(0x100, 0UL, 0x51), entry);

        var svc = new DbcDecodeBackgroundService(dbc, sigVm, traceVm, new LiveFrameSlot(), NullLogger<DbcDecodeBackgroundService>.Instance);

        using var startCts = new System.Threading.CancellationTokenSource();
        await svc.StartAsync(startCts.Token);
        try
        {
            var frame = new CanFrame(
                new CanId(0x100, FrameFormat.Standard),
                new byte[] { 0x42 },
                FrameFlags.None,
                new ChannelId(0x51),
                Timestamp.FromMicroseconds(0));
            svc.OnFrame(frame);

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (entry.Decoded == "" && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            entry.Decoded.Should().NotBeEmpty("the matching DBC frame must fill the pending entry's Decoded");
            entry.Decoded.Should().Contain("S1", "the decoded string should name the signal");
            entry.Decoded.Should().Contain("66", "0x42 = 66 unsigned with factor=1.0");
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Worker_Buffers_Decoded_Until_Ui_Flush()
    {
        // 8 kfps 下每帧一次 RunOnUiPost 等于 8 000 次/秒的 Dispatcher 投递，
        // 队列无界积压 → 内存持续上涨。worker 只入队，UI 侧定时批量回填。
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(DocWithOneSignal());
        using var sigVm = new SignalViewModel();
        var traceVm = new TraceViewModel();
        var entry = new TraceEntry
        {
            Id = new CanId(0x100, FrameFormat.Standard),
            Timestamp = Timestamp.FromMicroseconds(0UL),
            Channel = new ChannelId(0x51),
            DataHex = "42",
        };
        traceVm.RegisterForTesting(new TraceEntryKey(0x100, 0UL, 0x51), entry);

        var svc = new DbcDecodeBackgroundService(
            dbc, sigVm, traceVm, new LiveFrameSlot(),
            NullLogger<DbcDecodeBackgroundService>.Instance)
        {
            FlushTimerEnabled = false, // 手动驱动 drain，避免 33ms timer 抢跑
        };

        using var startCts = new System.Threading.CancellationTokenSource();
        await svc.StartAsync(startCts.Token);
        try
        {
            svc.OnFrame(new CanFrame(
                new CanId(0x100, FrameFormat.Standard),
                new byte[] { 0x42 },
                FrameFlags.None,
                new ChannelId(0x51),
                Timestamp.FromMicroseconds(0)));

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (svc.PendingDecodedCount == 0 && DateTime.UtcNow < deadline)
                await Task.Delay(10);

            svc.PendingDecodedCount.Should().BeGreaterThan(0,
                "worker 应把解码结果放进待回填缓冲，而不是直接投递 UI");
            entry.Decoded.Should().Be("", "UI 侧还没 flush，行不应被改动");

            // 走生产路径：VM 的导出钩子由解码服务在构造时接上 → 触发 flush。
            traceVm.FlushDecodedBeforeExport.Should().NotBeNull(
                "解码服务构造时必须接上导出前的 flush 钩子");
            traceVm.FlushDecodedBeforeExport!();

            entry.Decoded.Should().Contain("S1");
            svc.PendingDecodedCount.Should().Be(0, "flush 之后缓冲应清空");
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Worker_Skips_Decoded_For_Evicted_Trace_Entry()
    {
        // 行被 FIFO 淘汰后不再为它排队回填：否则缓冲里留着已经不可见的行引用，
        // 撑到最后也只是做一次没人看的赋值。
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(DocWithOneSignal());
        using var sigVm = new SignalViewModel();
        var traceVm = new TraceViewModel();
        var entry = new TraceEntry
        {
            Id = new CanId(0x100, FrameFormat.Standard),
            Timestamp = Timestamp.FromMicroseconds(0UL),
            Channel = new ChannelId(0x51),
            DataHex = "42",
        };
        entry.MarkEvicted();
        traceVm.RegisterForTesting(new TraceEntryKey(0x100, 0UL, 0x51), entry);

        var svc = new DbcDecodeBackgroundService(
            dbc, sigVm, traceVm, new LiveFrameSlot(),
            NullLogger<DbcDecodeBackgroundService>.Instance)
        {
            FlushTimerEnabled = false,
        };

        using var startCts = new System.Threading.CancellationTokenSource();
        await svc.StartAsync(startCts.Token);
        try
        {
            svc.OnFrame(new CanFrame(
                new CanId(0x100, FrameFormat.Standard),
                new byte[] { 0x42 },
                FrameFlags.None,
                new ChannelId(0x51),
                Timestamp.FromMicroseconds(0)));

            // pending 注册被 worker 出列即说明这一帧已经处理过。
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (traceVm.PendingDecode.Count > 0 && DateTime.UtcNow < deadline)
                await Task.Delay(10);

            traceVm.PendingDecode.Count.Should().Be(0,
                "worker 必须在超时前消费这一帧，否则无法区分'跳过'和'没处理'");
            svc.PendingDecodedCount.Should().Be(0, "已淘汰的行不应进入回填缓冲");
            svc.DrainPendingDecodedForTest();
            entry.Decoded.Should().Be("", "已淘汰的行不应再被回填");
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void Pending_Decoded_Writes_Are_Bounded()
    {
        // UI 彻底卡死时回填缓冲也不能无限增长。
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        using var sigVm = new SignalViewModel();
        var svc = new DbcDecodeBackgroundService(
            dbc, sigVm, new TraceViewModel(), new LiveFrameSlot(),
            NullLogger<DbcDecodeBackgroundService>.Instance);

        for (var i = 0; i < 20_500; i++)
            svc.EnqueueDecodedForTest(new TraceEntry(), "x");

        svc.PendingDecodedCount.Should().BeLessThanOrEqualTo(20_000);
        svc.DroppedDecodedWrites.Should().BeGreaterThan(0, "超出上限的写入应被丢弃并计数");
    }

    [Fact]
    public async Task Worker_NoOp_When_Frame_Not_In_Dbc()
    {
        // v1.2.11: if frame id is not in DBC, the worker skips the lookup
        // entirely and pending entry's Decoded stays "".
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(DocWithOneSignal());  // only id 0x100
        var sigVm = new SignalViewModel();
        var traceVm = new TraceViewModel();
        var entry = new TraceEntry
        {
            Id = new CanId(0x555, FrameFormat.Standard),
            Timestamp = Timestamp.FromMicroseconds(0UL),
            Channel = new ChannelId(0x51),
            DataHex = "42",
        };
        traceVm.RegisterForTesting(
            new TraceEntryKey(0x555, 0UL, 0x51), entry);

        var svc = new DbcDecodeBackgroundService(dbc, sigVm, traceVm, new LiveFrameSlot(), NullLogger<DbcDecodeBackgroundService>.Instance);

        using var startCts = new System.Threading.CancellationTokenSource();
        await svc.StartAsync(startCts.Token);
        try
        {
            var frame = new CanFrame(
                new CanId(0x555, FrameFormat.Standard),
                new byte[] { 0x42 },
                FrameFlags.None,
                new ChannelId(0x51),
                Timestamp.FromMicroseconds(0));
            svc.OnFrame(frame);

            await Task.Delay(200);   // give worker time to process (and skip)

            entry.Decoded.Should().Be("", "frames not in DBC must not touch Decoded");
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Worker_NoThrow_When_Pending_Missing()
    {
        // v1.2.11: if frame is in DBC but no pending entry exists, the worker
        // must not throw — SignalViewModel still receives the decoded signal.
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(DocWithOneSignal());
        var sigVm = new SignalViewModel();
        var traceVm = new TraceViewModel();   // empty — no pending entries

        var svc = new DbcDecodeBackgroundService(dbc, sigVm, traceVm, new LiveFrameSlot(), NullLogger<DbcDecodeBackgroundService>.Instance);

        using var startCts = new System.Threading.CancellationTokenSource();
        await svc.StartAsync(startCts.Token);
        try
        {
            var frame = new CanFrame(
                new CanId(0x100, FrameFormat.Standard),
                new byte[] { 0x42 },
                FrameFlags.None,
                new ChannelId(0x51),
                Timestamp.FromMicroseconds(0));
            svc.OnFrame(frame);

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (sigVm.Latest.Count == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            sigVm.Latest.Should().HaveCount(1, "SignalViewModel still receives the decoded signal");
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    // ===== v1.2.12 PATCH Item 11: sink OnError → ILogger =====

    [Fact]
    public void OnError_Calls_ILogger_LogWarning()
    {
        // Source-gen [LoggerMessage] gates Log() on IsEnabled, so stub true.
        var logger = Substitute.For<ILogger<DbcDecodeBackgroundService>>();
        logger.IsEnabled(LogLevel.Warning).Returns(true);
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        var sigVm = new SignalViewModel();
        var traceVm = new TraceViewModel();
        var svc = new DbcDecodeBackgroundService(dbc, sigVm, traceVm, new LiveFrameSlot(), logger);
        var ex = new InvalidOperationException("test");

        svc.OnError(ex);

        logger.Received(1).Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Any<object>(),
            ex,
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task Matching_Frame_Is_Cached_In_LiveSlot()
    {
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(DocWithOneSignal());
        var slot = new LiveFrameSlot();
        slot.SetTarget(new ChannelId(0x51), 0x100);
        var svc = new DbcDecodeBackgroundService(
            dbc, new SignalViewModel(), new TraceViewModel(), slot,
            NullLogger<DbcDecodeBackgroundService>.Instance);

        using var startCts = new System.Threading.CancellationTokenSource();
        await svc.StartAsync(startCts.Token);
        try
        {
            var frame = new CanFrame(
                new CanId(0x100, FrameFormat.Standard),
                new byte[] { 0x42 },
                FrameFlags.None,
                new ChannelId(0x51),
                Timestamp.FromMicroseconds(0));
            svc.OnFrame(frame);

            LiveFramePayload payload = default;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!slot.TryRead(new ChannelId(0x51), 0x100, out payload) && DateTime.UtcNow < deadline)
                await Task.Delay(20);

            slot.TryRead(new ChannelId(0x51), 0x100, out payload).Should().BeTrue("匹配帧必须进入单槽缓存");
            payload.Data.Span.ToArray().Should().Equal(new byte[] { 0x42 });
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Matching_Frames_On_Two_Channels_Are_Cached_Per_Channel()
    {
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(DocWithOneSignal());
        var slot = new LiveFrameSlot();
        slot.SetTarget(new ChannelId(0x52), 0x100);
        var svc = new DbcDecodeBackgroundService(
            dbc, new SignalViewModel(), new TraceViewModel(), slot,
            NullLogger<DbcDecodeBackgroundService>.Instance);

        using var startCts = new System.Threading.CancellationTokenSource();
        await svc.StartAsync(startCts.Token);
        try
        {
            svc.OnFrame(new CanFrame(
                new CanId(0x100, FrameFormat.Standard), new byte[] { 0x11 }, FrameFlags.None,
                new ChannelId(0x51), Timestamp.FromMicroseconds(0)));
            svc.OnFrame(new CanFrame(
                new CanId(0x100, FrameFormat.Standard), new byte[] { 0x22 }, FrameFlags.None,
                new ChannelId(0x52), Timestamp.FromMicroseconds(1)));

            LiveFramePayload payload = default;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!slot.TryRead(new ChannelId(0x52), 0x100, out payload) && DateTime.UtcNow < deadline)
                await Task.Delay(20);

            slot.TryRead(new ChannelId(0x52), 0x100, out payload).Should().BeTrue();
            payload.Data.Span.ToArray().Should().Equal(new byte[] { 0x22 }, "只缓存目标通道的帧");
            payload.Channel.Should().Be(new ChannelId(0x52));
            slot.TryGetLastChannel(0x100, out var last).Should().BeTrue();
            last.Should().Be(new ChannelId(0x52));
        }
        finally { await svc.StopAsync(CancellationToken.None); }
    }

    private static DbcDocument DocWithOneSignalAtExtendedId()
    {
        var sig = new Signal(
            Name: "S1", StartBit: 0, Length: 8,
            Order: ByteOrder.LittleEndian,
            ValueType: DbcValueType.Unsigned,
            Factor: 1.0, Offset: 0.0,
            Min: 0, Max: 255, Unit: "u", Receivers: Array.Empty<string>());
        var msg = new Message(
            Id: 0x80001000, Name: "M1", Dlc: 8, Sender: "n1",
            Signals: new[] { sig },
            IsMultiplexed: false, MultiplexorSignalIndex: null);
        var dict = new Dictionary<uint, Message> { [0x80001000] = msg };
        return new DbcDocument(
            Version: "",
            Nodes: Array.Empty<Node>(),
            Messages: new[] { msg },
            MessagesById: dict,
            ValueTables: new Dictionary<string, ValueTable>());
    }

    [Fact]
    public async Task Extended_Frame_Is_Cached_Under_Merged_Ide_Id()
    {
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(DocWithOneSignalAtExtendedId());
        var slot = new LiveFrameSlot();
        slot.SetTarget(new ChannelId(0x51), 0x80001000);
        var svc = new DbcDecodeBackgroundService(
            dbc, new SignalViewModel(), new TraceViewModel(), slot,
            NullLogger<DbcDecodeBackgroundService>.Instance);

        using var startCts = new System.Threading.CancellationTokenSource();
        await svc.StartAsync(startCts.Token);
        try
        {
            var frame = new CanFrame(
                new CanId(0x1000, FrameFormat.Extended),
                new byte[] { 0x7E },
                FrameFlags.None,
                new ChannelId(0x51),
                Timestamp.FromMicroseconds(0));
            svc.OnFrame(frame);

            LiveFramePayload payload = default;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!slot.TryRead(new ChannelId(0x51), 0x80001000, out payload) && DateTime.UtcNow < deadline)
                await Task.Delay(20);

            slot.TryRead(new ChannelId(0x51), 0x80001000, out payload).Should()
                .BeTrue("扩展帧必须按合并 IDE 位后的消息 ID 进单槽");
            payload.Data.Span.ToArray().Should().Equal(new byte[] { 0x7E });
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// 2c §9.1#18：两个实例持有同 key、不同 TraceEntry 引用时，两行都得到解码；
    /// 解码文本只算一次后分发（§3.2「一次、分发」）。
    /// </summary>
    [Fact]
    public async Task Decoded_Text_Reaches_Every_Instance_Holding_The_Same_Key()
    {
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(DocWithOneSignal());
        var signals = new SignalViewModel();
        var a = new TraceViewModel();
        var b = new TraceViewModel();
        var hub = PeakCan.Host.App.Services.Trace.TraceInstanceHub.ForSingle(a);
        hub.Register(b);

        var key = new TraceEntryKey(0x100, 0UL, 0x51);
        // 两行同 key、不同引用——每个实例的 pending 表各持一行（§3.2 契约第 2 条）。
        var rowA = new TraceEntry
        {
            Id = new CanId(0x100, FrameFormat.Standard),
            Timestamp = Timestamp.FromMicroseconds(0UL),
            Channel = new ChannelId(0x51),
            DataHex = "42",
        };
        var rowB = new TraceEntry
        {
            Id = new CanId(0x100, FrameFormat.Standard),
            Timestamp = Timestamp.FromMicroseconds(0UL),
            Channel = new ChannelId(0x51),
            DataHex = "42",
        };
        a.RegisterForTesting(key, rowA);
        b.RegisterForTesting(key, rowB);

        var svc = new DbcDecodeBackgroundService(
            dbc, signals, hub, new LiveFrameSlot(), NullLogger<DbcDecodeBackgroundService>.Instance);

        using var startCts = new System.Threading.CancellationTokenSource();
        await svc.StartAsync(startCts.Token);
        try
        {
            svc.OnFrame(new CanFrame(new CanId(0x100, FrameFormat.Standard), new byte[] { 0x42 },
                                     FrameFlags.None, new ChannelId(0x51),
                                     Timestamp.FromMicroseconds(0UL)));

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (rowA.Decoded.Length == 0 && DateTime.UtcNow < deadline)
                await Task.Delay(20);
            svc.FlushPendingDecoded();

            rowA.Decoded.Should().NotBeNullOrEmpty("实例 A 的行必须得到解码");
            rowB.Decoded.Should().NotBeNullOrEmpty(
                "实例 B 的同 key 行也必须得到解码——不得「首个命中即停」");
            rowB.Decoded.Should().Be(rowA.Decoded, "解码文本只算一次，分发复用");
        }
        finally
        {
            await svc.StopAsync(startCts.Token);
        }
    }

    /// <summary>
    /// 2c §9.1#18 后半：一个实例 Clear 不得影响另一个实例的 pending。
    /// </summary>
    [Fact]
    public void Clearing_One_Instance_Does_Not_Touch_The_Others_Pending()
    {
        var a = new TraceViewModel();
        var b = new TraceViewModel();
        var key = new TraceEntryKey(0x100, 0UL, 0x51);
        var rowB = new TraceEntry
        {
            Id = new CanId(0x100, FrameFormat.Standard),
            Timestamp = Timestamp.FromMicroseconds(0UL),
            Channel = new ChannelId(0x51),
            DataHex = "42",
        };
        b.RegisterForTesting(key, rowB);

        a.ClearCommand.Execute(null);

        b.TryCompletePending(key, out var dequeued).Should().BeTrue(
            "实例 A 的 Clear 只清自己的 pending 表");
        dequeued.Should().BeSameAs(rowB);
    }
}
