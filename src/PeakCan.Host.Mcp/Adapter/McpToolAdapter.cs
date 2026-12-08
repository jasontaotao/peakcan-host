using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using PeakCan.HIL.Core.Analysis.Chat;

namespace PeakCan.Host.Mcp.Adapter;

/// <summary>
/// 把 <see cref="IChatTool"/> 适配为 MCP 工具定义与调用结果：
/// 描述覆盖、通用输出预算、顶层错误判定（spec §6.2）。
/// </summary>
public static class McpToolAdapter
{
    public static IReadOnlyList<Tool> BuildTools(
        IEnumerable<IChatTool> tools,
        IReadOnlyDictionary<string, string>? descriptionOverrides = null)
    {
        return tools.Select(t =>
        {
            var def = t.Definition;
            var description = descriptionOverrides?.TryGetValue(t.Name, out var o) == true
                ? o
                : def.Description;
            return new Tool
            {
                Name = t.Name,
                Description = description,
                InputSchema = JsonSerializer.SerializeToElement(def.Parameters),
            };
        }).ToArray();
    }

    /// <summary>单个 events 数组保留的最大条数。</summary>
    private const int MaxEvents = 200;

    /// <summary>单个字符串保留的最大字符数。</summary>
    private const int MaxStringChars = 8192;

    private const string TruncationSuffix = "…(truncated)";

    public static async Task<CallToolResult> InvokeAsync(
        string toolName, IChatTool tool, string argsJson, CancellationToken ct)
    {
        string text;
        try
        {
            text = await tool.ExecuteAsync(argsJson, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // R14: 会话工具（DelegateChatTool 包装）可能直接抛出未包装异常；
            // 不能让异常逃出 MCP 调用边界。
            return new CallToolResult
            {
                IsError = true,
                Content =
                [
                    new TextContentBlock
                    {
                        Text = JsonSerializer.Serialize(new
                        {
                            error = ex.Message,
                            hint = "retry, or call list_loaded_sources to verify session state",
                        }),
                    },
                ],
            };
        }

        // 通用输出预算：所有工具结果统一处理，不按工具名特判——
        // 否则 sequence_summary、get_signal_overview 的嵌套 events 等
        // 大字段会绕过 analyze_timing_sequence 的顶层截断。
        text = ApplyOutputBudget(text);

        return new CallToolResult
        {
            IsError = IsTopLevelError(text),
            Content = [new TextContentBlock { Text = text }],
        };
    }

    /// <summary>
    /// 递归输出预算（spec §6.2），对所有工具结果一致生效：
    /// <list type="bullet">
    ///   <item>任意名为 <c>events</c> 的数组超过 <see cref="MaxEvents"/> 条时，
    ///     保留前 <see cref="MaxEvents"/> 条，并在同一对象上写入
    ///     <c>truncated:true</c> / <c>total_events</c>。</item>
    ///   <item>任意字符串超过 <see cref="MaxStringChars"/> 字符时截断并附加
    ///     <see cref="TruncationSuffix"/>。</item>
    /// </list>
    /// 其他结构保持不变；没有任何截断时返回原文（避免无谓的重序列化），
    /// 解析失败也原样返回，绝不因预算处理抛异常。
    /// </summary>
    private static string ApplyOutputBudget(string json)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return json;
        }
        if (root is null) return json;

        return TruncateNode(root) ? root.ToJsonString() : json;
    }

    private static bool TruncateNode(JsonNode node) => node switch
    {
        JsonObject obj => TruncateObject(obj),
        JsonArray arr => TruncateArray(arr),
        _ => false,
    };

    private static bool TruncateObject(JsonObject obj)
    {
        var changed = false;
        // 属性可能在遍历中被替换（events 截断），先取快照再枚举。
        foreach (var (name, value) in obj.ToList())
        {
            if (value is null) continue;

            if (name == "events"
                && value is JsonArray events
                && events.Count > MaxEvents)
            {
                var total = events.Count;
                var kept = new JsonArray();
                foreach (var item in events.Take(MaxEvents))
                    kept.Add(item?.DeepClone());

                obj[name] = kept;
                obj["truncated"] = true;
                obj["total_events"] = total;
                changed = true;

                // 保留的元素仍要过字符串预算。
                changed |= TruncateArray(kept);
                continue;
            }

            changed |= TruncateValue(obj, name, value);
        }
        return changed;
    }

    private static bool TruncateValue(JsonObject parent, string name, JsonNode value)
    {
        if (value is JsonValue scalar
            && scalar.TryGetValue<string>(out var s)
            && s.Length > MaxStringChars)
        {
            parent[name] = s[..MaxStringChars] + TruncationSuffix;
            return true;
        }
        return TruncateNode(value);
    }

    private static bool TruncateArray(JsonArray arr)
    {
        var changed = false;
        for (var i = 0; i < arr.Count; i++)
        {
            var item = arr[i];
            if (item is null) continue;

            if (item is JsonValue scalar
                && scalar.TryGetValue<string>(out var s)
                && s.Length > MaxStringChars)
            {
                arr[i] = s[..MaxStringChars] + TruncationSuffix;
                changed = true;
                continue;
            }

            changed |= TruncateNode(item);
        }
        return changed;
    }

    private static bool IsTopLevelError(string json)
    {
        try
        {
            var node = JsonNode.Parse(json);
            if (node is not JsonObject obj) return false;
            if (obj.ContainsKey("error")) return true;
            return obj["ok"] is JsonValue v && v.TryGetValue<bool>(out var ok) && !ok;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
