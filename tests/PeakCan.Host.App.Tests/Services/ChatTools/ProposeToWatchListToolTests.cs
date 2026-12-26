using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.HIL.Core;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.Tests.Services.ChatTools;

public class ProposeToWatchListToolTests
{
    // MEDIUM-1/2 regression: after adding rows the tool MUST call
    // RefreshAtAnchor + RefreshAtAnchorBlue with the CURRENT anchor
    // timestamps (idempotent), so the same round's get_anchor_info reads
    // the new rows' values.
    [Fact]
    public async Task Adds_Rows_And_Refreshes_With_Current_Anchor()
    {
        var ctx = new FakeChatToolContext
        {
            CurrentDbc = ChatToolTestDbc.BuildBmsStatusDbc(),
            AnchorTimestampSeconds = 12.0,
            BlueAnchorTimestampSeconds = 14.0,
        };
        var tool = new ProposeToWatchListTool(ctx, NullLogger<ProposeToWatchListTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x182.BatteryVoltage","0x182.BmsStatus"]}""",
            CancellationToken.None);

        var json = JsonNode.Parse(result)!.AsObject();
        json["added_count"]!.GetValue<int>().Should().Be(2);
        json["skipped"]!.AsArray().Should().BeEmpty();

        ctx.AddedRows.Should().HaveCount(2);
        ctx.AddedRows[0].SignalName.Should().Be("BatteryVoltage");
        ctx.AddedRows[1].SignalName.Should().Be("BmsStatus");
        // Current anchor timestamps passed to refresh (idempotent re-decode)
        ctx.RefreshAtAnchorCalls.Should().ContainSingle().Which.Should().Be(12.0);
        ctx.RefreshAtAnchorBlueCalls.Should().ContainSingle().Which.Should().Be(14.0);
    }

    [Fact]
    public async Task No_Refresh_When_No_Anchor_Set()
    {
        var ctx = new FakeChatToolContext
        {
            CurrentDbc = ChatToolTestDbc.BuildBmsStatusDbc(),
            // both anchors NaN
        };
        var tool = new ProposeToWatchListTool(ctx, NullLogger<ProposeToWatchListTool>.Instance);

        await tool.ExecuteAsync("""{"signal_keys":["0x182.BatteryVoltage"]}""", CancellationToken.None);

        ctx.AddedRows.Should().HaveCount(1);
        ctx.RefreshAtAnchorCalls.Should().BeEmpty();
        ctx.RefreshAtAnchorBlueCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task Skips_Already_Watched()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildBmsStatusDbc() };
        ctx.WatchedSignals.Add(new("0x182", "BMS_Status", "BmsFaultState", "", null, isExtended: false));
        var tool = new ProposeToWatchListTool(ctx, NullLogger<ProposeToWatchListTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x182.BmsFaultState","0x182.BatteryVoltage"]}""",
            CancellationToken.None);

        var json = JsonNode.Parse(result)!.AsObject();
        json["added_count"]!.GetValue<int>().Should().Be(1);
        var skipped = json["skipped"]!.AsArray();
        skipped.Should().HaveCount(1);
        skipped[0]!["reason"]!.GetValue<string>().Should().Be("already in watch list");
    }

    [Fact]
    public async Task Skips_Unknown_Signal()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildBmsStatusDbc() };
        var tool = new ProposeToWatchListTool(ctx, NullLogger<ProposeToWatchListTool>.Instance);

        var result = await tool.ExecuteAsync("""{"signal_keys":["0x182.Nope"]}""", CancellationToken.None);

        var json = JsonNode.Parse(result)!.AsObject();
        json["added_count"]!.GetValue<int>().Should().Be(0);
        json["skipped"]!.AsArray()[0]!["reason"]!.GetValue<string>().Should().Contain("signal not found");
    }

    [Fact]
    public async Task Returns_Error_When_No_Dbc()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = null };
        var tool = new ProposeToWatchListTool(ctx, NullLogger<ProposeToWatchListTool>.Instance);

        var result = await tool.ExecuteAsync("""{"signal_keys":["0x182.BmsFaultState"]}""", CancellationToken.None);
        JsonNode.Parse(result)!["error"]!.GetValue<string>().Should().Be("no DBC loaded");
    }
}

// === 2026-11-27：标准/扩展同数值 ID 的工具层消歧 ===

public class ProposeToWatchListDualFormatTests
{
    [Fact]
    public async Task Ambiguous_Bare_Key_Is_Skipped_Instead_Of_Silently_Picking_Standard()
    {
        // DBC 同时有标准 0x100 StdMsg 与扩展 0x80000100 ExtMsg（同名信号 Foo）。
        // 裸键 0x100.Foo 无法唯一确定报文，旧实现静默取标准帧。
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildDualFormatDbc() };
        var tool = new ProposeToWatchListTool(ctx, NullLogger<ProposeToWatchListTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x100.Foo"]}""", CancellationToken.None);

        var json = JsonNode.Parse(result)!.AsObject();
        json["added_count"]!.GetValue<int>().Should().Be(0);
        json["skipped"]!.AsArray()[0]!["reason"]!.GetValue<string>()
            .Should().Contain("ambiguous").And.Contain("StdMsg").And.Contain("ExtMsg");
        ctx.AddedRows.Should().BeEmpty();
    }

    [Fact]
    public async Task Merged_Key_Adds_Extended_Row_With_Bare_CanIdHex()
    {
        // 工具对外的扩展键带 IDE 位（0x80000100）；行内的 CanIdHex 仍与选择器
        // /UI 一致用裸 ID（0x100），格式由 MessageName 承载。
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildDualFormatDbc() };
        var tool = new ProposeToWatchListTool(ctx, NullLogger<ProposeToWatchListTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x80000100.Foo"]}""", CancellationToken.None);

        var json = JsonNode.Parse(result)!.AsObject();
        json["added_count"]!.GetValue<int>().Should().Be(1);
        var row = ctx.AddedRows.Should().ContainSingle().Subject;
        row.MessageName.Should().Be("ExtMsg");
        row.CanIdHex.Should().Be("0x100");
    }

    [Fact]
    public async Task Message_Name_Selects_Extended_Row()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildDualFormatDbc() };
        var tool = new ProposeToWatchListTool(ctx, NullLogger<ProposeToWatchListTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x100.Foo"],"message_names":["ExtMsg"]}""", CancellationToken.None);

        JsonNode.Parse(result)!["added_count"]!.GetValue<int>().Should().Be(1);
        ctx.AddedRows.Should().ContainSingle().Which.MessageName.Should().Be("ExtMsg");
    }

    [Fact]
    public async Task Other_Format_Already_Watched_Does_Not_Block_Add()
    {
        // 同一数值 ID 的另一格式已在监视列表：不算重复。
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildDualFormatDbc() };
        ctx.WatchedSignals.Add(new("0x100", "StdMsg", "Foo", "", null));
        var tool = new ProposeToWatchListTool(ctx, NullLogger<ProposeToWatchListTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x100.Foo"],"message_names":["ExtMsg"]}""", CancellationToken.None);

        JsonNode.Parse(result)!["added_count"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public async Task Same_Format_Already_Watched_Is_Still_Duplicate()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildDualFormatDbc() };
        ctx.WatchedSignals.Add(new("0x100", "ExtMsg", "Foo", "", null, isExtended: true));
        var tool = new ProposeToWatchListTool(ctx, NullLogger<ProposeToWatchListTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x100.Foo"],"message_names":["ExtMsg"]}""", CancellationToken.None);

        var json = JsonNode.Parse(result)!.AsObject();
        json["added_count"]!.GetValue<int>().Should().Be(0);
        json["skipped"]!.AsArray()[0]!["reason"]!.GetValue<string>().Should().Be("already in watch list");
    }

    [Fact]
    public async Task Splits_MultiChannel_Signal_Into_PerChannel_Rows()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildBmsStatusDbc() };
        ctx.TraceInfoValue = new TraceInfo(2, 1, true, null, 0, null,
            new[] { new TraceSourceInfo("src1", "Test", "test.asc", 2, null) });
        ctx.LoadedSourceIds.Add("src1");
        ctx.FramesBySource["src1"] = new List<ReplayFrame>
        {
            new(1.0, 0x182, 8, new byte[8], FrameFlags.None, Channel: 0x51),
            new(2.0, 0x182, 8, new byte[8], FrameFlags.None, Channel: 0x52),
        };
        var tool = new ProposeToWatchListTool(ctx, NullLogger<ProposeToWatchListTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x182.BmsFaultState"]}""", CancellationToken.None);

        JsonNode.Parse(result)!["added_count"]!.GetValue<int>().Should().Be(2);
        ctx.AddedRows.Should().HaveCount(2);
        ctx.AddedRows.Select(r => r.Channel).Should().BeEquivalentTo(
            new ChannelId?[] { new ChannelId(0x51), new ChannelId(0x52) });
    }
}

public class ProposeToWatchListDedupeTests
{
    [Fact]
    public async Task Duplicate_Key_Within_One_Call_Adds_Once()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildBmsStatusDbc() };
        var tool = new ProposeToWatchListTool(ctx, NullLogger<ProposeToWatchListTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x182.BatteryVoltage","0x182.BatteryVoltage"]}""",
            CancellationToken.None);

        var json = JsonNode.Parse(result)!.AsObject();
        json["added_count"]!.GetValue<int>().Should().Be(1);
        json["skipped"]!.AsArray()[0]!["reason"]!.GetValue<string>().Should().Be("already in watch list");
        ctx.AddedRows.Should().ContainSingle();
    }

    [Fact]
    public async Task Duplicate_Via_Merged_And_Bare_Key_Adds_Once()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildDualFormatDbc() };
        var tool = new ProposeToWatchListTool(ctx, NullLogger<ProposeToWatchListTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x100.Foo","0x80000100.Foo"],"message_names":["ExtMsg","ExtMsg"]}""",
            CancellationToken.None);

        JsonNode.Parse(result)!["added_count"]!.GetValue<int>().Should().Be(1);
        ctx.AddedRows.Should().ContainSingle().Which.MessageName.Should().Be("ExtMsg");
    }

    [Fact]
    public async Task Added_Row_Carries_Resolved_Message_Format()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildDualFormatDbc() };
        var tool = new ProposeToWatchListTool(ctx, NullLogger<ProposeToWatchListTool>.Instance);

        await tool.ExecuteAsync("""{"signal_keys":["0x80000100.Foo"]}""", CancellationToken.None);

        ctx.AddedRows.Should().ContainSingle();
        ctx.AddedRows[0].MessageName.Should().Be("ExtMsg");
        ctx.AddedRows[0].IsExtended.Should().BeTrue("工具创建的监视行也必须带帧格式身份");
    }

    [Fact]
    public async Task Padded_CanIdHex_Row_Is_Recognized_As_Duplicate()
    {
        // UI 路径（FormatCanIdHex 的 X3）把报文 0x10 写成 "0x010"；
        // 工具键写 "0x10.Foo"。判重必须按数值比，否则会加出重复行。
        var doc = PeakCan.HIL.Core.Dbc.DbcParser.Parse("""
VERSION ""
BO_ 16 LowMsg: 8 ECU
 SG_ Foo : 0|8@1+ (1,0) [0|255] "" ECU
""").Value!;
        var ctx = new FakeChatToolContext { CurrentDbc = doc };
        ctx.WatchedSignals.Add(new("0x010", "LowMsg", "Foo", "", null, isExtended: false));
        var tool = new ProposeToWatchListTool(ctx, NullLogger<ProposeToWatchListTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x10.Foo"]}""", CancellationToken.None);

        var json = JsonNode.Parse(result)!.AsObject();
        json["added_count"]!.GetValue<int>().Should().Be(0);
        json["skipped"]!.AsArray()[0]!["reason"]!.GetValue<string>().Should().Be("already in watch list");
    }
}
