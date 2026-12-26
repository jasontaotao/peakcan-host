using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.ViewModels;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Analysis.Chat;

namespace PeakCan.Host.App.Services.ChatTools;

/// <summary>
/// Tool <c>propose_to_watch_list</c>: add signals to the watch list and
/// synchronously recompute anchor values for the new rows.
/// </summary>
/// <remarks>
/// <b>v12 fix:</b> <see cref="IChatToolContext.AddWatchedSignals"/> now
/// performs Add + RefreshAtAnchor + RefreshAtAnchorBlue inside a single
/// <c>Dispatcher.Invoke</c> to avoid DataGrid ItemContainerGenerator count
/// mismatch. This tool no longer calls RefreshAtAnchor separately.
/// <see cref="GreenLineAnchorFlow.RefreshAtAnchor"/> is a synchronous
/// millisecond-scale method (binary search + decode), so this blocks
/// until the new rows have anchor values - the same round's
/// <c>get_anchor_info</c> reads them immediately. NaN anchors are skipped
/// (no anchor set - new rows keep NaN Latest until the user sets one).
/// </remarks>
public sealed class ProposeToWatchListTool : ChatToolBase
{
    private const string DefinitionSchema =
        """{"type":"object","properties":{"signal_keys":{"type":"array","items":{"type":"string"},"description":"Signal keys in CAN_ID_HEX.SignalName format, e.g. 0x182.BmsFaultState. Extended messages may use the merged 32-bit ID (0x80000100) returned by get_anchor_info/search_signals."},"message_names":{"type":"array","items":{"type":"string"},"description":"Optional, parallel to signal_keys. Required when the same numeric CAN ID exists in both standard and extended form; pass the DBC message name of the intended message. Entries may be null."}},"required":["signal_keys"],"additionalProperties":false}""";

    private readonly IChatToolContext _context;

    public ProposeToWatchListTool(IChatToolContext context, ILogger<ProposeToWatchListTool> logger)
        : base(
            "propose_to_watch_list",
            "Add signals to the watch list. Each key is CAN_ID_HEX.SignalName. After adding, anchor values for the new signals are refreshed using the current green/blue anchors so get_anchor_info can read them in the same round.",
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

        var toAdd = new List<WatchedSignalRow>();
        // 同一次调用内的判重集合：模型可能重复传同一个键，或同时用裸键/合并键。
        var pending = new List<(uint Id, string Msg, string Sig, string? Src, ChannelId? Channel, bool IsExtended)>();
        var skipped = new JsonArray();

        foreach (var keyRef in refs)
        {
            if (!SignalKeyResolver.TryResolve(dbc, keyRef, out var msg, out var sig, out var sourceId, out var error))
            {
                skipped.Add(SkipEntry(keyRef.Key, error ?? "signal not found"));
                continue;
            }

            var canIdHex = SignalKeyResolver.FormatBareId(msg.Id);
            var numericId = msg.Id & 0x7FFFFFFFu;
            var isExtended = SignalKeyResolver.IsExtended(msg.Id);
            var channels = FindChannelsForMessage(_context, msg.Id, sourceId);
            IReadOnlyList<ChannelId?> targets = channels.Count == 0
                ? new ChannelId?[] { null }
                : channels.Select(c => (ChannelId?)c).ToArray();

            var addedAny = false;
            foreach (var target in targets)
            {
                if (pending.Any(p => SameRow(p, numericId, msg.Name, sig.Name, sourceId, target, isExtended))
                    || _context.WatchedSignals.Any(r =>
                        RowMatches(r, numericId, msg.Name, sig.Name, sourceId, target, isExtended)))
                {
                    continue;
                }
                pending.Add((numericId, msg.Name, sig.Name, sourceId, target, isExtended));
                toAdd.Add(new WatchedSignalRow(
                    canIdHex, msg.Name, sig.Name, sig.Unit, sourceId, channelId: target,
                    isExtended: isExtended));
                addedAny = true;
            }
            if (!addedAny)
                skipped.Add(SkipEntry(keyRef.Key, "already in watch list"));
        }

        if (toAdd.Count > 0)
        {
            _context.AddWatchedSignals(toAdd);
            // v12: AddWatchedSignals now refreshes anchors inside the same
            // Dispatcher.Invoke to avoid DataGrid ItemContainerGenerator
            // count mismatch (separate Invoke calls let container generation
            // interleave with RefreshAtAnchor INPC notifications).
        }

        var root = new JsonObject
        {
            ["added_count"] = toAdd.Count,
            ["skipped"] = skipped,
        };
        return Task.FromResult(root.ToJsonString());
    }

    private static JsonObject SkipEntry(string key, string reason) => new()
    {
        ["key"] = key,
        ["reason"] = reason,
    };

    private static bool SameRow(
        (uint Id, string Msg, string Sig, string? Src, ChannelId? Channel, bool IsExtended) p,
        uint id, string messageName, string signalName, string? sourceId, ChannelId? channel,
        bool isExtended)
        => p.Id == id
           && string.Equals(p.Msg, messageName, StringComparison.Ordinal)
           && string.Equals(p.Sig, signalName, StringComparison.Ordinal)
           && string.Equals(p.Src, sourceId, StringComparison.Ordinal)
           && p.Channel == channel
           && p.IsExtended == isExtended;

    /// <summary>
    /// 判重按数值 ID 比较：行的 <c>CanIdHex</c> 由 UI 路径（X3 补零）或
    /// 旧版工具（可能带 IDE 位）写入，字符串直比会漏判重。
    /// </summary>
    private static bool RowMatches(
        WatchedSignalRow row, uint numericId, string messageName, string signalName,
        string? sourceId, ChannelId? channel, bool isExtended)
    {
        if (row.IsPlaceholder) return false;
        if (!string.Equals(row.MessageName, messageName, StringComparison.Ordinal)) return false;
        if (!string.Equals(row.SignalName, signalName, StringComparison.Ordinal)) return false;
        if (!string.Equals(row.SourceId, sourceId, StringComparison.Ordinal)) return false;
        if (row.Channel != channel) return false;
        // 旧行格式未知（null）仍按兼容行处理，避免旧会话重加同一信号产生重复行；
        // 已知格式不同则必须视为两行（标准/扩展同数值 ID）。
        if (row.IsExtended is { } known && known != isExtended) return false;
        return FindRelatedSignalsTool.TryParseCanId(row.CanIdHex, out var rowId)
               && (rowId & 0x7FFFFFFFu) == numericId;
    }

    private static List<ChannelId> FindChannelsForMessage(
        IChatToolContext context, uint messageId, string? sourceId)
    {
        var rawId = messageId & 0x7FFFFFFFu;
        var isExtended = (messageId & 0x80000000u) != 0;
        var found = new SortedSet<ushort>();
        var sourceIds = sourceId is null ? context.LoadedSourceIds : new[] { sourceId };
        foreach (var sid in sourceIds)
        {
            foreach (var f in context.GetFrames(sid))
            {
                if ((f.Id & 0x7FFFFFFFu) == rawId && f.IsExtended == isExtended)
                    found.Add(f.Channel);
            }
        }
        return found.Select(h => new ChannelId(h)).ToList();
    }
}
