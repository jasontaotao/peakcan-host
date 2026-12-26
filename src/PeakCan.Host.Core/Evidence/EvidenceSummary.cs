using PeakCan.Host.Core.DataSources;

namespace PeakCan.Host.Core.Evidence;

/// <summary>分析证据类别；由来源侧默认推导，也可显式覆盖。</summary>
public enum EvidenceKind
{
    Frame,
    Signal,
    UdsTransaction,
    UdsOfflineTransaction,
    Anomaly,
    TestStep,
}

/// <summary>轻量分析证据摘要；不携带原始帧/事务负载。</summary>
public sealed record EvidenceSummary(
    EvidenceKind Kind,
    DataSourceKey Source,
    ushort? ChannelHandle,
    ulong TimestampMicroseconds,
    string? Label,
    string? Detail);
