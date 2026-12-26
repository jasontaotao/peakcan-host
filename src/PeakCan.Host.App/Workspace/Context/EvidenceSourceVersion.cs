using PeakCan.Host.Core.DataSources;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 证据侧来源版本查询：按 sourceId 找当前活跃来源的 Revision。
/// 未登记来源返回 0，保持未版本化旧路径兼容。
/// </summary>
internal static class EvidenceSourceVersion
{
    public static long Resolve(IDataSourceRegistry? dataSources, string? sourceId)
    {
        if (dataSources is null || string.IsNullOrEmpty(sourceId)) return 0;
        foreach (var reference in dataSources.Active)
        {
            if (string.Equals(reference.Key.SourceId, sourceId, StringComparison.Ordinal))
                return reference.Key.Revision;
        }

        return 0;
    }
}
