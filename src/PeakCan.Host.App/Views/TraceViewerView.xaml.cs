using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.HIL.Core.Analysis;
using ScottPlot;
using ScottPlot.Interactivity.UserActionResponses;
using ScottPlot.WPF;

namespace PeakCan.Host.App.Views;

public partial class TraceViewerView : UserControl
{
    /// <summary>
    /// Task 6 复审 L2：OnCompleted 登记表存 (source, handler) 对，
    /// 退订时使用登记时的 source，避免“新 source 退订旧 handler”。
    /// </summary>
    private readonly ChartCompletionRegistry _completedHandlers = new();

    private Popup? _tooltipPopup;
    private TextBlock? _tooltipName;
    private TextBlock? _tooltipTime;
    private TextBlock? _tooltipValue;

    private TraceViewerViewModel? _vm;
    private bool _disposed;

    /// <summary>测试接缝：CollectionChanged 处理器累计调用次数（不是订阅者数量）。</summary>
    internal int SeriesChangedInvocationCountForTest { get; private set; }

    /// <summary>测试接缝：当前完成回调登记数，Dispose 释放后应归零。</summary>
    internal int CompletedHandlerCountForTest => _completedHandlers.Count;

    public TraceViewerView()
    {
        InitializeComponent();
        InitializeOverlay();
        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;
    }

    public TraceViewerView(TraceViewerViewModel vm) : this()
    {
        DataContext = vm;
    }

    private void OnRawFrameSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not DataGrid { SelectedItem: RawFrameRow row } grid) return;
        // 等详情和信号栏完成布局后滚动，防止定位到页面底部时被遮挡。
        grid.Dispatcher.InvokeAsync(() =>
        {
            if (!grid.IsLoaded || !ReferenceEquals(grid.SelectedItem, row)) return;
            // 从复盘跳转时尽量让下一帧也进入视口，便于核对异常后的总线活动。
            if (!grid.IsKeyboardFocusWithin && grid.SelectedIndex + 1 < grid.Items.Count &&
                grid.DataContext is TraceViewerViewModel { IsRawFrameDetailsVisible: false })
            {
                grid.ScrollIntoView(grid.Items[grid.SelectedIndex + 1]);
                grid.UpdateLayout();
            }
            grid.ScrollIntoView(row);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>双击统计行 → 用该 ID 作为原始帧表的过滤条件。</summary>
    private void OnRawFrameStatsGridMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not DataGrid { SelectedItem: RawFrameStatRow row }) return;
        if (DataContext is TraceViewerViewModel vm)
            vm.FilterByRawFrameStatCommand.Execute(row);
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (ReferenceEquals(_vm, e.NewValue as TraceViewerViewModel)) return;
        DetachVm();
        // 换绑 VM（A→B，且 A 未 Dispose）时必须清空旧的完成回调登记：
        // A 的 source 仍持有 handler，闭包会钉住旧 plot 与视图，完成时会
        // 触碰已脱离的图表。新 VM 的曲线会在其 Loaded 路径重新挂接。
        UnsubscribeAllCompletedHandlers();
        _disposed = false;
        _vm = e.NewValue as TraceViewerViewModel;
        if (_vm is null) return;

        _vm.ChartViewModel.Series.CollectionChanged += OnChartSeriesCollectionChanged;
        _vm.PropertyChanged += OnOverlayAnchorChanged;
        _vm.Disposed += OnVmDisposed;
        QueueOverlayUpdate();
    }

    private void OnVmDisposed(object? sender, EventArgs e) => CleanupAfterDispose();

    private void CleanupAfterDispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnsubscribeAllCompletedHandlers();
        DetachVm();
    }

    private void DetachVm()
    {
        if (_vm is null) return;
        ClearOverlay();
        _vm.PropertyChanged -= OnOverlayAnchorChanged;
        _vm.ChartViewModel.Series.CollectionChanged -= OnChartSeriesCollectionChanged;
        _vm.Disposed -= OnVmDisposed;
        _vm = null;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // 停靠壳移动视图会触发 Unloaded→Loaded；这里只清 hover 状态，
        // 不退订集合/完成回调——移动不是移除，VM 与图表状态必须保留。
        HideTrackerTooltip();
    }

    /// <summary>v3.62.0: 取消所有 OnCompleted 订阅（防止内存泄漏）。</summary>
    private void UnsubscribeAllCompletedHandlers() => _completedHandlers.Clear();

    /// <summary>
    /// 把集合变更映射到完成回调登记表。
    /// <para>
    /// 处理 <see cref="NotifyCollectionChangedAction.Remove"/> / <c>Reset</c> / <c>Replace</c>。
    /// Replace 细分两种语义：
    /// <list type="bullet">
    /// <item><b>高度更新</b>：<c>RecomputeHeights</c> 用索引器赋值刷新 <c>AdaptiveHeight</c>，
    /// old/new 引用同一 <c>ProgressiveSource</c>；此时保留订阅，否则会在 resize/GridSplitter/AddSeries
    /// 时误退订，导致填充完成后不拟合轴。</item>
    /// <item><b>真正替换</b>：例如 <c>PlotSignal</c> 用 built series 替换 placeholder，或切换
    /// ProgressiveSource 实例。此时把旧项按 Remove 处理（detach 旧 source），新项的挂接由
    /// <c>OnChartPlotLoaded</c> 的常规路径负责。</item>
    /// </list>
    /// </para>
    /// </summary>
    internal static void ApplySeriesCollectionChange(
        ChartCompletionRegistry registry,
        NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            registry.Clear();
            return;
        }

        if (e.Action == NotifyCollectionChangedAction.Remove && e.OldItems is not null)
        {
            foreach (TraceChartSeries series in e.OldItems)
                registry.Detach(series.EffectiveKey);
            return;
        }

        if (e.Action == NotifyCollectionChangedAction.Replace
            && e.OldItems is not null
            && e.NewItems is not null)
        {
            var count = Math.Min(e.OldItems.Count, e.NewItems.Count);
            for (var i = 0; i < count; i++)
            {
                if (e.OldItems[i] is not TraceChartSeries oldSeries) continue;
                if (e.NewItems[i] is not TraceChartSeries newSeries) continue;

                // 仅当 old/new 的 EffectiveKey 与 ProgressiveSource 都相同，才是"高度更新"，
                // 保留订阅；否则视为真正的替换，按 Remove 退订旧项。
                var sameKey = string.Equals(oldSeries.EffectiveKey, newSeries.EffectiveKey, StringComparison.Ordinal);
                var sameSource = ReferenceEquals(oldSeries.ProgressiveSource, newSeries.ProgressiveSource);
                if (sameKey && sameSource) continue;

                registry.Detach(oldSeries.EffectiveKey);
            }
        }
    }

    private void OnChartSeriesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SeriesChangedInvocationCountForTest++;
        ApplySeriesCollectionChange(_completedHandlers, e);
        OnOverlaySeriesChanged(e);
    }

    /// <summary>测试接缝：触发指定曲线的完成回调，不依赖真实渐进填充完成。</summary>
    internal void RaiseCompletionForTest(string signalKey, ProgressiveScatterSource source)
    {
        if (_completedHandlers.TryGetHandler(signalKey, out var handler))
            handler(source);
    }

    // v3.9.2 PATCH H2: OnAddTraceClick was deleted — v3.9.1 PATCH Bug #2
    // moved the toolbar button to Command="{Binding AddTraceCommand}" so
    // the click handler became dead code (XAML no longer wires
    // Click="OnAddTraceClick"). AddTraceCommand opens the file dialog via
    // CommandParameter="" and surfaces failures via vm.ErrorMessage /
    // vm.StatusMessage.

    // DELETED (v3.13.0 PATCH F3): OnLoadDbcClick. The Trace Viewer
    // toolbar "Load DBC…" button (XAML line 31) was removed because
    // LoadedDbcPath was never bound in TraceViewerView.xaml — the
    // toolbar click had no UI feedback. The Trace Viewer still reads
    // _dbcService.Current for decoding; DbcView tab is now the single
    // entry point for DBC loading.

    // v3.0.2 PATCH Task 2: header buttons inside each subplot DataTemplate.
    // DataContext inside the template is the TraceChartSeries row, so we
    // cast sender.DataContext to TraceChartSeries and the window's
    // DataContext (the VM) to TraceViewerViewModel, then forward to the
    // chart VM's SetFocus / ToggleCollapse methods (both added in Task 1).
    private void OnFocusSubplotClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe
            && fe.DataContext is TraceChartSeries s
            && DataContext is TraceViewerViewModel vm)
        {
            vm.ChartViewModel.SetFocus(s);
        }
    }

    private void OnCollapseSubplotClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe
            && fe.DataContext is TraceChartSeries s
            && DataContext is TraceViewerViewModel vm)
        {
            vm.ChartViewModel.ToggleCollapse(s);
        }
    }

    // v3.0.2 PATCH Task 2: feed ChartAreaHeight (which feeds
    // AdaptiveHeight via RecomputeHeights) from the chart area's actual
    // height. Loaded fires once on first render; SizeChanged fires on
    // window resize and GridSplitter drag.
    private void OnChartScrollLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is TraceViewerViewModel vm && sender is FrameworkElement fe)
        {
            vm.ChartViewModel.ChartAreaHeight = fe.ActualHeight;
        }
    }

    private void OnChartScrollSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is TraceViewerViewModel vm)
        {
            vm.ChartViewModel.ChartAreaHeight = e.NewSize.Height;
        }
    }

    /// <summary>
    /// v3.14.3 PATCH: checkbox Click handler for the opt-in column.
    /// Mirrors the v1.2.7 SignalDataView pattern — WPF's
    /// DataGridCheckBoxColumn edit lifecycle is unreliable on .NET 10
    /// when the parent grid is IsReadOnly=True. The Click event fires
    /// regardless of edit-mode state, so it's the primary path for
    /// chart-plot opt-in.
    /// <para>
    /// Reads the CheckBox.IsChecked UI value (just toggled by the
    /// click) and forwards the explicit opt-in intent to the VM via
    /// <c>SetPlotOptIn</c>. The TwoWay binding on IsPlotted updates
    /// the row's INPC field as a side effect, but we don't depend on
    /// it — the UI-side IsChecked is the source of truth at click time.
    /// </para>
    /// </summary>
    /// <summary>
    /// v3.16.0 MINOR: open the DBC tree picker dialog. The user
    /// selects one or more signals; we call
    /// <c>TraceViewerViewModel.AddToWatch</c> for each (cross-source).
    /// v3.16.2 PATCH BUGFIX: after the picker returns, finalize the
    /// watch state (drop placeholder + refresh frame counts + plot all
    /// in one WPF render pass). This avoids the ItemContainerGenerator
    /// confusion that arises when AddToWatch's internal "Add row +
    /// Remove placeholder" sequence interleaves with the picker's
    /// burst of multiple AddToWatch calls.
    /// </summary>
    private void OnAddToWatchClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not TraceViewerViewModel vm) return;
        var doc = vm.GetDbcForPicker();
        if (doc is null) return;  // VM already surfaced a status message
        var pickerVm = new DbcTreePickerViewModel(doc);
        var dialog = new DbcTreePickerWindow(pickerVm) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;
        var added = new List<PeakCan.Host.Analysis.ViewModels.WatchedSignalRow>();
        foreach (var (canId, signalName) in dialog.SelectedSignals)
            added.AddRange(vm.AddToWatchForPickerAll(canId, signalName, vm.PickerSourceId, vm.PickerChannel));
        // 整条报文：每个接收帧一个点，画在独立车道（无信号定义也能加）。
        foreach (var (canId, messageName) in dialog.SelectedMessages)
            added.AddRange(vm.AddMessageToWatchForPickerAll(canId, messageName, vm.PickerSourceId, vm.PickerChannel));
        // Finalize after the AddToWatch burst settles: drop the
        // placeholder (if any), refresh frame counts, plot. One pass.
        vm.FinalizePickerAdds(added);
    }

    private void OnPlotCheckboxClick(object sender, RoutedEventArgs e)
    {
        // v3.16.4 PATCH BUGFIX (multi-agent review): the prior guard
        // `if (row.IsPlotted == isChecked) return;` was the cause of
        // the "☑ Plot click is a no-op" symptom. The CheckBox's
        // TwoWay binding writes the new IsPlotted value to
        // `row.IsPlotted` BEFORE the Click event fires, so by the
        // time we read it here, `row.IsPlotted == isChecked` is
        // ALWAYS true. The guard fired on every click → SetPlotOptIn
        // was never called → chart series was never added/removed.
        //
        // The fix: unconditionally call SetPlotOptIn with the
        // CheckBox.IsChecked (the UI's truth at click time). The VM
        // uses the new value to decide plot vs unplot. Matches the
        // working pattern in SignalDataView.xaml.cs (OnPlotCheckboxClick).
        if (sender is CheckBox { IsChecked: bool isChecked } cb
            && cb.DataContext is WatchedSignalRow row
            && DataContext is TraceViewerViewModel vm)
        {
            vm.SetPlotOptIn(row, isChecked);
        }
    }

    // === 监视列表拖拽重排 + 右键上移/下移 ===

    /// <summary>按下时的光标位置（拖拽起点）。null = 当前没有候选拖拽。</summary>
    private Point? _watchDragStart;

    /// <summary>按下时命中的行。挂在行对象上而不是行容器上——虚拟化
    /// <c>Recycling</c> 会复用容器，容器上的状态会串到别的行。</summary>
    private WatchedSignalRow? _watchDragRow;

    private void OnWatchGridPreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _watchDragStart = null;
        _watchDragRow = null;

        // 勾选框 / ✕ 按钮是 ButtonBase：在它们上面按下必须是「点击」，
        // 不能变成拖拽，否则用户勾一下曲线就把行拖走了。
        if (FindAncestor<System.Windows.Controls.Primitives.ButtonBase>(e.OriginalSource as DependencyObject) is not null)
            return;

        var row = FindWatchRow(e.OriginalSource as DependencyObject);
        if (row is null || row.IsPlaceholder) return;

        _watchDragStart = e.GetPosition(WatchGrid);
        _watchDragRow = row;
    }

    private void OnWatchGridMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_watchDragStart is null || _watchDragRow is null) return;
        if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed) return;

        var current = e.GetPosition(WatchGrid);
        if (Math.Abs(current.X - _watchDragStart.Value.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(current.Y - _watchDragStart.Value.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        // DoDragDrop 是阻塞的模态循环：先把状态清掉，避免拖拽期间的
        // MouseMove 重复进入这里再起一次拖拽。
        var row = _watchDragRow;
        _watchDragStart = null;
        _watchDragRow = null;

        DragDrop.DoDragDrop(WatchGrid, row, DragDropEffects.Move);
    }

    private void OnWatchGridDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(WatchedSignalRow))
            ? DragDropEffects.Move
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnWatchGridDrop(object sender, DragEventArgs e)
    {
        if (DataContext is not TraceViewerViewModel vm) return;
        if (e.Data.GetData(typeof(WatchedSignalRow)) is not WatchedSignalRow dragged) return;

        var from = vm.WatchedSignals.IndexOf(dragged);
        if (from < 0) return;

        var target = FindWatchRow(e.OriginalSource as DependencyObject);
        int to;
        if (target is not null && !target.IsPlaceholder)
        {
            to = vm.WatchedSignals.IndexOf(target);
        }
        else
        {
            // 没命中真实行：落到空白区/placeholder 视为「移到底部」，
            // 但向上拖过首行、落进列头或滚动条时必须落到顶部——否则
            // 用户往上拖一下反而被甩到最底部，与意图相反。
            to = IsAboveFirstRow(e) ? 0 : vm.WatchedSignals.Count - 1;
        }
        if (to < 0) return;

        vm.MoveWatchRowTo(from, to);
        e.Handled = true;
    }

    private void OnWatchGridContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var row = FindWatchRow(e.OriginalSource as DependencyObject);
        // 提示语行没有可移动的语义，不弹菜单。
        if (row is null || row.IsPlaceholder)
        {
            e.Handled = true;
            return;
        }
        WatchGrid.SelectedItem = row;
    }

    private void OnWatchRowMoveUpClick(object sender, RoutedEventArgs e) => ApplyWatchRowMove(sender, moveUp: true);

    private void OnWatchRowMoveDownClick(object sender, RoutedEventArgs e) => ApplyWatchRowMove(sender, moveUp: false);

    /// <summary>
    /// 右键菜单不继承 DataContext，只能经 PlacementTarget 回到 DataGrid 取选中行
    /// （与 Bench 面板同款写法）。
    /// </summary>
    private void ApplyWatchRowMove(object sender, bool moveUp)
    {
        if (sender is not MenuItem { Parent: ContextMenu { PlacementTarget: DataGrid grid } }) return;
        if (grid.SelectedItem is not WatchedSignalRow row) return;
        if (DataContext is not TraceViewerViewModel vm) return;

        if (moveUp) vm.MoveWatchRowUpCommand.Execute(row);
        else vm.MoveWatchRowDownCommand.Execute(row);
    }

    /// <summary>从命中的元素向上找行容器，取回它的数据项。</summary>
    private WatchedSignalRow? FindWatchRow(DependencyObject? source)
        => FindAncestor<DataGridRow>(source)?.Item as WatchedSignalRow;

    /// <summary>
    /// 指针是否落在首个数据行之上（列头带 / 表格上沿）。取不到首行时保守返回
    /// false —— 宁可落到末尾，也不要把用户往下拖的行莫名送到顶部。
    /// </summary>
    private bool IsAboveFirstRow(DragEventArgs e)
    {
        var firstRow = FindFirstRow();
        if (firstRow is null) return false;
        if (!firstRow.IsVisible) return false;
        var top = firstRow.TranslatePoint(new Point(0, 0), WatchGrid).Y;
        return e.GetPosition(WatchGrid).Y < top;
    }

    private DataGridRow? FindFirstRow()
    {
        for (int i = 0; i < WatchGrid.Items.Count; i++)
        {
            if (WatchGrid.ItemContainerGenerator.ContainerFromIndex(i) is DataGridRow row)
                return row;
        }
        return null;
    }

    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match) return match;
            source = source is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }
        return null;
    }

    // === v3.50.0 MINOR T3: green-line anchor drag handlers ===
    // v3.62.0: 蓝线左键拖拽 + 空白区域平移

    /// <summary>True while the user is dragging inside any PlotView. Gates
    /// <see cref="OnPlotViewMouseMove"/> so we only forward anchor updates
    /// during an active drag (otherwise every mouse hover would commit an
    /// anchor at the cursor X).</summary>
    private bool _isDraggingGreenLine;
    private bool _isDraggingBlueLine;

    private void OnPlotViewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ChangedButton != System.Windows.Input.MouseButton.Left) return;
        if (sender is not WpfPlot pv) return;
        if (pv.Plot is null) return;
        if (DataContext is not TraceViewerViewModel vm) return;

        // 像素坐标检测是否靠近锚线（避免时间域转换的精度损失）
        var pos = e.GetPosition(pv);
        double dpiScale = GetDpiScale(pv);
        var pixel = new Pixel((float)(pos.X * dpiScale), (float)(pos.Y * dpiScale));

        // 1) 靠近绿线 → 拖绿线
        if (vm.IsGreenLineAnchorActive && vm.IsGreenLineVisible)
        {
            try
            {
                var gp = pv.Plot.GetPixel(new Coordinates(vm.AnchorTimestampSeconds, 0));
                if (Math.Abs(pixel.X - gp.X) < 5)
                {
                    _isDraggingGreenLine = true;
                    if (sender is System.Windows.IInputElement ie) ie.CaptureMouse();
                    if (TryGetAnchorSeconds(sender, e, out var ts)) CommitAnchor(ts);
                    e.Handled = true;
                    return;
                }
            }
            catch { /* 图表未就绪，忽略 */ }
        }

        // 2) 靠近蓝线 → 拖蓝线
        if (vm.IsBlueLineAnchorActive && vm.IsBlueLineVisible)
        {
            try
            {
                var bp = pv.Plot.GetPixel(new Coordinates(vm.BlueAnchorTimestampSeconds, 0));
                if (Math.Abs(pixel.X - bp.X) < 5)
                {
                    _isDraggingBlueLine = true;
                    if (sender is System.Windows.IInputElement ie) ie.CaptureMouse();
                    if (TryGetAnchorSeconds(sender, e, out var ts)) CommitAnchorBlue(ts);
                    e.Handled = true;
                    return;
                }
            }
            catch { /* 图表未就绪，忽略 */ }
        }

        // 3) 绿线不存在 → 数据区首次创建并拖拽；轴区放行给 ScottPlot 平移
        if (!vm.IsGreenLineAnchorActive)
        {
            if (!IsInsideDataArea(pv, pixel)) return;

            _isDraggingGreenLine = true;
            if (sender is System.Windows.IInputElement ie) ie.CaptureMouse();
            if (TryGetAnchorSeconds(sender, e, out var ts)) CommitAnchor(ts);
            e.Handled = true;
            return;
        }

        // 4) 空白区域 → 不拦截，ScottPlot 处理平移
    }

    /// <summary>v3.50.2 PATCH T3: right-button click commits the BLUE
    /// comparison anchor at the cursor's X. Single-shot (no drag) — right
    /// drag is not bound to a follow-up, so the blue anchor is a
    /// discrete "click and place" interaction, distinct from the green
    /// anchor's drag-to-track UX.</summary>
    private void OnPlotViewRightButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ChangedButton != System.Windows.Input.MouseButton.Right) return;
        if (TryGetAnchorSeconds(sender, e, out var ts))
        {
            if (DataContext is TraceViewerViewModel vm)
            {
                vm.RefreshAtAnchorBlue(ts);
            }
            e.Handled = true;
        }
    }

    private void OnPlotViewMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        HideTrackerTooltip();
    }

    private void OnPlotViewMouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        bool wasDragging = _isDraggingGreenLine || _isDraggingBlueLine;
        _isDraggingGreenLine = false;
        _isDraggingBlueLine = false;
        if (wasDragging && sender is System.Windows.IInputElement ie)
            ie.ReleaseMouseCapture();
    }

    /// <summary>v3.62.0: WpfPlot 滚轮冒泡事件。
    /// ScottPlot 先在隧道阶段处理缩放，冒泡阶段我们标记已处理阻止 ScrollViewer 滚动。</summary>
    private void OnChartPlotMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        e.Handled = true;
    }

    private void OnPlotViewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        // 绿线拖拽
        if (_isDraggingGreenLine)
        {
            if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed) return;
            if (TryGetAnchorSeconds(sender, e, out var ts))
            {
                CommitAnchor(ts);
                e.Handled = true;
            }
            return;
        }

        // 蓝线拖拽
        if (_isDraggingBlueLine)
        {
            if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed) return;
            if (TryGetAnchorSeconds(sender, e, out var ts))
            {
                CommitAnchorBlue(ts);
                e.Handled = true;
            }
            return;
        }

        // 拖拽平移中不显示 tooltip
        if (e.LeftButton == System.Windows.Input.MouseButtonState.Pressed)
        {
            HideTrackerTooltip();
            return;
        }

        // 非拖拽 → cursor 反馈 + hover tooltip
        if (sender is WpfPlot pv && DataContext is TraceViewerViewModel vm)
        {
            var pos = e.GetPosition(pv);
            double dpiScale = GetDpiScale(pv);
            var pixel = new Pixel((float)(pos.X * dpiScale), (float)(pos.Y * dpiScale));

            bool nearLine = false;
            if (vm.IsGreenLineAnchorActive && vm.IsGreenLineVisible && pv.Plot is not null)
            {
                try
                {
                    var gp = pv.Plot.GetPixel(new Coordinates(vm.AnchorTimestampSeconds, 0));
                    if (Math.Abs(pixel.X - gp.X) < 5) nearLine = true;
                }
                catch { }
            }
            if (!nearLine && vm.IsBlueLineAnchorActive && vm.IsBlueLineVisible && pv.Plot is not null)
            {
                try
                {
                    var bp = pv.Plot.GetPixel(new Coordinates(vm.BlueAnchorTimestampSeconds, 0));
                    if (Math.Abs(pixel.X - bp.X) < 5) nearLine = true;
                }
                catch { }
            }
            pv.Cursor = nearLine ? System.Windows.Input.Cursors.SizeWE : System.Windows.Input.Cursors.Arrow;

            ShowTrackerTooltip(pv, pixel);
        }
    }

    /// <summary>v3.62.0 MINOR: WpfPlot Loaded handler. Delegates to VM.PopulatePlot
    /// so the VM-configured elements (LabelFormatter, color, scatter) are applied
    /// to the WpfPlot's internal Plot. Also wires the progressive fill RefreshCallback.</summary>
    private void OnChartPlotLoaded(object sender, RoutedEventArgs e)
    {
        // 视图已释放（VM Dispose 后才排到的 Loaded）：不得重新登记曲线/完成回调，
        // 否则闭包会重新钉住已脱离的 Plot。
        if (_disposed) return;
        if (sender is not WpfPlot plot) return;
        if (plot.DataContext is not TraceChartSeries series) return;
        if (DataContext is not TraceViewerViewModel vm) return;

        // Register the WpfPlot's Plot with the VM (for anchor lines, axis sync)
        vm.RegisterPlot(series.EffectiveKey, plot.Plot);

        // Let the VM populate the WpfPlot's Plot (scatter + axes + LabelFormatter).
        // 返回值表示本次是否新增了 Scatter：重挂载时曲线已存在，不重复添加。
        var addedScatter = vm.PopulatePlot(plot.Plot, series);
        var frameFocused = addedScatter && vm.ApplyPendingFrameFocus(series.EffectiveKey, plot.Plot);

        // 恢复路径的延迟 Apply（spec §4.4）：Plot 已登记且已填充，应用一次保存轴。
        // 重复 Loaded 是幂等重放：只改轴与标志，不重建 series。
        vm.NotifyPlotReady(series.EffectiveKey);

        // X-axis sync + wheel-axis behavior + double-click fit are all
        // wired here because UserInputProcessor lives on WpfPlot/IPlotControl.
        ConfigurePlotInteractivity(plot, series, vm);

        // Set up the RefreshCallback (VM → View bridge). 视图释放后填充任务可能仍在跑，
        // 回调必须自带守卫，避免触碰已移除视图与 WpfPlot。
        series.RefreshCallback = () =>
        {
            if (!_disposed && OverlayToggle.IsChecked != true) plot.Refresh();
        };

        // Wire the progressive fill callback so background decode triggers UI updates
        if (vm.TryGetActiveFillRequest(series.EffectiveKey, out var fillRequest))
        {
            fillRequest.RefreshCallback = () =>
            {
                if (!_disposed && OverlayToggle.IsChecked != true) plot.Refresh();
            };
        }

        // 方案 C-2: 填充完成后基于实际数据重新拟合 X/Y 轴。
        // Task 6 修复：只在首次建立该曲线时挂接。AvalonDock 的 Float/DockAll 会再次
        // 触发 Loaded；若重复订阅，既会泄漏 handler，也会用数据范围把用户当前
        // 缩放重置掉。重挂载时保持已有轴范围。
        var alreadyTracked = _completedHandlers.Contains(series.EffectiveKey);
        if (series.ProgressiveSource is not null
            && ShouldAttachCompletion(addedScatter, alreadyTracked))
        {
            Action<ProgressiveScatterSource> handler = source =>
            {
                var (actualMin, actualMax) = source.GetActualYRange();
                if (!TryComputeCompletionYRange(series, actualMin, actualMax,
                        out var yMin, out var yMax))
                {
                    return;  // 无有效范围
                }

                // v3.62.0: 切回 UI 线程操作 UI 元素。已排队回调必须自带 _disposed 守卫：
                // Dispose 只取消任务不够，队列里的回调仍可能晚到。
                DispatchGuarded(() =>
                {
                    if (plot.Plot is not null)
                    {
                        // 恢复管理的曲线：保存的 X 视口优先，完成拟合不得 AutoScale 改 X。
                        // 拖拽重排导致容器重建时同理：PopulatePlot 刚把重排前的 X 轴
                        // 写回去，这里再 AutoScale 就白做了。两条都走「不动 X」分支。
                        var restoreManaged = vm.IsViewportRestoreManaged(series.EffectiveKey)
                            || vm.ConsumeReorderXRestore(series.EffectiveKey);
                        ApplyCompletionFit(plot.Plot, yMin, yMax, fitX: !restoreManaged && !frameFocused);
                        if (OverlayToggle.IsChecked != true) plot.Refresh();
                    }
                });
            };

            // 保存 source + handler 对；Attach 遇到同 key 会先退订旧登记项的 source。
            _completedHandlers.Attach(series.EffectiveKey, series.ProgressiveSource, handler);

            // 修复竞态条件：若填充已在订阅前完成，立即触发 X/Y 轴适配
            if (series.ProgressiveSource.IsCompleted)
                handler(series.ProgressiveSource);
        }

        if (OverlayToggle.IsChecked != true) plot.Refresh();
    }

    /// <summary>Inverse-transform the cursor X to a timestamp, then SNAP to the
    /// nearest actual sample point.
    /// v3.62.0: ScottPlot GetCoordinates (with DPI correction) + binary search.</summary>
    private bool TryGetAnchorSeconds(object sender, System.Windows.Input.MouseEventArgs e,
                                     out double timestampSeconds)
    {
        timestampSeconds = double.NaN;
        if (sender is not WpfPlot pv) return false;
        if (DataContext is not TraceViewerViewModel) return false;

        var plot = pv.Plot;
        if (plot is null) return false;

        // Fix #1: Convert WPF DIP to device pixels for ScottPlot
        var posDip = e.GetPosition(pv);
        double dpiScale = GetDpiScale(pv);
        var posPixel = new ScottPlot.Pixel((float)(posDip.X * dpiScale), (float)(posDip.Y * dpiScale));

        var coordinates = plot.GetCoordinates(posPixel);
        if (double.IsNaN(coordinates.X) || double.IsInfinity(coordinates.X)) return false;

        // 点击圆点时和悬停提示选中同一个样本，点击空白处仍按最近时间吸附。
        if (PickMarker(pv, posPixel) is { } picked)
        {
            timestampSeconds = picked.Sample.X;
            return true;
        }
        if (pv == OverlayPlot) return TryGetOverlayAnchor(coordinates.X, out timestampSeconds);
        if (pv.DataContext is not TraceChartSeries series) return false;
        var idx = BinarySearchNearest(series.XValues, coordinates.X);
        if (idx < 0) return false;
        timestampSeconds = series.XValues[idx];
        return true;
    }

    /// <summary>Get the DPI scale factor for a WPF element (1.0 = 96 DPI).</summary>
    private static double GetDpiScale(System.Windows.FrameworkElement element)
    {
        var source = System.Windows.PresentationSource.FromVisual(element);
        if (source?.CompositionTarget != null)
            return source.CompositionTarget.TransformToDevice.M11;
        return 1.0;
    }

    /// <summary>Binary search for the index of the nearest timestamp in a sorted array.</summary>
    private static int BinarySearchNearest(IReadOnlyList<double> sorted, double target)
    {
        if (sorted.Count == 0) return -1;
        if (sorted.Count == 1) return 0;
        int lo = 0, hi = sorted.Count - 1;
        while (lo < hi - 1)
        {
            int mid = lo + (hi - lo) / 2;
            if (sorted[mid] <= target) lo = mid;
            else hi = mid;
        }
        // Return whichever of lo/hi is closer to target
        return Math.Abs(sorted[lo] - target) <= Math.Abs(sorted[hi] - target) ? lo : hi;
    }

    private void CommitAnchor(double timestampSeconds)
    {
        if (DataContext is TraceViewerViewModel vm)
        {
            vm.RefreshAtAnchor(timestampSeconds);
        }
    }

    private void CommitAnchorBlue(double timestampSeconds)
    {
        if (DataContext is TraceViewerViewModel vm)
        {
            vm.RefreshAtAnchorBlue(timestampSeconds);
        }
    }

    private (TraceChartSeries Series, Coordinates Sample)? PickMarker(WpfPlot pv, Pixel pixel) =>
        pv == OverlayPlot ? _overlay?.HitTest(pixel)
            : pv.DataContext is TraceChartSeries row ? TraceOverlay.HitTest(pv.Plot, row, pixel) : null;

    /// <summary>悬停读数吸附到真实圆点，线段中间不生成插值。</summary>
    private void ShowTrackerTooltip(WpfPlot pv, Pixel pixel)
    {
        var plot = pv.Plot;
        if (plot is null || !plot.LastRender.DataRect.HasArea || !IsInsideDataArea(pv, pixel))
        {
            HideTrackerTooltip();
            return;
        }

        var picked = PickMarker(pv, pixel);
        if (!picked.HasValue)
        {
            HideTrackerTooltip();
            return;
        }

        EnsureTooltipPopup();
        if (_tooltipPopup is null || _tooltipName is null || _tooltipTime is null || _tooltipValue is null) return;

        var (series, hit) = picked.Value;
        var tooltip = TraceTooltipContent.Format(
            series.DisplayName,
            hit.X,
            series.Source?.WallClockOrigin,
            hit.Y,
            series.Unit);
        _tooltipName.Text = tooltip.DisplayName;
        _tooltipTime.Text = tooltip.Time;
        _tooltipValue.Text = tooltip.Value;

        _tooltipPopup.PlacementTarget = pv;
        _tooltipPopup.Placement = PlacementMode.RelativePoint;
        var pos = Mouse.GetPosition(pv);
        _tooltipPopup.HorizontalOffset = pos.X + 12;
        _tooltipPopup.VerticalOffset = pos.Y + 16;
        _tooltipPopup.IsOpen = true;
    }

    private void HideTrackerTooltip()
    {
        if (_tooltipPopup is not null) _tooltipPopup.IsOpen = false;
    }

    private void EnsureTooltipPopup()
    {
        if (_tooltipPopup is not null) return;

        _tooltipName = new TextBlock { FontWeight = FontWeights.SemiBold, Foreground = Brushes.White };
        _tooltipTime = new TextBlock { Opacity = 0.9, Foreground = Brushes.White };
        _tooltipValue = new TextBlock { Opacity = 0.95, Foreground = Brushes.White };
        var stack = new StackPanel { Margin = new Thickness(8, 6, 8, 6) };
        stack.Children.Add(_tooltipName);
        stack.Children.Add(_tooltipTime);
        stack.Children.Add(_tooltipValue);
        var border = new Border
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(220, 24, 24, 24)),
            CornerRadius = new CornerRadius(4),
            IsHitTestVisible = false,
            Child = stack,
        };

        _tooltipPopup = new Popup
        {
            AllowsTransparency = true,
            StaysOpen = true,
            IsHitTestVisible = false,
            Child = border,
        };
    }

    /// <summary>
    /// Task 6 修复：判断本次 Loaded 是否需要挂接“填充完成”回调。
    /// 首次新增 Scatter（<paramref name="addedScatter"/>）必须挂接；
    /// 重挂载时曲线已存在且已登记（<paramref name="alreadyTracked"/>）则跳过，
    /// 避免重复订阅与缩放重置。抽成纯函数以便单测（M3）。
    /// </summary>
    internal static bool ShouldAttachCompletion(bool addedScatter, bool alreadyTracked)
        => addedScatter || !alreadyTracked;

    /// <summary>
    /// 填充完成后的 Y 范围判定（纯逻辑，可单测）。
    /// 报文车道 Y=累计接收帧数：恒从 0 起步，不套 10% padding（否则轴出现负数）。
    /// 信号车道沿用实际数据范围 + padding；无有效数据时回落到 DBC 量程。
    /// </summary>
    internal static bool TryComputeCompletionYRange(
        TraceChartSeries series, double actualMin, double actualMax,
        out double yMin, out double yMax)
    {
        ArgumentNullException.ThrowIfNull(series);

        if (series.IsMessage)
        {
            yMin = 0;
            yMax = Math.Max(actualMax, 1);
            return true;
        }

        if (actualMax - actualMin > 1e-9)
        {
            // 实际数据有效 → 用实际数据范围 + padding
            var range = actualMax - actualMin;
            var pad = range * 0.1;  // 10% padding
            yMin = actualMin - pad;
            yMax = actualMax + pad;
            return true;
        }

        // 实际数据无效（全 NaN 或单点） → fallback 到 DBC 范围
        var sig = series.Signal;
        if (sig is not null && sig.Min < sig.Max)
        {
            var range = sig.Max - sig.Min;
            var pad = range * 0.05;
            yMin = sig.Min - pad;
            yMax = sig.Max + pad;
            return true;
        }

        yMin = 0;
        yMax = 0;
        return false;
    }

    /// <summary>
    /// Task 6 修复：首次填充完成时同时拟合 X 与 Y。
    /// <para>
    /// 初始 <c>PopulatePlot</c> 可能只看到前缀点，X 会锁在前缀范围；完成回调只设 Y
    /// 会让后续点画在视口外。这里用完整数据 AutoScale 重设 X，再用精确 Y 覆盖
    /// （AutoScale 也会设置 Y）。只在填充完成时调用一次，不在每次重挂载时调用。
    /// </para>
    /// <para>
    /// Task 14：<paramref name="fitX"/> 为 false 时不得改 X——恢复管理的曲线保存了
    /// 用户视口，完成拟合只能用数据范围重设 Y，X 必须保留保存值（spec §4.4/§4.6）。
    /// </para>
    /// </summary>
    internal static void ApplyCompletionFit(Plot plot, double yMin, double yMax, bool fitX)
    {
        ArgumentNullException.ThrowIfNull(plot);
        // 与 PopulatePlot 同一口径：裸 Axes.AutoScale() 会把锚线 VerticalLine 的 X
        // 也算进范围。锚点跨 trace 保留，填充一完成 X 就被拉到旧锚点处，真实数据
        // 压成左边一条——PopulatePlot 那侧的修复等于白做。
        if (fitX) TraceViewerViewModel.AutoScaleDataPlottablesOnly(plot);
        plot.Axes.SetLimitsY(yMin, yMax);
    }

    /// <summary>
    /// 把动作排到 UI 线程执行，统一套 <see cref="_disposed"/> 守卫。
    /// 视图已释放时，即使回调早已入队也不会再触碰图表。
    /// </summary>
    private void DispatchGuarded(Action action)
    {
        void Guarded()
        {
            if (_disposed) return;
            action();
        }

        if (UiDispatchForTest is { } dispatch)
            _ = dispatch(Guarded);
        else
            Application.Current?.Dispatcher.InvokeAsync(Guarded);
    }

    /// <summary>测试接缝：替换 UI 调度，让已排队的拟合回调时序可控。</summary>
    internal Func<Action, Task>? UiDispatchForTest { get; set; }

    /// <summary>测试接缝：按生产同一守卫路径入队一个动作。</summary>
    internal void QueueGuardedActionForTest(Action action) => DispatchGuarded(action);

    private void ConfigurePlotInteractivity(WpfPlot plot, TraceChartSeries series, TraceViewerViewModel vm)
    {
        var responses = plot.UserInputProcessor.UserActionResponses;

        // WPF Loaded can fire more than once; keep exactly one sync response per plot.
        foreach (var old in responses.OfType<SharedXAxisSyncResponse>().ToList())
            responses.Remove(old);
        responses.Add(new SharedXAxisSyncResponse(
            series.EffectiveKey,
            vm.ChartViewModel.SyncXAxis,
            () => vm.IsXAxisSyncEnabled));

        var wheelZoom = responses.OfType<MouseWheelZoom>().FirstOrDefault();
        if (wheelZoom is not null) wheelZoom.ZoomAxisUnderMouse = true;

        // ScottPlot 5.0.55 defaults to DoubleClickBenchmark; replace it with Fit.
        foreach (var oldBenchmark in responses.OfType<DoubleClickBenchmark>().ToList())
            responses.Remove(oldBenchmark);
        foreach (var oldFit in responses.OfType<DoubleClickResponse>().ToList())
            responses.Remove(oldFit);
        responses.Add(new DoubleClickResponse(
            ScottPlot.Interactivity.StandardMouseButtons.Left,
            (control, _) => FitSubplot(control.Plot, series, vm, control)));
    }

    private void OnFitSubplotClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe
            && fe.DataContext is TraceChartSeries series
            && DataContext is TraceViewerViewModel vm
            && vm.TryGetPlot(series.EffectiveKey, out var plot))
        {
            FitSubplot(plot, series, vm);
        }
    }

    private static void FitSubplot(Plot plot, TraceChartSeries series, TraceViewerViewModel vm, IPlotControl? control = null)
    {
        if (TryGetYFitRange(series, out var yMin, out var yMax))
            plot.Axes.SetLimitsY(yMin, yMax);

        var xMax = vm.TotalDuration > 0 ? vm.TotalDuration : 1.0;
        plot.Axes.SetLimitsX(0, xMax);
        vm.ChartViewModel.SyncXAxis(0, xMax);
        series.RefreshCallback?.Invoke();
    }

    /// <summary>
    /// 双击 / [Fit] 的 Y 范围：与完成回调同口径——报文车道恒 0 起步；
    /// 信号车道用实际数据范围 + padding（无数据时回落 DBC 量程）。
    /// </summary>
    internal static bool TryGetYFitRange(TraceChartSeries series, out double yMin, out double yMax)
    {
        yMin = double.NaN;
        yMax = double.NaN;

        if (series.ProgressiveSource is not null)
        {
            var (min, max) = series.ProgressiveSource.GetActualYRange();
            return TryComputeCompletionYRange(series, min, max, out yMin, out yMax);
        }

        var sig = series.Signal;
        if (sig is not null && sig.Min < sig.Max)
        {
            var pad = (sig.Max - sig.Min) * 0.05;
            yMin = sig.Min - pad;
            yMax = sig.Max + pad;
            return true;
        }

        return false;
    }

    private static bool IsInsideDataArea(WpfPlot pv, Pixel pixel)
    {
        if (pv.Plot?.LastRender is not { } render) return false;
        return render.DataRect.Contains(pixel);
    }
}
