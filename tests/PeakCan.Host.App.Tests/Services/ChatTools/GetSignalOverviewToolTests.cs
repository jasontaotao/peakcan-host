using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.Replay;
using Xunit;
using DbcValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.Services.ChatTools;

public class GetSignalOverviewToolTests
{
    private static FakeChatToolContext MakeContextWithFrames()
    {
        var dbc = ChatToolTestDbc.BuildBmsStatusDbc();
        var ctx = new FakeChatToolContext { CurrentDbc = dbc };
        ctx.TraceInfoValue = new TraceInfo(10, 1, true, null, 0, null, new[]
        {
            new TraceSourceInfo("src1", "Test", "test.asc", 3, null),
        });
        // BmsFaultState: start=0, len=4, factor=1. Values: 0, 5, 10
        var data1 = new byte[8]; data1[0] = 0;
        ctx.Frames.Add(new ReplayFrame(1.0, 0x182, 8, data1, FrameFlags.None));
        var data2 = new byte[8]; data2[0] = 5;
        ctx.Frames.Add(new ReplayFrame(5.0, 0x182, 8, data2, FrameFlags.None));
        var data3 = new byte[8]; data3[0] = 10;
        ctx.Frames.Add(new ReplayFrame(9.0, 0x182, 8, data3, FrameFlags.None));
        return ctx;
    }

    [Fact]
    public async Task Returns_Statistics_For_Signal()
    {
        var ctx = MakeContextWithFrames();
        var tool = new GetSignalOverviewTool(ctx, NullLogger<GetSignalOverviewTool>.Instance);
        var result = await tool.ExecuteAsync("""{"signal_keys":["0x182.BmsFaultState"]}""", CancellationToken.None);
        var json = JsonNode.Parse(result)!.AsObject();
        var signals = json["signals"]!.AsArray();
        signals.Should().HaveCount(1);
        var stats = signals[0]!["statistics"]!;
        stats["min"]!.GetValue<double>().Should().Be(0);
        stats["max"]!.GetValue<double>().Should().Be(10.0);
        stats["mean"]!.GetValue<double>().Should().Be(5.0);
        stats["transition_count"]!.GetValue<int>().Should().Be(2);
    }

    [Fact]
    public async Task Returns_Error_When_No_Dbc()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = null };
        var tool = new GetSignalOverviewTool(ctx, NullLogger<GetSignalOverviewTool>.Instance);
        var result = await tool.ExecuteAsync("""{"signal_keys":["0x182.BmsFaultState"]}""", CancellationToken.None);
        JsonNode.Parse(result)!["error"]!.GetValue<string>().Should().Be("no DBC loaded");
    }

    [Fact]
    public void DecodeSignalFrames_Does_Not_Mix_Standard_And_Extended_With_Same_Numeric_Id()
    {
        var sig = new Signal("S", 0, 8, ByteOrder.LittleEndian, DbcValueType.Unsigned,
            1, 0, 0, 255, "", Array.Empty<string>());
        var frames = new[]
        {
            new ReplayFrame(1.0, 0x100, 1, new byte[] { 0x11 }, FrameFlags.None, IsExtended: false),
            new ReplayFrame(2.0, 0x100, 1, new byte[] { 0x22 }, FrameFlags.None, IsExtended: true),
        };

        var std = GetSignalOverviewTool.DecodeSignalFrames(frames, 0x100u, sig, CancellationToken.None);
        var ext = GetSignalOverviewTool.DecodeSignalFrames(frames, 0x80000100u, sig, CancellationToken.None);

        std.Select(x => x.V).Should().Equal(0x11);
        ext.Select(x => x.V).Should().Equal(0x22);
    }

    [Fact]
    public async Task Returns_Error_When_No_Trace()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildBmsStatusDbc() };
        var tool = new GetSignalOverviewTool(ctx, NullLogger<GetSignalOverviewTool>.Instance);
        var result = await tool.ExecuteAsync("""{"signal_keys":["0x182.BmsFaultState"]}""", CancellationToken.None);
        JsonNode.Parse(result)!["error"]!.GetValue<string>().Should().Be("no trace loaded");
    }

    private static FakeChatToolContext MakeMultiChannelContext()
    {
        var dbc = ChatToolTestDbc.BuildBmsStatusDbc();
        var ctx = new FakeChatToolContext { CurrentDbc = dbc };
        ctx.TraceInfoValue = new TraceInfo(10, 1, true, null, 0, null, new[]
        {
            new TraceSourceInfo("src1", "Test", "test.asc", 2, null),
        });
        var a = new byte[8]; a[0] = 1;
        var b = new byte[8]; b[0] = 9;
        ctx.Frames.Add(new ReplayFrame(1.0, 0x182, 8, a, FrameFlags.None, Channel: 0x51));
        ctx.Frames.Add(new ReplayFrame(2.0, 0x182, 8, b, FrameFlags.None, Channel: 0x52));
        return ctx;
    }

    [Fact]
    public async Task MultiChannel_Without_Channels_Returns_Ambiguous_Error()
    {
        var ctx = MakeMultiChannelContext();
        var tool = new GetSignalOverviewTool(ctx, NullLogger<GetSignalOverviewTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x182.BmsFaultState"]}""", CancellationToken.None);

        var item = JsonNode.Parse(result)!["signals"]!.AsArray()[0]!;
        item["error"]!.GetValue<string>().Should().Contain("ambiguous channels");
        item["error"]!.GetValue<string>().Should().Contain("81").And.Contain("82");
    }

    [Fact]
    public async Task MultiChannel_With_Channels_Pins_Only_That_Channel()
    {
        var ctx = MakeMultiChannelContext();
        var tool = new GetSignalOverviewTool(ctx, NullLogger<GetSignalOverviewTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x182.BmsFaultState"],"channels":[81]}""", CancellationToken.None);

        var item = JsonNode.Parse(result)!["signals"]!.AsArray()[0]!;
        item["statistics"]!["min"]!.GetValue<double>().Should().Be(1);
        item["statistics"]!["max"]!.GetValue<double>().Should().Be(1);
        item["channel"]!.GetValue<int>().Should().Be(0x51);
        item["total_frames"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public async Task SingleChannel_Without_Channels_Still_Works()
    {
        var ctx = MakeContextWithFrames();
        var tool = new GetSignalOverviewTool(ctx, NullLogger<GetSignalOverviewTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x182.BmsFaultState"]}""", CancellationToken.None);

        var item = JsonNode.Parse(result)!["signals"]!.AsArray()[0]!;
        item["error"].Should().BeNull("单通道不需要 pin");
        item["statistics"]!["max"]!.GetValue<double>().Should().Be(10.0);
    }

    [Theory]
    [InlineData("""{"signal_keys":["0x182.BmsFaultState"],"channels":[1,2]}""")]
    [InlineData("""{"signal_keys":["0x182.BmsFaultState"],"channels":["x"]}""")]
    [InlineData("""{"signal_keys":["0x182.BmsFaultState"],"channels":[-1]}""")]
    [InlineData("""{"signal_keys":["0x182.BmsFaultState"],"channels":[70000]}""")]
    public async Task Invalid_Channels_Array_Returns_Parameter_Error(string args)
    {
        var ctx = MakeContextWithFrames();
        var tool = new GetSignalOverviewTool(ctx, NullLogger<GetSignalOverviewTool>.Instance);

        var result = await tool.ExecuteAsync(args, CancellationToken.None);

        JsonNode.Parse(result)!["error"]!.GetValue<string>().Should().Contain("channels");
    }
}