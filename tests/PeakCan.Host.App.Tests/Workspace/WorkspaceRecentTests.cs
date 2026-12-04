using System.IO;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Layout;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceRecentTests
{
    [Fact]
    public void RecentWorkspaces_Caps_At_Ten_Deduplicates_And_Preserves_Order()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "recent.json");
        var store = new WorkspaceRecentStore(path);

        for (var i = 0; i < 10; i++) store.Add($"ws{i}.pcworkspace.json");
        store.Add("ws5.pcworkspace.json"); // 重复项提前
        store.Add("ws10.pcworkspace.json"); // 第 11 条淘汰最旧

        store.Entries.Should().HaveCount(10);
        store.Entries[0].Should().Be("ws10.pcworkspace.json");
        store.Entries[1].Should().Be("ws5.pcworkspace.json");
        store.Entries.Should().NotContain("ws0.pcworkspace.json");

        var reloaded = new WorkspaceRecentStore(path);
        reloaded.Load();
        reloaded.Entries.Should().Equal(store.Entries, "顺序必须稳定落盘");
    }

    [Fact]
    public void Clear_Removes_All_Entries()
    {
        var store = new WorkspaceRecentStore(
            Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"));
        store.Add("a");
        store.Clear();
        store.Entries.Should().BeEmpty();
    }
}
