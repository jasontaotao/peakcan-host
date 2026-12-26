// v3.50.0 MINOR T2: tests for GreenLineAnchorFlow partial — RefreshAtAnchor
// public API drives both View-owned Plot VerticalLine insert/remove and
// WatchedSignals.GreenAnchorValue recompute via ITraceSessionRegistry.GetFrames
// + SignalDecoder.DecodeRaw. 3 tests cover the NaN-clear / value-set /
// Latest-update paths.
// v3.62.0 MINOR: migrated from OxyPlot (PlotModel + LineAnnotation) to
// ScottPlot (Plot + VerticalLine). SeedChart creates a real ScottPlot
// Plot, registers it via RegisterPlot, and assertions read back
// VerticalLine plottables from the registered Plot.
using System.Collections.ObjectModel;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using ScottPlot;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.Replay;
using Xunit;
using FrameFlags = PeakCan.HIL.Core.FrameFlags;
using ValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.ViewModels.TraceViewerViewModelFlow;

public class GreenLineAnchorFlowTests
{
    /// <summary>Build a minimal TraceViewerViewModel backed by NSubstitute
    /// fakes. Mirrors the v3.6.0 T1 NewVm helper shape used by
    /// TraceViewerViewModelTests.</summary>
    private static TraceViewerViewModel NewVm(out ITraceSessionRegistry registry, out DbcService dbcService)
    {
        // v3.x (会话状态剥离 Task 3): 配置非空集合，否则 VM ctor 对
        // WatchedSignals.CollectionChanged 的订阅会 NRE。
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(new List<TraceSource>());
        dbcService = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        var libPath = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            $"tmtrace-anchor-{Guid.NewGuid():N}.tmtrace");
        return new TraceViewerViewModel(
            session,
            registry,
            dbcService,
            NullLogger<TraceViewerViewModel>.Instance,
            new TraceSessionLibrary(libPath, NullLogger<TraceSessionLibrary>.Instance));
    }

    /// <summary>Inject one <see cref="TraceChartSeries"/> per (chart, model)
    /// pair into the VM's ChartViewModel so UpdateAllGreenLines has a
    /// non-empty chart list to iterate. v3.50.2 PATCH ChartSourceCoupling
    /// also requires the YValues to actually hold the per-frame
    /// decoded signal values (so the watch list's anchor-driven
    /// Latest can read them back via YValues[idx] and match the
    /// chart subplot's plotted point at the same X).
    /// <para>Pass the same frames that SeedWatchedRow will use, plus
    /// the Signal ref the row caches, so XValues / YValues line up
    /// with what RecomputeAllLatestAtAnchor will binary-search.</para>
    /// </summary>
    private static void SeedChart(
        TraceViewerViewModel vm,
        Signal signal,
        IReadOnlyList<ReplayFrame> frames,
        params (string key, Color color)[] charts)
    {
        var xs = new List<double>(frames.Count);
        var ys = new List<double>(frames.Count);
        foreach (var f in frames)
        {
            xs.Add(f.Timestamp);
            ys.Add(global::PeakCan.HIL.Core.Dbc.SignalDecoder.Decode(f.Data.AsSpan(), signal));
        }
        foreach (var (key, color) in charts)
        {
            var plot = new Plot();
            var series = new TraceChartSeries(
                SignalKey: key,
                DisplayName: key,
                Unit: "",
                Color: color,
                Plot: plot,
                XValues: xs,
                YValues: ys,
                MinValue: ys.Min(),
                MaxValue: ys.Max(),
                IsFocused: false,
                IsCollapsed: false);
            vm.ChartViewModel.AddSeries(series);
            // v3.62.0: register the View-owned Plot so the VM's
            // UpdateAllGreenLines can add VerticalLines to it.
            vm.RegisterPlot(key, plot);
        }
    }

    /// <summary>v3.50.2 PATCH: place-holder overload for tests that
    /// don't care about per-frame data (e.g. anchor-clear test). The
    /// v3.50.2 ChartSourceCoupling path needs the row's chart series
    /// to have a real (or default-NaN) YValues, but for tests that
    /// assert on line annotations instead of Latest, a placeholder
    /// is fine. v3.62.0 MINOR: creates a real ScottPlot Plot and
    /// registers it via RegisterPlot.</summary>
    private static void SeedChart(TraceViewerViewModel vm, params (string key, Color color)[] charts)
    {
        foreach (var (key, color) in charts)
        {
            var plot = new Plot();
            var series = new TraceChartSeries(
                SignalKey: key,
                DisplayName: key,
                Unit: "",
                Color: color,
                Plot: plot,
                XValues: new List<double> { 0.0 },
                YValues: new List<double> { double.NaN },
                MinValue: 0,
                MaxValue: 0,
                IsFocused: false,
                IsCollapsed: false);
            vm.ChartViewModel.AddSeries(series);
            vm.RegisterPlot(key, plot);
        }
    }

    /// <summary>Inject one watched-source (so RecomputeAllLatestAtAnchor's
    /// master-source lookup finds it) + one stubbed Signal on a watched row.</summary>
    private static void SeedWatchedRow(
        TraceViewerViewModel vm,
        ITraceSessionRegistry registry,
        Signal signal,
        IReadOnlyList<ReplayFrame> frames,
        string sourceId = "src-A")
    {
        registry.Sources.Returns(new List<TraceSource>
        {
            new TraceSource(sourceId, "src-A", "/tmp/a.asc", Colors.Blue, new LineStyle())
        });
        vm.MasterSourceId = sourceId;
        registry.GetFrames(sourceId).Returns(frames);

        // v3.50.2 PATCH ChartSourceCoupling: build a real TraceChartSeries
        // from frames + signal so FindChartSeriesForRow can find it via
        // SignalKey match and the new YValues-based Latest path works.
        var idHex = "0x100";
        SeedChart(vm, signal, frames,
            ($"{idHex}.{signal.Name}", Colors.Red));

        var row = new WatchedSignalRow(
            canIdHex: idHex,
            messageName: "Msg",
            signalName: signal.Name,
            unit: signal.Unit,
            sourceId: sourceId);
        // Pre-set Signal on the row so RecomputeAllLatestAtAnchor doesn't
        // need to walk DbcService.Current (which is a NSubstitute mock here).
        row.Signal = signal;
        vm.WatchedSignals.Add(row);
    }

    [Fact]
    public void RefreshAtAnchor_NaN_ClearsAllVerticalLines()
    {
        var vm = NewVm(out _, out _);
        SeedChart(vm, ("0x100.SigA", Colors.Red), ("0x200.SigB", Colors.Blue));

        // First call adds a green line at X = 5.2; second call with NaN must clear it.
        vm.RefreshAtAnchor(5.2);
        vm.RefreshAtAnchor(double.NaN);

        // v3.62.0: anchor lines are ScottPlot VerticalLine plottables on
        // the View-owned Plot (registered via RegisterPlot). Look them up
        // by color (green) — the production code removes by color.
        foreach (var chart in vm.ChartViewModel.Series)
        {
            var plot = chart.Plot;
            plot.Should().NotBeNull("SeedChart must register a non-null Plot");
            var greenLines = plot!.GetPlottables()
                .OfType<ScottPlot.Plottables.VerticalLine>()
                .Where(vl => vl.LineColor == Colors.Green)
                .ToList();
            greenLines.Should().BeEmpty("RefreshAtAnchor(NaN) must remove every green-anchor VerticalLine");
        }
        vm.IsGreenLineAnchorActive.Should().BeFalse("IsGreenLineAnchorActive is false when anchor is NaN");
    }

    [Fact]
    public void RefreshAtAnchor_DoubleValue_AddsVerticalGreenLineAtX()
    {
        var vm = NewVm(out _, out _);
        SeedChart(vm, ("0x100.SigA", Colors.Red), ("0x200.SigB", Colors.Blue));

        vm.RefreshAtAnchor(5.2);

        foreach (var chart in vm.ChartViewModel.Series)
        {
            var plot = chart.Plot;
            plot.Should().NotBeNull("SeedChart must register a non-null Plot");
            var greenLines = plot!.GetPlottables()
                .OfType<ScottPlot.Plottables.VerticalLine>()
                .Where(vl => vl.LineColor == Colors.Green)
                .ToList();
            greenLines.Should().HaveCount(1, "exactly one green-anchor VerticalLine per chart");
            var vline = greenLines[0];
            vline.X.Should().Be(5.2, "anchor X must equal the timestamp passed to RefreshAtAnchor");
            vline.LineColor.Should().Be(Colors.Green, "green-anchor color must be Colors.Green");
            vline.LineWidth.Should().Be(2.0f, "green-anchor stroke thickness must be 2.0");
        }
        vm.IsGreenLineAnchorActive.Should().BeTrue("IsGreenLineAnchorActive is true when anchor is a real number");
    }

    [Fact]
    public void RefreshAtAnchor_Label_ResolvesRowWhenEffectiveKeyDiffersFromSignalKey()
    {
        // 生产 series 的 key 是 "<guid>.MessageName|0x100.Sig"，行键是
        // "0x100.Sig"。标签查找必须按 EffectiveKey 定位 series 再比行，
        // 不能反解 key 字符串（旧实现会解析失败，标签退化成只有时刻）。
        var signal = new Signal(
            Name: "EngineRPM", StartBit: 0, Length: 8,
            Order: ByteOrder.BigEndian, ValueType: ValueType.Unsigned,
            Factor: 1, Offset: 0, Min: 0, Max: 255, Unit: "rpm",
            Receivers: Array.Empty<string>());
        var frames = new[]
        {
            new ReplayFrame(5.0, 0x100, 1, new byte[] { 42 }, FrameFlags.None),
        };
        var vm = NewVm(out var registry, out _);
        registry.Sources.Returns(new List<TraceSource>
        {
            new("src-A", "src-A", "/tmp/a.asc", Colors.Blue, new LineStyle()),
        });
        vm.MasterSourceId = "src-A";
        registry.GetFrames("src-A").Returns(frames);

        var plot = new Plot();
        var series = new TraceChartSeries(
            SignalKey: "0x100.EngineRPM",
            DisplayName: "src-A.0x100.EngineRPM",
            Unit: "rpm",
            Color: Colors.Red,
            Plot: plot,
            XValues: new List<double> { 5.0 },
            YValues: new List<double> { 42.0 },
            MinValue: 42, MaxValue: 42,
            IsFocused: false, IsCollapsed: false,
            SourceId: "src-A",
            MessageName: "Msg");
        vm.ChartViewModel.AddSeries(series);
        vm.RegisterPlot(series.EffectiveKey, plot);

        var row = new WatchedSignalRow(
            canIdHex: "0x100", messageName: "Msg",
            signalName: "EngineRPM", unit: "rpm", sourceId: "src-A");
        row.Signal = signal;
        vm.WatchedSignals.Add(row);

        vm.RefreshAtAnchor(5.0);

        var vline = plot.GetPlottables()
            .OfType<ScottPlot.Plottables.VerticalLine>()
            .Single(v => v.LineColor == Colors.Green);
        vline.LabelText.Should().Contain("42",
            "label must resolve the row through EffectiveKey -> series -> SignalKey");
    }

    [Fact]
    public void RefreshAtAnchor_UpdatesAllWatchedLatestAtT()
    {
        // Arrange: 5 frames at t = 0, 2.5, 5.2, 7.5, 10.0
        // Last byte of each frame's payload = encoded signal value
        // (Signal: Length=8, BigEndian, StartBit=0, Unsigned, Factor=1, Offset=0 → physical == Data[0])
        var signal = new Signal(
            Name: "EngineRPM",
            StartBit: 0,
            Length: 8,
            Order: ByteOrder.BigEndian,
            ValueType: ValueType.Unsigned,
            Factor: 1.0,
            Offset: 0.0,
            Min: 0,
            Max: 255,
            Unit: "rpm",
            Receivers: Array.Empty<string>());

        var frames = new List<ReplayFrame>
        {
            new ReplayFrame(0.0,  0x100, 8, new byte[] { 10 }, FrameFlags.None),
            new ReplayFrame(2.5,  0x100, 8, new byte[] { 20 }, FrameFlags.None),
            new ReplayFrame(5.2,  0x100, 8, new byte[] { 30 }, FrameFlags.None),
            new ReplayFrame(7.5,  0x100, 8, new byte[] { 40 }, FrameFlags.None),
            new ReplayFrame(10.0, 0x100, 8, new byte[] { 50 }, FrameFlags.None),
        };

        var vm = NewVm(out var registry, out _);
        SeedWatchedRow(vm, registry, signal, frames, sourceId: "src-A");

        // Act: anchor at 5.2 → must pick frame[2] (Timestamp=5.2, Data[0]=30)
        vm.RefreshAtAnchor(5.2);

        // Assert
        // v3.62.0: RefreshAtAnchor stores the anchor snapshot in GreenAnchorValue
        // (not LatestValue, which tracks live frame ingest). FrameCount is
        // still updated by the green-anchor path.
        var row = vm.WatchedSignals.First(w => !w.IsPlaceholder);
        row.GreenAnchorValue.Should().Be(30.0,
            "anchor at 5.2 must binary-search the latest frame at-or-before 5.2 " +
            "(frame index 2, Data[0]=30) and decode via Factor=1 / Offset=0 → 30.0");
        row.FrameCount.Should().Be(3,
            "FrameCount is 1-based index of the matched frame: idx+1 = 2+1 = 3");
    }

    // === v3.50.2 PATCH T1+T2+T3: blue anchor + Delta + show/hide tests ===

    [Fact]
    public void RefreshAtAnchorBlue_Updates_BlueLatestValue()
    {
        // Arrange: 1 frame at t=2.5 with Data[0]=30.
        // NOTE: SeedWatchedRow hardcodes idHex="0x100", so frame ID must match
        // or FilterFramesByCanId finds no frames and the anchor value stays NaN.
        var vm = NewVm(out var registry, out _);
        // SeedWatchedRow below builds the real chart series from frames.
        var frames = new List<ReplayFrame>
        {
            new ReplayFrame(2.5, 0x100, 8, new byte[] { 30, 0, 0, 0, 0, 0, 0, 0 }, FrameFlags.None),
        };
        var sig = new Signal(Name: "Speed", StartBit: 0, Length: 8, Order: ByteOrder.LittleEndian, ValueType: ValueType.Unsigned, Factor: 1.0, Offset: 0.0, Min: 0, Max: 0, Unit: "kmh", Receivers: Array.Empty<string>());
        SeedWatchedRow(vm, registry, sig, frames);

        // Act
        vm.RefreshAtAnchorBlue(2.5);

        // Assert
        var row = vm.WatchedSignals.First(w => !w.IsPlaceholder);
        row.BlueLatestValue.Should().Be(30.0,
            "blue anchor at 2.5 must decode Data[0]=30 via SignalDecoder (Factor=1 Offset=0)");
        row.BlueFrameCount.Should().Be(1, "single frame at t=2.5: BlueFrameCount = idx+1 = 0+1 = 1");
        vm.IsBlueLineAnchorActive.Should().BeTrue();
    }

    [Fact]
    public void SetGreenLinesVisible_False_ZerosStrokeThickness()
    {
        var vm = NewVm(out _, out _);
        SeedChart(vm, ("0x100.SigA", Colors.Red));
        vm.RefreshAtAnchor(2.5);
        var chart = vm.ChartViewModel.Series.First();
        var plot = chart.Plot!;
        var greenBefore = plot.GetPlottables()
            .OfType<ScottPlot.Plottables.VerticalLine>()
            .First(vl => vl.LineColor == Colors.Green);
        greenBefore.LineWidth.Should().Be(2.0f);

        // Act
        vm.SetGreenLinesVisible(false);

        // Assert
        // v3.62.0: soft-hide re-adds the VerticalLine with a 0.01f width
        // (near-zero, not exactly 0) so the plottable is preserved but
        // invisible. The production code uses 0.01f, not 0.0.
        var greenAfter = plot.GetPlottables()
            .OfType<ScottPlot.Plottables.VerticalLine>()
            .First(vl => vl.LineColor == Colors.Green);
        greenAfter.LineWidth.Should().BeLessThan(0.1f,
            "soft-hide zeros stroke thickness; anchor X + state preserved");
        greenAfter.X.Should().Be(2.5, "anchor X survives hide round-trip");
    }

    [Fact]
    public void RefreshFrameCounts_Leaves_BlueLatestValue_NaN_Until_BlueAnchor_Drag()
    {
        // v3.50.2 PATCH (after user feedback): RefreshFrameCounts must
        // NOT mirror-decode BlueLatestValue from LatestValue. The Δ
        // column should show "—" (NaN-rendered) until the user
        // explicitly drags the blue anchor; mirroring hides whether
        // a comparison target has actually been chosen.
        var vm = NewVm(out var registry, out _);
        SeedChart(vm, ("0x100.Speed", Colors.Red));
        var frames = new List<ReplayFrame>
        {
            new ReplayFrame(2.5, 0x100, 8, new byte[] { 30, 0, 0, 0, 0, 0, 0, 0 }, FrameFlags.None),
        };
        var sig = new Signal(Name: "Speed", StartBit: 0, Length: 8, Order: ByteOrder.LittleEndian, ValueType: ValueType.Unsigned, Factor: 1.0, Offset: 0.0, Min: 0, Max: 0, Unit: "kmh", Receivers: Array.Empty<string>());
        SeedWatchedRow(vm, registry, sig, frames);

        var row = vm.WatchedSignals.First(w => !w.IsPlaceholder);
        // The fixture's SeedWatchedRow sets row.Signal but the actual
        // RefreshFrameCounts path is NSubstitute-skipped (DBC is a
        // NSubstitute mock). We can only assert the design contract
        // here: BlueLatestValue stays NaN until RecomputeAllLatestAtBlueAnchor
        // writes it. Once the user drags the blue anchor, it's set.
        row.BlueLatestValue.Should().Be(double.NaN,
            "no mirror; Δ column shows \"—\" until the user drags the blue anchor");

        // User drags green anchor at t=2.5 first, then blue anchor at the
        // same X. Both anchors sit on the same frame, so Δ = 0.
        // v3.62.0: green anchor stores in GreenAnchorValue (not LatestValue).
        vm.RefreshAtAnchor(2.5);
        vm.RefreshAtAnchorBlue(2.5);
        row.GreenAnchorValue.Should().Be(30.0,
            "green anchor at 2.5 reads chart YValues[0] = 30");
        row.BlueLatestValue.Should().Be(30.0,
            "blue anchor at 2.5 reads chart YValues[0] = 30");
        row.DeltaValue.Should().Be(0.0,
            "Δ = 30 - 30 = 0 (anchor and blue anchor at same X)");
    }

    [Fact]
    public void SetBlueLinesVisible_False_ZerosStrokeThickness()
    {
        var vm = NewVm(out var registry, out _);
        // v3.62.0: SeedWatchedRow internally calls SeedChart (data overload)
        // which registers the Plot via RegisterPlot. Do NOT call the
        // placeholder SeedChart first — that would create a second series
        // whose Plot is not the one UpdateAllBlueLines adds the VerticalLine to.
        var frames = new List<ReplayFrame>
        {
            new ReplayFrame(2.5, 0x100, 8, new byte[] { 30, 0, 0, 0, 0, 0, 0, 0 }, FrameFlags.None),
        };
        var sig = new Signal(Name: "Speed", StartBit: 0, Length: 8, Order: ByteOrder.LittleEndian, ValueType: ValueType.Unsigned, Factor: 1.0, Offset: 0.0, Min: 0, Max: 0, Unit: "kmh", Receivers: Array.Empty<string>());
        SeedWatchedRow(vm, registry, sig, frames);
        vm.RefreshAtAnchorBlue(2.5);
        var chart = vm.ChartViewModel.Series.First();
        var plot = chart.Plot!;
        var blueBefore = plot.GetPlottables()
            .OfType<ScottPlot.Plottables.VerticalLine>()
            .First(vl => vl.LineColor == Colors.Blue);
        blueBefore.LineWidth.Should().Be(2.0f);

        vm.SetBlueLinesVisible(false);

        var blueAfter = plot.GetPlottables()
            .OfType<ScottPlot.Plottables.VerticalLine>()
            .First(vl => vl.LineColor == Colors.Blue);
        // v3.62.0: soft-hide sets LineWidth = 0.01f (near-zero) and
        // IsVisible = false, not exactly 0.0.
        blueAfter.LineWidth.Should().BeLessThan(0.1f,
            "soft-hide zeros stroke thickness; anchor X preserved");
        blueAfter.X.Should().Be(2.5, "anchor X survives hide round-trip");
    }

    [Fact]
    public void DeltaValue_Is_BlueMinusGreen()
    {
        var vm = NewVm(out var registry, out _);
        // v3.62.0: let SeedWatchedRow create + register the Plot via its
        // internal SeedChart call. Avoid the placeholder SeedChart here.
        var frames = new List<ReplayFrame>
        {
            new ReplayFrame(2.5, 0x100, 8, new byte[] { 30, 0, 0, 0, 0, 0, 0, 0 }, FrameFlags.None),
        };
        var sig = new Signal(Name: "Speed", StartBit: 0, Length: 8, Order: ByteOrder.LittleEndian, ValueType: ValueType.Unsigned, Factor: 1.0, Offset: 0.0, Min: 0, Max: 0, Unit: "kmh", Receivers: Array.Empty<string>());
        SeedWatchedRow(vm, registry, sig, frames);

        // Both anchors at same X → Delta = 0
        vm.RefreshAtAnchor(2.5);
        vm.RefreshAtAnchorBlue(2.5);

        var row = vm.WatchedSignals.First(w => !w.IsPlaceholder);
        row.GreenAnchorValue.Should().Be(30.0);
        row.BlueLatestValue.Should().Be(30.0);
        row.DeltaValue.Should().Be(0.0, "Delta = BlueLatest - GreenAnchor");
    }

    // === 换 trace 后锚线唤不回来 ===
    //
    // 用户流程：加载 trace1 → 勾信号出图 → 在图上放绿锚线 → 关掉 trace1
    // （源清空）→ 打开 trace2 → 重新勾信号出图 → 绿锚线唤不起来。
    //
    // 两个独立缺陷叠在一起：
    //   1) 锚线只在 RefreshAtAnchor 里画。新图登记（RegisterPlot）时即使锚点
    //      仍激活也不会补线 → 新图上永远没有线。
    //   2) 源清空后锚点时间戳仍留着，IsGreenLineAnchorActive 还是 true，
    //      于是 View 的「数据区首次建锚点」分支被跳过 → 点也点不出来。

    [Fact]
    public void RegisterPlot_WhileGreenAnchorActive_PaintsGreenLineOnNewPlot()
    {
        var vm = NewVm(out _, out _);
        SeedChart(vm, ("0x100.SigA", Colors.Red));
        vm.RefreshAtAnchor(5.2);
        vm.IsGreenLineAnchorActive.Should().BeTrue();

        // 新图：等价于换 trace 后重新勾一个信号，View 在 OnChartPlotLoaded 里登记。
        var freshPlot = new Plot();
        vm.RegisterPlot("src-2.Msg|0x200.SigB", freshPlot);

        var greenLines = freshPlot.GetPlottables()
            .OfType<ScottPlot.Plottables.VerticalLine>()
            .Where(vl => vl.LineColor == Colors.Green)
            .ToList();
        greenLines.Should().ContainSingle(
            "锚点是窗口级状态；新图登记时必须立刻补上当前锚线，否则用户看到「锚还在、新图上没线」");
        greenLines[0].X.Should().Be(5.2);
    }

    [Fact]
    public void RegisterPlot_WhileBlueAnchorActive_PaintsBlueLineOnNewPlot()
    {
        var vm = NewVm(out _, out _);
        SeedChart(vm, ("0x100.SigA", Colors.Red));
        vm.RefreshAtAnchorBlue(7.5);

        var freshPlot = new Plot();
        vm.RegisterPlot("src-2.Msg|0x200.SigB", freshPlot);

        var blueLines = freshPlot.GetPlottables()
            .OfType<ScottPlot.Plottables.VerticalLine>()
            .Where(vl => vl.LineColor == Colors.Blue)
            .ToList();
        blueLines.Should().ContainSingle("蓝锚同样必须补到新图上");
        blueLines[0].X.Should().Be(7.5);
    }

    [Fact]
    public void RegisterPlot_NoAnchorActive_AddsNoVerticalLines()
    {
        var vm = NewVm(out _, out _);
        SeedChart(vm, ("0x100.SigA", Colors.Red));

        var freshPlot = new Plot();
        vm.RegisterPlot("src-2.Msg|0x200.SigB", freshPlot);

        freshPlot.GetPlottables().OfType<ScottPlot.Plottables.VerticalLine>()
            .Should().BeEmpty("没有锚点时不得凭空画线");
    }

    [Fact]
    public void RegisterPlot_CalledTwiceForSameKey_KeepsExactlyOneGreenLine()
    {
        // View 的 Loaded 在 AvalonDock Float/DockAll 时会重复触发，RegisterPlot
        // 因此可能对同一个 key 调多次。补画必须幂等，否则每浮一次就多一条线。
        var vm = NewVm(out _, out _);
        SeedChart(vm, ("0x100.SigA", Colors.Red));
        vm.RefreshAtAnchor(5.2);

        var plot = new Plot();
        vm.RegisterPlot("src-2.Msg|0x200.SigB", plot);
        vm.RegisterPlot("src-2.Msg|0x200.SigB", plot);

        plot.GetPlottables().OfType<ScottPlot.Plottables.VerticalLine>()
            .Where(vl => vl.LineColor == Colors.Green)
            .Should().ContainSingle("重复登记（AvalonDock 浮窗/停靠会重放 Loaded）不得堆叠锚线");
    }

    [Fact]
    public void PopulatePlot_DoesNotLetStaleAnchorStretchXAxis()
    {
        // ScottPlot 的 Axes.AutoScale() 会把 VerticalLine 的 X 也算进去（实测：
        // 数据 0..3 + 锚线 350 → X 变成 -17.5..367.5）。锚点是窗口级状态、跨 trace
        // 保留，所以换 trace 后旧锚点会把新图 X 轴拉爆、真实数据压成左边一条。
        // PopulatePlot 的初始适配必须只按数据类 plottable 缩放。
        var vm = NewVm(out _, out _);
        SeedChart(vm, ("0x100.SigA", Colors.Red));
        // 上一个 trace 的锚点还留在 350s。
        vm.RefreshAtAnchor(350.0);

        var plot = new Plot();
        var signal = new Signal(
            Name: "SigB", StartBit: 0, Length: 8,
            Order: ByteOrder.LittleEndian, ValueType: ValueType.Unsigned,
            Factor: 1, Offset: 0, Min: 0, Max: 255, Unit: "",
            Receivers: Array.Empty<string>());
        var series = new TraceChartSeries(
            SignalKey: "0x200.SigB",
            DisplayName: "src-2.0x200.SigB",
            Unit: "",
            Color: Colors.Blue,
            Plot: plot,
            XValues: new List<double> { 0.0, 1.0, 2.0, 3.0 },
            YValues: new List<double> { 1.0, 2.0, 3.0, 4.0 },
            MinValue: 1, MaxValue: 4,
            IsFocused: false, IsCollapsed: false,
            SourceId: "src-2",
            Source: new TraceSource("src-2", "src-2", "/tmp/b.asc", Colors.Blue, new LineStyle()),
            Signal: signal,
            MessageName: "Msg",
            ProgressiveSource: new ProgressiveScatterSource());
        vm.RegisterPlot(series.EffectiveKey, plot);

        vm.PopulatePlot(plot, series).Should().BeTrue();

        plot.Axes.Bottom.Max.Should().BeLessThan(50,
            "X 轴适配只能看数据（0..3），不能被 350s 的旧锚线拉到 367");
    }

    [Fact]
    public void ApplyCompletionFit_DoesNotLetStaleAnchorStretchXAxis()
    {
        // 渐进填充完成时走的是 TraceViewerView.ApplyCompletionFit，不是 PopulatePlot。
        // 那里若用裸 Axes.AutoScale()，锚线同样参与 → 填充一完成 X 就被拉爆，
        // PopulatePlot 的修复等于白做（测试绿、实机坏）。
        var plot = new Plot();
        plot.Add.Scatter(new double[] { 0, 1, 2, 3 }, new double[] { 1, 2, 3, 4 });
        plot.Add.VerticalLine(350, 2f, Colors.Green, LinePattern.Solid);

        TraceViewerView.ApplyCompletionFit(plot, 1, 4, fitX: true);

        plot.Axes.Bottom.Max.Should().BeLessThan(50,
            "填充完成的 X 拟合同样只能看数据，不能把 350s 锚线算进去");
        plot.Axes.Left.Min.Should().Be(1).And.Subject.As<double>().Should().BeApproximately(1, 1e-9);
    }

    [Fact]
    public void SetMaster_ToAnotherLiveSource_ClearsAnchors()
    {
        // 多源残留路径：trace1(650s) + trace2(3s) 都在，锚点在 350s，trace1 是 master。
        // 用户把 master 切到 trace2 后时间轴归属变了，锚点 350s 落在新轴之外——
        // 线看不见，且 IsGreenLineAnchorActive 仍为 true 让 View 的「数据区建锚点」
        // 分支被跳过，用户点图也唤不出来（与单源清空同型）。
        var vm = NewVm(out var registry, out _);
        var svcA = Substitute.For<ITraceViewerService>();
        var svcB = Substitute.For<ITraceViewerService>();
        svcA.TotalDuration.Returns(650.0);
        svcB.TotalDuration.Returns(3.0);
        registry.Sources.Returns(new List<TraceSource>
        {
            new("src-1", "src-1", "/tmp/a.asc", Colors.Blue, new LineStyle()),
            new("src-2", "src-2", "/tmp/b.asc", Colors.Orange, new LineStyle()),
        });
        registry.GetService("src-1").Returns(svcA);
        registry.GetService("src-2").Returns(svcB);
        registry.SourcesChanged += Raise.Event<Action>();
        vm.MasterSourceId.Should().Be("src-1");

        vm.RefreshAtAnchor(350.0);
        vm.RefreshAtAnchorBlue(300.0);

        vm.SetMaster("src-2");

        vm.IsGreenLineAnchorActive.Should().BeFalse(
            "master 换到 3s 的 trace 后，350s 的锚点落在时间轴之外，留着就是不可见的死锚点");
        vm.IsBlueLineAnchorActive.Should().BeFalse();
    }

    [Fact]
    public void OnSourcesChanged_MasterSourceUnloaded_OtherStillLive_ClearsAnchors()
    {
        // 同一条多源路径的另一个入口：删掉 master（trace1）而 trace2 还在。
        var vm = NewVm(out var registry, out _);
        var svcA = Substitute.For<ITraceViewerService>();
        var svcB = Substitute.For<ITraceViewerService>();
        svcA.TotalDuration.Returns(650.0);
        svcB.TotalDuration.Returns(3.0);
        registry.Sources.Returns(new List<TraceSource>
        {
            new("src-1", "src-1", "/tmp/a.asc", Colors.Blue, new LineStyle()),
            new("src-2", "src-2", "/tmp/b.asc", Colors.Orange, new LineStyle()),
        });
        registry.GetService("src-1").Returns(svcA);
        registry.GetService("src-2").Returns(svcB);
        registry.SourcesChanged += Raise.Event<Action>();
        vm.RefreshAtAnchor(350.0);

        // 卸载 master，trace2 还在 → master 自动升为 trace2（3s 时间轴）。
        registry.Sources.Returns(new List<TraceSource>
        {
            new("src-2", "src-2", "/tmp/b.asc", Colors.Orange, new LineStyle()),
        });
        registry.SourcesChanged += Raise.Event<Action>();

        vm.MasterSourceId.Should().Be("src-2");
        vm.IsGreenLineAnchorActive.Should().BeFalse(
            "master 换了人、时间轴从 650s 变 3s，旧锚点已无意义");
    }

    [Fact]
    public async Task UnregisterPlot_CancelsPendingFill()
    {
        // 卸载源时只删 _activePlots 不取消填充：后台仍会把已卸载 trace 的全部帧
        // 解码完，并持续 Refresh 已脱离的 WpfPlot（大 trace 关源后有可见 CPU 开销）。
        // 判据必须落在「后台真的停了」而不是「字典项没了」——只查字典的话，
        // 不调 _fillEngine.Cancel 也能绿。
        var vm = NewVm(out _, out _);
        var key = "src-1.Msg|0x100.SigA";
        vm.RegisterPlot(key, new Plot());

        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.FillEngineForTest.BetweenBatchesForTest = () => gate.Task;
        // 测试环境没有 Application.Current；不替换 Dispatch 的话 FillLoop 会因
        // DispatchAsync 抛 NRE 提前死掉——那样「后台停了」与 Cancel 无关，测试假绿。
        vm.FillEngineForTest.DispatchForTest = a => { a(); return Task.CompletedTask; };

        var frames = Enumerable.Range(0, 8)
            .Select(i => new ReplayFrame(i * 0.01, 0x100, 8,
                new byte[] { (byte)i, 0, 0, 0, 0, 0, 0, 0 }, FrameFlags.None))
            .ToList();
        var progSource = new ProgressiveScatterSource();
        vm.FillEngineForTest.BatchSize = 2;
        vm.StartFillForTest(key, new FillRequest(
            SignalKey: key,
            Frames: frames,
            Signal: new Signal("SigA", 0, 8, ByteOrder.LittleEndian, ValueType.Unsigned,
                1, 0, 0, 255, "", Array.Empty<string>()),
            Source: progSource,
            GapThreshold: 0.01));

        // 让第一批跑完，停在 batch 间的闸门上。
        await Task.Delay(200);
        var filledAtUnregister = progSource.Count;

        vm.UnregisterPlot(key);
        gate.TrySetResult(true);   // 放行闸门：若取消生效，循环不会继续推进
        await Task.Delay(300);

        vm.TryGetActiveFillRequest(key, out _).Should().BeFalse(
            "注销 Plot 必须同时取消填充，否则后台继续解码已卸载的 trace");
        progSource.IsCompleted.Should().BeFalse(
            "被取消的填充不得标记完成（MarkCompleted 会让 View 认为数据齐全并拟合轴）");
        progSource.Count.Should().Be(filledAtUnregister,
            "注销后后台不得再往已脱离的 ProgressiveSource 里追加点");
    }

    [Fact]
    public void OnSourcesChanged_LastSourceUnloaded_ClearsBothAnchors()
    {
        var vm = NewVm(out var registry, out _);
        registry.Sources.Returns(new List<TraceSource>
        {
            new("src-1", "src-1", "/tmp/a.asc", Colors.Blue, new LineStyle()),
        });
        registry.SourcesChanged += Raise.Event<Action>();
        vm.RefreshAtAnchor(5.2);
        vm.RefreshAtAnchorBlue(7.5);

        // 关掉 trace1：源清空。
        registry.Sources.Returns(new List<TraceSource>());
        registry.SourcesChanged += Raise.Event<Action>();

        vm.IsGreenLineAnchorActive.Should().BeFalse(
            "锚点时间戳属于 master 的时间轴；最后一个源卸载后它指向一段不存在的 trace。"
            + "留着会让 View 的「数据区首次建锚点」分支被跳过，用户怎么点都唤不出锚线");
        vm.IsBlueLineAnchorActive.Should().BeFalse();
    }

    [Fact]
    public void OnSourcesChanged_UnloadedSource_UnregistersItsPlots()
    {
        var vm = NewVm(out var registry, out _);
        registry.Sources.Returns(new List<TraceSource>
        {
            new("src-1", "src-1", "/tmp/a.asc", Colors.Blue, new LineStyle()),
        });
        registry.SourcesChanged += Raise.Event<Action>();
        vm.RegisterPlot("src-1.Msg|0x100.SigA", new Plot());
        vm.TryGetPlot("src-1.Msg|0x100.SigA", out _).Should().BeTrue();

        registry.Sources.Returns(new List<TraceSource>());
        registry.SourcesChanged += Raise.Event<Action>();

        vm.TryGetPlot("src-1.Msg|0x100.SigA", out _).Should().BeFalse(
            "源卸载后它的 Plot 必须注销：留在 _activePlots 里会被锚线刷新反复触碰，"
            + "并钉住已关闭窗口的 WpfPlot");
    }

    [Fact]
    public void Anchors_On_MultiChannel_Rows_Never_Mix_Frames_Across_Channels()
    {
        var signal = new Signal(
            Name: "Speed", StartBit: 0, Length: 8,
            Order: ByteOrder.LittleEndian, ValueType: ValueType.Unsigned,
            Factor: 1.0, Offset: 0.0, Min: 0, Max: 255, Unit: "kmh",
            Receivers: Array.Empty<string>());
        var frames = new List<ReplayFrame>
        {
            new(1.0, 0x100, 1, new byte[] { 10 }, FrameFlags.None, Channel: 0x51),
            new(2.0, 0x100, 1, new byte[] { 11 }, FrameFlags.None, Channel: 0x51),
            new(1.0, 0x100, 1, new byte[] { 20 }, FrameFlags.None, Channel: 0x52),
        };
        var vm = NewVm(out var registry, out _);
        registry.Sources.Returns(new List<TraceSource>
        {
            new("src-A", "src-A", "/tmp/a.asc", Colors.Blue, new LineStyle()),
        });
        vm.MasterSourceId = "src-A";
        registry.GetFrames("src-A").Returns(frames);

        var row51 = new WatchedSignalRow(
            "0x100", "Msg", "Speed", "kmh", "src-A",
            channelId: new ChannelId(0x51)) { Signal = signal };
        var row52 = new WatchedSignalRow(
            "0x100", "Msg", "Speed", "kmh", "src-A",
            channelId: new ChannelId(0x52)) { Signal = signal };
        vm.WatchedSignals.Add(row51);
        vm.WatchedSignals.Add(row52);

        var plot51 = new Plot();
        var plot52 = new Plot();
        var series51 = new TraceChartSeries(
            SignalKey: "0x100.Speed",
            DisplayName: "src-A.Msg.0x100.Speed (ch81)",
            Unit: "kmh",
            Color: Colors.Red,
            Plot: plot51,
            XValues: new List<double> { 1.0, 2.0 },
            YValues: new List<double> { 10.0, 11.0 },
            MinValue: 10, MaxValue: 11,
            IsFocused: false, IsCollapsed: false,
            SourceId: "src-A", MessageName: "Msg", Channel: new ChannelId(0x51));
        var series52 = new TraceChartSeries(
            SignalKey: "0x100.Speed",
            DisplayName: "src-A.Msg.0x100.Speed (ch82)",
            Unit: "kmh",
            Color: Colors.Blue,
            Plot: plot52,
            XValues: new List<double> { 1.0 },
            YValues: new List<double> { 20.0 },
            MinValue: 20, MaxValue: 20,
            IsFocused: false, IsCollapsed: false,
            SourceId: "src-A", MessageName: "Msg", Channel: new ChannelId(0x52));
        vm.ChartViewModel.AddSeries(series51);
        vm.ChartViewModel.AddSeries(series52);
        vm.RegisterPlot(series51.EffectiveKey, plot51);
        vm.RegisterPlot(series52.EffectiveKey, plot52);

        vm.RefreshAtAnchor(2.0);
        vm.RefreshAtAnchorBlue(2.0);

        row51.GreenAnchorValue.Should().Be(11.0);
        row51.FrameCount.Should().Be(2);
        row52.GreenAnchorValue.Should().Be(20.0);
        row52.FrameCount.Should().Be(1);
        row51.BlueLatestValue.Should().Be(11.0);
        row52.BlueLatestValue.Should().Be(20.0);

        var green52 = plot52.GetPlottables()
            .OfType<ScottPlot.Plottables.VerticalLine>()
            .Single(vl => vl.LineColor == Colors.Green);
        green52.LabelText.Should().Contain("20",
            "按 series 的 EffectiveKey 找行时必须同时匹配通道，不能落到 ch81 的行上");
    }
}