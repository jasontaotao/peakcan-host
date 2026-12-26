using System.Collections.ObjectModel;
using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using ScottPlot;
using SkiaSharp;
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
/// 报文接收点绘图：把整条 DBC 报文加入监视列表时，图表子图按帧时间戳画
/// 接收点（X=每帧时间戳，Y=累计接收帧数）并与信号车道同款连线，不依赖信号定义。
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
    public async Task PopulatePlot_Message_Series_Connects_Points_Like_Signal_Lanes()
    {
        var (vm, _) = NewVmWithFrames(Frame(0x100, 0.0), Frame(0x100, 0.1));
        await vm.RebuildSignalsAsync();
        var row = vm.AddMessageToWatchForPicker(0x100, "M_RPM", "");
        vm.FinalizePickerAdds(new[] { row });
        var series = vm.ChartViewModel.Series.Should().ContainSingle().Subject;
        // 预置一个点：让 AutoScale 得到的 Y 范围不是 0..1，初始应覆盖全帧数的
        // 断言才不会因时序假绿。
        series.ProgressiveSource!.AddPoint(0.05, 0.5);

        var plot = new Plot();
        vm.PopulatePlot(plot, series).Should().BeTrue();

        var scatter = plot.GetPlottables()
            .OfType<ScottPlot.Plottables.Scatter>()
            .Should().ContainSingle().Subject;
        scatter.LineWidth.Should().Be(1.5f, "报文车道与信号车道同款细线连接");
        scatter.MarkerSize.Should().Be(6f, "与信号车道同款接收点标记");
        scatter.MarkerShape.Should().Be(ScottPlot.MarkerShape.FilledCircle);
        scatter.MarkerStyle.IsVisible.Should().BeTrue();
        plot.Axes.Left.Label.Text.Should().Be("累计帧数", "报文车道 Y 值就是累计接收帧数");
        plot.Axes.GetLimits().Bottom.Should().Be(0, "累计帧数轴必须从 0 起步");
        // 初始上界取已知帧总数（2 帧）：渐进填充期间 y=2 的点也可见，
        // 不能等到完成回调才放开视口。
        plot.Axes.GetLimits().Top.Should().Be(2, "初始范围必须覆盖已知帧总数");
        var tickGen = plot.Axes.Left.TickGenerator.Should()
            .BeOfType<ScottPlot.TickGenerators.NumericAutomatic>().Subject;
        tickGen.IntegerTicksOnly.Should().BeTrue(
            "累计帧数刻度必须是整数，不能出现 0.5/1.5");
    }

    /// <summary>
    /// ScottPlot 默认字体不含中文字形，中文轴标签会渲染成「□□□□」。
    /// 标签设置后必须换成能覆盖标签字符集的系统字体。
    /// </summary>
    [Fact]
    public async Task PopulatePlot_Message_AxisLabel_Font_Supports_Chinese()
    {
        var (vm, _) = NewVmWithFrames(Frame(0x100, 0.0), Frame(0x100, 0.1));
        await vm.RebuildSignalsAsync();
        var row = vm.AddMessageToWatchForPicker(0x100, "M_RPM", "");
        vm.FinalizePickerAdds(new[] { row });
        var series = vm.ChartViewModel.Series.Should().ContainSingle().Subject;

        var plot = new Plot();
        vm.PopulatePlot(plot, series).Should().BeTrue();

        var fontName = plot.Axes.Left.Label.FontName;
        // 不用 ScottPlot.Fonts.GetTypeface：它返回静态缓存里的共享实例，
        // 测试用 using 释放会把缓存对象弄脏；这里按同一个字体族名创建自有实例。
        using var typeface = SKTypeface.FromFamilyName(fontName);
        using var font = new SKFont(typeface);
        font.ContainsGlyphs("累计帧数").Should().BeTrue(
            $"Y 轴标签「累计帧数」必须用含中文字形的字体渲染，当前字体 {fontName} 缺字形会显示成方框");
    }

    [Fact]
    public async Task FillEngine_Cumulative_Mode_Counts_Frames_Across_Batches()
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
            CumulativeCount: true);

        engine.Start("k", request);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var points = source.GetScatterPoints();
        points.Select(p => p.X).Should().Equal(ExpectedTimestamps);
        // 批大小 2：第三帧必须接着上一批的计数，而不是每批从 1 重来。
        points.Select(p => p.Y).Should().Equal(1.0, 2.0, 3.0);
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
