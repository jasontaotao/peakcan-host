using FluentAssertions;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Registry;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// 2c 实例 ID 分配（子 spec §3.3）：单实例返回类型 ID 本身；多实例返回
/// <c>trace</c> / <c>trace#2</c>…；上限按**当前活动实例数**判断，不按历史最大序号。
/// </summary>
public sealed class ViewInstanceAllocatorTests
{
    private static bool Alloc(
        ViewInstanceAllocator a, string type, out InstanceAllocation alloc, out string? rejection)
        => a.TryAllocate(type, ViewInstancePolicy.Multiple,
                         ViewInstanceAllocator.DefaultMaxInstances, out alloc, out rejection);

    [Fact]
    public void First_Multiple_Instance_Uses_The_Bare_Type_Id()
    {
        var a = new ViewInstanceAllocator();

        Alloc(a, "trace", out var alloc, out _).Should().BeTrue();

        alloc.InstanceId.Should().Be("trace", "第一个实例必须叫 trace——停靠快照与入口基线都依赖这个 ID");
        alloc.Ordinal.Should().Be(1);
    }

    [Fact]
    public void Subsequent_Instances_Get_Numbered_Ids()
    {
        var a = new ViewInstanceAllocator();
        Alloc(a, "trace", out _, out _);
        Alloc(a, "trace", out var second, out _);
        Alloc(a, "trace", out var third, out _);

        second.InstanceId.Should().Be("trace#2");
        second.Ordinal.Should().Be(2);
        third.InstanceId.Should().Be("trace#3");
        third.Ordinal.Should().Be(3);
    }

    [Fact]
    public void Fifth_Instance_Is_Rejected_With_A_Reason()
    {
        var a = new ViewInstanceAllocator();
        for (var i = 0; i < 4; i++) Alloc(a, "trace", out _, out _);

        var ok = Alloc(a, "trace", out _, out var rejection);

        ok.Should().BeFalse();
        rejection.Should().Contain("4", "拒绝原因要能直接显示给用户，说明上限是几");
        a.LiveCount("trace").Should().Be(4, "拒绝不得占名额");
    }

    [Fact]
    public void Releasing_Frees_A_Slot_But_Does_Not_Rewind_The_Sequence()
    {
        var a = new ViewInstanceAllocator();
        Alloc(a, "trace", out _, out _);
        Alloc(a, "trace", out var second, out _);
        a.Release(second.InstanceId);

        Alloc(a, "trace", out var next, out _).Should().BeTrue();

        next.InstanceId.Should().Be("trace#3", "序号不回退，避免与已恢复的 id 冲突");
        a.LiveCount("trace").Should().Be(2);
    }

    [Fact]
    public void Adopted_Instance_Does_Not_Collide_With_New_Allocations()
    {
        var a = new ViewInstanceAllocator();
        a.Adopt("trace#4", "trace", 4);
        a.Adopt("trace", "trace", 1);

        Alloc(a, "trace", out var next, out _).Should().BeTrue();

        next.InstanceId.Should().Be("trace#5", "恢复 trace#4 之后新实例不得分到冲突 ID");
        a.LiveCount("trace").Should().Be(3);
    }

    [Fact]
    public void Single_Instance_Views_Allocate_Idempotently()
    {
        var a = new ViewInstanceAllocator();

        a.TryAllocate("dbc", ViewInstancePolicy.Single, 4, out var first, out _).Should().BeTrue();
        a.TryAllocate("dbc", ViewInstancePolicy.Single, 4, out var again, out _).Should().BeTrue();

        first.InstanceId.Should().Be("dbc");
        again.InstanceId.Should().Be("dbc");
        a.LiveCount("dbc").Should().Be(1);
    }

    [Fact]
    public void Concurrent_Allocations_Never_Return_The_Same_Id()
    {
        var a = new ViewInstanceAllocator();
        var results = new System.Collections.Concurrent.ConcurrentBag<string>();

        Parallel.For(0, 8, i =>
        {
            if (a.TryAllocate("trace", ViewInstancePolicy.Multiple, 100, out var alloc, out _))
                results.Add(alloc.InstanceId);
            _ = i;
        });

        results.Should().OnlyHaveUniqueItems("检查上限与预留 ID 必须是原子操作（§3.3）");
        results.Should().HaveCount(8);
    }

    [Fact]
    public void Resolve_Maps_Instance_Id_Back_To_Its_Type()
    {
        var a = new ViewInstanceAllocator();
        Alloc(a, "trace", out _, out _);
        Alloc(a, "trace", out var second, out _);

        a.TryResolve(second.InstanceId, out var alloc).Should().BeTrue();
        alloc.ViewTypeId.Should().Be("trace");
        alloc.Ordinal.Should().Be(2);
        a.TryResolve("nope", out _).Should().BeFalse();
    }

    /// <summary>恢复快照前清空：默认骨架的登记不能留到快照被采用之后（幽灵实例）。</summary>
    [Fact]
    public void Reset_Clears_Every_Registration()
    {
        var a = new ViewInstanceAllocator();
        Alloc(a, "trace", out _, out _);
        Alloc(a, "trace", out _, out _);

        a.Reset();

        a.LiveCount("trace").Should().Be(0);
        a.Snapshot().Should().BeEmpty();
        Alloc(a, "trace", out var first, out _).Should().BeTrue();
        first.InstanceId.Should().Be("trace", "清空后序号从头开始");
    }

    [Fact]
    public void Snapshot_Is_Ordered_By_Type_Then_Ordinal()
    {
        var a = new ViewInstanceAllocator();
        Alloc(a, "trace", out _, out _);
        Alloc(a, "trace", out _, out _);
        a.TryAllocate("dbc", ViewInstancePolicy.Single, 4, out _, out string? _);

        a.Snapshot().Select(x => x.InstanceId).Should().Equal("dbc", "trace", "trace#2");
    }
}
