using System.IO;
using System.Text.Json.Nodes;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Layout;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceDocumentNormalizerTests
{
    private static WorkspaceDocument Doc(string json)
        => WorkspaceDocumentJson.Parse((JsonObject)JsonNode.Parse(json)!, originPath: null);

    /// <summary>构造一个「所有视图都停在同一组 tabs 里」的最小文档。</summary>
    private static WorkspaceDocument WithViews(params string[] viewIds)
    {
        var views = string.Join(",", viewIds.Select(id =>
            "{\"type\":\"" + id + "\",\"instance\":\"" + id + "\",\"lifecycle\":\"visible\",\"state\":{}}"));
        var ids = string.Join(",", viewIds.Select(id => "\"" + id + "\""));
        var json = "{\"format\":\"peakcan-workspace\",\"schemaVersion\":1,\"name\":\"t\"," +
                   "\"views\":[" + views + "]," +
                   "\"dockTree\":{\"root\":{\"kind\":\"tabs\",\"viewInstanceIds\":[" + ids + "],\"activeIndex\":0}," +
                   "\"activeViewInstanceId\":\"" + viewIds[0] + "\",\"floatingWindows\":[]}}";
        return Doc(json);
    }

    [Fact]
    public void Normalizer_Merges_Multiframe_Into_Existing_Send()
    {
        var document = WithViews("send", "multiframe");
        var normalized = WorkspaceDocumentNormalizer.NormalizeRetiredViewIds(document);

        normalized.Views.Should().ContainSingle();
        normalized.Views[0].TypeId.Should().Be("send");
        normalized.Views[0].InstanceId.Should().Be("send");
    }

    [Fact]
    public void Merged_Document_Is_Loadable_After_Normalization()
    {
        var document = WithViews("send", "multiframe");
        var normalized = WorkspaceDocumentNormalizer.NormalizeRetiredViewIds(document);

        var json = WorkspaceDocumentJson.Write(normalized).ToJsonString();
        json.Should().NotContain("multiframe");

        // 合并后树里不能出现两条指向 send 的叶子（validator 会判 Corrupt）。
        var validation = WorkspaceDocumentValidator.Validate(json, null);
        validation.Document.Should().NotBeNull(validation.Message);
    }

    [Fact]
    public void Normalizer_Rewrites_Dock_Tree_And_Active_Instance()
    {
        var document = WithViews("multiframe");
        var normalized = WorkspaceDocumentNormalizer.NormalizeRetiredViewIds(document);

        normalized.DockTree.Root!.ToJsonString().Should().NotContain("multiframe");
        normalized.DockTree.ActiveViewInstanceId.Should().Be("send");
    }

    [Fact]
    public void Normalizer_Rewrites_Floating_Windows()
    {
        var document = Doc("""
        {
          "format": "peakcan-workspace",
          "schemaVersion": 1,
          "name": "t",
          "views": [{"type":"multiframe","instance":"multiframe","lifecycle":"visible","state":{}}],
          "dockTree": {
            "root": null,
            "activeViewInstanceId": "multiframe",
            "floatingWindows": [
              {
                "left": 10, "top": 10, "width": 300, "height": 200,
                "layout": {"kind": "leaf", "viewInstanceId": "multiframe"}
              }
            ]
          }
        }
        """);

        var normalized = WorkspaceDocumentNormalizer.NormalizeRetiredViewIds(document);

        normalized.DockTree.FloatingWindows.Single().Layout.ToJsonString()
            .Should().Contain("\"send\"").And.NotContain("multiframe");
    }

    [Fact]
    public void Store_Load_Normalizes_Retired_View_Before_Exposing_The_Document()
    {
        var path = Path.Combine(Path.GetTempPath(), "pk-ws-" + Guid.NewGuid().ToString("N") + ".peakws");
        var json = "{\"format\":\"peakcan-workspace\",\"schemaVersion\":1,\"name\":\"t\"," +
                   "\"views\":[" +
                   "{\"type\":\"send\",\"instance\":\"send\",\"lifecycle\":\"visible\",\"state\":{}}," +
                   "{\"type\":\"multiframe\",\"instance\":\"multiframe\",\"lifecycle\":\"visible\",\"state\":{}}]," +
                   "\"dockTree\":{\"root\":{\"kind\":\"tabs\",\"viewInstanceIds\":[\"send\",\"multiframe\"],\"activeIndex\":1}," +
                   "\"activeViewInstanceId\":\"multiframe\",\"floatingWindows\":[]}}";
        File.WriteAllText(path, json);
        try
        {
            var result = new WorkspaceStore(new WorkspaceFileStore()).Load(path);

            result.Document.Should().NotBeNull(result.Message);
            result.Document!.Views.Should().ContainSingle(v => v.TypeId == "send");
            result.Document.Views.Should().NotContain(v => v.TypeId == "multiframe");
            result.Document.DockTree.Root!.ToJsonString().Should().NotContain("multiframe");
            result.Document.DockTree.ActiveViewInstanceId.Should().Be("send");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Floating_Multiframe_Is_Dropped_When_Send_Already_Exists()
    {
        var document = Doc("""
        {
          "format": "peakcan-workspace",
          "schemaVersion": 1,
          "name": "t",
          "views": [
            {"type":"send","instance":"send","lifecycle":"visible","state":{}},
            {"type":"multiframe","instance":"multiframe","lifecycle":"visible","state":{}}
          ],
          "dockTree": {
            "root": {"kind": "leaf", "viewInstanceId": "send"},
            "activeViewInstanceId": "send",
            "floatingWindows": [
              {
                "left": 10, "top": 10, "width": 300, "height": 200,
                "layout": {"kind": "leaf", "viewInstanceId": "multiframe"}
              }
            ]
          }
        }
        """);

        var normalized = WorkspaceDocumentNormalizer.NormalizeRetiredViewIds(document);

        // 整个浮动窗口只剩一个视图，合并后窗口没有内容可承载 → 丢弃，避免出现第二个 send 实例。
        normalized.DockTree.FloatingWindows.Should().BeEmpty();

        var json = WorkspaceDocumentJson.Write(normalized).ToJsonString();
        WorkspaceDocumentValidator.Validate(json, null).Document.Should().NotBeNull();
    }
}
