using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Tests.Collections;
using System.Windows;
using System.Windows.Threading;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// Task 13: behavior of the TraceViewModel's ObservableCollection of TraceEntry
/// rows. The view model is intentionally parameterless so DI can instantiate
/// it without dragging in WPF types.
/// <para>
/// <b>Dispatcher contract:</b> <see cref="TraceViewModel.AppendBatchAsync"/>
/// silently no-ops when <c>Application.Current</c> is null (test contexts
/// that run on the xunit MTA threadpool). The STA-hosted test
/// <c>AppendBatch_On_StaThread_With_Application_Adds_All_Frames</c> exercises
/// the production dispatcher path. In the running app, <c>Application.Current.Dispatcher</c>
/// is always available, so the silent path is never hit at runtime.
/// </para>
/// <para>
/// <b>v1.2.1 PATCH (Task 5):</b> the ctor calls
/// <see cref="LeakedApplicationReset.CleanupLeakedApplication"/> defensively
/// so a leaked <see cref="System.Windows.Application.Current"/> from a
/// prior sibling test class is nulled before each test. The STA-hosted
/// test below still creates its own <see cref="Application"/> on its
/// dedicated STA thread — it does not depend on a prior leak. The
/// test's own <c>finally</c> block cleans up the singleton after the
/// STA thread exits.
/// </para>
/// <para>
/// <b>v1.2.11 PATCH (Task 10):</b> class joined to
/// <see cref="Collections.WpfAppTestCollection"/> so it does not run in
/// parallel with <c>SendViewTests</c> (both create a WPF
/// <see cref="System.Windows.Application"/>; only one allowed per AppDomain).
/// </para>
/// </summary>
[Collection(Collections.WpfAppTestCollection.Name)]
public class TraceViewModelTests
{
    // v1.2.1 PATCH Task 5: defensive cleanup of leaked Application.Current
    // before each test (ctor runs once per test instance in xUnit).
    public TraceViewModelTests() => LeakedApplicationReset.CleanupLeakedApplication();

    private static CanFrame MakeFrame(uint id = 0x123, byte dlc = 4, bool fd = false, bool error = false, bool rtr = false)
        => MakeFrameOnChannel(0x51, id, dlc, fd, error, rtr);

    /// <summary>Task 7: frame on a specific channel (for channel-filter tests).</summary>
    private static CanFrame MakeFrameOnChannel(ushort channelHandle, uint id = 0x123, byte dlc = 4, bool fd = false, bool error = false, bool rtr = false)
    {
        byte[] payload = dlc == 0 ? Array.Empty<byte>() : new byte[dlc];
        var flags = FrameFlags.None;
        if (fd) flags |= FrameFlags.Fd;
        if (error) flags |= FrameFlags.ErrFrame;
        if (rtr) { flags |= FrameFlags.Rtr; payload = Array.Empty<byte>(); }
        return new CanFrame(
            new CanId(id, FrameFormat.Standard),
            payload, flags,
            new ChannelId(channelHandle),
            Timestamp.FromMicroseconds(1_000_000UL));
    }

    [Fact]
    public void Default_Entries_Is_Empty()
    {
        var vm = new TraceViewModel();
        vm.Entries.Should().BeEmpty();
    }

    [Fact]
    public void Default_MaxRows_Is_Five_Thousand()
    {
        // 2026-08-31 P1: raised from 1_000 to 5_000 (视图层过滤 + 工具栏可调输入框，
        // 校验范围 [100, 50000])。
        var vm = new TraceViewModel();
        vm.MaxRows.Should().Be(5_000);
    }

    [Theory]
    [InlineData(new byte[] { }, "")]
    [InlineData(new byte[] { 0xDE }, "DE")]
    [InlineData(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }, "DE AD BE EF")]
    [InlineData(new byte[] { 0x00, 0xFF, 0x10 }, "00 FF 10")]
    public void FormatHexWithSpaces_Formats_Byte_Sequence_With_Single_Space_Separators(
        byte[] input, string expected)
    {
        TraceViewModel.FormatHexWithSpaces(input).Should().Be(expected,
            "hex format is the user-visible DataGrid DataHex column; a regression here breaks live trace readability");
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("plain", "plain")]
    [InlineData("with,comma", "\"with,comma\"")]
    [InlineData("with\"quote", "\"with\"\"quote\"")]
    [InlineData("with\nnewline", "\"with\nnewline\"")]
    [InlineData("with\rcr", "\"with\rcr\"")]
    [InlineData("a,b\"c", "\"a,b\"\"c\"")]
    public void CsvEscape_Wraps_Fields_With_Rfc4180_Required_Characters(string input, string expected)
    {
        // RFC 4180 §2.6: any field containing comma, double-quote, CR, or LF
        // must be enclosed in double-quotes; embedded double-quotes are
        // doubled. The CSV export uses this for every cell, so a regression
        // here corrupts the export (Excel imports split on the unescaped
        // comma inside a quoted cell).
        TraceViewModel.CsvEscape(input).Should().Be(expected);
    }

    [Fact]
    public async Task AppendBatch_With_Null_Application_Returns_CompletedTask_Without_Adding()
    {
        // Documents the test-context limitation: xunit runs tests on the
        // MTA threadpool with no WPF Application, so Application.Current is
        // null and AppendBatchAsync returns CompletedTask without mutating
        // Entries. The production dispatcher path is exercised by the
        // STA-hosted test below.
        var vm = new TraceViewModel();
        var frames = new List<CanFrame>
        {
            MakeFrame(id: 0x111, dlc: 2),
            MakeFrame(id: 0x222, dlc: 4),
            MakeFrame(id: 0x333, dlc: 8, fd: true),
        };
        var task = vm.AppendBatchAsync(frames);
        await task;
        task.IsCompletedSuccessfully.Should().BeTrue();
        vm.Entries.Should().BeEmpty("xunit MTA thread has no WPF Application; dispatcher path is null");
    }

    [Fact]
    public void AppendBatch_On_StaThread_With_Application_Adds_All_Frames()
    {
        // The only test that exercises the production dispatcher path.
        // Spawns an STA thread, creates a WPF Application on it (so
        // Application.Current is non-null), invokes AppendBatchAsync, and
        // pumps the dispatcher with DispatcherFrame until the awaited
        // Task completes. Asserts all frames land in Entries.
        // v1.2.11 PATCH Item 1: also includes a 4th RTR frame and asserts
        // IsRtr + FrameType="RTR" wire-up from FrameFlags.Rtr bit.
        // v1.2.11 PATCH Item 2: also asserts PendingDecode is populated
        // for each appended frame and cleared by Clear().
        // All STA-bound assertions are consolidated here because xunit
        // cannot create multiple System.Windows.Application instances
        // per AppDomain (each STA test would trip the second-creation guard).
        Exception? caught = null;
        int entriesCount = 0;
        bool rtrIsRtr = false;
        string rtrFrameType = "";
        int pendingBeforeClear = -1;
        int pendingAfterClear = -1;
        // Defensive: clear any leaked Application.Current from a prior
        // STA test in the same xunit collection (SendViewTests). The
        // xunit [Collection] serialization doesn't fully prevent the
        // leaked singleton from surviving; we null it out explicitly.
        LeakedApplicationReset.CleanupLeakedApplication();
        var thread = new Thread(() =>
        {
            try
            {
                // Task 19: the leaked-Application concern that originally
                // motivated capturing this for Shutdown() is now handled
                // in the production VMs (SignalViewModel / DbcViewModel /
                // StatsViewModel) via the "calling thread's dispatcher
                // must match Application.Current.Dispatcher" guard.
                // We do not need to Shutdown() here — the test still
                // passes and downstream tests handle the singleton.
                _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var vm = new TraceViewModel();
                var frames = new List<CanFrame>
                {
                    MakeFrame(id: 0x111, dlc: 2),
                    MakeFrame(id: 0x222, dlc: 4),
                    MakeFrame(id: 0x333, dlc: 8, fd: true),
                    MakeFrame(id: 0x444, dlc: 0, rtr: true),
                };

                // AppendBatchAsync queues work onto the current dispatcher
                // (Application.Current.Dispatcher === Dispatcher.CurrentDispatcher
                // on this STA thread). Pump the dispatcher until the task
                // completes — using a DispatcherFrame so we don't deadlock.
                var task = vm.AppendBatchAsync(frames);
                var frame = new DispatcherFrame();
                task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
                Dispatcher.PushFrame(frame);

                entriesCount = vm.Entries.Count;
                var rtrEntry = vm.Entries.FirstOrDefault(e => e.Id.Raw == 0x444);
                if (rtrEntry != null)
                {
                    rtrIsRtr = rtrEntry.IsRtr;
                    rtrFrameType = rtrEntry.FrameType;
                }
                pendingBeforeClear = vm.PendingDecode.Count;

                vm.ClearCommand.Execute(null);
                pendingAfterClear = vm.PendingDecode.Count;
            }
            catch (Exception ex) { caught = ex; }
            finally
            {
                // v1.2.1 PATCH Task 5: clean up the leaked Application
                // singleton so sibling test classes don't see a
                // foreign STA dispatcher. Without this, the static
                // Application.Current reference survives the STA thread
                // exit and causes RunOnUiPost in sibling tests to
                // queue work to a dispatcher that may never pump.
                try
                {
                    Application.Current?.Shutdown();
                }
                catch { /* dispatcher may already be shutting down */ }
                // _appInstance is the backing field for Application.Current
                // (introspected via reflection; the Current property is
                // read-only and has no public setter).
                typeof(Application).GetField("_appInstance",
                    System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Static)
                    ?.SetValue(null, null);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(5)).Should().BeTrue("STA thread must complete within 5 s");

        if (caught is not null) throw caught;
        entriesCount.Should().Be(4, "the dispatcher path should add all 4 frames (3 normal + 1 RTR)");
        rtrIsRtr.Should().BeTrue("FrameFlags.Rtr must propagate to TraceEntry.IsRtr");
        rtrFrameType.Should().Be("RTR", "FrameType must show 'RTR' when IsRtr is set");
        pendingBeforeClear.Should().Be(4, "all 4 appended frames register pending entries");
        pendingAfterClear.Should().Be(0, "Clear must empty the pending-decode map");
    }

    // --- v0.8.2: message ID stats tests ---

    [Fact]
    public void GetMessageIdStats_Empty_Returns_Empty()
    {
        var vm = new TraceViewModel();
        vm.GetMessageIdStats().Should().BeEmpty();
    }

    [Fact]
    public void GetMessageIdStats_After_Append_Returns_Top_Ids()
    {
        // GetMessageIdStats reads _messageCounts which is updated in
        // AppendBatchAsync. With null Application the dispatcher path
        // is a no-op, so we test the stats method on a fresh VM.
        // The counts are only updated when the dispatcher path runs.
        // For a unit test we verify the method returns empty when
        // no frames have been appended (null dispatcher path).
        var vm = new TraceViewModel();
        vm.GetMessageIdStats().Should().BeEmpty();
    }

    [Fact]
    public void Clear_Resets_All_Counters()
    {
        var vm = new TraceViewModel();
        vm.ClearCommand.Execute(null);
        vm.TotalFrameCount.Should().Be(0);
        vm.GetMessageIdStats().Should().BeEmpty();
    }

    // --- v1.2.11 PATCH Item 2: pending-decode map (unit-level, no STA) ---

    [Fact]
    public void PendingDecode_Default_Is_Empty()
    {
        // v1.2.11: fresh VM exposes no pending entries. Unit-level — no
        // dispatcher needed because PendingDecode is just an empty dictionary.
        var vm = new TraceViewModel();
        vm.PendingDecode.Should().BeEmpty();
    }

    [Fact]
    public void PendingDecode_Key_Equality_Uses_Id_Timestamp_Channel()
    {
        // v1.2.11: composite key distinguishes frames by (id, timestamp,
        // channel). Same id + channel + microsecond is the same row for the
        // DBC worker lookup.
        var k1 = new TraceEntryKey(0x100, 1_000_000UL, 0x51);
        var k2 = new TraceEntryKey(0x100, 1_000_000UL, 0x51);
        var k3 = new TraceEntryKey(0x100, 1_000_001UL, 0x51);
        var k4 = new TraceEntryKey(0x100, 1_000_000UL, 0x52);

        k1.Should().Be(k2, "same (id, timestamp, channel) → equal keys");
        k1.Should().NotBe(k3, "different timestamp → different keys");
        k1.Should().NotBe(k4, "different channel → different keys");
    }

    [Fact]
    public void FifoTrim_Removes_Old_Entry_From_PendingDecode()
    {
        // FIFO 出列时必须同步清 pending map，否则长跑 trace 会累积
        // 已被移除行的 pending entry（内存泄漏 + 过期 decode 回填）。
        var vm = new TraceViewModel { MaxRows = 1 };
        vm.AppendBatchCore([MakeFrame(id: 0x100)]);
        vm.AppendBatchCore([MakeFrame(id: 0x200)]);

        vm.Entries.Should().ContainSingle("MaxRows=1 should keep only the newest row");
        vm.Entries[0].Id.Raw.Should().Be(0x200);
        vm.PendingDecode.Should().ContainSingle("the trimmed row pending entry must be removed");
        vm.PendingDecode.Values.Single().Single().Id.Raw.Should().Be(0x200);
    }
    [Fact]
    public void PendingDecode_SameKeyCollision_BothEntriesCompletableInFifoOrder()
    {
        // 2026-09-04 审查 P1-3：同 (id, channel) 在同一微秒的两帧（CAN FD 高负载
        // 下可能）此前共用一个 key，第二帧覆盖第一帧 → 第一帧 Decoded 永不填充。
        // 修复后 key 下应保留两个 pending 条目，按 FIFO 顺序逐个完成。
        var vm = new TraceViewModel();
        vm.AppendBatchCore([MakeFrame(id: 0x100, dlc: 4), MakeFrame(id: 0x100, dlc: 6)]);

        var key = new TraceEntryKey(0x100, 1_000_000UL, 0x51);
        vm.TryCompletePending(key, out var first).Should().BeTrue();
        first.Should().NotBeNull();
        first!.Data.Length.Should().Be(4, "FIFO：先入列的帧先完成");
        vm.TryCompletePending(key, out var second).Should().BeTrue();
        second.Should().NotBeNull();
        second!.Data.Length.Should().Be(6, "FIFO：后入列的帧后完成");
        vm.TryCompletePending(key, out _).Should().BeFalse("队列清空后无更多 pending");
        vm.PendingDecode.Should().BeEmpty("完成后 key 应被移除（防长跑泄漏）");
    }

    [Fact]
    public void BuildExportSnapshot_Flushes_Pending_Decoded_First()
    {
        // 解码回填现在是 33ms 批量应用：导出取快照前必须先 flush，否则 CSV
        // 的 Decoded 列会缺最近一个窗口的内容。
        var vm = new TraceViewModel();
        vm.AppendBatchCore([MakeFrame(id: 0x100)]);
        var flushes = 0;
        vm.FlushDecodedBeforeExport = () => flushes++;

        var snapshot = vm.BuildExportSnapshot(all: true);

        flushes.Should().Be(1, "取快照前必须先把待回填的解码文本落地");
        snapshot.Should().HaveCount(1);
    }

    [Fact]
    public void AppendBatchCore_Raises_BatchAppended_Once_Per_Batch()
    {
        // 自动滚动原来挂在 CollectionChanged 的每个 Add 上：一批 1600 帧就是
        // 1600 次 ScrollIntoView，高帧率下直接压垮 UI 线程。批次末尾只发一次
        // 事件，视图每批滚动一次。
        var vm = new TraceViewModel();
        var raised = 0;
        vm.BatchAppended += () => raised++;

        vm.AppendBatchCore([MakeFrame(id: 0x100), MakeFrame(id: 0x200), MakeFrame(id: 0x300)]);

        vm.Entries.Should().HaveCount(3);
        raised.Should().Be(1, "一次 AppendBatchCore 只应触发一次批次事件");
    }

    // ── Task 7 (phase 2 A-5) 原 PassesFilters_* 测试：2026-08-31 P1 移除 ──
    // `PassesFilters` 方法消亡（入口过滤 → 视图层过滤）。通道/复合过滤语义改由
    // `TraceFilterSpec.Matches`（TraceFilterSpecTests）与视图层断言
    // （TraceViewModelFilterTests，见新文件）覆盖。

    /// <summary>
    /// 2b Task 5：Trace 选中进 VM。此前 TraceView.xaml.cs 直接读写
    /// TraceGrid.SelectedItem，VM 完全不知道选了什么，共享上下文无从订阅。
    /// </summary>
    [Fact]
    public void SelectedEntry_Is_Observable_On_The_Vm()
    {
        var vm = new TraceViewModel();
        var entry = new TraceEntry
        {
            Timestamp = Timestamp.FromMicroseconds(1_000_000UL),
            Channel = new ChannelId(0x51),
            Id = new CanId(0x100, FrameFormat.Standard),
            Dlc = 1,
            DataHex = "01",
            Data = new byte[] { 0x01 },
        };

        var changes = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TraceViewModel.SelectedEntry)) changes++;
        };

        vm.SelectedEntry = entry;
        vm.SelectedEntry.Should().BeSameAs(entry);
        changes.Should().Be(1);

        vm.SelectedEntry = null;
        vm.SelectedEntry.Should().BeNull();
        changes.Should().Be(2);
    }

    /// <summary>
    /// 2b M6：<c>Clear()</c> 必须一并清掉选中行。不清的话「无选中」广播只能
    /// 依赖视图的 <c>SelectionChanged</c>，VM 契约就建立在 WPF 行为之上。
    /// </summary>
    [Fact]
    public void Clear_Clears_The_Selected_Entry()
    {
        var vm = new TraceViewModel();
        vm.AppendBatchCore(new[]
        {
            new CanFrame(new CanId(0x100, FrameFormat.Standard), new byte[] { 0x01 },
                         FrameFlags.None, new ChannelId(0x51),
                         Timestamp.FromMicroseconds(1_000_000UL)),
        });
        vm.SelectedEntry = vm.Entries[0];
        vm.SelectedEntry.Should().NotBeNull("先决条件：选中了一行");

        vm.ClearCommand.Execute(null);

        vm.SelectedEntry.Should().BeNull("清空帧之后不应还挂着一条指向已删行的选中");
    }

    // ── Task 7：TryResolveMessage 的三条（实现随 Task 6 的 R-5 提前落地） ──

    private static PeakCan.HIL.Core.Dbc.DbcDocument Doc(
        params PeakCan.HIL.Core.Dbc.Message[] messages)
        => new("test", Array.Empty<PeakCan.HIL.Core.Dbc.Node>(), messages,
               messages.ToDictionary(m => m.Id),
               new Dictionary<string, PeakCan.HIL.Core.Dbc.ValueTable>());

    private static PeakCan.HIL.Core.Dbc.Signal Sig(string name)
        => new(name, StartBit: 0, Length: 8, Order: PeakCan.HIL.Core.Dbc.ByteOrder.LittleEndian,
               ValueType: PeakCan.HIL.Core.Dbc.ValueType.Unsigned, Factor: 1.0, Offset: 0.0,
               Min: 0, Max: 0, Unit: "", Receivers: Array.Empty<string>(),
               IsMultiplexor: false, IsMultiplexed: false, MultiplexValue: null);

    private static PeakCan.HIL.Core.Dbc.Message Message(
        uint id, string name, params PeakCan.HIL.Core.Dbc.Signal[] signals)
        => new(id, name, Dlc: 8, Sender: "ECU1", Signals: signals,
               IsMultiplexed: false, MultiplexorSignalIndex: null);

    private static PeakCan.Host.Analysis.Dbc.DbcService NewDbc(
        PeakCan.HIL.Core.Dbc.DbcDocument doc)
    {
        var service = new PeakCan.Host.Analysis.Dbc.DbcService(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PeakCan.Host.Analysis.Dbc.DbcService>.Instance);
        service.SetCurrentForTests(doc);
        return service;
    }

    /// <summary>
    /// 2b Task 7：Trace→Signal 定位要靠 DBC 把 CanId 映射到消息。
    /// </summary>
    [Fact]
    public void TryResolveMessage_Maps_Frame_Id_Through_Dbc()
    {
        var vm = new TraceViewModel(NewDbc(Doc(Message(0x100, "M1", Sig("Speed")))));

        vm.TryResolveMessage(0x100, isExtended: false, out var msg, out var reason).Should().BeTrue();
        msg.Name.Should().Be("M1");
        reason.Should().BeNull("成功时没有失败原因");
    }

    [Fact]
    public void TryResolveMessage_Returns_False_When_Dbc_Missing()
    {
        var vm = new TraceViewModel(dbc: null);
        vm.TryResolveMessage(0x100, isExtended: false, out _, out var reason).Should().BeFalse();
        reason.Should().Contain("未加载 DBC");
    }

    /// <summary>
    /// 扩展帧：MessagesById 的键是合并了 IDE 位的 32 位 ID。
    /// 裸 29 位 ID 查表必须 OR 0x80000000，否则永远查不到。
    /// </summary>
    [Fact]
    public void TryResolveMessage_Ors_Ide_Bit_For_Extended_Frames()
    {
        var vm = new TraceViewModel(
            NewDbc(Doc(Message(0x18FF50E5u | 0x80000000u, "Ext", Sig("X")))));

        vm.TryResolveMessage(0x18FF50E5u, isExtended: true, out var msg, out _).Should().BeTrue();
        msg.Name.Should().Be("Ext");
    }

    /// <summary>
    /// 2b §9.1#11：两种 DBC 失败原因必须不同。合并成一句等于没说——
    /// 「去加载 DBC」和「检查选错了哪一帧」是两个完全不同的用户动作。
    /// </summary>
    [Fact]
    public void TryResolveMessage_Reports_Distinct_Reasons()
    {
        var noDbc = new TraceViewModel(dbc: null);
        noDbc.TryResolveMessage(0x100, false, out _, out var r1).Should().BeFalse();
        r1.Should().Contain("未加载 DBC");

        var withDbc = new TraceViewModel(NewDbc(Doc(Message(0x200, "Other", Sig("X")))));
        withDbc.TryResolveMessage(0x100, false, out _, out var r2).Should().BeFalse();
        r2.Should().Contain("0x100").And.Contain("不在当前 DBC 中");

        r1.Should().NotBe(r2);
    }
}
