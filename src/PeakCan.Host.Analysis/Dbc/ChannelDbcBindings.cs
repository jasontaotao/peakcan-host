using System.Collections.Immutable;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.Analysis.Dbc;

/// <summary>显式共享时跟随默认库。独立文件无法恢复时保留文件信息，禁止回落到另一份库。</summary>
public sealed record ChannelDbcBinding(bool Shared, DbcDocument? Document, string? Path, string? Hash)
{
    public DbcDocument? Resolve(DbcDocument? fallback) => Shared ? fallback : Document;
}

/// <summary>一个数据源一张表。UI 线程更新，读取线程只取不可变快照。</summary>
public sealed class ChannelDbcBindings
{
    private static readonly ChannelDbcBinding Default = new(true, null, null, null);
    private static readonly ChannelDbcBinding Unbound = new(false, null, null, null);
    private volatile ImmutableDictionary<ushort, ChannelDbcBinding> _items =
        ImmutableDictionary<ushort, ChannelDbcBinding>.Empty;

    public ImmutableDictionary<ushort, ChannelDbcBinding> Snapshot => _items;
    public event Action<ushort?>? Changed;

    public ChannelDbcBinding this[ushort channel]
    {
        get
        {
            var items = _items;
            // 未接入通道枚举的单通道调用者沿用原行为。
            return items.Count == 0 ? Default : items.GetValueOrDefault(channel, Unbound);
        }
    }

    public void SetChannels(IEnumerable<ushort> channels, bool reset = false)
    {
        var ids = channels.Distinct().ToArray();
        if (!reset && ids.Length == _items.Count && ids.All(_items.ContainsKey)) return;
        _items = ids.ToImmutableDictionary(id => id, _ => ids.Length == 1 ? Default : Unbound);
        Changed?.Invoke(null);
    }

    internal void ReplaceFrom(ChannelDbcBindings restored)
    {
        _items = restored.Snapshot;
        Changed?.Invoke(null);
    }

    public void Bind(ushort channel, DbcDocument document, string? hash = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        Set(channel, new(false, document, document.SourcePath, hash));
    }

    public void MarkMissing(ushort channel, string path, string? hash)
        => Set(channel, new(false, null, path, hash));

    public void ShareDefault(ushort channel) => Set(channel, Default);
    public void Unbind(ushort channel) => Set(channel, Unbound);

    private void Set(ushort channel, ChannelDbcBinding value)
    {
        if (!_items.TryGetValue(channel, out var old))
            throw new ArgumentException($"当前来源不含通道 0x{channel:X2}", nameof(channel));
        if (ReferenceEquals(old, value)) return;
        _items = _items.SetItem(channel, value);
        Changed?.Invoke(channel);
    }
}
