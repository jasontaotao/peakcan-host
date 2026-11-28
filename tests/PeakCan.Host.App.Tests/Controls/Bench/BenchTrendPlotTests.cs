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
public class BenchTrendPlotTests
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

    private static (Window Window, BenchTrendPlot Plot) Host(BenchTrendPlot plot)
    {
        var window = new Window
        {
            Content = plot, Width = 200, Height = 80,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false,
            Left = -2000, Top = -2000,
        };
        window.Show();
        plot.UpdateLayout();
        return (window, plot);
    }

    [Fact]
    public void Revision_Change_Triggers_Rerender()
    {
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(64);
            var plot = new BenchTrendPlot
            {
                Width = 188, Height = 56, Buffer = buffer,
                Minimum = 0, Maximum = 100, Revision = buffer.Revision,
            };
            var (window, _) = Host(plot);
            Pump();
            var before = plot.RenderCount;

            buffer.Append(1000, 50, true);
            plot.Revision = buffer.Revision;
            Pump();

            plot.RenderCount.Should().BeGreaterThan(before);
            window.Close();
        });
    }

    [Fact]
    public void Buffer_Reference_Stays_Stable_Across_Updates()
    {
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(64);
            var plot = new BenchTrendPlot { Width = 188, Height = 56, Buffer = buffer };
            var (window, _) = Host(plot);

            var reference = plot.Buffer;
            buffer.Append(1000, 1, true);
            plot.Revision = buffer.Revision;
            Pump();

            plot.Buffer.Should().BeSameAs(reference, "引用恒定，不逐拍更换");
            window.Close();
        });
    }

    [Fact]
    public void Empty_Buffer_Renders_Without_Throwing()
    {
        RunSta(() =>
        {
            var plot = new BenchTrendPlot
            {
                Width = 188, Height = 56,
                Buffer = new BenchTrendBuffer(64),
                Minimum = 0, Maximum = 100,
            };
            var (window, _) = Host(plot);
            Pump();

            plot.RenderCount.Should().BeGreaterThan(0, "虚线仍要画，RenderCount 正常自增");
            window.Close();
        });
    }

    [Fact]
    public void Gap_Samples_Break_The_Line()
    {
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(64);
            // 有效 → 缺口 → 有效：必须断成两段，不能连成一条
            buffer.Append(1000, 10, true);
            buffer.Append(1033, 20, true);
            buffer.Append(1066, double.NaN, false);
            buffer.Append(1099, 40, true);
            buffer.Append(1132, 50, true);

            var plot = new BenchTrendPlot
            {
                Width = 188, Height = 56, Buffer = buffer,
                Minimum = 0, Maximum = 100, Revision = buffer.Revision,
            };
            var (window, _) = Host(plot);
            Pump();

            plot.LastSegmentCount.Should().Be(2, "缺口把折线断成两段");
            window.Close();
        });
    }

    [Fact]
    public void Contiguous_Samples_Form_One_Segment()
    {
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(64);
            buffer.Append(1000, 10, true);
            buffer.Append(1033, 20, true);
            buffer.Append(1066, 30, true);

            var plot = new BenchTrendPlot
            {
                Width = 188, Height = 56, Buffer = buffer,
                Minimum = 0, Maximum = 100, Revision = buffer.Revision,
            };
            var (window, _) = Host(plot);
            Pump();

            plot.LastSegmentCount.Should().Be(1);
            window.Close();
        });
    }

    [Fact]
    public void Mouse_Input_Does_Not_Modify_Buffer()
    {
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(64);
            buffer.Append(1000, 10, true);
            var plot = new BenchTrendPlot
            {
                Width = 188, Height = 56, Buffer = buffer,
                Minimum = 0, Maximum = 100, Revision = buffer.Revision,
            };
            var (window, _) = Host(plot);
            Pump();
            var countBefore = buffer.Count;

            plot.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
            plot.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0)
            { RoutedEvent = UIElement.MouseMoveEvent });
            Pump();

            buffer.Count.Should().Be(countBefore, "趋势是只读的");
            window.Close();
        });
    }

    [Fact]
    public void Samples_Older_Than_Window_Are_Not_Drawn()
    {
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(64);
            buffer.Append(0, 10, true);            // 远古样本
            buffer.Append(100_000, 20, true);
            buffer.Append(100_033, 30, true);

            var plot = new BenchTrendPlot
            {
                Width = 188, Height = 56, Buffer = buffer,
                Minimum = 0, Maximum = 100, Revision = buffer.Revision,
                WindowMs = 30_000,
            };
            var (window, _) = Host(plot);
            Pump();

            // 以最新样本为右端，只画最近 30s 内的两个点 → 一段
            plot.LastSegmentCount.Should().Be(1);
            plot.LastPointCount.Should().Be(2, "远古样本被时间窗过滤");
            window.Close();
        });
    }

    // ---- 计划层测试：直接断言绘制决策，不做像素比对（spec §8.4）----

    [Fact]
    public void Plan_Is_Null_For_Invalid_Range()
    {
        RunSta(() =>
        {
            var plot = new BenchTrendPlot { Minimum = 5, Maximum = 5 };
            plot.BuildTrendPlan(188, 56).Should().BeNull();
        });
    }

    [Theory]
    [InlineData(double.NaN, 100.0)]
    [InlineData(0.0, double.PositiveInfinity)]
    [InlineData(100.0, 0.0)]
    public void Plan_Is_Null_For_NonFinite_Or_Reversed_Range(double minimum, double maximum)
    {
        RunSta(() =>
        {
            var plot = new BenchTrendPlot { Minimum = minimum, Maximum = maximum };
            plot.BuildTrendPlan(188, 56).Should().BeNull();
        });
    }

    [Fact]
    public void Plan_Is_Null_For_Zero_Size()
    {
        RunSta(() =>
        {
            var plot = new BenchTrendPlot { Minimum = 0, Maximum = 100 };
            plot.BuildTrendPlan(0, 56).Should().BeNull();
            plot.BuildTrendPlan(188, 0).Should().BeNull();
        });
    }

    [Fact]
    public void Empty_Buffer_Plan_Has_No_Segments()
    {
        RunSta(() =>
        {
            var plot = new BenchTrendPlot
            {
                Minimum = 0, Maximum = 100,
                Buffer = new BenchTrendBuffer(64),
            };

            var plan = plot.BuildTrendPlan(188, 56);

            plan.Should().NotBeNull("缓冲为空时量程虚线仍要画");
            plan!.Value.Segments.Should().BeEmpty();
            plan.Value.TotalPointCount.Should().Be(0);
        });
    }

    [Fact]
    public void Null_Buffer_Plan_Has_No_Segments()
    {
        RunSta(() =>
        {
            var plot = new BenchTrendPlot { Minimum = 0, Maximum = 100, Buffer = null };

            var plan = plot.BuildTrendPlan(188, 56);

            plan.Should().NotBeNull();
            plan!.Value.Segments.Should().BeEmpty();
            plan.Value.TotalPointCount.Should().Be(0);
        });
    }

    [Theory]
    [InlineData(BenchDisplayState.Normal, false)]
    [InlineData(BenchDisplayState.Stale, true)]
    [InlineData(BenchDisplayState.NoData, true)]
    [InlineData(BenchDisplayState.Undecodable, true)]
    public void Plan_Line_Brush_Is_Gray_Unless_Normal(BenchDisplayState state, bool gray)
    {
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(64);
            buffer.Append(1000, 50, true);
            var plot = new BenchTrendPlot
            {
                Minimum = 0, Maximum = 100, Buffer = buffer, DisplayState = state,
                LineBrush = Brushes.Red, StaleLineBrush = Brushes.Blue,
            };

            var plan = plot.BuildTrendPlan(188, 56);

            plan.Should().NotBeNull();
            plan!.Value.LineBrush.Should().Be(gray ? Brushes.Blue : Brushes.Red,
                "趋势显示历史：非正常态不隐藏曲线，只转灰");
        });
    }

    [Fact]
    public void NonFinite_Value_With_HasValue_True_Breaks_Line()
    {
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(64);
            buffer.Append(1000, 10, true);
            buffer.Append(1033, double.NaN, true);   // HasValue 为真但值不可绘制
            buffer.Append(1066, 30, true);

            var plot = new BenchTrendPlot
            {
                Minimum = 0, Maximum = 100, Buffer = buffer,
            };

            var plan = plot.BuildTrendPlan(188, 56);

            plan!.Value.Segments.Should().HaveCount(2, "非有限值与缺口同样断线");
            plan.Value.TotalPointCount.Should().Be(2);
        });
    }

    [Fact]
    public void Segment_Geometries_Are_Frozen()
    {
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(64);
            buffer.Append(1000, 10, true);
            buffer.Append(1033, 20, true);

            var plot = new BenchTrendPlot
            {
                Minimum = 0, Maximum = 100, Buffer = buffer,
            };

            var plan = plot.BuildTrendPlan(188, 56);

            plan!.Value.Segments.Should().NotBeEmpty();
            foreach (var segment in plan.Value.Segments)
                segment.Geometry.IsFrozen.Should().BeTrue("计划交给 OnRender 前必须冻结");
        });
    }

    [Fact]
    public void NonPositive_Window_Uses_Fallback_Span_Without_NaN()
    {
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(64);
            buffer.Append(1000, 10, true);
            buffer.Append(1033, 50, true);

            var plot = new BenchTrendPlot
            {
                Minimum = 0, Maximum = 100, Buffer = buffer, WindowMs = 0,
            };

            var plan = plot.BuildTrendPlan(188, 56);

            plan.Should().NotBeNull();
            plan!.Value.Segments.Should().HaveCount(1, "WindowMs<=0 时只留最新样本，不得除零");
            plan.Value.TotalPointCount.Should().Be(1);
            foreach (var segment in plan.Value.Segments)
            {
                var bounds = segment.Geometry.Bounds;
                double.IsFinite(bounds.X).Should().BeTrue();
                double.IsFinite(bounds.Y).Should().BeTrue();
                double.IsFinite(bounds.Width).Should().BeTrue();
                double.IsFinite(bounds.Height).Should().BeTrue();
            }
        });
    }

    [Fact]
    public void Segment_Bounds_Stay_Within_Plot_Area()
    {
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(64);
            buffer.Append(1000, -100, true);   // 低于下限 → 夹到 0 → y = height
            buffer.Append(1033, 500, true);    // 高于上限 → 夹到 1 → y = 0

            var plot = new BenchTrendPlot
            {
                Minimum = 0, Maximum = 100, Buffer = buffer, WindowMs = 30_000,
            };

            var plan = plot.BuildTrendPlan(188, 56);

            foreach (var segment in plan!.Value.Segments)
            {
                var bounds = segment.Geometry.Bounds;
                bounds.Left.Should().BeGreaterThanOrEqualTo(0);
                bounds.Top.Should().BeGreaterThanOrEqualTo(0);
                bounds.Right.Should().BeLessThanOrEqualTo(188);
                bounds.Bottom.Should().BeLessThanOrEqualTo(56);
            }
        });
    }
}
