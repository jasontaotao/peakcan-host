using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Tests.Services.ChatTools;

public class GetAnchorInfoToolTests
{
    // HIGH-1 regression: get_anchor_info MUST read WatchedSignals row properties,
    // NOT CurrentAnchorSnapshot. The fake context exposes WatchedSignals only;
    // there is no CurrentAnchorSnapshot anywhere in the context surface, so a
    // correct implementation cannot reference it.
    [Fact]
    public async Task Reads_Values_From_WatchedSignals_Not_CurrentAnchorSnapshot()
    {
        var ctx = new FakeChatToolContext
        {
            AnchorTimestampSeconds = 12.0,
            BlueAnchorTimestampSeconds = 14.0,
        };
        // v3.62.0: Delta = BlueLatestValue - GreenAnchorValue (not LatestValue).
        var faultRow = new WatchedSignalRow("0x182", "BMS_Status", "BmsFaultState", "", null, true, 1, 0.0, false);
        faultRow.GreenAnchorValue = 0.0;
        faultRow.BlueLatestValue = 3.0;
        var voltageRow = new WatchedSignalRow("0x182", "BMS_Status", "BatteryVoltage", "V", null, true, 1, 12.5, false);
        voltageRow.GreenAnchorValue = 12.5;
        voltageRow.BlueLatestValue = 11.0;
        ctx.WatchedSignals.AddRange(faultRow, voltageRow);

        var tool = new GetAnchorInfoTool(ctx, NullLogger<GetAnchorInfoTool>.Instance);
        var result = await tool.ExecuteAsync("{}", CancellationToken.None);

        var json = JsonNode.Parse(result)!.AsObject();
        json["green_ts"]!.GetValue<double>().Should().Be(12.0);
        json["blue_ts"]!.GetValue<double>().Should().Be(14.0);
        json["signal_count"]!.GetValue<int>().Should().Be(2);

        var signals = json["signals"]!.AsArray();
        signals.Should().HaveCount(2);
        signals[0]!["key"]!.GetValue<string>().Should().Be("0x182.BmsFaultState");
        signals[0]!["latest"]!.GetValue<double>().Should().Be(0.0);
        signals[0]!["blue"]!.GetValue<double>().Should().Be(3.0);
        signals[0]!["delta"]!.GetValue<double>().Should().Be(3.0);
        signals[1]!["key"]!.GetValue<string>().Should().Be("0x182.BatteryVoltage");
        signals[1]!["delta"]!.GetValue<double>().Should().Be(-1.5);
    }

    [Fact]
    public async Task Skips_Placeholder_Rows()
    {
        var ctx = new FakeChatToolContext
        {
            AnchorTimestampSeconds = 12.0,
            BlueAnchorTimestampSeconds = 14.0,
        };
        var real = new WatchedSignalRow("0x182", "BMS_Status", "BmsFaultState", "", null, true, 1, 0.0, false);
        real.BlueLatestValue = 3.0;
        var placeholder = new WatchedSignalRow("", "", "", "", null, false, 0, double.NaN, isPlaceholder: true);
        ctx.WatchedSignals.AddRange(real, placeholder);

        var tool = new GetAnchorInfoTool(ctx, NullLogger<GetAnchorInfoTool>.Instance);
        var result = await tool.ExecuteAsync("{}", CancellationToken.None);

        var json = JsonNode.Parse(result)!.AsObject();
        json["signal_count"]!.GetValue<int>().Should().Be(1);
        json["signals"]!.AsArray().Should().HaveCount(1);
    }

    [Fact]
    public async Task Skips_Message_Watch_Rows()
    {
        // 报文行（SignalName="*"）没有信号值语义，不能进 AI 上下文的 signals 数组。
        var ctx = new FakeChatToolContext
        {
            AnchorTimestampSeconds = 12.0,
            BlueAnchorTimestampSeconds = 14.0,
        };
        ctx.WatchedSignals.Add(new WatchedSignalRow(
            "0x182", "BMS_Status", "*", "", kind: WatchRowKind.Message));
        ctx.WatchedSignals.Add(new WatchedSignalRow("0x183", "OtherMsg", "Sig", ""));

        var tool = new GetAnchorInfoTool(ctx, NullLogger<GetAnchorInfoTool>.Instance);
        var result = await tool.ExecuteAsync("{}", CancellationToken.None);

        var json = JsonNode.Parse(result)!.AsObject();
        json["signal_count"]!.GetValue<int>().Should().Be(1);
        json["signals"]!.AsArray().Single()!["key"]!.GetValue<string>()
            .Should().Be("0x183.Sig");
    }

    [Fact]
    public async Task Returns_Null_Ts_When_Anchor_Not_Set()
    {
        var ctx = new FakeChatToolContext(); // both anchors NaN by default
        ctx.WatchedSignals.Add(new WatchedSignalRow("0x182", "BMS_Status", "BmsFaultState", "", null, true, 1, 0.0, false));

        var tool = new GetAnchorInfoTool(ctx, NullLogger<GetAnchorInfoTool>.Instance);
        var result = await tool.ExecuteAsync("{}", CancellationToken.None);

        var json = JsonNode.Parse(result)!.AsObject();
        json["green_ts"].Should().BeNull();
        json["blue_ts"].Should().BeNull();
    }

    [Fact]
    public async Task Returns_Empty_Signals_When_WatchList_Empty()
    {
        var ctx = new FakeChatToolContext
        {
            AnchorTimestampSeconds = 12.0,
            BlueAnchorTimestampSeconds = 14.0,
        };

        var tool = new GetAnchorInfoTool(ctx, NullLogger<GetAnchorInfoTool>.Instance);
        var result = await tool.ExecuteAsync("{}", CancellationToken.None);

        var json = JsonNode.Parse(result)!.AsObject();
        json["signal_count"]!.GetValue<int>().Should().Be(0);
        json["signals"]!.AsArray().Should().BeEmpty();
    }

    // 修复"拖绿线 Latest 列/AI latest 字段不更新"：latest 字段必须读
    // GreenAnchorValue（绿锚快照），而非 LatestValue（trace 尾部实时值）。
    // 当两者不同时，latest 应等于 GreenAnchorValue。
    [Fact]
    public async Task Latest_Field_Reads_GreenAnchorValue_Not_LatestValue()
    {
        var ctx = new FakeChatToolContext
        {
            AnchorTimestampSeconds = 10.0,
            BlueAnchorTimestampSeconds = 12.0,
        };
        // 构造时 LatestValue = 99.9（trace 尾部值），绿锚快照 = 12.5。
        var row = new WatchedSignalRow("0x182", "BMS_Status", "BatteryVoltage", "V",
            null, true, 1, 99.9, false);
        row.GreenAnchorValue = 12.5;
        row.BlueLatestValue = 11.0;
        ctx.WatchedSignals.Add(row);

        var tool = new GetAnchorInfoTool(ctx, NullLogger<GetAnchorInfoTool>.Instance);
        var result = await tool.ExecuteAsync("{}", CancellationToken.None);

        var json = JsonNode.Parse(result)!.AsObject();
        var signal = json["signals"]!.AsArray()[0]!;
        signal["latest"]!.GetValue<double>().Should().Be(12.5,
            "latest 字段应读 GreenAnchorValue（绿锚快照），而非 LatestValue（trace 尾部值 99.9）");
        signal["blue"]!.GetValue<double>().Should().Be(11.0);
        signal["delta"]!.GetValue<double>().Should().Be(-1.5);
        // 时间格式化 label：统一秒数 F4 格式。
        json["green_ts_label"]!.GetValue<string>().Should().Be("10.0000");
        json["blue_ts_label"]!.GetValue<string>().Should().Be("12.0000");
    }
}

// === 2026-11-27：扩展帧行回传 IDE 位键 + 报文名，供后续工具消歧 ===

public class GetAnchorInfoDualFormatTests
{
    [Fact]
    public async Task Emits_Merged_Key_And_Message_Name_For_Extended_Row()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildDualFormatDbc() };
        ctx.WatchedSignals.Add(new("0x100", "ExtMsg", "Foo", "", null));
        ctx.WatchedSignals.Add(new("0x100", "StdMsg", "Foo", "", null));
        var tool = new GetAnchorInfoTool(ctx, NullLogger<GetAnchorInfoTool>.Instance);

        var result = await tool.ExecuteAsync("{}", CancellationToken.None);
        var signals = JsonNode.Parse(result)!["signals"]!.AsArray();

        signals[0]!["key"]!.GetValue<string>().Should().Be("0x80000100.Foo");
        signals[0]!["message_name"]!.GetValue<string>().Should().Be("ExtMsg");
        signals[0]!["is_extended"]!.GetValue<bool>().Should().BeTrue();

        signals[1]!["key"]!.GetValue<string>().Should().Be("0x100.Foo");
        signals[1]!["message_name"]!.GetValue<string>().Should().Be("StdMsg");
        signals[1]!["is_extended"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task Keeps_Row_Key_When_Dbc_Is_Not_Loaded()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = null };
        ctx.WatchedSignals.Add(new("0x100", "ExtMsg", "Foo", "", null));
        var tool = new GetAnchorInfoTool(ctx, NullLogger<GetAnchorInfoTool>.Instance);

        var result = await tool.ExecuteAsync("{}", CancellationToken.None);
        var sig = JsonNode.Parse(result)!["signals"]![0]!;

        sig["key"]!.GetValue<string>().Should().Be("0x100.Foo");
        sig["message_name"]!.GetValue<string>().Should().Be("ExtMsg");
    }

    private static readonly int[] TwoChannelHandles = { 0x51, 0x52 };
    private static readonly string[] TwoChannelLabels = { "ch81", "ch82" };

    [Fact]
    public async Task Emits_Channel_Identity_For_PerChannel_Rows()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildBmsStatusDbc() };
        ctx.WatchedSignals.Add(new WatchedSignalRow(
            "0x182", "BMS_Status", "BmsFaultState", "", null,
            channelId: new PeakCan.HIL.Core.ChannelId(0x51)));
        ctx.WatchedSignals.Add(new WatchedSignalRow(
            "0x182", "BMS_Status", "BmsFaultState", "", null,
            channelId: new PeakCan.HIL.Core.ChannelId(0x52)));
        var tool = new GetAnchorInfoTool(ctx, NullLogger<GetAnchorInfoTool>.Instance);

        var result = await tool.ExecuteAsync("{}", CancellationToken.None);

        var signals = JsonNode.Parse(result)!["signals"]!.AsArray();
        signals.Should().HaveCount(2);
        signals.Select(s => s!["channel"]!.GetValue<int>())
            .Should().BeEquivalentTo(TwoChannelHandles);
        signals.Select(s => s!["channel_label"]!.GetValue<string>())
            .Should().BeEquivalentTo(TwoChannelLabels);
    }
}
