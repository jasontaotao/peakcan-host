using System.IO;
using System.Text.Json.Nodes;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Docking;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class DockNodeJsonTests
{
    [Fact]
    public void Write_Then_Parse_RoundTrips_All_Known_Kinds()
    {
        var node = new DockSplit(
            DockOrientation.Horizontal, 0.6,
            new DockTabs(["trace", "dbc"], 1),
            new DockLeaf("replay"));

        var json = DockNodeJson.Write(node);
        var back = DockNodeJson.Parse(json);

        // RawJson 是内存态合并底座（解析后才有，用于未知字段无损写回），不属于节点值语义。
        back.Should().BeEquivalentTo(node, options =>
            options.Excluding(info => info.Name == "RawJson"));
    }

    [Fact]
    public void Parse_Unknown_Kind_Returns_UnknownDockNode_With_Raw()
    {
        var raw = JsonNode.Parse("""{"kind":"future","payload":42}""")!.AsObject();

        var node = DockNodeJson.Parse(raw);

        var unknown = node.Should().BeOfType<UnknownDockNode>().Which;
        unknown.Raw["payload"]!.GetValue<int>().Should().Be(42,
            "未知节点必须保留原文，供上层判定 UnsupportedNode 或原样写回");
    }

    [Fact]
    public void Parse_Tabs_With_Out_Of_Range_ActiveIndex_Throws_InvalidData()
    {
        var raw = JsonNode.Parse("""{"kind":"tabs","viewInstanceIds":["a"],"activeIndex":1}""")!.AsObject();

        var act = () => DockNodeJson.Parse(raw);

        act.Should().Throw<InvalidDataException>().WithMessage("*activeIndex*");
    }

    [Fact]
    public void Parse_Split_With_Invalid_Ratio_Throws_InvalidData()
    {
        var raw = JsonNode.Parse("""
        {"kind":"split","orientation":"Horizontal","ratio":1.5,
         "first":{"kind":"leaf","viewInstanceId":"a"},
         "second":{"kind":"leaf","viewInstanceId":"b"}}
        """)!.AsObject();

        var act = () => DockNodeJson.Parse(raw);

        act.Should().Throw<InvalidDataException>().WithMessage("*ratio*");
    }
}
