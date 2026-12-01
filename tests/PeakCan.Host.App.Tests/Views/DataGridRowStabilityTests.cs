using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FluentAssertions;
using PeakCan.Host.App.Tests.Collections;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// 2b Task 1 的设计前提：<see cref="DataGrid"/> 的行选中只有在**行对象跨刷新稳定**
/// 时才保得住。
/// <para>
/// 2026-12-01 用临时探针实测过四种情形：
/// 1. <c>Clear()</c> + 重加（Reset）→ 选中丢失；
/// 2. 替换<b>被选中</b>的行对象（Replace）→ 选中丢失；
/// 3. 替换<b>未选中</b>的行对象 → 选中保留；
/// 4. 行对象不变、只改属性并发 <c>PropertyChanged</c> → 选中保留。
/// </para>
/// <para>
/// 结论：「改成发 Replace 就保住选中」是错的——只要每 drain 把选中那一行的对象换掉，
/// Replace 照样清空 <c>SelectedItem</c>。真正可行的修法是 <c>SignalEntry</c> 原地改值
/// （<c>UpdateFrom</c>）。本文件只留第 4 条作为固化断言；前三条是当时的诊断过程，
/// 不单独保留——它们的结论已写进子 spec §6.4 ★★ 行。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class DataGridRowStabilityTests
{
    private sealed class Row : INotifyPropertyChanged
    {
        public string Name { get; init; } = "";
        private string _value = "";
        public string Value
        {
            get => _value;
            set
            {
                if (_value == value) return;
                _value = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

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
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Render,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static (Window Window, DataGrid Grid) Host(ObservableCollection<Row> rows)
    {
        var grid = new DataGrid { ItemsSource = rows, IsReadOnly = true, AutoGenerateColumns = true };
        var window = new Window
        {
            Content = grid, Width = 300, Height = 200,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false,
            Left = -2000, Top = -2000,
        };
        window.Show();
        grid.UpdateLayout();
        Pump();
        return (window, grid);
    }

    [Fact]
    public void InPlace_Value_Update_Keeps_Row_Selected()
    {
        RunSta(() =>
        {
            var rows = new ObservableCollection<Row>
            {
                new() { Name = "A", Value = "1" },
                new() { Name = "B", Value = "2" },
            };
            var (window, grid) = Host(rows);

            grid.SelectedIndex = 1;
            Pump();
            var selected = grid.SelectedItem;
            selected.Should().NotBeNull("先决条件：选中第 2 行");

            // 模拟 10 次 drain：行对象始终不变，只改值并发通知。
            for (var i = 0; i < 10; i++)
            {
                rows[1].Value = (i + 3).ToString(System.Globalization.CultureInfo.InvariantCulture);
                Pump();
            }

            grid.SelectedItem.Should().BeSameAs(selected,
                "行对象稳定 + 属性通知必须让选中活过任意多次数据刷新");
            rows[1].Value.Should().Be("12", "值确实被更新了（不是跳过刷新）");
            window.Close();
        });
    }
}
