using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FluentAssertions;
using PeakCan.Host.App.Controls.Bench;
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

                // Window.Deactivated 不是 RoutedEvent，无法用 RaiseEvent 触发；
                // 离屏窗口也没有真实激活状态。直接调控件的宿窗口失活处理，
                // 与生产路径（Window.Deactivated 订阅）调的是同一个方法。
                gauge.OnHostWindowDeactivatedForTests();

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
}
