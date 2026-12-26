using FluentAssertions;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Resources;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class ProjectResourcesTests
{
    [Fact]
    public void Transaction_CommitPublishesAll_VisibleToAll()
    {
        var resources = new ProjectResources();
        using var tx = resources.BeginTransaction();
        tx.Stage(ResourceKind.Dbc, "dbc:1", "a.dbc", "sha256:aaa", persistedKind: "Dbc");
        resources.All.Should().BeEmpty("暂存期间不可见");

        tx.Commit();

        resources.All.Should().ContainSingle(r => r.Id == "dbc:1"
            && r.Kind == ResourceKind.Dbc && r.PersistedKind == "Dbc");
    }

    [Fact]
    public void Transaction_Discard_LeavesCurrentProjectUntouched()
    {
        var resources = new ProjectResources();
        using (var first = resources.BeginTransaction())
        {
            first.Stage(ResourceKind.Dbc, "a", "a.dbc", "fp-a");
            first.Commit();
        }
        using (var second = resources.BeginTransaction())
        {
            second.Stage(ResourceKind.Dbc, "b", "b.dbc", "fp-b");
            // 未 Commit 直接 Dispose
        }
        resources.All.Should().ContainSingle(r => r.Id == "a");
        resources.TryGet("b", out _).Should().BeFalse();
    }

    [Fact]
    public void Unregister_ReleasesResourceAndNotifies()
    {
        var resources = new ProjectResources();
        using var tx = resources.BeginTransaction();
        tx.Stage(ResourceKind.Log, "log:1", "a.asc", "fp", persistedKind: "Asc");
        tx.Commit();
        var changed = 0;
        resources.Changed += () => changed++;

        resources.Unregister("log:1");

        resources.All.Should().BeEmpty();
        changed.Should().Be(1);
    }

    [Fact]
    public void Transaction_UpdateState_IsVisibleAfterCommit()
    {
        var resources = new ProjectResources();
        using (var tx = resources.BeginTransaction())
        {
            tx.Stage(ResourceKind.Odx, "odx:1", "a.odx", "fp");
            tx.Commit();
        }

        using (var tx = resources.BeginTransaction())
        {
            tx.UpdateState("odx:1", ResourceState.Missing);
            resources.TryGet("odx:1", out var staged).Should().BeTrue();
            staged.State.Should().Be(ResourceState.Loaded, "暂存更新不应污染已提交视图");
            tx.Commit();
        }

        resources.TryGet("odx:1", out var updated).Should().BeTrue();
        updated.State.Should().Be(ResourceState.Missing);
    }

    [Fact]
    public void Unregister_ReleasesResourceAndInvalidatesDependentSources()
    {
        var registry = new DataSourceRegistry();
        var resources = new ProjectResources(registry);
        using (var tx = resources.BeginTransaction())
        {
            tx.Stage(ResourceKind.Log, "log:1", "a.asc", "fp", persistedKind: "Asc");
            tx.Commit();
        }
        var source = registry.Publish(
            "replay", DataSourceKind.Replay, "log:1", null, null, 0);

        resources.Unregister("log:1");

        resources.All.Should().BeEmpty();
        registry.IsCurrent(source.Key).Should().BeFalse("资源卸载后依赖它的来源版本必须失效");
    }

    [Fact]
    public void Unregister_InvalidatesAllDependentSources_EvenWhenSubscriberThrows()
    {
        var registry = new DataSourceRegistry();
        var resources = new ProjectResources(registry);
        using (var tx = resources.BeginTransaction())
        {
            tx.Stage(ResourceKind.Log, "log:1", "a.asc", "fp", persistedKind: "asc");
            tx.Commit();
        }
        var first = registry.Publish("a", DataSourceKind.Replay, "log:1", null, null, 0);
        var second = registry.Publish("b", DataSourceKind.Replay, "log:1", null, null, 0);
        var resourceChanged = 0;
        resources.Changed += () => resourceChanged++;
        registry.Changed += () => throw new InvalidOperationException("subscriber boom");

        var act = () => resources.Unregister("log:1");

        act.Should().NotThrow("订阅者异常不得阻断资源卸载与后续来源失效");
        registry.IsCurrent(first.Key).Should().BeFalse();
        registry.IsCurrent(second.Key).Should().BeFalse();
        resourceChanged.Should().Be(1);
        resources.All.Should().BeEmpty();
    }

    [Fact]
    public void Unregister_NotifiesEverySubscriber_WhenEarlierSubscriberThrows()
    {
        var resources = new ProjectResources();
        using (var tx = resources.BeginTransaction())
        {
            tx.Stage(ResourceKind.Dbc, "dbc:1", "a.dbc", "fp", persistedKind: "dbc");
            tx.Commit();
        }
        resources.Changed += () => throw new InvalidOperationException("first subscriber boom");
        var secondCalled = 0;
        resources.Changed += () => secondCalled++;

        var act = () => resources.Unregister("dbc:1");

        act.Should().NotThrow("单个订阅者异常不得让其他订阅者漏收 Changed");
        secondCalled.Should().Be(1);
    }

    [Fact]
    public void WorkspaceResourceEntry_RoundTrip_PreservesRawKindAndUnknownFields()
    {
        var raw = new System.Text.Json.Nodes.JsonObject
        {
            ["id"] = "log:1",
            ["kind"] = "Asc",
            ["path"] = "a.asc",
            ["customField"] = "keep-me",
        };
        var entry = new WorkspaceResourceEntry(
            "log:1", WorkspaceResourceKind.Asc, "Asc", "a.asc", "absolute",
            "fp", null, ["replay"], raw);

        var json = entry.ToJson();

        json["kind"]!.GetValue<string>().Should().Be("Asc");
        json["customField"]!.GetValue<string>().Should().Be("keep-me");
    }
}
