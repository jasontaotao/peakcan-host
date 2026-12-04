using System.Text.Json.Nodes;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Registry;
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
      "resources": [{ "id": "r1", "kind": "dbc", "path": "a.dbc" }],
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

    private static WorkspaceValidationResult Validate(string json, WorkspaceViewRegistry? registry = null)
        => WorkspaceDocumentValidator.Validate(json, originPath: null, registry);

    [Theory]
    [InlineData("""{"format":"peakcan-workspace","schemaVersion":2,"views":[],"dockTree":{"root":null,"floatingWindows":[]}}""",
        WorkspaceLoadError.NewerVersion)]
    [InlineData("""{"format":"peakcan-workspace","schemaVersion":0,"views":[],"dockTree":{"root":null,"floatingWindows":[]}}""",
        WorkspaceLoadError.Corrupt)]
    [InlineData("""{"format":"peakcan-workspace","schemaVersion":1,"views":[],"dockTree":{"root":null,"floatingWindows":[]},"resources":{}}""",
        WorkspaceLoadError.Corrupt)]
    [InlineData("""{"format":"peakcan-workspace","schemaVersion":1,"views":[],"dockTree":{"root":null,"floatingWindows":[]},"followOptions":[]}""",
        WorkspaceLoadError.Corrupt)]
    public void Load_Rejects_Version_Or_Reserved_Shapes(string json, WorkspaceLoadError expected)
    {
        Validate(json).Error.Should().Be(expected);
    }

    [Fact]
    public void Load_ReservedSection_WrongShape_Is_Corrupt()
    {
        var json = """
        {
          "format":"peakcan-workspace","schemaVersion":1,"views":[],
          "dockTree":{"root":null,"floatingWindows":[]},
          "sharedEvidence":[]
        }
        """;

        Validate(json).Error.Should().Be(WorkspaceLoadError.Corrupt);
    }

    [Fact]
    public void Load_Unknown_Dock_Node_Is_Unsupported()
    {
        var json = """
        {
          "format":"peakcan-workspace","schemaVersion":1,
          "views":[],
          "dockTree":{"root":{"kind":"futureNode","payload":1},"floatingWindows":[]}
        }
        """;

        var result = Validate(json);

        result.Error.Should().Be(WorkspaceLoadError.UnsupportedNode);
        result.Document.Should().BeNull("未知节点必须拒绝整个工作区，不能声称可恢复");
    }

    [Fact]
    public void Load_Malformed_Dock_Node_Is_Corrupt()
    {
        var json = """
        {
          "format":"peakcan-workspace","schemaVersion":1,
          "views":[],
          "dockTree":{"root":{"kind":"tabs","viewInstanceIds":["a"],"activeIndex":3},"floatingWindows":[]}
        }
        """;

        Validate(json).Error.Should().Be(WorkspaceLoadError.Corrupt);
    }

    [Fact]
    public void Load_Malformed_Floating_Window_Layout_Is_Corrupt()
    {
        // 浮动窗口的 layout 也必须在加载期解析：坏结构不能拖到保存时才以未分类异常暴露。
        var json = """
        {
          "format":"peakcan-workspace","schemaVersion":1,
          "views":[],
          "dockTree":{
            "root":null,
            "floatingWindows":[
              {
                "left":0,"top":0,"width":100,"height":100,
                "layout":{"kind":"tabs","viewInstanceIds":[],"activeIndex":0}
              }
            ]
          }
        }
        """;

        Validate(json).Error.Should().Be(WorkspaceLoadError.Corrupt);
    }

    [Fact]
    public void Load_Unknown_Lifecycle_Is_Corrupt()
    {
        var json = """
        {
          "format":"peakcan-workspace","schemaVersion":1,
          "views":[{"type":"trace","instance":"trace","lifecycle":"collapsed","state":{}}],
          "dockTree":{"root":{"kind":"leaf","viewInstanceId":"trace"},"floatingWindows":[]}
        }
        """;

        Validate(json).Error.Should().Be(WorkspaceLoadError.Corrupt);
    }

    [Fact]
    public void Visible_Appears_Exactly_Once()
    {
        var missingVisible = """
        {
          "format":"peakcan-workspace","schemaVersion":1,
          "views":[{"type":"trace","instance":"trace","lifecycle":"visible","state":{}}],
          "dockTree":{"root":null,"floatingWindows":[]}
        }
        """;
        Validate(missingVisible).Error.Should().Be(WorkspaceLoadError.Corrupt);
    }

    [Fact]
    public void Hidden_Not_In_Tree()
    {
        var hiddenInTree = """
        {
          "format":"peakcan-workspace","schemaVersion":1,
          "views":[{"type":"trace","instance":"trace","lifecycle":"hidden","state":{}}],
          "dockTree":{"root":{"kind":"leaf","viewInstanceId":"trace"},"floatingWindows":[]}
        }
        """;
        Validate(hiddenInTree).Error.Should().Be(WorkspaceLoadError.Corrupt);
    }

    [Fact]
    public void Duplicate_ViewInstance_Is_Corrupt()
    {
        var json = """
        {
          "format":"peakcan-workspace","schemaVersion":1,
          "views":[
            {"type":"trace","instance":"trace#1","lifecycle":"visible","state":{}},
            {"type":"trace","instance":"trace#1","lifecycle":"visible","state":{}}
          ],
          "dockTree":{"root":{"kind":"leaf","viewInstanceId":"trace#1"},"floatingWindows":[]}
        }
        """;

        Validate(json).Error.Should().Be(WorkspaceLoadError.Corrupt);
    }

    [Fact]
    public void Invalid_ActiveViewInstance_Falls_Back_With_Warning()
    {
        var json = """
        {
          "format":"peakcan-workspace","schemaVersion":1,
          "views":[{"type":"trace","instance":"trace","lifecycle":"visible","state":{}}],
          "dockTree":{
            "root":{"kind":"leaf","viewInstanceId":"trace"},
            "activeViewInstanceId":"missing",
            "floatingWindows":[]
          }
        }
        """;

        var result = Validate(json);

        result.Error.Should().BeNull();
        result.Document!.DockTree.ActiveViewInstanceId.Should().BeNull();
        result.Warnings.Should().Contain("ActiveViewInstanceMissing");
    }

    [Fact]
    public void SingleInstanceId_Equals_Type()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "dbc", "DBC", "main", ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked, _ => throw new NotSupportedException()));

        var json = """
        {
          "format":"peakcan-workspace","schemaVersion":1,
          "views":[{"type":"dbc","instance":"dbc#2","lifecycle":"visible","state":{}}],
          "dockTree":{"root":{"kind":"leaf","viewInstanceId":"dbc#2"},"floatingWindows":[]}
        }
        """;

        WorkspaceDocumentValidator.Validate(json, null, registry).Error
            .Should().Be(WorkspaceLoadError.Corrupt);
    }

    /// <summary>
    /// 与 <c>WorkspaceDocumentMergerTests</c> 同名转发：spec §8.1 指定按
    /// <c>WorkspaceDocumentTests</c> 类过滤时必须仍有该用例可跑（不能是 0 测试）。
    /// 场景与合并器测试一致：结构编辑的容器节点未知字段允许丢弃，但必须 warning。
    /// </summary>
    [Fact]
    public void Edited_Dock_Node_Drops_Unknown_Fields_With_Warning()
    {
        var baseDoc = WorkspaceDocumentValidator.Validate("""
        {
          "format":"peakcan-workspace","schemaVersion":1,"name":"n",
          "views":[
            {"type":"trace","instance":"trace","lifecycle":"visible","state":{}},
            {"type":"dbc","instance":"dbc","lifecycle":"visible","state":{}}
          ],
          "dockTree":{
            "root":{"kind":"split","orientation":"Horizontal","ratio":0.6,
              "first":{"kind":"leaf","viewInstanceId":"trace"},
              "second":{"kind":"leaf","viewInstanceId":"dbc"},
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
        """, null).Document!;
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
}
