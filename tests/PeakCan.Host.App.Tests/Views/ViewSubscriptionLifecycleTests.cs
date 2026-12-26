using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FluentAssertions;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.TestKit;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// 2b 复审 Minor：视图的订阅必须与可视树生命周期对称。
/// <para>
/// AvalonDock 浮动/停回、Tab 切换都会触发 <c>Unloaded → Loaded</c>。退订漏一处，
/// 单例 VM 就会越积越多的历史视图委托（视图无法回收，事件重复触发）。
/// 这几条用真实可视树验证「卸载后不再响应、重新加载后恢复」。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class ViewSubscriptionLifecycleTests
{
    private static void RunSta(Action body)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try { LeakedApplicationReset.RunWithTokenResources(body); }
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
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static Signal Sig(string name)
        => new(name, StartBit: 0, Length: 8, Order: ByteOrder.LittleEndian,
               ValueType: PeakCan.HIL.Core.Dbc.ValueType.Unsigned, Factor: 1.0, Offset: 0.0,
               Min: 0, Max: 0, Unit: "", Receivers: Array.Empty<string>(),
               IsMultiplexor: false, IsMultiplexed: false, MultiplexValue: null);

    private static Message Msg(uint id, string name, params Signal[] signals)
        => new(id, name, Dlc: 8, Sender: "ECU1", Signals: signals,
               IsMultiplexed: false, MultiplexorSignalIndex: null);

    private static CanFrame Frame(uint id, byte value)
        => new(new CanId(id, FrameFormat.Standard), new[] { value }, FrameFlags.None,
               new ChannelId(0x51), Timestamp.FromMicroseconds(1_000_000UL));

    private static DataGrid FindGrid(DependencyObject root)
    {
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            if (node is DataGrid g) return g;
            for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(node); i++)
                queue.Enqueue(System.Windows.Media.VisualTreeHelper.GetChild(node, i));
        }
        throw new InvalidOperationException("视图里找不到 DataGrid");
    }

    /// <summary>
    /// 反复卸载/重载后，写一次 VM 选中只应驱动一次表格选中——不能因重复订阅而叠加。
    /// </summary>
    [Fact]
    public void Repeated_Unload_Load_Does_Not_Duplicate_Trace_Subscriptions()
    {
        RunSta(() =>
        {
            var vm = new TraceViewModel();
            vm.AppendBatchCore(new[]
            {
                new CanFrame(new CanId(0x100, FrameFormat.Standard), new byte[] { 0x01 },
                             FrameFlags.None, new ChannelId(0x51),
                             Timestamp.FromMicroseconds(1_000_000UL)),
                new CanFrame(new CanId(0x200, FrameFormat.Standard), new byte[] { 0x02 },
                             FrameFlags.None, new ChannelId(0x51),
                             Timestamp.FromMicroseconds(2_000_000UL)),
            });

            var view = new TraceView { DataContext = vm };
            var window = new Window
            {
                Content = view, Width = 800, Height = 500,
                WindowStyle = WindowStyle.None, ShowInTaskbar = false,
                Left = -2000, Top = -2000,
            };
            window.Show();
            view.UpdateLayout();
            Pump();

            // 反复摘出/放回可视树三次（模拟切 Tab / 浮动停回）
            for (var i = 0; i < 3; i++)
            {
                window.Content = null;
                Pump();
                window.Content = view;
                view.UpdateLayout();
                Pump();
            }

            var grid = FindGrid(view);
            grid.SelectedItem = null;
            Pump();

            vm.SelectedEntry = vm.Entries[1];
            Pump();

            grid.SelectedItem.Should().BeSameAs(vm.Entries[1],
                "重新加载后选中同步必须恢复（订阅被正确重挂）");

            // 关键：卸载后必须停止响应
            window.Content = null;
            Pump();
            vm.SelectedEntry = vm.Entries[0];
            Pump();
            grid.SelectedItem.Should().BeSameAs(vm.Entries[1],
                "已卸载的视图不得继续被 VM 驱动——订阅必须真的退掉了");

            window.Close();
        });
    }

    /// <summary>Signal 视图同样的对称性。</summary>
    [Fact]
    public void Repeated_Unload_Load_Does_Not_Duplicate_Signal_Subscriptions()
    {
        RunSta(() =>
        {
            var vm = new SignalViewModel();
            vm.ApplyFrame(Frame(0x100, 1), Msg(0x100, "M1", Sig("Speed"), Sig("Rpm")));
            vm.DrainPendingForTest();

            var view = new SignalDataView { DataContext = vm };
            var window = new Window
            {
                Content = view, Width = 600, Height = 400,
                WindowStyle = WindowStyle.None, ShowInTaskbar = false,
                Left = -2000, Top = -2000,
            };
            window.Show();
            view.UpdateLayout();
            Pump();

            for (var i = 0; i < 3; i++)
            {
                window.Content = null;
                Pump();
                window.Content = view;
                view.UpdateLayout();
                Pump();
            }

            var grid = FindGrid(view);
            vm.SelectSignalByKey(TestSignalKeys.Key("M1", "Rpm")).Should().BeTrue();
            Pump();
            grid.SelectedItem.Should().BeOfType<SignalEntry>()
                .Which.Signal.Should().Be("Rpm", "重新加载后同步必须恢复");

            window.Content = null;
            Pump();
            vm.SelectSignalByKey(TestSignalKeys.Key("M1", "Speed")).Should().BeTrue();
            Pump();
            grid.SelectedItem.Should().BeOfType<SignalEntry>()
                .Which.Signal.Should().Be("Rpm", "已卸载的视图不得继续被驱动");

            window.Close();
        });
    }
}
