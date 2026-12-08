using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.Core.Replay;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.ChatTools;

/// <summary>
/// 4e-3 子 spec §8.2：无 J1939 重组数据时的明确答复。
/// <para>
/// <b>四个工具端到端</b>（R2 阻断 B3）：只测 helper 抓不到 overview/trace 的
/// 错误项让数组非空、因而永不提示的断点。
/// </para>
/// <list type="bullet">
///   <item>只请求多帧报文信号（帧含 TP.CM）→ 结果含 <c>note</c>；</item>
///   <item>有正常命中 → 无 <c>note</c>；</item>
///   <item>帧里没有 TP → 无 <c>note</c>；</item>
///   <item>已有重组数据 → 无 <c>note</c>。</item>
/// </list>
/// </summary>
public sealed class J1939GapNoticeTests
{
    private const string Key = "0x182.BmsFaultState";

    /// <summary>TP.CM 的 29 位 ID：PGN 0x00EC00，优先级 6。</summary>
    private const uint TpCmId = 0x18EC0000;

    private static ReplayFrame TpFrame(double t = 0)
        => new(t, TpCmId, 8, new byte[8], FrameFlags.None, IsExtended: true, Channel: 0);

    private static ReplayFrame BmsFrame(double t, byte faultState)
    {
        var data = new byte[8];
        data[0] = faultState;
        return new ReplayFrame(t, ChatToolTestDbc.BmsCanId, 8, data, FrameFlags.None, Channel: 0);
    }

    private static FakeChatToolContext Context(params ReplayFrame[] frames)
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildBmsStatusDbc() };
        ctx.TraceInfoValue = new TraceInfo(6, 1, true, null, 0, null,
            new[] { new TraceSourceInfo("src1", "Test", "test.asc", 6, null) });
        ctx.Frames.AddRange(frames);
        return ctx;
    }

    private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();

    private static void AssertNote(JsonObject json, bool expected)
    {
        var has = json.ContainsKey("note");
        if (expected)
            json["note"]!.GetValue<string>().Should().Contain("没有 J1939 重组数据");
        else
            has.Should().BeFalse("有正常命中/无 TP/已有重组数据时附加说明是误导");
    }

    // ---- get_signal_overview ----

    private static async Task<JsonObject> Overview(FakeChatToolContext ctx)
    {
        var tool = new GetSignalOverviewTool(ctx, NullLogger<GetSignalOverviewTool>.Instance);
        return Parse(await tool.ExecuteAsync(
            $$"""{"signal_keys":["{{Key}}"]}""", CancellationToken.None));
    }

    [Fact]
    public async Task Overview_With_Tp_Only_Explains_The_Missing_Reassembly()
        => AssertNote(await Overview(Context(TpFrame())), expected: true);

    [Fact]
    public async Task Overview_With_A_Real_Hit_Adds_No_Note()
        => AssertNote(await Overview(Context(TpFrame(), BmsFrame(1, 0))), expected: false);

    [Fact]
    public async Task Overview_Without_Tp_Frames_Adds_No_Note()
        => AssertNote(await Overview(Context(BmsFrame(1, 0) with { Id = 0x100 })), expected: false);

    [Fact]
    public async Task Overview_With_Reassembly_Data_Adds_No_Note()
    {
        var ctx = Context(TpFrame());
        ctx.HasJ1939Reassembly = true;
        AssertNote(await Overview(ctx), expected: false);
    }

    [Fact]
    public async Task Overview_In_Headless_Session_Uses_Headless_Wording()
    {
        var ctx = Context(TpFrame());
        ctx.IsHeadless = true;

        var json = await Overview(ctx);

        var note = json["note"]!.GetValue<string>();
        note.Should().Contain("headless");
        note.Should().NotContain("打开 TraceViewer",
            "headless 会话没有窗口，不能让 agent 去执行不存在的操作");
    }

    // ---- search_signal_trace ----

    private static async Task<JsonObject> Trace(FakeChatToolContext ctx)
    {
        var tool = new SearchSignalTraceTool(ctx, NullLogger<SearchSignalTraceTool>.Instance);
        return Parse(await tool.ExecuteAsync(
            $$"""{"signal_keys":["{{Key}}"],"t_start":0,"t_end":6}""", CancellationToken.None));
    }

    [Fact]
    public async Task Trace_With_Tp_Only_Explains_The_Missing_Reassembly()
        => AssertNote(await Trace(Context(TpFrame())), expected: true);

    [Fact]
    public async Task Trace_With_A_Real_Hit_Adds_No_Note()
        => AssertNote(await Trace(Context(TpFrame(), BmsFrame(1, 0))), expected: false);

    [Fact]
    public async Task Trace_Without_Tp_Frames_Adds_No_Note()
        => AssertNote(await Trace(Context(BmsFrame(1, 0) with { Id = 0x100 })), expected: false);

    [Fact]
    public async Task Trace_With_Reassembly_Data_Adds_No_Note()
    {
        var ctx = Context(TpFrame());
        ctx.HasJ1939Reassembly = true;
        AssertNote(await Trace(ctx), expected: false);
    }

    // ---- anomaly_scan ----

    private static async Task<JsonObject> Anomaly(FakeChatToolContext ctx)
    {
        var tool = new AnomalyScanTool(ctx, NullLogger<AnomalyScanTool>.Instance);
        return Parse(await tool.ExecuteAsync(
            """{"t_start":4,"t_end":5}""", CancellationToken.None));
    }

    [Fact]
    public async Task Anomaly_With_Tp_Only_Explains_The_Missing_Reassembly()
        => AssertNote(await Anomaly(Context(TpFrame())), expected: true);

    [Fact]
    public async Task Anomaly_With_A_Detected_Change_Adds_No_Note()
    {
        // 基线 0 → 窗口 1：BmsFaultState 出现变化 → top_changes 非空。
        var ctx = Context(
            BmsFrame(0, 0), BmsFrame(1, 0), BmsFrame(2, 0),
            BmsFrame(4, 1), BmsFrame(5, 1), TpFrame(5.5));
        AssertNote(await Anomaly(ctx), expected: false);
    }

    [Fact]
    public async Task Anomaly_Without_Tp_Frames_Adds_No_Note()
        => AssertNote(await Anomaly(Context(BmsFrame(1, 0) with { Id = 0x100 })), expected: false);

    [Fact]
    public async Task Anomaly_With_Reassembly_Data_Adds_No_Note()
    {
        var ctx = Context(TpFrame());
        ctx.HasJ1939Reassembly = true;
        AssertNote(await Anomaly(ctx), expected: false);
    }

    // ---- analyze_timing_sequence ----

    private static async Task<JsonObject> Timing(FakeChatToolContext ctx)
    {
        var tool = new AnalyzeTimingSequenceTool(
            ctx, NullLogger<AnalyzeTimingSequenceTool>.Instance);
        return Parse(await tool.ExecuteAsync(
            $$"""{"signal_keys":["{{Key}}"],"t_start":3,"t_end":6}""", CancellationToken.None));
    }

    [Fact]
    public async Task Timing_With_Tp_Only_Explains_The_Missing_Reassembly()
        => AssertNote(await Timing(Context(TpFrame())), expected: true);

    [Fact]
    public async Task Timing_With_Detected_Events_Adds_No_Note()
    {
        var ctx = Context(BmsFrame(3, 0), BmsFrame(4, 1), BmsFrame(5, 1), TpFrame(5.5));
        AssertNote(await Timing(ctx), expected: false);
    }

    [Fact]
    public async Task Timing_Without_Tp_Frames_Adds_No_Note()
        => AssertNote(await Timing(Context(BmsFrame(1, 0) with { Id = 0x100 })), expected: false);

    [Fact]
    public async Task Timing_With_Reassembly_Data_Adds_No_Note()
    {
        var ctx = Context(TpFrame());
        ctx.HasJ1939Reassembly = true;
        AssertNote(await Timing(ctx), expected: false);
    }
}
