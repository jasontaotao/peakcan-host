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
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.Replay;
using Xunit;
using FrameFlags = PeakCan.HIL.Core.FrameFlags;
using ValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// v3.15.0 MINOR: chart wiring tests rewritten for watch-list mode.
/// Chart series are created via <c>AddToWatch</c>, not via
/// <c>RebuildSignalsAsync</c>. Each watch row can fan out to one
/// chart series per source that has matching frames.
/// </summary>
public class TraceViewerViewModelChartWiringTests
{
    private static readonly IReadOnlyList<uint> EmptyFilter = System.Array.Empty<uint>();

    private static ITraceSessionRegistry MakeFakeRegistry()
    {
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(new List<TraceSource>());
        return registry;
    }

    private static DbcService MakeFakeDbcService()
        => Substitute.For<DbcService>(Substitute.For<ILogger<DbcService>>());

    private static ILogger<TraceViewerViewModel> MakeFakeLogger()
        => Substitute.For<ILogger<TraceViewerViewModel>>();

    private static TraceSessionLibrary MakeFakeSessionLibrary()
        => new TraceSessionLibrary(
            Path.Combine(Path.GetTempPath(), $"tmtrace-vm-chart-{Guid.NewGuid():N}.tmtrace"),
            NullLogger<TraceSessionLibrary>.Instance);

    // v3.x (会话状态剥离 Task 3): ITraceSessionService 替身——配置非空集合，否则
    // VM ctor 对 WatchedSignals.CollectionChanged 的订阅会 NRE。
    private static ITraceSessionService MakeFakeSession()
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        return session;
    }

    private static ITraceViewerService MakeFakeService()
    {
        var svc = Substitute.For<ITraceViewerService>();
        svc.TotalDuration.Returns(60.0);
        return svc;
    }

    private static DbcDocument DocWithRpmSignal() => DocWithSignals(
        id: 0x100, name: "M_RPM", signals: new[]
        {
            new Signal(Name: "RPM", StartBit: 0, Length: 16,
                       Order: ByteOrder.LittleEndian,
                       ValueType: ValueType.Unsigned,
                       Factor: 1.0, Offset: 0.0,
                       Min: 0, Max: 1000, Unit: "rpm",
                       Receivers: System.Array.Empty<string>()),
        });

    private static DbcDocument DocWithSignals(
        uint id, string name, IReadOnlyList<Signal> signals)
    {
        var msg = new Message(Id: id, Name: name, Dlc: 8, Sender: "ECU",
            Signals: signals, IsMultiplexed: false, MultiplexorSignalIndex: null);
        return new DbcDocument(
            Version: "", Nodes: System.Array.Empty<Node>(),
            Messages: new[] { msg },
            MessagesById: new Dictionary<uint, Message> { [id] = msg },
            ValueTables: new Dictionary<string, ValueTable>());
    }

    // Timestamp defaults to 0.0 for legacy callers; tests that assert
    // "last frame wins" (RefreshFrameCounts picks MaxBy(Timestamp)) must
    // pass strictly increasing timestamps — MaxBy returns the FIRST
    // element on ties, so all-equal timestamps would decode frame 0.
    private static ReplayFrame Frame(uint id, params byte[] data) => Frame(id, 0.0, data);

    private static ReplayFrame Frame(uint id, double timestamp, params byte[] data) =>
        new(Timestamp: timestamp, Id: id, Dlc: (byte)data.Length,
            Data: data, Flags: FrameFlags.None);

    [Fact]
    public async Task AddToWatch_OneSource_AddsOneSeries()
    {
        var registry = MakeFakeRegistry();
        var svc = MakeFakeService();
        registry.Sources.Returns(new List<TraceSource>
        {
            new("a", "traceA", "C:/a.asc", Colors.Blue, new LineStyle()),
        });
        registry.GetService("a").Returns(svc);
        registry.GetFrames("a").Returns(new[] { Frame(0x100, 0x42, 0x01) });
        // Task 13 L3：BuildOneChartSeriesForSource 的解码路径帧源换成 DecodeFrames
        // （master 绑定）——图序列构建吃 master.LoadedFrames；GetFrames 仍供
        // RefreshFrameCounts（帧计数保持原始帧）。
        svc.LoadedFrames.Returns(new[] { Frame(0x100, 0x42, 0x01) });

        var dbc = new DbcService(Substitute.For<ILogger<DbcService>>());
        dbc.SetCurrentForTests(DocWithRpmSignal());
        var sut = new TraceViewerViewModel(MakeFakeSession(),registry, dbc, MakeFakeLogger(), MakeFakeSessionLibrary());

        await sut.RebuildSignalsAsync();
        sut.ChartViewModel.Series.Should().BeEmpty();
        sut.AddToWatch(0x100, "RPM", "");
        sut.ChartViewModel.Series.Should().ContainSingle();
    }

    [Theory]
    [InlineData("a")]
    [InlineData("b")]
    public async Task AddToWatch_TwoSourcesSameSignal_PlotsEachSourcesOwnValues(string master)
    {
        var registry = MakeFakeRegistry();
        var svcA = MakeFakeService();
        var svcB = MakeFakeService();
        registry.Sources.Returns(new List<TraceSource>
        {
            new("a", "traceA", "C:/a.asc", Colors.Blue, new LineStyle()),
            new("b", "traceB", "C:/b.asc", Colors.Orange, new LineStyle { Pattern = LinePattern.Dashed }),
        });
        registry.GetService("a").Returns(svcA);
        registry.GetService("b").Returns(svcB);
        registry.GetFrames("a").Returns(new[] { Frame(0x100, 0x10, 0x00) });
        registry.GetFrames("b").Returns(new[] { Frame(0x100, 0x20, 0x00) });
        svcA.LoadedFrames.Returns(new[] { Frame(0x100, 0x10, 0x00) });
        svcB.LoadedFrames.Returns(new[] { Frame(0x100, 0x20, 0x00) });

        var dbc = new DbcService(Substitute.For<ILogger<DbcService>>());
        dbc.SetCurrentForTests(DocWithRpmSignal());
        using var sut = new TraceViewerViewModel(MakeFakeSession(),registry, dbc, MakeFakeLogger(), MakeFakeSessionLibrary());
        sut.SetMaster(master);
        sut.FillEngineForTest.DispatchForTest = action => { action(); return Task.CompletedTask; };
        var filled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = 0;
        sut.FillEngineForTest.OnCompleted += _ =>
        {
            if (Interlocked.Increment(ref completed) == 2) filled.TrySetResult();
        };

        await sut.RebuildSignalsAsync();
        sut.AddToWatch(0x100, "RPM", "");

        sut.ChartViewModel.Series.Should().HaveCount(2);
        await filled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var values = sut.ChartViewModel.Series.ToDictionary(
            s => s.SourceId!, s => s.ProgressiveSource!.GetScatterPoints().Single().Y);
        values["a"].Should().Be(16);
        values["b"].Should().Be(32);
        // v3.62.0: stroke style lives on TraceSource.StrokeStyle (a LineStyle
        // class instance). LineStyle is a reference type without value
        // equality, so assert on its Pattern struct property instead.
        // Each series carries its source reference.
        var patterns = sut.ChartViewModel.Series
            .Select(s => s.Source!.StrokeStyle.Pattern)
            .ToList();
        patterns.Should().Contain(LinePattern.Solid);
        patterns.Should().Contain(LinePattern.Dashed);
    }

    [Fact]
    public void MessageAndPinnedSignal_UseOnlyMatchingFile_EvenWhenMasterHasNoMatch()
    {
        var registry = MakeFakeRegistry();
        var sources = new List<TraceSource>
        {
            new("a", "traceA", "a.asc", Colors.Blue, new LineStyle()),
            new("b", "traceB", "b.asc", Colors.Orange, new LineStyle()),
        };
        registry.Sources.Returns(sources);
        foreach (var source in sources)
        {
            var svc = MakeFakeService();
            var frames = source.SourceId == "a"
                ? new[] { Frame(0x101, 0.5, 0x10, 0x00) }
                : new[] { Frame(0x100, 1.0, 0x20, 0x00), Frame(0x100, 1.5, 0x21, 0x00) };
            svc.LoadedFrames.Returns(frames);
            registry.GetService(source.SourceId).Returns(svc);
            registry.GetFrames(source.SourceId).Returns(frames);
        }
        var dbc = new DbcService(Substitute.For<ILogger<DbcService>>());
        dbc.SetCurrentForTests(DocWithRpmSignal());
        using var vm = new TraceViewerViewModel(MakeFakeSession(), registry, dbc, MakeFakeLogger(), MakeFakeSessionLibrary());
        vm.FillEngineForTest.DispatchForTest = action => { action(); return Task.CompletedTask; };
        var message = vm.AddMessageToWatchForPicker(0x100, "M_RPM", "");
        vm.FinalizePickerAdds([message]);
        var series = vm.ChartViewModel.Series.Should().ContainSingle().Subject;
        series.SourceId.Should().Be("b");
        series.XValues.Should().Equal(1.0, 1.5);

        vm.AddToWatch(0x100, "RPM", "b");
        var signal = vm.WatchedSignals.Single(w => w.SignalName == "RPM");
        signal.FrameCount.Should().Be(2);
        signal.LatestValue.Should().Be(33);
        vm.RefreshAtAnchor(1.0);
        signal.GreenAnchorValue.Should().Be(32);
    }

    [Fact]
    public async Task AddToWatch_SyncYAxes_SharedAcrossSeries()
    {
        var registry = MakeFakeRegistry();
        var svcA = MakeFakeService();
        var svcB = MakeFakeService();
        registry.Sources.Returns(new List<TraceSource>
        {
            new("a", "traceA", "C:/a.asc", Colors.Blue, new LineStyle()),
            new("b", "traceB", "C:/b.asc", Colors.Orange, new LineStyle { Pattern = LinePattern.Dashed }),
        });
        registry.GetService("a").Returns(svcA);
        registry.GetService("b").Returns(svcB);
        registry.GetFrames("a").Returns(new[]
        {
            Frame(0x100, 0.0, 0x10, 0x00), Frame(0x100, 1.0, 0x20, 0x00),
        });
        registry.GetFrames("b").Returns(new[]
        {
            Frame(0x100, 0.0, 0x30, 0x00), Frame(0x100, 1.0, 0x40, 0x00),
        });
        var bFrames = registry.GetFrames("b");
        svcB.LoadedFrames.Returns(bFrames);
        svcA.LoadedFrames.Returns(new[]
        {
            Frame(0x100, 0.0, 0x10, 0x00), Frame(0x100, 1.0, 0x20, 0x00),
        });

        var dbc = new DbcService(Substitute.For<ILogger<DbcService>>());
        dbc.SetCurrentForTests(DocWithRpmSignal());
        var sut = new TraceViewerViewModel(MakeFakeSession(),registry, dbc, MakeFakeLogger(), MakeFakeSessionLibrary());

        await sut.RebuildSignalsAsync();
        sut.AddToWatch(0x100, "RPM", "");

        // Both series created (one per source) for the same SignalKey.
        sut.ChartViewModel.Series.Should().HaveCount(2);
        sut.ChartViewModel.Series[0].Source.Should().NotBeNull();
        sut.ChartViewModel.Series[1].Source.Should().NotBeNull();
        // Same SignalKey → both resolve to the same Plot via PlotResolver.
        sut.ChartViewModel.Series[0].SignalKey.Should().Be(sut.ChartViewModel.Series[1].SignalKey);
        // TODO: ScottPlot port — exact Y-axis min/max assertion removed during
        // migration. SyncYAxes now sets limits on the View-owned Plot (via
        // PlotResolver) after the progressive background fill completes, so
        // it can't be asserted synchronously in a VM-level unit test without
        // a mocked PlotResolver + pre-populated YValues.
    }
}
