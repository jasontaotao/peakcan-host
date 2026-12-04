using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceImportTests
{
    private static WorkspaceViewRegistry Registry()
    {
        var registry = new WorkspaceViewRegistry();
        void Add(string id, string category) => registry.Register(new ViewDescriptor(
            id, id, category, ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => throw new NotSupportedException()));
        Add("trace", WorkspaceDockLayoutBuilder.MainCategory);
        Add("dbc", WorkspaceDockLayoutBuilder.MainCategory);
        Add("replay", WorkspaceDockLayoutBuilder.MainCategory);
        Add("send", WorkspaceDockLayoutBuilder.RightCategory);
        Add("multiframe", WorkspaceDockLayoutBuilder.RightCategory);
        Add("bench", WorkspaceDockLayoutBuilder.MainCategory);
        return registry;
    }

    private static LegacyImportContext Context(double totalWidth = 1000) => new(
        Registry(), totalWidth,
        new Dictionary<char, string> { ['T'] = "trace", ['D'] = "dbc", ['R'] = "replay" },
        ["trace", "dbc", "replay"],
        ["send"]);

    private static string Layout(string dockLayout, string? instanceTypesJson = null) => $$"""
    {
      "version":"layout/v1",
      "layout":{
        "rightPanelWidth":300,"selectedMainTab":0,"selectedRightTab":0,
        "compactTables":false,"visibleMainTabs":null,
        "dockLayout":{{JsonSerializer.Serialize(dockLayout)}},
        "instanceTypes":{{JsonSerializer.Serialize(instanceTypesJson ?? DefaultInstanceTypes())}}
      }
    }
    """;

    private static string DefaultInstanceTypes() => JsonSerializer.Serialize(new[]
    {
        new { id = "trace", type = "trace", ordinal = 1 },
        new { id = "dbc", type = "dbc", ordinal = 1 },
        new { id = "replay", type = "replay", ordinal = 1 },
        new { id = "send", type = "send", ordinal = 1 },
        new { id = "bench", type = "bench", ordinal = 1 },
        new { id = "multiframe", type = "multiframe", ordinal = 1 },
    });

    private static string DockJson(string root) => $$"""
    {"root":{{root}},"floating":[]}
    """;

    [Fact]
    public void Import_RootRatio_Wins_Over_LegacyWidth()
    {
        // 根比例 0.6（右栏 = 0.4）、后代比例 0.9、legacy 像素宽度 300/1000 = 0.3。
        // 三者必须互不相同，断言采用根比例。
        var dock = """
        {
          "root":{
            "kind":"split","orientation":"Horizontal","ratio":0.6,
            "first":{"kind":"split","orientation":"Vertical","ratio":0.9,
              "first":{"kind":"leaf","viewInstanceId":"trace"},
              "second":{"kind":"leaf","viewInstanceId":"dbc"}},
            "second":{"kind":"leaf","viewInstanceId":"send"}
          },
          "floating":[]
        }
        """;
        var result = LegacyWorkspaceImporter.Import(
            Layout(dock), """{"version":"window-state/v1","windows":{}}""", Context());

        result.Warnings.Should().NotContain("Import_RightPanelRatioUnresolved");
        var root = DockNodeJson.Parse(result.Document.DockTree.Root!);
        var split = root.Should().BeOfType<DockSplit>().Which;
        split.Ratio.Should().BeApproximately(0.6, 0.0001,
            "根分屏比例是权威，legacy 像素宽度不得覆盖");
    }

    [Fact]
    public void Import_NonRootSplit_Not_Used()
    {
        // 根不是 main|right；后代里有一个 main|right 分屏，递归算法会误选它。
        var dock = """
        {
          "root":{
            "kind":"split","orientation":"Vertical","ratio":0.5,
            "first":{"kind":"split","orientation":"Horizontal","ratio":0.2,
              "first":{"kind":"leaf","viewInstanceId":"trace"},
              "second":{"kind":"leaf","viewInstanceId":"send"}},
            "second":{"kind":"leaf","viewInstanceId":"dbc"}
          },
          "floating":[]
        }
        """;
        var result = LegacyWorkspaceImporter.Import(
            Layout(dock), """{"version":"window-state/v1","windows":{}}""", Context());

        var root = DockNodeJson.Parse(result.Document.DockTree.Root!);
        root.As<DockSplit>().Ratio.Should().BeApproximately(0.5, 0.0001,
            "非根分屏不参与右栏宽度映射");
        result.Warnings.Should().Contain("Import_RightPanelRatioUnresolved");
    }

    [Fact]
    public void Import_Width_Fallback_Uses_Concrete_Ratio()
    {
        // 像素→比例的权威换算必须有具体数值断言，不能只断言“非零”。
        LegacyLayoutMigration.RightPanelWidthToRatio(300, 1000)
            .Should().BeApproximately(0.3, 0.0001);

        // 旧停靠树根不是 main|right 时，比例无法落地到文档；必须 warning，不得写 0。
        var dock = DockJson("""{"kind":"leaf","viewInstanceId":"trace"}""");
        var result = LegacyWorkspaceImporter.Import(
            Layout(dock), """{"version":"window-state/v1","windows":{}}""", Context(totalWidth: 1000));
        result.Warnings.Should().Contain("Import_RightPanelRatioUnresolved");
    }

    [Fact]
    public void Import_InstanceTypes_Missing_Mapping_Drops_Node_With_Warning()
    {
        var dock = """
        {
          "root":{"kind":"split","orientation":"Horizontal","ratio":0.5,
            "first":{"kind":"leaf","viewInstanceId":"trace"},
            "second":{"kind":"leaf","viewInstanceId":"ghost"}},
          "floating":[]
        }
        """;
        var result = LegacyWorkspaceImporter.Import(
            Layout(dock), """{"version":"window-state/v1","windows":{}}""", Context());

        result.Warnings.Should().Contain("Import_InstanceTypeMissing:ghost");
        var root = DockNodeJson.Parse(result.Document.DockTree.Root!);
        root.Should().BeOfType<DockLeaf>().Which.ViewInstanceId.Should().Be("trace",
            "缺映射的节点必须递归移除并折叠空容器，不得用 id 猜 type");
        result.Document.Views.Should().NotContain(v => v.InstanceId == "ghost");
    }

    [Fact]
    public void Import_Extra_InstanceTypes_Become_Hidden()
    {
        var layout = Layout(
            DockJson("""{"kind":"leaf","viewInstanceId":"trace"}"""),
            instanceTypesJson:
            """[{"id":"trace","type":"trace","ordinal":1},{"id":"replay","type":"replay","ordinal":1}]""");
        var result = LegacyWorkspaceImporter.Import(
            layout, """{"version":"window-state/v1","windows":{}}""", Context());

        var replay = result.Document.Views.Single(v => v.InstanceId == "replay");
        replay.Lifecycle.Should().Be(WorkspaceLifecycle.Hidden);
        replay.State.Should().BeEquivalentTo(new JsonObject());
    }

    [Fact]
    public void Import_VisibleMainTabs_Mixed_Valid_Unknown_Applies_Valid()
    {
        var dock = """
        {
          "root":{"kind":"tabs","viewInstanceIds":["trace","dbc","replay"],"activeIndex":0},
          "floating":[]
        }
        """;
        var layout = Layout(dock).Replace("\"visibleMainTabs\":null", "\"visibleMainTabs\":\"TZ\"");
        var result = LegacyWorkspaceImporter.Import(
            layout, """{"version":"window-state/v1","windows":{}}""", Context());

        result.Warnings.Should().Contain("Import_VisibleMainTabUnknown:Z");
        var root = DockNodeJson.Parse(result.Document.DockTree.Root!);
        root.As<DockLeaf>().ViewInstanceId.Should().Be("trace",
            "隐藏 dbc/replay 后只剩一个 tab，DockModel 会折叠成 leaf；未知 key 只警告，有效 key 仍应用");
        result.Document.Views.Single(v => v.InstanceId == "dbc").Lifecycle
            .Should().Be(WorkspaceLifecycle.Hidden);
        result.Document.Views.Single(v => v.InstanceId == "replay").Lifecycle
            .Should().Be(WorkspaceLifecycle.Hidden);
    }

    [Fact]
    public void Import_SelectedMainTab_Wins_Over_RightTab_When_Both_Valid()
    {
        var dock = """
        {
          "root":{"kind":"split","orientation":"Horizontal","ratio":0.5,
            "first":{"kind":"leaf","viewInstanceId":"trace"},
            "second":{"kind":"leaf","viewInstanceId":"send"}},
          "floating":[]
        }
        """;
        var layout = Layout(dock)
            .Replace("\"selectedMainTab\":0", "\"selectedMainTab\":0")
            .Replace("\"selectedRightTab\":0", "\"selectedRightTab\":0");
        var result = LegacyWorkspaceImporter.Import(
            layout, """{"version":"window-state/v1","windows":{}}""", Context());

        result.Document.DockTree.ActiveViewInstanceId.Should().Be("trace",
            "两者都有效时以 selectedMainTab 为准");
    }

    [Fact]
    public void Import_CompactTables_Maps_To_LayoutPreferences()
    {
        var layout = Layout(
            DockJson("""{"kind":"leaf","viewInstanceId":"trace"}"""))
            .Replace("\"compactTables\":false", "\"compactTables\":true");
        var result = LegacyWorkspaceImporter.Import(
            layout, """{"version":"window-state/v1","windows":{}}""", Context());

        result.Document.LayoutPreferences!.CompactTables.Should().BeTrue();
    }

    [Fact]
    public void Import_MultiFrame_BenchPanel_WindowState_Becomes_Single_View_Floating_Groups()
    {
        var windowState = """
        {
          "version":"window-state/v1",
          "windows":{
            "MultiFrame":{"left":10,"top":20,"width":800,"height":600,"state":"Normal"},
            "BenchPanel":{"left":30,"top":40,"width":900,"height":700,"state":"Normal"},
            "AppShell":{"left":0,"top":0,"width":1280,"height":720,"state":"Normal"}
          }
        }
        """;
        var result = LegacyWorkspaceImporter.Import(
            Layout(DockJson("""{"kind":"leaf","viewInstanceId":"trace"}""")),
            windowState, Context());

        result.Document.DockTree.FloatingWindows.Should().HaveCount(2);
        var multiframe = result.Document.DockTree.FloatingWindows
            .Single(w => DockNodeJson.Parse(w.Layout).As<DockLeaf>().ViewInstanceId == "multiframe");
        multiframe.Left.Should().Be(10);
        result.Document.DockTree.FloatingWindows.Should().NotContain(w =>
            DockNodeJson.Parse(w.Layout).As<DockLeaf>().ViewInstanceId == "trace");
    }
}
