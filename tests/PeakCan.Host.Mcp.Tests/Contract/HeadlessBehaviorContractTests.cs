using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.Analysis.ChatTools;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Analysis.Nm;
using PeakCan.Host.Mcp.Context;
using PeakCan.Host.Mcp.Session;
using PeakCan.Host.Mcp.Tools;

namespace PeakCan.Host.Mcp.Tests.Contract;

/// <summary>
/// headless 行为契约：MCP 里最容易和桌面端语义分叉的错误路径与固定值。
/// 这些断言不依赖 UI，也不依赖本机 profile，改坏任何一条都会让 agent
/// 拿到误导性的结果（例如以为 playhead 可用、或以为锚点窗口能工作）。
/// </summary>
public sealed class HeadlessBehaviorContractTests
{
    private static async Task<(HeadlessTraceStore Store, HeadlessChatToolContext Ctx, SessionTools Session)>
        LoadFixtureSessionAsync()
    {
        var store = new HeadlessTraceStore();
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        var noProfilesRoot = Path.Combine(
            Path.GetTempPath(), "peakcan-mcp-tests", Guid.NewGuid().ToString("N"));
        var nm = new NmAnalysisService(store, dbc)
        {
            AppDataProfilesRoot = noProfilesRoot,
            InstallProfilesRoot = noProfilesRoot,
        };
        var ctx = new HeadlessChatToolContext(store, dbc, nm);
        var session = new SessionTools(store, dbc, ctx);

        (await session.LoadDbcAsync("Fixtures/Can/pure_electric_v4.6.dbc", default))
            .Should().Contain("\"ok\":true");
        (await session.LoadTraceAsync("Fixtures/Can/Logging.asc", default))
            .Should().Contain("\"ok\":true");
        return (store, ctx, session);
    }

    private static async Task<string> FirstSignalKeyAsync(HeadlessChatToolContext ctx)
    {
        // 泛词 "temp" 的首条结果可能来自 Logging.asc 中不存在的报文，会让
        // 采样断言退化成 no_frames_for_signal。这里精确搜一个确有帧的信号。
        var search = new SearchSignalsTool(ctx, NullLogger<SearchSignalsTool>.Instance);
        var json = JsonNode.Parse(await search.ExecuteAsync(
            """{"terms":["B2V_BattInfo2_TempNum"]}""", default))!;
        var hit = json["results"]!.AsArray()
            .First(r => r!["signal_name"]!.GetValue<string>() == "B2V_BattInfo2_TempNum");
        return hit!["signal_key"]!.GetValue<string>();
    }

    [Fact]
    public async Task SearchSignalTrace_RejectsAnchorWindowRef()
    {
        var (store, ctx, _) = await LoadFixtureSessionAsync();
        await using var storeGuard = store;
        using var ctxGuard = ctx;

        var key = await FirstSignalKeyAsync(ctx);
        var tool = new SearchSignalTraceTool(ctx, NullLogger<SearchSignalTraceTool>.Instance);
        var json = JsonNode.Parse(await tool.ExecuteAsync(
            $$"""{"signal_keys":["{{key}}"],"window_ref":"green_anchor"}""", default))!;

        json["error"]!.GetValue<string>().Should().Be("headless 会话没有锚点");
        json["hint"]!.GetValue<string>().Should().Contain("window_ref 使用 absolute");
    }

    [Fact]
    public async Task AnalyzeTimingSequence_RejectsMissingKeysAndEmptyWindow()
    {
        var (store, ctx, _) = await LoadFixtureSessionAsync();
        await using var storeGuard = store;
        using var ctxGuard = ctx;

        var tool = new AnalyzeTimingSequenceTool(ctx, NullLogger<AnalyzeTimingSequenceTool>.Instance);

        var missingKeys = JsonNode.Parse(
            await tool.ExecuteAsync("""{"t_start":0,"t_end":1}""", default))!;
        missingKeys["error"]!.GetValue<string>().Should().Be("missing 'signal_keys'");

        var key = await FirstSignalKeyAsync(ctx);
        var invertedWindow = JsonNode.Parse(await tool.ExecuteAsync(
            $$"""{"signal_keys":["{{key}}"],"t_start":2,"t_end":1}""", default))!;
        invertedWindow["error"]!.GetValue<string>().Should()
            .Be("t_end must be greater than t_start");
    }

    [Fact]
    public async Task GetTraceInfo_ReportsNoPlayheadAndAlwaysIncludesCoverage()
    {
        var (store, ctx, session) = await LoadFixtureSessionAsync();
        await using var storeGuard = store;
        using var ctxGuard = ctx;

        var inner = new GetTraceInfoTool(ctx, NullLogger<GetTraceInfoTool>.Instance);
        var tool = new GetTraceInfoWithCoverageTool(inner, session);
        var json = JsonNode.Parse(await tool.ExecuteAsync("{}", default))!;

        json["current_timestamp"]!.GetValue<double>().Should().Be(0,
            "headless 没有 playhead，current_timestamp 必须固定为 0");
        json["dbc_id_coverage"].Should().NotBeNull(
            "DBC 与 trace 都在时，MCP 包装层必须给出覆盖率诊断");
        json["dbc_id_coverage"]!["matched_ids"].Should().NotBeNull();
    }

    [Fact]
    public async Task SampleSignalsAt_BeforeFirstFrame_ReturnsReasonWithNullValues()
    {
        var (store, ctx, _) = await LoadFixtureSessionAsync();
        await using var storeGuard = store;
        using var ctxGuard = ctx;

        var key = await FirstSignalKeyAsync(ctx);
        var tool = new SampleSignalsAtTool(ctx, NullLogger<SampleSignalsAtTool>.Instance);
        var json = JsonNode.Parse(await tool.ExecuteAsync(
            $$"""{"signal_keys":["{{key}}"],"timestamps":[-1]}""", default))!;

        var sample = json["signals"]!.AsArray()[0]!["samples"]!.AsArray()[0]!.AsObject();
        sample["reason"]!.GetValue<string>().Should().Be("before_first_frame");
        sample["v"].Should().BeNull("首帧之前没有值，不能插值或取最近帧");
        sample["frame_t"].Should().BeNull();
        sample["age"].Should().BeNull();
    }

    [Fact]
    public async Task SessionTools_ErrorPaths_NameTheNextAction()
    {
        var (store, ctx, session) = await LoadFixtureSessionAsync();
        await using var storeGuard = store;
        using var ctxGuard = ctx;

        var missingTrace = JsonNode.Parse(
            await session.LoadTraceAsync("does-not-exist.asc", default))!;
        missingTrace["ok"]!.GetValue<bool>().Should().BeFalse();
        missingTrace["error"]!.GetValue<string>().Should().Be("trace file not found");
        missingTrace["hint"]!.GetValue<string>().Should().Contain("cwd=");
        missingTrace["hint"]!.GetValue<string>().Should().Contain("resolved_path=");

        var unknownSource = JsonNode.Parse(await session.RemoveTraceAsync("nope"))!;
        unknownSource["error"]!.GetValue<string>().Should().Be("unknown source_id");
        unknownSource["hint"]!.GetValue<string>().Should().Be("call list_loaded_sources");

        var missingDbc = JsonNode.Parse(
            await session.LoadDbcAsync("does-not-exist.dbc", default))!;
        missingDbc["ok"]!.GetValue<bool>().Should().BeFalse();
        missingDbc["hint"]!.GetValue<string>().Should().Be("check the DBC path and syntax");
        missingDbc["previous_retained"]!.GetValue<bool>().Should().BeTrue(
            "加载失败不能清掉已经可用的 DBC");
    }

    [Fact]
    public async Task ListLoadedSources_ReportsSessionFacts_AndResetClearsThem()
    {
        var (store, ctx, session) = await LoadFixtureSessionAsync();
        await using var storeGuard = store;
        using var ctxGuard = ctx;

        var list = JsonNode.Parse(session.ListLoadedSources())!;
        list["cwd"]!.GetValue<string>().Should().NotBeNullOrWhiteSpace();
        var trace = list["traces"]!.AsArray().Single()!.AsObject();
        foreach (var field in new[]
                 {
                     "source_id", "path", "display_name", "frames", "duration",
                     "channels", "is_master",
                 })
        {
            trace.ContainsKey(field).Should().BeTrue($"list_loaded_sources 缺少字段 {field}");
        }

        list["dbc"]!["messages"]!.GetValue<int>().Should().BeGreaterThan(0);

        var reset = JsonNode.Parse(session.ResetSession())!;
        reset["ok"]!.GetValue<bool>().Should().BeTrue();
        (reset["removed_sources"]!.GetValue<int>()).Should().Be(1);

        var after = JsonNode.Parse(session.ListLoadedSources())!;
        after["traces"]!.AsArray().Should().BeEmpty();
        after["dbc"].Should().BeNull();
    }
}
