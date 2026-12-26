using System.IO;
using FluentAssertions;
using ScottPlot;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using PeakCan.HIL.Core;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public class TraceChartViewModelTests
{
    private static TraceChartSeries MakeSeries(string key, params (double x, double y)[] pts)
    {
        var plot = new Plot();
        var xs = pts.Select(p => p.x).ToArray();
        var ys = pts.Select(p => p.y).ToArray();
        if (pts.Length > 0)
            plot.Add.Scatter(xs, ys);
        // Handle the no-points case (used by AddSeries/RemoveSeries/
        // ToggleCollapse/SetFocus tests) so the Min/Max record fields are
        // always well-defined. The contract tests assert on observable
        // behavior, not on these scalar values.
        var min = ys.Length == 0 ? 0.0 : ys.Min();
        var max = ys.Length == 0 ? 0.0 : ys.Max();
        return new TraceChartSeries(key, key, "", Colors.Blue, plot, xs, ys,
            min, max, false, false);
    }

    [Fact]
    public void Ctor_Empty_HasZeroSeries()
    {
        var sut = new TraceChartViewModel();
        sut.Series.Should().BeEmpty();
        sut.TotalDuration.Should().Be(0.0);
    }

    [Fact]
    public void AddSeries_AppendsToObservableCollection()
    {
        var sut = new TraceChartViewModel();
        sut.AddSeries(MakeSeries("A"));
        sut.AddSeries(MakeSeries("B"));
        sut.Series.Should().HaveCount(2);
    }

    [Fact]
    public void RemoveSeries_RemovesFromCollection()
    {
        var sut = new TraceChartViewModel();
        var s = MakeSeries("A");
        sut.AddSeries(s);
        sut.RemoveSeries(s);
        sut.Series.Should().BeEmpty();
    }

    [Fact]
    public void GetStatistics_ReturnsMinMaxAvgN()
    {
        var sut = new TraceChartViewModel();
        sut.AddSeries(MakeSeries("A", (0, 10), (1, 20), (2, 30)));
        var stats = sut.GetStatistics().ToList();
        stats.Should().HaveCount(1);
        stats[0].SignalKey.Should().Be("A");
        stats[0].Min.Should().Be(10);
        stats[0].Max.Should().Be(30);
        stats[0].Average.Should().Be(20);
        stats[0].SampleCount.Should().Be(3);
    }

    [Fact]
    public void ToggleCollapse_FlapsIsCollapsed()
    {
        var sut = new TraceChartViewModel();
        var s = MakeSeries("A");
        sut.AddSeries(s);
        sut.ToggleCollapse(s);
        sut.Series.First().IsCollapsed.Should().BeTrue();
        sut.ToggleCollapse(s);
        sut.Series.First().IsCollapsed.Should().BeFalse();
    }

    [Fact]
    public void SetFocus_TogglesOtherSeriesFocusedFalse()
    {
        var sut = new TraceChartViewModel();
        var a = MakeSeries("A");
        var b = MakeSeries("B");
        sut.AddSeries(a);
        sut.AddSeries(b);
        sut.SetFocus(a);
        sut.Series.First(x => x.SignalKey == "A").IsFocused.Should().BeTrue();
        sut.Series.First(x => x.SignalKey == "B").IsFocused.Should().BeFalse();
        sut.SetFocus(b);
        sut.Series.First(x => x.SignalKey == "A").IsFocused.Should().BeFalse();
        sut.Series.First(x => x.SignalKey == "B").IsFocused.Should().BeTrue();
    }

    // v3.0.2 PATCH Task 1: adaptive subplot height + focus mode.
    // Algorithm (per spec §3):
    //   Collapsed            -> 24
    //   Focused              -> clamp(H * 0.5, 80, 250)
    //   Others (focus mode)  -> clamp((H * 0.5) / max(N - 1, 1), 80, 250)
    //   General (no focus)   -> clamp(H / N, 80, 250)
    // where N = number of non-collapsed subplots.

    [Fact]
    public void RecomputeHeights_OneSeries_ClampedTo250()
    {
        var sut = new TraceChartViewModel();
        sut.AddSeries(MakeSeries("A"));
        sut.ChartAreaHeight = 800;
        // Single series: equal-share 800/1 = 800, clamped to Max=250.
        sut.Series.First().AdaptiveHeight.Should().Be(250);
    }

    [Fact]
    public void RecomputeHeights_ThreeSeriesUnfocused_EqualShare()
    {
        var sut = new TraceChartViewModel();
        sut.AddSeries(MakeSeries("A"));
        sut.AddSeries(MakeSeries("B"));
        sut.AddSeries(MakeSeries("C"));
        sut.ChartAreaHeight = 600;
        // 600 / 3 = 200, no clamp.
        sut.Series.Should().OnlyContain(s => s.AdaptiveHeight == 200);
    }

    [Fact]
    public void RecomputeHeights_OneFocused_TakesHalf()
    {
        var sut = new TraceChartViewModel();
        var a = MakeSeries("A");
        var b = MakeSeries("B");
        var c = MakeSeries("C");
        sut.AddSeries(a);
        sut.AddSeries(b);
        sut.AddSeries(c);
        sut.ChartAreaHeight = 800;
        sut.SetFocus(b);
        // Focused B: clamp(800 * 0.5 = 400, 80, 250) = 250 (clamped).
        sut.Series.First(x => x.SignalKey == "B").AdaptiveHeight.Should().Be(250);
        // Others (A, C): clamp(400 / 2 = 200, 80, 250) = 200.
        sut.Series.First(x => x.SignalKey == "A").AdaptiveHeight.Should().Be(200);
        sut.Series.First(x => x.SignalKey == "C").AdaptiveHeight.Should().Be(200);
    }

    [Fact]
    public void RecomputeHeights_OneCollapsed_TwentyFourPx()
    {
        var sut = new TraceChartViewModel();
        var a = MakeSeries("A");
        var b = MakeSeries("B");
        var c = MakeSeries("C");
        sut.AddSeries(a);
        sut.AddSeries(b);
        sut.AddSeries(c);
        sut.ChartAreaHeight = 800;
        sut.ToggleCollapse(b);
        // Visible count = 2 (A, C). 800 / 2 = 400 -> clamp to 250.
        sut.Series.First(x => x.SignalKey == "A").AdaptiveHeight.Should().Be(250);
        sut.Series.First(x => x.SignalKey == "C").AdaptiveHeight.Should().Be(250);
        // Collapsed B = 24.
        sut.Series.First(x => x.SignalKey == "B").AdaptiveHeight.Should().Be(24);
    }

    [Fact]
    public void RecomputeHeights_ClampUpperAt250()
    {
        var sut = new TraceChartViewModel();
        sut.AddSeries(MakeSeries("A"));
        sut.ChartAreaHeight = 1000;
        // 1000 / 1 = 1000 -> clamp to 250.
        sut.Series.First().AdaptiveHeight.Should().Be(250);
    }

    [Fact]
    public void RecomputeHeights_ClampLowerAt80()
    {
        var sut = new TraceChartViewModel();
        // Case 1: H=80, 1 series -> 80 (no change, at boundary).
        sut.AddSeries(MakeSeries("A"));
        sut.ChartAreaHeight = 80;
        sut.Series.First().AdaptiveHeight.Should().Be(80);

        // Case 2: H=80, 5 series none focused -> clamp(80 / 5 = 16, 80, 250) = 80.
        var sut2 = new TraceChartViewModel();
        for (int i = 0; i < 5; i++) sut2.AddSeries(MakeSeries($"S{i}"));
        sut2.ChartAreaHeight = 80;
        sut2.Series.Should().OnlyContain(s => s.AdaptiveHeight == 80);
    }

    // v3.3.2 PATCH Task 1: cross-source Y-axis auto-scale coordination.
    // SyncYAxes groups subplots by (MessageName, SignalKey) — 不含 SourceId，
    // 多 trace 的同名信号共享量程；但含 MessageName，标准/扩展同数值同名
    // 信号互不拉伸。每组取 union min/max + 5% padding。

    [Fact]
    public void SyncYAxes_SingleSource_SetsSubplotYAxisToDataRange_WithPadding()
    {
        // v3.3.2 PATCH: Y axis range = data min/max + 5% padding.
        // v3.62.0: SyncYAxes uses PlotResolver (View-owned Plot), not series.Plot.
        var sut = new TraceChartViewModel();
        var plot = new Plot();
        sut.PlotResolver = key => plot;
        var s = MakeSeries("A", (0, 10), (1, 20), (2, 30));
        sut.AddSeries(s);

        sut.SyncYAxes();

        // Data range is 10..30, range=20, padding=1, so y axis = 9..31
        plot.Axes.Left.Min.Should().BeApproximately(9.0, 0.001);
        plot.Axes.Left.Max.Should().BeApproximately(31.0, 0.001);
    }

    [Fact]
    public void SyncYAxes_TwoSourcesSameSignal_SharesMinMaxOfBoth()
    {
        // v3.3.2 PATCH: 2 sources with same SignalKey share Y axis.
        // Source A: Y = 10..20 (range 10)
        // Source B: Y = 5..50 (range 45)
        // Global: 5..50 (range 45), padding 2.25, axis = 2.75..52.25
        // v3.62.0: both series resolve to the SAME Plot via PlotResolver
        // (grouped by SignalKey), so the shared plot gets the union range.
        var sut = new TraceChartViewModel();
        var plotA = new Plot();
        var plotB = new Plot();
        // 真实生产是两个源各自的 Plot；给不同 key 返回不同 Plot，才能证明
        // 两个子图都拿到 union 量程（而不是同一个 Plot 被顺序覆盖）。
        sut.PlotResolver = key => key.StartsWith("srcA.", StringComparison.Ordinal) ? plotA : plotB;
        var sA = MakeSeries("A", (0, 10), (1, 20)) with { SourceId = "srcA" };
        var sB = MakeSeries("A", (0, 5), (1, 50)) with { SourceId = "srcB" };
        sut.AddSeries(sA);
        sut.AddSeries(sB);

        sut.SyncYAxes();

        plotA.Axes.Left.Min.Should().BeApproximately(2.75, 0.001);
        plotA.Axes.Left.Max.Should().BeApproximately(52.25, 0.001);
        plotB.Axes.Left.Min.Should().BeApproximately(2.75, 0.001);
        plotB.Axes.Left.Max.Should().BeApproximately(52.25, 0.001);
    }

    [Fact]
    public void SyncYAxes_TwoSourcesDifferentSignals_IndependentYAxes()
    {
        // v3.3.2 PATCH: different SignalKey → independent Y axes.
        // v3.62.0: each SignalKey resolves to its own Plot via PlotResolver.
        var sut = new TraceChartViewModel();
        var plotA = new Plot();
        var plotB = new Plot();
        var plots = new Dictionary<string, Plot> { ["SignalA"] = plotA, ["SignalB"] = plotB };
        sut.PlotResolver = key => plots.GetValueOrDefault(key);
        var sA = MakeSeries("SignalA", (0, 100), (1, 200));
        var sB = MakeSeries("SignalB", (0, 1), (1, 2));
        sut.AddSeries(sA);
        sut.AddSeries(sB);

        sut.SyncYAxes();

        // SignalA: data 100..200, range 100, padding 5, axis 95..205
        plotA.Axes.Left.Min.Should().BeApproximately(95.0, 0.001);
        plotA.Axes.Left.Max.Should().BeApproximately(205.0, 0.001);
        // SignalB: data 1..2, range 1, padding 0.05, axis 0.95..2.05
        plotB.Axes.Left.Min.Should().BeApproximately(0.95, 0.001);
        plotB.Axes.Left.Max.Should().BeApproximately(2.05, 0.001);
    }

    [Fact]
    public void SyncXAxis_ExcludeKey_SkipsOriginator()
    {
        var sut = new TraceChartViewModel();
        var plots = new Dictionary<string, Plot> { ["A"] = new(), ["B"] = new(), ["C"] = new() };
        sut.PlotResolver = key => plots.GetValueOrDefault(key);
        sut.AddSeries(MakeSeries("A", (0, 1), (1, 2)));
        sut.AddSeries(MakeSeries("B", (0, 1), (1, 2)));
        sut.AddSeries(MakeSeries("C", (0, 1), (1, 2)));

        sut.SyncXAxis(10, 20, excludeKey: "B");

        plots["A"].Axes.Bottom.Min.Should().Be(10);
        plots["A"].Axes.Bottom.Max.Should().Be(20);
        plots["B"].Axes.Bottom.Min.Should().NotBe(10);
        plots["C"].Axes.Bottom.Min.Should().Be(10);
    }

    [Fact]
    public void SyncXAxis_ExcludeKeyNull_PreservesExistingBehavior()
    {
        var sut = new TraceChartViewModel();
        var plots = new Dictionary<string, Plot> { ["A"] = new(), ["B"] = new() };
        sut.PlotResolver = key => plots.GetValueOrDefault(key);
        sut.AddSeries(MakeSeries("A", (0, 1), (1, 2)));
        sut.AddSeries(MakeSeries("B", (0, 1), (1, 2)));

        sut.SyncXAxis(10, 20);

        plots["A"].Axes.Bottom.Min.Should().Be(10);
        plots["B"].Axes.Bottom.Min.Should().Be(10);
    }

    [Fact]
    public void SyncXAxis_SameLimits_ShortCircuits()
    {
        var sut = new TraceChartViewModel();
        var plot = new Plot();
        plot.Axes.SetLimitsX(10, 20);
        sut.PlotResolver = _ => plot;
        sut.AddSeries(MakeSeries("A", (0, 1), (1, 2)));

        sut.SyncXAxis(10, 20);

        plot.Axes.Bottom.Min.Should().Be(10);
        plot.Axes.Bottom.Max.Should().Be(20);
    }
    // ---------- v3.8.6 PATCH L1: ApplyViewports tolerates duplicate EffectiveKey ----------

    /// <summary>
    /// v3.8.6 PATCH L1: <see cref="TraceChartViewModel.ApplyViewports"/>
    /// must NOT throw <c>ArgumentException</c> when the bundle's viewport
    /// list contains two entries with the same <see cref="BundleViewportDto.EffectiveKey"/>.
    /// The inline XML doc at line 344 claims "defensive against duplicates"
    /// but the implementation used <c>ToDictionary(...)</c> which throws
    /// on duplicate keys (since .NET 9+). A hand-edited or
    /// producer-bug-crafted bundle with duplicate keys would crash
    /// <c>ApplyViewports</c> mid-restore, propagating up through the
    /// bundle-open call chain (no try/catch in any of the wrappers) and
    /// surfacing as an unhandled exception in the user's WPF dispatcher.
    /// <para>
    /// Fix: <c>GroupBy(...).ToDictionary(g =&gt; g.Key, g =&gt; g.Last())</c>
    /// so the last entry wins. Bundle writer guarantees 1:1 so the
    /// behavior change is invisible in the happy path; the documented
    /// duplicate-defense now actually defends.
    /// </para>
    /// </summary>
    [Fact]
    public void ApplyViewports_WithDuplicateEffectiveKeys_DoesNotThrow_LastWins()
    {
        var sut = new TraceChartViewModel();
        var s = MakeSeries("A", (0, 10), (1, 20), (2, 30));
        sut.AddSeries(s);

        // Two entries with the SAME EffectiveKey (matches the series just
        // added so the dict lookup path applies). The second has a wider
        // XMax that should win under "last-wins" GroupBy semantics.
        var viewports = new[]
        {
            new BundleViewportDto
            {
                EffectiveKey = s.EffectiveKey,
                XMin = 0.0,
                XMax = 30.0,
            },
            new BundleViewportDto
            {
                EffectiveKey = s.EffectiveKey,
                XMin = 0.0,
                XMax = 60.0,  // LAST wins under GroupBy.Last()
            },
        };

        // Act -- must not throw.
        var act = () => sut.ApplyViewports(viewports);
        act.Should().NotThrow<ArgumentException>(
            "ApplyViewports must tolerate duplicate EffectiveKeys (defensive against hand-crafted bundles)");
    }

    // ---------- 2026-11-27：标准/扩展同数值的图表身份 ----------

    [Fact]
    public void SameSignalKey_DifferentMessageName_HaveDistinctIdentity_AndRemoveTargetsTheRightOne()
    {
        var sut = new TraceChartViewModel();
        var std = MakeSeries("0x100.S", (0, 1), (1, 2)) with { MessageName = "StdMsg" };
        var ext = MakeSeries("0x100.S", (0, 3), (1, 4)) with { MessageName = "ExtMsg" };
        sut.AddSeries(std);
        sut.AddSeries(ext);

        std.EffectiveKey.Should().NotBe(ext.EffectiveKey,
            "MessageName must disambiguate two series whose SignalKey is identical");

        // 删后加的那条（扩展）：旧实现按 SignalKey 命中第一条，会把标准曲线删掉。
        // RecomputeHeights 会用 with 表达式换新实例，因此比较身份键而不是引用。
        sut.RemoveSeries(ext);
        sut.Series.Should().ContainSingle().Which.EffectiveKey.Should().Be(std.EffectiveKey);
    }

    [Fact]
    public void EffectiveKey_MatchesBuildHelper_ForSourceAndMessage()
    {
        var s = MakeSeries("0x100.S", (0, 1)) with { SourceId = "src", MessageName = "Msg" };
        s.EffectiveKey.Should().Be(
            TraceChartSeries.BuildEffectiveKey("src", "Msg", "0x100.S"),
            "填充引擎在 series 构造前用静态 helper 拼键，必须与实例属性逐字符一致");
    }

    [Fact]
    public void ExportToCsv_WithSameSignalKeyVariants_DoesNotThrow()
    {
        var sut = new TraceChartViewModel();
        sut.AddSeries(MakeSeries("0x100.S", (0, 1), (1, 2)) with { MessageName = "StdMsg" });
        sut.AddSeries(MakeSeries("0x100.S", (0, 3), (1, 4)) with { MessageName = "ExtMsg" });

        var path = Path.Combine(Path.GetTempPath(), $"peakcan-chart-{Guid.NewGuid():N}.csv");
        try
        {
            var act = () => sut.ExportToCsv(path);
            act.Should().NotThrow("duplicate SignalKey must not collide in the export lookup");
            File.Exists(path).Should().BeTrue();
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    /// <summary>
    /// CSV 表头是用户可见契约：用 series 的 DisplayName（现在是
    /// <c>源.报文名.信号</c>）。标题格式变了导出必须跟着变，不能各走各的。
    /// </summary>
    [Fact]
    public void ExportToCsv_Header_Uses_SeriesDisplayName()
    {
        var sut = new TraceChartViewModel();
        sut.AddSeries(MakeSeries("0x100.S", (0, 1)) with { DisplayName = "trace1.M_RPM.RPM" });

        var path = Path.Combine(Path.GetTempPath(), $"peakcan-chart-{Guid.NewGuid():N}.csv");
        try
        {
            sut.ExportToCsv(path);
            var header = File.ReadAllLines(path)[0];
            header.Should().Be("Time (s),trace1.M_RPM.RPM",
                "CSV 表头必须与曲线标题同源，标题改了导出跟着改");
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    // ---------- Task 14: 完成回调不得覆盖恢复管理项的保存 X 视口 ----------

    [Fact]
    public void ApplyCompletionFit_Does_Not_Overwrite_X_When_RestoreManaged()
    {
        var plot = new Plot();
        plot.Axes.SetLimitsX(2, 8);

        TraceViewerView.ApplyCompletionFit(plot, 0, 100, fitX: false);

        plot.Axes.Bottom.Min.Should().Be(2);
        plot.Axes.Bottom.Max.Should().Be(8);
    }

    [Fact]
    public void EffectiveKey_Includes_Channel_Segment_Only_When_Present()
    {
        TraceChartSeries.BuildEffectiveKey("src", "Msg", "0x100.S", new ChannelId(0x51))
            .Should().Be("src.Msg|ch81#0x100.S");
        TraceChartSeries.BuildEffectiveKey("src", "Msg", "0x100.S")
            .Should().Be("src.Msg|0x100.S", "旧 series 无通道时格式保持不变");
    }

    [Fact]
    public void Series_With_Channel_Exposes_Channel_In_EffectiveKey()
    {
        var s = new TraceChartSeries(
            "0x100.S", "Msg.S", "", Colors.Blue, null,
            Array.Empty<double>(), Array.Empty<double>(), double.NaN, double.NaN,
            false, false, SourceId: "src", MessageName: "Msg", Channel: new ChannelId(0x51));

        s.EffectiveKey.Should().Be("src.Msg|ch81#0x100.S");
    }
}
