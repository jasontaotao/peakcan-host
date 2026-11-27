using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Services.ChatTools;

namespace PeakCan.Host.App.Tests.Services.ChatTools;

public class GetDbcMessageToolTests
{
    [Fact]
    public async Task Returns_Message_Definition()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildBmsStatusDbc() };
        var tool = new GetDbcMessageTool(ctx, NullLogger<GetDbcMessageTool>.Instance);

        var result = await tool.ExecuteAsync("""{"can_id_nhex":"0x182"}""", CancellationToken.None);
        var json = JsonNode.Parse(result)!.AsObject();

        json["can_id"]!.GetValue<string>().Should().Be("0x182");
        json["name"]!.GetValue<string>().Should().Be("BMS_Status");
        json["dlc"]!.GetValue<int>().Should().Be(8);
        json["signals"]!.AsArray().Should().HaveCount(3);
    }

    [Fact]
    public async Task Returns_Error_When_Not_Found()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildBmsStatusDbc() };
        var tool = new GetDbcMessageTool(ctx, NullLogger<GetDbcMessageTool>.Instance);

        var result = await tool.ExecuteAsync("""{"can_id_nhex":"0x999"}""", CancellationToken.None);
        JsonNode.Parse(result)!["error"]!.GetValue<string>().Should().Contain("message not found");
    }

    [Fact]
    public async Task Returns_Extended_Message_By_Bare_Id_Below_0x800()
    {
        // 扩展报文的 on-wire ID 可能 ≤0x7FF（BO_ 2147483904 = 0x80000100，
        // 工具对外只显示 0x100）。查表不能因为数值小就当成标准帧，
        // 否则扩展报文永远查不到。
        var doc = DbcParser.Parse("""
VERSION ""
BO_ 2147483904 ExtMsg: 8 ECU
 SG_ Ext1 : 0|8@1+ (1,0) [0|255] "u" ECU
""").Value!;
        var ctx = new FakeChatToolContext { CurrentDbc = doc };
        var tool = new GetDbcMessageTool(ctx, NullLogger<GetDbcMessageTool>.Instance);

        var result = await tool.ExecuteAsync("""{"can_id_nhex":"0x100"}""", CancellationToken.None);
        var json = JsonNode.Parse(result)!.AsObject();

        json["name"]!.GetValue<string>().Should().Be("ExtMsg");
        json["can_id"]!.GetValue<string>().Should().Be("0x100");
    }

    [Fact]
    public async Task Returns_Error_When_No_Dbc()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = null };
        var tool = new GetDbcMessageTool(ctx, NullLogger<GetDbcMessageTool>.Instance);

        var result = await tool.ExecuteAsync("""{"can_id_nhex":"0x182"}""", CancellationToken.None);
        JsonNode.Parse(result)!["error"]!.GetValue<string>().Should().Be("no DBC loaded");
    }
}
