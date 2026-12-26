using OxyPlot;
using OxyPlot.Series;

namespace PeakCan.Host.App.ViewModels;

internal interface ISignalRenderTiming
{
    double LastRenderMilliseconds { get; }
}

internal interface ISignalRenderContext
{
    bool TryDrawSamples(OxyRect area, LineSeries series, IList<ScreenPoint> points);
}

internal sealed class SignalLineSeries : LineSeries
{
    private DataPoint? _lastDrawn;

    // 在线限频期间，Points 可能已经追加了下一批数据，或覆盖了末点的同刻值。
    internal bool WasDrawn(DataPoint point) => _lastDrawn is { } end &&
        (point.X < end.X || (point.X == end.X && point.Y == end.Y));

    protected override void RenderLineAndMarkers(IRenderContext rc, IList<ScreenPoint> pointsToRender)
    {
        // 仅在线视图合批绘制，导出等其他渲染器继续使用 OxyPlot 的圆点和连线。
        if (rc is ISignalRenderContext target)
        {
            _lastDrawn = Points.Count == 0 ? null : Points[^1];
            if (target.TryDrawSamples(PlotModel.PlotArea, this, pointsToRender)) return;
        }

        base.RenderLineAndMarkers(rc, pointsToRender);
    }
}
