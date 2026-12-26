using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.Analysis.ChatTools;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Analysis.Nm;
using PeakCan.Host.Mcp;
using PeakCan.Host.Mcp.Context;
using PeakCan.Host.Mcp.Session;
using PeakCan.Host.Mcp.Tools;
using Xunit;

namespace PeakCan.Host.Mcp.Tests;

public sealed class ToolCatalogTests
{
    [Fact]
    public void Catalog_Has20ToolsWithValidSchemas()
    {
        // SessionTools 需要与 store/dbc 同源的 HeadlessChatToolContext（R15）；
        // 分析工具的上下文只需满足 IChatToolContext 契约，与清单无关。
        var store = new HeadlessTraceStore();
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        var nm = new NmAnalysisService(store, dbc);
        var sessionCtx = new HeadlessChatToolContext(store, dbc, nm);
        var session = new SessionTools(store, dbc, sessionCtx);

        var ctx = Substitute.For<IChatToolContext>();

        var catalog = ToolCatalog.Build(ctx, session, new HeadlessEvidenceQuery(store));

        var expected = new[]
        {
            "search_signals", "get_signal_overview", "anomaly_scan",
            "get_dbc_signal", "get_dbc_message", "find_related_signals",
            "search_signal_trace", "analyze_timing_sequence",
            "get_trace_info", "get_dbc_info",
            "get_nm_profile", "get_nm_overview", "get_nm_events",
            "query_evidence",
            "sample_signals_at",
            "load_trace", "remove_trace", "load_dbc",
            "reset_session", "list_loaded_sources",
        };

        catalog.Tools.Should().HaveCount(20);
        catalog.Tools.Select(t => t.Name).Distinct().Should().HaveCount(20);
        catalog.Tools.Select(t => t.Name).Should().BeEquivalentTo(expected);
        catalog.Tools.Should().OnlyContain(
            t => t.InputSchema.ValueKind == System.Text.Json.JsonValueKind.Object);
        catalog.Executors.Count.Should().Be(20);
    }
}
