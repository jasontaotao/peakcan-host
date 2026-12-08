using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.Analysis.ChatTools;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Analysis.Nm;
using PeakCan.Host.Core.Analysis.Nm;
using PeakCan.Host.Mcp.Context;
using PeakCan.Host.Mcp.Session;
using PeakCan.Host.Mcp.Tools;
using Xunit;

namespace PeakCan.Host.Mcp.Tests.Tools;

/// <summary>
/// spec §11.2：在真实 fixture 上验证 MCP 暴露的分析工具输出字段契约。
/// 桌面端与 headless 端共用同一批工具实现，因此这里断言的是工具本体的
/// 顶层字段集合；MCP 适配层附加的字段（get_trace_info.dbc_id_coverage）
/// 单独断言。
/// </summary>
public sealed class ToolFieldContractTests
{
    private static readonly string[] SearchSignalKeys =
        ["query_terms", "total_hits", "results"];

    private static readonly string[] TraceInfoKeys =
        ["total_duration", "source_count", "dbc_loaded", "sources", "dbc_id_coverage"];

    // GetNmOverviewTool 成功路径的完整根字段集合（见 GetNmOverviewTool.ExecuteCoreAsync）。
    private static readonly string[] NmOverviewKeys =
    [
        "source_id", "channel", "dbc_path", "dbc_hash", "semantics_available",
        "unknowns", "assumptions", "truncated", "window", "standard_id", "direction",
        "episodes", "messages", "data_quality_failed", "data_quality",
        "rule_evaluations", "clause_coverage", "findings", "observations",
        "silence_phases", "unmodeled_rules", "capabilities", "missing_inputs", "truncations",
    ];

    private static async Task<(HeadlessTraceStore Store, HeadlessChatToolContext Ctx, SessionTools Session)>
        LoadFixtureSessionAsync()
    {
        var store = new HeadlessTraceStore();
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        var noProfilesRoot = Path.Combine(
            Path.GetTempPath(), "peakcan-mcp-tests", Guid.NewGuid().ToString("N"));
        var nm = new NmAnalysisService(store, dbc)
        {
            // 两个 profile 根都固定为不存在的目录：开发机 %APPDATA%\PeakCan\profiles
            // 或测试输出目录的企标文件可能改变候选/选中结果，字段契约测试不能依赖
            // 机器状态与 profile 数量。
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

    private static void AssertHasTopLevelKeys(JsonObject json, string[] expected)
    {
        foreach (var key in expected)
            json.ContainsKey(key).Should().BeTrue($"缺少文档化的顶层字段 {key}");
    }

    [Fact]
    public async Task SearchSignals_Output_HasDocumentedTopLevelKeys()
    {
        var (store, ctx, _) = await LoadFixtureSessionAsync();
        await using var storeGuard = store;
        using var ctxGuard = ctx;

        var tool = new SearchSignalsTool(ctx, NullLogger<SearchSignalsTool>.Instance);
        var raw = await tool.ExecuteAsync("""{"terms":["temp"]}""", default);
        var json = JsonNode.Parse(raw)!.AsObject();

        AssertHasTopLevelKeys(json, SearchSignalKeys);
        json["query_terms"].Should().BeOfType<JsonArray>();
        json["results"].Should().BeOfType<JsonArray>();
        json["total_hits"]!.GetValue<int>().Should().BeGreaterThan(0,
            "pure_electric_v4.6.dbc 含 temp/temperature 类信号");
    }

    [Fact]
    public async Task GetTraceInfo_Output_HasDocumentedTopLevelKeys_IncludingCoverage()
    {
        var (store, ctx, session) = await LoadFixtureSessionAsync();
        await using var storeGuard = store;
        using var ctxGuard = ctx;

        var inner = new GetTraceInfoTool(ctx, NullLogger<GetTraceInfoTool>.Instance);
        var tool = new GetTraceInfoWithCoverageTool(inner, session);
        var raw = await tool.ExecuteAsync("{}", default);
        var json = JsonNode.Parse(raw)!.AsObject();

        AssertHasTopLevelKeys(json, TraceInfoKeys);
        json["source_count"]!.GetValue<int>().Should().Be(1);
        json["dbc_loaded"]!.GetValue<bool>().Should().BeTrue();
        json["sources"].Should().BeOfType<JsonArray>();
        // DBC 已加载且 trace 有帧：覆盖率对象必须非 null（即使 ID 交集为 0）。
        json["dbc_id_coverage"].Should().NotBeNull();
        json["dbc_id_coverage"]!["matched_ids"].Should().NotBeNull();
    }

    [Fact]
    public async Task GetNmOverview_Output_HasRealSuccessShape()
    {
        var (store, ctx, _) = await LoadFixtureSessionAsync();
        await using var storeGuard = store;
        using var ctxGuard = ctx;

        var tool = new GetNmOverviewTool(ctx, NullLogger<GetNmOverviewTool>.Instance);
        var raw = await tool.ExecuteAsync("{}", default);
        var json = JsonNode.Parse(raw)!.AsObject();

        // 本 fixture 的 DBC 没有 CANNM/NmMessage 标记，trace 也没有 NM 帧；
        // 工具按 AC5 契约返回成功空结果（不是 error）：空 messages、
        // IdentifyMessages 不可用、assumptions 明确说明未发现 NM 帧。
        json.ContainsKey("error").Should().BeFalse();
        AssertHasTopLevelKeys(json, NmOverviewKeys);

        json["messages"].Should().BeOfType<JsonArray>();
        json["messages"]!.AsArray().Should().BeEmpty();
        json["assumptions"]!.AsArray()
            .Select(a => a!.GetValue<string>())
            .Should().Contain(a => a.Contains("未发现 NM 帧"));

        var identify = json["capabilities"]!.AsArray()
            .Single(c => c!["capability"]!.GetValue<string>() == nameof(NmCapability.IdentifyMessages))!;
        identify["available"]!.GetValue<bool>().Should().BeFalse();
        json["missing_inputs"]!.AsArray()
            .Should().Contain(m => m!["capability"]!.GetValue<string>() == nameof(NmCapability.IdentifyMessages));
    }

    [Fact]
    public async Task SampleSignalsAt_Output_HasDocumentedTopLevelKeys()
    {
        var (store, ctx, _) = await LoadFixtureSessionAsync();
        await using var storeGuard = store;
        using var ctxGuard = ctx;

        var search = new SearchSignalsTool(ctx, NullLogger<SearchSignalsTool>.Instance);
        var searchJson = JsonNode.Parse(
            await search.ExecuteAsync("""{"terms":["temp"]}""", default))!;
        var key = searchJson["results"]!.AsArray()[0]!["signal_key"]!.GetValue<string>();

        var tool = new SampleSignalsAtTool(ctx, NullLogger<SampleSignalsAtTool>.Instance);
        var raw = await tool.ExecuteAsync(
            $$"""{"signal_keys":["{{key}}"],"timestamps":[0.5]}""", default);
        var json = JsonNode.Parse(raw)!.AsObject();

        json.ContainsKey("signals").Should().BeTrue();
        json["signals"].Should().BeOfType<JsonArray>();
        json["backend_info"].Should().BeOfType<JsonObject>();
        json["backend_info"]!["source_count"]!.GetValue<int>().Should().Be(1);
        json["backend_info"]!["composed_frame_count"]!.GetValue<int>().Should().BeGreaterThan(0);

        // spec §8.2：契约测试必须覆盖样本字段集合；spec §4.5 规定每个样本固定
        // 携带 t/v/frame_t/age。0.5s 可能早于首帧（before_first_frame），值可为
        // null，但字段本身必须存在，因此这里只断言键存在、不断言值。
        var signals = json["signals"]!.AsArray();
        signals.Should().HaveCount(1);
        var signal = signals[0]!.AsObject();
        signal["key"]!.GetValue<string>().Should().Be(key);
        var samples = signal["samples"]!.AsArray();
        samples.Should().HaveCount(1);
        var sample = samples[0]!.AsObject();
        foreach (var field in new[] { "t", "v", "frame_t", "age" })
            sample.ContainsKey(field).Should().BeTrue($"样本缺少固定字段 {field}");
    }
}
