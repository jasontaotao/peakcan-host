using PeakCan.HIL.Core.Dbc;
using PeakCan.HIL.Core;

namespace PeakCan.Host.Infrastructure.HIL;

/// <summary>本次运行实际加载的 DBC 文档；无 DBC 的通道不进入字典。</summary>
public sealed class DbcRuntimeDocuments(DbcDocument? global)
{
    public DbcDocument? Global { get; } = global;

    public Dictionary<ChannelId, DbcDocument> PerChannel { get; } = new();
}
