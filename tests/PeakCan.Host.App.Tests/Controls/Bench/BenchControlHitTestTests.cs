using System.Windows;
using System.Windows.Threading;
using FluentAssertions;
using PeakCan.Host.App.Controls.Bench;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Tests.Collections;
using Xunit;

namespace PeakCan.Host.App.Tests.Controls.Bench;

/// <summary>
/// 三个图形控件的命中测试（spec §4.2）。
/// <para>
/// <b>为什么需要这组测试</b>：WPF 对自绘 <see cref="FrameworkElement"/> 的默认命中测试
/// 只覆盖<b>实际绘制出的像素</b>，不覆盖布局矩形。表盘中央、填充条上方、趋势图空白处
/// 都画不到东西，用户把鼠标放在那里时 ToolTip 弹不出来——而图形中央正是最自然的悬停点。
/// </para>
/// <para>
/// spec §4.2 允许的唯一鼠标交互就是 ToolTip，因此「整个控件可命中」是该功能的必要条件。
/// 这条不能靠肉眼看：测试里没有真实鼠标，只能断言命中测试结果。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public class BenchControlHitTestTests
{
    private static void RunSta(Action body)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try
            {
                LeakedApplicationReset.CleanupLeakedApplication();
                _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                body();
            }
            catch (Exception ex) { caught = ex; }
            finally
            {
                try { Application.Current?.Shutdown(); } catch { }
                LeakedApplicationReset.CleanupLeakedApplication();
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
        if (caught is not null) throw caught;
    }

    private static Window Host(FrameworkElement element, double width, double height)
    {
        var window = new Window
        {
            Content = element, Width = width + 20, Height = height + 20,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false,
            Left = -2000, Top = -2000,
        };
        window.Show();
        element.UpdateLayout();
        return window;
    }

    [Fact]
    public void Gauge_Hit_Tests_Across_Its_Whole_Area()
    {
        RunSta(() =>
        {
            var gauge = new BenchGauge
            {
                Width = 188, Height = 64, Minimum = 0, Maximum = 100, Value = 50,
            };
            var window = Host(gauge, 188, 64);
            try
            {
                // 中央 (94,32)：表盘内部不画任何东西，但用户会往这里悬停。
                gauge.InputHitTest(new Point(94, 32)).Should().BeSameAs(gauge,
                    "图形中央是 ToolTip 最自然的悬停点，不能是命中死区（spec §4.2）");
                // 左上角同样不绘制内容。
                gauge.InputHitTest(new Point(2, 2)).Should().BeSameAs(gauge,
                    "整个控件范围都应承载 ToolTip");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Bar_Hit_Tests_Across_Its_Whole_Area()
    {
        RunSta(() =>
        {
            var bar = new BenchBar
            {
                Width = 188, Height = 28, Minimum = 0, Maximum = 100, Value = 50,
            };
            var window = Host(bar, 188, 28);
            try
            {
                // (94,4)：轨道画在底部 8px，上方是大片空白。
                bar.InputHitTest(new Point(94, 4)).Should().BeSameAs(bar,
                    "填充条上方空白也属控件范围，ToolTip 必须可弹出（spec §4.2）");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void TrendPlot_Hit_Tests_Across_Its_Whole_Area()
    {
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(16);
            buffer.Append(1000, 50, true);
            var plot = new BenchTrendPlot
            {
                Width = 188, Height = 56, Minimum = 0, Maximum = 100,
                Buffers = new[] { buffer }, Revision = buffer.Revision,
            };
            var window = Host(plot, 188, 56);
            try
            {
                // 趋势只画两条虚线（y=0 与 y=height）和一段折线，中间大片是空的。
                plot.InputHitTest(new Point(94, 28)).Should().BeSameAs(plot,
                    "趋势图空白区域也属控件范围，ToolTip 必须可弹出（spec §4.2）");
            }
            finally { window.Close(); }
        });
    }
}
