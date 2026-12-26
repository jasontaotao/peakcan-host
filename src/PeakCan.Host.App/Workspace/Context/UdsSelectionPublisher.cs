using PeakCan.Host.App.Services.Uds;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 把 <c>UdsViewModel.SelectedTransaction</c> 转成证据引用发给上下文。
/// <para>
/// <b>防线放在发布者，不放在 UI</b>：不依赖「DataGrid 行不可点」这种自觉约束——
/// 服务层直接拒绝构造无身份的证据。
/// </para>
/// <para>
/// <b>四个响应字段缺一不可</b>：定位器按四项精确匹配（ID + 格式 + 通道 + 时间戳）。
/// 缺格式会让它跳过格式比较、退化成三项，可能选中同号异格式的帧；缺其余任一项
/// 则根本无从定位。
/// </para>
/// </summary>
public sealed class UdsSelectionPublisher : IDisposable
{
    private readonly WorkspaceContext _context;
    private readonly string _viewInstanceId;
    private readonly Func<long>? _sourceRevisionProvider;
    /// <summary>本发布者最后一次真正写入 context 的证据实例（所有权凭证）。</summary>
    private EvidenceRef? _lastPublished;
    private bool _disposed;

    public UdsSelectionPublisher(
        WorkspaceContext context, string viewInstanceId,
        Func<long>? sourceRevisionProvider = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        ArgumentException.ThrowIfNullOrWhiteSpace(viewInstanceId);
        _viewInstanceId = viewInstanceId;
        _sourceRevisionProvider = sourceRevisionProvider;
    }

    /// <summary>测试探针：释放后必须停止广播。</summary>
    internal bool IsDisposed => _disposed;

    /// <summary>
    /// 发布一条事务的证据。<paramref name="transaction"/> 为 null 表示清空选中。
    /// </summary>
    /// <param name="transaction">选中的事务；null 表示清空。</param>
    /// <param name="sourceId">实时会话 ID；调用方从会话提供者取。</param>
    public void Publish(UdsTransaction? transaction, string sourceId = "")
    {
        if (_disposed) return;

        if (transaction is null)
        {
            // 只清自己发布的证据：离线/其它视图发布的当前证据不属于本发布者。
            _context.ClearSelectedEvidenceIfOwned(_lastPublished, _viewInstanceId);
            return;
        }

        // 只有这四类有响应侧数据。Pending / TimedOut 没有帧可指向。
        if (transaction.State is UdsTransactionState.Pending or UdsTransactionState.TimedOut)
        {
            _context.ClearSelectedEvidenceIfOwned(_lastPublished, _viewInstanceId);
            return;
        }

        if (transaction.ResponseChannelHandle is not { } channel
            || transaction.ResponseTimestampMicroseconds is not { } ts
            || transaction.ResponseFrameIdRaw is not { } frameId
            || transaction.ResponseFrameIsExtended is not { } isExtended)
        {
            // 清掉上一条，不构造假证据。用 0 兜底会让定位器报「尚未收到」——
            // 而真实原因是「这条事务没有完整的响应身份」。
            _context.ClearSelectedEvidenceIfOwned(_lastPublished, _viewInstanceId);
            return;
        }

        var evidence = new EvidenceRef(
            SourceId: sourceId,
            ChannelHandle: channel,
            TimestampMicroseconds: ts,
            ViewInstanceId: _viewInstanceId,
            FrameIdRaw: frameId,
            FrameIsExtended: isExtended,
            Origin: EvidenceOrigin.Uds)
        {
            SourceRevision = _sourceRevisionProvider?.Invoke() ?? 0,
        };
        _context.PublishUdsEvidence(evidence);
        // 只有真正写入 context 的那次发布才算「我发布的」：定位器抑制期间的
        // 回环发布不能覆盖所有权，否则之后清空会拿一个 context 从未持有的实例去比。
        if (ReferenceEquals(_context.SelectedEvidence, evidence))
            _lastPublished = evidence;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
    }
}
