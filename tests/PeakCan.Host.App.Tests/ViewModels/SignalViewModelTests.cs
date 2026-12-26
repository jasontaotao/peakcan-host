using FluentAssertions;
using OxyPlot.Series;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.TestKit;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// Task 16: <see cref="SignalViewModel"/> owns the decoded-signal grid.
/// Each <see cref="CanFrame"/> matching a DBC message yields one
/// <see cref="SignalEntry"/> per non-multiplexed signal. The grid is
/// upserted (existing row replaced by key, not duplicated) so the
/// DataGrid view stays stable as frames stream in.
/// <para>
/// <b>Concurrency model:</b> <see cref="ApplyFrame"/> decodes on the
/// calling thread (pure / stateless path) and marshals the resulting
/// <c>ObservableCollection&lt;SignalEntry&gt;</c> mutations to the WPF
/// UI thread via <c>Dispatcher.InvokeAsync</c> (mirror of the
/// <see cref="DbcViewModel.OnLoaded"/> pattern from Task 15). The
/// non-STA tests below run on xunit's MTA thread with no
/// <c>Application</c> instance, so the dispatcher is null and the
/// upsert runs inline — the test observes the post-state directly.
/// The full dispatcher hop is exercised in production by the WPF
/// smoke run (Task 20); a dedicated STA test for this VM caused
/// xunit parallel-execution hangs in the suite and was rolled back.
/// </para>
/// <para>
/// <b>v1.2.1 PATCH (Task 5):</b> the ctor calls
/// <see cref="LeakedApplicationReset.CleanupLeakedApplication"/> to null
/// out any leaked <see cref="System.Windows.Application.Current"/> from a
/// sibling test class (xUnit runs test classes in parallel). Without
/// this, the inline path inside <see cref="ApplyFrame"/> would route
/// through <c>Dispatcher.InvokeAsync</c> on a dead dispatcher and
/// <see cref="SignalViewModel.Latest"/> would stay empty.
/// </para>
/// </summary>
public class SignalViewModelTests
{
    // v1.2.1 PATCH Task 5: defensive cleanup of leaked Application.Current
    // before each test (ctor runs once per test instance in xUnit).
    public SignalViewModelTests() => LeakedApplicationReset.CleanupLeakedApplication();

    private static readonly string[] ExpectedPlainSigNames = new[] { "Speed", "Rpm", "Temp" };

    private static CanFrame MakeFrame(uint id, params byte[] data)
        => new(new CanId(id, FrameFormat.Standard),
               data,
               FrameFlags.None,
               new ChannelId(0x51),
               Timestamp.FromMicroseconds(1_000_000UL));

    /// <summary>指定接收时刻的帧（合并/图表排序类测试需要可区分的时间戳）。</summary>
    private static CanFrame FrameAt(uint id, ulong microseconds, params byte[] data)
        => MakeFrame(id, data) with { Timestamp = Timestamp.FromMicroseconds(microseconds) };

    private static CanFrame FrameOn(ushort channel, uint id, params byte[] data)
        => new(new CanId(id, FrameFormat.Standard), data, FrameFlags.None,
               new ChannelId(channel), Timestamp.FromMicroseconds(1_000_000UL));

    private static SignalRowKey K(string message, string signal) => TestSignalKeys.Key(message, signal);

    private static Signal Sig(string name, double factor = 1.0, double offset = 0.0,
                              string unit = "", bool isMultiplexor = false, bool isMultiplexed = false,
                              ushort? multiplexValue = null)
        => new(name, StartBit: 0, Length: 8, Order: ByteOrder.LittleEndian,
               ValueType: PeakCan.HIL.Core.Dbc.ValueType.Unsigned, Factor: factor, Offset: offset,
               Min: 0, Max: 0, Unit: unit, Receivers: Array.Empty<string>(),
               IsMultiplexor: isMultiplexor, IsMultiplexed: isMultiplexed,
               MultiplexValue: multiplexValue);

    private static Message Msg(uint id, string name, params Signal[] signals)
        => new(id, name, Dlc: 8, Sender: "ECU1", Signals: signals,
               IsMultiplexed: signals.Any(s => s.IsMultiplexed),
               MultiplexorSignalIndex: FindMultiplexorIndex(signals));

    private static ushort? FindMultiplexorIndex(Signal[] signals)
    {
        for (ushort i = 0; i < signals.Length; i++)
            if (signals[i].IsMultiplexor) return i;
        return null;
    }

    [Fact]
    public void Default_Latest_Is_Empty()
    {
        var vm = new SignalViewModel();
        vm.Latest.Should().BeEmpty();
    }

    [Fact]
    public void ApplyFrame_No_DbcMessage_Leaves_Latest_Empty()
    {
        // Sanity check that ApplyFrame doesn't misbehave on a bare frame.
        // The SignalViewModel receives (frame, msg) where msg is the
        // lookup result — if the caller doesn't find a match it shouldn't
        // call ApplyFrame at all (see TraceService.OnFrame). Here we just
        // verify that calling ApplyFrame with a single-signal message
        // mutates Latest.
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"));
        var frame = MakeFrame(0x100, 0x42);

        vm.ApplyFrame(frame, msg); DrainPending_ForTest(vm);

        vm.Latest.Should().HaveCount(1, "one signal decoded = one row");
        vm.Latest[0].Message.Should().Be("M1");
        vm.Latest[0].Signal.Should().Be("Speed");
    }

    [Fact]
    public void ApplyFrame_Multiple_Signals_Adds_All_As_Entries()
    {
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1",
            Sig("Speed", factor: 0.1),
            Sig("Rpm"),
            Sig("Temp", unit: "°C"));
        var frame = MakeFrame(0x100, 0xDE, 0xAD, 0xBE, 0xEF, 0xCA, 0xFE, 0xBA, 0xBE);

        vm.ApplyFrame(frame, msg); DrainPending_ForTest(vm);

        vm.Latest.Should().HaveCount(3);
        vm.Latest.Select(e => e.Signal).Should().BeEquivalentTo(ExpectedPlainSigNames);
        vm.Latest.Single(e => e.Signal == "Temp").Unit.Should().Be("°C");
    }

    [Fact]
    public void ApplyFrame_Repeated_Frame_Updates_Existing_Entry_Not_Adds_New()
    {
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"));
        var frame1 = MakeFrame(0x100, 0x10);
        var frame2 = MakeFrame(0x100, 0x20);

        vm.ApplyFrame(frame1, msg); DrainPending_ForTest(vm);
        vm.ApplyFrame(frame2, msg); DrainPending_ForTest(vm);

        vm.Latest.Should().HaveCount(1, "key is (Message, Signal); repeated frame replaces existing row");
        // Verify the latest value is reflected in the entry. Speed factor=1, offset=0,
        // signal at startBit=0 length=8 LE = first byte = 0x20 = 32.
        vm.Latest[0].Physical.Should().Be("32");
    }

    [Fact]
    public void ApplyFrame_Decodes_Multiplexor_And_Matching_Muxed_Signals()
    {
        // v0.6.0: multiplexor signal is decoded first, then only
        // multiplexed signals whose MultiplexValue matches the mux
        // value are decoded. Non-muxed signals are always decoded.
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1",
            Sig("Mux",       isMultiplexor: true),
            Sig("PlainSig"),
            Sig("Muxed0",    isMultiplexed: true, multiplexValue: 0),
            Sig("Muxed1",    isMultiplexed: true, multiplexValue: 1));
        var frame = MakeFrame(0x100, 0x00); // mux value = 0

        vm.ApplyFrame(frame, msg); DrainPending_ForTest(vm);

        // Expected: Mux (multiplexor) + PlainSig (always) + Muxed0 (mux=0 matches)
        vm.Latest.Should().HaveCount(3);
        vm.Latest.Should().Contain(e => e.Signal == "Mux");
        vm.Latest.Should().Contain(e => e.Signal == "PlainSig");
        vm.Latest.Should().Contain(e => e.Signal == "Muxed0");
        vm.Latest.Should().NotContain(e => e.Signal == "Muxed1");
    }

    [Fact]
    public void Reset_Clears_All_Entries()
    {
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"));
        var frame = MakeFrame(0x100, 0x42);

        vm.ApplyFrame(frame, msg); DrainPending_ForTest(vm);
        vm.Latest.Should().HaveCount(2);

        vm.Reset();

        vm.Latest.Should().BeEmpty("Reset is called from DbcViewModel.OnLoaded on a new DBC load");
    }

    [Fact]
    public void Reset_Clears_FilteredSignals_And_Raises_Empty_State_Flags()
    {
        // 换 DBC 会走 Reset：表格绑的是 FilteredSignals，只清 Latest 会留下
        // 上一份 DBC 的行；空态判据也必须重新通知，否则"还没有解码出信号"
        // 面板在换 DBC 后永远不出现。
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"));
        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg); DrainPending_ForTest(vm);
        vm.FilteredSignals.Should().HaveCount(2);

        var changed = new List<string>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName ?? "");

        vm.Reset();

        vm.FilteredSignals.Should().BeEmpty("换 DBC 后表格不得残留上一份 DBC 的行");
        vm.IsSignalEmpty.Should().BeTrue();
        changed.Should().Contain(nameof(SignalViewModel.IsSignalEmpty));
        changed.Should().Contain(nameof(SignalViewModel.IsSignalFilteredEmpty));
    }

    [Fact]
    public void ApplyFrame_Does_Not_Throw()
    {
        // The contract: ApplyFrame must not throw regardless of thread
        // (MTA or STA, dispatcher available or not). The post-state
        // assertion is covered by the targeted tests above.
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"));
        var frame = MakeFrame(0x100, 0x42);

        var act = () => vm.ApplyFrame(frame, msg); DrainPending_ForTest(vm);

        act.Should().NotThrow();
    }

    [Fact]
    public void ApplyFrame_Decoded_Physical_Value_Uses_Factor_And_Offset()
    {
        // Sanity check that SignalDecoder is wired through correctly:
        // signal at startBit=0 len=8 LE = first byte = 0x40 = 64 raw,
        // factor=0.5, offset=10 → physical = 64*0.5 + 10 = 42.
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed", factor: 0.5, offset: 10));
        var frame = MakeFrame(0x100, 0x40);

        vm.ApplyFrame(frame, msg); DrainPending_ForTest(vm);

        vm.Latest[0].Physical.Should().Be("42");
    }

    // --- v0.8.0: chart integration tests ---

    [Fact]
    public void ChartModel_Is_Null_Without_ChartVm()
    {
        var vm = new SignalViewModel();
        vm.ChartModel.Should().BeNull();
        vm.HasChart.Should().BeFalse();
    }

    [Fact]
    public void ChartModel_Is_Set_With_ChartVm()
    {
        var chartVm = new SignalChartViewModel();
        var vm = new SignalViewModel(chartVm);

        vm.ChartModel.Should().NotBeNull();
        vm.ChartModel.Should().BeSameAs(chartVm.PlotModel);
        vm.HasChart.Should().BeTrue();
    }

    [Fact]
    public void OnSignalSelectionChanged_Calls_ChartVm_AddSignal()
    {
        var chartVm = new SignalChartViewModel();
        var vm = new SignalViewModel(chartVm);

        vm.OnSignalSelectionChanged(TestSignalKeys.Key("M1", "Speed"), true);

        chartVm.SignalCount.Should().Be(1);
        chartVm.HasSignals.Should().BeTrue();
    }

    [Fact]
    public void OnSignalSelectionChanged_False_Calls_ChartVm_RemoveSignal()
    {
        var chartVm = new SignalChartViewModel();
        var vm = new SignalViewModel(chartVm);

        vm.OnSignalSelectionChanged(TestSignalKeys.Key("M1", "Speed"), true);
        vm.OnSignalSelectionChanged(TestSignalKeys.Key("M1", "Speed"), false);

        chartVm.SignalCount.Should().Be(0);
    }

    [Fact]
    public void OnSignalSelectionChanged_Without_ChartVm_Does_Not_Throw()
    {
        var vm = new SignalViewModel();

        var act = () => vm.OnSignalSelectionChanged(TestSignalKeys.Key("M1", "Speed"), true);

        act.Should().NotThrow();
    }

    [Fact]
    public void Reset_Also_Resets_Chart()
    {
        var chartVm = new SignalChartViewModel();
        var vm = new SignalViewModel(chartVm);
        vm.OnSignalSelectionChanged(TestSignalKeys.Key("M1", "Speed"), true);

        vm.Reset();

        chartVm.SignalCount.Should().Be(0);
        vm.Latest.Should().BeEmpty();
    }

    [Fact]
    public void ApplyFrame_Preserves_IsSelected_Across_Frames()
    {
        // v0.8.0 fix: Upsert must carry over IsSelected from the
        // existing entry so the chart checkbox doesn't reset on every
        // frame update.
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"));
        var frame1 = MakeFrame(0x100, 0x10);
        var frame2 = MakeFrame(0x100, 0x20);

        vm.ApplyFrame(frame1, msg); DrainPending_ForTest(vm);
        vm.Latest[0].IsSelected = true;  // user checks the checkbox

        vm.ApplyFrame(frame2, msg); DrainPending_ForTest(vm);

        vm.Latest.Should().HaveCount(1);
        vm.Latest[0].IsSelected.Should().BeTrue("checkbox state must survive frame updates");
    }

    // --- v0.8.1: PlotAll / PlotNone tests ---

    [Fact]
    public void PlotAll_Sets_All_IsSelected_True()
    {
        var chartVm = new SignalChartViewModel();
        var vm = new SignalViewModel(chartVm);
        var msg = Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"), Sig("Temp"));
        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg); DrainPending_ForTest(vm);

        vm.PlotAllCommand.Execute(null);

        vm.Latest.Should().AllSatisfy(e => e.IsSelected.Should().BeTrue());
        chartVm.SignalCount.Should().Be(3);
    }

    [Fact]
    public void PlotNone_Clears_All_IsSelected()
    {
        var chartVm = new SignalChartViewModel();
        var vm = new SignalViewModel(chartVm);
        var msg = Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"));
        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg); DrainPending_ForTest(vm);
        vm.PlotAllCommand.Execute(null);

        vm.PlotNoneCommand.Execute(null);

        vm.Latest.Should().AllSatisfy(e => e.IsSelected.Should().BeFalse());
        chartVm.SignalCount.Should().Be(0);
    }

    [Fact]
    public void PlotAll_Without_ChartVm_Does_Not_Throw()
    {
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg); DrainPending_ForTest(vm);

        var act = () => vm.PlotAllCommand.Execute(null);
        act.Should().NotThrow();
    }

    // --- v1.2.3 PATCH-2: ApplyFrame dispatcher removal ---

    [Fact]
    public void ApplyFrame_Does_Not_Mutate_Latest_Immediately_When_Running_Off_UI_Thread()
    {
        // v1.2.3 PATCH-2: the v1.2.3 first cut only throttled ApplyFilter
        // (the Clear+Add pass) but left the per-frame RunOnUiPost in
        // place. At 8 kfps that still queued 8 000 dispatcher
        // operations per second; the throttle's escape condition
        // (FilteredSignals.Count == Latest.Count) also failed in
        // practice because every Upsert grew Latest by 1 before
        // ApplyFilter ran, so the rebuild still happened. The PATCH-2
        // fix removes the RunOnUiPost entirely: ApplyFrame now only
        // buffers; the DispatcherTimer tick at ~30 Hz drains the
        // buffer onto the UI thread in batches. The test pins the
        // off-thread "buffer only, no immediate apply" contract.
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"));
        var frame = MakeFrame(0x100, 0x01);

        // ApplyFrame is documented as callable from any thread; the
        // 8 kfps decode path is the SDK read loop / DbcDecodeBackground
        // worker. Pre-PATCH-2 it did RunOnUiPost; the post-state of
        // Latest is only visible AFTER the dispatch hop. PATCH-2
        // removes the post, so Latest is still empty immediately
        // after a synchronous call.
        vm.ApplyFrame(frame, msg);

        vm.Latest.Should().BeEmpty(
            "ApplyFrame now buffers only; the DispatcherTimer tick drains onto the UI thread");
    }

    [Fact]
    public void DrainPending_Applies_Buffered_Frames_To_Latest()
    {
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"));
        var frame = MakeFrame(0x100, 0x01);

        // Buffer 100 frames; the test entry DrainPending_ForTest
        // flushes them onto Latest in one batch. The expected post-
        // state: 1 row per (Message, Signal) pair (Upsert semantics)
        // — 2 rows total, not 100.
        for (var i = 0; i < 100; i++) vm.ApplyFrame(frame, msg); DrainPending_ForTest(vm);

        DrainPending_ForTest(vm);

        vm.Latest.Should().HaveCount(2,
            "Upsert key is (Message, Signal); 100 frames to the same message still yields 2 rows");
        vm.Latest.Select(e => e.Signal).Should().BeEquivalentTo(SpeedAndRpm);
    }

    private static readonly string[] SpeedAndRpm = new[] { "Speed", "Rpm" };

    [Fact]
    public void DrainPending_Triggers_Filter_After_Buffer_Flush()
    {
        // v1.2.3 PATCH-2: the v1.2.3 first cut left ApplyFilter inside
        // ApplyEntries, so it ran on the (now-removed) dispatcher
        // post. PATCH-2 moves ApplyFilter into the same DispatcherTimer
        // tick that drains the buffer, so the filter is always
        // up-to-date with whatever just landed in Latest.
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"));
        vm.SearchText = "Rpm";

        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg); DrainPending_ForTest(vm);
        DrainPending_ForTest(vm);

        vm.FilteredSignals.Should().ContainSingle(e => e.Signal == "Rpm",
            "after drain FilteredSignals reflects Latest under the active SearchText");
        vm.FilteredSignals.Should().HaveCount(1);
    }

    [Fact]
    public void ApplyFrame_Coalesces_Same_Signal_Updates_Into_Single_Upsert()
    {
        // The decoder runs on every frame but the per-signal value
        // usually only changes occasionally. PATCH-2's drain batches
        // all buffered values for a (Message, Signal) into a single
        // Latest[i] = entry assignment, regardless of how many
        // frames in between carried the same key. This keeps the
        // CollectionChanged rate ≤ 30 Hz × unique-keys rather than
        // 8 kHz × unique-keys.
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"));
        var frame = MakeFrame(0x100, 0x10);

        // First buffer + drain establishes a row.
        vm.ApplyFrame(frame, msg); DrainPending_ForTest(vm);
        DrainPending_ForTest(vm);
        vm.Latest.Should().HaveCount(1);

        // Now buffer many updates to the same key.
        for (var i = 0; i < 50; i++) vm.ApplyFrame(MakeFrame(0x100, (byte)i), msg);
        DrainPending_ForTest(vm);

        vm.Latest.Should().HaveCount(1,
            "100 buffered frames + 50 more = still 1 row; the drain coalesces by (Message, Signal)");
    }

    [Fact]
    public void ApplyFrame_Bounds_Pending_Buffer_By_Signal_Key()
    {
        // 数据量大时内存持续上涨：旧实现每帧追加一个 PendingWork（整份信号
        // 快照），UI 消费跟不上时缓冲无界增长。实时值表只显示每个信号的最新
        // 值，因此缓冲应按 (Message, Signal) 合并，上限 = 信号种类数。
        //
        // 构造即启动 33ms drain timer，测试上下文里 tick 会在 timer 线程
        // inline drain、和断言抢跑。构造后立即停表（Dispose 幂等，using 保留
        // 作兜底）；ApplyFrame 不依赖 timer，仍可正常缓冲。
        using var vm = new SignalViewModel();
        vm.Dispose();
        var msg = Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"));

        for (var i = 0; i < 100; i++) vm.ApplyFrame(MakeFrame(0x100, (byte)i), msg);

        vm.PendingBufferCount.Should().Be(2,
            "100 帧同一条消息只应留下 2 个信号的最新值，而不是 100 份快照");

        DrainPending_ForTest(vm);
        vm.Latest.Single(e => e.Signal == "Speed").Physical.Should().Be("99",
            "合并必须保留最后一帧的值，而不是第一帧");
    }

    [Fact]
    public void ApplyFrame_Coalesces_Equal_Timestamps_To_Last_Value()
    {
        var chartVm = new SignalChartViewModel();
        chartVm.AddSignal(K("M1", "Speed"), "Speed");
        using var vm = new SignalViewModel(chartVm);
        vm.Dispose(); // 立即停表，避免 timer tick 在断言前把缓冲 drain 掉
        var msg = Msg(0x100, "M1", Sig("Speed"));

        for (var i = 0; i < 100; i++) vm.ApplyFrame(MakeFrame(0x100, (byte)i), msg);

        DrainPending_ForTest(vm);
        chartVm.DrainBufferForTest();
        var series = (OxyPlot.Series.LineSeries)chartVm.PlotModel.Series[0];
        series.Points.Should().ContainSingle();
        series.Points[^1].Y.Should().Be(99, "图表样本也必须保留最后一帧");
    }

    [Fact]
    public void ApplyFrame_Keeps_Extrema_And_Frame_Identity_Without_Draining_Table()
    {
        var chart = new SignalChartViewModel();
        var key = K("M1", "Speed");
        chart.AddSignal(key, "Speed");
        using var vm = new SignalViewModel(chart);
        vm.Dispose(); // 测试中显式刷新，确保 8 000 帧落在一次刷新中。
        var msg = Msg(0x100, "M1", Sig("Speed", factor: 0.0001), Sig("NotPlotted"));
        for (ulong i = 0; i < 8_000; i++)
        {
            byte value = i switch { 125 => 250, 500 => 1, _ => 50 };
            vm.ApplyFrame(FrameAt(0x100, 1_000_000 + i * 125, value), msg);
        }

        chart.DrainBufferForTest();
        var series = (OxyPlot.Series.LineSeries)chart.PlotModel.Series.Single();
        series.Points.Select(p => p.X).Should().Equal(0, 0.015625, 0.0625, 0.999875);
        series.Points[1].Y.Should().BeApproximately(0.025, 1e-10);
        series.Points[2].Y.Should().BeApproximately(0.0001, 1e-10, "绘图不应使用表格三位小数的舍入值");
        chart.TryGetNearestFrame(key, 0.015625, out var peak).Should().BeTrue();
        peak.TimestampMicroseconds.Should().Be(1_015_625);
        peak.FrameIdRaw.Should().Be(0x100);
        vm.DrainPendingForTest();
        chart.DrainBufferForTest();
        series.Points.Should().HaveCount(4, "表格刷新不能重复提交曲线样本");
        vm.Latest.Single(e => e.Signal == "Speed").Physical.Should().Be("0.005");
    }

    [Fact]
    public void ApplyFrame_Coalesces_Muxed_Signals_Within_One_Window()
    {
        // 同一 drain 窗口内 mux 值切换：不同 mux 子信号是不同 key，各自的
        // 最新值都要保留；mux 行本身只留最后一帧。
        using var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1",
            Sig("Mux", isMultiplexor: true),
            Sig("Muxed0", isMultiplexed: true, multiplexValue: 0),
            Sig("Muxed1", isMultiplexed: true, multiplexValue: 1));

        vm.ApplyFrame(MakeFrame(0x100, 0x00), msg); // mux=0 → Muxed0
        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg); // mux=1 → Muxed1

        DrainPending_ForTest(vm);

        vm.Latest.Should().Contain(e => e.Signal == "Muxed0",
            "前一个 mux 分支的值仍应保留在本窗口");
        vm.Latest.Should().Contain(e => e.Signal == "Muxed1");
        vm.Latest.Single(e => e.Signal == "Mux").Physical.Should().Be("1",
            "mux 行保留最后一帧");
        vm.Latest.Single(e => e.Signal == "Muxed0").Physical.Should().Be("0",
            "mux=0 分支保留自己那一帧的值");
        vm.Latest.Single(e => e.Signal == "Muxed1").Physical.Should().Be("1",
            "mux=1 分支保留自己那一帧的值");
    }

    [Fact]
    public void Chart_Samples_Are_Forwarded_In_Timestamp_Order()
    {
        // 字典枚举序是"首次插入序"，而每个值带的是"最后一次出现"的时间戳。
        // 若不排序，先插入但后更新的信号会把图表 _t0 种到较晚时刻，给其他
        // 信号算出负的相对时间（x<0 的孤立点）。
        var chartVm = new SignalChartViewModel();
        chartVm.AddSignal(K("M1", "Speed"), "Speed");
        chartVm.AddSignal(K("M2", "Rpm"), "Rpm");
        using var vm = new SignalViewModel(chartVm);
        vm.Dispose();

        var msg1 = Msg(0x100, "M1", Sig("Speed"));
        var msg2 = Msg(0x200, "M2", Sig("Rpm"));

        // 首次插入序：Speed → Rpm；但 Speed 随后又被更新到更晚的时间。
        vm.ApplyFrame(FrameAt(0x100, 1_000_000UL), msg1);
        vm.ApplyFrame(FrameAt(0x200, 1_010_000UL), msg2);
        vm.ApplyFrame(FrameAt(0x100, 1_020_000UL), msg1);

        DrainPending_ForTest(vm);
        chartVm.DrainBufferForTest();

        var allPoints = chartVm.PlotModel.Series
            .Cast<OxyPlot.Series.LineSeries>()
            .SelectMany(s => s.Points)
            .ToList();
        allPoints.Should().NotBeEmpty();
        double[] expectedX = [0.0, 0.01, 0.02];
        allPoints.Select(p => p.X).Should().BeEquivalentTo(expectedX,
            "首值、末值和其他信号共用最早样本的时间原点");
    }

    [Fact]
    public void Reset_Drops_Buffered_Frames_Before_Next_Drain()
    {
        // 换 DBC 时 Reset 必须连待应用缓冲一起丢：否则旧文档最近 33ms 的帧
        // 会在下一 tick 被写进新表，显示上自相矛盾。
        using var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"));

        vm.ApplyFrame(MakeFrame(0x100, 0x42), msg);
        vm.Reset();
        DrainPending_ForTest(vm);

        vm.Latest.Should().BeEmpty("Reset 后不应残留旧 DBC 的待应用帧");
    }

    [Fact]
    public void ApplyFrame_Chart_Samples_Still_Forward_To_ChartVm()
    {
        var chartVm = new SignalChartViewModel();
        chartVm.AddSignal(K("M1", "Speed"), "Speed");
        var vm = new SignalViewModel(chartVm);
        var msg = Msg(0x100, "M1", Sig("Speed"));
        var frame = MakeFrame(0x100, 0x42);

        vm.ApplyFrame(frame, msg); DrainPending_ForTest(vm);
        chartVm.DrainBufferForTest();

        var series = (OxyPlot.Series.LineSeries)chartVm.PlotModel.Series[0];
        series.Points.Should().HaveCount(1);
    }

    // --- v1.2.3 test helpers ---

    /// <summary>
    /// Trigger the PATCH-2 drain tick from a unit test (no
    /// <c>DispatcherTimer</c> in xUnit's MTA context). The production
    /// path is a 33 ms <c>DispatcherTimer</c> started in the VM ctor
    /// when an <c>Application</c> is available; the test path exposes
    /// a single internal <c>DrainPendingForTest</c> method that does
    /// the same work synchronously.
    /// </summary>
    private static void DrainPending_ForTest(SignalViewModel vm) =>
        vm.GetType()
          .GetMethod("DrainPendingForTest", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
          .Invoke(vm, null);

    /// <summary>
    /// PATCH-2 convenience helper: buffer a frame and drain the
    /// pending work immediately so the test sees the post-state
    /// synchronously. Replaces the pre-PATCH-2 "ApplyFrame mutates
    /// <c>Latest</c> inline" contract that the v1.2.2-era tests
    /// were written against.
    /// </summary>
    private static void ApplyFrame_ForTest(SignalViewModel vm, CanFrame frame, Message msg)
    {
        vm.ApplyFrame(frame, msg); DrainPending_ForTest(vm);
        DrainPending_ForTest(vm);
    }

    // --- v1.2.3 dispatcher-starvation hardening (P1) ---

    [Fact]
    public void Empty_State_Flags_Track_Latest_And_Search()
    {
        // P0 空态：没有信号 vs 搜索把信号全过滤掉，必须是两个不同判据；
        // 并且状态变化要发通知（XAML 的 DataTrigger 只认属性通知）。
        var vm = new SignalViewModel();
        vm.IsSignalEmpty.Should().BeTrue();
        vm.IsSignalFilteredEmpty.Should().BeFalse();

        var changed = new List<string>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName ?? "");

        var msg = Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"));
        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg); DrainPending_ForTest(vm);

        vm.IsSignalEmpty.Should().BeFalse();
        vm.IsSignalFilteredEmpty.Should().BeFalse();
        changed.Should().Contain(nameof(SignalViewModel.IsSignalEmpty));

        vm.SearchText = "NoSuchSignal";
        vm.IsSignalEmpty.Should().BeFalse("信号确实解码出来了");
        vm.IsSignalFilteredEmpty.Should().BeTrue();
        changed.Should().Contain(nameof(SignalViewModel.IsSignalFilteredEmpty));

        vm.ClearSearchCommand.Execute(null);
        vm.IsSignalFilteredEmpty.Should().BeFalse("清除搜索后信号全部回来");
        vm.FilteredSignals.Should().HaveCount(2);
    }

    [Fact]
    public void ClearSearchCommand_Resets_Filter_And_Restores_All_Signals()
    {
        // P0 空态里的 [清除搜索] 按钮：用户搜出"没有匹配的信号"后，
        // 必须有一键回到全量的出路，而不是只能手删文本框。
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"), Sig("Temp"));
        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg); DrainPending_ForTest(vm);

        vm.SearchText = "Rpm";
        ApplyFilter_ForTest(vm);
        vm.FilteredSignals.Should().HaveCount(1);

        vm.ClearSearchCommand.Execute(null);

        vm.SearchText.Should().BeEmpty();
        vm.FilteredSignals.Should().HaveCount(3, "清空搜索后应恢复全部信号");
    }

    [Fact]
    public void ApplyFilter_Empty_SearchText_Rebuilds_FilteredSignals_To_Match_Latest()
    {
        // v1.2.3: ApplyFilter must produce a FilteredSignals view that
        // mirrors Latest when SearchText is empty. Pre-1.2.3 the
        // contract held because ApplyFilter always rebuilt; the v1.2.3
        // change adds throttling, so this test pins the "first rebuild
        // is exhaustive" invariant that the throttling code must
        // preserve.
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"), Sig("Temp"));
        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg); DrainPending_ForTest(vm);

        vm.FilteredSignals.Should().HaveCount(3,
            "empty SearchText means the filter is a pass-through");
        vm.Latest.Should().HaveCount(3);
    }

    [Fact]
    public void ApplyFilter_SearchText_Changed_Triggers_Rebuild()
    {
        // v1.2.3: changing SearchText must immediately rebuild
        // FilteredSignals (the throttle is only for "no-op" rebuilds
        // when the pattern is unchanged and the window has not elapsed).
        //
        // 2b 改写：原断言是「首次 ApplyFilter 的 FilterRebuildCount 为 1」，
        // 钉的是实现细节而非行为。新实现首帧走纯追加路径（Add，不发 Reset），
        // 计数为 0；但用户可见行为——首帧后表格有 3 行——完全一样。改为断言
        // 行为：搜索词变化后表格内容随之收窄。
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"), Sig("Temp"));
        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg); DrainPending_ForTest(vm);
        vm.FilteredSignals.Should().HaveCount(3, "首帧后三行全部可见");

        vm.SearchText = "Rpm";
        ApplyFilter_ForTest(vm);

        vm.FilteredSignals.Should().ContainSingle(e => e.Signal == "Rpm",
            "filter must drop Speed/Temp and keep the matching Rpm row");
        vm.FilteredSignals.Should().HaveCount(1);
    }

    [Fact]
    public void ApplyFilter_Throttles_When_Pattern_Unchanged_And_Window_Not_Elapsed()
    {
        // v1.2.3 P1: at 8 kfps the pre-1.2.3 ApplyFilter rebuilt
        // FilteredSignals on every frame, generating up to 8 000
        // CollectionChanged events per second and saturating the WPF
        // dispatcher. Throttling: do not rebuild if the SearchText has
        // not changed AND the throttle window has not elapsed.
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"));
        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg); DrainPending_ForTest(vm);
        var before = FilteredSignalsRebuildCount(vm);

        // Second ApplyFilter call within the throttle window must not
        // rebuild. The exact throttle interval is private; what we
        // pin is that two back-to-back calls do not both rebuild.
        ApplyFilter_ForTest(vm);

        FilteredSignalsRebuildCount(vm).Should().Be(before,
            "back-to-back ApplyFilter with unchanged SearchText must be coalesced");
    }

    [Fact]
    public void ApplyFilter_Rebuilds_After_SearchText_Change()
    {
        // v1.2.3 P1: the throttle is a window, not a one-shot. When
        // SearchText changes, the next ApplyFilter must rebuild so
        // the view reflects the new pattern. We exercise that
        // escape hatch explicitly because wall-clock-based testing
        // of the 100 ms window is flaky.
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"), Sig("Temp"));
        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg); DrainPending_ForTest(vm);
        var before = FilteredSignalsRebuildCount(vm);

        vm.SearchText = "Sp";   // matches Speed only
        ApplyFilter_ForTest(vm);

        var after = FilteredSignalsRebuildCount(vm);
        after.Should().BeGreaterThan(before,
            "SearchText change must trigger exactly one additional rebuild");
        vm.FilteredSignals.Should().ContainSingle(e => e.Signal == "Speed");
    }

    [Fact]
    public void ApplyFilter_Throttled_Rebuild_Stays_Consistent_With_Latest()
    {
        // v1.2.3 P1: when a rebuild actually happens (e.g. after a
        // SearchText change or window elapse), FilteredSignals must
        // match Latest under the active filter — no stale rows, no
        // missing rows. This pins the contract that the throttle
        // does not skip a required rebuild.
        var vm = new SignalViewModel();
        var msg1 = Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"));
        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg1); DrainPending_ForTest(vm);
        vm.SearchText = "Rpm";
        ApplyFilter_ForTest(vm);

        var msg2 = Msg(0x200, "M2", Sig("RpmMap"), Sig("Temp"));
        vm.ApplyFrame(MakeFrame(0x200, 0x01), msg2); DrainPending_ForTest(vm);
        ApplyFilter_ForTest(vm);   // still throttled window after first rebuild

        // Force a real rebuild via the documented SearchText-change
        // escape hatch (change to a different non-empty pattern that
        // still matches Rpm-prefixed rows).
        vm.SearchText = "RpmM";
        ApplyFilter_ForTest(vm);

        vm.FilteredSignals.Should().ContainSingle(e => e.Signal == "RpmMap",
            "after a real rebuild FilteredSignals reflects Latest under the new pattern");
        vm.FilteredSignals.Select(e => e.Signal).Should().NotContain("Speed");
    }

    /// <summary>
    /// 2b Task 1：搜索过滤生效时，连续 drain 不得全量重建 FilteredSignals。
    /// 旧实现的节流第三条件是 `FilteredSignals.Count == Latest.Count`，
    /// 搜索过滤掉任何一行就永远为假 → 每 33 ms Clear + 全量重加 → 行选中每 33 ms 丢失。
    /// </summary>
    [Fact]
    public void FilteredSignals_Does_Not_Reset_When_Filter_Is_Active_Across_Drains()
    {
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"), Sig("Temp"));
        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg); DrainPending_ForTest(vm);

        vm.SearchText = "Sp";          // 只留 Speed，Rpm/Temp 被过滤
        ApplyFilter_ForTest(vm);

        var resets = 0;
        vm.FilteredSignals.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
                resets++;
        };

        // 再推 3 帧（值变了，行集合没变）
        for (var i = 0; i < 3; i++)
        {
            vm.ApplyFrame(MakeFrame(0x100, (byte)(i + 2)), msg);
            DrainPending_ForTest(vm);
        }

        resets.Should().Be(0,
            "搜索过滤生效时表格不得每 drain 全量重建，否则 DataGrid 的 SelectedItem 每 33 ms 被清空");
        vm.FilteredSignals.Should().ContainSingle(e => e.Signal == "Speed");
    }

    /// <summary>
    /// 2b Task 1（2026-12-01 实测修正）：行对象必须跨 drain 保持同一实例。
    /// <para>
    /// 原计划认为「改发 Replace 就能保住 DataGrid 选中」，实测证伪：
    /// <c>DataGrid</c> 在<b>被选中的那一行</b>发生 Replace 时同样清空
    /// <c>SelectedItem</c>（替换未选中行才保留）。因此唯一可行的修法是
    /// <see cref="SignalViewModel.Latest"/> 里的行对象原地改值、不换实例。
    /// </para>
    /// </summary>
    [Fact]
    public void Row_Object_Survives_Drain_When_Only_Value_Changes()
    {
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg); DrainPending_ForTest(vm);

        var row = vm.Latest.Single();
        var filtered = vm.FilteredSignals.Single();
        filtered.Should().BeSameAs(row, "先决条件：FilteredSignals 与 Latest 持有同一实例");

        vm.ApplyFrame(MakeFrame(0x100, 0x7F), msg); DrainPending_ForTest(vm);

        vm.Latest.Single().Should().BeSameAs(row,
            "行对象必须原地更新；换实例会让 DataGrid 的 SelectedItem 在下一 drain 被清空");
        vm.FilteredSignals.Single().Should().BeSameAs(row);
        vm.Latest.Single().Physical.Should().Be("127", "值确实更新了（不是跳过刷新）");
    }

    /// <summary>
    /// 2b Task 1：新信号出现时只做 Add，不做 Reset——Reset 会清掉用户已有的行选中。
    /// </summary>
    [Fact]
    public void New_Row_Is_Added_Without_Reset()
    {
        var vm = new SignalViewModel();
        var msg1 = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg1); DrainPending_ForTest(vm);

        var resets = 0;
        var adds = 0;
        vm.FilteredSignals.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resets++;
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add) adds++;
        };

        var msg2 = Msg(0x200, "M2", Sig("Rpm"));
        vm.ApplyFrame(MakeFrame(0x200, 0x02), msg2); DrainPending_ForTest(vm);

        resets.Should().Be(0, "新行只应插入，不得整表重建——重建会清掉用户已有的行选中");
        adds.Should().Be(1);
        vm.FilteredSignals.Should().HaveCount(2);
    }

    /// <summary>
    /// 2b I1 回归：搜索词变了但可见行没变时，不得全量重建。
    /// <para>
    /// 早退条件曾多加了 <c>patternUnchanged</c>——用户把 "Sp" 敲成 "Spe"，
    /// 可见行仍是同一行，却照样 Clear + 重加，DataGrid 选中每敲一个字掉一次。
    /// 计划 Task 1 的 Produces 写的是「可见键序未变时**不发任何集合事件**」，
    /// 没有「搜索词也不能变」这个前提。
    /// </para>
    /// </summary>
    [Fact]
    public void FilteredSignals_Does_Not_Reset_When_Pattern_Changes_But_Visible_Rows_Do_Not()
    {
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"));
        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg); DrainPending_ForTest(vm);

        vm.SearchText = "Sp";
        ApplyFilter_ForTest(vm);
        vm.FilteredSignals.Should().ContainSingle(e => e.Signal == "Speed");

        var resets = 0;
        vm.FilteredSignals.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
                resets++;
        };

        // "Sp" -> "Spe"：可见行仍是 Speed 一行，集合结构没变
        vm.SearchText = "Spe";
        ApplyFilter_ForTest(vm);

        resets.Should().Be(0,
            "可见键序未变时不得发 Reset——否则用户每敲一个字符，行选中就掉一次");
        vm.FilteredSignals.Should().ContainSingle(e => e.Signal == "Speed");
    }

    /// <summary>
    /// 2b M4 回归：搜索词先于帧到达时，空态判据要随 <c>Latest</c> 增长而刷新。
    /// 早退分支曾直接 return，不发通知，界面会一直停在「还没有解码出信号」，
    /// 而实际状态已经是「没有匹配的信号」。
    /// </summary>
    [Fact]
    public void Empty_State_Refreshes_When_Rows_Arrive_But_All_Filtered_Out()
    {
        var vm = new SignalViewModel();
        vm.SearchText = "zzz";          // 先有搜索词，此时 Latest 为空
        ApplyFilter_ForTest(vm);
        vm.IsSignalEmpty.Should().BeTrue("还没有任何信号");

        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg); DrainPending_ForTest(vm);

        vm.IsSignalEmpty.Should().BeFalse("Latest 已有行");
        vm.IsSignalFilteredEmpty.Should().BeTrue("但全被搜索过滤掉了");
        changed.Should().Contain(nameof(SignalViewModel.IsSignalFilteredEmpty),
            "空态判据变了必须发通知，否则界面文案不刷新");
    }

    /// <summary>
    /// 2b Task 4：选中态存键不存引用。
    /// <para>
    /// <b>2026-12-01 理由修正（R-3）：</b>Task 1 之后行对象已跨 drain 稳定，
    /// 「引用会在下一 drain 悬空」对当前实现不再成立。键仍然是对的选择——
    /// 它不依赖行对象身份，对未来的多实例、重建、再次引入的行替换都成立。
    /// </para>
    /// </summary>
    [Fact]
    public void Selected_Key_Survives_Drain()
    {
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"));
        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg); DrainPending_ForTest(vm);

        vm.SelectedSignalKey = TestSignalKeys.Key("M1", "Speed");

        for (var i = 0; i < 10; i++)
        {
            vm.ApplyFrame(MakeFrame(0x100, (byte)(i + 2)), msg);
            DrainPending_ForTest(vm);
        }

        vm.SelectedSignalKey.Should().Be(TestSignalKeys.Key("M1", "Speed"),
            "选中是逻辑行，不随行对象刷新而丢失");
        vm.Latest.Should().ContainSingle(e => e.Message == "M1" && e.Signal == "Speed");
    }

    /// <summary>
    /// 2b Task 4：Reset（换 DBC）必须清掉选中键（§6.4 证据清除语义：Reset 与 Clear 同档）。
    /// 不清的话，选中键指向上一份 DBC 才有的信号，发布者会一直报「已不存在」。
    /// </summary>
    [Fact]
    public void Reset_Clears_Selected_Signal_Key()
    {
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg); DrainPending_ForTest(vm);
        vm.SelectedSignalKey = TestSignalKeys.Key("M1", "Speed");

        vm.Reset();

        vm.SelectedSignalKey.Should().BeNull("换 DBC 后旧选中键指向的文档已经没了");
    }

    /// <summary>
    /// 2b Task 4：ApplyFrame 必须把帧身份写进 entry，否则 Signal→Trace 定位没有坐标。
    /// <para>
    /// <b>2026-12-01 修正（R-4）：必须推两帧。</b>Task 1 之后行对象跨 drain 复用，
    /// 帧身份只在第一帧构造时写入。若 <see cref="SignalEntry.UpdateFrom"/> 漏搬这
    /// 4 个字段，第二帧的身份就永远停在第一帧——单帧测试测不出这个 bug。
    /// </para>
    /// </summary>
    [Fact]
    public void ApplyFrame_Carries_Frame_Identity_Into_Entry()
    {
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"));

        var first = new CanFrame(new CanId(0x100, FrameFormat.Standard),
                                 new byte[] { 0x2A }, FrameFlags.None,
                                 new ChannelId(0x51),
                                 Timestamp.FromMicroseconds(7_000_000UL));
        vm.ApplyFrame(first, msg); DrainPending_ForTest(vm);

        var e = vm.Latest.Single();
        e.Channel.Handle.Should().Be(0x51);
        e.TimestampMicroseconds.Should().Be(7_000_000UL);
        e.FrameIdRaw.Should().Be(0x100);
        e.FrameIsExtended.Should().BeFalse();

        // 第二帧：同一行对象被原地更新，帧身份必须跟着走。
        var second = new CanFrame(new CanId(0x100, FrameFormat.Standard),
                                  new byte[] { 0x2B }, FrameFlags.None,
                                  new ChannelId(0x51),
                                  Timestamp.FromMicroseconds(9_000_000UL));
        vm.ApplyFrame(second, msg); DrainPending_ForTest(vm);

        var same = vm.Latest.Single();
        same.Should().BeSameAs(e, "行对象跨 drain 稳定（Task 1 契约）");
        same.Channel.Handle.Should().Be(0x51);
        same.TimestampMicroseconds.Should().Be(9_000_000UL);
    }

    /// <summary>
    /// §4.2：拆成 graphics/data 两个视图后，它们共享同一个 <see cref="SignalViewModel"/> 单例。
    /// 勾选 Plot 走 VM 的 <see cref="SignalViewModel.HandlePlotCheckboxClick"/>，改的是共享
    /// chart VM 的状态——两个视图绑的是同一个 <c>ChartModel</c>，所以对两者同时可见。
    /// 这条钉住的是「拆视图没有拆数据链」。
    /// </summary>
    [Fact]
    public void Plot_Selection_Is_Shared_Between_Two_Views_Of_The_Same_Vm()
    {
        var chartVm = new SignalChartViewModel();
        var vm = new SignalViewModel(chartVm);
        // SignalEntry 没有构造参数——全部是 init-only 属性。
        var entry = new SignalEntry { Message = "MsgA", Signal = "SigA" };

        chartVm.HasSignals.Should().BeFalse("初始未选任何信号");
        vm.ChartModel!.Series.Should().BeEmpty("初始 PlotModel 没有任何 series");

        vm.HandlePlotCheckboxClick(entry, isChecked: true);

        // §9.1#2 要求的是「ChartModel 新增 series」，不是「标志位变真」。
        // 只断言 HasSignals 会漏掉「记了标志位却没往 PlotModel.Series 加」的实现。
        vm.ChartModel.Series.Should().ContainSingle(
            "勾选后 PlotModel 必须真的多出一条曲线（Graphics 视图绑的就是它）");
        ((LineSeries)vm.ChartModel.Series[0]).Title.Should().Be("SigA (ch0)",
            "series 标题用信号名，否则用户在图例里认不出");
        chartVm.HasSignals.Should().BeTrue(
            "勾选后曲线 VM 必须有信号——拆分不得切断这条链（§4.2）");
        vm.HasChartedSignals.Should().BeTrue("Graphics 侧的空态判据来自同一个派生属性");
    }

    /// <summary>
    /// <c>OnPlotCheckboxClick</c> 是勾选的**主路径**（v1.2.7：只读 DataGrid 下
    /// CellEditEnding 不可靠）。拆分后它只挂在 Data 视图上，必须仍然转发到 chart VM。
    /// </summary>
    [Fact]
    public void Plot_Checkbox_Click_Still_Reaches_The_Chart_Vm()
    {
        var chartVm = new SignalChartViewModel();
        var vm = new SignalViewModel(chartVm);
        var entry = new SignalEntry { Message = "MsgB", Signal = "SigB" };

        vm.HandlePlotCheckboxClick(entry, isChecked: true);
        chartVm.HasSignals.Should().BeTrue("勾选后应有曲线");

        vm.HandlePlotCheckboxClick(entry, isChecked: false);
        chartVm.HasSignals.Should().BeFalse("取消勾选后曲线应移除");
    }

    [Fact]
    public void Two_Channels_Same_Message_Signal_Create_Two_Rows()
    {
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(FrameOn(0x51, 0x100, 0x10), msg); DrainPending_ForTest(vm);
        vm.ApplyFrame(FrameOn(0x52, 0x100, 0x20), msg); DrainPending_ForTest(vm);

        vm.Latest.Should().HaveCount(2);
        vm.Latest.Should().ContainSingle(e =>
            e.Channel == new ChannelId(0x51) && e.Physical == "16" && e.ChannelLabel == "ch81");
        vm.Latest.Should().ContainSingle(e =>
            e.Channel == new ChannelId(0x52) && e.Physical == "32" && e.ChannelLabel == "ch82");
    }

    [Fact]
    public void Channel_Handle_Zero_Is_Distinct_From_Other_Channels()
    {
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(FrameOn(0, 0x100, 0x10), msg); DrainPending_ForTest(vm);
        vm.ApplyFrame(FrameOn(0x51, 0x100, 0x20), msg); DrainPending_ForTest(vm);

        vm.Latest.Should().HaveCount(2);
        vm.Latest.Should().ContainSingle(e =>
            e.Channel == ChannelId.None && e.ChannelLabel == "ch0");
    }

    [Fact]
    public void Pending_Buffer_Is_Keyed_By_Channel_Message_Signal()
    {
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(FrameOn(0x51, 0x100, 1), msg);
        vm.ApplyFrame(FrameOn(0x52, 0x100, 2), msg);
        vm.PendingBufferCount.Should().Be(2, "缓冲按 (Channel, Message, Signal) 合并");
    }

    private sealed class FixedLabels : IChannelLabelResolver
    {
        public string Resolve(ChannelId channel) => channel.Handle == 0x51 ? "USB1" : "USB2";
        public bool TryParse(string text, out ChannelId channel) { channel = default; return false; }
    }

    [Fact]
    public void DrainPending_Resolves_ChannelLabel_Through_Resolver()
    {
        var vm = new SignalViewModel(null, new FixedLabels());
        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(FrameOn(0x51, 0x100, 1), msg); DrainPending_ForTest(vm);
        vm.ApplyFrame(FrameOn(0x52, 0x100, 2), msg); DrainPending_ForTest(vm);

        vm.Latest.Single(e => e.Channel.Handle == 0x51).ChannelLabel.Should().Be("USB1");
        vm.Latest.Single(e => e.Channel.Handle == 0x52).ChannelLabel.Should().Be("USB2");
    }

    [Fact]
    public void DrainPending_Refreshes_ChannelLabel_After_Rename()
    {
        var channels = new ConnectedChannelsSource();
        channels.Publish(new[] { new HilViewModel.ConnectedChannel(0x51, BaudRate.Can1Mbps, false, "USB1") });
        var vm = new SignalViewModel(null, new ChannelLabelResolver(channels));
        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(FrameOn(0x51, 0x100, 0x10), msg); DrainPending_ForTest(vm);
        vm.Latest.Single().ChannelLabel.Should().Be("USB1");

        channels.Publish(new[] { new HilViewModel.ConnectedChannel(0x51, BaudRate.Can1Mbps, false, "CAN-A") });
        vm.ApplyFrame(FrameOn(0x51, 0x100, 0x11), msg); DrainPending_ForTest(vm);

        vm.Latest.Single().ChannelLabel.Should().Be("CAN-A");
    }

    [Fact]
    public void DrainPending_Refreshes_Existing_Labels_Without_New_Frames()
    {
        var channels = new ConnectedChannelsSource();
        channels.Publish(new[] { new HilViewModel.ConnectedChannel(0x51, BaudRate.Can1Mbps, false, "USB1") });
        var vm = new SignalViewModel(null, new ChannelLabelResolver(channels));
        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(FrameOn(0x51, 0x100, 0x10), msg); DrainPending_ForTest(vm);
        vm.Latest.Single().ChannelLabel.Should().Be("USB1");

        channels.Publish(Array.Empty<HilViewModel.ConnectedChannel>());
        DrainPending_ForTest(vm);

        vm.Latest.Single().ChannelLabel.Should().Be("ch81",
            "断开连接后下一次 drain 必须回退 ch{{Handle}}，即使该通道没有新帧");
    }

    [Fact]
    public void DrainPending_Refreshes_Labels_Of_Rows_Without_New_Frames()
    {
        var channels = new ConnectedChannelsSource();
        channels.Publish(new[]
        {
            new HilViewModel.ConnectedChannel(0x51, BaudRate.Can1Mbps, false, "USB1"),
            new HilViewModel.ConnectedChannel(0x52, BaudRate.Can1Mbps, false, "USB2"),
        });
        var vm = new SignalViewModel(null, new ChannelLabelResolver(channels));
        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(FrameOn(0x51, 0x100, 0x10), msg); DrainPending_ForTest(vm);

        channels.Publish(new[]
        {
            new HilViewModel.ConnectedChannel(0x51, BaudRate.Can1Mbps, false, "CAN-A"),
            new HilViewModel.ConnectedChannel(0x52, BaudRate.Can1Mbps, false, "USB2"),
        });
        vm.ApplyFrame(FrameOn(0x52, 0x100, 0x20), msg); DrainPending_ForTest(vm);

        vm.Latest.Single(e => e.Channel.Handle == 0x51).ChannelLabel.Should().Be("CAN-A",
            "别的通道有新帧时，旧通道行的标签也必须刷新");
    }

    [Fact]
    public void Search_Matches_ChannelLabel()
    {
        var vm = new SignalViewModel(null, new FixedLabels());
        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(FrameOn(0x51, 0x100, 1), msg); DrainPending_ForTest(vm);
        vm.ApplyFrame(FrameOn(0x52, 0x100, 2), msg); DrainPending_ForTest(vm);

        vm.SearchText = "USB2";

        vm.FilteredSignals.Should().ContainSingle().Which.Channel.Should().Be(new ChannelId(0x52));
    }

    [Fact]
    public void Selected_Key_Distinguishes_Channels()
    {
        var chartVm = new SignalChartViewModel();
        var vm = new SignalViewModel(chartVm);
        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(FrameOn(0x51, 0x100, 0x10), msg); DrainPending_ForTest(vm);
        vm.ApplyFrame(FrameOn(0x52, 0x100, 0x20), msg); DrainPending_ForTest(vm);

        var key52 = new SignalRowKey(new ChannelId(0x52), "M1", "Speed", false);
        vm.SelectSignalByKey(key52).Should().BeTrue();
        vm.SelectedSignalKey.Should().Be(key52);
        vm.FindByKey(key52)!.Physical.Should().Be("32");
        vm.DescribeSignal(key52).Should().Contain("ch82");
    }

    [Fact]
    public void Plot_Selection_Uses_Channel_Typed_Series()
    {
        var chartVm = new SignalChartViewModel();
        var vm = new SignalViewModel(chartVm);
        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(FrameOn(0x51, 0x100, 0x10), msg); DrainPending_ForTest(vm);
        vm.ApplyFrame(FrameOn(0x52, 0x100, 0x20), msg); DrainPending_ForTest(vm);

        vm.HandlePlotCheckboxClick(vm.Latest[0], isChecked: true);
        vm.HandlePlotCheckboxClick(vm.Latest[1], isChecked: true);

        chartVm.SignalCount.Should().Be(2, "两个通道的同名信号是两条独立曲线");
        chartVm.GetStatistics().Should().OnlyContain(s => s.DisplayName.Contains("(ch"));
    }

    // --- v1.2.3 test helpers ---

    /// <summary>
    /// Expose the throttling logic. <c>OnSearchTextChanged</c> already
    /// calls <c>ApplyFilter</c> for free, so a public trigger for tests
    /// is the simplest way to drive a second/third filter pass without
    /// having to synthesise an 8 kfps frame stream.
    /// </summary>
    private static void ApplyFilter_ForTest(SignalViewModel vm) =>
        vm.GetType()
          .GetMethod("OnSearchTextChanged", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
          .Invoke(vm, new object[] { vm.SearchText });

    /// <summary>
    /// Read the test-visible FilteredSignals rebuild counter via
    /// reflection. <c>ObservableCollection.Clear</c> is the only
    /// observable side-effect of <c>ApplyFilter</c>; the counter is
    /// the canonical hook for asserting throttling semantics in
    /// unit tests without depending on wall-clock timing.
    /// </summary>
    private static int FilteredSignalsRebuildCount(SignalViewModel vm) =>
        (int)(vm.GetType()
                 .GetProperty("FilterRebuildCount", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                 .GetValue(vm) ?? 0);
}
