using System.Text.Json.Nodes;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Layout;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class TraceViewerViewportStateTests
{
    private const string Src = "src:11111111-1111-1111-1111-111111111111";

    private static JsonNode Original() => JsonNode.Parse($$"""
        {
          "futureField": "keep",
          "plottedSeries": [
            { "persistedSourceId": "{{Src}}", "messageName": "EngineData",
              "canIdHex": "0x100", "signalName": "RPM", "unknownSeries": 7 }
          ],
          "viewports": [
            { "persistedSourceId": "{{Src}}", "messageName": "EngineData",
              "canIdHex": "0x100", "signalName": "RPM",
              "xMin": 1.0, "xMax": 2.0, "isFocused": false, "isCollapsed": false,
              "unknownViewport": "keep" }
          ]
        }
        """)!;

    private static TraceViewerPlottedSeriesKey Key(string sig = "RPM")
        => new(Src, "EngineData", "0x100", sig);

    [Fact]
    public void Parse_Reads_Known_Fields_And_Skips_Legacy_Runtime_Key_With_Warning()
    {
        var legacy = JsonNode.Parse("""
            {"plottedSeries":[{"effectiveKey":"runtime-guid.EngineData|0x100.RPM"}]}
            """)!;

        var parsed = TraceViewerViewportState.Parse(legacy);

        parsed.PlottedSeries.Should().BeEmpty();
        // FluentAssertions 8 的 wildcard 匹配区分大小写；按口径忽略大小写匹配告警码。
        parsed.Warnings.Should().Contain(
            warning => warning.Contains("unrecognized", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Parse_Rejects_Duplicate_Identity_After_First()
    {
        var state = JsonNode.Parse($$"""
            {"plottedSeries":[
              {"persistedSourceId":"{{Src}}","messageName":"EngineData","canIdHex":"0x100","signalName":"RPM"},
              {"persistedSourceId":"{{Src}}","messageName":"EngineData","canIdHex":"0x100","signalName":"RPM"}
            ]}
            """)!;

        var parsed = TraceViewerViewportState.Parse(state);

        parsed.PlottedSeries.Should().ContainSingle();
        parsed.Warnings.Should().Contain(
            warning => warning.Contains("duplicate", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Parse_Reads_Series_And_Same_Key_Viewport_Independently()
    {
        // Ruling P6a：viewports 与 plottedSeries 描述同一 series 的两种信息，
        // 重复 identity 只在各自数组内判定，不能跨数组互相排除。
        var state = JsonNode.Parse($$"""
            {
              "plottedSeries": [
                {"persistedSourceId":"{{Src}}","messageName":"EngineData","canIdHex":"0x100","signalName":"RPM"}
              ],
              "viewports": [
                {"persistedSourceId":"{{Src}}","messageName":"EngineData","canIdHex":"0x100",
                 "signalName":"RPM","xMin":1.0,"xMax":2.0,"isFocused":false,"isCollapsed":false}
              ]
            }
            """)!;

        var parsed = TraceViewerViewportState.Parse(state);

        parsed.PlottedSeries.Should().ContainSingle();
        parsed.Viewports.Should().ContainSingle();
        parsed.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Merge_Updates_Live_And_Preserves_Unknown_Fields()
    {
        var merged = TraceViewerViewportState.Merge(
            Original(),
            [new TraceViewerLiveViewport(Key(), Src, 5.0, 6.0, true, false)],
            new HashSet<string>(), new HashSet<string>());

        var root = merged.AsObject();
        root["futureField"]!.GetValue<string>().Should().Be("keep");
        var series = root["plottedSeries"]!.AsArray().Single()!.AsObject();
        series["unknownSeries"]!.GetValue<int>().Should().Be(7);
        var viewport = root["viewports"]!.AsArray().Single()!.AsObject();
        viewport["unknownViewport"]!.GetValue<string>().Should().Be("keep");
        viewport["xMin"]!.GetValue<double>().Should().Be(5.0);
        viewport["isFocused"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public void Merge_Deletes_Only_UserRemoved_Applied_Item()
    {
        var merged = TraceViewerViewportState.Merge(
            Original(), [],
            new HashSet<string>(),
            new HashSet<string> { Key().StableKey });

        var root = merged.AsObject();
        root["plottedSeries"]!.AsArray().Should().BeEmpty();
        root["viewports"]!.AsArray().Should().BeEmpty();
        root["futureField"]!.GetValue<string>().Should().Be("keep");
    }

    [Fact]
    public void Merge_Keeps_Unresolved_Item_And_Never_Writes_Runtime_Id()
    {
        var unresolved = new HashSet<string> { Src };
        var liveWithNullPersisted = new TraceViewerLiveViewport(
            Key(), null, 9.0, 10.0, false, false);

        var merged = TraceViewerViewportState.Merge(
            Original(), [liveWithNullPersisted], unresolved, new HashSet<string>());

        var viewport = merged["viewports"]!.AsArray().Single()!.AsObject();
        viewport["persistedSourceId"]!.GetValue<string>().Should().Be(Src);
        viewport["xMin"]!.GetValue<double>().Should().Be(1.0,
            "无法解析 persisted id 时保留原文，不得写 runtime GUID 或新轴");
        merged.ToJsonString().Should().NotContain("runtime-");
    }

    [Fact]
    public void Merge_Adds_Viewport_For_Series_Without_Original_Viewport()
    {
        // Ruling P6b：原 state 只有 plottedSeries 时，live 命中了 series 也必须补写
        // viewport 条目；判断已匹配必须用 viewport 自己的集合，不能用 series 的。
        var original = JsonNode.Parse($$"""
            {
              "plottedSeries": [
                {"persistedSourceId":"{{Src}}","messageName":"EngineData","canIdHex":"0x100","signalName":"RPM"}
              ]
            }
            """)!;

        var merged = TraceViewerViewportState.Merge(
            original,
            [new TraceViewerLiveViewport(Key(), Src, 5.0, 6.0, true, false)],
            new HashSet<string>(), new HashSet<string>());

        var root = merged.AsObject();
        root["plottedSeries"]!.AsArray().Should().ContainSingle();
        var viewport = root["viewports"]!.AsArray().Single()!.AsObject();
        viewport["persistedSourceId"]!.GetValue<string>().Should().Be(Src);
        viewport["signalName"]!.GetValue<string>().Should().Be("RPM");
        viewport["xMin"]!.GetValue<double>().Should().Be(5.0);
        viewport["xMax"]!.GetValue<double>().Should().Be(6.0);
        viewport["isFocused"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public void Remap_Rewrites_Both_Arrays_And_Preserves_Unknown_Fields()
    {
        var remapped = TraceViewerViewportState.Remap(
            Original(), new Dictionary<string, string> { [Src] = "src:new" });

        var root = remapped.AsObject();
        root["futureField"]!.GetValue<string>().Should().Be("keep");
        root["plottedSeries"]!.AsArray().Single()!["persistedSourceId"]!
            .GetValue<string>().Should().Be("src:new");
        root["viewports"]!.AsArray().Single()!["unknownViewport"]!
            .GetValue<string>().Should().Be("keep");
    }

    [Fact]
    public void Parse_Keeps_Same_Signal_On_Different_Channels_As_Distinct_Identities()
    {
        var state = JsonNode.Parse($$"""
            {"plottedSeries":[
              {"persistedSourceId":"{{Src}}","messageName":"EngineData","canIdHex":"0x100","signalName":"RPM","channel":81},
              {"persistedSourceId":"{{Src}}","messageName":"EngineData","canIdHex":"0x100","signalName":"RPM","channel":82}
            ]}
            """)!;

        var parsed = TraceViewerViewportState.Parse(state);

        parsed.PlottedSeries.Should().HaveCount(2);
        parsed.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void Parse_Distinguishes_Channel_Zero_From_Missing_Channel()
    {
        var state = JsonNode.Parse($$"""
            {"plottedSeries":[
              {"persistedSourceId":"{{Src}}","messageName":"EngineData","canIdHex":"0x100","signalName":"RPM","channel":0},
              {"persistedSourceId":"{{Src}}","messageName":"EngineData","canIdHex":"0x100","signalName":"RPM"}
            ]}
            """)!;

        var parsed = TraceViewerViewportState.Parse(state);

        parsed.PlottedSeries.Should().HaveCount(2);
        parsed.Warnings.Should().BeEmpty();
    }
}
