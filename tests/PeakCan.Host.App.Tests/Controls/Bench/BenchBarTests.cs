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
public class BenchBarTests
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

    private static (Window Window, BenchBar Bar) Host(BenchBar bar)
    {
        var window = new Window
        {
            Content = bar, Width = 200, Height = 60,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false,
            Left = -2000, Top = -2000,
        };
        window.Show();
        bar.UpdateLayout();
        return (window, bar);
    }

    [Fact]
    public void Value_Change_Triggers_Rerender()
    {
        RunSta(() =>
        {
            var bar = new BenchBar { Width = 188, Height = 28, Minimum = 0, Maximum = 100, Value = 10 };
            var (window, _) = Host(bar);
            Pump();
            var before = bar.RenderCount;

            bar.Value = 60;
            Pump();

            bar.RenderCount.Should().BeGreaterThan(before);
            window.Close();
        });
    }

    [Fact]
    public void Range_Labels_Go_Through_The_Text_Cache()
    {
        // spec §9.3：静态层文字必须缓存。前置断言「首次确实做了 2 次布局」不可省——
        // 少了它，绕过缓存时计数器恒 0，0 == 0 会假绿。
        RunSta(() =>
        {
            var bar = new BenchBar { Width = 188, Height = 28, Minimum = 0, Maximum = 100, Value = 10 };
            var (window, _) = Host(bar);
            Pump();
            var afterFirst = bar.LabelLayoutCountForTests;
            afterFirst.Should().Be(2, "首次渲染要为两端量程各做一次文本布局");

            var rendersBefore = bar.RenderCount;
            bar.Value = 60;
            Pump();

            bar.RenderCount.Should().BeGreaterThan(rendersBefore,
                "前置条件：改值必须真的触发第二次绘制，否则下面的缓存断言是空转");
            bar.LabelLayoutCountForTests.Should().Be(afterFirst,
                "量程与字号都没变，两端刻度必须命中缓存（spec §9.3）");
            window.Close();
        });
    }

    [Fact]
    public void Invalid_Range_Renders_Nothing()
    {
        RunSta(() =>
        {
            var bar = new BenchBar { Width = 188, Height = 28, Minimum = 5, Maximum = 5, Value = 5 };
            var (window, _) = Host(bar);
            Pump();

            bar.RenderCount.Should().Be(0);
            window.Close();
        });
    }

    [Fact]
    public void Mouse_Input_Does_Not_Change_Value()
    {
        RunSta(() =>
        {
            var bar = new BenchBar { Width = 188, Height = 28, Minimum = 0, Maximum = 100, Value = 25 };
            var (window, _) = Host(bar);
            Pump();

            bar.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
            bar.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0)
            { RoutedEvent = UIElement.MouseMoveEvent });
            Pump();

            bar.Value.Should().Be(25);
            window.Close();
        });
    }

    [Fact]
    public void Stale_State_Keeps_Fill_Length()
    {
        RunSta(() =>
        {
            var bar = new BenchBar
            {
                Width = 188, Height = 28, Minimum = 0, Maximum = 100,
                Value = 42.5, DisplayState = BenchDisplayState.Stale,
            };
            var (window, _) = Host(bar);
            Pump();

            bar.RenderCount.Should().BeGreaterThan(0, "停更仍要画填充条（转灰），不是空白");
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
            var bar = new BenchBar
            {
                Width = 188, Height = 28, Minimum = 0, Maximum = 100,
                Value = state == BenchDisplayState.NoData ? double.NaN : 42.5,
                DisplayState = state,
            };
            var (window, _) = Host(bar);
            Pump();

            bar.RenderCount.Should().BeGreaterThan(0);
            window.Close();
        });
    }

    [Theory]
    [InlineData(0.0, "0")]
    [InlineData(100.0, "100")]
    [InlineData(42.0, "42")]
    [InlineData(100.5, "100.5")]
    [InlineData(-1000000.0, "-1E+06")]
    public void FormatRangeLabel_Produces_Short_Form(double value, string expected)
    {
        // "0.###G" 是自定义格式串，G 会当字面量输出（实测 "100G"）。必须用标准 "G4"。
        BenchBar.FormatRangeLabel(value).Should().Be(expected);
    }

    [Fact]
    public void FormatRangeLabel_Never_Emits_Literal_G()
    {
        foreach (var v in new[] { 0.0, 1.0, 42.5, -1000000.0, 1e9 })
            BenchBar.FormatRangeLabel(v).Should().NotContain("G");
    }

    [Theory]
    [InlineData(BenchDisplayState.Normal, 42.0, true)]
    [InlineData(BenchDisplayState.Stale, 42.0, true)]       // 停更保留最后填充长度
    [InlineData(BenchDisplayState.NoData, double.NaN, false)]
    [InlineData(BenchDisplayState.NoData, 42.0, false)]     // 即使值有限也不画（四态契约）
    [InlineData(BenchDisplayState.Undecodable, 42.0, false)]
    [InlineData(BenchDisplayState.Normal, double.NaN, false)]
    public void ShouldDrawFill_Only_For_Normal_And_Stale(
        BenchDisplayState state, double value, bool expected)
    {
        BenchBar.ShouldDrawFill(state, value).Should().Be(expected);
    }

    [Fact]
    public void Fill_Brush_Is_Gray_Only_When_Stale()
    {
        RunSta(() =>
        {
            var bar = new BenchBar
            {
                FillBrush = Brushes.Orange,
                StaleFillBrush = Brushes.Purple,
            };
            bar.FillBrushFor(BenchDisplayState.Normal).Should().Be(Brushes.Orange);
            bar.FillBrushFor(BenchDisplayState.Stale).Should().Be(Brushes.Purple);
        });
    }

    [Fact]
    public void FontSize_Rejects_Non_Positive_Values()
    {
        RunSta(() =>
        {
            var bar = new BenchBar { FontSize = 9 };
            Action act = () => bar.FontSize = 0;
            act.Should().Throw<ArgumentException>("0 号字会让 FormattedText 在 OnRender 里抛异常");
        });
    }

    [Fact]
    public void Stale_Plan_Preserves_Fill_Width_And_Uses_Stale_Brush()
    {
        RunSta(() =>
        {
            var bar = new BenchBar
            {
                Minimum = 0, Maximum = 100, Value = 50,
                FillBrush = Brushes.Orange, StaleFillBrush = Brushes.Purple,
            };

            bar.DisplayState = BenchDisplayState.Normal;
            var normal = bar.BuildRenderPlan(188, 28);

            bar.DisplayState = BenchDisplayState.Stale;
            var stale = bar.BuildRenderPlan(188, 28);

            stale.Should().NotBeNull();
            stale!.Value.FillWidth.Should().Be(normal!.Value.FillWidth,
                "停更保留最后填充长度（spec §4.4）");
            stale.Value.FillBrush.Should().Be(Brushes.Purple, "停更转灰");
            normal.Value.FillBrush.Should().Be(Brushes.Orange);
        });
    }

    [Theory]
    [InlineData(BenchDisplayState.NoData, 50.0)]
    [InlineData(BenchDisplayState.Undecodable, 50.0)]
    [InlineData(BenchDisplayState.NoData, double.NaN)]
    [InlineData(BenchDisplayState.Stale, double.NaN)]
    public void Plan_Draws_No_Fill_For_Unusable_States(BenchDisplayState state, double value)
    {
        RunSta(() =>
        {
            var bar = new BenchBar { Minimum = 0, Maximum = 100, Value = value, DisplayState = state };

            var plan = bar.BuildRenderPlan(188, 28);

            plan.Should().NotBeNull("轨道照常画");
            plan!.Value.FillBrush.Should().BeNull("这些状态不画填充");
            plan.Value.FillWidth.Should().Be(0);
        });
    }

    [Fact]
    public void Plan_Is_Null_For_Invalid_Range()
    {
        RunSta(() =>
        {
            var bar = new BenchBar { Minimum = 0, Maximum = 0, Value = 5 };
            bar.BuildRenderPlan(188, 28).Should().BeNull();
        });
    }

    [Fact]
    public void Plan_Is_Null_For_Zero_Size()
    {
        RunSta(() =>
        {
            var bar = new BenchBar { Minimum = 0, Maximum = 100, Value = 5 };
            bar.BuildRenderPlan(0, 28).Should().BeNull();
            bar.BuildRenderPlan(188, 0).Should().BeNull();
        });
    }

    [Fact]
    public void Plan_Carries_TextBrush_For_Labels()
    {
        RunSta(() =>
        {
            var bar = new BenchBar
            {
                Minimum = 0, Maximum = 100, Value = 50,
                TextBrush = Brushes.Orange, GridBrush = Brushes.Purple,
            };
            var plan = bar.BuildRenderPlan(188, 28);

            plan.Should().NotBeNull();
            plan!.Value.LabelBrush.Should().Be(Brushes.Orange,
                "标签文字必须用 TextBrush，不能退回 GridBrush");
        });
    }
}
