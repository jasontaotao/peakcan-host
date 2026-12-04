using System.Text.Json.Nodes;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Layout;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceDocumentTests
{
    private const string Minimal = """
    {
      "format": "peakcan-workspace",
      "schemaVersion": 1,
      "name": "诊断复核",
      "createdWith": "PeakCan.Host/3.x",
      "views": [
        { "type": "trace", "instance": "trace#2", "lifecycle": "visible", "state": {"zoom": 1.25}, "futureViewField": "keep" }
      ],
      "dockTree": {
        "root": { "kind": "leaf", "viewInstanceId": "trace#2", "futureNodeField": true },
        "activeViewInstanceId": "trace#2",
        "floatingWindows": [
          {
            "left": 137.5, "top": 83.25, "width": 913.5, "height": 557.25,
            "layout": { "kind": "tabs", "viewInstanceIds": ["traceviewer"], "activeIndex": 0 },
            "futureWindowField": 7
          }
        ],
        "futureTreeField": "keep"
      },
      "layoutPreferences": { "compactTables": true, "futurePref": "keep" },
      "resources": [{ "path": "a.dbc" }],
      "sessionBindings": [],
      "sharedEvidence": null,
      "timeCursor": null,
      "linkGroups": [],
      "followOptions": { "futureFollow": 1 },
      "futureTopLevel": { "nested": [1, 2] }
    }
    """;

    [Fact]
    public void SchemaV1_RoundTrip_Preserves_All_Known_And_Unknown_Fields()
    {
        var document = WorkspaceDocumentJson.Parse(JsonNode.Parse(Minimal)!.AsObject(), originPath: null);

        var written = WorkspaceDocumentJson.Write(document);
        var again = WorkspaceDocumentJson.Parse(written, originPath: null);

        // 深度结构相等：未知字段必须写回各自层级，不能漂移到顶层或嵌套 raw。
        JsonNode.DeepEquals(written, WorkspaceDocumentJson.Write(again)).Should().BeTrue();
        again.Views.Should().ContainSingle().Which.State["zoom"]!.GetValue<double>().Should().Be(1.25);
        again.DockTree.ActiveViewInstanceId.Should().Be("trace#2");
        again.DockTree.FloatingWindows.Should().ContainSingle()
            .Which.Left.Should().Be(137.5);
        again.LayoutPreferences!.CompactTables.Should().BeTrue();
        again.Resources.Should().ContainSingle();
        again.FollowOptions["futureFollow"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public void ActiveViewInstance_RoundTrips()
    {
        var document = WorkspaceDocumentJson.Parse(JsonNode.Parse(Minimal)!.AsObject(), null);
        var again = WorkspaceDocumentJson.Parse(WorkspaceDocumentJson.Write(document), null);

        again.DockTree.ActiveViewInstanceId.Should().Be("trace#2");
    }

    [Fact]
    public void Unknown_View_Raw_Preserved()
    {
        var json = JsonNode.Parse("""
        {
          "format":"peakcan-workspace","schemaVersion":1,
          "views":[{"type":"vendor.future","instance":"vendor.future",
            "lifecycle":"visible","state":{"futureState":1},"futureViewField":"keep"}],
          "dockTree":{"root":{"kind":"leaf","viewInstanceId":"vendor.future"},"floatingWindows":[]}
        }
        """)!.AsObject();

        var document = WorkspaceDocumentJson.Parse(json, null);
        var written = WorkspaceDocumentJson.Write(document);

        written["views"]![0]!["futureViewField"]!.GetValue<string>().Should().Be("keep");
        written["views"]![0]!["state"]!["futureState"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public void Missing_Reserved_Sections_Normalize_To_Empty_But_Are_Written_Back()
    {
        var json = JsonNode.Parse("""
        {
          "format": "peakcan-workspace",
          "schemaVersion": 1,
          "views": [],
          "dockTree": { "root": null, "floatingWindows": [] }
        }
        """)!.AsObject();

        var document = WorkspaceDocumentJson.Parse(json, null);
        var written = WorkspaceDocumentJson.Write(document);

        document.Resources.Should().BeEmpty();
        // JsonObject 的 Should() 解析到 JsonNodeAssertions（无 BeEmpty）；用 JSON 等价断言表达空对象。
        document.FollowOptions.Should().BeEquivalentTo(new JsonObject());
        written["resources"].Should().BeEquivalentTo(new JsonArray());
        written["followOptions"].Should().BeEquivalentTo(new JsonObject());
        written["sharedEvidence"].Should().BeNull();
    }

    [Fact]
    public void Empty_Workspace_Is_Valid()
    {
        var json = JsonNode.Parse("""
        {
          "format": "peakcan-workspace",
          "schemaVersion": 1,
          "views": [],
          "dockTree": { "root": null, "floatingWindows": [] }
        }
        """)!.AsObject();

        var document = WorkspaceDocumentJson.Parse(json, null);

        document.Views.Should().BeEmpty();
        document.DockTree.Root.Should().BeNull();
        document.DockTree.FloatingWindows.Should().BeEmpty();
    }
}
