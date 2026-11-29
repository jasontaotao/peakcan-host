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
