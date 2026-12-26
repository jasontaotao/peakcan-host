using PeakCan.Host.Analysis.Evidence;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 延迟解析的 <see cref="IEvidenceQuery"/> 包装：用于打断
/// IEvidenceQuery → AppEvidenceQuery → UdsLogAnalysisViewModel → AiConversationViewModel
/// 的构造循环。首次查询时才从容器解析真实实现并缓存。
/// </summary>
public sealed class DeferredEvidenceQuery : IEvidenceQuery
{
    private readonly Lazy<IEvidenceQuery> _inner;

    public DeferredEvidenceQuery(Func<IEvidenceQuery> resolve)
    {
        ArgumentNullException.ThrowIfNull(resolve);
        _inner = new Lazy<IEvidenceQuery>(resolve);
    }

    public Task<EvidenceQueryPage> QueryAsync(EvidenceQuery query, CancellationToken ct)
        => _inner.Value.QueryAsync(query, ct);
}
