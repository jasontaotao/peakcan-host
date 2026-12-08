using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.Host.Analysis.ChatTools;
using PeakCan.Host.Core.Replay;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.ChatTools;

public sealed class SampleSignalsAtToolTests
{
    private static FakeChatToolContext NewContext()
    {
        var ctx = new FakeChatToolContext
        {
            CurrentDbc = ChatToolTestDbc.BuildBmsStatusDbc(),
        };
        ctx.LoadedSourceIds.Add("src1");
        // Fake 的 TraceInfo 不被本工具消费，但保留单源语义。
        ctx.TraceInfoValue = new TraceInfo(10, 1, true, null, 0, null,
            new[] { new TraceSourceInfo("src1", "Test", "test.asc", 0, null) });
        return ctx;
    }

    private static byte[] VoltageData(int raw)
    {
        var data = new byte[8];
        data[0] = (byte)((raw & 0xF) << 4);
        data[1] = (byte)((raw >> 4) & 0xFF);
        return data;
    }

    private static void AddVoltageFrames(FakeChatToolContext ctx)
    {
        var raws = new[] { 100, 110, 120, 110, 100 };
        for (var i = 0; i < raws.Length; i++)
            ctx.Frames.Add(new ReplayFrame(i * 2.0, 0x182, 8, VoltageData(raws[i]), FrameFlags.None));
    }

    private static async Task<JsonObject> RunAsync(FakeChatToolContext ctx, string args)
    {
        var tool = new SampleSignalsAtTool(ctx, NullLogger<SampleSignalsAtTool>.Instance);
        var raw = await tool.ExecuteAsync(args, CancellationToken.None);
        return JsonNode.Parse(raw)!.AsObject();
    }

    private static JsonObject FirstSignal(JsonObject json) =>
        json["signals"]!.AsArray()[0]!.AsObject();

    private static JsonArray Samples(JsonObject json) =>
        FirstSignal(json)["samples"]!.AsArray();

    [Fact]
    public async Task Samples_Use_LastFrameAtOrBefore()
    {
        var ctx = NewContext();
        AddVoltageFrames(ctx);

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1,4,5,9]}""");
        var samples = Samples(json);

        samples.Should().HaveCount(4);
        samples[0]!["v"]!.GetValue<double>().Should().BeApproximately(10.0, 1e-9);
        samples[0]!["frame_t"]!.GetValue<double>().Should().BeApproximately(0.0, 1e-9);
        samples[1]!["v"]!.GetValue<double>().Should().BeApproximately(12.0, 1e-9);
        samples[1]!["frame_t"]!.GetValue<double>().Should().BeApproximately(4.0, 1e-9);
        samples[2]!["v"]!.GetValue<double>().Should().BeApproximately(12.0, 1e-9);
        samples[2]!["age"]!.GetValue<double>().Should().BeApproximately(1.0, 1e-9);
        samples[3]!["v"]!.GetValue<double>().Should().BeApproximately(10.0, 1e-9);
        samples[3]!["age"]!.GetValue<double>().Should().BeApproximately(1.0, 1e-9);
        json["backend_info"]!["source_count"]!.GetValue<int>().Should().Be(1);
        json["backend_info"]!["composed_frame_count"]!.GetValue<int>().Should().Be(5);
    }

    [Fact]
    public async Task Timestamp_ExactlyOnFrame_UsesThatFrame()
    {
        var ctx = NewContext();
        AddVoltageFrames(ctx);

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[4]}""");
        var sample = Samples(json)[0]!;

        sample["v"]!.GetValue<double>().Should().BeApproximately(12.0, 1e-9);
        sample["frame_t"]!.GetValue<double>().Should().BeApproximately(4.0, 1e-9);
        sample["age"]!.GetValue<double>().Should().BeApproximately(0.0, 1e-9);
    }

    [Fact]
    public async Task SameTimestamp_LastInStableOrderWins()
    {
        var ctx = NewContext();
        ctx.Frames.Add(new ReplayFrame(1.0, 0x182, 8, VoltageData(100), FrameFlags.None));
        ctx.Frames.Add(new ReplayFrame(1.0, 0x182, 8, VoltageData(110), FrameFlags.None));

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1]}""");

        Samples(json)[0]!["v"]!.GetValue<double>().Should().BeApproximately(11.0, 1e-9);
    }

    [Fact]
    public async Task BeforeFirstFrame_ReturnsNullReason()
    {
        var ctx = NewContext();
        AddVoltageFrames(ctx);

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[-1]}""");
        var sample = Samples(json)[0]!;

        sample["v"].Should().BeNull();
        sample["frame_t"].Should().BeNull();
        sample["age"].Should().BeNull();
        sample["reason"]!.GetValue<string>().Should().Be("before_first_frame");
    }

    [Fact]
    public async Task AfterLastFrame_ReportsUncappedAge()
    {
        var ctx = NewContext();
        AddVoltageFrames(ctx);

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[100]}""");
        var sample = Samples(json)[0]!;

        sample["v"]!.GetValue<double>().Should().BeApproximately(10.0, 1e-9);
        sample["frame_t"]!.GetValue<double>().Should().BeApproximately(8.0, 1e-9);
        sample["age"]!.GetValue<double>().Should().BeApproximately(92.0, 1e-9);
    }

    [Fact]
    public async Task DuplicateAndUnsortedTimestamps_EchoInRequestOrder()
    {
        var ctx = NewContext();
        AddVoltageFrames(ctx);

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[9,1,4,4]}""");
        var samples = Samples(json);

        samples.Select(s => s!["t"]!.GetValue<double>())
            .Should().Equal(9.0, 1.0, 4.0, 4.0);
        samples.Select(s => s!["v"]!.GetValue<double>())
            .Should().Equal(10.0, 10.0, 12.0, 12.0);
    }

    [Fact]
    public async Task MultipleSources_WithoutSuffix_PerKeyError_ListsSources()
    {
        var ctx = NewContext();
        ctx.LoadedSourceIds.Add("src2");
        ctx.FramesBySource["src1"] = new List<ReplayFrame>
        {
            new(0, 0x182, 8, VoltageData(100), FrameFlags.None),
        };
        ctx.FramesBySource["src2"] = new List<ReplayFrame>
        {
            new(0, 0x182, 8, VoltageData(110), FrameFlags.None),
        };

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1]}""");
        var signal = FirstSignal(json);

        signal["error"]!.GetValue<string>().Should().Contain("src1").And.Contain("src2");
        signal.ContainsKey("samples").Should().BeFalse();
    }

    [Fact]
    public async Task ExplicitSuffix_SamplesOnlyThatSource()
    {
        var ctx = NewContext();
        ctx.LoadedSourceIds.Add("src2");
        ctx.FramesBySource["src1"] = new List<ReplayFrame>
        {
            new(0, 0x182, 8, VoltageData(100), FrameFlags.None),
        };
        ctx.FramesBySource["src2"] = new List<ReplayFrame>
        {
            new(0, 0x182, 8, VoltageData(110), FrameFlags.None),
        };

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage.src2"],"timestamps":[1]}""");
        var signal = FirstSignal(json);

        signal["source_id"]!.GetValue<string>().Should().Be("src2");
        signal["samples"]!.AsArray()[0]!["v"]!.GetValue<double>()
            .Should().BeApproximately(11.0, 1e-9);
    }

    [Fact]
    public async Task UnknownSuffix_Errors()
    {
        var json = await RunAsync(NewContext(),
            """{"signal_keys":["0x182.BatteryVoltage.nope"],"timestamps":[1]}""");

        FirstSignal(json)["error"]!.GetValue<string>().Should().Contain("nope");
    }

    [Fact]
    public async Task EmptySuffix_InvalidKey()
    {
        var json = await RunAsync(NewContext(),
            """{"signal_keys":["0x182.BatteryVoltage."],"timestamps":[1]}""");

        FirstSignal(json)["error"]!.GetValue<string>().Should().Contain("empty source id");
    }

    [Fact]
    public async Task AmbiguousStandardExtended_RequiresMessageName()
    {
        var ctx = NewContext();
        ctx.CurrentDbc = ChatToolTestDbc.BuildDualFormatDbc();
        ctx.Frames.Add(new ReplayFrame(0, 0x100, 8,
            new byte[] { 5, 0, 0, 0, 0, 0, 0, 0 }, FrameFlags.None, true));

        var ambiguous = await RunAsync(ctx,
            """{"signal_keys":["0x100.Foo"],"timestamps":[0]}""");
        FirstSignal(ambiguous)["error"]!.GetValue<string>().Should().Contain("ambiguous");

        var resolved = await RunAsync(ctx,
            """{"signal_keys":["0x100.Foo"],"message_names":["ExtMsg"],"timestamps":[0]}""");
        Samples(resolved)[0]!["v"]!.GetValue<double>().Should().BeApproximately(5.0, 1e-9);
    }

    [Fact]
    public async Task AmbiguousChannels_WithoutPin_Errors()
    {
        var ctx = NewContext();
        ctx.Frames.Add(new ReplayFrame(0, 0x182, 8, VoltageData(100), FrameFlags.None, false, 1));
        ctx.Frames.Add(new ReplayFrame(0, 0x182, 8, VoltageData(110), FrameFlags.None, false, 2));

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1]}""");
        var signal = FirstSignal(json);

        signal["error"]!.GetValue<string>().Should().Contain("ambiguous channels");
        Samples(json)[0]!["reason"]!.GetValue<string>().Should().Be("channel_ambiguous");
    }

    [Fact]
    public async Task ChannelPin_FiltersFrames()
    {
        var ctx = NewContext();
        ctx.Frames.Add(new ReplayFrame(0, 0x182, 8, VoltageData(100), FrameFlags.None, false, 1));
        ctx.Frames.Add(new ReplayFrame(0, 0x182, 8, VoltageData(110), FrameFlags.None, false, 2));

        var pinned = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"channels":[2],"timestamps":[1]}""");
        Samples(pinned)[0]!["v"]!.GetValue<double>().Should().BeApproximately(11.0, 1e-9);

        var missing = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"channels":[9],"timestamps":[1]}""");
        FirstSignal(missing)["error"]!.GetValue<string>().Should().Contain("channel 9");
        Samples(missing)[0]!["reason"]!.GetValue<string>().Should().Be("no_frames_for_signal");
    }

    [Fact]
    public async Task ShortPayload_ReturnsPayloadTooShort_NotZero()
    {
        var ctx = NewContext();
        // 经典 BLF 形态：Data 固定 8 字节，Dlc=2 才是有效长度。
        // BatteryVoltage 从 bit 4 开始、16 位 → 需要 3 字节；有效长度 2 不够。
        ctx.Frames.Add(new ReplayFrame(0, 0x182, 2,
            new byte[8], FrameFlags.None));

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1]}""");
        var sample = Samples(json)[0]!;

        sample["v"].Should().BeNull();
        sample["reason"]!.GetValue<string>().Should().Be("payload_too_short");
        sample["frame_t"]!.GetValue<double>().Should().BeApproximately(0.0, 1e-9);
    }

    [Fact]
    public async Task NonFiniteDecode_ReturnsNonFiniteValue()
    {
        var ctx = NewContext();
        ctx.CurrentDbc = ChatToolTestDbc.BuildNanFactorDbc();
        ctx.Frames.Add(new ReplayFrame(0, 0x182, 8, new byte[8], FrameFlags.None));

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.NanSignal"],"timestamps":[1]}""");
        var sample = Samples(json)[0]!;

        sample["v"].Should().BeNull();
        sample["reason"]!.GetValue<string>().Should().Be("non_finite_value");
    }

    [Fact]
    public async Task NoFramesForSignal_StillReturnsFullMatrix()
    {
        var ctx = NewContext();
        ctx.Frames.Add(new ReplayFrame(0, 0x999, 8, new byte[8], FrameFlags.None));

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1,2,3]}""");
        var signal = FirstSignal(json);

        signal["error"]!.GetValue<string>().Should().Contain("no frames");
        signal["samples"]!.AsArray().Should().HaveCount(3);
        signal["samples"]!.AsArray()
            .Select(s => s!["reason"]!.GetValue<string>())
            .Should().AllBe("no_frames_for_signal");
    }

    [Fact]
    public async Task SignalLengthAbove64_ReturnsInvalidSignalDefinition()
    {
        var ctx = NewContext();
        ctx.CurrentDbc = ChatToolTestDbc.BuildWideSignalDbc();
        ctx.Frames.Add(new ReplayFrame(0, 0x182, 8, new byte[8], FrameFlags.None));

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.TooWide"],"timestamps":[1]}""");
        var signal = FirstSignal(json);

        signal["error"]!.GetValue<string>().Should().Contain("invalid signal definition");
        Samples(json)[0]!["reason"]!.GetValue<string>().Should().Be("invalid_signal_definition");
    }

    [Fact]
    public async Task ValueTable_ReturnsEnumLabel()
    {
        var ctx = NewContext();
        ctx.CurrentDbc = ChatToolTestDbc.BuildEnumDbc();
        var data = new byte[8];
        data[0] = 1;
        ctx.Frames.Add(new ReplayFrame(0, 0x182, 8, data, FrameFlags.None));

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BmsState"],"timestamps":[1]}""");

        Samples(json)[0]!["enum_label"]!.GetValue<string>().Should().Be("On");
    }

    [Fact]
    public async Task StoreFrameOrder_Unchanged()
    {
        var ctx = NewContext();
        ctx.Frames.Add(new ReplayFrame(4.0, 0x182, 8, VoltageData(120), FrameFlags.None));
        ctx.Frames.Add(new ReplayFrame(0.0, 0x182, 8, VoltageData(100), FrameFlags.None));
        ctx.Frames.Add(new ReplayFrame(2.0, 0x182, 8, VoltageData(110), FrameFlags.None));
        var before = ctx.Frames.Select(f => f.Timestamp).ToArray();

        await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1,3,5]}""");

        ctx.Frames.Select(f => f.Timestamp).Should().Equal(before);
    }

    [Fact]
    public async Task PreCancelledToken_ReturnsCancelled()
    {
        var ctx = NewContext();
        AddVoltageFrames(ctx);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var tool = new SampleSignalsAtTool(ctx, NullLogger<SampleSignalsAtTool>.Instance);
        var raw = await tool.ExecuteAsync(
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1]}""", cts.Token);

        JsonNode.Parse(raw)!["error"]!.GetValue<string>().Should().Be("cancelled");
    }

    [Fact]
    public async Task NoDbc_NoTrace_Errors()
    {
        var noDbc = NewContext();
        noDbc.CurrentDbc = null;
        (await RunAsync(noDbc,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1]}"""))
            ["error"]!.GetValue<string>().Should().Be("no DBC loaded");

        var noTrace = NewContext();
        noTrace.LoadedSourceIds.Clear();
        (await RunAsync(noTrace,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1]}"""))
            ["error"]!.GetValue<string>().Should().Be("no trace loaded");
    }

    [Theory]
    [InlineData("""{"signal_keys":[],"timestamps":[1]}""")]
    [InlineData("""{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[]}""")]
    [InlineData("""{"signal_keys":[""],"timestamps":[1]}""")]
    [InlineData("""{"signal_keys":["0x182.BatteryVoltage"],"timestamps":["x"]}""")]
    [InlineData("""{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1e400]}""")]
    [InlineData("""{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1],"message_names":["a","b"]}""")]
    [InlineData("""{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1],"channels":[99999]}""")]
    public async Task InvalidArguments_ReturnTopLevelError(string args)
    {
        var json = await RunAsync(NewContext(), args);

        json["error"].Should().NotBeNull();
        json.ContainsKey("signals").Should().BeFalse();
    }

    [Fact]
    public async Task TooManyKeysOrTimestamps_ReturnTopLevelError()
    {
        var keys = string.Join(",", Enumerable.Repeat("\"0x182.BatteryVoltage\"", 9));
        var tooManyKeys = await RunAsync(NewContext(),
            $$"""{"signal_keys":[{{keys}}],"timestamps":[1]}""");
        tooManyKeys["error"].Should().NotBeNull();

        var tss = string.Join(",", Enumerable.Repeat("1", 51));
        var tooManyTimestamps = await RunAsync(NewContext(),
            $$"""{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[{{tss}}]}""");
        tooManyTimestamps["error"].Should().NotBeNull();
    }
}
