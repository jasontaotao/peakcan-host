using System.Collections.Specialized;
using FluentAssertions;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using ScottPlot;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// Task 6 复审（阻断回归）：<c>TraceChartViewModel.RecomputeHeights()</c> 用索引器赋值
/// 更新 AdaptiveHeight，产生 <see cref="NotifyCollectionChangedAction.Replace"/> 事件，
/// OldItems 同样非空。接线必须只把 Remove/Reset 当成“删除”，否则 resize/GridSplitter/
/// AddSeries 会误退订完成回调。
/// </summary>
public class TraceViewerViewSeriesChangeTests
{
    [Fact]
    public void Replace_KeepsCompletionHandlerRegistered()
    {
        var registry = new ChartCompletionRegistry();
        var source = new ProgressiveScatterSource();
        var fired = 0;
        registry.Attach("sig", source, _ => fired++);

        var oldSeries = MakeSeries("sig");
        var resized = oldSeries with { AdaptiveHeight = 320.0 };
        var replace = new NotifyCollectionChangedEventArgs(
            NotifyCollectionChangedAction.Replace, resized, oldSeries, 0);

        TraceViewerView.ApplySeriesCollectionChange(registry, replace);

        registry.Contains("sig").Should().BeTrue("Replace 是高度更新，不是删除");
        source.MarkCompleted();
        fired.Should().Be(1, "完成回调必须仍然订阅着");
    }

    [Fact]
    public void Remove_DetachesCompletionHandler()
    {
        var registry = new ChartCompletionRegistry();
        var source = new ProgressiveScatterSource();
        var fired = 0;
        registry.Attach("sig", source, _ => fired++);

        var removed = MakeSeries("sig");
        var remove = new NotifyCollectionChangedEventArgs(
            NotifyCollectionChangedAction.Remove, removed, 0);

        TraceViewerView.ApplySeriesCollectionChange(registry, remove);

        registry.Contains("sig").Should().BeFalse();
        source.MarkCompleted();
        fired.Should().Be(0, "RemoveSeries 后 handler 必须退订");
    }

    [Fact]
    public void Reset_ClearsCompletionHandlers()
    {
        var registry = new ChartCompletionRegistry();
        var source = new ProgressiveScatterSource();
        registry.Attach("sig", source, _ => { });

        TraceViewerView.ApplySeriesCollectionChange(
            registry,
            new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));

        registry.Contains("sig").Should().BeFalse();
    }

    [Fact]
    public void Replace_PlaceholderWithBuilt_DetachesOldHandler()
    {
        // PlotSignal 用 built series 替换 placeholder 时，ProgressiveSource 换了实例：
        // 必须把 Replace 视为"删旧 + 添新"，退订旧 source 的 handler，避免新 source 还没 attach
        // 时旧 source 上的残留 handler 把轴拟合错对象。
        var registry = new ChartCompletionRegistry();
        var oldSource = new ProgressiveScatterSource();
        var fired = 0;
        registry.Attach("sig", oldSource, _ => fired++);

        var oldSeries = MakeSeries("sig") with { ProgressiveSource = oldSource };
        var newSource = new ProgressiveScatterSource();
        var built = MakeSeries("sig") with { ProgressiveSource = newSource };
        var replace = new NotifyCollectionChangedEventArgs(
            NotifyCollectionChangedAction.Replace, built, oldSeries, 0);

        TraceViewerView.ApplySeriesCollectionChange(registry, replace);

        registry.Contains("sig").Should().BeFalse(
            "ProgressiveSource 换了实例，旧 source 的 handler 必须退订");
        oldSource.MarkCompleted();
        fired.Should().Be(0, "旧 source 完成后不应再触发回调");
    }

    [Fact]
    public void Replace_LiveSourceWithDifferentSource_DetachesOldHandler()
    {
        // 活动曲线被 Replace 成另一个 source 的场景：必须 detach 旧 source。
        var registry = new ChartCompletionRegistry();
        var oldSource = new ProgressiveScatterSource();
        var fired = 0;
        registry.Attach("sig", oldSource, _ => fired++);

        var oldSeries = MakeSeries("sig") with { ProgressiveSource = oldSource };
        var newSource = new ProgressiveScatterSource();
        var newSeries = MakeSeries("sig") with { ProgressiveSource = newSource };
        var replace = new NotifyCollectionChangedEventArgs(
            NotifyCollectionChangedAction.Replace, newSeries, oldSeries, 0);

        TraceViewerView.ApplySeriesCollectionChange(registry, replace);

        registry.Contains("sig").Should().BeFalse();
        oldSource.MarkCompleted();
        fired.Should().Be(0);
    }

    [Fact]
    public void Replace_SameSourceSameKey_KeepsHandler()
    {
        // 仅高度变更：ProgressiveSource 引用不变，仍然保留订阅。
        var registry = new ChartCompletionRegistry();
        var source = new ProgressiveScatterSource();
        var fired = 0;
        registry.Attach("sig", source, _ => fired++);

        var oldSeries = MakeSeries("sig") with { ProgressiveSource = source };
        var resized = oldSeries with { AdaptiveHeight = 320.0 };
        var replace = new NotifyCollectionChangedEventArgs(
            NotifyCollectionChangedAction.Replace, resized, oldSeries, 0);

        TraceViewerView.ApplySeriesCollectionChange(registry, replace);

        registry.Contains("sig").Should().BeTrue();
        source.MarkCompleted();
        fired.Should().Be(1);
    }

    private static TraceChartSeries MakeSeries(string signalKey) => new(
        SignalKey: signalKey,
        DisplayName: signalKey,
        Unit: "",
        Color: new ScottPlot.Color(0, 120, 215),
        Plot: null,
        XValues: Array.Empty<double>(),
        YValues: Array.Empty<double>(),
        MinValue: 0.0,
        MaxValue: 1.0,
        IsFocused: false,
        IsCollapsed: false);
}
