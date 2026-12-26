using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Analysis.Chat;

namespace PeakCan.Host.App.Services.ChatTools;

/// <summary>
/// v12 Step 3: Tool <c>set_signal_alias</c> - sets a display alias
/// for a watched signal, replacing the DBC signal name in UI and chat.
/// </summary>
public sealed class SetSignalAliasTool : ChatToolBase
{
    private const string DefinitionSchema =
        """{"type":"object","properties":{"signal_key":{"type":"string","description":"Signal key in CAN_ID_HEX.SignalName[.SourceId] format."},"alias":{"type":"string","minLength":1,"description":"Display alias. Pass empty string to clear."},"message_name":{"type":"string","description":"Optional. Required when the same numeric CAN ID exists in both standard and extended form; pass the DBC message name."},"channel":{"type":["integer","null"],"minimum":0,"maximum":65535,"description":"Optional. Pins the CAN channel when the same signal is watched on multiple channels."}},"required":["signal_key","alias"],"additionalProperties":false}""";

    private readonly IChatToolContext _context;

    public SetSignalAliasTool(IChatToolContext context, ILogger<SetSignalAliasTool> logger)
        : base("set_signal_alias",
               "Set a human-readable alias for a signal. Aliases replace the DBC signal name in the watch list UI and chat display. Pass empty string to clear.",
               DefinitionSchema,
               logger)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    protected override Task<string> ExecuteCoreAsync(string argsJson, CancellationToken ct)
    {
        var args = ParseArgs(argsJson);
        var signalKey = args["signal_key"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(signalKey))
            return Task.FromResult("""{"error":"missing 'signal_key'"}""");

        var alias = args["alias"]?.GetValue<string>() ?? "";
        var messageName = args["message_name"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(messageName)) messageName = null;
        if (!SignalChannelArgs.TryReadChannelNode(args["channel"], out var channelHandle, out var channelError))
            return Task.FromResult(new JsonObject
            {
                ["error"] = channelError ?? "'channel' must be an integer 0..65535",
            }.ToJsonString());
        var channel = channelHandle is { } handle ? new ChannelId(handle) : (ChannelId?)null;

        // Empty string = clear alias.
        var result = _context.SetSignalAlias(
            signalKey, string.IsNullOrEmpty(alias) ? null : alias, messageName, channel);

        var root = new JsonObject
        {
            ["signal_key"] = signalKey,
            ["alias"] = alias,
        };
        if (channelHandle is { } echoHandle)
            root["channel"] = echoHandle;
        switch (result.Outcome)
        {
            case WatchMutationOutcome.Applied:
                root["status"] = "applied";
                break;
            case WatchMutationOutcome.Ambiguous:
                root["status"] = "ambiguous";
                root["candidates"] = new JsonArray(
                    result.CandidateMessageNames
                        .Select(n => (JsonNode?)JsonValue.Create(n))
                        .ToArray());
                root["hint"] = "pass message_name and/or channel to pick one";
                break;
            default:
                root["status"] = "not_found";
                break;
        }
        return Task.FromResult(root.ToJsonString());
    }
}
