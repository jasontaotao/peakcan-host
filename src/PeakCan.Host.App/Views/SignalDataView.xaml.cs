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
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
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

    /// <summary>
    /// 2b：把 DataGrid 的行选中同步到 VM 的选中键。
    /// 只写键不写引用——键不依赖行对象身份（Task 1 之后行对象已跨 drain 稳定，
    /// 但键方案对未来的行替换、多实例、重建都成立）。
    /// <para>
    /// <b>集合刷新导致的 null 不算用户取消选中</b>（子 spec §6.4 line 525）：
    /// 搜索把选中行过滤掉时 DataGrid 会清空 <c>SelectedItem</c>，若在这里把键写成
    /// null，「清空搜索后同一行回来仍应处于选中态」就永远做不到。判据是
    /// 「选中的那一行还在 <see cref="SignalViewModel.FilteredSignals"/> 里吗」——
    /// 不在就是被过滤，键保留；在却是 null 才是用户真的点了空白处。
    /// </para>
    /// </summary>
    private void OnSignalSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not SignalViewModel vm) return;

        if ((sender as DataGrid)?.SelectedItem is SignalEntry entry)
        {
            vm.SelectedSignalKey = (entry.Message, entry.Signal);
            return;
        }

        // SelectedItem 变 null：区分「用户取消选中」与「行被过滤/重建」。
        //
        // 判据用 Latest 而不是 FilteredSignals：重建时集合正处在「已 Clear、
        // 尚未重加」的中间态，那一刻 FindByKey 必然返回 null，用它判断会把
        // 每次搜索都当成用户取消选中。
        //
        // 判据方向：**行还在 Latest 里 → 这次 null 是过滤/重建造成的，键保留**；
        // 行已不在 Latest 里（Reset 换 DBC）→ 才是真的没了，键清空。
        if (vm.SelectedSignalKey is { } key && !vm.ExistsInLatest(key.Message, key.Signal))
            vm.SelectedSignalKey = null;
    }

    /// <summary>
    /// 2b C1/I2：VM 的选中键变化 → 表格选中那一行。
    /// <para>
    /// 反向定位（<c>EvidenceLocator</c>）只写 VM，没有这条同步用户看不到任何变化。
    /// 写入 <c>SelectedItem</c> 会再触发 <see cref="OnSignalSelectionChanged"/>，
    /// 但那次读出来的键与 VM 当前值相同，赋值走 <c>SetProperty</c> 的等值短路，
    /// 不会再发通知——不会成环。
    /// </para>
    /// </summary>
    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SignalViewModel.SelectedSignalKey)) return;
        if (DataContext is SignalViewModel vm) SyncSelectionToKey(vm);
    }

    /// <summary>
    /// 2b I2：集合重建后恢复选中（子 spec §6.4 line 525——清空搜索后同一行回来
    /// 仍应处于选中态）。
    /// <para>
    /// 键在这期间没变，所以 <see cref="OnVmPropertyChanged"/> 不会触发；必须挂在
    /// 集合本身的变化上。重建完成（Reset 或批量 Add 结束）时同步一次即可。
    /// </para>
    /// </summary>
    private void OnFilteredSignalsChanged(
        object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (DataContext is not SignalViewModel vm) return;
        SyncSelectionToKey(vm);
    }

    /// <summary>
    /// 把 VM 的选中键同步到表格。行不在可见集合里时清空 <c>SelectedItem</c>
    /// （但不动键——键由 <see cref="OnSignalSelectionChanged"/> 的判据决定去留）。
    /// </summary>
    private void SyncSelectionToKey(SignalViewModel vm)
    {
        var row = vm.FindByKey(vm.SelectedSignalKey);
        if (ReferenceEquals(SignalGrid.SelectedItem, row)) return;

        SignalGrid.SelectedItem = row;
        if (row is not null) SignalGrid.ScrollIntoView(row);
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        DetachFrom(e.OldValue as SignalViewModel);
        AttachTo(e.NewValue as SignalViewModel);
    }

    /// <summary>
    /// 2b 复审 Minor：视图被移出可视树时退订。
    /// <para>
    /// 只在 <see cref="OnDataContextChanged"/> 里退订不够——视图被丢弃时
    /// DataContext 不会变，单例 VM 会一直持有视图的委托，视图无法回收。
    /// 与 <c>TraceView</c> 的 <c>Unloaded</c> 退订同一类。
    /// </para>
    /// </summary>
    private void OnUnloaded(object sender, RoutedEventArgs e) => DetachFrom(DataContext as SignalViewModel);

    private void OnLoaded(object sender, RoutedEventArgs e) => AttachTo(DataContext as SignalViewModel);

    private void AttachTo(SignalViewModel? vm)
    {
        if (vm is null) return;
        // 幂等：先退订再订阅，重复 Loaded 不会叠加委托。
        DetachFrom(vm);
        vm.PropertyChanged += OnVmPropertyChanged;
        vm.FilteredSignals.CollectionChanged += OnFilteredSignalsChanged;
    }

    private void DetachFrom(SignalViewModel? vm)
    {
        if (vm is null) return;
        vm.PropertyChanged -= OnVmPropertyChanged;
        vm.FilteredSignals.CollectionChanged -= OnFilteredSignalsChanged;
    }
}
