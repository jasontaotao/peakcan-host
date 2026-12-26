using System.Collections.ObjectModel;
using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.Analysis.J1939;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.HIL.Core.J1939;
using PeakCan.Host.Core.J1939;
using PeakCan.Host.Core.Replay;
using ScottPlot;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// 离线原始帧表的视图模型契约：只读主时钟源的原始帧（不含 J1939 重组虚拟帧），
/// 过滤 token 之间取「或」，统计按 (裸 ID, 标准/扩展) 分组，DBC 叠加列不造假值。
/// </summary>
public class TraceViewerRawFrameTests
{
    /// <summary>CA1861：统计分组断言用的格式列表。</summary>
    private static readonly string[] StandardAndExtendedFormats = { "STD", "EXT" };

    private static ReplayFrame Frame(
        uint id, double timestamp, byte[]? data = null, bool ext = false,
        FrameFlags flags = FrameFlags.None, bool? isTransmit = null,
        ushort channel = 0)
        => new(
            Timestamp: timestamp,
            Id: id,
            Dlc: (byte)(data?.Length ?? 0),
            Data: data ?? Array.Empty<byte>(),
            Flags: flags,
            IsExtended: ext,
            Channel: channel,
            IsTransmit: isTransmit);

    /// <summary>
    /// RTS/CTS 点对点多帧会话（非标 27930 场景）：RTS → CTS → N 个 TP.DT。
    /// 离线重组对任意 (SA, DA) 的 RTS 建会话，CTS 帧在离线层被忽略。
    /// </summary>
    private static List<ReplayFrame> RtsCtsFrames(
        byte[] payload, uint pgn, byte sa, byte da, double startSec = 1.0)
    {
        var frames = new List<ReplayFrame>();
        int packets = (payload.Length + 6) / 7;
        frames.Add(Frame(
            J1939Id.Compose(6, 0x00EC00, sa, da), startSec,
            TpCmMessage.Rts((ushort)payload.Length, (byte)packets, 0xFF, pgn).Encode(),
            ext: true));
        frames.Add(Frame(
            J1939Id.Compose(6, 0x00EC00, da, sa), startSec + 0.01,
            TpCmMessage.Cts(0xFF, 1, pgn).Encode(), ext: true));
        for (int i = 0; i < packets; i++)
        {
            int take = Math.Min(7, payload.Length - i * 7);
            var chunk = new byte[take];
            Array.Copy(payload, i * 7, chunk, 0, take);
            frames.Add(Frame(
                J1939Id.Compose(6, 0x00EB00, sa, da), startSec + (i + 2) * 0.01,
                new TpDtMessage((byte)(i + 1), chunk).Encode(), ext: true));
        }
        return frames;
    }

    private static Signal Sig(
        string name = "S", ushort startBit = 0, byte length = 8,
        double factor = 1, string unit = "")
        => new(
            Name: name,
            StartBit: startBit,
            Length: length,
            Order: ByteOrder.LittleEndian,
            ValueType: PeakCan.HIL.Core.Dbc.ValueType.Unsigned,
            Factor: factor,
            Offset: 0,
            Min: 0,
            Max: 255,
            Unit: unit,
            Receivers: Array.Empty<string>());

    private static Message Msg(
        uint dbcId, string name, byte dlc, uint? cycle,
        params Signal[] signals)
        => new(
            Id: dbcId,
            Name: name,
            Dlc: dlc,
            Sender: "ECU",
            Signals: signals,
            IsMultiplexed: false,
            MultiplexorSignalIndex: null,
            GenMsgCycleTimeMs: cycle);

    private static DbcDocument Doc(params Message[] messages)
        => new(
            Version: "",
            Nodes: Array.Empty<Node>(),
            Messages: messages,
            MessagesById: messages.ToDictionary(m => m.Id, m => m),
            ValueTables: new Dictionary<string, ValueTable>());

    private static TraceSource Source(string id, string name)
        => new(id, name, $"C:/{id}.asc", Colors.Blue, new LineStyle());

    private static ITraceSessionService MakeFakeSession()
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        return session;
    }

    private static TraceSessionLibrary MakeFakeSessionLibrary()
        => new(
            Path.Combine(Path.GetTempPath(), $"tmtrace-raw-{Guid.NewGuid():N}.tmtrace"),
            NullLogger<TraceSessionLibrary>.Instance);

    private static (TraceViewerViewModel Vm, TraceSource A, TraceSource B) NewVm(
        ReplayFrame[] framesA, ReplayFrame[]? framesB = null, DbcDocument? dbc = null)
    {
        var registry = Substitute.For<ITraceSessionRegistry>();
        var a = Source("a", "traceA");
        var b = Source("b", "traceB");
        var svcA = Substitute.For<ITraceViewerService>();
        svcA.LoadedFrames.Returns(framesA);
        svcA.TotalDuration.Returns(framesA.Length > 0 ? framesA[^1].Timestamp : 0.0);
        var svcB = Substitute.For<ITraceViewerService>();
        svcB.LoadedFrames.Returns(framesB ?? Array.Empty<ReplayFrame>());
        svcB.TotalDuration.Returns(framesB is { Length: > 0 } ? framesB[^1].Timestamp : 0.0);

        registry.Sources.Returns(
            framesB is null
                ? new List<TraceSource> { a }
                : new List<TraceSource> { a, b });
        registry.GetService("a").Returns(svcA);
        registry.GetService("b").Returns(svcB);

        var dbcService = new DbcService(Substitute.For<ILogger<DbcService>>());
        if (dbc is not null) dbcService.SetCurrentForTests(dbc);

        var vm = new TraceViewerViewModel(
            MakeFakeSession(), registry, dbcService,
            Substitute.For<ILogger<TraceViewerViewModel>>(),
            MakeFakeSessionLibrary());
        return (vm, a, b);
    }

    private static async Task RefreshAsync(
        TraceViewerViewModel vm, string filter = "", string start = "", string end = "")
    {
        vm.SetRawFramesExpandedForTest(true);
        vm.SetRawFrameFilterForTest(filter);
        vm.SetRawFrameWindowForTest(start, end);
        await vm.RefreshRawFramesForTestAsync();
    }

    // —— 过滤 ——

    [Fact]
    public async Task Filter_IdAndPgnTokens_AreOrCombined()
    {
        var (vm, _, _) = NewVm(new[]
        {
            Frame(0x321, 0.00, new byte[] { 1 }),
            Frame(0x321, 0.02, new byte[] { 2 }),
            Frame(0x18F00400, 0.01, new byte[] { 3 }, ext: true),
        });

        await RefreshAsync(vm, "0x321, pgn:F004");

        vm.RawFrameRows.Should().HaveCount(3,
            "单框里 ID 与 PGN 是候选列表，取「或」而不是「与」");
        vm.RawFrameStats.Should().HaveCount(2);
    }

    [Fact]
    public async Task Filter_PgnOnly_MatchesExtendedFramesOnly()
    {
        var (vm, _, _) = NewVm(new[]
        {
            Frame(0x321, 0.00),
            Frame(0x18F00400, 0.01, ext: true),
            Frame(0x18F00500, 0.02, ext: true),
        });

        await RefreshAsync(vm, "pgn:F004");

        vm.RawFrameRows.Should().ContainSingle()
            .Which.IdText.Should().Be("0x18F00400");
        vm.RawFrameHint.Should().NotContain("无效");
    }

    [Fact]
    public async Task Filter_MixedInvalidToken_DoesNotEmptyTheResult()
    {
        // CanIdListParser 在「有效 ID + 无效 token」时会把 PGN 白名单回成空集；
        // 原始帧表必须只让有效 token 参与过滤，无效 token 标红忽略。
        var (vm, _, _) = NewVm(new[]
        {
            Frame(0x321, 0.00),
            Frame(0x18F00400, 0.01, ext: true),
        });

        await RefreshAsync(vm, "0x321, zz");

        vm.RawFrameRows.Should().ContainSingle()
            .Which.IdText.Should().Be("0x321");
        vm.RawFrameHint.Should().Contain("zz", "无效 token 必须提示，但不能清空结果");
    }

    [Fact]
    public async Task Filter_AllInvalidTokens_ReturnsNoRows()
    {
        var (vm, _, _) = NewVm(new[] { Frame(0x321, 0.00) });

        await RefreshAsync(vm, "zz");

        vm.RawFrameRows.Should().BeEmpty("全部 token 无效时没有可选候选");
        vm.RawFrameHint.Should().Contain("无效");
    }

    [Fact]
    public async Task Filter_TimeWindow_IsAndedWithTokenFilter()
    {
        var (vm, _, _) = NewVm(new[]
        {
            Frame(0x321, 0.00),
            Frame(0x321, 0.50),
            Frame(0x321, 1.50),
            Frame(0x321, 2.00),
        });

        await RefreshAsync(vm, "0x321", start: "0.4", end: "1.6");

        vm.RawFrameRows.Should().HaveCount(2);
        vm.RawFrameRows.Select(r => r.TimeText).Should().Equal("0.5000", "1.5000");
    }

    [Fact]
    public async Task FilterByStat_SetsIdTextAndExplainsFormatSemantics()
    {
        var (vm, _, _) = NewVm(new[]
        {
            Frame(0x100, 0.00),
            Frame(0x100, 0.01, ext: true),
        });

        await RefreshAsync(vm);
        var extRow = vm.RawFrameStats.Should()
            .ContainSingle(r => r.FormatText == "EXT").Subject;

        vm.FilterByRawFrameStat(extRow);
        await vm.RefreshRawFramesForTestAsync();

        vm.RawFrameFilterText.Should().Be("0x00000100");
        vm.RawFrameRows.Should().HaveCount(2,
            "ID 过滤按裸值匹配，标准/扩展同数值都会被命中");
        vm.RawFrameHint.Should().Contain("标准/扩展");
    }

    // —— 统计 ——

    [Fact]
    public async Task Stats_GroupsByIdAndFormat()
    {
        var (vm, _, _) = NewVm(new[]
        {
            Frame(0x100, 0.00),
            Frame(0x100, 0.01),
            Frame(0x100, 0.02, ext: true),
            Frame(0x100, 0.03, ext: true),
        });

        await RefreshAsync(vm);

        vm.RawFrameStats.Should().HaveCount(2,
            "标准 0x100 与扩展 0x100 是两条报文，统计不能合并");
        vm.RawFrameStats.Select(r => r.FormatText)
            .Should().BeEquivalentTo(StandardAndExtendedFormats);
        vm.RawFrameStats.Should().OnlyContain(r => r.FrameCount == 2);
    }

    [Fact]
    public async Task ChannelDbc_SameId_SeparatesRawFramesStatsWatchesAndSource()
    {
        var first = Doc(Msg(0x100, "BusA", 1, 10, Sig()));
        var other = Doc(Msg(0x100, "BusB", 1, 20, Sig(factor: 2)));
        var (vm, a, _) = NewVm(
            [Frame(0x100, 0, new byte[] { 16 }, channel: 0x51), Frame(0x100, 0.1, new byte[] { 16 }, channel: 0x52)],
            [Frame(0x100, 0, new byte[] { 16 }, channel: 0x52)], first);
        using var model = vm;
        await RefreshAsync(vm);
        vm.RawFrameRows.Should().OnlyContain(row => row.MessageName == "未绑定" && row.DecodedText == "");
        a.ChannelDbcs.ShareDefault(0x51);
        a.ChannelDbcs.Bind(0x52, other);
        await RefreshAsync(vm);
        vm.RawFrameRows.Select(row => row.MessageName).Should().Equal("BusA", "BusB");
        vm.RawFrameRows[0].DecodedText.Should().Contain("16");
        vm.RawFrameRows[1].DecodedText.Should().Contain("32");
        vm.RawFrameStats.Select(row => row.NominalText).Should().Equal("10 ms", "20 ms");
        vm.FillEngineForTest.DispatchForTest = action => { action(); return Task.CompletedTask; };
        var filled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rebound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = 0;
        vm.FillEngineForTest.OnCompleted += _ =>
        {
            if (Interlocked.Increment(ref completed) == 2) filled.TrySetResult();
            else if (Volatile.Read(ref completed) == 3) rebound.TrySetResult();
        };
        var rows = vm.AddToWatchForPickerAll(0x100, "S", "a");
        vm.FinalizePickerAdds(rows);
        await filled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rows.Single(r => r.Channel!.Value.Handle == 0x52).LatestValue.Should().Be(32);
        vm.RefreshAtAnchor(0.2);
        rows.Single(r => r.Channel!.Value.Handle == 0x52).GreenAnchorValue.Should().Be(32);
        var firstRow = rows.Single(r => r.Channel!.Value.Handle == 0x51);
        var secondRow = rows.Single(r => r.Channel!.Value.Handle == 0x52);
        var firstSeries = vm.ChartViewModel.Series.Single(s => s.Channel!.Value.Handle == 0x51);
        firstSeries.ProgressiveSource!.GetScatterPoints().Single().Y.Should().Be(16);
        var secondSeries = vm.ChartViewModel.Series.Single(s => s.Channel!.Value.Handle == 0x52);
        secondSeries.ProgressiveSource!.GetScatterPoints().Single().Y.Should().Be(32);
        a.ChannelDbcs.Bind(0x52, Doc(Msg(0x100, "BusB", 1, 20, Sig(factor: 3, unit: "km/h"))));
        await rebound.Task.WaitAsync(TimeSpan.FromSeconds(5));
        secondRow.LatestValue.Should().Be(48);
        secondRow.Unit.Should().Be("km/h");
        vm.ChartViewModel.Series.Single(s => s.Channel!.Value.Handle == 0x52)
            .ProgressiveSource!.GetScatterPoints().Single().Y.Should().Be(48);
        vm.ChartViewModel.Series.Should().Contain(firstSeries);
        a.ChannelDbcs.Bind(0x52, first);
        secondRow.Signal.Should().BeNull("报文已变更，旧行不能静默改用同 ID 的另一条报文");
        double.IsNaN(secondRow.LatestValue).Should().BeTrue();
        a.ChannelDbcs.Unbind(0x52);
        secondRow.Signal.Should().BeNull();
        vm.TryGetActiveFillRequest(secondSeries.EffectiveKey, out _).Should().BeFalse();
        double.IsNaN(secondRow.LatestValue).Should().BeTrue();
        vm.ChartViewModel.Series.Should().ContainSingle().Which.Should().BeSameAs(firstSeries);
        firstRow.LatestValue.Should().Be(16);
        vm.SetMaster("b");
        await RefreshAsync(vm);
        vm.RawFrameRows.Should().ContainSingle().Which.MessageName.Should().Be("BusA");
    }

    [Fact]
    public async Task Stats_InterleavedChannels_KeepTheirOwnPeriodAndDrillDown()
    {
        var (vm, _, _) = NewVm(new[]
        {
            Frame(0x101, 0.000, channel: 0x51), Frame(0x101, 0.005, channel: 0x52),
            Frame(0x101, 0.010, channel: 0x51), Frame(0x101, 0.015, channel: 0x52),
            Frame(0x101, 0.020, channel: 0x51), Frame(0x101, 0.025, channel: 0x52),
        });

        await RefreshAsync(vm);
        vm.RawFrameStats.Should().HaveCount(2);
        vm.RawFrameStats.Should().OnlyContain(row => row.FrameCount == 3 &&
            row.PeriodText == "10.0 / 10.0 / 10.0" && row.PercentText == "50.0%");
        vm.FilterByRawFrameStat(vm.RawFrameStats[1]);
        await vm.RefreshRawFramesForTestAsync();
        vm.RawFrameChannelFilter.Should().Be("0x52");
        vm.RawFrameRows.Should().HaveCount(3).And.OnlyContain(row => row.ChannelText == "0x52");
    }

    [Fact]
    public async Task Stats_Period_UsesTimestampOrder_NotFileOrder()
    {
        // 文件顺序 0.0, 0.03, 0.01：按文件顺序算会得到 30ms 与 -20ms。
        var (vm, _, _) = NewVm(new[]
        {
            Frame(0x100, 0.00),
            Frame(0x100, 0.03),
            Frame(0x100, 0.01),
        });

        await RefreshAsync(vm);

        var row = vm.RawFrameStats.Should().ContainSingle().Subject;
        row.PeriodText.Should().Be("10.0 / 15.0 / 20.0",
            "周期统计必须按时间戳升序算相邻差，负周期不能出现");
    }

    [Fact]
    public async Task Stats_NoNominalCycle_ShowsDashAndNeverFlagsMissing()
    {
        var dbc = Doc(Msg(0x100, "M", 8, null, Sig()));
        var (vm, _, _) = NewVm(new[]
        {
            Frame(0x100, 0.00),
            Frame(0x100, 0.50),
        }, dbc: dbc);

        await RefreshAsync(vm);

        var row = vm.RawFrameStats.Should().ContainSingle().Subject;
        row.NominalText.Should().Be("—");
        row.DeviationText.Should().Be("—");
        row.SuspectedMissing.Should().BeFalse(
            "没有标称周期就没有「缺帧」概念");
        row.MessageName.Should().Be("M");
    }

    [Fact]
    public async Task Stats_SuspectedMissing_WhenMaxExceedsThreeTimesNominal()
    {
        var dbc = Doc(Msg(0x100, "M", 8, 100, Sig()));
        var (vm, _, _) = NewVm(new[]
        {
            Frame(0x100, 0.00),
            Frame(0x100, 0.10),
            Frame(0x100, 0.60),   // 间隔 500ms > 3×100
        }, dbc: dbc);

        await RefreshAsync(vm);

        var row = vm.RawFrameStats.Should().ContainSingle().Subject;
        row.PeriodText.Should().Be("100.0 / 300.0 / 500.0");
        row.NominalText.Should().Be("100 ms");
        row.DeviationText.Should().Be("+200.0 ms");
        row.SuspectedMissing.Should().BeTrue();
    }

    // —— DBC 叠加 ——

    [Fact]
    public async Task Dbc_ExtendedMessage_ResolvesThroughIdeKey()
    {
        // MessagesById 的键带 bit31（IDE 位）；帧 Id 是裸值 + IsExtended。
        var dbc = Doc(Msg(0x80000000u | 0x18F00400u, "EEC1", 8, 100, Sig("EngineSpeed")));
        var (vm, _, _) = NewVm(new[] { Frame(0x18F00400, 0.00, new byte[] { 0x2A }, ext: true) }, dbc: dbc);

        await RefreshAsync(vm);

        vm.RawFrameRows.Should().ContainSingle()
            .Which.MessageName.Should().Be("EEC1");
        vm.RawFrameStats.Should().ContainSingle()
            .Which.MessageName.Should().Be("EEC1");
    }

    [Fact]
    public async Task Dbc_SameNumericId_StandardAndExtended_ResolveDifferentMessages()
    {
        var dbc = Doc(
            Msg(0x100, "StdMsg", 8, null, Sig()),
            Msg(0x80000000u | 0x100u, "ExtMsg", 8, null, Sig()));
        var (vm, _, _) = NewVm(new[]
        {
            Frame(0x100, 0.00, new byte[] { 1 }),
            Frame(0x100, 0.01, new byte[] { 2 }, ext: true),
        }, dbc: dbc);

        await RefreshAsync(vm);

        vm.RawFrameRows.Should().ContainSingle(r => r.FormatText == "STD")
            .Which.MessageName.Should().Be("StdMsg");
        vm.RawFrameRows.Should().ContainSingle(r => r.FormatText == "EXT")
            .Which.MessageName.Should().Be("ExtMsg");
    }

    [Fact]
    public async Task Dbc_DataShorterThanDeclaredDlc_IsNotDecoded()
    {
        var dbc = Doc(Msg(0x100, "M", 8, null, Sig("S")));
        var (vm, _, _) = NewVm(new[] { Frame(0x100, 0.00, new byte[] { 0x2A, 0, 0, 0, 0, 0 }) }, dbc: dbc);

        await RefreshAsync(vm);

        var stat = vm.RawFrameStats.Should().ContainSingle().Subject;
        stat.DlcMismatch.Should().BeTrue();
        var row = vm.RawFrameRows.Should().ContainSingle().Subject;
        row.DecodedText.Should().Contain("DLC",
            "短数据按 0 补齐会造出假信号值，必须拒绝解码");
        row.DlcMismatch.Should().BeTrue();
    }

    [Fact]
    public async Task Dbc_FdDataLongerThanDbcDlc_IsStillDecoded()
    {
        // DBC 的 Dlc 是经典 CAN 长度；FD 帧 12 字节、前 8 字节仍按 DBC 定义可信。
        var dbc = Doc(Msg(0x100, "M", 8, null, Sig("S")));
        var data = new byte[12];
        data[0] = 0x2A;
        var (vm, _, _) = NewVm(
            new[] { Frame(0x100, 0.00, data, flags: FrameFlags.Fd) }, dbc: dbc);

        await RefreshAsync(vm);

        var row = vm.RawFrameRows.Should().ContainSingle().Subject;
        row.DecodedText.Should().Be("S=42", "FD 超长不得被误判成 DLC 不足");
        row.DlcMismatch.Should().BeFalse();
        vm.RawFrameStats.Should().ContainSingle()
            .Which.DlcMismatch.Should().BeFalse();
    }

    [Fact]
    public async Task Dbc_MissingList_OnlyPeriodicMessages()
    {
        var dbc = Doc(
            Msg(0x350, "BMS_Fault", 8, 100, Sig()),
            Msg(0x360, "EventOnly", 8, null, Sig()));
        var (vm, _, _) = NewVm(new[] { Frame(0x100, 0.00) }, dbc: dbc);

        await RefreshAsync(vm);

        vm.RawFrameMissingMessages.Should().ContainSingle()
            .Which.Should().Contain("BMS_Fault");
        vm.RawFrameMissingMessages.Should().NotContain(m => m.Contains("EventOnly"),
            "无标称周期的事件型报文不应常年挂在「缺失」清单里");
    }

    [Fact]
    public async Task Dbc_MissingList_IsUnaffectedByRowFilter()
    {
        var dbc = Doc(Msg(0x350, "BMS_Fault", 8, 100, Sig()));
        var (vm, _, _) = NewVm(new[] { Frame(0x100, 0.00) }, dbc: dbc);

        await RefreshAsync(vm, "0x999");

        vm.RawFrameRows.Should().BeEmpty();
        vm.RawFrameMissingMessages.Should().ContainSingle()
            .Which.Should().Contain("BMS_Fault");
    }

    /// <summary>
    /// 多帧报文线上只有 TP.CM/TP.DT，目标 PGN 的单帧永远不出现。如果缺失清单
    /// 只看物理帧，会把已经通过 RTS/CTS 重组出来的周期性报文误报为「缺失」。
    /// </summary>
    [Fact]
    public async Task Dbc_MissingList_Excludes_MultiFrame_Message_Reassembled_From_Rts()
    {
        var payload = Enumerable.Range(1, 49).Select(i => (byte)i).ToArray();
        var frames = RtsCtsFrames(payload, 0x000200, 0xF4, 0x56).ToArray();
        // DBC BRM：虚拟帧 0x180256F4，bit31 惯例后 0x980256F4。
        var dbc = Doc(Msg(0x980256F4u, "BRM", 49, 100, Sig("SOC")));
        var (vm, _, _) = NewVm(frames, dbc: dbc);
        vm.RebuildJ1939ViewsCommand.Execute(null);

        await RefreshAsync(vm);

        vm.ReassembledMessages.Should().ContainSingle()
            .Which.Status.Should().Be(ReassemblyStatus.Complete,
                "前置条件：这组 RTS/CTS 帧必须真的能重组出完整报文");
        vm.RawFrameMissingMessages.Should().NotContain(m => m.Contains("BRM"),
            "已通过 TP 重组收到的多帧报文不得再挂在「缺失」清单里");
        vm.RawFrameRows.Should().HaveCount(frames.Length,
            "原始帧表只展示线上物理帧，不得混入重组虚拟帧");
        vm.RawFrameRows.Should().NotContain(r => r.MessageName == "BRM");
    }

    [Fact]
    public async Task Dbc_MissingList_Excludes_Truncated_Reassembly()
    {
        // 会话存在即证明该报文在总线上发送过；完整性由 J1939 重组表的状态列表达，
        // 「缺失」只表示整条报文一次都没出现过。
        var payload = Enumerable.Range(1, 49).Select(i => (byte)i).ToArray();
        var frames = RtsCtsFrames(payload, 0x000200, 0xF4, 0x56).Take(4).ToArray();
        var dbc = Doc(Msg(0x980256F4u, "BRM", 49, 100, Sig("SOC")));
        var (vm, _, _) = NewVm(frames, dbc: dbc);
        vm.RebuildJ1939ViewsCommand.Execute(null);

        await RefreshAsync(vm);

        vm.ReassembledMessages.Should().ContainSingle()
            .Which.Status.Should().Be(ReassemblyStatus.Truncated);
        vm.RawFrameMissingMessages.Should().NotContain(m => m.Contains("BRM"),
            "截断会话也证明该多帧报文存在，不能误报「缺失」");
    }

    [Fact]
    public async Task Dbc_MissingList_Still_Reports_MultiFrame_Message_Without_Tp_Traffic()
    {
        // 抑制只对「确实重组到过该报文」生效：整段 trace 没有任何 TP 会话时，
        // 多帧 DBC 报文仍是真缺失，不能被宽匹配吞掉。
        var dbc = Doc(Msg(0x980256F4u, "BRM", 49, 100, Sig("SOC")));
        var (vm, _, _) = NewVm(new[] { Frame(0x100, 0.00) }, dbc: dbc);
        vm.RebuildJ1939ViewsCommand.Execute(null);

        await RefreshAsync(vm);

        vm.RawFrameMissingMessages.Should().ContainSingle()
            .Which.Should().Contain("BRM");
    }

    // —— 数据域与行格式 ——

    [Fact]
    public async Task Rows_OnlyComeFromMasterSource()
    {
        var (vm, _, _) = NewVm(
            new[] { Frame(0x111, 0.00), Frame(0x111, 0.01) },
            framesB: new[] { Frame(0x222, 0.00) });
        vm.SetMaster("a");

        await RefreshAsync(vm);

        vm.RawFrameRows.Should().OnlyContain(r => r.IdText == "0x111",
            "原始帧表只读主时钟源，非 master 源不进表");
        vm.RawFrameCountText.Should().Contain("2");
    }

    [Fact]
    public async Task SourceLabel_ShowsMasterDisplayName()
    {
        var (vm, _, _) = NewVm(new[] { Frame(0x111, 0.00) });
        vm.SetMaster("a");

        await RefreshAsync(vm);

        vm.RawFrameSourceLabel.Should().Be("traceA");
    }

    [Fact]
    public async Task Paging_SecondPageStartsAtPageSizeBoundary()
    {
        var frames = Enumerable.Range(0, TraceViewerViewModel.RawFramePageSize + 2)
            .Select(i => Frame(0x100, i))
            .ToArray();
        var (vm, _, _) = NewVm(frames);

        await RefreshAsync(vm);

        vm.RawFramePageCount.Should().Be(2);
        vm.RawFramePageNumber.Should().Be(1);
        vm.RawFrameRows.Should().HaveCount(TraceViewerViewModel.RawFramePageSize);
        vm.RawFrameRows[0].TimeText.Should().Be("0.0000");

        vm.GoToRawFramePage(2);

        vm.RawFramePageNumber.Should().Be(2);
        vm.RawFrameRows.Should().HaveCount(2);
        vm.RawFrameRows[0].TimeText.Should().Be("1000.0000");
    }

    [Fact]
    public async Task Hex_IsFormattedWithByteSpaces()
    {
        var (vm, _, _) = NewVm(new[] { Frame(0x100, 0.0, new byte[] { 0x2A, 0x00 }) });

        await RefreshAsync(vm);

        vm.RawFrameRows.Should().ContainSingle()
            .Which.DataHex.Should().Be("2A 00",
                "在线 Trace 的 Data 列已经是字节间留空，离线表必须同一口径");
    }

    [Fact]
    public async Task ChannelFilter_SelectsOnlyThatChannel()
    {
        var (vm, _, _) = NewVm(new[]
        {
            Frame(0x100, 0.00, channel: 0x51),
            Frame(0x100, 0.01, channel: 0x52),
            Frame(0x200, 0.02, channel: 0x51),
        });

        await RefreshAsync(vm);

        vm.RawFrameChannels.Should().Contain("全部").And.Contain("0x51").And.Contain("0x52");

        vm.SetRawFrameChannelFilterForTest("0x51");
        await vm.RefreshRawFramesForTestAsync();

        vm.RawFrameRows.Should().OnlyContain(r => r.ChannelText == "0x51");
        vm.RawFrameRows.Should().HaveCount(2);
        vm.RawFrameStats.Should().HaveCount(2, "统计与帧表同过滤口径");
    }

    [Fact]
    public async Task ChannelFilter_StaleSelection_ResetsToAll()
    {
        var (vm, _, _) = NewVm(
            new[] { Frame(0x100, 0.0, channel: 0x51), Frame(0x100, 0.1, channel: 0x52) },
            framesB: new[] { Frame(0x200, 0.0, channel: 0x52) });
        await RefreshAsync(vm);

        vm.SetRawFrameChannelFilterForTest("0x51");
        await vm.RefreshRawFramesForTestAsync();
        vm.RawFrameRows.Should().ContainSingle()
            .Which.ChannelText.Should().Be("0x51");

        // 放开测试抑制：SetMaster 走生产路径（立即扫描 → 通道复位 → 防抖重扫）。
        vm.SuppressRawFrameAutoRefreshForTest = false;
        vm.SetMaster("b");
        await WaitUntilAsync(
            () => vm.RawFrameChannelResetCountForTest >= 1 && vm.RawFrameRows.Count == 1,
            TimeSpan.FromSeconds(3));

        vm.RawFrameChannelFilter.Should().Be("全部",
            "旧通道在新数据域不存在时必须回到「全部」，而不是空白选项");
        vm.RawFrameChannelResetCountForTest.Should().BeGreaterThanOrEqualTo(1,
            "复位通道后必须真正触发重扫，否则帧表停在旧过滤的空结果");
        vm.RawFrameRows.Should().ContainSingle()
            .Which.ChannelText.Should().Be("0x52");
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("raw frame auto-refresh did not converge in time");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task ClearFilter_AlsoResetsChannel()
    {
        var (vm, _, _) = NewVm(new[]
        {
            Frame(0x100, 0.00, channel: 0x51),
            Frame(0x200, 0.10, channel: 0x52),
        });
        await RefreshAsync(vm);
        vm.SetRawFrameChannelFilterForTest("0x51");
        await vm.RefreshRawFramesForTestAsync();
        vm.RawFrameRows.Should().ContainSingle();

        vm.ClearRawFrameFilter();
        await vm.RefreshRawFramesForTestAsync();

        vm.RawFrameChannelFilter.Should().Be("全部", "「清除」应清掉全部过滤条件");
        vm.RawFrameRows.Should().HaveCount(2);
    }

    [Fact]
    public async Task PageJump_NavigatesAndClamps()
    {
        var frames = Enumerable.Range(0, TraceViewerViewModel.RawFramePageSize + 2)
            .Select(i => Frame(0x100, i))
            .ToArray();
        var (vm, _, _) = NewVm(frames);

        await RefreshAsync(vm);
        vm.RawFramePageJumpText = "2";
        vm.JumpRawFramePageCommand.Execute(null);

        vm.RawFramePageNumber.Should().Be(2);
        vm.RawFrameRows.Should().HaveCount(2);

        vm.RawFramePageJumpText = "999";
        vm.JumpRawFramePageCommand.Execute(null);
        vm.RawFramePageNumber.Should().Be(vm.RawFramePageCount, "越界页码必须夹到最后一页");

        var before = vm.RawFramePageNumber;
        vm.RawFramePageJumpText = "abc";
        vm.JumpRawFramePageCommand.Execute(null);
        vm.RawFramePageNumber.Should().Be(before, "非法页码不得改变当前页");
    }

    [Fact]
    public async Task PagingCommands_MoveBetweenPages()
    {
        var frames = Enumerable.Range(0, TraceViewerViewModel.RawFramePageSize + 2)
            .Select(i => Frame(0x100, i))
            .ToArray();
        var (vm, _, _) = NewVm(frames);

        await RefreshAsync(vm);
        vm.NextRawFramePageCommand.Execute(null);

        vm.RawFramePageNumber.Should().Be(2);
        vm.RawFrameRows.Should().HaveCount(2);

        vm.PreviousRawFramePageCommand.Execute(null);

        vm.RawFramePageNumber.Should().Be(1);
        vm.RawFrameRows.Should().HaveCount(TraceViewerViewModel.RawFramePageSize);
    }

    [Fact]
    public async Task Collapse_ClearsRowsAndHeaderState()
    {
        var (vm, _, _) = NewVm(new[] { Frame(0x100, 0.0), Frame(0x200, 0.1) });

        await RefreshAsync(vm);
        vm.RawFrameRows.Should().HaveCount(2);

        vm.SetRawFramesExpandedForTest(false);

        vm.RawFrameRows.Should().BeEmpty("收起面板应释放帧引用并清空头部计数");
        vm.RawFrameCountText.Should().BeEmpty();
        vm.RawFrameSourceLabel.Should().BeEmpty();
    }

    [Fact]
    public async Task Direction_NullIsShownAsUnmarked()
    {
        var (vm, _, _) = NewVm(new[]
        {
            Frame(0x100, 0.00, isTransmit: true),
            Frame(0x100, 0.01, isTransmit: false),
            Frame(0x100, 0.02, isTransmit: null),
        });

        await RefreshAsync(vm);

        vm.RawFrameRows.Select(r => r.DirectionText)
            .Should().Equal("Tx", "Rx", "未标");
    }

    [Fact]
    public async Task ClearFilter_RestoresAllRows()
    {
        var (vm, _, _) = NewVm(new[] { Frame(0x100, 0.00), Frame(0x200, 0.01) });

        await RefreshAsync(vm, "0x100");
        vm.RawFrameRows.Should().ContainSingle();

        vm.ClearRawFrameFilter();
        await vm.RefreshRawFramesForTestAsync();

        vm.RawFrameRows.Should().HaveCount(2);
    }
}
