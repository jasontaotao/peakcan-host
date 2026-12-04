using System.IO;
using System.Text.Json.Nodes;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Recovery;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceLiveProjectionTests
{
    [Fact]
    public void Project_Reuses_Existing_Resource_Id_And_Maps_Binding_By_Path()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var workspacePath = Path.Combine(dir.FullName, "ws.pcworkspace.json");
            var ascPath = Path.Combine(dir.FullName, "trace.asc");
            File.WriteAllText(ascPath, "payload");

            var raw = new JsonObject
            {
                ["id"] = "r9", ["kind"] = "asc", ["path"] = "trace.asc", ["pathKind"] = "relative",
            };
            var parsed = new WorkspaceResourceParseResult(
                [new WorkspaceResourceEntry(
                    "r9", WorkspaceResourceKind.Asc, "asc", "trace.asc", "relative",
                    null, null, [], raw)],
                [], [], []);
            var live = new List<WorkspaceLiveSource>
            {
                new(WorkspaceSourceDomain.TraceViewer, "traceviewer", "runtime-1", "bundle-1",
                    "sha256:" + new string('a', 64), 0, "Trace", null, ascPath),
            };

            var result = WorkspaceLiveProjection.Project(
                parsed, live, workspacePath,
                () => "src:00000000-0000-0000-0000-000000000001",
                () => "resource:new");

            result.Resources.Should().ContainSingle("已有路径必须复用 id，不得新增重复资源");
            result.Resources[0]!["id"]!.GetValue<string>().Should().Be("r9");
            result.Resources[0]!["path"]!.GetValue<string>().Should().Be("trace.asc");
            result.Resources[0]!["pathKind"]!.GetValue<string>().Should().Be("relative");

            result.Bindings.Should().ContainSingle();
            result.Bindings[0]!["resourceId"]!.GetValue<string>().Should().Be("r9");
            result.Bindings[0]!["persistedSourceId"]!.GetValue<string>()
                .Should().Be("src:00000000-0000-0000-0000-000000000001");
            result.Bindings[0]!["bundleSourceId"]!.GetValue<string>().Should().Be("bundle-1");

            result.LiveOverlay.Keys.Should().BeEquivalentTo(
                "resource:r9",
                "binding:TraceViewer:src:00000000-0000-0000-0000-000000000001");
        }
        finally
        {
            try { Directory.Delete(dir.FullName, recursive: true); } catch { }
        }
    }
}
