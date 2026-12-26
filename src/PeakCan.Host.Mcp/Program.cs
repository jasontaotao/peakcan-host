using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Analysis.Nm;
using PeakCan.Host.Mcp;
using PeakCan.Host.Mcp.Adapter;
using PeakCan.Host.Mcp.Context;
using PeakCan.Host.Mcp.Session;
using PeakCan.Host.Mcp.Tools;

var builder = Host.CreateApplicationBuilder(args);

// stdout 属于 MCP 协议，日志一律走 stderr。
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

var store = new HeadlessTraceStore();
var dbc = new DbcService(NullLoggerFactory.Instance.CreateLogger<DbcService>());
var nm = new NmAnalysisService(store, dbc);
var ctx = new HeadlessChatToolContext(store, dbc, nm);
var session = new SessionTools(store, dbc, ctx);
var evidence = new HeadlessEvidenceQuery(store);
var catalog = ToolCatalog.Build(ctx, session, evidence);
var gate = new SerialGate();

builder.Services
    .AddMcpServer(options =>
    {
        // Version follows the assembly version (src/Directory.Build.props) so
        // MCP clients see the same version as the shipped package.
        var assemblyVersion = typeof(ToolCatalog).Assembly.GetName().Version;
        options.ServerInfo = new Implementation
        {
            Name = "peakcan-mcp",
            Version = assemblyVersion is null ? "0.0.0" : assemblyVersion.ToString(3),
        };
        options.ServerInstructions = Instructions.Text;
    })
    .WithStdioServerTransport()
    .WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [.. catalog.Tools] }))
    .WithCallToolHandler(async (request, ct) =>
    {
        var name = request.Params?.Name ?? "";
        var args = request.Params?.Arguments is { } a
            ? JsonSerializer.Serialize(a)
            : "{}";

        using var _ = await gate.EnterAsync(ct);

        if (catalog.Executors.TryGetValue(name, out var tool))
            return await McpToolAdapter.InvokeAsync(name, tool, args, ct);

        return new CallToolResult
        {
            IsError = true,
            Content =
            [
                new TextContentBlock
                {
                    Text = JsonSerializer.Serialize(new
                    {
                        error = $"unknown tool: {name}",
                        hint = "call tools/list",
                    }),
                },
            ],
        };
    });

var host = builder.Build();
try
{
    await host.RunAsync();
}
finally
{
    // 进程退出时释放会话状态（spec §6.5）：HeadlessTraceStore 持有全部
    // TraceViewerService 实例，必须随宿主一起释放。
    await store.DisposeAsync();
    ctx.Dispose();
}
