using System.ComponentModel;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 把 <see cref="SignalViewModel.SelectedSignalKey"/> 转成证据引用发给上下文（2b）。
/// 选中是键不是引用（子 spec §6.4 ★ 行），证据坐标从当前行取。
/// </summary>
public sealed class SignalSelectionPublisher : IDisposable
{
    private readonly WorkspaceContext _context;
    private readonly SignalViewModel _vm;
    private readonly EvidenceSourceIdProvider _sourceId;
    private readonly string _viewInstanceId;
    /// <summary>本发布者最后一次真正写入 context 的证据实例（所有权凭证）。</summary>
    private EvidenceRef? _lastPublished;
    /// <summary>是否已释放（测试探针：移除视图后发布者必须停止广播）。</summary>
    internal bool IsDisposed { get; private set; }

    public SignalSelectionPublisher(
        WorkspaceContext context, SignalViewModel vm,
        EvidenceSourceIdProvider sourceId, string viewInstanceId)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        _sourceId = sourceId ?? throw new ArgumentNullException(nameof(sourceId));
        // 清空所有权按视图实例精确匹配：空实例 ID 会在清空时抛，提前到构造期暴露。
        ArgumentException.ThrowIfNullOrWhiteSpace(viewInstanceId);
        _viewInstanceId = viewInstanceId;
        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.ChartFrameLocateRequested += OnChartFrameLocateRequested;
    }

    private void OnChartFrameLocateRequested(SignalSampleFrame frame)
    {
        if (IsDisposed) return;
        _context.ClearLocateFailure();
        var evidence = new EvidenceRef(
            _sourceId.Current,
            frame.Channel.Handle,
            frame.TimestampMicroseconds,
            _viewInstanceId,
            FrameIdRaw: frame.FrameIdRaw,
            FrameIsExtended: frame.FrameIsExtended,
            MessageName: frame.Message,
            SignalName: frame.Signal,
            Origin: EvidenceOrigin.Signal)
        {
            SourceRevision = _sourceId.CurrentRevision,
        };
        _context.PublishSignalEvidence(evidence);
        if (ReferenceEquals(_context.SelectedEvidence, evidence))
            _lastPublished = evidence;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (IsDisposed || e.PropertyName != nameof(SignalViewModel.SelectedSignalKey)) return;

        // null 也必须广播，理由同 TraceSelectionPublisher：Reset（换 DBC）会清空
        // 选中，静默跳过会让 context 留着旧证据。
        if (_vm.SelectedSignalKey is not { } key)
        {
            _context.ClearSelectedEvidenceIfOwned(_lastPublished, _viewInstanceId);
            return;
        }

        // 键在 Latest 里但不在 FilteredSignals 里（被搜索过滤掉）：这是行级失败，
        // 上报原因但不动 unresolved。键连 Latest 里都没有（Reset 刚清过）：同样是
        // 行级失败，文案不同。
        if (_vm.FindByKey(key) is not { } row)
        {
            var desc = _vm.DescribeSignal(key);
            _context.ReportLocateFailure(
                _vm.ExistsInLatest(key)
                    ? $"信号 {desc} 被搜索过滤掉，不在当前表格中"
                    : $"信号 {desc} 已不存在（DBC 可能已更换）");
            return;
        }

        _context.ClearLocateFailure();
        var evidence = new EvidenceRef(
            _sourceId.Current,
            row.Channel.Handle,
            row.TimestampMicroseconds,
            _viewInstanceId,
            FrameIdRaw: row.FrameIdRaw,
            FrameIsExtended: row.FrameIsExtended,
            MessageName: key.Message,
            SignalName: key.Signal,
            // 显式标信号侧：默认值 Trace 会让定位器走「帧 → 信号」，方向反了。
            Origin: EvidenceOrigin.Signal)
        {
            SourceRevision = _sourceId.CurrentRevision,
        };
        _context.PublishSignalEvidence(evidence);
        // 只有真正写入 context 的那次发布才算「我发布的」：定位器抑制期间的
        // 回环发布不能覆盖所有权，否则之后清空会拿一个 context 从未持有的实例去比。
        if (ReferenceEquals(_context.SelectedEvidence, evidence))
            _lastPublished = evidence;
    }

    public void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;
        _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm.ChartFrameLocateRequested -= OnChartFrameLocateRequested;
    }
}
