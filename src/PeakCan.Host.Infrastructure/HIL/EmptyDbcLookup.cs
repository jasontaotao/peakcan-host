using PeakCan.HIL.Core.Dbc;
using PeakCan.HIL.Core.HIL.Contracts;

namespace PeakCan.Host.Infrastructure.HIL;

/// <summary>无 DBC 时使用的空查找器，保留原始帧收发与统计。</summary>
internal sealed class EmptyDbcLookup : IDbcLookup
{
    public static readonly EmptyDbcLookup Instance = new();

    private EmptyDbcLookup() { }

    public Message? FindMessage(uint canId) => null;

    public IEnumerable<Message> GetAllMessages() => [];
}
