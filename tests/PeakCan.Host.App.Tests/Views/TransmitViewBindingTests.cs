using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using FluentAssertions;
using PeakCan.Host.App.Models;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.Services.Transmit;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// 真实视图 + 真实绑定的回归。
/// <para>
/// DataGrid 会给每行建立行级 <c>BindingGroup</c>（编辑事务）；行详情里的 TwoWay
/// 绑定若加入该组，目标值（下拉显示）立刻变、源对象要等行提交才更新——表现为
/// 「选了 DBC 还是原始帧，切换行再切回来才正常」。详情绑定必须用独立的
/// <c>BindingGroupName</c> 退出该组。字符串断言挡不住这类问题，必须跑真视图。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class TransmitViewBindingTests
{
    [Fact]
    public void Narrow_Dock_Keeps_The_List_And_Run_Actions_Accessible()
    {
        RunSta(() =>
        {
            using var vm = TestTransmit.CreateVm();
            var view = new TransmitView { DataContext = vm, FontSize = 13 };
            var window = new Window
            {
                Content = view, Width = 236, Height = 454,
                WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false,
                Left = -2000, Top = -2000,
            };
            window.Show();
            try
            {
                var grid = (DataGrid)view.FindName("TransmitGrid");
                var toggle = (System.Windows.Controls.Primitives.ToggleButton)view.FindName("ConfigToggle");
                void VerifyLayout(bool expanded)
                {
                    toggle.IsChecked = expanded;
                    Pump();
                    grid.UpdateLayout();
                    // 预留表头、一行数据和横向滚动条。
                    grid.ActualHeight.Should().BeGreaterThanOrEqualTo(66);
                    var stop = FindVisual<Button>(view).Single(b => b.Command == vm.StopCyclicCommand);
                    stop.IsVisible.Should().BeTrue();
                    stop.TranslatePoint(new Point(0, stop.ActualHeight), view).Y.Should().BeLessThanOrEqualTo(view.ActualHeight);
                }
                VerifyLayout(false);
                VerifyLayout(true);
                window.Width = 206;
                window.Height = 360;
                VerifyLayout(false);
                VerifyLayout(true);
                vm.ToggleEditorMaximizedCommand.Execute(null);
                Pump();
                grid.IsVisible.Should().BeFalse();
                vm.ToggleEditorMaximizedCommand.Execute(null);
                Pump();
                grid.IsVisible.Should().BeTrue();
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Type_Combo_Selection_Writes_Row_Kind_Immediately()
    {
        RunSta(() =>
        {
            using var vm = TestTransmit.CreateVm();
            var view = new TransmitView { DataContext = vm };
            var window = new Window
            {
                Content = view,
                Width = 1000,
                Height = 600,
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = false,
                Left = -2000,
                Top = -2000,
            };
            window.Show();
            view.UpdateLayout();

            var grid = FindVisual<DataGrid>(view).First();
            grid.SelectedIndex = 0;
            Pump();
            grid.UpdateLayout();

            var kinds = TransmitOptions.Kinds;
            var combo = FindVisual<ComboBox>(view).FirstOrDefault(
                c => ReferenceEquals(c.ItemsSource, kinds));
            combo.Should().NotBeNull("行详情里必须有类型下拉");

            // 用户在下拉里点「DBC 消息」：必须立刻写回行对象，不能等行提交。
            combo!.SelectedItem = kinds.First(k => k.Kind == TransmitRowKind.Dbc);
            Pump();

            vm.Rows[0].Kind.Should().Be(TransmitRowKind.Dbc,
                "行详情绑定不能加入 DataGrid 的行级 BindingGroup，否则选择只改显示不改数据");

            // 反方向仍要工作：代码改 Kind，下拉跟随。
            vm.Rows[0].Kind = TransmitRowKind.J1939;
            Pump();
            combo.SelectedItem.Should().Be(kinds.First(k => k.Kind == TransmitRowKind.J1939));

            window.Close();
        });
    }

    private static void RunSta(Action body)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try
            {
                LeakedApplicationReset.CleanupLeakedApplication();
                var app = new PeakCan.Host.App.App();
                app.InitializeComponent();
                body();
            }
            catch (Exception ex) { caught = ex; }
            finally { LeakedApplicationReset.CleanupLeakedApplication(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(60)).Should().BeTrue();
        if (caught is not null) ExceptionDispatchInfo.Capture(caught).Throw();
    }

    private static IEnumerable<T> FindVisual<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in FindVisual<T>(child)) yield return nested;
        }
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }
}
