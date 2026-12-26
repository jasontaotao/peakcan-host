namespace PeakCan.Host.Core.DataSources;

/// <summary>数据来源种类。</summary>
public enum DataSourceKind
{
    Realtime,
    Replay,
    OfflineReadOnly,
    Unknown,
}

/// <summary>数据的不可变身份：来源标识 + 单调递增版本（重载/解析配置变化递增）。</summary>
public readonly record struct DataSourceKey(string SourceId, long Revision);

/// <summary>某版本的数据来源描述；更换文件或重载会产生新 Key。</summary>
public sealed record DataSourceRef(
    DataSourceKey Key,
    DataSourceKind Kind,
    string? ResourceId,
    ushort? ChannelHandle,
    string? ParseConfigFingerprint,
    long Epoch,
    string? DisplayLabel = null);

/// <summary>打开某个来源版本得到的会话句柄；来源失效时通知并变为不可用。</summary>
public interface IDataSourceSession : IDisposable
{
    DataSourceKey Key { get; }

    DataSourceRef Ref { get; }

    bool IsAvailable { get; }

    event Action? Invalidated;
}

public interface IDataSourceRegistry
{
    IReadOnlyList<DataSourceRef> Active { get; }

    event Action? Changed;

    DataSourceRef Publish(
        string sourceId,
        DataSourceKind kind,
        string? resourceId,
        ushort? channelHandle,
        string? parseConfigFingerprint,
        long epoch,
        string? displayLabel = null);

    IDataSourceSession Open(DataSourceKey key);

    bool IsCurrent(DataSourceKey key);

    bool TryResolve(DataSourceKey key, out DataSourceRef reference);

    void Invalidate(DataSourceKey key);
}
