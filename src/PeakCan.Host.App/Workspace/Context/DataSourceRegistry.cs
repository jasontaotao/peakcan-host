using PeakCan.Host.App.Services;
using PeakCan.Host.Core.DataSources;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 数据来源版本注册表：按 SourceId 维护当前版本与严格递增 Revision；
/// 重载或实时连接 epoch 变化时使旧 Key 与旧会话失效，避免旧证据指向新文件。
/// </summary>
public sealed class DataSourceRegistry : IDataSourceRegistry, IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, DataSourceRef> _current = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _revisions = new(StringComparer.Ordinal);
    private readonly Dictionary<DataSourceKey, List<Session>> _sessions = new();
    private readonly IConnectedChannelsSource? _channels;
    private readonly Action? _channelsHandler;
    private bool _disposed;

    public DataSourceRegistry(IConnectedChannelsSource? channels = null)
    {
        _channels = channels;
        if (channels is not null)
        {
            _channelsHandler = OnChannelsChanged;
            channels.Changed += _channelsHandler;
        }
    }

    public IReadOnlyList<DataSourceRef> Active
    {
        get
        {
            lock (_gate) return _current.Values.ToList();
        }
    }

    public event Action? Changed;

    public DataSourceRef Publish(
        string sourceId,
        DataSourceKind kind,
        string? resourceId,
        ushort? channelHandle,
        string? parseConfigFingerprint,
        long epoch,
        string? displayLabel = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ObjectDisposedException.ThrowIf(_disposed, this);

        List<Session>? invalidatedSessions = null;
        DataSourceRef reference;
        lock (_gate)
        {
            if (_current.TryGetValue(sourceId, out var previous))
            {
                _current.Remove(sourceId);
                if (_sessions.Remove(previous.Key, out var sessions))
                    invalidatedSessions = sessions;
            }

            var revision = _revisions.TryGetValue(sourceId, out var last) ? last + 1 : 1;
            _revisions[sourceId] = revision;
            reference = new DataSourceRef(
                new DataSourceKey(sourceId, revision),
                kind,
                resourceId,
                channelHandle,
                parseConfigFingerprint,
                epoch,
                displayLabel);
            _current[sourceId] = reference;
        }

        InvalidateSessions(invalidatedSessions);
        Changed?.Invoke();
        return reference;
    }

    public IDataSourceSession Open(DataSourceKey key)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Session session;
        lock (_gate)
        {
            var reference = _current.TryGetValue(key.SourceId, out var current) && current.Key == key
                ? current
                : new DataSourceRef(key, DataSourceKind.Unknown, null, null, null, 0);
            session = new Session(this, reference);
            if (!_sessions.TryGetValue(key, out var list))
                _sessions[key] = list = new List<Session>();
            list.Add(session);
        }

        return session;
    }

    public bool IsCurrent(DataSourceKey key) => TryResolve(key, out _);

    public bool TryResolve(DataSourceKey key, out DataSourceRef reference)
    {
        lock (_gate)
        {
            if (_current.TryGetValue(key.SourceId, out var current) && current.Key == key)
            {
                reference = current;
                return true;
            }
        }

        reference = null!;
        return false;
    }

    public void Invalidate(DataSourceKey key)
    {
        List<Session>? sessions = null;
        var changed = false;
        lock (_gate)
        {
            if (_current.TryGetValue(key.SourceId, out var current) && current.Key == key)
            {
                _current.Remove(key.SourceId);
                changed = true;
            }

            if (_sessions.Remove(key, out var list))
                sessions = list;
        }

        InvalidateSessions(sessions);
        if (changed) Changed?.Invoke();
    }

    public static DataSourceKind MapKind(ViewDataSource source)
        => source switch
        {
            ViewDataSource.Realtime => DataSourceKind.Realtime,
            ViewDataSource.Replay => DataSourceKind.Replay,
            ViewDataSource.OfflineReadOnly => DataSourceKind.OfflineReadOnly,
            _ => DataSourceKind.Unknown,
        };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_channels is not null && _channelsHandler is not null)
            _channels.Changed -= _channelsHandler;

        List<Session>? allSessions = null;
        lock (_gate)
        {
            if (_sessions.Count > 0)
            {
                allSessions = _sessions.Values.SelectMany(list => list).ToList();
                _sessions.Clear();
            }

            _current.Clear();
        }

        InvalidateSessions(allSessions);
    }

    private void OnChannelsChanged()
    {
        if (_channels is null) return;
        var epoch = _channels.Epoch;
        List<DataSourceKey> staleKeys = [];
        lock (_gate)
        {
            foreach (var (sourceId, reference) in _current)
            {
                if (reference.Kind != DataSourceKind.Realtime) continue;
                if (reference.Epoch != epoch)
                    staleKeys.Add(reference.Key);
            }
        }

        foreach (var key in staleKeys)
            Invalidate(key);
    }

    private static void InvalidateSessions(List<Session>? sessions)
    {
        if (sessions is null) return;
        foreach (var session in sessions)
            session.MarkInvalidated();
    }

    private void RemoveSession(DataSourceKey key, Session session)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(key, out var list)) return;
            list.Remove(session);
            if (list.Count == 0) _sessions.Remove(key);
        }
    }

    private sealed class Session : IDataSourceSession
    {
        private readonly DataSourceRegistry _registry;
        private readonly DataSourceRef _reference;
        private int _invalidated;
        private bool _disposed;

        public Session(DataSourceRegistry registry, DataSourceRef reference)
        {
            _registry = registry;
            _reference = reference;
        }

        public DataSourceKey Key => _reference.Key;

        public DataSourceRef Ref => _reference;

        public bool IsAvailable
            => !_disposed && Volatile.Read(ref _invalidated) == 0 && _registry.IsCurrent(Key);

        public event Action? Invalidated;

        internal void MarkInvalidated()
        {
            if (Interlocked.CompareExchange(ref _invalidated, 1, 0) != 0) return;
            Invalidated?.Invoke();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _registry.RemoveSession(Key, this);
        }
    }
}
