using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FluentAssertions;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using PeakCan.HIL.Core;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// 2b（复审 Important）：Trace 的共享证据不得被**集合副作用**改写。
/// <para>
/// <c>OnTraceSelectionChanged</c> 曾经无条件跟随 <c>SelectedItem</c>。但 WPF 在
/// 「选中行被过滤隐藏」或「选中行被 MaxRows 淘汰」时会自动把 <c>SelectedItem</c>
/// 改成另一行，并触发同一个事件。结果：用户只改了个过滤词，共享证据就跳到了
/// 无关报文；FIFO 淘汰则把证据悄悄换到新帧上。
/// </para>
/// <para>
/// 子 spec §6.4：FIFO 淘汰是**帧级失败**且「不自动改选其它行」；过滤隐藏是
/// 行级失败且选中保留。两者都不允许证据被改写到别的帧。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class TraceViewSelectionIntegrityTests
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

    private static CanFrame F(uint id, ulong micros)
        => new(new CanId(id, FrameFormat.Standard), new byte[] { 0x01 }, FrameFlags.None,
               new ChannelId(0x51), Timestamp.FromMicroseconds(micros));

    private static (Window Window, DataGrid Grid) Host(TraceViewModel vm)
    {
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
        return (window, FindGrid(view));
    }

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
    /// 过滤把选中行藏起来时，共享证据必须**留在原来那一帧**，不得被 WPF 的
    /// 自动改选改写到别的报文上。
    /// </summary>
    [Fact]
    public void Filtering_Out_The_Selected_Row_Does_Not_Rewrite_The_Evidence()
    {
        RunSta(() =>
        {
            var vm = new TraceViewModel();
            vm.AppendBatchCore(new[] { F(0x100, 1_000_000), F(0x200, 2_000_000), F(0x300, 3_000_000) });
            var (window, grid) = Host(vm);

            var chosen = vm.Entries[1];              // 0x200
            grid.SelectedItem = chosen;
            Pump();
            vm.SelectedEntry.Should().BeSameAs(chosen, "先决条件：用户手选了 0x200");

            // 过滤只留 0x100 / 0x300 —— 选中行被藏起来
            vm.IdListText = "0x100,0x300";
            Pump();

            vm.SelectedEntry.Should().BeSameAs(chosen,
                "改过滤词不是改选中：证据必须留在 0x200，不能被 WPF 的自动改选带走");
            window.Close();
        });
    }

    /// <summary>
    /// FIFO 淘汰选中行时，证据不得被改写到新帧上——子 spec §6.4 要求
    /// 「不自动改选其它行」，定位时按帧级失败上报「已被 MaxRows 淘汰」。
    /// </summary>
    [Fact]
    public void Fifo_Eviction_Does_Not_Rewrite_The_Evidence()
    {
        RunSta(() =>
        {
            var vm = new TraceViewModel { MaxRows = 3 };
            vm.AppendBatchCore(new[] { F(0x100, 1_000_000), F(0x200, 2_000_000), F(0x300, 3_000_000) });
            var (window, grid) = Host(vm);

            var oldest = vm.Entries[0];              // 0x100
            grid.SelectedItem = oldest;
            Pump();
            vm.SelectedEntry.Should().BeSameAs(oldest, "先决条件：用户手选了最老的一帧");

            // 再收两帧，0x100 被 MaxRows 挤出
            vm.AppendBatchCore(new[] { F(0x400, 4_000_000), F(0x500, 5_000_000) });
            Pump();

            vm.SelectedEntry.Should().BeSameAs(oldest,
                "淘汰不是改选：证据必须留在被淘汰的那一帧，定位时报「已被淘汰」");
            window.Close();
        });
    }

    /// <summary>
    /// 反面对照：用户**主动**点另一行时，证据必须跟着走。保护不能把正常选中也挡掉。
    /// </summary>
    [Fact]
    public void User_Picking_Another_Row_Still_Moves_The_Evidence()
    {
        RunSta(() =>
        {
            var vm = new TraceViewModel();
            vm.AppendBatchCore(new[] { F(0x100, 1_000_000), F(0x200, 2_000_000) });
            var (window, grid) = Host(vm);

            grid.SelectedItem = vm.Entries[0];
            Pump();
            vm.SelectedEntry.Should().BeSameAs(vm.Entries[0]);

            grid.SelectedItem = vm.Entries[1];
            Pump();
            vm.SelectedEntry.Should().BeSameAs(vm.Entries[1],
                "用户手选另一行必须跟随——保护只针对集合副作用");
            window.Close();
        });
    }
}
