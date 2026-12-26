using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core.Analysis;
using PeakCan.HIL.Core.Analysis.Chat;
using PeakCan.Host.Core.Analysis;

namespace PeakCan.Host.App.Services.ChatTools;

/// <summary>
/// Tool <c>get_anchor_info</c>: reads the current watch list's green/blue/Δ
/// values for the assistant.
/// </summary>
/// <remarks>
/// <b>HIGH-1 fix (spec v2 patch):</b> reads <see cref="IChatToolContext.WatchedSignals"/>
/// row properties directly (<c>LatestValue</c>/<c>BlueLatestValue</c>/<c>DeltaValue</c>/
/// <c>LatestText</c>/<c>BlueText</c>/<c>DeltaText</c>) + the VM's anchor timestamps.
/// Does NOT read <c>CurrentAnchorSnapshot</c> - that snapshot is only populated by
/// <c>LockAnchor()</c> and does not update when <c>RefreshAtAnchor</c> runs, so
/// relying on it would never surface newly-added signals' anchor values.
/// </remarks>
public sealed class GetAnchorInfoTool : ChatToolBase
{
    private const string DefinitionSchema =
        """{"type":"object","properties":{},"additionalProperties":false}""";

    private readonly IChatToolContext _context;

    public GetAnchorInfoTool(IChatToolContext context, ILogger<GetAnchorInfoTool> logger)
        : base(
            "get_anchor_info",
            "Read the current watch list's green-anchor value, blue-anchor value, and delta (Δ) for each watched signal. Call after propose_to_watch_list to see the newly-added signals' anchor values.",
            DefinitionSchema,
            logger)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    protected override Task<string> ExecuteCoreAsync(string argsJson, CancellationToken ct)
    {
        var wallClockOrigin = _context.GetTraceInfo().WallClockOrigin;
        var root = new JsonObject
        {
            ["green_ts"] = NanOrNull(_context.AnchorTimestampSeconds),
            ["green_ts_label"] = double.IsNaN(_context.AnchorTimestampSeconds)
                ? null : TraceTimeFormatter.Format(_context.AnchorTimestampSeconds, wallClockOrigin),
            ["blue_ts"] = NanOrNull(_context.BlueAnchorTimestampSeconds),
            ["blue_ts_label"] = double.IsNaN(_context.BlueAnchorTimestampSeconds)
                ? null : TraceTimeFormatter.Format(_context.BlueAnchorTimestampSeconds, wallClockOrigin),
        };

        var dbc = _context.CurrentDbc;
        var signals = new JsonArray();
        foreach (var row in _context.WatchedSignals)
        {
            if (row.IsPlaceholder) continue;
            // 报文行的 key 带 "*" 哨兵、没有信号值；喂给模型只会产生无效引用。
            if (row.IsMessage) continue;
            // 扩展报文的键带 IDE 位（0x80000100）——同数值 ID 的标准/扩展
            // 报文因此可区分；DBC 不可用或报文已删时退回行内键。
            var msg = SignalKeyResolver.FindMessageForRow(dbc, row.CanIdHex, row.MessageName);
            signals.Add(new JsonObject
            {
                ["key"] = msg is null
                    ? row.SignalKey
                    : SignalKeyResolver.BuildKey(msg, row.SignalName, row.SourceId),
                ["message_name"] = row.MessageName,
                ["is_extended"] = msg is not null && SignalKeyResolver.IsExtended(msg.Id),
                ["channel"] = row.Channel is { } rowChannel
                    ? (JsonNode?)JsonValue.Create((int)rowChannel.Handle)
                    : null,
                ["channel_label"] = row.ChannelLabel,
                ["latest"] = NanOrNull(row.GreenAnchorValue),
                ["blue"] = NanOrNull(row.BlueLatestValue),
                ["delta"] = NanOrNull(row.DeltaValue),
                ["latest_text"] = row.GreenAnchorText,
                ["blue_text"] = row.BlueText,
                ["delta_text"] = row.DeltaText,
            });
        }

        root["signal_count"] = signals.Count;
        root["signals"] = signals;

        return Task.FromResult(root.ToJsonString());
    }

    /// <summary>JSON has no NaN; emit null for unset anchor/value slots.</summary>
    private static JsonNode? NanOrNull(double v) => double.IsNaN(v) ? null : v;
}
