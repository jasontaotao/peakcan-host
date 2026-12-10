using System.Collections.ObjectModel;
using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using ScottPlot;
using PeakCan.Host.Analysis.ViewModels;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.Replay;
using Xunit;
using FrameFlags = PeakCan.HIL.Core.FrameFlags;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// 报文接收点绘图：把整条 DBC 报文加入监视列表时，图表子图只画该报文的
/// 接收点（X=每帧时间戳，Y=固定车道），不依赖任何信号定义。
/// </summary>
public class TraceViewerMessageWatchTests
{
    /// <summary>CA1861：断言用的帧时间戳常量。</summary>
    private static readonly double[] ExpectedTimestamps = { 0.0, 0.1, 0.25 };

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

    private static ILogger<TraceViewerViewModel> MakeFakeLogger()
        => Substitute.For<ILogger<TraceViewerViewModel>>();

    private static TraceSessionLibrary MakeFakeSessionLibrary()
        => new(
            Path.Combine(Path.GetTempPath(), $"tmtrace-msg-{Guid.NewGuid():N}.tmtrace"),
            NullLogger<TraceSessionLibrary>.Instance);

    /// <summary>报文没有任何信号定义：接收点绘图不得依赖 Signal。</summary>
    private static DbcDocument DocWithSignalFreeMessage(uint id = 0x100, string name = "M_RPM")
    {
        var msg = new Message(
            Id: id, Name: name, Dlc: 8, Sender: "ECU",
            Signals: System.Array.Empty<Signal>(),
            IsMultiplexed: false, MultiplexorSignalIndex: null);
        return new DbcDocument(
            Version: "", Nodes: System.Array.Empty<Node>(),
            Messages: new[] { msg },
            MessagesById: new Dictionary<uint, Message> { [id] = msg },
            ValueTables: new Dictionary<string, ValueTable>());
    }

    private static ReplayFrame Frame(uint id, double timestamp, params byte[] data)
        => new(Timestamp: timestamp, Id: id, Dlc: (byte)data.Length,
               Data: data, Flags: FrameFlags.None);

    private static (TraceViewerViewModel Vm, TraceSource Source) NewVmWithFrames(
        params ReplayFrame[] frames)
    {
        var registry = MakeFakeRegistry();
        var svc = Substitute.For<ITraceViewerService>();
        svc.TotalDuration.Returns(60.0);
        var source = new TraceSource("a", "traceA", "C:/a.asc", Colors.Blue, new LineStyle());
        registry.Sources.Returns(new List<TraceSource> { source });
        registry.GetService("a").Returns(svc);
        registry.GetFrames("a").Returns(frames);
        // 图表序列走 master 的解码域（LoadedFrames），帧计数走 GetFrames。
        svc.LoadedFrames.Returns(frames);

        var dbc = new DbcService(Substitute.For<ILogger<DbcService>>());
        dbc.SetCurrentForTests(DocWithSignalFreeMessage());
        var vm = new TraceViewerViewModel(
            MakeFakeSession(), registry, dbc, MakeFakeLogger(), MakeFakeSessionLibrary());
        // 单测没有 WPF Application：填充回调必须内联执行，否则 Dispatcher 为 null。
        vm.FillEngineForTest.DispatchForTest = action =>
        {
            action();
            return Task.CompletedTask;
        };
        return (vm, source);
    }

    [Fact]
    public async Task AddMessage_Plots_One_Series_With_Frame_Timestamps()
    {
        var (vm, _) = NewVmWithFrames(
            Frame(0x100, 0.0), Frame(0x100, 0.1), Frame(0x100, 0.25));
        await vm.RebuildSignalsAsync();

        var row = vm.AddMessageToWatchForPicker(0x100, "M_RPM", "");
        row.Should().NotBeNull("报文存在于当前 DBC");
        row!.Kind.Should().Be(WatchRowKind.Message);
        vm.FinalizePickerAdds(new[] { row });

        var series = vm.ChartViewModel.Series.Should().ContainSingle().Subject;
        series.IsMessage.Should().BeTrue("报文行必须走接收点序列，而不是信号解码序列");
        series.Signal.Should().BeNull("报文行不需要任何信号定义");
        series.XValues.Should().Equal(
            ExpectedTimestamps, "每个接收帧一个点，X 就是帧时间戳");
        row.FrameCount.Should().Be(3);
    }

    [Fact]
    public async Task Message_Row_FrameCount_Follows_CanIdFilter()
    {
        var (vm, _) = NewVmWithFrames(Frame(0x100, 0.0), Frame(0x100, 0.1));
        await vm.RebuildSignalsAsync();
        var row = vm.AddMessageToWatchForPicker(0x100, "M_RPM", "");
        vm.FinalizePickerAdds(new[] { row });
        row.FrameCount.Should().Be(2);

        vm.CanIdFilter = "0x200";

        row.FrameCount.Should().Be(0, "过滤器把该 ID 全部排除后，接收点计数必须归零");
    }

    [Fact]
    public async Task AddMessage_Is_Idempotent()
    {
        var (vm, _) = NewVmWithFrames(Frame(0x100, 0.0));
        await vm.RebuildSignalsAsync();

        var first = vm.AddMessageToWatchForPicker(0x100, "M_RPM", "");
        var second = vm.AddMessageToWatchForPicker(0x100, "M_RPM", "");

        second.WatchId.Should().Be(first.WatchId, "重复勾选必须返回同一行");
        vm.WatchedSignals.Count(w => !w.IsPlaceholder).Should().Be(1);
    }

    [Fact]
    public async Task PopulatePlot_Message_Series_Draws_Markers_Without_Line()
    {
        var (vm, _) = NewVmWithFrames(Frame(0x100, 0.0), Frame(0x100, 0.1));
        await vm.RebuildSignalsAsync();
        var row = vm.AddMessageToWatchForPicker(0x100, "M_RPM", "");
        vm.FinalizePickerAdds(new[] { row });
        var series = vm.ChartViewModel.Series.Should().ContainSingle().Subject;

        var plot = new Plot();
        vm.PopulatePlot(plot, series).Should().BeTrue();

        var scatter = plot.GetPlottables()
            .OfType<ScottPlot.Plottables.Scatter>()
            .Should().ContainSingle().Subject;
        scatter.LineWidth.Should().Be(0, "接收点之间不能连线");
        scatter.MarkerSize.Should().BeGreaterThan(0, "每个接收帧必须可见");
        plot.Axes.Left.TickGenerator.Should()
            .BeOfType<ScottPlot.TickGenerators.EmptyTickGenerator>(
                "报文车道没有数值语义，纵轴刻度必须隐藏");
    }

    [Fact]
    public async Task FillEngine_Message_Mode_Emits_Timestamp_Points_At_Constant_Lane()
    {
        var frames = new[]
        {
            Frame(0x100, 0.0), Frame(0x100, 0.1), Frame(0x100, 0.25),
        };
        using var engine = new ChartFillEngine { BatchSize = 2 };
        engine.DispatchForTest = action =>
        {
            action();
            return Task.CompletedTask;
        };
        var source = new ProgressiveScatterSource();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.OnCompleted += _ => done.TrySetResult();
        var request = new FillRequest(
            SignalKey: "k",
            Frames: frames,
            Signal: null,
            Source: source,
            GapThreshold: 100.0,
            ConstantValue: 0.0);

        engine.Start("k", request);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var points = source.GetScatterPoints();
        points.Select(p => p.X).Should().Equal(ExpectedTimestamps);
        points.Select(p => p.Y).Should().OnlyContain(y => y == 0.0);
    }

    [Fact]
    public async Task Message_Row_Is_Excluded_From_Sampling_Table()
    {
        var (vm, _) = NewVmWithFrames(Frame(0x100, 0.0));
        await vm.RebuildSignalsAsync();
        var row = vm.AddMessageToWatchForPicker(0x100, "M_RPM", "");
        vm.FinalizePickerAdds(new[] { row });

        vm.RefreshSamplingTable();

        vm.SamplingRows.Should().BeEmpty(
            "报文行不是信号，采样表不能给它伪造首字节值");
    }

    [Fact]
    public async Task BuildSnapshotAsync_Persists_Message_Watch_Kind()
    {
        var vm = new TraceViewerViewModel(
            MakeFakeSession(), MakeFakeRegistry(),
            new DbcService(Substitute.For<ILogger<DbcService>>()),
            MakeFakeLogger(), MakeFakeSessionLibrary());
        vm.WatchedSignals.Add(new WatchedSignalRow(
            "0x100", "M_RPM", "*", "",
            kind: WatchRowKind.Message));

        var dto = await vm.BuildSnapshotAsync();

        dto.WatchedSignals.Should().ContainSingle();
        dto.WatchedSignals[0].Kind.Should().Be("message");
    }
}
