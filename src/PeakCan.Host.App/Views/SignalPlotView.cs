using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OxyPlot;
using OxyPlot.Series;
using OxyPlot.Wpf;
using PeakCan.Host.App.ViewModels;
using SkiaSharp;

namespace PeakCan.Host.App.Views;

public sealed class SignalPlotView : PlotView, ISignalRenderTiming
{
    public double LastRenderMilliseconds { get; private set; }

    protected override IRenderContext CreateRenderContext() => new SignalCanvasRenderContext(Canvas);

    protected override void RenderOverride()
    {
        var start = Stopwatch.GetTimestamp();
        base.RenderOverride();
        LastRenderMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }
}

// 坐标轴、网格、图例和交互仍由 OxyPlot 负责。所有在线曲线共用一层透明位图，
// 避免每帧给每个采样点创建椭圆和两段圆弧的 WPF 几何数据。
internal sealed class SignalCanvasRenderContext(Canvas canvas) : CanvasRenderContext(canvas), ISignalRenderContext
{
    private WriteableBitmap? _bitmap;
    private Image? _layer;

    public override void CleanUp()
    {
        base.CleanUp();
        if (_layer?.Parent is not null) return;
        // 已取消全部曲线或切换到矢量绘制时，释放上一帧的位图引用。
        _layer = null;
        _bitmap = null;
    }

    public bool TryDrawSamples(OxyRect area, LineSeries series, IList<ScreenPoint> points)
    {
        if (points.Count == 0) return true;
        var scale = DpiScale;
        var width = (int)Math.Ceiling(area.Right * scale);
        var height = (int)Math.Ceiling(area.Bottom * scale);
        // x86 进程限制单层位图大小，超大画布回退到矢量绘制。
        if (width <= 0 || height <= 0 || (long)width * height > 8_388_608) return false;

        // PlotView 每次重绘先清空 Canvas，同一轮的多条曲线只清屏一次。
        var first = _layer?.Parent is null;
        if (_bitmap is null || _bitmap.PixelWidth != width || _bitmap.PixelHeight != height)
            _bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Pbgra32, null);

        _bitmap.Lock();
        try
        {
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info, _bitmap.BackBuffer, _bitmap.BackBufferStride);
            if (surface is null) return false;
            var graphics = surface.Canvas;
            if (first) graphics.Clear(SKColors.Transparent);
            graphics.Scale((float)scale);
            DrawSamples(graphics, series, points);
            graphics.Flush();
            _bitmap.AddDirtyRect(new Int32Rect(0, 0, width, height));
        }
        finally
        {
            _bitmap.Unlock();
        }

        if (first)
        {
            _layer = CreateAndAdd<Image>();
            _layer.IsHitTestVisible = false;
            _layer.Width = width / scale;
            _layer.Height = height / scale;
            _layer.Source = _bitmap;
        }
        return true;
    }

    private static void DrawSamples(SKCanvas graphics, LineSeries series, IList<ScreenPoint> points)
    {
        var color = series.ActualColor;
        using var paint = new SKPaint
        {
            Color = new SKColor(color.R, color.G, color.B, color.A),
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = (float)series.StrokeThickness,
            StrokeJoin = SKStrokeJoin.Round,
        };
        using var path = new SKPath();
        path.MoveTo((float)points[0].X, (float)points[0].Y);
        for (var i = 1; i < points.Count; i++)
            path.LineTo((float)points[i].X, (float)points[i].Y);
        graphics.DrawPath(path, paint);

        paint.Style = SKPaintStyle.Fill;
        for (var i = 0; i < points.Count; i++)
            graphics.DrawCircle((float)points[i].X, (float)points[i].Y, (float)series.MarkerSize, paint);
    }
}
