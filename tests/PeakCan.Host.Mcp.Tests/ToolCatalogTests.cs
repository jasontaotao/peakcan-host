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
    public void Catalog_Has18ToolsWithValidSchemas()
    {
        // SessionTools 需要与 store/dbc 同源的 HeadlessChatToolContext（R15）；
        // 分析工具的上下文只需满足 IChatToolContext 契约，与清单无关。
        var store = new HeadlessTraceStore();
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        var nm = new NmAnalysisService(store, dbc);
        var sessionCtx = new HeadlessChatToolContext(store, dbc, nm);
        var session = new SessionTools(store, dbc, sessionCtx);

        var ctx = Substitute.For<IChatToolContext>();

        var catalog = ToolCatalog.Build(ctx, session);

        catalog.Tools.Should().HaveCount(18);
        catalog.Tools.Select(t => t.Name).Distinct().Should().HaveCount(18);
        catalog.Tools.Should().OnlyContain(
            t => t.InputSchema.ValueKind == System.Text.Json.JsonValueKind.Object);
        catalog.Executors.Count.Should().Be(18);
    }
}
