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
    // 单位提示测试用的固定数组（CA1861：常量数组只创建一次）。
    private static readonly string[] UnitTestNames = { "SOC", "Voltage" };
    private static readonly string[] UnitTestUnits = { "%", "V" };
    private static readonly string[] NoUnitTestNames = { "Fault" };
    private static readonly string[] NoUnitTestUnits = { "" };
    private static readonly string[] ThreeLineNames = { "SOC", "Voltage", "Temp" };
    private static readonly string[] ThreeLineUnits = { "%", "V", "C" };

    /// <summary>
    /// 多线趋势控件。<paramref name="capacity"/> 默认用生产的 <see cref="BenchTrendBuffer.DefaultCapacity"/>：
    /// 用小容量（16）会让「每帧分配整条缓冲」的回归只多分配几百字节，
    /// 分配测试的容差足以放过它（终审 P0-26 的根因就是夹具把缺陷掩盖了）。
    /// </summary>
    private static BenchTrendPlot MultiLinePlot(int lineCount,
        int capacity = BenchTrendBuffer.DefaultCapacity)
    {
        var buffers = Enumerable.Range(0, lineCount)
            .Select(_ => new BenchTrendBuffer(capacity)).ToArray();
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

    // ---- 叠加线的单位（图例放不下单位，靠 ToolTip 补）----

    [Fact]
    public void Legend_Row_Carries_Unit_For_ToolTip()
    {
        // 图例只有短名 + 数值（spec §5.4：单位不进图例，否则 188px 放不下 4 行）。
        // 但叠加线没有别的地方能看单位——大号读回值与 ToolTip 都只显示主信号。
        // 所以每行要带上单位，由控件的 ToolTip 在悬停到该行时给出。
        RunSta(() =>
        {
            var plot = new BenchTrendPlot
            {
                Width = 188, Height = 56, Minimum = 0, Maximum = 100,
                Buffers = new[] { Filled(1), Filled(2) },
                SignalNames = UnitTestNames,
                SignalUnits = UnitTestUnits,
            };
            plot.DisplayState = BenchDisplayState.Normal;

            var plan = plot.BuildTrendPlan(188, 56)!.Value;

            plan.Legend.Should().HaveCount(2);
            plan.Legend[0].Unit.Should().Be("%");
            plan.Legend[1].Unit.Should().Be("V", "叠加线的单位必须能读到，否则用户只能去 DBC 里查");
        });
    }

    [Fact]
    public void Legend_Row_Unit_Is_Empty_When_Signal_Has_No_Unit()
    {
        RunSta(() =>
        {
            var plot = new BenchTrendPlot
            {
                Width = 188, Height = 56, Minimum = 0, Maximum = 100,
                Buffers = new[] { Filled(1) },
                SignalNames = NoUnitTestNames,
                SignalUnits = NoUnitTestUnits,
            };
            plot.DisplayState = BenchDisplayState.Normal;

            var plan = plot.BuildTrendPlan(188, 56)!.Value;

            plan.Legend[0].Unit.Should().BeEmpty("无单位的信号不能显示一个孤零零的空格");
        });
    }

    [Fact]
    public void Hovering_A_Legend_Row_Shows_Name_And_Unit_In_ToolTip()
    {
        // 自绘控件没有子元素，无法给每行挂 ToolTip；改为悬停时按行号设置控件自身的 ToolTip。
        // ToolTip 不含当前值：游标跟着鼠标动，值每秒变几十次，ToolTip 会不停重建闪烁。
        // 值已经在图例行里了。
        RunSta(() =>
        {
            var plot = new BenchTrendPlot
            {
                Width = 188, Height = 56, Minimum = 0, Maximum = 100,
                Buffers = new[] { Filled(1), Filled(2) },
                SignalNames = UnitTestNames,
                SignalUnits = UnitTestUnits,
            };
            plot.DisplayState = BenchDisplayState.Normal;
            var (window, _) = Host(plot);
            try
            {
                var plan = plot.BuildTrendPlan(188, 56)!.Value;
                plan.Legend.Should().HaveCount(2, "前置条件");

                // 悬停到第 2 行（叠加线 Voltage）。
                plot.ApplyLegendHoverForTests(plan.Legend[1].Top + 2);
                plot.ToolTip.Should().Be("Voltage (V)",
                    "悬停在叠加线那一行时必须能看到它的单位");

                // 悬停到第 1 行。
                plot.ApplyLegendHoverForTests(plan.Legend[0].Top + 2);
                plot.ToolTip.Should().Be("SOC (%)");

                // 移出图例区：清空，不能残留上一行的提示。
                plot.ApplyLegendHoverForTests(-50);
                plot.ToolTip.Should().BeNull("离开图例区必须清掉提示");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Legend_Row_Height_Comes_From_Measured_Text_Even_With_One_Row()
    {
        // M1：行高原本靠「相邻两行 Top 之差」推算，只有 1 行时推不出来，
        // 退回硬编码 12。大字号（DPI 缩放下真实存在）时最后一行判定边界会短一截，
        // 行尾有一段看得见却弹不出提示的死带。
        RunSta(() =>
        {
            var plot = new BenchTrendPlot
            {
                Width = 188, Height = 56, Minimum = 0, Maximum = 100,
                Buffers = new[] { Filled(1) },
                SignalNames = NoUnitTestNames,
                SignalUnits = NoUnitTestUnits,
                FontSize = 18,
            };
            plot.DisplayState = BenchDisplayState.Normal;

            var plan = plot.BuildTrendPlan(188, 56)!.Value;

            plan.Legend.Should().HaveCount(1, "前置条件：单行图例");
            plan.LegendRowHeight.Should().BeGreaterThan(12,
                "18px 字号的行高必须大于 12；停在硬编码 12 说明行高没从实测值来");
        });
    }

    [Fact]
    public void Real_Mouse_Move_Reaches_The_Legend_ToolTip_Update()
    {
        // M4：上面那条直接调 ApplyLegendHoverForTests，删掉 OnMouseMove 里的接线它照样绿。
        // 这条走真实事件路由：先放一个哨兵 ToolTip，再抛 MouseMove。
        // 离屏窗口拿不到图例内的坐标，事件会落到行外 → ToolTip 被改写成 null，
        // 这就证明 OnMouseMove 真的转发到了判定逻辑（不接线时哨兵会原样留着）。
        RunSta(() =>
        {
            var plot = new BenchTrendPlot
            {
                Width = 188, Height = 56, Minimum = 0, Maximum = 100,
                Buffers = new[] { Filled(1) },
                SignalNames = NoUnitTestNames,
                SignalUnits = NoUnitTestUnits,
            };
            plot.DisplayState = BenchDisplayState.Normal;
            var (window, _) = Host(plot);
            try
            {
                plot.BuildTrendPlan(188, 56).Should().NotBeNull("前置条件：能算出 plan");
                plot.ToolTip = "SENTINEL";

                var source = PresentationSource.FromVisual(plot);
                source.Should().NotBeNull("前置条件：控件在可视树里");
                plot.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0)
                    { RoutedEvent = UIElement.MouseMoveEvent });

                plot.ToolTip.Should().NotBe("SENTINEL",
                    "OnMouseMove 必须转发到图例判定；不接线时哨兵会原样留着");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Merged_Row_ToolTip_Lists_The_Hidden_Signals_With_Units()
    {
        // M3：退化分支里叠加线既没有名字（只画色块）也没有单位。
        // ToolTip 不受 188px 限制，正好可以把被合并的信号名与单位都列出来——
        // 否则退化形态下用户完全无从得知另外几条线是什么。
        RunSta(() =>
        {
            var plot = new BenchTrendPlot
            {
                Width = 188, Height = 56, Minimum = 0, Maximum = 100,
                Buffers = new[] { Filled(1), Filled(2), Filled(3) },
                SignalNames = ThreeLineNames,
                SignalUnits = ThreeLineUnits,
                FontSize = 18,   // 撑高行高逼出退化分支
            };
            plot.DisplayState = BenchDisplayState.Normal;
            var (window, _) = Host(plot);
            try
            {
                var plan = plot.BuildTrendPlan(188, 56)!.Value;
                plan.Legend.Should().HaveCount(2, "前置条件：已退化");
                plan.Legend[1].IsMerged.Should().BeTrue("前置条件：第二行是合并行");

                plot.ApplyLegendHoverForTests(plan.Legend[1].Top + 2);

                var tip = plot.ToolTip as string;
                tip.Should().NotBeNull("合并行必须有提示");
                tip.Should().Contain("Voltage").And.Contain("V");
                tip.Should().Contain("Temp").And.Contain("C");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void ToolTip_Omits_Parentheses_When_Unit_Is_Empty()
    {
        RunSta(() =>
        {
            var plot = new BenchTrendPlot
            {
                Width = 188, Height = 56, Minimum = 0, Maximum = 100,
                Buffers = new[] { Filled(1) },
                SignalNames = NoUnitTestNames,
                SignalUnits = NoUnitTestUnits,
            };
            plot.DisplayState = BenchDisplayState.Normal;
            var (window, _) = Host(plot);
            try
            {
                plot.ApplyLegendHoverForTests(2);
                plot.ToolTip.Should().Be("Fault", "无单位时不能显示 `Fault ()`");
            }
            finally { window.Close(); }
        });
    }

    private static BenchTrendBuffer Filled(double value)
    {
        var buffer = new BenchTrendBuffer(16);
        for (var i = 0; i < 5; i++) buffer.Append(i * 100L, value, true);
        return buffer;
    }

    [Fact]
    public void Legend_Rows_Reserve_A_Fixed_Value_Column_And_Cap_Name_Width()
    {
        // spec §5.4：左侧短名按剩余空间截断（CharacterEllipsis），右侧值右对齐且列宽固定。
        // 名字必须有一个小于可用宽度的上限，否则长信号名会把值列顶出可视区。
        RunSta(() =>
        {
            var plot = MultiLinePlot(lineCount: 4);
            var plan = plot.BuildTrendPlan(188, 56)!.Value;

            plan.LegendValueColumnWidth.Should().BeGreaterThan(0, "值列必须有固定宽度");
            plan.LegendNameMaxWidth.Should().BeGreaterThan(0);
            (plan.LegendNameMaxWidth + plan.LegendValueColumnWidth).Should().BeLessThan(188,
                "名字 + 值列不得超出绘图区宽度");
            plan.LegendNameMaxWidth.Should().BeLessThan(188,
                "名字宽度必须有上限，否则长名字会挤掉值列");
        });
    }

    [Fact]
    public void Legend_Degrades_To_Main_Row_Plus_Merged_Marker_Row()
    {
        // spec §5.4：4 行放不下时固定退化为「主信号完整一行 + 其余线合并成一行彩色短标记」。
        // 用字号撑高行高（FontSize 是公开 DP，125%/150% DPI 缩放下真实会发生），
        // 而不是用控件高度——188×56 是写死的，height=10 那条路径在生产中不可达（终审 P0-25）。
        RunSta(() =>
        {
            var plot = MultiLinePlot(lineCount: 4);
            plot.FontSize = 18;   // 行高约 24px → 56px 只放得下 2 行，4 行放不下

            var plan = plot.BuildTrendPlan(188, 56)!.Value;

            plan.Legend.Should().HaveCount(2, "退化形态 = 主信号完整一行 + 其余合并一行");
            plan.Legend[0].IsMerged.Should().BeFalse("第一行是完整的主信号");
            plan.Legend[0].Name.Should().Be("S0");
            plan.Legend[0].Value.Should().NotBeNullOrEmpty("主信号行仍要显示读数");
            plan.Legend[1].IsMerged.Should().BeTrue("第二行是其余线的合并标记");
            plan.Legend[1].MergedBrushes.Should().HaveCount(3, "S1/S2/S3 三个色块");
        });
    }

    [Fact]
    public void Legend_Keeps_Only_Main_Row_When_Even_Two_Rows_Do_Not_Fit()
    {
        // 退化到 2 行都放不下时，只留主信号一行——不能画到卡片外面去。
        RunSta(() =>
        {
            var plot = MultiLinePlot(lineCount: 4);
            plot.FontSize = 30;   // 行高约 40px → 56px 只放得下 1 行

            var plan = plot.BuildTrendPlan(188, 56)!.Value;

            plan.Legend.Should().HaveCount(1);
            plan.Legend[0].Name.Should().Be("S0");
            plan.Legend[0].IsMerged.Should().BeFalse();
        });
    }

    [Fact]
    public void Legend_Shows_All_Rows_At_Default_Font_On_Real_Card_Size()
    {
        // 前置证伪：默认 9px 字号下 188×56 必须放得下 4 行。
        // 若这条红，上面两条退化测试测的就不是「放不下」，而是「永远放不下」。
        RunSta(() =>
        {
            var plot = MultiLinePlot(lineCount: 4);
            var plan = plot.BuildTrendPlan(188, 56)!.Value;

            plan.Legend.Should().HaveCount(4, "188×56 + 9px 是 spec 给出的实测布局");
            plan.Legend.Should().OnlyContain(r => !r.IsMerged);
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
        // P0-26：旧容差 ×4 + 200 KB 足以放过「每条线每帧分配整条缓冲」——
        // 4 线 × 1024 × 24 B × 100 次 ≈ 9.8 MB，而 4 × 单线 + 200 KB 的上界本身也很大。
        // 收紧为：4 线的**每帧**分配不得超过单线每帧的 4 倍 + 8 KB。
        // 8 KB 是几何与列表对象级别的余量；整表分配会以 MB 计，差三个数量级。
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

            var singlePerFrame = (b1 - b0) / 100;
            var quadPerFrame = (b2 - b1) / 100;
            quadPerFrame.Should().BeLessThan(singlePerFrame * 4 + 8_000,
                "四条线的每帧分配不得超过单线的四倍加 8 KB；整表分配会以 MB 计");
        });
    }

    [Fact]
    public void Legend_Rebuilds_At_Most_One_Text_Per_Line_Per_Frame()
    {
        // Minor-1：spec §5.4 的预算是「每帧最多重建 4 条 FormattedText」（4 行）。
        // 实现按「名字 + 值」分列会变成 8 条。名字是固定短串，走缓存后应回到 4 条。
        // 这条走真实 OnRender，所以数的是绘制期实际新建的文本条数。
        RunSta(() =>
        {
            var plot = MultiLinePlot(4);
            plot.DisplayState = BenchDisplayState.Normal;
            var (window, _) = Host(plot);
            try
            {
                var rendersBefore = plot.RenderCount;
                var buildsBefore = plot.LegendTextBuildCount;

                // 强制重绘一次，数这一帧新建的文本条数。
                plot.InvalidateVisual();
                plot.UpdateLayout();
                Pump();

                var frames = plot.RenderCount - rendersBefore;
                frames.Should().BeGreaterThan(0, "前置条件：必须真的重绘了，否则下面的计数是空的");
                var perFrame = (plot.LegendTextBuildCount - buildsBefore) / frames;
                perFrame.Should().BeLessThanOrEqualTo(4,
                    "4 行 × 每行最多 1 条（值）文本；名字若每帧重建会到 8");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Steady_State_Plan_Does_Not_Reallocate_Buffers()
    {
        // P0-26 的真正判据：上面那条测的是「线性 vs 二次」，而「每帧分配整条缓冲」
        // 本身就是线性的——收紧倍数抓不到它（实测：把 CopyLine 改成每次 new 后它照样绿）。
        // 稳态的正确契约是「复用数组预热后不再分配」。用生产默认容量（1024 → 24 KB/条），
        // 每帧整表分配在这里是 4 × 24 KB = 96 KB，与零分配差两个数量级。
        RunSta(() =>
        {
            var plot = MultiLinePlot(4);   // 默认容量 1024，与生产一致
            // 预热两轮：第一轮让复用数组扩到 Capacity，之后必须完全不分配。
            plot.BuildTrendPlan(188, 56);
            plot.BuildTrendPlan(188, 56);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 100; i++) plot.BuildTrendPlan(188, 56);
            var after = GC.GetAllocatedBytesForCurrentThread();

            var perFrame = (after - before) / 100;
            // 阈值依据（实测）：图例每帧重建 2 条 FormattedText，约 7.5 KB——spec §5.4
            // 明确说图例文字不进缓存，这部分是被接受的。而「每帧 new 整条缓冲」是
            // 4 × 1024 × 24 B ≈ 98 KB。取 20 KB 能分开两者，且离实际值有 2.6 倍余量。
            perFrame.Should().BeLessThan(20_000,
                "稳态不得每帧重新分配整条缓冲（4 线约 98 KB/帧）；图例文字约 7.5 KB 属 spec §5.4 接受范围");
        });
    }

    [Fact]
    public void Cursor_Value_Lookup_Does_Not_Allocate_Per_Call()
    {
        // P0-16：游标每帧对每条线调一次 ValueAt，而 ValueAt 每次 new 一整条缓冲数组。
        // 4 线 × 30 Hz 下就是每秒 120 次整表分配（Capacity 1024 → 每帧约 24 KB）。
        // spec §8.4 只承诺「样本拷贝零分配」，但这条路径根本不该拷贝：
        // 求最近时间戳只需要顺序扫描，用缓冲自己的索引访问即可。
        RunSta(() =>
        {
            var plot = MultiLinePlot(4);
            plot.WindowMs = 30_000;
            plot.BuildTrendPlan(188, 56);   // 预热

            var t = plot.TimeAtX(94);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 200; i++)
            {
                plot.ValueAt(0, t);
                plot.ValueAt(1, t);
                plot.ValueAt(2, t);
                plot.ValueAt(3, t);
            }
            var after = GC.GetAllocatedBytesForCurrentThread();

            // 800 次查询的分配必须接近 0。容差 8 KB 只够放装箱/枚举器级别的噪声；
            // 每帧分配整条缓冲时这里是 800 × 24 KB ≈ 19 MB，差三个数量级。
            (after - before).Should().BeLessThan(8_000,
                "游标读数路径不得每次调用分配整条缓冲数组");
        });
    }

    [Fact]
    public void Pan_Does_Not_Allocate_Per_Call()
    {
        // PanBy → ClampViewEnd → 每条线调 EarliestTimestamp + LatestTimestamp，
        // 各 new 一条缓冲数组。拖动一秒 60 帧 × 4 线 × 2 次 = 480 次整表分配。
        RunSta(() =>
        {
            var plot = MultiLinePlot(4);
            plot.BuildTrendPlan(188, 56);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 200; i++) plot.PanBy(1);
            var after = GC.GetAllocatedBytesForCurrentThread();

            (after - before).Should().BeLessThan(8_000,
                "平移路径不得每次调用分配整条缓冲数组");
        });
    }
}
