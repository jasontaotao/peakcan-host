using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Views;

/// <summary>
/// Code-behind for the Trace tab view. The control hosts a virtualized
/// <c>DataGrid</c> bound to <see cref="ViewModels.TraceViewModel.Entries"/>.
/// <para>
/// <b>v0.9.2 auto-scroll:</b> when the user is at the bottom of the grid,
/// new rows automatically scroll into view. If the user scrolls up to
/// inspect history, auto-scroll pauses until they return to the bottom.
/// </para>
/// </summary>
public partial class TraceView : UserControl
{
    private bool _autoScroll = true;
    private TraceViewModel? _boundVm;

    public TraceView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => BindVm();

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e) => BindVm();

    /// <summary>
    /// 幂等订阅：TabControl 切走时视图被摘出可视树（Unloaded 退订），切回来
    /// 再挂载时 DataContext 仍是构造时设的本地值、不会触发 DataContextChanged，
    /// 所以 Loaded 必须也走这里重新订阅，否则切一次 Tab 后自动滚动永久失效。
    /// </summary>
    private void BindVm()
    {
        if (_boundVm is not null)
        {
            _boundVm.BatchAppended -= OnBatchAppended;
            _boundVm.PropertyChanged -= OnVmPropertyChanged;
            ((INotifyCollectionChanged)_boundVm.EntriesView).CollectionChanged -= OnEntriesViewChanged;
        }
        _boundVm = DataContext as TraceViewModel;
        if (_boundVm is not null)
        {
            _boundVm.BatchAppended += OnBatchAppended;
            // 2b C1：反向定位写 VM 后，表格要跟着选中并滚动。
            _boundVm.PropertyChanged += OnVmPropertyChanged;
            // 2b 复审 Important：过滤/淘汰后把表格拉回证据所指的那一行。
            ((INotifyCollectionChanged)_boundVm.EntriesView).CollectionChanged += OnEntriesViewChanged;
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_boundVm is null) return;
        // 三处订阅必须一起退订。只退 BatchAppended 会让 PropertyChanged 与
        // EntriesView 的 CollectionChanged 永远挂在单例 VM 上（复审 Minor），
        // 而且 _boundVm 置 null 后 BindVm 的幂等退订就再也够不着它们。
        _boundVm.BatchAppended -= OnBatchAppended;
        _boundVm.PropertyChanged -= OnVmPropertyChanged;
        ((INotifyCollectionChanged)_boundVm.EntriesView).CollectionChanged -= OnEntriesViewChanged;
        _boundVm = null;
    }

    /// <summary>
    /// 2b 复审 Important：集合视图重建后，把表格选中拉回 VM 的证据。
    /// <para>
    /// 过滤隐藏或 FIFO 淘汰选中行时，WPF 会把 <c>SelectedItem</c> 挪到别的行；
    /// 我们不让那次挪动写回证据（<see cref="OnTraceSelectionChanged"/> 的抑制），
    /// 但表格上仍高亮着错误的一行。这里按证据重新对齐：证据行可见就选中它，
    /// 不可见就清空选中——宁可没有高亮，也不能高亮一行与证据无关的帧。
    /// </para>
    /// <para>与 Signal 侧 <c>OnFilteredSignalsChanged</c> 同一模式。</para>
    /// </summary>
    private void OnEntriesViewChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (DataContext is not TraceViewModel vm) return;

        var entry = vm.SelectedEntry;
        if (ReferenceEquals(TraceGrid.SelectedItem, entry)) return;

        // 证据行不在当前视图里（被过滤/被淘汰）时 SelectedItem 置 null：
        // DataGrid 不接受不在 Items 里的对象，赋值会被忽略或立即回滚。
        var visible = entry is not null && vm.EntriesView.Contains(entry);
        TraceGrid.SelectedItem = visible ? entry : null;
    }

    /// <summary>
    /// 每批滚动一次。旧实现订阅 Entries 的每次 Add：一批 1600 帧就会调
    /// 1600 次 ScrollIntoView，高帧率下把 UI 线程压垮。
    /// </summary>
    private void OnBatchAppended()
    {
        if (!_autoScroll || TraceGrid.Items.Count == 0) return;
        TraceGrid.ScrollIntoView(TraceGrid.Items[^1]);
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // Auto-scroll is on when the user is within 1 row-height of the bottom.
        // Use the event args instead of casting sender (which may be
        // the DataGrid, not the ScrollViewer).
        _autoScroll = e.VerticalOffset >= e.ExtentHeight - e.ViewportHeight - 20;
    }

    /// <summary>
    /// P0-2：DataGrid 右键默认不改变选中行——先把指针下的行设为 SelectedItem，
    /// 右键菜单命令才能通过 PlacementTarget.SelectedItem 拿到正确的 TraceEntry。
    /// 刻意把 Extended 多选收敛为单选：当前菜单命令都是单行语义。
    /// </summary>
    private void OnGridPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;
        if (ItemsControl.ContainerFromElement(TraceGrid, source) is DataGridRow row)
        {
            TraceGrid.SelectedItem = row.Item;
            row.Focus();
        }
        else
        {
            // 空白区域/表头右键：清空选中，防止菜单命令误作用于上一行。
            TraceGrid.SelectedItem = null;
        }
    }

    /// <summary>
    /// 2b：把 DataGrid 的行选中同步到 VM。右键菜单的 OnGridPreviewMouseRightButtonDown
    /// 也写 SelectedItem，会一并走这里——那正是我们要的（右键选中的行也是当前证据）。
    /// <para>
    /// 空白区/表头右键会把 SelectedItem 置 null，这里同样广播「无选中」，
    /// 让共享上下文不留着一条早已不成立的旧证据。
    /// </para>
    /// </summary>
    private void OnTraceSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not TraceViewModel vm) return;

        // 2b 复审 Important：过滤隐藏选中行、FIFO 淘汰选中行时，WPF 会自作主张
        // 把 SelectedItem 换成另一行并触发本事件。那不是用户改选——照单全收会把
        // 共享证据改写到无关帧上。VM 在引发这类副作用的代码块里立了标志。
        if (vm.IsCollectionSideEffect) return;

        vm.SelectedEntry = TraceGrid.SelectedItem as TraceEntry;
    }

    /// <summary>
    /// 2b C1：VM 的 <see cref="TraceViewModel.SelectedEntry"/> 变化 → 表格选中并滚动。
    /// <para>
    /// 反向定位（<c>EvidenceLocator</c>）只写 VM。没有这条同步，Signal 选中一行后
    /// 用户在 Trace 表格上看不到任何变化、也不会滚到那一帧——§9.1#8 与人工冒烟
    /// 第 2 条依赖它。
    /// </para>
    /// <para>
    /// 写入 <c>SelectedItem</c> 会再触发 <see cref="OnTraceSelectionChanged"/>，
    /// 但那次读出来的对象与 VM 当前值相同，<c>SetProperty</c> 的等值短路不再发通知。
    /// </para>
    /// </summary>
    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TraceViewModel.SelectedEntry)) return;
        if (DataContext is not TraceViewModel vm) return;

        var entry = vm.SelectedEntry;
        if (ReferenceEquals(TraceGrid.SelectedItem, entry)) return;

        TraceGrid.SelectedItem = entry;
        if (entry is not null) TraceGrid.ScrollIntoView(entry);
    }


    /// <summary>
    /// P0-2：只在右键命中真实帧行时弹出菜单。空白区/表头/滚动条右键已被
    /// <see cref="OnGridPreviewMouseRightButtonDown"/> 清空选中，这里直接取消
    /// 菜单，避免"点了菜单没反应"的静默失败。
    /// </summary>
    private void OnGridContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (TraceGrid.SelectedItem is not TraceEntry)
            e.Handled = true;
    }

    /// <summary>
    /// 复制文本的纯函数（ID + 数据 hex），供单测直接断言。
    /// DLC=0 时 DataHex 为空，结果不带尾随空格。
    /// </summary>
    internal static string BuildIdAndData(TraceEntry entry)
        => $"{entry.Id} {entry.DataHex}".TrimEnd();

    /// <summary>
    /// MaxRows 输入框是 <c>UpdateSourceTrigger=LostFocus</c>（逐字符提交会让
    /// 中间合法值如 "100" 立刻生效并截断 FIFO）。回车时主动提交一次，
    /// 让用户可以「输入 → 回车」而不必点击别处。
    /// </summary>
    private void OnMaxRowsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box) return;
        box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        e.Handled = true;
    }

    /// <summary>
    /// P0-2：复制选中行的 ID + 数据 hex。剪贴板可能被其他进程短暂占用，
    /// 重试 3 次仍失败则弹窗告知——不静默吞掉异常。
    /// </summary>
    private void OnCopyIdAndData(object sender, RoutedEventArgs e)
    {
        if (TraceGrid.SelectedItem is not TraceEntry entry) return;
        var text = BuildIdAndData(entry);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                return;
            }
            catch (ExternalException ex)
            {
                if (attempt >= 2)
                {
                    var owner = Window.GetWindow(this);
                    if (owner is not null)
                        MessageBox.Show(owner, $"复制失败：{ex.Message}",
                            "复制 ID / 数据", MessageBoxButton.OK, MessageBoxImage.Warning);
                    else
                        MessageBox.Show($"复制失败：{ex.Message}",
                            "复制 ID / 数据", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                Thread.Sleep(50);
            }
        }
    }
}
