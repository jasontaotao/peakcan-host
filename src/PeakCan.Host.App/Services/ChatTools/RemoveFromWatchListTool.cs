using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Analysis.Chat;

namespace PeakCan.Host.App.Services.ChatTools;

/// <summary>
/// v12 Step 3: Tool <c>remove_from_watch_list</c> - removes signals from
/// the watch list by SignalKey and re-runs anchor refresh for remaining rows.
/// </summary>
public sealed class RemoveFromWatchListTool : ChatToolBase
{
    private const string DefinitionSchema =
        """{"type":"object","properties":{"signal_keys":{"type":"array","items":{"type":"string"},"minItems":1,"description":"Signal keys to remove in CAN_ID_HEX.SignalName[.SourceId] format. Use the exact key returned by get_anchor_info or search_signals."},"message_names":{"type":"array","items":{"type":"string"},"description":"Optional, parallel to signal_keys. Required when the same numeric CAN ID exists in both standard and extended form; pass the DBC message name. Entries may be null."},"channels":{"type":"array","items":{"type":["integer","null"],"minimum":0,"maximum":65535},"description":"Optional, parallel to signal_keys. Pins the CAN channel for a key; entries may be null. Use when the same signal is watched on multiple channels."}},"required":["signal_keys"],"additionalProperties":false}""";

    private readonly IChatToolContext _context;

    public RemoveFromWatchListTool(IChatToolContext context, ILogger<RemoveFromWatchListTool> logger)
        : base(
            "remove_from_watch_list",
            "Remove signals from the watch list by their signal keys. Use when the user wants to focus on fewer signals or correct a mistake.",
            DefinitionSchema,
            logger)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    protected override Task<string> ExecuteCoreAsync(string argsJson, CancellationToken ct)
    {
        var dbc = _context.CurrentDbc;
        if (dbc is null)
            return Task.FromResult("""{"error":"no DBC loaded"}""");

        var args = ParseArgs(argsJson);
        var keysNode = args["signal_keys"];
        if (keysNode is null)
            return Task.FromResult("""{"error":"missing 'signal_keys'"}""");

        var refs = GetSignalOverviewTool.ParseSignalRefs(args);
        if (refs.Count == 0)
            return Task.FromResult("""{"error":"missing 'signal_keys'"}""");
        if (!SignalChannelArgs.TryReadChannels(args, refs.Count, out var channelPins, out var channelError))
            return Task.FromResult(new JsonObject
            {
                ["error"] = channelError ?? "'channels' must be an array of integers 0..65535 no longer than signal_keys",
            }.ToJsonString());

        int removedCount = 0;
        var notFound = new JsonArray();
        var ambiguous = new JsonArray();

        for (var i = 0; i < refs.Count; i++)
        {
            var keyRef = refs[i];
            var channel = channelPins[i] is { } handle ? new ChannelId(handle) : (ChannelId?)null;
            var result = _context.RemoveWatchedSignal(keyRef.Key, keyRef.MessageName, channel);
            switch (result.Outcome)
            {
                case WatchMutationOutcome.Applied:
                    removedCount++;
                    break;
                case WatchMutationOutcome.Ambiguous:
                    ambiguous.Add(new JsonObject
                    {
                        ["key"] = keyRef.Key,
                        ["candidates"] = new JsonArray(
                            result.CandidateMessageNames
                                .Select(n => (JsonNode?)JsonValue.Create(n))
                                .ToArray()),
                        ["hint"] = "pass message_names and/or channels (parallel to signal_keys) to pick one",
                    });
                    break;
                default:
                    notFound.Add(new JsonObject { ["key"] = keyRef.Key });
                    break;
            }
        }

        var root = new JsonObject
        {
            ["removed_count"] = removedCount,
            ["not_found"] = notFound,
        };
        if (ambiguous.Count > 0)
            root["ambiguous"] = ambiguous;
        return Task.FromResult(root.ToJsonString());
    }
}
