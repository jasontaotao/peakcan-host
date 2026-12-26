using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using PeakCan.HIL.Core.Analysis.Chat;
using PeakCan.Host.Analysis.ChatTools;
using PeakCan.Host.Analysis.Evidence;
using PeakCan.Host.Mcp.Adapter;
using PeakCan.Host.Mcp.Tools;

namespace PeakCan.Host.Mcp;

public sealed record ToolCatalogResult(
    IReadOnlyList<Tool> Tools,
    IReadOnlyDictionary<string, IChatTool> Executors);

public static class ToolCatalog
{
    public static ToolCatalogResult Build(
        IChatToolContext ctx, SessionTools session, IEvidenceQuery evidenceQuery)
    {
        var nf = NullLoggerFactory.Instance;
        // get_trace_info 在 MCP 层加 dbc_id_coverage（spec §5.4），内层工具保持共享实现不变。
        var getTraceInfo = new GetTraceInfoTool(ctx, nf.CreateLogger<GetTraceInfoTool>());
        var analysis = new IChatTool[]
        {
            new SearchSignalsTool(ctx, nf.CreateLogger<SearchSignalsTool>()),
            new GetSignalOverviewTool(ctx, nf.CreateLogger<GetSignalOverviewTool>()),
            new AnomalyScanTool(ctx, nf.CreateLogger<AnomalyScanTool>()),
            new GetDbcSignalTool(ctx, nf.CreateLogger<GetDbcSignalTool>()),
            new GetDbcMessageTool(ctx, nf.CreateLogger<GetDbcMessageTool>()),
            new FindRelatedSignalsTool(ctx, nf.CreateLogger<FindRelatedSignalsTool>()),
            new SearchSignalTraceTool(ctx, nf.CreateLogger<SearchSignalTraceTool>()),
            new SampleSignalsAtTool(ctx, nf.CreateLogger<SampleSignalsAtTool>()),
            new AnalyzeTimingSequenceTool(ctx, nf.CreateLogger<AnalyzeTimingSequenceTool>()),
            new GetTraceInfoWithCoverageTool(getTraceInfo, session),
            new GetDbcInfoTool(ctx, nf.CreateLogger<GetDbcInfoTool>()),
            new GetNmProfileTool(ctx, nf.CreateLogger<GetNmProfileTool>()),
            new GetNmOverviewTool(ctx, nf.CreateLogger<GetNmOverviewTool>()),
            new GetNmEventsTool(ctx, nf.CreateLogger<GetNmEventsTool>()),
            new QueryEvidenceTool(evidenceQuery, nf.CreateLogger<QueryEvidenceTool>()),
        };

        var sessionTools = new IChatTool[]
        {
            new DelegateChatTool(
                "load_trace",
                "Load an ASC/BLF trace. First load becomes master. Returns source_id, channels, and DBC coverage. Non-NM analysis tools aggregate all loaded sources; sample_signals_at requires an explicit source per key when multiple are loaded.",
                """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"],"additionalProperties":false}""",
                (args, ct) => session.LoadTraceAsync(JsonArgs.String(args, "path"), ct)),
            new DelegateChatTool(
                "remove_trace",
                "Unload a trace source by source_id. Falls back to the first remaining source when the master is removed.",
                """{"type":"object","properties":{"source_id":{"type":"string"}},"required":["source_id"],"additionalProperties":false}""",
                (args, _) => session.RemoveTraceAsync(JsonArgs.String(args, "source_id"))),
            new DelegateChatTool(
                "load_dbc",
                "Load or replace the DBC. Reports ok:false when parsing fails; the previous DBC is retained.",
                """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"],"additionalProperties":false}""",
                (args, ct) => session.LoadDbcAsync(JsonArgs.String(args, "path"), ct)),
            new DelegateChatTool(
                "reset_session",
                "Clear all loaded traces, the DBC and analysis caches.",
                """{"type":"object","properties":{},"additionalProperties":false}""",
                (_, _) => Task.FromResult(session.ResetSession())),
            new DelegateChatTool(
                "list_loaded_sources",
                "List only the currently loaded traces and DBC (not files on disk), including channels and master. Non-NM analysis tools aggregate all loaded sources; sample_signals_at requires an explicit source per key when multiple are loaded.",
                """{"type":"object","properties":{},"additionalProperties":false}""",
                (_, _) => Task.FromResult(session.ListLoadedSources())),
        };

        var all = analysis.Concat(sessionTools).ToArray();
        return new ToolCatalogResult(
            McpToolAdapter.BuildTools(all, DescriptionOverrides),
            all.ToDictionary(t => t.Name, StringComparer.Ordinal));
    }

    private static readonly IReadOnlyDictionary<string, string> DescriptionOverrides =
        new Dictionary<string, string>
        {
            ["search_signal_trace"] =
                "Search signal values over a time window. window_ref MUST be 'absolute' in headless mode; green_anchor/blue_anchor are not available. Pass the optional channels array (parallel to signal_keys) to pin a CAN channel; an unpinned key whose matched frames span multiple channels returns an error.",
            ["analyze_timing_sequence"] =
                "Analyze event ordering in a time window. Pass signal_keys explicitly; there is no watch list in headless mode.",
            ["get_trace_info"] =
                "Trace session metadata. current_timestamp is always 0 in headless mode; use list_loaded_sources for channels.",
        };
}

/// <summary>把一段委托包装成 IChatTool，供会话工具复用。</summary>
internal sealed class DelegateChatTool : IChatTool
{
    private readonly Func<string, CancellationToken, Task<string>> _execute;

    public DelegateChatTool(
        string name,
        string description,
        string schemaJson,
        Func<string, CancellationToken, Task<string>> execute)
    {
        Name = name;
        Definition = new ChatToolDefinition(name, description, JsonNode.Parse(schemaJson)!);
        _execute = execute;
    }

    public string Name { get; }

    public ChatToolDefinition Definition { get; }

    public Task<string> ExecuteAsync(string argsJson, CancellationToken ct) => _execute(argsJson, ct);
}

/// <summary>会话工具的参数读取。参数缺失时返回空串，由实现报结构化错误。</summary>
internal static class JsonArgs
{
    public static string String(string argsJson, string name)
    {
        var node = JsonNode.Parse(argsJson);
        return node?[name]?.GetValue<string>() ?? "";
    }
}
