using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Hosting;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class SignalViewModel
{
    // Flow B: Selection (v1.2.3 PATCH-2 + earlier).
    // Methods moved verbatim from SignalViewModel.cs.
    //
    // Cross-flow callers (stay as plain calls via partial-class visibility):
    //   - Dispose -> _drainTimer (Flow A state)
    //   - Reset -> _chartVm (DI field, main), Latest (state, main)
    //   - OnSignalSelectionChanged -> _chartVm (DI field, main)
    //   - HandlePlotCheckboxClick -> OnSignalSelectionChanged (intra-flow)
    //   - ApplyEntries -> Upsert (Flow A) + ApplyFilter (Flow D)

    /// <summary>
    /// v1.2.3 PATCH-2: the <see cref="System.Threading.Timer"/> must
    /// be disposed to release its finalizer-thread callback. The
    /// production VM is a DI singleton (Task 16 high-2 review fix
    /// said "no IDisposable because VM lives for the whole app
    /// lifetime"), but with PATCH-2 the timer holds a strong
    /// reference to <c>this</c> via the <c>OnDrainTick</c> delegate,
    /// so we promote the VM to <see cref="IDisposable"/> and have
    /// <c>AppHostBuilder</c> register it as <c>IHostedService</c> so
    /// the host disposes it on shutdown. The cost is a single
    /// <c>Dispose</c> call; the benefit is the timer no longer
    /// prevents the VM from being collected in test contexts and
    /// cleans up cleanly on app exit.
    /// </summary>
    public void Dispose()
    {
        if (_chartVm is not null)
            _chartVm.PropertyChanged -= OnChartVmPropertyChanged;
        _drainTimer.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// 当前选中的信号行，以 <c>(Message, Signal)</c> 键表示（2b）。
    /// <para>
    /// <b>存键，不存 <see cref="SignalEntry"/> 引用。</b>键不依赖行对象身份——
    /// 无论行对象是否被替换（2b Task 1 之前是每 drain 换、之后是原地更新），
    /// 键都指向同一逻辑行；未来的多实例与重建也一样成立。
    /// </para>
    /// </summary>
    [ObservableProperty]
    private SignalRowKey? _selectedSignalKey;

    /// <summary>
    /// 2b：<see cref="Reset"/>（换 DBC）必须同时清掉选中键。
    /// <para>
    /// 不清的话，选中键会指向上一份 DBC 里才有的信号——新 DBC 的表格里
    /// 找不到它，发布者会报「已不存在」，但用户看到的是「我明明清空了表格，
    /// 为什么还提示上一个信号的问题」。子 spec §6.4 证据清除语义表：
    /// <c>Reset</c> 与 <c>Clear</c> 同档。
    /// </para>
    /// </summary>
    private void ClearSelectionOnReset() => SelectedSignalKey = null;

    /// <summary>
    /// 按选中键查找当前行。找不到返回 null（行可能被搜索过滤移出，或被 Reset 清掉）。
    /// 视图用它把 <see cref="SelectedSignalKey"/> 同步回 <c>DataGrid.SelectedItem</c>。
    /// </summary>
    public SignalEntry? FindByKey(SignalRowKey? key)
    {
        if (key is not { } k) return null;
        foreach (var e in FilteredSignals)
            if (e.Key == k) return e;
        return null;
    }

    /// <summary>
    /// 反向定位入口（2b）：按证据的 <c>(Channel, Message, Signal)</c> 选中该行。
    /// <para>
    /// 调用方（<c>Workspace.Context.EvidenceLocator</c>）负责抑制回环广播；
    /// 本方法只改状态，不知道广播的存在。
    /// </para>
    /// </summary>
    /// <returns>true 表示找到了该行并已选中；false 是行级失败，调用方必须上报原因。</returns>
    public bool SelectSignalByKey(SignalRowKey key)
    {
        foreach (var e in FilteredSignals)
        {
            if (e.Key != key) continue;
            SelectedSignalKey = key;
            return true;
        }
        return false;
    }

    /// <summary>图表曲线点定位请求（携带精确来源帧身份，交由发布者写入证据）。</summary>
    public event Action<SignalSampleFrame>? ChartFrameLocateRequested;

    /// <summary>从图表 X 坐标最近的带帧样本返回源帧；无样本/无帧身份返回 false。</summary>
    public bool RequestLocateChartPoint(double relativeX)
    {
        if (_chartVm is null
            || !_chartVm.TryGetNearestFrame(relativeX, out var key, out var frame))
            return false;
        return LocateChartFrame(key, frame);
    }

    internal bool RequestLocateChartMarker(OxyPlot.ScreenPoint cursor)
    {
        if (_chartVm is null || !_chartVm.TryGetMarkerFrame(cursor, out var key, out var frame))
            return false;
        return LocateChartFrame(key, frame);
    }

    private bool LocateChartFrame(SignalRowKey key, SignalSampleFrame frame)
    {
        SelectedSignalKey = key;
        ChartFrameLocateRequested?.Invoke(frame);
        return true;
    }

    public bool ExistsInLatest(SignalRowKey key)
    {
        foreach (var e in Latest)
            if (e.Key == key) return true;
        return false;
    }

    /// <summary>定位/失败文案用的信号显示名（含通道标签）。</summary>
    public string DescribeSignal(SignalRowKey key)
        => $"{key.Message}.{key.Signal} ({_channelLabels.Resolve(key.Channel)})";

    /// <summary>
    /// 定位失败的原因，供视图页头显示（子 spec §6.4：UI 在定位目标视图的页头
    /// 显示该文案，不得用「什么都不发生」冒充成功）。
    /// <para>
    /// 由 <c>EvidenceLocator</c> 经组合根写入；VM 不知道 <c>WorkspaceContext</c> 的存在。
    /// 空串表示上次定位成功或还没定位过。
    /// </para>
    /// </summary>
    [ObservableProperty]
    private string _locateFailureText = "";

    /// <summary>
    /// 当前共享证据所属的源已失效时的提示（子 spec §6.4「源失效时证据保留」：
    /// 视图层据此把该证据显示为失效样式）。
    /// <para>
    /// 与 <see cref="LocateFailureText"/> 是**两个层级**：那个说「这次为什么没定位成功」
    /// （帧级/行级），这个说「这条证据本身已经不可信了」（源级）。§6.4 明确要求
    /// 源失效时 <c>LastLocateFailure</c> 保持原值，所以不能共用一条文案通道。
    /// </para>
    /// <para>空串表示当前没有失效证据。</para>
    /// </summary>
    [ObservableProperty]
    private string _evidenceStaleText = "";

    /// <summary>
    /// Clear the decoded-signal table. Called by
    /// <see cref="DbcViewModel"/> after a fresh DBC load so the grid
    /// does not display stale entries from a previous parse.
    /// Also resets the signal chart when present.
    /// </summary>
    public void Reset()
    {
        // 换 DBC 时连待应用缓冲一起丢：否则最近一个 drain 窗口内旧文档的
        // 帧还会在下一 tick 被写进新表。
        lock (_pendingLock)
        {
            _pendingEntries.Clear();
        }
        Latest.Clear();
        // 表格绑的是 FilteredSignals 而不是 Latest：只清 Latest 会把上一份 DBC
        // 的信号留在表里，直到下一帧解码才被替换（换 DBC 后显示上自相矛盾）。
        FilteredSignals.Clear();
        _chartVm?.Reset();
        // P0 空态判据走的是"Latest 为空"——这里不补通知，换 DBC 后
        // "还没有解码出信号"面板就永远不会出现。
        NotifyEmptyStateChanged();

        // 2b：换 DBC 后旧的选中键指向上一份文档才有的信号，必须一并清掉。
        ClearSelectionOnReset();
    }

    internal void ResetChannel(ushort handle)
    {
        lock (_pendingLock)
        {
            foreach (var key in _pendingEntries.Keys.Where(k => k.Channel.Handle == handle).ToArray())
                _pendingEntries.Remove(key);
        }
        foreach (var row in Latest.Where(r => r.Channel.Handle == handle).ToArray())
        {
            _chartVm?.RemoveSignal(row.Key);
            FilteredSignals.Remove(row);
            Latest.Remove(row);
        }
        if (SelectedSignalKey?.Channel.Handle == handle) ClearSelectionOnReset();
        NotifyEmptyStateChanged();
    }

    /// <summary>
    /// Called when a signal's IsSelected checkbox changes in the view.
    /// Adds or removes the signal from the chart.
    /// </summary>
    /// <param name="key">Signal identity (channel + message + signal).</param>
    /// <param name="isSelected">Whether the checkbox is checked.</param>
    public void OnSignalSelectionChanged(SignalRowKey key, bool isSelected)
    {
        if (_chartVm is null) return;
        var displayName = SignalLabelFormatter.Format(key.Signal, _channelLabels.Resolve(key.Channel));
        if (isSelected)
            _chartVm.AddSignal(key, displayName);
        else
            _chartVm.RemoveSignal(key);
    }

    /// <summary>
    /// v1.2.10: routing layer for the Signal tab's per-row Plot checkbox.
    /// Takes the checkbox's UI-side IsChecked (just toggled by the click)
    /// rather than the SignalEntry's source-side IsSelected (which can be
    /// stale because DrainPending replaces the entry in Latest[i] every
    /// frame, and the row's DataContext can target the NEW entry by the
    /// time the Click handler runs). Centralised here so unit tests can
    /// verify the routing without spinning up a WPF UserControl.
    /// </summary>
    public void HandlePlotCheckboxClick(SignalEntry entry, bool isChecked)
        => OnSignalSelectionChanged(entry.Key, isChecked);

    // Bulk apply a batch of decoded entries. Always invoked on the UI
    // thread (either via InvokeAsync from ApplyFrame, or inline when
    // the dispatcher is null in test context). Single insertion pass
    // per batch — the per-entry Upsert is O(N) so the total is O(N*M)
    // where N=batch size, M=current row count. Acceptable for typical
    // batch sizes (1 frame per ApplyFrame call from the SDK thread;
    // < 50 signals per DBC message).
    private void ApplyEntries(IReadOnlyList<SignalEntry> entries)
    {
        foreach (var e in entries) Upsert(e);
        ApplyFilter();
    }
}
