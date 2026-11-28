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
    public void Range_Labels_Go_Through_The_Text_Cache()
    {
        // spec §9.3：静态层文字必须缓存。只测 BenchTextCache 本身证明不了
        // DrawRangeLabel 真的走了它——把缓存换成 new FormattedText 时本测试必须变红。
        RunSta(() =>
        {
            var gauge = new BenchGauge { Width = 188, Height = 64, Minimum = 0, Maximum = 100, Value = 10 };
            var (window, _) = Host(gauge);
            Pump();
            var afterFirst = gauge.LabelLayoutCountForTests;

            // 关键前置：首次渲染必须真的做过 2 次文本布局（最小值 + 最大值）。
            // 少了这一条，把缓存换成 new FormattedText 时计数器恒为 0，
            // 下面那条 0 == 0 会假绿——这正是本测试第一版的实际缺陷。
            afterFirst.Should().Be(2, "首次渲染要为两端量程各做一次文本布局");

            // 值变化只影响指针（数据层），量程端点文字不变 → 不得再做文本布局。
            var rendersBefore = gauge.RenderCount;
            gauge.Value = 60;
            Pump();

            gauge.RenderCount.Should().BeGreaterThan(rendersBefore,
                "前置条件：改值必须真的触发第二次绘制，否则下面的缓存断言是空转");
            gauge.LabelLayoutCountForTests.Should().Be(afterFirst,
                "量程与字号都没变，量程端点文字必须命中缓存（spec §9.3）");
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
    public void AngleFor_Returns_180_For_Degenerate_Range()
        => BenchPlotGeometry.AngleFor(5, 10, 10).Should().Be(180);

    [Fact]
    public void AngleFor_Returns_180_For_Reversed_Range()
        => BenchPlotGeometry.AngleFor(5, 100, 0).Should().Be(180);

    [Fact]
    public void AngleFor_Propagates_NaN()
        => double.IsNaN(BenchPlotGeometry.AngleFor(double.NaN, 0, 100)).Should().BeTrue();

    [Theory]
    [InlineData(0.0, "0")]
    [InlineData(100.0, "100")]
    [InlineData(42.0, "42")]
    [InlineData(100.5, "100.5")]
    [InlineData(-1000000.0, "-1E+06")]
    public void FormatRangeLabel_Produces_Short_Form(double value, string expected)
    {
        // "0.###G" 是自定义格式串，G 会当字面量输出（实测 "100G"）。必须用标准 "G4"。
        BenchGauge.FormatRangeLabel(value).Should().Be(expected);
    }

    [Fact]
    public void FormatRangeLabel_Never_Emits_Literal_G()
    {
        foreach (var v in new[] { 0.0, 1.0, 42.5, -1000000.0, 1e9 })
            BenchGauge.FormatRangeLabel(v).Should().NotContain("G");
    }

    [Theory]
    [InlineData(BenchDisplayState.Normal, 42.0, true)]
    [InlineData(BenchDisplayState.Stale, 42.0, true)]      // 停更保留最后指针位置
    [InlineData(BenchDisplayState.NoData, double.NaN, false)]
    [InlineData(BenchDisplayState.NoData, 42.0, false)]    // 即使值有限也不画（防御性）
    [InlineData(BenchDisplayState.Undecodable, 42.0, false)]
    public void ShouldDrawNeedle_Only_For_Normal_And_Stale(
        BenchDisplayState state, double value, bool expected)
    {
        BenchGauge.ShouldDrawNeedle(state, value).Should().Be(expected);
    }

    [Fact]
    public void Needle_Brush_Is_Gray_Only_When_Stale()
    {
        RunSta(() =>
        {
            var gauge = new BenchGauge
            {
                NeedleBrush = Brushes.Red,
                StaleNeedleBrush = Brushes.Blue,
            };
            gauge.NeedleBrushFor(BenchDisplayState.Normal).Should().Be(Brushes.Red);
            gauge.NeedleBrushFor(BenchDisplayState.Stale).Should().Be(Brushes.Blue);
        });
    }

    [Fact]
    public void Arc_Brush_Is_Gray_For_All_Non_Normal_States()
    {
        RunSta(() =>
        {
            var gauge = new BenchGauge
            {
                AxisBrush = Brushes.Red,
                StaleArcBrush = Brushes.Blue,
            };
            gauge.ArcBrushFor(BenchDisplayState.Normal).Should().Be(Brushes.Red);
            gauge.ArcBrushFor(BenchDisplayState.Stale).Should().Be(Brushes.Blue);
            gauge.ArcBrushFor(BenchDisplayState.NoData).Should().Be(Brushes.Blue);
            gauge.ArcBrushFor(BenchDisplayState.Undecodable).Should().Be(Brushes.Blue);
        });
    }

    [Fact]
    public void FontSize_Rejects_Non_Positive_Values()
    {
        RunSta(() =>
        {
            var gauge = new BenchGauge { FontSize = 9 };
            Action act = () => gauge.FontSize = 0;
            act.Should().Throw<ArgumentException>("0 号字会让 FormattedText 在 OnRender 里抛异常");
        });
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

    [Fact]
    public void Normal_Plan_Uses_Axis_And_Needle_Brushes()
    {
        RunSta(() =>
        {
            var gauge = new BenchGauge
            {
                Minimum = 0, Maximum = 100, Value = 50,
                DisplayState = BenchDisplayState.Normal,
                AxisBrush = Brushes.Orange, NeedleBrush = Brushes.Purple,
            };

            var plan = gauge.BuildGaugePlan(188, 64);

            plan.Should().NotBeNull();
            plan!.Value.DrawNeedle.Should().BeTrue();
            plan.Value.ArcBrush.Should().Be(Brushes.Orange);
            plan.Value.NeedleBrush.Should().Be(Brushes.Purple);
        });
    }

    [Fact]
    public void Stale_Plan_Draws_Needle_With_Stale_Brushes()
    {
        RunSta(() =>
        {
            var gauge = new BenchGauge
            {
                Minimum = 0, Maximum = 100, Value = 42.5,
                DisplayState = BenchDisplayState.Stale,
                AxisBrush = Brushes.Orange, NeedleBrush = Brushes.Purple,
                StaleArcBrush = Brushes.Gray, StaleNeedleBrush = Brushes.DarkGray,
            };

            var plan = gauge.BuildGaugePlan(188, 64);

            plan.Should().NotBeNull();
            plan!.Value.DrawNeedle.Should().BeTrue("停更保留最后指针位置");
            plan.Value.ArcBrush.Should().Be(Brushes.Gray);
            plan.Value.NeedleBrush.Should().Be(Brushes.DarkGray);
        });
    }

    [Theory]
    [InlineData(BenchDisplayState.NoData)]
    [InlineData(BenchDisplayState.Undecodable)]
    public void Unusable_States_Plan_No_Needle(BenchDisplayState state)
    {
        RunSta(() =>
        {
            var gauge = new BenchGauge
            {
                Minimum = 0, Maximum = 100,
                Value = 42.5,   // 即使值有限也不画针（四态契约）
                DisplayState = state,
            };

            var plan = gauge.BuildGaugePlan(188, 64);

            plan.Should().NotBeNull("空轨道与刻度照常画");
            plan!.Value.DrawNeedle.Should().BeFalse();
            plan.Value.NeedleBrush.Should().BeNull();
        });
    }

    [Fact]
    public void Plan_Is_Null_For_Invalid_Range()
    {
        RunSta(() =>
        {
            var gauge = new BenchGauge { Minimum = 5, Maximum = 5, Value = 5 };
            gauge.BuildGaugePlan(188, 64).Should().BeNull();
        });
    }

    [Fact]
    public void Plan_Is_Null_For_Zero_Size()
    {
        RunSta(() =>
        {
            var gauge = new BenchGauge { Minimum = 0, Maximum = 100, Value = 5 };
            gauge.BuildGaugePlan(0, 64).Should().BeNull();
            gauge.BuildGaugePlan(188, 0).Should().BeNull();
        });
    }

    [Fact]
    public void Plan_Is_Null_When_Width_Leaves_No_Diameter()
    {
        RunSta(() =>
        {
            var gauge = new BenchGauge { Minimum = 0, Maximum = 100, Value = 5 };
            gauge.BuildGaugePlan(40, 64).Should().BeNull("左右各留 30px 后直径 ≤ 0");
        });
    }

    [Fact]
    public void Diameter_Is_Capped_At_128_Regardless_Of_Available_Size()
    {
        // spec §4.3：半圆直径上限 128px。卡片宽 188 时 min(188-60, 64*2)=128 恰好命中，
        // 但那是尺寸巧合——容器变宽（如未来加宽卡）时必须仍然停在 128，否则表盘被拉扁。
        RunSta(() =>
        {
            var gauge = new BenchGauge { Minimum = 0, Maximum = 100, Value = 5 };
            // 高度 200 时 2×高 = 400、可用宽 540，两者都远超 128——只有显式上限能拦住。
            var plan = gauge.BuildGaugePlan(600, 200);

            plan.Should().NotBeNull();
            plan!.Value.Radius.Should().Be(64, "直径上限 128px → 半径 64px");
        });
    }

    [Fact]
    public void Plan_Carries_TextBrush_For_Labels()
    {
        RunSta(() =>
        {
            var gauge = new BenchGauge
            {
                Width = 188, Height = 64,
                Minimum = 0, Maximum = 100, Value = 50,
                TextBrush = Brushes.Orange, GridBrush = Brushes.Purple,
            };

            var plan = gauge.BuildGaugePlan(188, 64);

            plan.Should().NotBeNull();
            plan!.Value.LabelBrush.Should().Be(Brushes.Orange,
                "标签必须用 TextBrush；退回 GridBrush 会让这条红");
        });
    }

    [Fact]
    public void Plan_Carries_Label_Origins_Aligned_With_Arc_Endpoints()
    {
        RunSta(() =>
        {
            var gauge = new BenchGauge { Minimum = 0, Maximum = 100, Value = 50 };
            var plan = gauge.BuildGaugePlan(188, 64)!.Value;

            // 188 宽 → radius = min(188-60, 128)/2 = 64；center = (94, 64)
            plan.MinLabelOrigin.X.Should().BeApproximately(plan.Center.X - plan.Radius - 30, 0.01);
            plan.MaxLabelOrigin.X.Should().BeApproximately(plan.Center.X + plan.Radius, 0.01);
            plan.MinLabelOrigin.Y.Should().BeApproximately(plan.Center.Y - 10, 0.01);
        });
    }
}
