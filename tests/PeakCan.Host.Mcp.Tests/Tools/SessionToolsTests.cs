using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Analysis.Nm;
using PeakCan.Host.Mcp.Context;
using PeakCan.Host.Mcp.Session;
using PeakCan.Host.Mcp.Tools;
using Xunit;

namespace PeakCan.Host.Mcp.Tests.Tools;

public sealed class SessionToolsTests
{
    private static (SessionTools Tools, HeadlessChatToolContext Ctx) NewSession()
    {
        var store = new HeadlessTraceStore();
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        var ctx = new HeadlessChatToolContext(store, dbc, new NmAnalysisService(store, dbc));
        return (new SessionTools(store, dbc, ctx), ctx);
    }

    private static SessionTools NewTools() => NewSession().Tools;

    [Fact]
    public async Task LoadDbc_MissingFile_ReturnsErrorAndKeepsPrevious()
    {
        var tools = NewTools();
        var first = await tools.LoadDbcAsync("Fixtures/Can/pure_electric_v4.6.dbc", default);
        var second = await tools.LoadDbcAsync("Fixtures/missing.dbc", default);
        first.Should().Contain("\"ok\":true");
        second.Should().Contain("\"ok\":false");
        second.Should().Contain("previous_retained");
    }

    [Fact]
    public async Task LoadDbc_SecondLoad_ReportsReplacementAndOldPath()
    {
        // spec §11.4：成功替换旧文档时必须显式返回 replaced / old_path。
        var tools = NewTools();
        const string path = "Fixtures/Can/pure_electric_v4.6.dbc";
        var first = await tools.LoadDbcAsync(path, default);
        var second = JsonNode.Parse(await tools.LoadDbcAsync(path, default))!.AsObject();

        first.Should().Contain("\"ok\":true");
        second["ok"]!.GetValue<bool>().Should().BeTrue();
        second["replaced"]!.GetValue<bool>().Should().BeTrue();
        // DbcService 的 SourcePath 是解析后的绝对路径，不是原始相对路径。
        second["old_path"]!.GetValue<string>().Should().Be(Path.GetFullPath(path));
        second["previous_retained"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task LoadTrace_RelativeMissing_ErrorContainsCwd()
    {
        var tools = NewTools();
        var reply = await tools.LoadTraceAsync("nope.asc", default);
        reply.Should().Contain("cwd");
        reply.Should().Contain("resolved_path");
    }

    [Fact]
    public async Task ResetSession_ClearsEverything()
    {
        var tools = NewTools();
        await tools.LoadTraceAsync("Fixtures/Can/Logging.asc", default);
        var reply = tools.ResetSession();
        reply.Should().Contain("\"ok\":true");
        tools.ListLoadedSources().Should().Contain("\"traces\":[]");
    }

    [Fact]
    public async Task RemoveTrace_InvalidatesComposedFrameCache()
    {
        var (tools, ctx) = NewSession();
        var reply = await tools.LoadTraceAsync("Fixtures/Can/Logging.asc", default);
        var sourceId = JsonNode.Parse(reply)!["source_id"]!.GetValue<string>();

        ctx.GetFrames(sourceId).Should().NotBeEmpty();

        var removed = await tools.RemoveTraceAsync(sourceId);
        removed.Should().Contain("\"ok\":true");
        ctx.GetFrames(sourceId).Should().BeEmpty();
    }
}
