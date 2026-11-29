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
                Width = 188, Height = 56, Buffers = new[] { buffer },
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
            var plot = new BenchTrendPlot { Width = 188, Height = 56, Buffers = new[] { buffer } };
            var (window, _) = Host(plot);

            var reference = plot.Buffers[0];
            buffer.Append(1000, 1, true);
            plot.Revision = buffer.Revision;
            Pump();

            plot.Buffers[0].Should().BeSameAs(reference, "引用恒定，不逐拍更换");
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
                Buffers = new[] { new BenchTrendBuffer(64) },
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
                Width = 188, Height = 56, Buffers = new[] { buffer },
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
                Width = 188, Height = 56, Buffers = new[] { buffer },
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
                Width = 188, Height = 56, Buffers = new[] { buffer },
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
                Width = 188, Height = 56, Buffers = new[] { buffer },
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
                Buffers = new[] { new BenchTrendBuffer(64) },
            };

            var plan = plot.BuildTrendPlan(188, 56);

            plan.Should().NotBeNull("缓冲为空时量程虚线仍要画");
            plan!.Value.Lines[0].Segments.Should().BeEmpty();
            plan.Value.TotalPointCount.Should().Be(0);
        });
    }

    [Fact]
    public void Null_Buffer_Plan_Has_No_Segments()
    {
        RunSta(() =>
        {
            var plot = new BenchTrendPlot { Minimum = 0, Maximum = 100, Buffers = null };

            var plan = plot.BuildTrendPlan(188, 56);

            plan.Should().NotBeNull();
            plan!.Value.Lines.Should().BeEmpty("没有缓冲就没有线，但量程虚线仍要画");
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
                Minimum = 0, Maximum = 100, Buffers = new[] { buffer }, DisplayState = state,
                LineBrush = Brushes.Red, StaleLineBrush = Brushes.Blue,
            };

            var plan = plot.BuildTrendPlan(188, 56);

            plan.Should().NotBeNull();
            plan!.Value.Lines[0].Brush.Should().Be(gray ? Brushes.Blue : Brushes.Red,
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
                Minimum = 0, Maximum = 100, Buffers = new[] { buffer },
            };

            var plan = plot.BuildTrendPlan(188, 56);

            plan!.Value.Lines[0].Segments.Should().HaveCount(2, "非有限值与缺口同样断线");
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
                Minimum = 0, Maximum = 100, Buffers = new[] { buffer },
            };

            var plan = plot.BuildTrendPlan(188, 56);

            plan!.Value.Lines[0].Segments.Should().NotBeEmpty();
            foreach (var segment in plan.Value.Lines[0].Segments)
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
                Minimum = 0, Maximum = 100, Buffers = new[] { buffer }, WindowMs = 0,
            };

            var plan = plot.BuildTrendPlan(188, 56);

            plan.Should().NotBeNull();
            plan!.Value.Lines[0].Segments.Should().HaveCount(1, "WindowMs<=0 时只留最新样本，不得除零");
            plan.Value.TotalPointCount.Should().Be(1);
            foreach (var segment in plan.Value.Lines[0].Segments)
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
                Minimum = 0, Maximum = 100, Buffers = new[] { buffer }, WindowMs = 30_000,
            };

            var plan = plot.BuildTrendPlan(188, 56);

            foreach (var segment in plan!.Value.Lines[0].Segments)
            {
                var bounds = segment.Geometry.Bounds;
                bounds.Left.Should().BeGreaterThanOrEqualTo(0);
                bounds.Top.Should().BeGreaterThanOrEqualTo(0);
                bounds.Right.Should().BeLessThanOrEqualTo(188);
                bounds.Bottom.Should().BeLessThanOrEqualTo(56);
            }
        });
    }

    [Fact]
    public void Gap_Segments_Do_Not_Overlap_Across_The_Gap()
    {
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(16);
            buffer.Append(1000, 10, true);
            buffer.Append(1033, 20, true);
            buffer.Append(1066, double.NaN, false);   // 缺口
            buffer.Append(1099, 40, true);
            buffer.Append(1132, 50, true);

            var plot = new BenchTrendPlot
            {
                Minimum = 0, Maximum = 100, WindowMs = 30_000, Buffers = new[] { buffer },
            };

            var plan = plot.BuildTrendPlan(188, 56);

            plan.Should().NotBeNull();
            plan!.Value.Lines[0].Segments.Should().HaveCount(2);

            var first = plan.Value.Lines[0].Segments[0];
            var second = plan.Value.Lines[0].Segments[1];

            first.PointCount.Should().Be(2, "缺口前的两个有效点");
            second.PointCount.Should().Be(2, "缺口后的两个有效点");
            second.MinX.Should().BeGreaterThanOrEqualTo(first.MaxX,
                "第二段必须从缺口之后重新开始；若 points 未清空，第一段会含 p1→p4 的连线，MinX 会小于 first.MaxX");
        });
    }

    [Theory]
    [InlineData(true)]   // 缺口在开头
    [InlineData(false)]  // 缺口在结尾
    public void Leading_Or_Trailing_Gap_Produces_Single_Segment(bool gapFirst)
    {
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(16);
            if (gapFirst)
            {
                buffer.Append(1000, double.NaN, false);
                buffer.Append(1033, 20, true);
                buffer.Append(1066, 30, true);
            }
            else
            {
                buffer.Append(1000, 10, true);
                buffer.Append(1033, 20, true);
                buffer.Append(1066, double.NaN, false);
            }

            var plot = new BenchTrendPlot
            {
                Minimum = 0, Maximum = 100, WindowMs = 30_000, Buffers = new[] { buffer },
            };

            var plan = plot.BuildTrendPlan(188, 56);

            plan!.Value.Lines[0].Segments.Should().ContainSingle("首/尾缺口不产生空段");
            plan.Value.Lines[0].Segments[0].PointCount.Should().Be(2);
        });
    }

    [Fact]
    public void All_Gap_Samples_Produce_No_Segments_But_Plan_Is_Not_Null()
    {
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(16);
            buffer.Append(1000, double.NaN, false);
            buffer.Append(1033, double.NaN, false);

            var plot = new BenchTrendPlot
            {
                Minimum = 0, Maximum = 100, WindowMs = 30_000, Buffers = new[] { buffer },
            };

            var plan = plot.BuildTrendPlan(188, 56);

            plan.Should().NotBeNull("量程虚线仍要画");
            plan!.Value.Lines[0].Segments.Should().BeEmpty();
        });
    }

    [Fact]
    public void Reused_Array_Grows_To_Capacity_Not_Count()
    {
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(1024);
            // 只放 300 个（超过初始 256）；若按 Count 分配，数组会是 300，断言 1024 必红
            for (var i = 0; i < 300; i++) buffer.Append(1000 + i, i % 100, true);

            var plot = new BenchTrendPlot
            {
                Minimum = 0, Maximum = 100, WindowMs = 30_000, Buffers = new[] { buffer },
            };
            plot.BuildTrendPlan(188, 56);

            plot.ReusedArrayLengthForTests.Should().Be(1024,
                "按 Capacity 预分配，不按 Count 逐帧增长");
        });
    }

    [Fact]
    public void Invalid_Range_Does_Not_Count_Render()
    {
        RunSta(() =>
        {
            var plot = new BenchTrendPlot { Minimum = 0, Maximum = 0, Width = 188, Height = 56 };
            var (window, _) = Host(plot);
            Pump();

            plot.RenderCount.Should().Be(0, "量程无效时 BuildTrendPlan 返回 null，不绘制也不计数");
            window.Close();
        });
    }

    // ---- 多线渲染与常驻图例（phase2 §5.4）----

    private static BenchTrendPlot SinglePlot(
        BenchTrendBuffer buffer, double min = 0, double max = 100)
        => new()
        {
            Width = 188, Height = 56, Minimum = min, Maximum = max,
            Buffers = new[] { buffer }, SignalNames = new[] { "SOC" },
        };

    // CA1861：常量数组只创建一次。
    private static readonly string[] GapLineNames = { "A", "B" };

    private static BenchTrendPlot MultiLinePlot(int lineCount)
    {
        var buffers = Enumerable.Range(0, lineCount)
            .Select(_ => new BenchTrendBuffer(16)).ToArray();
        foreach (var b in buffers)
            for (var i = 0; i < 5; i++) b.Append(i * 100L, 20, true);
        return new BenchTrendPlot
        {
            Width = 188, Height = 56, Minimum = 0, Maximum = 100,
            Buffers = buffers,
            SignalNames = Enumerable.Range(0, lineCount).Select(i => $"S{i}").ToArray(),
        };
    }

    [Fact]
    public void Four_Lines_Render_With_Four_Distinct_Brushes()
    {
        RunSta(() =>
        {
            var plot = MultiLinePlot(lineCount: 4);
            // DisplayState 默认 NoData，会让所有线转灰——必须先置 Normal 才能验颜色区分。
            plot.DisplayState = BenchDisplayState.Normal;
            // 四个画笔都设成非兜底值：LineBrush/OverlayBrush* 的默认值都是 SteelBlue，
            // 不显式设的话「四条互不相同」这条会因全取兜底值而假绿。
            plot.LineBrush = Brushes.Red;
            plot.OverlayBrush2 = Brushes.Green;
            plot.OverlayBrush3 = Brushes.Orange;
            plot.OverlayBrush4 = Brushes.Purple;

            var plan = plot.BuildTrendPlan(188, 56)!.Value;

            plan.Lines.Should().HaveCount(4);
            plan.Lines.Select(l => l.Brush)
                .Distinct(ReferenceEqualityComparer.Instance)
                .Should().HaveCount(4, "四条线必须用不同画笔，全绑同一个 key 时这里红");
            plan.Lines.Select(l => l.Brush).Should().NotContain(Brushes.SteelBlue,
                "前置证伪：四条都取了 DP 兜底默认值（SteelBlue）时上面那条仍会绿");
        });
    }

    [Fact]
    public void Gap_In_One_Line_Does_Not_Split_Another()
    {
        RunSta(() =>
        {
            var a = new BenchTrendBuffer(16);
            var b = new BenchTrendBuffer(16);
            for (var i = 0; i < 5; i++) a.Append(i * 100L, 10, true);
            b.Append(0, 10, true);
            b.Append(100, 0, false);   // 缺口
            b.Append(200, 10, true);
            b.Append(300, 10, true);
            b.Append(400, 10, true);

            var plot = new BenchTrendPlot
            {
                Width = 188, Height = 56, Minimum = 0, Maximum = 100,
                Buffers = new[] { a, b }, SignalNames = GapLineNames,
            };
            var plan = plot.BuildTrendPlan(188, 56)!.Value;

            plan.Lines[0].Segments.Should().HaveCount(1, "A 没有缺口，一段画完");
            plan.Lines[1].Segments.Should().HaveCount(2, "B 的缺口把它断成两段");
        });
    }

    [Fact]
    public void Legend_Has_One_Row_Per_Line_With_Name_And_Value()
    {
        RunSta(() =>
        {
            var plot = MultiLinePlot(lineCount: 3);
            var plan = plot.BuildTrendPlan(188, 56)!.Value;

            plan.Legend.Should().HaveCount(3);
            plan.Legend.Select(r => r.Name).Should().Equal("S0", "S1", "S2");
            plan.Legend.Should().OnlyContain(r => r.Value.Length > 0);
        });
    }

    [Fact]
    public void Legend_Falls_Back_To_Single_Row_When_Four_Rows_Do_Not_Fit()
    {
        RunSta(() =>
        {
            // 用极小高度逼出退化分支。LegendRowHeight = 12：
            // height 10 → (int)(10/12) = 0 → Math.Max(1,0) = 1 行，4 行放不下。
            var plot = MultiLinePlot(lineCount: 4);
            var plan = plot.BuildTrendPlan(188, 10)!.Value;

            plan.Legend.Should().HaveCount(1, "放不下时退化为只显示主信号读数");
            plan.Legend[0].Name.Should().Be("S0");
        });
    }

    // ---- 时间轴换算与滚轮缩放（phase2 §5.2）----

    private static BenchTrendBuffer FilledBuffer()
    {
        var b = new BenchTrendBuffer(64);
        var now = 1_000_000L;
        for (var i = 0; i < 60; i++) b.Append(now - (59 - i) * 500L, 20, true);
        return b;
    }

    [Fact]
    public void TimeAtX_Changes_Monotonically_With_X()
    {
        RunSta(() =>
        {
            var plot = SinglePlot(FilledBuffer(), min: 0, max: 100);

            plot.TimeAtX(0).Should().NotBe(plot.TimeAtX(188),
                "x→t 映射必须真的随 x 变化，否则缩放断言无意义");
            plot.TimeAtX(0).Should().BeLessThan(plot.TimeAtX(188));
        });
    }

    [Fact]
    public void Wheel_Zoom_Keeps_Time_Under_Cursor_Fixed()
    {
        RunSta(() =>
        {
            var plot = SinglePlot(FilledBuffer(), min: 0, max: 100);
            const double cursorX = 100;
            var t0 = plot.TimeAtX(cursorX);
            var windowBefore = plot.WindowMs;

            plot.ApplyWheelAt(cursorX, delta: 120);   // 向上滚 = 放大

            plot.WindowMs.Should().BeLessThan(windowBefore, "滚上必须缩小窗口");
            plot.TimeAtX(cursorX).Should().Be(t0, "缩放时光标下的时间点必须不动");
        });
    }

    [Fact]
    public void Wheel_Zoom_Leaves_Follow_Mode()
    {
        RunSta(() =>
        {
            var plot = SinglePlot(FilledBuffer(), min: 0, max: 100);
            plot.ViewEndMs.Should().BeNull("初始跟随最新");

            plot.ApplyWheelAt(94, delta: 120);

            plot.ViewEndMs.Should().NotBeNull(
                "缩放必须退出跟随，否则下一拍又贴回最新，光标时间会漂移");
        });
    }

    [Fact]
    public void Window_Is_Clamped_To_Two_Seconds_And_Ten_Minutes()
    {
        RunSta(() =>
        {
            var plot = SinglePlot(FilledBuffer(), min: 0, max: 100);
            for (var i = 0; i < 100; i++) plot.ApplyWheelAt(94, delta: 120);
            plot.WindowMs.Should().Be(2_000);

            for (var i = 0; i < 200; i++) plot.ApplyWheelAt(94, delta: -120);
            plot.WindowMs.Should().Be(600_000);
        });
    }

    // ---- 平移与边界（phase2 §5.3）----

    [Fact]
    public void Visible_Window_Leaves_Left_Padding_When_Data_Is_Shorter_Than_Window()
    {
        RunSta(() =>
        {
            var b = new BenchTrendBuffer(64);
            var now = 1_000_000L;
            // 只有 4 秒数据
            for (var i = 0; i < 5; i++) b.Append(now - (4 - i) * 1000L, 20, true);
            var plot = SinglePlot(b, min: 0, max: 100);
            plot.WindowMs = 30_000;

            var (start, end) = plot.VisibleWindow();

            end.Should().Be(now);
            (end - start).Should().Be(30_000, "窗口大小不因数据不足而缩小");
            start.Should().BeLessThan(now - 4_000, "左侧必须留白，而不是把窗口压进数据区间");
        });
    }

    [Fact]
    public void Pan_Clamps_To_Available_Data()
    {
        RunSta(() =>
        {
            var plot = SinglePlot(FilledBuffer(), min: 0, max: 100);
            plot.ApplyWheelAt(94, 120);   // 退出跟随

            var latest = plot.VisibleWindow().End;
            for (var i = 0; i < 20; i++) plot.PanBy(50);   // 一直往右拖

            plot.VisibleWindow().End.Should().BeLessThanOrEqualTo(latest,
                "右端不得越过最新样本");
        });
    }

    [Fact]
    public void Pan_Left_Leaves_Padding_When_Data_Is_Short()
    {
        RunSta(() =>
        {
            var plot = SinglePlot(FilledBuffer(), min: 0, max: 100);
            plot.ApplyWheelAt(94, 120);

            for (var i = 0; i < 20; i++) plot.PanBy(-50);   // 一直往左拖

            var (start, _) = plot.VisibleWindow();
            // 左端下限是 oldest + min(WindowMs, available)，不是 oldest——
            // 否则整窗落在数据之前，用户看到一片空白还以为坏了。
            start.Should().BeGreaterThan(0, "左端不得无限制往左，否则窗口完全脱离数据区间");
        });
    }

    [Fact]
    public void Reset_View_Returns_To_Follow()
    {
        RunSta(() =>
        {
            var plot = SinglePlot(FilledBuffer(), min: 0, max: 100);
            plot.ApplyWheelAt(94, 120);
            plot.ViewEndMs.Should().NotBeNull("前置条件：已退出跟随");

            plot.ResetView();

            plot.ViewEndMs.Should().BeNull("双击回到跟随最新");
        });
    }

    // ---- 游标读数（phase2 §5.4）----

    [Fact]
    public void Cursor_Uses_Nearest_Timestamp_Not_Latest_Sample()
    {
        RunSta(() =>
        {
            var b = new BenchTrendBuffer(64);
            var now = 1_000_000L;
            for (var i = 0; i < 10; i++) b.Append(now - (9 - i) * 1000L, i * 10, true);
            var plot = SinglePlot(b, min: 0, max: 100);
            plot.WindowMs = 30_000;

            // 游标放在窗口最左端：应读到最旧样本（值 0），不是最新样本（值 90）。
            var oldestTs = plot.TimeAtX(0);
            plot.ValueAt(0, oldestTs).Should().Be(0,
                "读数取时间戳最接近的样本；取「最近一个样本」在缩放后会读错");
        });
    }

    [Fact]
    public void Cursor_Value_Is_Null_For_Gap_Samples()
    {
        RunSta(() =>
        {
            var b = new BenchTrendBuffer(16);
            b.Append(1000, 0, false);
            var plot = SinglePlot(b, min: 0, max: 100);

            plot.ValueAt(0, 1000).Should().BeNull("缺口样本没有可信值");
        });
    }

    [Fact]
    public void Cursor_Outside_Visible_Window_Returns_Null()
    {
        RunSta(() =>
        {
            var plot = SinglePlot(FilledBuffer(), min: 0, max: 100);
            plot.WindowMs = 5_000;

            plot.ValueAt(0, plot.TimeAtX(0) - 100_000).Should().BeNull("窗外的时间点没有读数");
        });
    }

    [Fact]
    public void Legend_Shows_Cursor_Value_When_Cursor_Is_Set()
    {
        RunSta(() =>
        {
            var b = new BenchTrendBuffer(64);
            var now = 1_000_000L;
            // 10 个样本，值 0..90，间隔 1s。
            for (var i = 0; i < 10; i++) b.Append(now - (9 - i) * 1000L, i * 10, true);
            var plot = SinglePlot(b, min: 0, max: 100);
            plot.WindowMs = 30_000;
            plot.DisplayState = BenchDisplayState.Normal;

            // 无游标：图例显示最新样本值 90。
            plot.BuildTrendPlan(188, 56)!.Value.Legend[0].Value.Should().Be("90",
                "无游标时图例显示最近读数");

            // 游标移到窗口最左端（最旧样本处）：图例应改显 0，而不是仍写 90。
            plot.CursorX = 0;
            plot.BuildTrendPlan(188, 56)!.Value.Legend[0].Value.Should().Be("0",
                "有游标时图例必须显示游标时刻的值；不随游标变就是没接线");
        });
    }

    [Fact]
    public void Legend_Row_Count_Does_Not_Change_With_Cursor()
    {
        // spec §5.4：图例常驻，鼠标进出只改「值」，不改行数与布局。
        RunSta(() =>
        {
            var plot = MultiLinePlot(lineCount: 3);
            plot.DisplayState = BenchDisplayState.Normal;

            var withoutCursor = plot.BuildTrendPlan(188, 56)!.Value.Legend.Count;
            plot.CursorX = 94;
            var withCursor = plot.BuildTrendPlan(188, 56)!.Value.Legend.Count;

            withCursor.Should().Be(withoutCursor,
                "图例常驻：不能因游标出现/消失而改变行数");
        });
    }

    // ---- 终审回归：缩放边界、右键菜单、游标竖线（P0-3/10/11/12）----

    [Fact]
    public void Samples_After_Fixed_Window_End_Are_Not_Drawn()
    {
        // P0-3：固定 ViewEndMs 后，晚于右端的样本必须不画。
        // 不修时它们全被 Math.Clamp 夹到 x=width，形成一条贴右缘的竖线。
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(64);
            var t0 = 1_000_000L;
            for (var i = 0; i < 20; i++) buffer.Append(t0 + i * 1000, 50, true);

            var plot = SinglePlot(buffer, min: 0, max: 100);
            plot.WindowMs = 10_000;
            plot.ViewEndMs = t0 + 9_000;   // 只看到 t0..t0+9s，之后 10 秒的样本在窗外

            var plan = plot.BuildTrendPlan(188, 56)!.Value;

            plan.TotalPointCount.Should().Be(10,
                "窗外（晚于右端）的样本一个都不能画");
            foreach (var segment in plan.Lines[0].Segments)
                segment.MaxX.Should().BeLessThanOrEqualTo(188,
                    "所有点必须落在绘图区内");
        });
    }

    [Fact]
    public void Future_Samples_Appended_After_Zoom_Do_Not_Change_The_Plan()
    {
        // P0-3 的另一面：缩放冻结窗口后，新追加的样本不该让画面继续变。
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(64);
            var t0 = 1_000_000L;
            for (var i = 0; i < 10; i++) buffer.Append(t0 + i * 1000, 50, true);

            var plot = SinglePlot(buffer, min: 0, max: 100);
            plot.WindowMs = 5_000;
            plot.ViewEndMs = t0 + 4_000;

            var before = plot.BuildTrendPlan(188, 56)!.Value.TotalPointCount;

            for (var i = 10; i < 20; i++) buffer.Append(t0 + i * 1000, 50, true);
            var after = plot.BuildTrendPlan(188, 56)!.Value.TotalPointCount;

            after.Should().Be(before, "冻结窗口后新样本不该进入画面");
        });
    }

    [Fact]
    public void Right_Click_Without_Drag_Does_Not_Handle_MouseUp()
    {
        // P0-10：右键单击（没移动）必须让事件继续冒泡，否则卡片菜单被吞。
        RunSta(() =>
        {
            var plot = SinglePlot(FilledBuffer(), min: 0, max: 100);
            var (window, _) = Host(plot);
            try
            {
                var down = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
                    { RoutedEvent = UIElement.MouseRightButtonDownEvent };
                plot.RaiseEvent(down);

                var up = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
                    { RoutedEvent = UIElement.MouseRightButtonUpEvent };
                plot.RaiseEvent(up);

                up.Handled.Should().BeFalse(
                    "没拖动的右键单击必须让 ContextMenuService 收到 up，否则菜单弹不出来");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Right_Drag_Handles_MouseUp()
    {
        // P0-10 的反面：真的拖了就要吃掉 up，否则拖完立刻弹菜单盖住结果。
        RunSta(() =>
        {
            var plot = SinglePlot(FilledBuffer(), min: 0, max: 100);
            var (window, _) = Host(plot);
            try
            {
                plot.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
                    { RoutedEvent = UIElement.MouseRightButtonDownEvent });
                // 离屏窗口的合成 MouseMove 拿不到真实坐标，用内部入口模拟「鼠标真的移动了」——
                // 它走的是与 OnMouseMove 相同的 _hasPanned 判定。
                plot.ApplyPanForTests(50);

                var up = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
                    { RoutedEvent = UIElement.MouseRightButtonUpEvent };
                plot.RaiseEvent(up);

                up.Handled.Should().BeTrue("拖动结束后必须吃掉 up，否则菜单盖住平移结果");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Cursor_Draws_A_Vertical_Line_At_CursorX()
    {
        // P0-11：验收 #18 的判据是「竖线跟随鼠标」。没有游标时不画，有游标时画在 CursorX。
        RunSta(() =>
        {
            var plot = SinglePlot(FilledBuffer(), min: 0, max: 100);
            plot.DisplayState = BenchDisplayState.Normal;

            plot.BuildTrendPlan(188, 56)!.Value.CursorLineX.Should().BeNull(
                "没有游标时不画竖线");

            plot.CursorX = 120;
            plot.BuildTrendPlan(188, 56)!.Value.CursorLineX.Should().Be(120,
                "有游标时必须给出竖线位置，否则用户不知道读数对应哪一刻");
        });
    }

    [Fact]
    public void Cursor_Line_Is_Clamped_Into_Plot_Area()
    {
        RunSta(() =>
        {
            var plot = SinglePlot(FilledBuffer(), min: 0, max: 100);
            plot.CursorX = 9999;

            plot.BuildTrendPlan(188, 56)!.Value.CursorLineX.Should().Be(188,
                "游标跑出控件时竖线夹在右边界，不能画到邻居卡片上");
        });
    }

    [Fact]
    public void Zoom_Clamps_Window_Into_Data_Range()
    {
        // P0-12：只有 5 秒数据时在最左端放大，窗口不能整体落到数据之外。
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(64);
            var t0 = 1_000_000L;
            for (var i = 0; i < 6; i++) buffer.Append(t0 + i * 1000, 50, true);

            var plot = SinglePlot(buffer, min: 0, max: 100);
            plot.WindowMs = 30_000;
            plot.ViewEndMs = null;   // 跟随最新

            for (var i = 0; i < 10; i++) plot.ApplyWheelAt(0, delta: 120);

            var (start, end) = plot.VisibleWindow();
            var oldest = t0;
            var latest = t0 + 5_000;

            // 窗口必须至少压着数据区间的一部分，否则用户看到一片空白还以为坏了。
            start.Should().BeLessThanOrEqualTo(latest, "窗口左端不得越过最新样本");
            end.Should().BeGreaterThanOrEqualTo(oldest, "窗口右端不得早于最旧样本");
        });
    }

    [Fact]
    public void Pan_Actually_Moves_The_Window()
    {
        // P0-19：原测试在 PanBy 空实现下也绿。这条先断言平移真的发生了。
        RunSta(() =>
        {
            var plot = SinglePlot(FilledBuffer(), min: 0, max: 100);
            plot.WindowMs = 5_000;
            plot.ViewEndMs = 995_000;   // 先固定到历史位置

            var before = plot.VisibleWindow();
            // 往右拖 = 内容右移 = 看到更早的数据 = 右端变小。
            plot.PanBy(100);
            var after = plot.VisibleWindow();

            after.End.Should().BeLessThan(before.End, "往右拖必须让右端变小");
            after.Start.Should().BeLessThan(before.Start);
        });
    }

    [Fact]
    public void Plan_Allocation_Scales_Linearly_Not_Quadratically()
    {
        RunSta(() =>
        {
            var single = MultiLinePlot(1);
            var quad = MultiLinePlot(4);
            single.BuildTrendPlan(188, 56);   // 预热：让复用数组扩到 Capacity
            quad.BuildTrendPlan(188, 56);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var b0 = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 100; i++) single.BuildTrendPlan(188, 56);
            var b1 = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 100; i++) quad.BuildTrendPlan(188, 56);
            var b2 = GC.GetAllocatedBytesForCurrentThread();

            var singleCost = b1 - b0;
            var quadCost = b2 - b1;
            quadCost.Should().BeLessThan(singleCost * 4 + 200_000,
                "四条线的分配不得超过单线的四倍加固定容差；测绝对值是否为 0 做不到，也不该测");
        });
    }
}
