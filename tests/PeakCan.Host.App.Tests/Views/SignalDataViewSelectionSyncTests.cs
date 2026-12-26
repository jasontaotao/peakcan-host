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
/// 2b C1/I2：<see cref="SignalDataView"/> 的**真实**行选中同步。
/// <para>
/// VM 层测试只能证明「<c>SelectedSignalKey</c> 被写了」，证不了用户看得到。
/// 这一组挂真实 <see cref="DataGrid"/>，断言两件用户可见的事：
/// 1. 反向定位写 VM 后，表格的 <c>SelectedItem</c> 真的指向那一行（C1）；
/// 2. 搜索把选中行过滤掉再清空搜索后，同一行回到选中态（I2，子 spec §6.4 line 525）。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class SignalDataViewSelectionSyncTests
{
    private static void RunSta(Action body)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try
            {
                // 视图引用主题令牌（RowAlternate 等），必须挂生产资源字典。
                LeakedApplicationReset.RunWithTokenResources(body);
            }
            catch (Exception ex) { caught = ex; }
            finally
            {
                try { Application.Current?.Shutdown(); } catch { /* 已关闭 */ }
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

    /// <summary>把视图挂进真实窗口，返回它的 DataGrid。</summary>
    private static (Window Window, DataGrid Grid, SignalViewModel Vm) Host(SignalViewModel vm)
    {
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
        var grid = FindGrid(view);
        return (window, grid, vm);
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
    /// 2b C1：反向定位写 VM 的选中键后，表格必须真的选中那一行。
    /// 只写 VM 不写视图的话，用户看不到任何变化——这正是终审指出的 Critical。
    /// </summary>
    [Fact]
    public void Writing_Selected_Key_Selects_The_Row_In_The_Grid()
    {
        RunSta(() =>
        {
            var vm = new SignalViewModel();
            vm.ApplyFrame(Frame(0x100, 1), Msg(0x100, "M1", Sig("Speed"), Sig("Rpm")));
            vm.DrainPendingForTest();

            var (window, grid, _) = Host(vm);

            // 模拟定位器：只写 VM，不碰视图
            vm.SelectSignalByKey(TestSignalKeys.Key("M1", "Rpm")).Should().BeTrue();
            Pump();

            grid.SelectedItem.Should().BeOfType<SignalEntry>()
                .Which.Signal.Should().Be("Rpm",
                    "反向定位必须让用户在表格上看到选中行，不能只改 VM");
            window.Close();
        });
    }

    /// <summary>
    /// 2b I2（子 spec §6.4 line 525）：行被搜索过滤移出后，选中键必须保留；
    /// 清空搜索后同一行回来仍应处于选中态。
    /// </summary>
    [Fact]
    public void Filtering_Out_The_Selected_Row_Keeps_The_Key_And_Restores_It()
    {
        RunSta(() =>
        {
            var vm = new SignalViewModel();
            vm.ApplyFrame(Frame(0x100, 1), Msg(0x100, "M1", Sig("Speed"), Sig("Rpm")));
            vm.DrainPendingForTest();

            var (window, grid, _) = Host(vm);

            vm.SelectSignalByKey(TestSignalKeys.Key("M1", "Speed")).Should().BeTrue();
            Pump();
            grid.SelectedItem.Should().BeOfType<SignalEntry>()
                .Which.Signal.Should().Be("Speed");

            // 搜索把 Speed 过滤掉
            vm.SearchText = "Rpm";
            Pump();

            vm.SelectedSignalKey.Should().Be(TestSignalKeys.Key("M1", "Speed"),
                $"行被过滤是行级失败，不是用户取消选中——键必须保留 " +
                "行被过滤是行级失败，不是用户取消选中——键必须保留");

            // 清空搜索，Speed 回来
            vm.SearchText = "";
            Pump();

            grid.SelectedItem.Should().BeOfType<SignalEntry>()
                .Which.Signal.Should().Be("Speed",
                    "清空搜索后同一行回来仍应处于选中态");
            window.Close();
        });
    }
}
