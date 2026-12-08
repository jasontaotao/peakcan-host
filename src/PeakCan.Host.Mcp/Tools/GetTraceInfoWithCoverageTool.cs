using System.Text.Json;
using System.Text.Json.Nodes;
using PeakCan.HIL.Core.Analysis.Chat;
using PeakCan.Host.Analysis.ChatTools;

namespace PeakCan.Host.Mcp.Tools;

/// <summary>
/// MCP 专用的 <c>get_trace_info</c> 包装：在内层工具输出上补充
/// <c>dbc_id_coverage</c>（spec §5.4）。名称与参数 schema 完全委托给内层
/// <see cref="GetTraceInfoTool"/>，因此桌面端共用的工具实现与契约不受影响。
/// <para>
/// 内层输出不是 JSON 对象或带顶层 <c>error</c> 时原样返回，不追加字段。
/// </para>
/// </summary>
public sealed class GetTraceInfoWithCoverageTool : IChatTool
{
    private readonly GetTraceInfoTool _inner;
    private readonly SessionTools _session;

    public GetTraceInfoWithCoverageTool(GetTraceInfoTool inner, SessionTools session)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _session = session ?? throw new ArgumentNullException(nameof(session));
    }

    public string Name => _inner.Name;

    public ChatToolDefinition Definition => _inner.Definition;

    public async Task<string> ExecuteAsync(string argsJson, CancellationToken ct)
    {
        var text = await _inner.ExecuteAsync(argsJson, ct).ConfigureAwait(false);

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return text;
        }

        if (root is not JsonObject obj || obj.ContainsKey("error")) return text;

        // 键始终存在：null 表示「没有 DBC 或没有帧」，与「字段缺失」区分开。
        obj["dbc_id_coverage"] = _session.BuildDbcCoverageForSource();
        return obj.ToJsonString();
    }
}
