using System.ComponentModel;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 把 <see cref="TraceViewModel.SelectedEntry"/> 转成证据引用发给上下文（2b）。
/// <para>
/// <b>订阅挂在实例生命周期上，不挂 Loaded/Unloaded。</b>AvalonDock 浮动/停回会
/// 触发多次 Unloaded→Loaded，挂那里会让一次选中广播多次（子 spec §6.4 生命周期契约）。
/// </para>
/// </summary>
public sealed class TraceSelectionPublisher : IDisposable
{
    private readonly WorkspaceContext _context;
    private readonly TraceViewModel _vm;
    private readonly EvidenceSourceIdProvider _sourceId;
    private readonly string _viewInstanceId;
    /// <summary>是否已释放（测试探针：移除视图后发布者必须停止广播）。</summary>
    internal bool IsDisposed { get; private set; }

    public TraceSelectionPublisher(
        WorkspaceContext context, TraceViewModel vm,
        EvidenceSourceIdProvider sourceId, string viewInstanceId)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        _sourceId = sourceId ?? throw new ArgumentNullException(nameof(sourceId));
        _viewInstanceId = viewInstanceId;
        _vm.PropertyChanged += OnVmPropertyChanged;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (IsDisposed || e.PropertyName != nameof(TraceViewModel.SelectedEntry)) return;

        // null 也必须广播。Clear()、右键空白区（TraceView.xaml.cs）都会把
        // SelectedEntry 置 null；若在这里静默 return，context 会留着上一条证据，
        // Signal 侧仍显示已定位，而 Trace 侧其实已经没有选中——两边脱节。
        if (_vm.SelectedEntry is not { } entry)
        {
            _context.ClearSelectedEvidence();
            return;
        }

        // Trace 侧证据只有帧坐标，没有信号名——Signal 侧定位时由定位器查 DBC 补全。
        _context.PublishTraceEvidence(new EvidenceRef(
            _sourceId.Current,
            entry.Channel.Handle,
            entry.Timestamp.TotalMicroseconds,
            _viewInstanceId,
            FrameIdRaw: entry.Id.Raw,
            FrameIsExtended: entry.Id.Format == PeakCan.HIL.Core.FrameFormat.Extended));
    }

    public void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;
        _vm.PropertyChanged -= OnVmPropertyChanged;
    }
}
