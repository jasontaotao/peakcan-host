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

    [Fact]
    public void Project_Exposes_Runtime_To_Persisted_Identity_Map()
    {
        var live = new[]
        {
            new WorkspaceLiveSource(
                WorkspaceSourceDomain.TraceViewer, "traceviewer", "rt-1",
                "bundle-src-1", null, 0, "A", null, "a.asc"),
            new WorkspaceLiveSource(
                WorkspaceSourceDomain.Replay, "replay", "replay",
                null, null, 1, "B", null, "b.asc"),
        };

        var result = WorkspaceLiveProjection.Project(
            WorkspaceResourceParseResult.Empty, live, @"C:\ws\ws.pcworkspace.json",
            () => "src:11111111-1111-1111-1111-111111111111",
            () => "resource:1");

        result.SourceIdentity.RuntimeToPersisted.Should().HaveCount(2);
        var traceKey = WorkspaceSourceIdentityResolver.CompositeKey(
            WorkspaceSourceDomain.TraceViewer, "traceviewer", "rt-1");
        result.SourceIdentity.RuntimeToPersisted[traceKey]
            .Should().Be("src:11111111-1111-1111-1111-111111111111");
        result.SourceIdentity.PersistedToRuntime[
            WorkspaceSourceIdentityResolver.CompositeKey(
                WorkspaceSourceDomain.TraceViewer, "traceviewer",
                "src:11111111-1111-1111-1111-111111111111")]
            .Should().Be("rt-1");
    }

    [Fact]
    public void Project_Explicit_ResourceId_Emits_No_Path_Derived_Resources_For_Multi_Source_Bundle()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var workspacePath = Path.Combine(dir.FullName, "ws.pcworkspace.json");
            var ascA = Path.Combine(dir.FullName, "a.asc");
            var ascB = Path.Combine(dir.FullName, "b.asc");
            File.WriteAllText(ascA, "a");
            File.WriteAllText(ascB, "b");
            const string bundleFp =
                "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
            var raw = new JsonObject
            {
                ["id"] = "bundle", ["kind"] = "tmtrace", ["path"] = "bundle.tmtrace",
                ["pathKind"] = "relative", ["fingerprint"] = bundleFp,
                ["customField"] = "keep-me",
            };
            var parsed = new WorkspaceResourceParseResult(
                [new WorkspaceResourceEntry(
                    "bundle", WorkspaceResourceKind.Tmtrace, "tmtrace", "bundle.tmtrace",
                    "relative", bundleFp, null, [], raw)],
                [], [], []);
            var live = new List<WorkspaceLiveSource>
            {
                new(WorkspaceSourceDomain.TraceViewer, "traceviewer", "runtime-1", "bundle-A",
                    "sha256:" + new string('a', 64), 0, "A", null, ascA, "bundle"),
                new(WorkspaceSourceDomain.TraceViewer, "traceviewer", "runtime-2", "bundle-B",
                    "sha256:" + new string('b', 64), 1, "B", null, ascB, "bundle"),
            };
            var allocatedResources = new List<string>();

            var result = WorkspaceLiveProjection.Project(
                parsed, live, workspacePath,
                () => "src:" + Guid.NewGuid().ToString("D"),
                () =>
                {
                    var id = "resource:new" + allocatedResources.Count;
                    allocatedResources.Add(id);
                    return id;
                });

            allocatedResources.Should().BeEmpty(
                "显式资源身份不得再派生 asc 路径资源");
            result.Resources.Should().ContainSingle();
            result.Resources[0]!["id"]!.GetValue<string>().Should().Be("bundle");
            result.Resources[0]!["kind"]!.GetValue<string>().Should().Be("tmtrace");
            result.Resources[0]!["path"]!.GetValue<string>().Should().Be("bundle.tmtrace");
            result.Resources[0]!["fingerprint"]!.GetValue<string>().Should().Be(bundleFp);
            result.Resources[0]!["customField"]!.GetValue<string>().Should().Be("keep-me");

            result.Bindings.Should().HaveCount(2, "两个 bundle 源各一条 binding");
            result.Bindings.Should().OnlyContain(
                b => b!["resourceId"]!.GetValue<string>() == "bundle");
            result.LiveOverlay.Keys.Should().Contain("resource:bundle");
        }
        finally
        {
            try { Directory.Delete(dir.FullName, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Project_Explicit_ResourceId_Missing_From_Original_Falls_Back_To_Path_Derived_Resource()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var workspacePath = Path.Combine(dir.FullName, "ws.pcworkspace.json");
            var ascPath = Path.Combine(dir.FullName, "explicit-missing.asc");
            File.WriteAllText(ascPath, "payload");
            var unrelatedRaw = new JsonObject
            {
                ["id"] = "other", ["kind"] = "dbc", ["path"] = "other.dbc",
                ["pathKind"] = "relative",
            };
            var parsed = new WorkspaceResourceParseResult(
                [new WorkspaceResourceEntry(
                    "other", WorkspaceResourceKind.Dbc, "dbc", "other.dbc",
                    "relative", null, null, [], unrelatedRaw)],
                [], [], []);
            var live = new List<WorkspaceLiveSource>
            {
                new(WorkspaceSourceDomain.TraceViewer, "traceviewer", "runtime-1", "bundle-1",
                    "sha256:" + new string('a', 64), 0, "Trace", null, ascPath, "r-missing"),
            };
            var allocations = 0;

            var result = WorkspaceLiveProjection.Project(
                parsed, live, workspacePath,
                () => "src:00000000-0000-0000-0000-000000000001",
                () =>
                {
                    allocations++;
                    return "r-derived-1";
                });

            allocations.Should().Be(1,
                "显式 id 在原文档中不存在时必须按路径派生正常资源");
            result.Resources.Should().ContainSingle();
            var resource = result.Resources[0]!;
            resource["id"]!.GetValue<string>().Should().Be("r-derived-1");
            resource["kind"]!.GetValue<string>().Should().Be("asc");
            resource["path"]!.GetValue<string>().Should().Be("explicit-missing.asc");
            result.Bindings.Should().ContainSingle();
            result.Bindings[0]!["resourceId"]!.GetValue<string>()
                .Should().Be("r-derived-1",
                    "binding 绝不能保留 resources[] 中不存在的显式 id");
            result.LiveOverlay.Keys.Should().Contain("resource:r-derived-1")
                .And.Contain("binding:TraceViewer:src:00000000-0000-0000-0000-000000000001");
        }
        finally
        {
            try { Directory.Delete(dir.FullName, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Project_Stale_Binding_ResourceId_Falls_Back_To_Path_Resource()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var workspacePath = Path.Combine(dir.FullName, "ws.pcworkspace.json");
            var ascPath = Path.Combine(dir.FullName, "trace.asc");
            File.WriteAllText(ascPath, "payload");

            // 原文档：旧资源条目路径对不上 live 源（1b 会新建路径资源），
            // 而 binding 上还挂着早已失效的旧 resourceId。
            var oldRaw = new JsonObject
            {
                ["id"] = "r-old", ["kind"] = "asc", ["path"] = "old/trace.asc", ["pathKind"] = "relative",
            };
            var bindingRaw = new JsonObject
            {
                ["resourceId"] = "r-stale", ["viewInstance"] = "traceviewer",
                ["sourceDomain"] = "TraceViewer",
                ["persistedSourceId"] = "src:11111111-1111-1111-1111-111111111111",
                ["displayName"] = "trace",
            };
            var parsed = new WorkspaceResourceParseResult(
                [new WorkspaceResourceEntry("r-old", WorkspaceResourceKind.Asc, "asc", "old/trace.asc",
                    "relative", null, null, [], oldRaw)],
                [new WorkspaceSessionBinding("r-stale", "traceviewer", WorkspaceSourceDomain.TraceViewer,
                    "TraceViewer", "src:11111111-1111-1111-1111-111111111111", null, null, 0,
                    null, "trace", null, bindingRaw)],
                [], []);
            var live = new List<WorkspaceLiveSource>
            {
                new(WorkspaceSourceDomain.TraceViewer, "traceviewer", "runtime-1", null,
                    "sha256:" + new string('a', 64), 0, "trace", null, ascPath),
            };

            var result = WorkspaceLiveProjection.Project(
                parsed, live, workspacePath,
                () => "src:00000000-0000-0000-0000-000000000001",
                () => "r-new");

            var resourceId = result.Resources.Single()!["id"]!.GetValue<string>();
            resourceId.Should().Be("r-new", "旧资源路径对不上时 live 源会新建路径资源");
            result.Bindings.Single()!["resourceId"]!.GetValue<string>().Should().Be(
                "r-new", "binding 不得保留 resources[] 里不存在的旧 resourceId");
        }
        finally
        {
            try { Directory.Delete(dir.FullName, recursive: true); } catch { }
        }
    }
}
