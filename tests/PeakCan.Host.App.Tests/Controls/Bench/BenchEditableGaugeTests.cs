using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FluentAssertions;
using PeakCan.Host.App.Controls.Bench;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Tests.Collections;
using Xunit;

namespace PeakCan.Host.App.Tests.Controls.Bench;

/// <summary>
/// 可编辑表盘/填充条的锁定态行为。
/// <para>
/// <b>为什么这些测试要分三层断言</b>（这是本项目反复踩过的坑）：
/// </para>
/// <list type="number">
/// <item>先证明控件在锁定态<b>真的能收到鼠标事件</b>（命中测试通过）。若控件根本不可命中，
/// 「拖拽不改值」必然成立，但成立的原因是事件没到，不是守卫生效——测试假绿。</item>
/// <item>再证明<b>解锁后同样的手势真的会改值</b>。若解锁也不改值，说明拖拽路径本身没接通，
/// 锁定的断言同样证明不了什么。</item>
/// <item>最后才断言<b>锁定态不改值</b>。</item>
/// </list>
/// <para>
/// 反向验证：删掉 <c>if (!IsUnlocked) return;</c> 后第 3 层必须变红。若不变红，说明前两层
/// 没测到真正的交互路径，整组测试都是装饰。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public class BenchEditableGaugeTests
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

    private static Window Host(FrameworkElement element, double width = 188, double height = 64)
    {
        var window = new Window
        {
            Content = element, Width = width + 20, Height = height + 40,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false,
            Left = -2000, Top = -2000,
        };
        window.Show();
        element.UpdateLayout();
        Pump();
        return window;
    }

    [Fact]
    public void ValueAtPoint_Clamps_To_Range()
    {
        RunSta(() =>
        {
            var gauge = new BenchEditableGauge { Width = 188, Height = 64, Minimum = 0, Maximum = 100 };
            var window = Host(gauge);
            try
            {
                gauge.ValueAtPoint(new Point(-500, 64)).Should().Be(0, "拖出左边界必须夹到最小值");
                gauge.ValueAtPoint(new Point(500, 64)).Should().Be(100, "拖出右边界必须夹到最大值");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void ValueAtPoint_Left_Half_Is_Below_Midpoint_And_Right_Half_Above()
    {
        RunSta(() =>
        {
            var gauge = new BenchEditableGauge { Width = 188, Height = 64, Minimum = 0, Maximum = 100 };
            var window = Host(gauge);
            try
            {
                // 半圆：圆心在底边中点。左端点 = 最小值，右端点 = 最大值，顶点 = 中值。
                var centerX = gauge.ActualWidth / 2;
                gauge.ValueAtPoint(new Point(centerX - 40, 64)).Should().BeLessThan(50);
                gauge.ValueAtPoint(new Point(centerX + 40, 64)).Should().BeGreaterThan(50);
                gauge.ValueAtPoint(new Point(centerX, 4)).Should().BeApproximately(50, 1,
                    "顶点对应半程，容差 1 是像素取整");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Locked_Control_Has_No_Mouse_Capture()
    {
        RunSta(() =>
        {
            var gauge = new BenchEditableGauge
            {
                Width = 188, Height = 64, Minimum = 0, Maximum = 100, IsUnlocked = false,
            };
            var window = Host(gauge);
            try
            {
                gauge.IsMouseCaptured.Should().BeFalse("锁定态不得安装鼠标捕获");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Control_Is_Hit_Testable_Across_Its_Whole_Area()
    {
        // 层 1：锁定态「拖拽不改值」只有在鼠标事件真的能到达控件时才有意义。
        RunSta(() =>
        {
            var gauge = new BenchEditableGauge
            {
                Width = 188, Height = 64, Minimum = 0, Maximum = 100, IsUnlocked = false,
            };
            var window = Host(gauge);
            try
            {
                gauge.InputHitTest(new Point(gauge.ActualWidth / 2, gauge.ActualHeight / 2))
                    .Should().BeSameAs(gauge, "表盘中央必须可命中，否则锁定断言假绿");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Unlocked_Control_Changes_Value_On_Drag()
    {
        // 层 2：解锁后同样的手势必须真的改值。若这条红，下面那条锁定断言没有意义。
        RunSta(() =>
        {
            var gauge = new BenchEditableGauge
            {
                Width = 188, Height = 64, Minimum = 0, Maximum = 100, Value = 25, IsUnlocked = true,
            };
            var window = Host(gauge);
            try
            {
                var before = gauge.Value;
                var target = new Point(gauge.ActualWidth - 10, gauge.ActualHeight);

                gauge.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
                // 真实拖拽需要位置，RaiseEvent 构造的事件拿不到真实坐标；
                // 直接走控件内部的换算入口，等价于「鼠标在该点按下」。
                gauge.ApplyPointer(target);

                gauge.Value.Should().BeGreaterThan(before, "解锁后往右拖必须增大值");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Locked_Control_Does_Not_Change_Value_On_Full_Drag()
    {
        // 层 3：锁定态同样的手势不得改值。
        RunSta(() =>
        {
            var gauge = new BenchEditableGauge
            {
                Width = 188, Height = 64, Minimum = 0, Maximum = 100, Value = 25, IsUnlocked = false,
            };
            var window = Host(gauge);
            try
            {
                var target = new Point(gauge.ActualWidth - 10, gauge.ActualHeight);

                gauge.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
                gauge.ApplyPointer(target);

                gauge.Value.Should().Be(25, "未解锁时完整拖拽手势不得改值");
                gauge.IsMouseCaptured.Should().BeFalse();
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Locked_Control_Ignores_Real_Mouse_Move_Without_Capture()
    {
        // P0-24：旧测试只调 ApplyPointer（测试钩子），绕过了 OnMouseMove 里的
        // 「!IsUnlocked || !IsMouseCaptured 早退」这第二道守卫。删掉那个早退它照样绿。
        // 这条走真实的 MouseMove 路由：控件没捕获时事件仍会冒泡到它，
        // 只要守卫在，值就不该动。
        RunSta(() =>
        {
            var gauge = new BenchEditableGauge
            {
                Width = 188, Height = 64, Minimum = 0, Maximum = 100, Value = 25, IsUnlocked = true,
            };
            var window = Host(gauge);
            try
            {
                // 关键前置：解锁但**不**捕获（模拟「按下没发生就收到 Move」，
                // 例如捕获被别的元素抢走后仍收到 Move 的竞态窗口）。
                gauge.IsUnlocked.Should().BeTrue("前置条件：解锁");
                gauge.IsMouseCaptured.Should().BeFalse("前置条件：未捕获");

                var before = gauge.Value;
                var source = PresentationSource.FromVisual(gauge);
                source.Should().NotBeNull("前置条件：控件在可视树里");
                gauge.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0)
                    { RoutedEvent = UIElement.MouseMoveEvent });

                gauge.Value.Should().Be(before,
                    "未捕获时的 Move 必须早退，否则捕获被抢走后仍会偷偷改值");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Bar_ValueAtPoint_Maps_X_Linearly()
    {
        RunSta(() =>
        {
            var bar = new BenchEditableBar { Width = 188, Height = 28, Minimum = 0, Maximum = 100 };
            var window = Host(bar, height: 28);
            try
            {
                bar.ValueAtPoint(new Point(0, 14)).Should().Be(0);
                bar.ValueAtPoint(new Point(188, 14)).Should().Be(100);
                bar.ValueAtPoint(new Point(94, 14)).Should().BeApproximately(50, 1);
                bar.ValueAtPoint(new Point(-100, 14)).Should().Be(0, "拖出左边界夹到最小值");
                bar.ValueAtPoint(new Point(400, 14)).Should().Be(100, "拖出右边界夹到最大值");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Locked_Bar_Does_Not_Change_Value_On_Full_Drag()
    {
        RunSta(() =>
        {
            var bar = new BenchEditableBar
            {
                Width = 188, Height = 28, Minimum = 0, Maximum = 100, Value = 25, IsUnlocked = false,
            };
            var window = Host(bar, height: 28);
            try
            {
                bar.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
                bar.ApplyPointer(new Point(180, 14));

                bar.Value.Should().Be(25, "未解锁时不得改值");
            }
            finally { window.Close(); }
        });
    }

    // ---- 解锁生命周期与五路自动锁回（phase2 §7.2）----

    [Fact]
    public void Unlocked_Drag_Captures_Mouse()
    {
        RunSta(() =>
        {
            var gauge = new BenchEditableGauge
            {
                Width = 188, Height = 64, Minimum = 0, Maximum = 100, IsUnlocked = true,
            };
            var window = Host(gauge);
            try
            {
                gauge.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = UIElement.MouseLeftButtonDownEvent });

                gauge.IsMouseCaptured.Should().BeTrue("解锁拖拽必须真的捕获，否则拖出控件就丢手势");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Lock_Releases_Capture_And_Clears_Flag()
    {
        RunSta(() =>
        {
            var gauge = new BenchEditableGauge
            {
                Width = 188, Height = 64, Minimum = 0, Maximum = 100, IsUnlocked = true,
            };
            var window = Host(gauge);
            try
            {
                gauge.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
                gauge.IsMouseCaptured.Should().BeTrue("前置条件：已捕获");

                gauge.Lock();

                gauge.IsMouseCaptured.Should().BeFalse("锁回必须释放捕获");
                gauge.IsUnlocked.Should().BeFalse();
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Unloaded_Locks_Back()
    {
        // 路径 1/5：控件被移出视觉树（换模板、卡片被删、面板关闭）。
        RunSta(() =>
        {
            var gauge = new BenchEditableGauge
            {
                Width = 188, Height = 64, Minimum = 0, Maximum = 100, IsUnlocked = true,
            };
            var window = Host(gauge);
            try
            {
                gauge.IsUnlocked.Should().BeTrue("前置条件");

                window.Content = null;   // 触发 Unloaded
                Pump();

                gauge.IsUnlocked.Should().BeFalse("控件被移出树时必须锁回，否则捕获泄漏");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Escape_Locks_Back()
    {
        // 路径 2/5：Esc。
        RunSta(() =>
        {
            var gauge = new BenchEditableGauge
            {
                Width = 188, Height = 64, Minimum = 0, Maximum = 100, IsUnlocked = true,
            };
            var window = Host(gauge);
            try
            {
                var source = PresentationSource.FromVisual(gauge);
                source.Should().NotBeNull("前置条件：控件必须在可视树里");
                gauge.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source!, 0, Key.Escape)
                    { RoutedEvent = UIElement.PreviewKeyDownEvent });

                gauge.IsUnlocked.Should().BeFalse("Esc 必须锁回");
            }
            finally { window.Close(); }
        });
    }

    /// <summary>
    /// 真的触发宿窗口的 <see cref="Window.Deactivated"/> 事件。
    /// <para>
    /// 这是普通 CLR 事件（不是 RoutedEvent），<c>RaiseEvent</c> 抛不到它；离屏窗口也没有
    /// 真实的激活状态可以切换。用反射取它的后备委托并调用——这样测的是<b>订阅本身</b>：
    /// 控件若没挂上 <c>Deactivated += ...</c>，这里拿到的委托是 null，测试必然红。
    /// 直接调控件的失活处理方法（旧写法）做不到这一点：删掉订阅照样绿（终审 P0-20）。
    /// </para>
    /// </summary>
    private static void RaiseWindowDeactivated(Window window)
    {
        // Window.Deactivated 是普通 CLR 事件（不是 RoutedEvent），RaiseEvent 抛不到它；
        // 但它由 protected virtual OnDeactivated 触发。用一个转发子类走这条真实路径：
        // 控件若没真的挂上 Deactivated 订阅，事件发出去也无人响应，测试必然红。
        var fire = typeof(Window).GetMethod("OnDeactivated",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        fire.Should().NotBeNull("Window.OnDeactivated 必须存在，否则这条路径无从触发");
        fire!.Invoke(window, new object[] { EventArgs.Empty });
    }

    [Fact]
    public void Window_Deactivation_Locks_Back()
    {
        // 路径 3/5：窗口失活（用户切到别的程序，回来时控件不该还是解锁的）。
        RunSta(() =>
        {
            var gauge = new BenchEditableGauge
            {
                Width = 188, Height = 64, Minimum = 0, Maximum = 100, IsUnlocked = true,
            };
            var window = Host(gauge);
            try
            {
                gauge.IsUnlocked.Should().BeTrue("前置条件");

                RaiseWindowDeactivated(window);

                gauge.IsUnlocked.Should().BeFalse("窗口失活必须锁回");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Disabling_Control_Locks_Back()
    {
        // 路径 4/5：控件被禁用（卡片失配、DBC 重载后不可发送）。
        RunSta(() =>
        {
            var gauge = new BenchEditableGauge
            {
                Width = 188, Height = 64, Minimum = 0, Maximum = 100, IsUnlocked = true,
            };
            var window = Host(gauge);
            try
            {
                gauge.IsUnlocked.Should().BeTrue("前置条件");

                gauge.IsEnabled = false;

                gauge.IsUnlocked.Should().BeFalse("控件被禁用必须锁回");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Bar_Unloaded_Locks_Back()
    {
        // 填充条同构：两条锁回路径各守一条，避免只在一个控件里实现。
        RunSta(() =>
        {
            var bar = new BenchEditableBar
            {
                Width = 188, Height = 28, Minimum = 0, Maximum = 100, IsUnlocked = true,
            };
            var window = Host(bar, height: 28);
            try
            {
                window.Content = null;
                Pump();

                bar.IsUnlocked.Should().BeFalse();
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Bar_Escape_Locks_Back()
    {
        RunSta(() =>
        {
            var bar = new BenchEditableBar
            {
                Width = 188, Height = 28, Minimum = 0, Maximum = 100, IsUnlocked = true,
            };
            var window = Host(bar, height: 28);
            try
            {
                var source = PresentationSource.FromVisual(bar);
                source.Should().NotBeNull("前置条件");
                bar.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source!, 0, Key.Escape)
                    { RoutedEvent = UIElement.PreviewKeyDownEvent });

                bar.IsUnlocked.Should().BeFalse();
            }
            finally { window.Close(); }
        });
    }

    // ---- 终审回归：抬手锁回、丢捕获锁回、卸载解绑（P0-7/8/21）----

    [Fact]
    public void Mouse_Up_Locks_Back()
    {
        // 五条锁回路径里的第一条，之前完全没有测试。
        RunSta(() =>
        {
            var gauge = new BenchEditableGauge
            {
                Width = 188, Height = 64, Minimum = 0, Maximum = 100, IsUnlocked = true,
            };
            var window = Host(gauge);
            try
            {
                gauge.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
                gauge.IsUnlocked.Should().BeTrue("前置条件：拖拽中仍解锁");

                gauge.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = UIElement.MouseLeftButtonUpEvent });

                gauge.IsUnlocked.Should().BeFalse("抬手必须锁回");
                gauge.IsMouseCaptured.Should().BeFalse("抬手必须释放捕获");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Lost_Mouse_Capture_Locks_Back()
    {
        // P0-7：捕获被别的元素抢走时，MouseLeftButtonUp 不会再到达控件，
        // 不处理就会留下一个仍然解锁的编辑态。
        RunSta(() =>
        {
            var gauge = new BenchEditableGauge
            {
                Width = 188, Height = 64, Minimum = 0, Maximum = 100, IsUnlocked = true,
            };
            var window = Host(gauge);
            try
            {
                gauge.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
                gauge.IsMouseCaptured.Should().BeTrue("前置条件：已捕获");

                // 模拟被别的元素抢走捕获。
                Mouse.Capture(null);

                gauge.IsUnlocked.Should().BeFalse("捕获丢失必须锁回");
                gauge.IsMouseCaptured.Should().BeFalse();
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Unloaded_Releases_Host_Window_Subscription()
    {
        // P0-8：Unloaded 只 Lock 不解绑时，主窗口的 Deactivated 会一直持有已卸载的控件。
        // 反复切形态/删卡就是逐次泄漏，直到窗口关闭。
        RunSta(() =>
        {
            var gauge = new BenchEditableGauge
            {
                Width = 188, Height = 64, Minimum = 0, Maximum = 100,
            };
            var window = Host(gauge);
            try
            {
                gauge.IsHookedToHostWindowForTests.Should().BeTrue("前置条件：加载后已挂窗口");

                window.Content = null;
                Pump();

                gauge.IsHookedToHostWindowForTests.Should().BeFalse(
                    "卸载必须解绑，否则窗口一直持有这个控件");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Shrinking_Maximum_Clamps_Existing_Value()
    {
        // P1-14：DBC 重载把最大值从 100 改到 50 时，值不能停在 80。
        // 指针视觉上会被 AngleFor 夹住，但 VM 里仍是 80，下一次武装按 80 编码会失败。
        RunSta(() =>
        {
            var gauge = new BenchEditableGauge { Minimum = 0, Maximum = 100, Value = 80 };

            gauge.Maximum = 50;

            gauge.Value.Should().Be(50, "量程缩小后旧值必须重新夹取");
        });
    }

    [Fact]
    public void Shrinking_Maximum_Clamps_Bar_Value()
    {
        RunSta(() =>
        {
            var bar = new BenchEditableBar { Minimum = 0, Maximum = 100, Value = 80 };

            bar.Maximum = 50;

            bar.Value.Should().Be(50);
        });
    }

    [Fact]
    public void Value_Is_Clamped_To_Range_When_Set_Directly()
    {
        // 拖拽换算已夹取；这条守「外部（绑定/代码）写入越界值」时也不出界。
        RunSta(() =>
        {
            var gauge = new BenchEditableGauge { Minimum = 0, Maximum = 100 };
            gauge.Value = 250;
            gauge.Value.Should().Be(100);
            gauge.Value = -30;
            gauge.Value.Should().Be(0);
        });
    }

    // ---- 绘制核心复用（spec §7.1）：可编辑形态必须与只读形态同一套几何与刻度 ----

    [Fact]
    public void Editable_Gauge_Geometry_Matches_Read_Only_Gauge()
    {
        // spec §7.1 要求可编辑控件组合只读控件的绘制核心，不得另写一套换算。
        // 同尺寸同量程下圆心与半径必须逐像素相等，否则「拖到的位置」与
        // 「只读形态里指针画的位置」会不一致，用户会觉得两个控件不是同一个表盘。
        RunSta(() =>
        {
            var editable = new BenchEditableGauge { Minimum = 0, Maximum = 100, Width = 188, Height = 64 };
            var readOnly = new BenchGauge { Minimum = 0, Maximum = 100, Width = 188, Height = 64 };

            var ep = editable.BuildGaugePlan(188, 64)!.Value;
            var rp = readOnly.BuildGaugePlan(188, 64)!.Value;

            ep.Center.Should().Be(rp.Center, "圆心必须来自同一份几何计算");
            ep.Radius.Should().Be(rp.Radius, "半径必须来自同一份几何计算");
        });
    }

    [Fact]
    public void Editable_Gauge_Plan_Carries_Ticks_And_Range_Labels()
    {
        // 只读表盘有 7 条刻度（TickCount=6 → i=0..6）与两端量程文字；可编辑形态
        // 原本两者都没有——同一个卡片位置换形态时视觉退化，用户以为少画了东西。
        RunSta(() =>
        {
            var gauge = new BenchEditableGauge { Minimum = -20, Maximum = 80, Width = 188, Height = 64 };

            var plan = gauge.BuildGaugePlan(188, 64)!.Value;

            plan.TickCount.Should().Be(7, "与只读表盘一致的 7 条刻度");
            plan.MinLabel.Should().Be("-20");
            plan.MaxLabel.Should().Be("80");
            plan.MinLabelOrigin.X.Should().BeApproximately(plan.Center.X - plan.Radius - 30, 0.01);
            plan.MaxLabelOrigin.X.Should().BeApproximately(plan.Center.X + plan.Radius, 0.01);
        });
    }

    [Fact]
    public void Editable_Gauge_Actually_Renders_Ticks_And_Range_Labels()
    {
        // 上一条只断言 plan 里带着 TickCount——把绘制层的刻度循环整个删掉它照样绿。
        // 这条走真实 OnRender（入树 + UpdateLayout 触发），数实际画出的刻度与文字。
        RunSta(() =>
        {
            var gauge = new BenchEditableGauge
            {
                Width = 188, Height = 64, Minimum = -20, Maximum = 80,
            };
            var window = Host(gauge);
            try
            {
                gauge.LastTickLineCount.Should().Be(7, "必须真的画出 7 条刻度线");
                gauge.LastLabelCount.Should().Be(2, "必须真的画出两端量程文字");
                gauge.RenderCount.Should().BeGreaterThan(0, "前置条件：确实绘制过");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Editable_Gauge_Plan_Is_Null_For_Invalid_Range()
    {
        RunSta(() =>
        {
            var gauge = new BenchEditableGauge { Minimum = 5, Maximum = 5 };
            gauge.BuildGaugePlan(188, 64).Should().BeNull("量程无效时不绘制任何图形");
        });
    }

    [Fact]
    public void Editable_Bar_Plan_Matches_Read_Only_Bar_Geometry()
    {
        // 填充条同构：轨道矩形与填充宽度必须来自同一份计算。
        RunSta(() =>
        {
            var editable = new BenchEditableBar { Minimum = 0, Maximum = 100, Value = 25, Width = 188, Height = 28 };
            var readOnly = new BenchBar
            {
                Minimum = 0, Maximum = 100, Value = 25,
                DisplayState = BenchDisplayState.Normal, Width = 188, Height = 28,
            };

            var ep = editable.BuildRenderPlan(188, 28)!.Value;
            var rp = readOnly.BuildRenderPlan(188, 28)!.Value;

            ep.Track.Should().Be(rp.Track, "轨道必须来自同一份几何计算");
            ep.FillWidth.Should().Be(rp.FillWidth, "填充宽度必须来自同一份换算");
        });
    }
}
