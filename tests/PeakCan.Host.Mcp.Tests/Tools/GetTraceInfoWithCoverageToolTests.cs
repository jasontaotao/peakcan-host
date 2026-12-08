using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.Analysis.ChatTools;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Analysis.Nm;
using PeakCan.Host.Mcp.Context;
using PeakCan.Host.Mcp.Session;
using PeakCan.Host.Mcp.Tools;
using Xunit;

namespace PeakCan.Host.Mcp.Tests.Tools;

public sealed class GetTraceInfoWithCoverageToolTests
{
    private static (SessionTools Session, HeadlessChatToolContext Ctx, HeadlessTraceStore Store) NewSession()
    {
        var store = new HeadlessTraceStore();
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        var ctx = new HeadlessChatToolContext(store, dbc, new NmAnalysisService(store, dbc));
        return (new SessionTools(store, dbc, ctx), ctx, store);
    }

    private static (GetTraceInfoTool Inner, GetTraceInfoWithCoverageTool Wrapper) NewTools(
        HeadlessChatToolContext ctx, SessionTools session)
    {
        var inner = new GetTraceInfoTool(ctx, NullLogger<GetTraceInfoTool>.Instance);
        return (inner, new GetTraceInfoWithCoverageTool(inner, session));
    }

    [Fact]
    public async Task ExecuteAsync_WithDbcAndMatchingTrace_AddsCoverage()
    {
        var (session, ctx, store) = NewSession();
        await using var storeGuard = store;
        using var ctxGuard = ctx;

        await session.LoadDbcAsync("Fixtures/Can/pure_electric_v4.6.dbc", default);
        // Logging.asc 与 pure_electric DBC 的 CAN ID 交集为 0（实测 0/86），
        // 无法证明 matched_ids 的计算路径；gbt fixture 与同一 DBC 匹配 27 个 ID。
        await session.LoadTraceAsync("Fixtures/Can/gbt27930-charge-hiccup-1.3s.asc", default);

        var (_, wrapper) = NewTools(ctx, session);

        var root = JsonNode.Parse(await wrapper.ExecuteAsync("{}", default))!.AsObject();
        var coverage = root["dbc_id_coverage"];
        coverage.Should().NotBeNull();
        coverage!["matched_ids"]!.GetValue<int>().Should().BeGreaterThan(0);
        coverage["total_ids_in_trace"]!.GetValue<int>().Should().BeGreaterThan(0);
        coverage["unmatched_sample"].Should().BeOfType<JsonArray>();
    }

    [Fact]
    public async Task ExecuteAsync_WithoutDbc_EmitsNullCoverageKey()
    {
        var (session, ctx, store) = NewSession();
        await using var storeGuard = store;
        using var ctxGuard = ctx;

        await session.LoadTraceAsync("Fixtures/Can/gbt27930-charge-hiccup-1.3s.asc", default);
        var (_, wrapper) = NewTools(ctx, session);

        var root = JsonNode.Parse(await wrapper.ExecuteAsync("{}", default))!.AsObject();

        // 键必须存在：null 表示「没有 DBC」，缺失会让 agent 无法区分两种状态。
        root.ContainsKey("dbc_id_coverage").Should().BeTrue();
        root["dbc_id_coverage"].Should().BeNull();
    }

    [Fact]
    public async Task Definition_IsTheInnerToolDefinition()
    {
        var (session, ctx, store) = NewSession();
        await using var storeGuard = store;
        using var ctxGuard = ctx;

        var (inner, wrapper) = NewTools(ctx, session);

        wrapper.Name.Should().Be("get_trace_info");
        wrapper.Definition.Should().BeSameAs(inner.Definition);
    }
}
