using System.ComponentModel;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Analysis.Uds;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// UDS 离线分析页的选中 → 共享证据（9d）。
/// <para>
/// <b>Report 只用于清空，永不发布：</b>源生命周期由 <see cref="UdsOfflineSourceTracker"/>
/// 独占；两个订阅者都因 Report 发布会产生「刚选中就 stale」的顺序竞态。
/// </para>
/// <para>
/// <b>源已 unresolved 时仍发布：</b>全局契约是「源失效后用户仍可选中，那条选中
/// 就是当前证据，只是定位器不跟随」（<see cref="WorkspaceContext.Publish"/>）。
/// 离线域不得给这条契约开相反的特例。
/// </para>
/// </summary>
public sealed class UdsOfflineSelectionPublisher : IDisposable
{
    private readonly WorkspaceContext _context;
    private readonly UdsLogAnalysisViewModel _vm;
    private readonly ILogger<UdsOfflineSelectionPublisher> _logger;
    private readonly Func<string, long>? _sourceRevisionProvider;
    private EvidenceRef? _lastPublished;
    private bool _disposed;

    public UdsOfflineSelectionPublisher(
        WorkspaceContext context,
        UdsLogAnalysisViewModel vm,
        ILogger<UdsOfflineSelectionPublisher> logger,
        Func<string, long>? sourceRevisionProvider = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _sourceRevisionProvider = sourceRevisionProvider;
        _vm.PropertyChanged += OnVmPropertyChanged;
    }

    /// <summary>测试探针：释放后必须停止发布。</summary>
    internal bool IsDisposed => _disposed;

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed) return;

        if (e.PropertyName == nameof(UdsLogAnalysisViewModel.Report))
        {
            // 分析起点 / 失败 / 取消都会把 Report 置空：之前发布的证据失去所指。
            if (_vm.Report is null)
                _context.ClearSelectedEvidenceIfOwned(_lastPublished, UdsOfflineEvidence.ViewInstanceId);
            return;
        }

        if (e.PropertyName != nameof(UdsLogAnalysisViewModel.SelectedTransaction)) return;

        if (_vm.SelectedTransaction is not { } transaction)
        {
            _context.ClearSelectedEvidenceIfOwned(_lastPublished, UdsOfflineEvidence.ViewInstanceId);
            return;
        }

        if (!TryBuild(transaction, out var evidence))
        {
            // 新选中不可发布：context 不得继续指着旧事务。
            _context.ClearSelectedEvidenceIfOwned(_lastPublished, UdsOfflineEvidence.ViewInstanceId);
            _logger.LogWarning(
                "uds offline selection is not publishable: hasReport={HasReport}, index={Index}",
                _vm.Report is not null, transaction.Index);
            return;
        }

        _context.PublishUdsEvidence(evidence);
        // 定位器写选中时处于 SuppressBroadcast：那次发布「当作没发生」，
        // 不能覆盖所有权，否则之后清空会拿 context 从未持有的实例去比。
        if (ReferenceEquals(_context.SelectedEvidence, evidence))
            _lastPublished = evidence;
    }

    private bool TryBuild(UdsOfflineTransaction transaction, out EvidenceRef evidence)
    {
        evidence = null!;

        if (_vm.Report is not { } report) return false;
        if (!report.Transactions.Any(t => ReferenceEquals(t, transaction))) return false;
        if (transaction.Index <= 0) return false;
        if (UdsOfflineEvidence.CoordinateOf(report, transaction) is not { } coordinate) return false;

        var candidate = new EvidenceRef(
            report.SourceId,
            coordinate.ChannelHandle,
            coordinate.TimestampMicroseconds,
            UdsOfflineEvidence.ViewInstanceId,
            FrameIdRaw: coordinate.FrameIdRaw,
            FrameIsExtended: coordinate.IsExtended,
            Origin: EvidenceOrigin.UdsOffline,
            TransactionIndex: transaction.Index)
        {
            SourceRevision = _sourceRevisionProvider?.Invoke(report.SourceId) ?? 0,
        };

        if (!UdsOfflineEvidence.IsValid(candidate)) return false;

        evidence = candidate;
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _vm.PropertyChanged -= OnVmPropertyChanged;
    }
}
