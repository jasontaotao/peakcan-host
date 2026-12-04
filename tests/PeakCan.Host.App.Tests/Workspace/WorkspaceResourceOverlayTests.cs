using System.Text.Json.Nodes;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceResourceOverlayTests
{
    [Fact]
    public void Overlay_Keeps_Original_And_Applies_Live_Per_Item()
    {
        var original = new JsonObject { ["id"] = "r1", ["kind"] = "asc", ["path"] = "old.asc" };
        var binding = new JsonObject
        {
            ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
            ["sourceDomain"] = "TraceViewer",
            ["persistedSourceId"] = "src:11111111-1111-1111-1111-111111111111",
        };
        var overlay = new WorkspaceRestoreOverlay();
        overlay.CaptureOriginal(new WorkspaceResourceParseResult(
            [new WorkspaceResourceEntry("r1", WorkspaceResourceKind.Asc, "asc", "old.asc",
                "relative", null, null, [], (JsonObject)original.DeepClone())],
            [new WorkspaceSessionBinding("r1", "traceviewer", WorkspaceSourceDomain.TraceViewer,
                "TraceViewer", "src:11111111-1111-1111-1111-111111111111",
                null, null, null, null, null, null, (JsonObject)binding.DeepClone())],
            [], []));

        overlay.MarkLive("resource:r1", JsonNode.Parse(
            """{"id":"r1","kind":"asc","path":"new.asc","pathKind":"relative"}""")!);
        overlay.MarkLive("binding:TraceViewer:src:11111111-1111-1111-1111-111111111111",
            JsonNode.Parse(
                """{"resourceId":"r1","viewInstance":"traceviewer","sourceDomain":"TraceViewer","persistedSourceId":"src:11111111-1111-1111-1111-111111111111","bundleSourceId":"live"}""")!);

        var resources = overlay.ApplyResourcesCore(new JsonArray((JsonObject)original.DeepClone()));
        var bindings = overlay.ApplyBindingsCore(new JsonArray((JsonObject)binding.DeepClone()));

        resources.Single()!["path"]!.GetValue<string>().Should().Be("new.asc");
        bindings.Single()!["bundleSourceId"]!.GetValue<string>().Should().Be("live");
    }

    [Fact]
    public void Overlay_Does_Not_Apply_Live_To_Unrestored_Item()
    {
        var original = new JsonObject { ["id"] = "r1", ["kind"] = "asc", ["path"] = "old.asc" };
        var overlay = new WorkspaceRestoreOverlay();
        overlay.CaptureOriginal(new WorkspaceResourceParseResult(
            [new WorkspaceResourceEntry("r1", WorkspaceResourceKind.Asc, "asc", "old.asc",
                "relative", null, null, [], (JsonObject)original.DeepClone())],
            [], [], []));

        var resources = overlay.ApplyResourcesCore(new JsonArray((JsonObject)original.DeepClone()));

        JsonNode.DeepEquals(resources.Single(), original).Should().BeTrue();
    }

    [Fact]
    public void Overlay_Backfills_Original_Items_Missing_From_Projection()
    {
        var resource = new JsonObject { ["id"] = "r1", ["kind"] = "asc", ["path"] = "old.asc" };
        var binding = new JsonObject
        {
            ["resourceId"] = "r1", ["viewInstance"] = "traceviewer",
            ["sourceDomain"] = "TraceViewer",
            ["persistedSourceId"] = "src:11111111-1111-1111-1111-111111111111",
        };
        var overlay = new WorkspaceRestoreOverlay();
        overlay.CaptureOriginal(new WorkspaceResourceParseResult(
            [new WorkspaceResourceEntry("r1", WorkspaceResourceKind.Asc, "asc", "old.asc",
                "relative", null, null, [], (JsonObject)resource.DeepClone())],
            [new WorkspaceSessionBinding("r1", "traceviewer", WorkspaceSourceDomain.TraceViewer,
                "TraceViewer", "src:11111111-1111-1111-1111-111111111111",
                null, null, null, null, null, null, (JsonObject)binding.DeepClone())],
            [], []));

        // projection 只包含 live 项；未恢复项必须由原始底座补回。
        var resources = overlay.ApplyResourcesCore(new JsonArray());
        var bindings = overlay.ApplyBindingsCore(new JsonArray());

        JsonNode.DeepEquals(resources.Single(), resource).Should().BeTrue(
            "未恢复资源不得因 projection 为空而静默丢失");
        JsonNode.DeepEquals(bindings.Single(), binding).Should().BeTrue(
            "未恢复绑定不得因 projection 为空而静默丢失");
    }
}
