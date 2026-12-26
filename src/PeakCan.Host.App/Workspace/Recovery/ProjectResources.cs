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
        if (removed) Changed?.Invoke();
    }

    private void CommitStaging(Dictionary<string, ProjectResourceRef> staging)
    {
        if (staging.Count == 0) return;
        lock (_gate)
        {
            foreach (var (id, reference) in staging)
                _committed[id] = reference;
        }

        Changed?.Invoke();
    }

    private sealed class Transaction : IProjectResourceTransaction
    {
        private readonly ProjectResources _owner;
        private readonly Dictionary<string, ProjectResourceRef> _staging = new(StringComparer.Ordinal);
        private bool _committed;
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
            _committed = true;
            _owner.CommitStaging(new Dictionary<string, ProjectResourceRef>(_staging, StringComparer.Ordinal));
            _staging.Clear();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _staging.Clear();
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
