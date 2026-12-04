using FluentAssertions;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceSourceIdentityTests
{
    [Fact]
    public void NewPersistedSourceId_Is_Valid_And_Unique()
    {
        var session = new WorkspaceSession();
        var a = session.NewPersistedSourceId();
        var b = session.NewPersistedSourceId();

        WorkspaceFingerprint.IsPersistedSourceId(a).Should().BeTrue(a);
        WorkspaceFingerprint.IsPersistedSourceId(b).Should().BeTrue(b);
        a.Should().NotBe(b);
        a.Should().StartWith("src:");
        a[4..].Should().Be(a[4..].ToLowerInvariant());
    }

    [Fact]
    public void Assign_Reuses_Existing_Id_When_BundleSourceId_And_Fingerprint_Match()
    {
        var existing = new[]
        {
            new WorkspaceSessionBinding(
                "r1", "trace.viewer", WorkspaceSourceDomain.TraceViewer, "TraceViewer",
                "src:11111111-1111-1111-1111-111111111111", "bundle-1",
                "sha256:" + new string('a', 64), 0, null, "engine.asc", null, new()),
        };
        var live = new[]
        {
            new WorkspaceLiveSource(WorkspaceSourceDomain.TraceViewer, "trace.viewer",
                "runtime-new", "bundle-1", "sha256:" + new string('a', 64), 0, "renamed.asc", null, null),
        };

        var result = WorkspaceBindingAssigner.Assign(existing, live, () => "src:should-not-be-used");

        result.Bindings.Single().PersistedSourceId.Should().Be(existing[0].PersistedSourceId);
        result.RuntimeSourceIds[result.Bindings.Single().Key].Should().Be("runtime-new");
    }

    [Fact]
    public void Assign_Allocates_Only_For_Unmatched_Sources_Never_By_DisplayName()
    {
        var existing = new[]
        {
            new WorkspaceSessionBinding(
                "r1", "trace.viewer", WorkspaceSourceDomain.TraceViewer, "TraceViewer",
                "src:11111111-1111-1111-1111-111111111111", "bundle-1",
                "sha256:" + new string('a', 64), 0, null, "same-name.asc", null, new()),
        };
        var live = new[]
        {
            new WorkspaceLiveSource(WorkspaceSourceDomain.TraceViewer, "trace.viewer",
                "runtime-1", "bundle-2", "sha256:" + new string('b', 64), 1, "same-name.asc", null, null),
        };
        var allocated = "src:22222222-2222-2222-2222-222222222222";

        var result = WorkspaceBindingAssigner.Assign(existing, live, () => allocated);

        result.Bindings.Single().PersistedSourceId.Should().Be(allocated);
        result.Bindings.Single().PersistedSourceId.Should().NotBe(existing[0].PersistedSourceId,
            "DisplayName 不参与身份");
    }

    [Fact]
    public void Assign_Does_Not_Reuse_Across_Domains()
    {
        var existing = new[]
        {
            new WorkspaceSessionBinding(
                "r1", "trace.viewer", WorkspaceSourceDomain.TraceViewer, "TraceViewer",
                "src:11111111-1111-1111-1111-111111111111", "bundle-1", null, 0, null, null, null, new()),
        };
        var live = new[]
        {
            new WorkspaceLiveSource(WorkspaceSourceDomain.Replay, "replay",
                "runtime-replay", "bundle-1", null, 0, null, null, null),
        };
        var allocated = "src:33333333-3333-3333-3333-333333333333";

        var result = WorkspaceBindingAssigner.Assign(existing, live, () => allocated);

        result.Bindings.Single().PersistedSourceId.Should().Be(allocated);
    }

    [Fact]
    public void SameName_Uds_Files_Get_Distinct_Ids()
    {
        var live = new[]
        {
            new WorkspaceLiveSource(WorkspaceSourceDomain.UdsOffline, "uds.logAnalysis",
                "runtime-a", null, "sha256:" + new string('a', 64), 0, "same.asc", null,
                @"C:\a\same.asc"),
            new WorkspaceLiveSource(WorkspaceSourceDomain.UdsOffline, "uds.logAnalysis",
                "runtime-b", null, "sha256:" + new string('b', 64), 1, "same.asc", null,
                @"C:\b\same.asc"),
        };
        var ids = new Queue<string>(
        [
            "src:44444444-4444-4444-4444-444444444444",
            "src:55555555-5555-5555-5555-555555555555",
        ]);

        var result = WorkspaceBindingAssigner.Assign([], live, () => ids.Dequeue());

        result.Bindings.Should().HaveCount(2);
        result.Bindings.Select(b => b.PersistedSourceId).Should().OnlyHaveUniqueItems(
            "同名文件不是同一身份，必须按文件指纹/路径分别分配");
    }
}
