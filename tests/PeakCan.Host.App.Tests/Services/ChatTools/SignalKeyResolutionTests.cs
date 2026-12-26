using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.App.ViewModels;
using PeakCan.HIL.Core.Dbc;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.ChatTools;

/// <summary>
/// 工具层信号键的报文消歧：标准 0x100 与扩展 0x80000100 同数值 ID、同名信号。
/// 键可带 IDE 位（合并 32 位 ID），或用 message_names 指定报文名。
/// </summary>
public class SignalKeyResolverTests
{
    [Fact]
    public void Resolve_Merged_Key_Selects_Extended_Message()
    {
        var dbc = ChatToolTestDbc.BuildDualFormatDbc();

        var ok = SignalKeyResolver.TryResolve(
            dbc, new SignalKeyRef("0x80000100.Foo", null),
            out var msg, out var sig, out var sourceId, out var error);

        ok.Should().BeTrue(error);
        msg!.Name.Should().Be("ExtMsg");
        sig!.Name.Should().Be("Foo");
        sourceId.Should().BeNull();
    }

    [Fact]
    public void Resolve_Bare_Key_On_Dual_Format_Is_Ambiguous()
    {
        var dbc = ChatToolTestDbc.BuildDualFormatDbc();

        var ok = SignalKeyResolver.TryResolve(
            dbc, new SignalKeyRef("0x100.Foo", null),
            out _, out _, out _, out var error);

        ok.Should().BeFalse();
        error.Should().Contain("ambiguous").And.Contain("StdMsg").And.Contain("ExtMsg");
    }

    [Fact]
    public void Resolve_With_Message_Name_Selects_Extended()
    {
        var dbc = ChatToolTestDbc.BuildDualFormatDbc();

        var ok = SignalKeyResolver.TryResolve(
            dbc, new SignalKeyRef("0x100.Foo", "ExtMsg"),
            out var msg, out _, out _, out var error);

        ok.Should().BeTrue(error);
        msg!.Name.Should().Be("ExtMsg");
    }

    [Fact]
    public void Resolve_Parses_Source_Pin_From_Key()
    {
        var dbc = ChatToolTestDbc.BuildDualFormatDbc();

        var ok = SignalKeyResolver.TryResolve(
            dbc, new SignalKeyRef("0x80000100.Foo.src-1", null),
            out _, out _, out var sourceId, out var error);

        ok.Should().BeTrue(error);
        sourceId.Should().Be("src-1");
    }

    [Fact]
    public void Resolve_Single_Message_Dbc_Needs_No_Disambiguation()
    {
        var dbc = ChatToolTestDbc.BuildBmsStatusDbc();

        var ok = SignalKeyResolver.TryResolve(
            dbc, new SignalKeyRef("0x182.BatteryVoltage", null),
            out var msg, out _, out _, out var error);

        ok.Should().BeTrue(error);
        msg!.Name.Should().Be("BMS_Status");
    }

    [Fact]
    public void Resolve_Unknown_Signal_Reports_Not_Found()
    {
        var dbc = ChatToolTestDbc.BuildDualFormatDbc();

        var ok = SignalKeyResolver.TryResolve(
            dbc, new SignalKeyRef("0x100.Nope", null),
            out _, out _, out _, out var error);

        ok.Should().BeFalse();
        error.Should().Be("signal not found");
    }

    [Fact]
    public void Format_Helpers_Keep_And_Strip_Ide_Bit()
    {
        SignalKeyResolver.FormatId(0x80000100u).Should().Be("0x80000100");
        SignalKeyResolver.FormatBareId(0x80000100u).Should().Be("0x100");
        SignalKeyResolver.FormatId(0x182u).Should().Be("0x182");
        SignalKeyResolver.FormatBareId(0x182u).Should().Be("0x182");
        // 与 UI 行键（FormatCanIdHex 的 X3）同格式：0x10 → "0x010"。
        SignalKeyResolver.FormatBareId(0x10u).Should().Be("0x010");
    }

    [Fact]
    public void FindMessageForRow_Resolves_Format_From_Dbc()
    {
        var dbc = ChatToolTestDbc.BuildDualFormatDbc();

        SignalKeyResolver.FindMessageForRow(dbc, "0x100", "ExtMsg")!.Id.Should().Be(0x80000100u);
        SignalKeyResolver.FindMessageForRow(dbc, "0x100", "StdMsg")!.Id.Should().Be(0x100u);
        SignalKeyResolver.FindMessageForRow(dbc, "0x100", "Missing").Should().BeNull();
        SignalKeyResolver.FindMessageForRow(null, "0x100", "ExtMsg").Should().BeNull();
    }
}

/// <summary>监视列表行的键匹配（工具删除/改别名的底盘）。</summary>
public class WatchRowMatcherTests
{
    private static WatchedSignalRow Row(string canIdHex, string messageName, string signalName = "Foo",
        string? sourceId = null)
        => new(canIdHex, messageName, signalName, "", sourceId);

    [Fact]
    public void Bare_Key_With_Two_Formats_Is_Ambiguous()
    {
        var dbc = ChatToolTestDbc.BuildDualFormatDbc();
        var rows = new List<WatchedSignalRow>
        {
            Row("0x100", "StdMsg"),
            Row("0x100", "ExtMsg"),
        };

        var match = WatchRowMatcher.Find(rows, "0x100.Foo", null, dbc);

        match.Row.Should().BeNull();
        match.IsAmbiguous.Should().BeTrue();
        var expected = new[] { "StdMsg", "ExtMsg" };
        match.AmbiguousCandidates.Should().BeEquivalentTo(expected);
    }

    [Fact]
    public void Merged_Key_Selects_Extended_Row_Only()
    {
        var dbc = ChatToolTestDbc.BuildDualFormatDbc();
        var std = Row("0x100", "StdMsg");
        var ext = Row("0x100", "ExtMsg");
        var rows = new List<WatchedSignalRow> { std, ext };

        var match = WatchRowMatcher.Find(rows, "0x80000100.Foo", null, dbc);

        match.Row.Should().BeSameAs(ext);
        match.IsAmbiguous.Should().BeFalse();
    }

    [Fact]
    public void Message_Name_Selects_Among_Ambiguous_Rows()
    {
        var dbc = ChatToolTestDbc.BuildDualFormatDbc();
        var std = Row("0x100", "StdMsg");
        var ext = Row("0x100", "ExtMsg");
        var rows = new List<WatchedSignalRow> { std, ext };

        WatchRowMatcher.Find(rows, "0x100.Foo", "ExtMsg", dbc).Row.Should().BeSameAs(ext);
        WatchRowMatcher.Find(rows, "0x100.Foo", "StdMsg", dbc).Row.Should().BeSameAs(std);
    }

    [Fact]
    public void Source_Pin_Must_Match_Exactly()
    {
        var dbc = ChatToolTestDbc.BuildDualFormatDbc();
        var pinned = Row("0x100", "ExtMsg", sourceId: "src-1");
        var rows = new List<WatchedSignalRow> { pinned };

        WatchRowMatcher.Find(rows, "0x100.Foo", null, dbc).Row.Should().BeNull(
            "无 source 后缀的键表示跨源行，不能命中固定到某个源的行");
        WatchRowMatcher.Find(rows, "0x100.Foo.src-1", null, dbc).Row.Should().BeSameAs(pinned);
    }

    [Fact]
    public void Placeholder_Is_Ignored()
    {
        var placeholder = new WatchedSignalRow("0x100", "StdMsg", "Foo", "", null, true, 0, double.NaN, true);

        WatchRowMatcher.Find(new List<WatchedSignalRow> { placeholder }, "0x100.Foo", null, null)
            .Row.Should().BeNull();
    }

    [Fact]
    public void Merged_Key_Without_Dbc_Needs_Explicit_Message_Name()
    {
        // DBC 不在时无法核实行到底是标准还是扩展报文：带 IDE 位的键必须配
        // 显式报文名（精确命中该行）才放行，避免改到同名但格式不符的行。
        var row = Row("0x100", "ExtMsg");
        var rows = new List<WatchedSignalRow> { row };

        WatchRowMatcher.Find(rows, "0x80000100.Foo", null, null).Row.Should().BeNull();
        WatchRowMatcher.Find(rows, "0x80000100.Foo", "ExtMsg", null).Row.Should().BeSameAs(row);
    }

    [Fact]
    public void Hex_Comparison_Is_Case_Insensitive()
    {
        var row = Row("0x1826F456", "Msg", "Sig");

        WatchRowMatcher.Find(new List<WatchedSignalRow> { row }, "0x1826f456.Sig", null, null)
            .Row.Should().BeSameAs(row);
    }
}

/// <summary>set_signal_alias 的双格式消歧。</summary>
public class SetSignalAliasDualFormatTests
{
    private static readonly string[] TwoChannelCandidates =
        { "BMS_Status (ch81)", "BMS_Status (ch82)" };

    [Fact]
    public async Task Ambiguous_Key_Sets_Nothing_And_Reports_Candidates()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildDualFormatDbc() };
        ctx.WatchedSignals.Add(new("0x100", "StdMsg", "Foo", "", null));
        ctx.WatchedSignals.Add(new("0x100", "ExtMsg", "Foo", "", null));
        var tool = new SetSignalAliasTool(ctx, NullLogger<SetSignalAliasTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_key":"0x100.Foo","alias":"母线电压"}""", CancellationToken.None);
        var json = JsonNode.Parse(result)!.AsObject();

        json["status"]!.GetValue<string>().Should().Be("ambiguous");
        var expectedCandidates = new[] { "StdMsg", "ExtMsg" };
        json["candidates"]!.AsArray().Select(n => n!.GetValue<string>())
            .Should().BeEquivalentTo(expectedCandidates);
        ctx.WatchedSignals.Should().OnlyContain(r => r.Alias == null);
    }

    [Fact]
    public async Task Message_Name_Sets_Alias_On_The_Right_Row()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildDualFormatDbc() };
        ctx.WatchedSignals.Add(new("0x100", "StdMsg", "Foo", "", null));
        ctx.WatchedSignals.Add(new("0x100", "ExtMsg", "Foo", "", null));
        var tool = new SetSignalAliasTool(ctx, NullLogger<SetSignalAliasTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_key":"0x100.Foo","alias":"母线电压","message_name":"ExtMsg"}""",
            CancellationToken.None);

        JsonNode.Parse(result)!["status"]!.GetValue<string>().Should().Be("applied");
        ctx.WatchedSignals.Single(r => r.MessageName == "ExtMsg").Alias.Should().Be("母线电压");
        ctx.WatchedSignals.Single(r => r.MessageName == "StdMsg").Alias.Should().BeNull();
    }

    [Fact]
    public async Task Channel_Pin_Sets_Alias_On_Selected_Channel_Row()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildBmsStatusDbc() };
        var row51 = new WatchedSignalRow(
            "0x182", "BMS_Status", "BmsFaultState", "", null,
            channelId: new PeakCan.HIL.Core.ChannelId(0x51));
        var row52 = new WatchedSignalRow(
            "0x182", "BMS_Status", "BmsFaultState", "", null,
            channelId: new PeakCan.HIL.Core.ChannelId(0x52));
        ctx.WatchedSignals.Add(row51);
        ctx.WatchedSignals.Add(row52);
        var tool = new SetSignalAliasTool(ctx, NullLogger<SetSignalAliasTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_key":"0x182.BmsFaultState","alias":"母线故障","channel":82}""",
            CancellationToken.None);

        JsonNode.Parse(result)!["status"]!.GetValue<string>().Should().Be("applied");
        row52.Alias.Should().Be("母线故障");
        row51.Alias.Should().BeNull();
    }

    [Fact]
    public async Task Ambiguous_Same_Message_Rows_Report_Channel_Candidates()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildBmsStatusDbc() };
        ctx.WatchedSignals.Add(new WatchedSignalRow(
            "0x182", "BMS_Status", "BmsFaultState", "", null,
            channelId: new PeakCan.HIL.Core.ChannelId(0x51)));
        ctx.WatchedSignals.Add(new WatchedSignalRow(
            "0x182", "BMS_Status", "BmsFaultState", "", null,
            channelId: new PeakCan.HIL.Core.ChannelId(0x52)));
        var tool = new SetSignalAliasTool(ctx, NullLogger<SetSignalAliasTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_key":"0x182.BmsFaultState","alias":"x"}""", CancellationToken.None);

        var json = JsonNode.Parse(result)!.AsObject();
        json["status"]!.GetValue<string>().Should().Be("ambiguous");
        json["candidates"]!.AsArray().Select(n => n!.GetValue<string>())
            .Should().BeEquivalentTo(TwoChannelCandidates);
        json["hint"]!.GetValue<string>().Should().Contain("channel");
    }
}

/// <summary>DBC 检索类工具回传格式信息，供后续调用复用。</summary>
public class DbcToolFormatInfoTests
{
    [Fact]
    public async Task SearchSignals_Emits_Merged_Signal_Key_For_Extended()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildDualFormatDbc() };
        var tool = new SearchSignalsTool(ctx, NullLogger<SearchSignalsTool>.Instance);

        var result = await tool.ExecuteAsync("""{"terms":["Foo"]}""", CancellationToken.None);
        var results = JsonNode.Parse(result)!["results"]!.AsArray();

        var keys = results.Select(r => r!["signal_key"]!.GetValue<string>()).ToList();
        keys.Should().Contain("0x100.Foo");
        keys.Should().Contain("0x80000100.Foo");
        // can_id 仍显示裸 ID（与 UI 一致）。
        results.Select(r => r!["can_id"]!.GetValue<string>())
            .Should().OnlyContain(id => id == "0x100");
    }

    [Fact]
    public async Task GetDbcMessage_Reports_Is_Extended()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildDualFormatDbc() };
        var tool = new GetDbcMessageTool(ctx, NullLogger<GetDbcMessageTool>.Instance);

        var std = JsonNode.Parse(await tool.ExecuteAsync(
            """{"can_id_nhex":"0x100"}""", CancellationToken.None))!;
        var ext = JsonNode.Parse(await tool.ExecuteAsync(
            """{"can_id_nhex":"0x80000100"}""", CancellationToken.None))!;

        std["name"]!.GetValue<string>().Should().Be("StdMsg");
        std["is_extended"]!.GetValue<bool>().Should().BeFalse();
        ext["name"]!.GetValue<string>().Should().Be("ExtMsg");
        ext["is_extended"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task FindRelatedSignals_Reports_Merged_Id()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildDualFormatDbc() };
        var tool = new FindRelatedSignalsTool(ctx, NullLogger<FindRelatedSignalsTool>.Instance);

        var json = JsonNode.Parse(await tool.ExecuteAsync(
            """{"target":"0x80000100"}""", CancellationToken.None))!;

        json["name"]!.GetValue<string>().Should().Be("ExtMsg");
        json["merged_id"]!.GetValue<string>().Should().Be("0x80000100");
        json["is_extended"]!.GetValue<bool>().Should().BeTrue();
    }
}

/// <summary>get_signal_overview 解析链路接受合并 ID / message_names。</summary>
public class SignalOverviewResolutionTests
{
    [Fact]
    public void TryResolveSignal_Accepts_Merged_Key()
    {
        var dbc = ChatToolTestDbc.BuildDualFormatDbc();

        var ok = GetSignalOverviewTool.TryResolveSignal(
            dbc, new SignalKeyRef("0x80000100.Foo", null),
            out var msg, out var sig, out var canId, out var error);

        ok.Should().BeTrue(error);
        msg!.Name.Should().Be("ExtMsg");
        sig!.Name.Should().Be("Foo");
        canId.Should().Be(0x80000100u);
    }

    [Fact]
    public void TryResolveSignal_Uses_Parallel_Message_Names()
    {
        var dbc = ChatToolTestDbc.BuildDualFormatDbc();
        var args = JsonNode.Parse(
            """{"signal_keys":["0x100.Foo"],"message_names":["ExtMsg"]}""")!.AsObject();
        var refs = GetSignalOverviewTool.ParseSignalRefs(args);

        refs.Should().ContainSingle();
        refs[0].MessageName.Should().Be("ExtMsg");

        GetSignalOverviewTool.TryResolveSignal(
            dbc, refs[0], out var msg, out _, out _, out var error)
            .Should().BeTrue(error);
        msg!.Name.Should().Be("ExtMsg");
    }

    [Fact]
    public void ParseSignalRefs_Treats_Null_And_Missing_Entries_As_No_Name()
    {
        var args = JsonNode.Parse(
            """{"signal_keys":["0x100.Foo","0x101.Bar"],"message_names":[null]}""")!.AsObject();

        var refs = GetSignalOverviewTool.ParseSignalRefs(args);

        refs.Should().HaveCount(2);
        refs[0].MessageName.Should().BeNull();
        refs[1].MessageName.Should().BeNull();
    }
}

/// <summary>
/// 工具 schema 形状守护：消歧参数必须声明在 properties 内。
/// 曾把 message_names 写到 properties 闭合之后的根节点，模型看不到该参数，
/// 而 existing 测试只构造实例、不解析 schema，导致错位无人发现。
/// </summary>
public class ChatToolSchemaShapeTests
{
    private static readonly string[] RootKeys =
        { "type", "properties", "required", "additionalProperties" };

    private static readonly string[] ArrayKeyTools =
    {
        "propose_to_watch_list",
        "remove_from_watch_list",
        "get_signal_overview",
        "search_signal_trace",
        "analyze_timing_sequence",
    };

    private static ChatToolBase[] CreateTools(FakeChatToolContext ctx)
    {
        return new ChatToolBase[]
        {
            new ProposeToWatchListTool(ctx, NullLogger<ProposeToWatchListTool>.Instance),
            new RemoveFromWatchListTool(ctx, NullLogger<RemoveFromWatchListTool>.Instance),
            new GetSignalOverviewTool(ctx, NullLogger<GetSignalOverviewTool>.Instance),
            new SearchSignalTraceTool(ctx, NullLogger<SearchSignalTraceTool>.Instance),
            new AnalyzeTimingSequenceTool(ctx, NullLogger<AnalyzeTimingSequenceTool>.Instance),
            new SetSignalAliasTool(ctx, NullLogger<SetSignalAliasTool>.Instance),
        };
    }

    [Fact]
    public void Disambiguation_Parameters_Are_Inside_Properties()
    {
        foreach (var tool in CreateTools(new FakeChatToolContext()))
        {
            var schema = tool.Definition.Parameters.AsObject();
            schema.Select(kv => kv.Key).Should().BeSubsetOf(RootKeys,
                $"{tool.Name}: 参数只能声明在 properties 内，根级额外字段模型看不到");

            var props = schema["properties"]!.AsObject();
            if (ArrayKeyTools.Contains(tool.Name))
                props.ContainsKey("message_names").Should().BeTrue(
                    $"{tool.Name} 需要报文名平行数组");
            if (tool.Name == "set_signal_alias")
                props.ContainsKey("message_name").Should().BeTrue(
                    "set_signal_alias 需要报文名标量");
        }
    }
}

public class ParseSignalRefsAlignmentTests
{
    [Fact]
    public void Empty_Key_Does_Not_Shift_Message_Names()
    {
        var args = JsonNode.Parse(
            """{"signal_keys":["","0x100.Foo"],"message_names":["StdMsg","ExtMsg"]}""")!.AsObject();

        var refs = GetSignalOverviewTool.ParseSignalRefs(args);

        refs.Should().ContainSingle();
        refs[0].Key.Should().Be("0x100.Foo");
        refs[0].MessageName.Should().Be("ExtMsg",
            "message_names 按原始下标对齐，空键被跳过时不能压缩索引");
    }
}
