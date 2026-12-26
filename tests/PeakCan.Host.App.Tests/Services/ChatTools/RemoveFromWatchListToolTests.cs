using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.HIL.Core;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.ChatTools;

public class RemoveFromWatchListToolTests
{
    [Fact]
    public async Task Removes_Existing_Signal()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildBmsStatusDbc() };
        ctx.WatchedSignals.Add(new("0x182", "BMS_Status", "BatteryVoltage", "V", null));
        var tool = new RemoveFromWatchListTool(ctx, NullLogger<RemoveFromWatchListTool>.Instance);
        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x182.BatteryVoltage"]}""", CancellationToken.None);
        var json = JsonNode.Parse(result)!.AsObject();
        json["removed_count"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public async Task Returns_Not_Found_For_Missing_Signal()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildBmsStatusDbc() };
        var tool = new RemoveFromWatchListTool(ctx, NullLogger<RemoveFromWatchListTool>.Instance);
        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x182.Nonexistent"]}""", CancellationToken.None);
        var json = JsonNode.Parse(result)!.AsObject();
        json["removed_count"]!.GetValue<int>().Should().Be(0);
        json["not_found"]!.AsArray().Should().HaveCount(1);
    }

    [Fact]
    public async Task Returns_Error_When_No_Dbc()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = null };
        var tool = new RemoveFromWatchListTool(ctx, NullLogger<RemoveFromWatchListTool>.Instance);
        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x182.BatteryVoltage"]}""", CancellationToken.None);
        JsonNode.Parse(result)!["error"]!.GetValue<string>().Should().Be("no DBC loaded");
    }
}
// === 2026-11-27：标准/扩展同数值 ID 的消歧 ===

public class RemoveFromWatchListDualFormatTests
{
    [Fact]
    public async Task Ambiguous_Bare_Key_Removes_Nothing_And_Reports_Candidates()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildDualFormatDbc() };
        ctx.WatchedSignals.Add(new("0x100", "StdMsg", "Foo", "", null));
        ctx.WatchedSignals.Add(new("0x100", "ExtMsg", "Foo", "", null));
        var tool = new RemoveFromWatchListTool(ctx, NullLogger<RemoveFromWatchListTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x100.Foo"]}""", CancellationToken.None);

        var json = JsonNode.Parse(result)!.AsObject();
        json["removed_count"]!.GetValue<int>().Should().Be(0);
        var ambiguous = json["ambiguous"]!.AsArray();
        ambiguous.Should().HaveCount(1);
        var expectedCandidates = new[] { "StdMsg", "ExtMsg" };
        ambiguous[0]!["candidates"]!.AsArray()
            .Select(n => n!.GetValue<string>())
            .Should().BeEquivalentTo(expectedCandidates);
        ctx.WatchedSignals.Should().HaveCount(2);
    }

    [Fact]
    public async Task Message_Name_Removes_Only_The_Extended_Row()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildDualFormatDbc() };
        ctx.WatchedSignals.Add(new("0x100", "StdMsg", "Foo", "", null));
        ctx.WatchedSignals.Add(new("0x100", "ExtMsg", "Foo", "", null));
        var tool = new RemoveFromWatchListTool(ctx, NullLogger<RemoveFromWatchListTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x100.Foo"],"message_names":["ExtMsg"]}""", CancellationToken.None);

        JsonNode.Parse(result)!["removed_count"]!.GetValue<int>().Should().Be(1);
        ctx.WatchedSignals.Should().ContainSingle().Which.MessageName.Should().Be("StdMsg");
    }

    [Fact]
    public async Task Merged_Key_Removes_Only_The_Extended_Row()
    {
        // 键里带 IDE 位 = 扩展帧：不需要 message_names 也能精确定位。
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildDualFormatDbc() };
        ctx.WatchedSignals.Add(new("0x100", "StdMsg", "Foo", "", null));
        ctx.WatchedSignals.Add(new("0x100", "ExtMsg", "Foo", "", null));
        var tool = new RemoveFromWatchListTool(ctx, NullLogger<RemoveFromWatchListTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x80000100.Foo"]}""", CancellationToken.None);

        JsonNode.Parse(result)!["removed_count"]!.GetValue<int>().Should().Be(1);
        ctx.WatchedSignals.Should().ContainSingle().Which.MessageName.Should().Be("StdMsg");
    }
}

public class RemoveFromWatchListChannelTests
{
    private static readonly string[] TwoChannelCandidates =
        { "BMS_Status (ch81)", "BMS_Status (ch82)" };

    private static WatchedSignalRow Row(ushort channel)
        => new("0x182", "BMS_Status", "BmsFaultState", "", null,
            channelId: new ChannelId(channel));

    [Fact]
    public async Task Channels_Pin_Removes_Only_The_Selected_Channel_Row()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildBmsStatusDbc() };
        ctx.WatchedSignals.Add(Row(0x51));
        ctx.WatchedSignals.Add(Row(0x52));
        var tool = new RemoveFromWatchListTool(ctx, NullLogger<RemoveFromWatchListTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x182.BmsFaultState"],"channels":[82]}""",
            CancellationToken.None);

        JsonNode.Parse(result)!["removed_count"]!.GetValue<int>().Should().Be(1);
        ctx.WatchedSignals.Should().ContainSingle().Which.Channel.Should().Be(new ChannelId(0x51));
    }

    [Fact]
    public async Task Channel_Zero_Pin_Is_Not_Treated_As_Unpinned()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildBmsStatusDbc() };
        ctx.WatchedSignals.Add(Row(0));
        ctx.WatchedSignals.Add(Row(0x51));
        var tool = new RemoveFromWatchListTool(ctx, NullLogger<RemoveFromWatchListTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x182.BmsFaultState"],"channels":[0]}""",
            CancellationToken.None);

        JsonNode.Parse(result)!["removed_count"]!.GetValue<int>().Should().Be(1);
        ctx.WatchedSignals.Should().ContainSingle().Which.Channel.Should().Be(new ChannelId(0x51));
    }

    [Fact]
    public async Task Ambiguous_Same_Message_Rows_Report_Channel_Candidates()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildBmsStatusDbc() };
        ctx.WatchedSignals.Add(Row(0x51));
        ctx.WatchedSignals.Add(Row(0x52));
        var tool = new RemoveFromWatchListTool(ctx, NullLogger<RemoveFromWatchListTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x182.BmsFaultState"]}""", CancellationToken.None);

        var json = JsonNode.Parse(result)!.AsObject();
        json["removed_count"]!.GetValue<int>().Should().Be(0);
        var ambiguous = json["ambiguous"]!.AsArray().Single()!;
        ambiguous["candidates"]!.AsArray().Select(n => n!.GetValue<string>())
            .Should().BeEquivalentTo(TwoChannelCandidates);
        ambiguous["hint"]!.GetValue<string>().Should().Contain("channels");
        ctx.WatchedSignals.Should().HaveCount(2);
    }
}
