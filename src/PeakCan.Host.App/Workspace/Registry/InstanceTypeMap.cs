using System.Text.Json;
using System.Text.Json.Serialization;
using PeakCan.Host.App.Workspace.Docking;

namespace PeakCan.Host.App.Workspace.Registry;

/// <summary>持久化用的实例条目。<c>id</c> 是不透明实例 ID，<c>type</c> 是类型 ID。</summary>
public sealed record PersistedInstanceType(
    [property: JsonPropertyName("id")] string InstanceId,
    [property: JsonPropertyName("type")] string ViewTypeId,
    [property: JsonPropertyName("ordinal")] int Ordinal);

/// <summary>
/// 实例 → 类型映射的编解码（子 spec §3.3「实例元数据」/ §3.4「布局恢复按实例解析」）。
/// <para>
/// 不解析这个映射，恢复链路会把 <c>trace#2</c> 当成「目录里没有的视图」静默删掉——
/// 用户看到的是「重启后少了一个实例」，且没有任何提示。
/// </para>
/// </summary>
public static class InstanceTypeMap
{
    public static string Serialize(IEnumerable<InstanceAllocation> allocations)
    {
        ArgumentNullException.ThrowIfNull(allocations);
        var rows = allocations.Select(a => new PersistedInstanceType(a.InstanceId, a.ViewTypeId, a.Ordinal));
        return JsonSerializer.Serialize(rows);
    }

    /// <summary>null / 空串 → 空列表（旧 layout.json 没有该字段）。坏 JSON 照常抛。</summary>
    public static IReadOnlyList<InstanceAllocation> Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<InstanceAllocation>();

        var rows = JsonSerializer.Deserialize<List<PersistedInstanceType>>(json)
                   ?? new List<PersistedInstanceType>();
        return rows.Select(r => new InstanceAllocation(r.InstanceId, r.ViewTypeId, r.Ordinal)).ToArray();
    }
}
