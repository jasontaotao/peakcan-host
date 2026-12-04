using System.Text.Json.Nodes;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceDocumentMergerTests
{
    private const string BaseJson = """
    {
      "format":"peakcan-workspace","schemaVersion":1,"name":"n",
      "views":[
        {"type":"trace","instance":"trace","lifecycle":"visible","state":{"zoom":2},"futureView":1},
        {"type":"dbc","instance":"dbc","lifecycle":"visible","state":{}},
        {"type":"traceviewer","instance":"traceviewer","lifecycle":"visible","state":{},"futureViewer":1}
      ],
      "dockTree":{
        "root":{"kind":"split","orientation":"Horizontal","ratio":0.6,
          "first":{"kind":"leaf","viewInstanceId":"trace","futureLeaf":true},
          "second":{"kind":"leaf","viewInstanceId":"dbc","futureRight":true},
          "futureSplit":"keep"},
        "activeViewInstanceId":"trace",
        "floatingWindows":[
          {"left":10,"top":20,"width":800,"height":600,
           "layout":{"kind":"tabs","viewInstanceIds":["traceviewer"],"activeIndex":0},
           "futureWindow":"keep"}
        ],
        "futureTree":1
      },
      "layoutPreferences":{"compactTables":false,"futurePref":1},
      "resources":[{"id":"r1","kind":"dbc","path":"a.dbc"},{"id":"r2","kind":"dbc","path":"b.dbc"}],
      "sessionBindings":[],
      "sharedEvidence":null,
      "timeCursor":null,
      "linkGroups":[],
      "followOptions":{"futureFollow":1},
      "futureTop":1
    }
    """;

    private const string PathBaseJson = """
    {
      "format":"peakcan-workspace","schemaVersion":1,"name":"n",
      "views":[
        {"type":"trace","instance":"trace","lifecycle":"visible","state":{}},
        {"type":"dbc","instance":"dbc","lifecycle":"visible","state":{}}
      ],
      "dockTree":{
        "root":{"kind":"split","orientation":"Horizontal","ratio":0.6,
          "first":{"kind":"leaf","viewInstanceId":"trace","futureLeaf":true},
          "second":{"kind":"leaf","viewInstanceId":"dbc","futureRight":true},
          "futureSplit":"keep"},
        "activeViewInstanceId":"trace",
        "floatingWindows":[]
      },
      "layoutPreferences":{"compactTables":false},
      "resources":[],
      "sessionBindings":[],
      "sharedEvidence":null,
      "timeCursor":null,
      "linkGroups":[],
      "followOptions":{}
    }
    """;

    private static readonly string[] ExpectedResourcePaths = ["a.dbc", "b.dbc"];

    private static WorkspaceDocument Parse(string json)
        => WorkspaceDocumentValidator.Validate(json, null).Document!;

    [Fact]
    public void Merge_Preserves_Unknown_Fields_At_Every_Unchanged_Level()
    {
        var baseDoc = Parse(BaseJson);
        var liveRoot = DockNodeJson.Parse(JsonNode.Parse("""
        {"kind":"split","orientation":"Horizontal","ratio":0.4,
         "first":{"kind":"leaf","viewInstanceId":"trace"},
         "second":{"kind":"leaf","viewInstanceId":"dbc"}}
        """)!.AsObject());
        var liveLayout = new WorkspaceDockTree(
            DockNodeJson.Write(liveRoot),
            "trace",
            [new WorkspaceFloatingWindow(10, 20, 800, 600,
                DockNodeJson.Write(DockNodeJson.Parse(JsonNode.Parse(
                    """{"kind":"tabs","viewInstanceIds":["traceviewer"],"activeIndex":0}""")!.AsObject())),
                null)],
            null);
        var liveViews = new[]
        {
            new WorkspaceViewEntry("trace", "trace", WorkspaceLifecycle.Visible,
                JsonNode.Parse("""{"zoom":3}""")!, baseDoc.Views[0].Raw),
        };
        var warnings = new List<string>();

        var merged = WorkspaceDocumentMerger.Merge(
            baseDoc, liveLayout, liveViews,
            new WorkspaceLayoutPreferences(true, baseDoc.LayoutPreferences!.Raw), warnings);

        var written = WorkspaceDocumentJson.Write(merged);
        written["futureTop"]!.GetValue<int>().Should().Be(1);
        written["dockTree"]!["futureTree"]!.GetValue<int>().Should().Be(1);
        written["dockTree"]!["root"]!["futureSplit"]!.GetValue<string>().Should().Be("keep");
        written["dockTree"]!["root"]!["first"]!["futureLeaf"]!.GetValue<bool>().Should().BeTrue();
        written["dockTree"]!["root"]!["second"]!["futureRight"]!.GetValue<bool>().Should().BeTrue();
        written["dockTree"]!["root"]!["ratio"]!.GetValue<double>().Should().Be(0.4);
        written["dockTree"]!["floatingWindows"]![0]!["futureWindow"]!.GetValue<string>().Should().Be("keep");
        written["views"]![0]!["futureView"]!.GetValue<int>().Should().Be(1);
        written["views"]![0]!["state"]!["zoom"]!.GetValue<int>().Should().Be(3);
        written["layoutPreferences"]!["futurePref"]!.GetValue<int>().Should().Be(1);
        written["followOptions"]!["futureFollow"]!.GetValue<int>().Should().Be(1);
        written["resources"]!.AsArray().Select(x => x!["path"]!.GetValue<string>())
            .Should().Equal(ExpectedResourcePaths, "保留区数组顺序不得重排");
    }

    [Fact]
    public void Edited_Dock_Node_Drops_Unknown_Fields_With_Warning()
    {
        var baseDoc = Parse(BaseJson);
        var liveRoot = DockNodeJson.Parse(JsonNode.Parse("""
        {"kind":"split","orientation":"Vertical","ratio":0.5,
         "first":{"kind":"leaf","viewInstanceId":"dbc"},
         "second":{"kind":"leaf","viewInstanceId":"trace"}}
        """)!.AsObject());
        var warnings = new List<string>();

        var merged = WorkspaceDocumentMerger.Merge(
            baseDoc,
            new WorkspaceDockTree(DockNodeJson.Write(liveRoot), null, [], null),
            baseDoc.Views, baseDoc.LayoutPreferences, warnings);

        var written = WorkspaceDocumentJson.Write(merged);
        written["dockTree"]!["root"]!["futureSplit"].Should().BeNull(
            "结构编辑允许丢弃被编辑容器节点的未知字段");
        warnings.Should().Contain("UnknownDockFieldsDropped");
    }

    [Fact]
    public void Merge_Reserved_Sections_Are_Deep_Copied()
    {
        var baseDoc = Parse(BaseJson);
        var warnings = new List<string>();

        var merged = WorkspaceDocumentMerger.Merge(
            baseDoc, baseDoc.DockTree, baseDoc.Views, baseDoc.LayoutPreferences, warnings);
        merged.Resources[0]!["path"] = "changed.dbc";

        baseDoc.Resources[0]!["path"]!.GetValue<string>().Should().Be("a.dbc",
            "合并结果不得与原始文档共享 JsonNode 引用");
    }

    [Fact]
    public void Orientation_Only_Change_Keeps_Split_And_Leaf_Unknown_Fields()
    {
        var baseDoc = Parse(PathBaseJson);
        var liveRoot = DockNodeJson.Parse(JsonNode.Parse("""
        {"kind":"split","orientation":"Vertical","ratio":0.4,
         "first":{"kind":"leaf","viewInstanceId":"trace"},
         "second":{"kind":"leaf","viewInstanceId":"dbc"}}
        """)!.AsObject());
        var warnings = new List<string>();

        var merged = WorkspaceDocumentMerger.Merge(
            baseDoc,
            new WorkspaceDockTree(DockNodeJson.Write(liveRoot), "trace", [], null),
            baseDoc.Views, baseDoc.LayoutPreferences, warnings);

        var written = WorkspaceDocumentJson.Write(merged);
        written["dockTree"]!["root"]!["orientation"]!.GetValue<string>().Should().Be("Vertical");
        written["dockTree"]!["root"]!["ratio"]!.GetValue<double>().Should().Be(0.4);
        written["dockTree"]!["root"]!["futureSplit"]!.GetValue<string>().Should().Be("keep",
            "只改方向不属于路径结构编辑，split 未知字段必须保留");
        written["dockTree"]!["root"]!["first"]!["futureLeaf"]!.GetValue<bool>().Should().BeTrue();
        written["dockTree"]!["root"]!["second"]!["futureRight"]!.GetValue<bool>().Should().BeTrue();
        warnings.Should().BeEmpty("未发生结构编辑的节点不得产生丢弃告警");
    }

    [Fact]
    public void Replaced_Child_Drops_Parent_And_Removed_Leaf_But_Keeps_Unchanged_Leaf()
    {
        var baseDoc = Parse(PathBaseJson);
        var liveRoot = DockNodeJson.Parse(JsonNode.Parse("""
        {"kind":"split","orientation":"Horizontal","ratio":0.6,
         "first":{"kind":"leaf","viewInstanceId":"trace"},
         "second":{"kind":"leaf","viewInstanceId":"uds"}}
        """)!.AsObject());
        var liveViews = new[]
        {
            new WorkspaceViewEntry("trace", "trace", WorkspaceLifecycle.Visible, new JsonObject(), null),
            new WorkspaceViewEntry("uds", "uds", WorkspaceLifecycle.Visible, new JsonObject(), null),
        };
        var warnings = new List<string>();

        var merged = WorkspaceDocumentMerger.Merge(
            baseDoc,
            new WorkspaceDockTree(DockNodeJson.Write(liveRoot), null, [], null),
            liveViews, baseDoc.LayoutPreferences, warnings);

        var written = WorkspaceDocumentJson.Write(merged);
        written["dockTree"]!["root"]!["futureSplit"].Should().BeNull(
            "被编辑容器节点自身的未知字段允许丢弃");
        written["dockTree"]!["root"]!["first"]!["futureLeaf"]!.GetValue<bool>().Should().BeTrue(
            "未发生结构编辑的后代节点必须保留未知字段");
        written["dockTree"]!["root"]!["second"]!["futureRight"].Should().BeNull(
            "被替换的原始叶子属于被删除节点，未知字段可丢弃");
        warnings.Should().Contain("UnknownDockFieldsDropped");
    }

    [Fact]
    public void Moved_Leaf_Is_Treated_As_New_Node_And_Drops_Unknown_Fields()
    {
        var baseDoc = Parse(PathBaseJson);
        var liveRoot = DockNodeJson.Parse(JsonNode.Parse("""
        {"kind":"split","orientation":"Horizontal","ratio":0.6,
         "first":{"kind":"leaf","viewInstanceId":"dbc"},
         "second":{"kind":"leaf","viewInstanceId":"trace"}}
        """)!.AsObject());
        var warnings = new List<string>();

        var merged = WorkspaceDocumentMerger.Merge(
            baseDoc,
            new WorkspaceDockTree(DockNodeJson.Write(liveRoot), null, [], null),
            baseDoc.Views, baseDoc.LayoutPreferences, warnings);

        var written = WorkspaceDocumentJson.Write(merged);
        written["dockTree"]!["root"]!["futureSplit"].Should().BeNull();
        written["dockTree"]!["root"]!["first"]!["futureRight"].Should().BeNull(
            "移动后的叶子路径已改变，原节点未知字段丢弃");
        written["dockTree"]!["root"]!["second"]!["futureLeaf"].Should().BeNull();
        warnings.Should().Contain("UnknownDockFieldsDropped");
    }

    [Fact]
    public void Merge_Backfills_View_Raw_By_Instance_When_Live_Entry_Has_None()
    {
        var baseDoc = Parse(BaseJson);
        var liveViews = baseDoc.Views
            .Select(v => v with { Raw = null })
            .Append(new WorkspaceViewEntry(
                "newview", "newview", WorkspaceLifecycle.Hidden, new JsonObject(), null))
            .ToArray();
        var warnings = new List<string>();

        var merged = WorkspaceDocumentMerger.Merge(
            baseDoc, baseDoc.DockTree, liveViews, baseDoc.LayoutPreferences, warnings);

        var written = WorkspaceDocumentJson.Write(merged);
        written["views"]![0]!["futureView"]!.GetValue<int>().Should().Be(1,
            "views 必须按 instance 关联并保留原始条目未知字段");
        written["views"]![2]!["futureViewer"]!.GetValue<int>().Should().Be(1);
        merged.Views[3].Raw.Should().BeNull("新实例没有原始条目可回填");
        warnings.Should().BeEmpty();
    }
}
