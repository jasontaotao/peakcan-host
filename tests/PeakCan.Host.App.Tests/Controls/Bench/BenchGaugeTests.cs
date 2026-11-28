using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FluentAssertions;
using PeakCan.Host.App.Controls.Bench;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Tests.Collections;

namespace PeakCan.Host.App.Tests.Controls.Bench;

[Collection(WpfAppTestCollection.Name)]
public class BenchGaugeTests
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

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Render,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static (Window Window, BenchGauge Gauge) Host(BenchGauge gauge)
    {
        var window = new Window
        {
            Content = gauge, Width = 200, Height = 100,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false,
            Left = -2000, Top = -2000,
        };
        window.Show();
        gauge.UpdateLayout();
        return (window, gauge);
    }

    [Fact]
    public void Value_Change_Triggers_Rerender()
    {
        RunSta(() =>
        {
            var gauge = new BenchGauge { Width = 188, Height = 64, Minimum = 0, Maximum = 100, Value = 10 };
            var (window, _) = Host(gauge);
            Pump();
            var before = gauge.RenderCount;

            gauge.Value = 60;
            Pump();

            gauge.RenderCount.Should().BeGreaterThan(before);
            window.Close();
        });
    }

    [Fact]
    public void Invalid_Range_Renders_Nothing()
    {
        RunSta(() =>
        {
            var gauge = new BenchGauge { Width = 188, Height = 64, Minimum = 0, Maximum = 0, Value = 5 };
            var (window, _) = Host(gauge);
            Pump();

            gauge.RenderCount.Should().Be(0, "量程无效时不绘制任何图形");
            window.Close();
        });
    }

    [Fact]
    public void Mouse_Input_Does_Not_Change_Value()
    {
        RunSta(() =>
        {
            var gauge = new BenchGauge { Width = 188, Height = 64, Minimum = 0, Maximum = 100, Value = 25 };
            var (window, _) = Host(gauge);
            Pump();

            gauge.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
            gauge.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0)
            { RoutedEvent = UIElement.MouseMoveEvent });
            Pump();

            gauge.Value.Should().Be(25, "表盘是只读的，拖拽不得改值");
            window.Close();
        });
    }

    [Theory]
    [InlineData(BenchDisplayState.Normal)]
    [InlineData(BenchDisplayState.Stale)]
    [InlineData(BenchDisplayState.NoData)]
    [InlineData(BenchDisplayState.Undecodable)]
    public void All_Four_Display_States_Render_Without_Throwing(BenchDisplayState state)
    {
        RunSta(() =>
        {
            var gauge = new BenchGauge
            {
                Width = 188, Height = 64, Minimum = 0, Maximum = 100,
                Value = state == BenchDisplayState.NoData ? double.NaN : 42.5,
                DisplayState = state,
            };
            var (window, _) = Host(gauge);
            Pump();

            gauge.RenderCount.Should().BeGreaterThan(0);
            window.Close();
        });
    }

    [Fact]
    public void AngleFor_Maps_Endpoints_And_Midpoint()
    {
        BenchPlotGeometry.AngleFor(0, 0, 100).Should().Be(180);
        BenchPlotGeometry.AngleFor(100, 0, 100).Should().Be(0);
        BenchPlotGeometry.AngleFor(50, 0, 100).Should().Be(90);
    }

    [Fact]
    public void AngleFor_Clamps_Out_Of_Range_Values()
    {
        BenchPlotGeometry.AngleFor(-50, 0, 100).Should().Be(180);
        BenchPlotGeometry.AngleFor(150, 0, 100).Should().Be(0);
    }

    [Fact]
    public void PointOnArc_Left_End_Is_Left_Of_Center()
    {
        var center = new Point(100, 64);
        var point = BenchPlotGeometry.PointOnArc(center, 64, 180);

        point.X.Should().BeApproximately(36, 0.001);
        point.Y.Should().BeApproximately(64, 0.001);
    }

    [Fact]
    public void PointOnArc_Top_Is_Above_Center()
    {
        var center = new Point(100, 64);
        var point = BenchPlotGeometry.PointOnArc(center, 64, 90);

        point.X.Should().BeApproximately(100, 0.001);
        point.Y.Should().BeApproximately(0, 0.001, "Y 轴向下，半圆顶端在 center.Y - radius");
    }
}
