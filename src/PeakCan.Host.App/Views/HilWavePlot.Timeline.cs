using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using PeakCan.Host.App.Services.HilHistory;

namespace PeakCan.Host.App.Views;

public sealed partial class HilWavePlot
{
    public static readonly DependencyProperty DifferenceCommandProperty = DependencyProperty.Register(
        nameof(DifferenceCommand), typeof(ICommand), typeof(HilWavePlot));

    public ICommand? DifferenceCommand
    {
        get => (ICommand?)GetValue(DifferenceCommandProperty);
        set => SetValue(DifferenceCommandProperty, value);
    }

    internal Rect PlotArea { get; private set; }
    private readonly List<(Rect Rect, HilWaveStep Step, long Shift)> _markers = [];

    private void DrawLane(DrawingContext dc, HilWaveSeries series, double top, Color color,
        Func<double, double> x, Action<string, double, double, TextAlignment> label, string name)
    {
        label(name, PlotArea.Left - 8, top + 1, TextAlignment.Right);
        var ink = new SolidColorBrush(color);
        var muted = new SolidColorBrush(Color.FromArgb(26, color.R, color.G, color.B));
        var line = new Pen(ink, 1);
        var font = new Typeface("Segoe UI");
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        // 短步骤以刻度显示，选中的步骤最后画，避免被相邻标记遮住。
        foreach (var step in series.Steps)
            if (!step.Selected) Draw(step);
        if (series.Target is { } selected) Draw(selected);

        void Draw(HilWaveStep step)
        {
            var left = x(step.StartUs + series.ShiftUs);
            var right = x(step.EndUs + series.ShiftUs);
            if (right < PlotArea.Left || left > PlotArea.Right) return;
            var start = Math.Clamp(left, PlotArea.Left, PlotArea.Right - 3);
            var end = Math.Min(PlotArea.Right, Math.Max(start + 3, right));
            var box = new Rect(start, top, end - start, 18);
            _markers.Add((box, step, series.ShiftUs));
            dc.DrawRoundedRectangle(step.Selected ? ink : muted, null, box, 2, 2);
            dc.DrawLine(line, box.TopRight, box.BottomRight);
            if (box.Width < 34) return;
            var text = new FormattedText(step.Title, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                font, 11, step.Selected ? Brushes.White : ink, dpi)
            {
                MaxTextWidth = box.Width - 8,
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis
            };
            dc.DrawText(text, new Point(start + 4, top + 1));
        }
    }

    private int DifferenceAt(Point point)
    {
        if (Chart is not { } chart || !PlotArea.Contains(point)) return -1;
        var spans = chart.Result.Differences;
        var perPixel = (chart.RightUs - chart.LeftUs) / PlotArea.Width;
        var time = chart.LeftUs + (point.X - PlotArea.Left) * perPixel;
        var lo = 0;
        var hi = spans.Count;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (spans[mid].StartUs <= time) lo = mid + 1;
            else hi = mid;
        }
        if (lo == 0) return -1;
        var span = spans[lo - 1];
        return time <= Math.Max(span.EndUs, span.StartUs + 2 * perPixel) ? lo - 1 : -1;
    }

    internal bool SelectDifferenceAt(Point point)
    {
        var i = DifferenceAt(point);
        if (i < 0 || DifferenceCommand?.CanExecute(i) != true) return false;
        DifferenceCommand.Execute(i);
        return true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (SelectDifferenceAt(e.GetPosition(this))) e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var point = e.GetPosition(this);
        var i = DifferenceAt(point);
        Cursor = i >= 0 ? Cursors.Hand : null;
        if (i >= 0)
        {
            ToolTip = $"点击查看第 {i + 1} 处超差的源帧和步骤";
            return;
        }
        if (point.Y < PlotArea.Top)
        {
            for (var j = _markers.Count - 1; j >= 0; j--)
            {
                var (rect, step, shift) = _markers[j];
                if (!rect.Contains(point)) continue;
                var status = step.Step.Status == PeakCan.HIL.Core.HIL.StepStatus.Passed ? "通过" : "失败";
                ToolTip = $"{step.Title}  ·  {status}\n" +
                    $"接收帧边界 {(step.StartUs + shift) / 1000.0:0.###} 至 {(step.EndUs + shift) / 1000.0:0.###} ms" +
                    $"  ·  执行耗时 {step.Step.ElapsedMs} ms" + (step.FromFirstFrame ? "\n起点取步骤内首帧" : "") +
                    (step.StartUs == step.EndUs ? "\n起止边界为同一接收时刻" : "");
                return;
            }
        }
        ToolTip = null;
    }
}
