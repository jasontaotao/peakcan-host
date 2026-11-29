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
