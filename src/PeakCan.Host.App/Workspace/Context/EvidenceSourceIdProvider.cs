using PeakCan.Host.Core.DataSources;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 实时会话标识（子 spec §6.4「sourceId 与 viewInstanceId 的区别」）。
/// <para>
/// 一次连接 = 一个会话 = 一个 sourceId，跨该会话的全部通道。断连重连产生新
/// sourceId，旧证据因此进 unresolved（§7.1 的「源卸载」语义）。
/// </para>
/// <para>
/// <b>不得用 channelId 冒充。</b>一个会话可跨多通道，用通道 ID 会把同一会话的
/// 不同通道当成不同源，多通道联动直接失效。
/// </para>
/// <para>
/// 注入 <see cref="IDataSourceRegistry"/> 后，会话开始时把实时来源登记为当前版本，
/// 证据发布器据此写入 <see cref="EvidenceRef.SourceRevision"/>；会话结束时使旧版本失效。
/// 连接快照 epoch 变化导致注册表使当前实时来源失效时，若连接仍活跃，会为同一会话
/// 发布新的 Revision，避免后续新证据带着已失效的旧版本。
/// 未注入时保持旧行为（不登记来源，Revision 恒为 0）。
/// </para>
/// </summary>
public sealed class EvidenceSourceIdProvider : IDisposable
{
    private readonly IDataSourceRegistry? _dataSources;
    private readonly Func<long>? _epochProvider;
    private readonly Func<bool>? _isConnected;
    private readonly object _gate = new();
    private string _current = "";
    private DataSourceKey? _currentKey;
    private bool _publishing;
    private bool _disposed;

    public EvidenceSourceIdProvider(
        IDataSourceRegistry? dataSources = null,
        Func<long>? epochProvider = null,
        Func<bool>? isConnected = null)
    {
        _dataSources = dataSources;
        _epochProvider = epochProvider;
        _isConnected = isConnected;
        if (dataSources is not null)
            dataSources.Changed += OnDataSourcesChanged;
    }

    /// <summary>当前会话标识；未开始会话时为空串。</summary>
    public string Current
    {
        get
        {
            lock (_gate) return _current;
        }
    }

    /// <summary>当前会话来源的版本；未接入注册表或未开始会话时为 0。</summary>
    public long CurrentRevision
    {
        get
        {
            lock (_gate) return _currentKey?.Revision ?? 0;
        }
    }

    /// <summary>开始一次新会话，生成新的标识并登记实时来源版本。</summary>
    public void BeginSession()
    {
        lock (_gate)
        {
            // 先清空会话状态再失效旧源：Invalidate 会同步触发注册表 Changed，
            // 若此时旧 _current/_currentKey 还在，监听器会为正在结束的旧会话重新发布版本。
            var previous = _currentKey;
            _current = "";
            _currentKey = null;
            if (_dataSources is not null && previous is { } oldKey)
                _dataSources.Invalidate(oldKey);

            _current = Guid.NewGuid().ToString("N");
            _currentKey = _dataSources is null ? null : PublishCurrentLocked();
        }
    }

    /// <summary>结束当前会话。之后的证据引用因 sourceId 不再匹配而进 unresolved。</summary>
    public void EndSession()
    {
        lock (_gate)
        {
            // 同 BeginSession：先清状态，避免 Invalidate 触发的监听到旧会话又发一版。
            var key = _currentKey;
            _current = "";
            _currentKey = null;
            if (_dataSources is not null && key is { } oldKey)
                _dataSources.Invalidate(oldKey);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_dataSources is not null)
            _dataSources.Changed -= OnDataSourcesChanged;
    }

    private void OnDataSourcesChanged()
    {
        if (_disposed) return;
        lock (_gate)
        {
            if (_current.Length == 0) return;
            if (_publishing) return;
            if (_isConnected is not null && !_isConnected()) return;
            if (_dataSources is null) return;
            if (_currentKey is { } key && _dataSources.IsCurrent(key)) return;

            // 来源被 epoch 变化/外部操作失效：同一会话发布新 Revision。
            // 旧 Revision 的证据因此按版本校验判为过期，新证据拿到当前有效版本。
            _currentKey = PublishCurrentLocked();
        }
    }

    private DataSourceKey PublishCurrentLocked()
    {
        _publishing = true;
        try
        {
            return _dataSources!.Publish(
                _current,
                DataSourceKind.Realtime,
                resourceId: null,
                channelHandle: null,
                parseConfigFingerprint: null,
                epoch: _epochProvider?.Invoke() ?? 0,
                displayLabel: "实时会话").Key;
        }
        finally
        {
            _publishing = false;
        }
    }
}
