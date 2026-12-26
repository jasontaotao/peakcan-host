using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using PeakCan.Host.Analysis.Evidence;
using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Evidence;

namespace PeakCan.Host.Analysis.ChatTools;

/// <summary>
/// 证据摘要查询工具：把 <see cref="IEvidenceQuery"/> 暴露给聊天代理（列表/搜索/引用类），
/// 不做原始数据解码；原始数据类工具继续走 <see cref="IChatToolContext"/>。
/// </summary>
public sealed class QueryEvidenceTool : ChatToolBase
{
    private const string DefinitionSchema =
        """
        {
          "type": "object",
          "properties": {
            "kind": {
              "type": "string",
              "enum": ["frame", "signal", "uds_transaction", "uds_offline_transaction", "anomaly", "test_step"],
              "description": "Evidence category to query."
            },
            "source_id": {
              "type": "string",
              "description": "Optional data source id. Must be paired with revision."
            },
            "revision": {
              "type": "integer",
              "minimum": 0,
              "description": "Optional data source revision. Must be paired with source_id; stale revisions yield an empty page."
            },
            "channel_handle": {
              "type": "integer",
              "minimum": 0,
              "maximum": 65535,
              "description": "Optional CAN channel handle filter."
            },
            "from_microseconds": {
              "type": "integer",
              "minimum": 0,
              "description": "Optional inclusive lower timestamp bound (microseconds)."
            },
            "to_microseconds": {
              "type": "integer",
              "minimum": 0,
              "description": "Optional inclusive upper timestamp bound (microseconds)."
            },
            "offset": {
              "type": "integer",
              "minimum": 0,
              "default": 0,
              "description": "Pagination offset (default 0)."
            },
            "max_results": {
              "type": "integer",
              "minimum": 1,
              "default": 200,
              "description": "Page size (default 200, capped at 1000)."
            }
          },
          "required": ["kind"],
          "additionalProperties": false
        }
        """;

    private static readonly Dictionary<string, EvidenceKind> KindByName =
        new(StringComparer.Ordinal)
        {
            ["frame"] = EvidenceKind.Frame,
            ["signal"] = EvidenceKind.Signal,
            ["uds_transaction"] = EvidenceKind.UdsTransaction,
            ["uds_offline_transaction"] = EvidenceKind.UdsOfflineTransaction,
            ["anomaly"] = EvidenceKind.Anomaly,
            ["test_step"] = EvidenceKind.TestStep,
        };

    private readonly IEvidenceQuery _query;

    public QueryEvidenceTool(IEvidenceQuery query, ILogger<QueryEvidenceTool> logger)
        : base(
            "query_evidence",
            "Query paginated evidence summaries (frames, latest signal values, UDS offline transactions) by kind, source version, channel and time window. Use for listing, searching or citing evidence; raw data decoding stays in specialized tools.",
            DefinitionSchema,
            logger)
    {
        _query = query ?? throw new ArgumentNullException(nameof(query));
    }

    protected override async Task<string> ExecuteCoreAsync(string argsJson, CancellationToken ct)
    {
        var args = ParseArgs(argsJson);
        var query = BuildQuery(args);
        var page = await _query.QueryAsync(query, ct).ConfigureAwait(false);

        var items = new JsonArray();
        foreach (var item in page.Items)
        {
            items.Add(new JsonObject
            {
                ["kind"] = KindName(item.Kind),
                ["source_id"] = JsonValue.Create(item.Source.SourceId),
                ["revision"] = JsonValue.Create(item.Source.Revision),
                ["channel_handle"] = item.ChannelHandle.HasValue
                    ? JsonValue.Create(item.ChannelHandle.Value)
                    : null,
                ["timestamp_microseconds"] = JsonValue.Create(item.TimestampMicroseconds),
                ["label"] = JsonValue.Create(item.Label),
                ["detail"] = JsonValue.Create(item.Detail),
            });
        }

        var root = new JsonObject
        {
            ["items"] = items,
            ["total_count"] = JsonValue.Create(page.TotalCount),
            ["has_more"] = JsonValue.Create(page.HasMore),
        };
        if (page.SourceExpired)
            root["hint"] = "来源版本已过期或已卸载。请去掉 source_id 和 revision 重新查询，再使用返回的来源和版本。";
        return root.ToJsonString();
    }

    private static EvidenceQuery BuildQuery(JsonObject args)
    {
        var kind = ParseKind(args);
        var source = ParseSource(args);
        var channel = ParseChannel(args);
        var from = ParseOptionalNonNegative(args, "from_microseconds");
        var to = ParseOptionalNonNegative(args, "to_microseconds");
        if (from is { } f && to is { } t && f > t)
            throw new ArgumentException("from_microseconds 不能大于 to_microseconds");

        var offset = ParseOptionalNonNegative(args, "offset") ?? 0;
        var maxResults = ParseOptionalNonNegative(args, "max_results") ?? 200;
        if (offset > int.MaxValue)
            throw new ArgumentException("offset 超出范围");
        if (maxResults is < 1 or > int.MaxValue)
            throw new ArgumentException("max_results 必须为正整数");

        return new EvidenceQuery(
            kind,
            source,
            channel,
            from is { } fromValue ? (ulong)fromValue : null,
            to is { } toValue ? (ulong)toValue : null,
            (int)offset,
            (int)maxResults);
    }

    private static EvidenceKind ParseKind(JsonObject args)
    {
        if (args["kind"] is not JsonValue value
            || !value.TryGetValue<string>(out var raw)
            || !KindByName.TryGetValue(raw, out var kind))
        {
            throw new ArgumentException(
                "kind 必须是 frame/signal/uds_transaction/uds_offline_transaction/anomaly/test_step 之一");
        }

        return kind;
    }

    private static DataSourceKey? ParseSource(JsonObject args)
    {
        var sourceId = ParseOptionalString(args, "source_id");
        var revision = ParseOptionalNonNegative(args, "revision");
        if (sourceId is null && revision is null)
            return null;
        if (sourceId is null || revision is null)
            throw new ArgumentException("source_id 与 revision 必须成对提供");
        if (string.IsNullOrWhiteSpace(sourceId))
            throw new ArgumentException("source_id 不能为空");

        return new DataSourceKey(sourceId, revision.Value);
    }

    private static ushort? ParseChannel(JsonObject args)
    {
        var channel = ParseOptionalNonNegative(args, "channel_handle");
        if (channel is null)
            return null;
        if (channel > ushort.MaxValue)
            throw new ArgumentException("channel_handle 超出 0..65535 范围");
        return (ushort)channel.Value;
    }

    private static string? ParseOptionalString(JsonObject args, string name)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node is null)
            return null;
        if (node is not JsonValue value || !value.TryGetValue<string>(out var result))
            throw new ArgumentException($"{name} 必须是字符串");
        return result;
    }

    private static long? ParseOptionalNonNegative(JsonObject args, string name)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node is null)
            return null;
        if (node is not JsonValue value || !value.TryGetValue<long>(out var result))
            throw new ArgumentException($"{name} 必须是非负整数");
        if (result < 0)
            throw new ArgumentException($"{name} 必须是非负整数");
        return result;
    }

    private static string KindName(EvidenceKind kind) => kind switch
    {
        EvidenceKind.Frame => "frame",
        EvidenceKind.Signal => "signal",
        EvidenceKind.UdsTransaction => "uds_transaction",
        EvidenceKind.UdsOfflineTransaction => "uds_offline_transaction",
        EvidenceKind.Anomaly => "anomaly",
        EvidenceKind.TestStep => "test_step",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
