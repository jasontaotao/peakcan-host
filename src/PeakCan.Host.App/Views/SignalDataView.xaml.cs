using System.Windows;
using System.Windows.Controls;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Views;

/// <summary>
/// Signal Data 视图：搜索 + 表格 + 两个空态（§4.2.1）。
/// <para>
/// Plot 勾选的两个处理器只挂在这里，不挂 Graphics 侧——
/// <see cref="OnPlotCheckboxClick"/> 是勾选的**主路径**（v1.2.7：
/// <c>DataGridCheckBoxColumn</c> 在只读 DataGrid 下不触发 CellEditEnding，
/// 改用 <c>DataGridTemplateColumn</c> + 显式 <c>CheckBox</c> 的 Click）。
/// </para>
/// </summary>
public partial class SignalDataView : UserControl
{
    public SignalDataView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Wire the "Plot" checkbox change to the VM. The WPF binding
    /// updates <see cref="SignalEntry.IsSelected"/> before this
    /// handler fires (thanks to <c>UpdateSourceTrigger=PropertyChanged</c>).
    /// </summary>
    private void OnCellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.Column is DataGridCheckBoxColumn
            && e.EditAction == DataGridEditAction.Commit
            && e.Row.DataContext is SignalEntry entry
            && DataContext is SignalViewModel vm)
        {
            vm.OnSignalSelectionChanged(entry.Message, entry.Signal, entry.IsSelected);
        }
    }

    /// <summary>
    /// v1.2.7: <see cref="OnCellEditEnding"/> does not fire reliably
    /// for checkbox clicks when the DataGrid is read-only at the
    /// parent level (a known WPF gotcha that the .NET 10 build
    /// exposed). Replaced the <c>DataGridCheckBoxColumn</c> with a
    /// <c>DataGridTemplateColumn</c> + explicit <c>CheckBox</c>; the
    /// <c>Click</c> event fires regardless of DataGrid edit-mode
    /// state, so this handler is the primary path for chart-plot
    /// selection. <see cref="OnCellEditEnding"/> is kept as a
    /// belt-and-braces fallback for any future scenario where
    /// WPF's edit lifecycle does fire (e.g. keyboard activation).
    /// <para>
    /// v1.2.10: read the CheckBox.IsChecked UI value (just toggled by
    /// the click) instead of SignalEntry.IsSelected. The source-side
    /// IsSelected can lag or be stale because DrainPending replaces
    /// the entry in Latest[i] every frame (Upsert creates a new
    /// SignalEntry and rebinds the row's DataContext). The UI-side
    /// IsChecked is the user's intent at the moment of the click.
    /// </para>
    /// </summary>
    private void OnPlotCheckboxClick(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { IsChecked: bool isChecked } cb
            && cb.DataContext is SignalEntry entry
            && DataContext is SignalViewModel vm)
        {
            vm.HandlePlotCheckboxClick(entry, isChecked);
        }
    }
}
