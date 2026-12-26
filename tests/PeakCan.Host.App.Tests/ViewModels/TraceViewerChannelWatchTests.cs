using System.Collections.ObjectModel;
using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using ScottPlot;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.Replay;
using Xunit;
using FrameFlags = PeakCan.HIL.Core.FrameFlags;
using ValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>离线 watch 的通道身份：按通道拆行、按通道取数、聚合旧行提示、图表键区分通道。</summary>
public class TraceViewerChannelWatchTests
{
    private static ITraceSessionRegistry MakeFakeRegistry()
    {
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(new List<TraceSource>());
        return registry;
    }

    private static ITraceSessionService MakeFakeSession()
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        return session;
    }

    private static TraceSessionLibrary MakeFakeSessionLibrary()
        => new(Path.Combine(Path.GetTempPath(), $"tmtrace-ch-{Guid.NewGuid():N}.tmtrace"),
            NullLogger<TraceSessionLibrary>.Instance);

    private static DbcDocument DocWithRpm()
    {
        var message = new Message(Id: 0x100, Name: "M_RPM", Dlc: 8, Sender: "ECU",
            Signals: new[]
            {
                new Signal(Name: "RPM", StartBit: 0, Length: 16,
                           Order: ByteOrder.LittleEndian, ValueType: ValueType.Unsigned,
                           Factor: 1.0, Offset: 0.0, Min: 0, Max: 1000, Unit: "rpm",
                           Receivers: Array.Empty<string>()),
            },
            IsMultiplexed: false, MultiplexorSignalIndex: null);
        return new DbcDocument(
            Version: "", Nodes: Array.Empty<Node>(),
            Messages: new[] { message },
            MessagesById: new Dictionary<uint, Message> { [0x100] = message },
            ValueTables: new Dictionary<string, ValueTable>());
    }

    private static ReplayFrame Frame(ushort channel, uint id, double timestamp, byte lo, byte hi)
        => new(Timestamp: timestamp, Id: id, Dlc: 2, Data: new[] { lo, hi },
               Flags: FrameFlags.None, Channel: channel);

    private static DbcDocument DocWithDualFormatRpm()
    {
        Message Build(uint id, string name)
        {
            var sig = new Signal(Name: "RPM", StartBit: 0, Length: 16,
                Order: ByteOrder.LittleEndian, ValueType: ValueType.Unsigned,
                Factor: 1.0, Offset: 0.0, Min: 0, Max: 1000, Unit: "rpm",
                Receivers: Array.Empty<string>());
            return new Message(Id: id, Name: name, Dlc: 8, Sender: "ECU",
                Signals: new[] { sig }, IsMultiplexed: false, MultiplexorSignalIndex: null);
        }
        var std = Build(0x100, "StdRPM");
        var ext = Build(0x80000100, "ExtRPM");
        return new DbcDocument(
            Version: "", Nodes: Array.Empty<Node>(),
            Messages: new[] { std, ext },
            MessagesById: new Dictionary<uint, Message> { [std.Id] = std, [ext.Id] = ext },
            ValueTables: new Dictionary<string, ValueTable>());
    }

    private static (TraceViewerViewModel Vm, ITraceViewerService Svc, TraceSource Source)
        NewVmWithFrames(params ReplayFrame[] frames)
        => NewVmWithDocument(DocWithRpm(), frames);

    private static (TraceViewerViewModel Vm, ITraceViewerService Svc, TraceSource Source)
        NewVmWithDocument(DbcDocument doc, params ReplayFrame[] frames)
    {
        var registry = MakeFakeRegistry();
        var svc = Substitute.For<ITraceViewerService>();
        svc.TotalDuration.Returns(60.0);
        var source = new TraceSource("a", "traceA", "C:/a.asc", Colors.Blue, new LineStyle());
        // 本组验证显式共用同一份 RPM 库时的跨通道拆行和聚合行为。
        source.ChannelDbcs.SetChannels(frames.Select(f => f.Channel));
        foreach (var handle in source.ChannelDbcs.Snapshot.Keys) source.ChannelDbcs.ShareDefault(handle);
        registry.Sources.Returns(new List<TraceSource> { source });
        registry.GetService("a").Returns(svc);
        registry.GetFrames("a").Returns(frames);
        svc.LoadedFrames.Returns(frames);

        var dbc = new DbcService(Substitute.For<ILogger<DbcService>>());
        dbc.SetCurrentForTests(doc);
        var vm = new TraceViewerViewModel(
            MakeFakeSession(), registry, dbc, Substitute.For<ILogger<TraceViewerViewModel>>(),
            MakeFakeSessionLibrary());
        vm.FillEngineForTest.DispatchForTest = action =>
        {
            action();
            return Task.CompletedTask;
        };
        return (vm, svc, source);
    }

    [Fact]
    public async Task Picker_Add_Row_Carries_Message_Frame_Format()
    {
        var (vm, _, _) = NewVmWithDocument(DocWithDualFormatRpm());
        await vm.RebuildSignalsAsync();

        var extRows = vm.AddToWatchForPickerAll(0x80000100u, "RPM", "");
        var stdRows = vm.AddToWatchForPickerAll(0x100u, "RPM", "");

        extRows.Should().ContainSingle();
        extRows[0].IsExtended.Should().BeTrue("扩展报文行必须带格式身份");
        extRows[0].MessageName.Should().Be("ExtRPM");
        stdRows.Should().ContainSingle();
        stdRows[0].IsExtended.Should().BeFalse();
        stdRows[0].MessageName.Should().Be("StdRPM");
    }

    [Fact]
    public async Task Picker_Add_Reuses_Legacy_Row_Without_Creating_Duplicate_Series()
    {
        var (vm, _, _) = NewVmWithDocument(DocWithDualFormatRpm());
        await vm.RebuildSignalsAsync();
        var legacy = new WatchedSignalRow("0x100", "ExtRPM", "RPM", "");
        vm.WatchedSignals.Add(legacy);

        var rows = vm.AddToWatchForPickerAll(0x80000100u, "RPM", "");

        rows.Should().ContainSingle().Which.Should().BeSameAs(
            legacy, "旧格式未知行与新行同一信号时不得产生重复无曲线行");
        vm.WatchedSignals.Count(w => !w.IsPlaceholder).Should().Be(1);
    }

    [Fact]
    public async Task Picker_Add_Splits_MultiChannel_Signal_Into_One_Row_Per_Channel()
    {
        var (vm, _, _) = NewVmWithFrames(
            Frame(0x51, 0x100, 0.0, 0x10, 0x00),
            Frame(0x52, 0x100, 0.1, 0x20, 0x00));
        await vm.RebuildSignalsAsync();

        var rows = vm.AddToWatchForPickerAll(0x100, "RPM", "");
        vm.FinalizePickerAdds(rows);

        rows.Should().HaveCount(2);
        rows.Select(r => r.Channel).Should().BeEquivalentTo(
            new ChannelId?[] { new ChannelId(0x51), new ChannelId(0x52) });
        vm.WatchedSignals.Where(w => !w.IsPlaceholder).Should().HaveCount(2);
        vm.ChartViewModel.Series.Should().HaveCount(2, "两个通道各一条曲线");
        vm.ChartViewModel.Series.Select(s => s.EffectiveKey)
            .Should().OnlyContain(k => k.Contains("ch81#") || k.Contains("ch82#"));
    }

    [Fact]
    public async Task Picker_Add_Without_Frames_Creates_Aggregate_Row()
    {
        var (vm, _, _) = NewVmWithFrames();
        await vm.RebuildSignalsAsync();

        var rows = vm.AddToWatchForPickerAll(0x100, "RPM", "");

        rows.Should().ContainSingle();
        rows[0].Channel.Should().BeNull();
        rows[0].ChannelLabel.Should().Be("全部通道");
    }

    [Fact]
    public async Task RefreshFrameCounts_Counts_Only_Rows_Channel()
    {
        var (vm, _, _) = NewVmWithFrames(
            Frame(0x51, 0x100, 0.0, 0x10, 0x00),
            Frame(0x51, 0x100, 0.1, 0x11, 0x00),
            Frame(0x52, 0x100, 0.2, 0x20, 0x00));
        await vm.RebuildSignalsAsync();
        var rows = vm.AddToWatchForPickerAll(0x100, "RPM", "");
        vm.FinalizePickerAdds(rows);

        rows.Single(r => r.Channel == new ChannelId(0x51)).FrameCount.Should().Be(2);
        rows.Single(r => r.Channel == new ChannelId(0x52)).FrameCount.Should().Be(1);
    }

    [Fact]
    public async Task Aggregate_Row_Counts_All_Channels_And_Sets_Hint()
    {
        var (vm, _, _) = NewVmWithFrames(
            Frame(0x51, 0x100, 0.0, 0x10, 0x00),
            Frame(0x52, 0x100, 0.2, 0x20, 0x00));
        await vm.RebuildSignalsAsync();
        var row = new WatchedSignalRow("0x100", "M_RPM", "RPM", "rpm", null);
        vm.WatchedSignals.Add(row);

        await vm.RebuildSignalsAsync();

        row.FrameCount.Should().Be(2);
        row.Channel.Should().BeNull();
        row.ChannelHint.Should().Be("跨 2 个通道，未固定通道");
    }

    [Fact]
    public async Task Message_Picker_Add_Splits_By_Channel()
    {
        var (vm, _, _) = NewVmWithFrames(
            Frame(0x51, 0x100, 0.0, 0x10, 0x00),
            Frame(0x52, 0x100, 0.1, 0x20, 0x00));
        await vm.RebuildSignalsAsync();

        var rows = vm.AddMessageToWatchForPickerAll(0x100, "M_RPM", "");
        vm.FinalizePickerAdds(rows);

        rows.Should().HaveCount(2);
        rows.Should().OnlyContain(r => r.IsMessage);
        rows.Select(r => r.Channel).Should().BeEquivalentTo(
            new ChannelId?[] { new ChannelId(0x51), new ChannelId(0x52) });
    }

    [Fact]
    public async Task Unplot_Removes_Only_The_Rows_Channel_Series()
    {
        var (vm, _, _) = NewVmWithFrames(
            Frame(0x51, 0x100, 0.0, 0x10, 0x00),
            Frame(0x52, 0x100, 0.1, 0x20, 0x00));
        await vm.RebuildSignalsAsync();
        var rows = vm.AddToWatchForPickerAll(0x100, "RPM", "");
        vm.FinalizePickerAdds(rows);

        vm.SetPlotOptIn(rows.Single(r => r.Channel == new ChannelId(0x52)), false);

        vm.ChartViewModel.Series.Should().ContainSingle()
            .Which.EffectiveKey.Should().Contain("ch81#");
    }

    [Fact]
    public async Task Picker_Rows_On_Two_Channels_Each_Get_Signal_And_Dbc_Bound()
    {
        var (vm, _, _) = NewVmWithFrames(
            Frame(0x51, 0x100, 0.0, 0x10, 0x00),
            Frame(0x52, 0x100, 0.1, 0x20, 0x00));
        await vm.RebuildSignalsAsync();

        var rows = vm.AddToWatchForPickerAll(0x100, "RPM", "");

        rows.Should().HaveCount(2);
        rows.Should().OnlyContain(
            r => r.Signal != null && r.Dbc != null,
            "同报文同信号的两通道行都必须绑定 Signal/Dbc（缓存命中只省查询，不能省行绑定）");
    }
}
