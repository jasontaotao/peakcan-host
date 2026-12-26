using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using PeakCan.Host.App.ViewModels;
using ScottPlot.Interactivity;
using ScottPlot.Interactivity.UserActionResponses;

namespace PeakCan.Host.App.Views;

public partial class TraceViewerView
{
    private TraceOverlay? _overlay;
    private readonly ChartCompletionRegistry _overlayPending = new();
    private bool _overlayUpdateQueued;

    private void InitializeOverlay()
    {
        var responses = OverlayPlot.UserInputProcessor.UserActionResponses;
        foreach (var response in responses.OfType<DoubleClickBenchmark>().ToList())
            responses.Remove(response);
        responses.Add(new DoubleClickResponse(StandardMouseButtons.Left, (_, _) => FitOverlay()));
        var wheel = responses.OfType<MouseWheelZoom>().FirstOrDefault();
        if (wheel is not null) wheel.ZoomAxisUnderMouse = true;
    }

    private void OnOverlayModeChanged(object sender, RoutedEventArgs e)
    {
        HideTrackerTooltip();
        var active = OverlayToggle.IsChecked == true;
        ChartScroll.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        OverlayPanel.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (active)
        {
            RebuildOverlay();
            return;
        }

        ClearOverlay();
        // 叠图期间分图的刷新被抑制。切回时重画，保留各分图自己的缩放。
        if (_vm is not null)
            foreach (var series in _vm.ChartViewModel.Series)
                series.RefreshCallback?.Invoke();
    }

    private void ClearOverlay()
    {
        _overlayPending.Clear();
        _overlay = null;
        OverlayLegend.ItemsSource = null;
        OverlayStatus.Text = "";
        OverlayPlot.Plot.Clear();
    }

    private void OnOverlaySeriesChanged(NotifyCollectionChangedEventArgs e)
    {
        // 高度、聚焦与折叠都会替换记录，此时数据源未变，不能打断用户缩放。
        if (e.Action == NotifyCollectionChangedAction.Replace
            && e.OldItems?[0] is TraceChartSeries before && e.NewItems?[0] is TraceChartSeries after
            && before.EffectiveKey == after.EffectiveKey
            && ReferenceEquals(before.ProgressiveSource, after.ProgressiveSource)) return;
        QueueOverlayUpdate();
    }

    private void QueueOverlayUpdate()
    {
        if (_disposed || OverlayToggle.IsChecked != true || _overlayUpdateQueued) return;
        _overlayUpdateQueued = true;
        Dispatcher.InvokeAsync(() =>
        {
            _overlayUpdateQueued = false;
            RebuildOverlay();
        }, DispatcherPriority.Render);
    }

    private void RebuildOverlay()
    {
        if (_disposed || _vm is null || OverlayToggle.IsChecked != true) return;
        var series = _vm.ChartViewModel.Series;
        _overlayPending.Clear();
        foreach (var item in series)
        {
            if (item.IsPlotPending || item.ProgressiveSource is not { IsCompleted: false } source) continue;
            // 分图可能尚未加载，叠图独立等待解码完成。订阅后再检查，覆盖并发完成的窗口。
            _overlayPending.Attach(item.EffectiveKey, source, _ => Dispatcher.InvokeAsync(QueueOverlayUpdate));
            if (source.IsCompleted) _overlayPending.Detach(item.EffectiveKey);
        }

        var previous = _overlay;
        var zoom = previous?.ZoomedTimeRange();
        _overlay = new TraceOverlay(OverlayPlot.Plot, series, IndependentRanges.IsChecked == true);
        if (zoom is { } range && _overlay.Curves.Select(c => c.Series.ProgressiveSource)
                .Intersect(previous!.Curves.Select(c => c.Series.ProgressiveSource)).Any())
            OverlayPlot.Plot.Axes.SetLimitsX(range.Min, range.Max);
        OverlayLegend.ItemsSource = _overlay.Curves;
        OverlayStatus.Text = _overlayPending.Count > 0 ? $"正在解码 {_overlayPending.Count} 条曲线…"
            : _overlay.Curves.Count == 0 ? "请在监视列表勾选「曲线」" : "";
        RefreshOverlayAnchors();
    }

    private void OnOverlayAnchorChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TraceViewerViewModel.IsGreenLineAnchorActive)
            or nameof(TraceViewerViewModel.IsBlueLineAnchorActive)
            or nameof(TraceViewerViewModel.IsGreenLineVisible)
            or nameof(TraceViewerViewModel.IsBlueLineVisible))
            RefreshOverlayAnchors();
    }

    private void RefreshOverlayAnchors()
    {
        if (_overlay is null || _vm is null) return;
        _overlay.UpdateAnchors(_vm);
        OverlayPlot.Refresh();
    }

    private void OnOverlayScaleChanged(object sender, RoutedEventArgs e) => RebuildOverlay();

    private void OnFitOverlayClick(object sender, RoutedEventArgs e) => FitOverlay();

    private void FitOverlay()
    {
        _overlay?.Fit();
        OverlayPlot.Refresh();
    }

    private bool TryGetOverlayAnchor(double x, out double seconds)
    {
        seconds = double.NaN;
        if (_overlay is null) return false;
        var best = double.PositiveInfinity;
        foreach (var curve in _overlay.Curves)
        {
            var times = curve.Series.XValues;
            var index = BinarySearchNearest(times, x);
            if (index < 0 || Math.Abs(times[index] - x) >= best) continue;
            seconds = times[index];
            best = Math.Abs(seconds - x);
        }
        return double.IsFinite(seconds);
    }
}
