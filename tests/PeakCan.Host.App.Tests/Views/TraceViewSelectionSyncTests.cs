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
/// 2b C1：<see cref="TraceView"/> 的**真实**行选中同步。
/// <para>
/// 反向定位（Signal 选中一行 → 定位器写 <c>TraceViewModel.SelectedEntry</c>）
/// 只改 VM。没有视图同步的话，用户在 Trace 表格上看不到任何变化、也不会滚动
/// 到那一行——这正是终审指出的 Critical。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class TraceViewSelectionSyncTests
{
    private static void RunSta(Action body)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try
            {
                LeakedApplicationReset.RunWithTokenResources(body);
            }
            catch (Exception ex) { caught = ex; }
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

    private static TraceEntry Entry(uint id, ulong micros)
        => new()
        {
            Timestamp = Timestamp.FromMicroseconds(micros),
            Channel = new ChannelId(0x51),
            Id = new CanId(id, FrameFormat.Standard),
            Dlc = 1,
            DataHex = "01",
            Data = new byte[] { 0x01 },
        };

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
            if (node is DataGrid grid) return grid;
            for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(node); i++)
                queue.Enqueue(System.Windows.Media.VisualTreeHelper.GetChild(node, i));
        }
        throw new InvalidOperationException("视图里找不到 DataGrid");
    }

    /// <summary>
    /// 2b C1：反向定位写 VM 的 <c>SelectedEntry</c> 后，Trace 表格必须真的选中那一行。
    /// </summary>
    [Fact]
    public void Writing_Selected_Entry_Selects_The_Row_In_The_Grid()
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

            var (window, grid) = Host(vm);
            grid.Items.Count.Should().Be(2, "先决条件：两行都在表里");
            var second = vm.Entries[1];

            // 模拟定位器：只写 VM，不碰视图
            vm.SelectedEntry = second;
            Pump();

            grid.SelectedItem.Should().BeSameAs(second,
                "反向定位必须让用户在 Trace 表格上看到选中行");
            window.Close();
        });
    }
}
