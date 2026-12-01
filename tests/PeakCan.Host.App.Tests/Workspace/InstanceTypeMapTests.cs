using FluentAssertions;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Registry;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// 2c §3.3/§3.4：实例 → 类型映射必须持久化，否则重启后 <c>trace#2</c> 无法解析类型，
/// 会被 prune 当成「目录里没有的视图」静默删掉。
/// </summary>
public sealed class InstanceTypeMapTests
{
    [Fact]
    public void Round_Trips_The_Type_And_Ordinal()
    {
        var allocations = new[]
        {
            new InstanceAllocation("trace", "trace", 1),
            new InstanceAllocation("trace#2", "trace", 2),
            new InstanceAllocation("dbc", "dbc", 1),
        };

        var json = InstanceTypeMap.Serialize(allocations);
        var back = InstanceTypeMap.Deserialize(json);

        back.Should().BeEquivalentTo(allocations);
    }

    [Fact]
    public void Null_Or_Empty_Deserializes_To_Empty_List()
    {
        // 旧 layout.json 没有这个字段 —— 必须当作「没有多实例」而不是失败。
        InstanceTypeMap.Deserialize(null).Should().BeEmpty();
        InstanceTypeMap.Deserialize("").Should().BeEmpty();
    }

    /// <summary>
    /// 坏数据必须显式失败：静默返回空列表会让所有 <c>trace#N</c> 在恢复时被 prune，
    /// 用户看到的是「实例无故消失」，且没有任何提示。
    /// </summary>
    [Fact]
    public void Corrupt_Json_Throws_Rather_Than_Silently_Losing_Instances()
    {
        var act = () => InstanceTypeMap.Deserialize("{ not json");

        act.Should().Throw<System.Text.Json.JsonException>();
    }
}
