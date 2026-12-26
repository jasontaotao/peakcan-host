using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Resources;

namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>
/// 工程资源运行时台账：已提交视图对读取方可见；事务暂存期间不可见，Commit 原子合并，
/// 未 Commit 的 Dispose 丢弃暂存，不影响当前工程。
/// </summary>
public sealed class ProjectResources : IProjectResources
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ProjectResourceRef> _committed = new(StringComparer.Ordinal);
    private readonly IDataSourceRegistry? _dataSources;
    private readonly ILogger<ProjectResources> _logger;

    public ProjectResources(
        IDataSourceRegistry? dataSources = null,
        ILogger<ProjectResources>? logger = null)
    {
        _dataSources = dataSources;
        _logger = logger ?? NullLogger<ProjectResources>.Instance;
    }

    public IReadOnlyList<ProjectResourceRef> All
    {
        get
        {
            lock (_gate) return _committed.Values.ToList();
        }
    }

    public event Action? Changed;

    public IProjectResourceTransaction BeginTransaction() => new Transaction(this);

    public bool TryGet(string id, out ProjectResourceRef reference)
    {
        lock (_gate) return _committed.TryGetValue(id, out reference!);
    }

    public void Unregister(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        bool removed;
        lock (_gate) removed = _committed.Remove(id);
        if (!removed) return;

        // 资源卸载：使依赖它的来源版本失效，旧证据随后按版本校验报失效。
        // 每个依赖来源单独隔离异常，保证其余来源照常失效、Changed 照常通知。
        if (_dataSources is not null)
        {
            foreach (var reference in _dataSources.Active)
            {
                if (!string.Equals(reference.ResourceId, id, StringComparison.Ordinal)) continue;
                try
                {
                    _dataSources.Invalidate(reference.Key);
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex, "Project resource {ResourceId} dependent source {SourceId} invalidation failed",
                        id, reference.Key.SourceId);
                }
            }
        }

        RaiseChanged();
    }

    private Dictionary<string, ProjectResourceRef?> CommitStaging(
        Dictionary<string, ProjectResourceRef> staging)
    {
        var previous = new Dictionary<string, ProjectResourceRef?>(StringComparer.Ordinal);
        if (staging.Count == 0) return previous;
        lock (_gate)
        {
            foreach (var (id, reference) in staging)
            {
                previous[id] = _committed.TryGetValue(id, out var old) ? old : null;
                _committed[id] = reference;
            }
        }

        RaiseChanged();
        return previous;
    }

    private void RollbackStaging(Dictionary<string, ProjectResourceRef?> previous)
    {
        if (previous.Count == 0) return;
        var removed = new List<string>();
        lock (_gate)
        {
            foreach (var (id, old) in previous)
            {
                if (old is null)
                {
                    if (_committed.Remove(id)) removed.Add(id);
                }
                else
                {
                    _committed[id] = old;
                }
            }
        }

        // 被撤销掉的新资源若仍被来源引用，必须让来源失效，避免悬空引用。
        if (_dataSources is not null && removed.Count > 0)
        {
            foreach (var reference in _dataSources.Active)
            {
                if (reference.ResourceId is null || !removed.Contains(reference.ResourceId)) continue;
                try
                {
                    _dataSources.Invalidate(reference.Key);
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex, "Project resource rollback source {SourceId} invalidation failed",
                        reference.Key.SourceId);
                }
            }
        }

        RaiseChanged();
    }

    /// <summary>逐订阅者隔离通知：单个订阅者抛异常不得阻断其他订阅者或上层清理流程。</summary>
    private void RaiseChanged()
    {
        var handler = Changed;
        if (handler is null) return;
        foreach (Action subscriber in handler.GetInvocationList())
        {
            try
            {
                subscriber();
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex, "ProjectResources.Changed subscriber {Subscriber} failed",
                    subscriber.Method.DeclaringType?.FullName ?? "?");
            }
        }
    }

    private sealed class Transaction : IProjectResourceTransaction
    {
        private readonly ProjectResources _owner;
        private readonly Dictionary<string, ProjectResourceRef> _staging = new(StringComparer.Ordinal);
        private Dictionary<string, ProjectResourceRef?>? _previous;
        private bool _committed;
        private bool _rolledBack;
        private bool _disposed;

        public Transaction(ProjectResources owner) => _owner = owner;

        public ProjectResourceRef Stage(
            ResourceKind kind,
            string id,
            string? path,
            string? fingerprint,
            string? version = null,
            string? persistedKind = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            ThrowIfFinished();
            var reference = new ProjectResourceRef(
                kind, id, path, fingerprint, version, ResourceState.Loaded, persistedKind);
            _staging[id] = reference;
            return reference;
        }

        public void UpdateState(string id, ResourceState state)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            ThrowIfFinished();
            if (_staging.TryGetValue(id, out var staged))
            {
                _staging[id] = staged with { State = state };
                return;
            }

            if (_owner.TryGet(id, out var committed))
            {
                _staging[id] = committed with { State = state };
                return;
            }

            throw new InvalidOperationException($"resource '{id}' is not registered");
        }

        public void Commit()
        {
            ThrowIfFinished();
            var staging = new Dictionary<string, ProjectResourceRef>(_staging, StringComparer.Ordinal);
            _previous = _owner.CommitStaging(staging);
            _committed = true;
            _staging.Clear();
        }

        public void Rollback()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_committed)
                throw new InvalidOperationException("transaction has not been committed");
            if (_rolledBack) return;
            _rolledBack = true;
            _owner.RollbackStaging(_previous!);
            _previous = null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _staging.Clear();
            _previous = null;
            _committed = false;
            GC.SuppressFinalize(this);
        }

        private void ThrowIfFinished()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_committed)
                throw new InvalidOperationException("transaction has already been committed");
        }
    }
}
