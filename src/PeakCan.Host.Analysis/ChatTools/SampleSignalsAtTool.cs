using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core.Analysis.Chat;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.Analysis.ChatTools;

/// <summary>
/// v2: Tool <c>sample_signals_at</c> — 在指定绝对时间点抽取一组信号的保持值
/// （last-at-or-before），报告实际帧时间与 age。
/// </summary>
public sealed class SampleSignalsAtTool : ChatToolBase
{
    private const string DefinitionSchema =
        """{"type":"object","properties":{"signal_keys":{"type":"array","items":{"type":"string","pattern":"^0x[0-9A-Fa-f]+\\.[A-Za-z0-9_]+(\\.[A-Za-z0-9_-]+)?$"},"minItems":1,"maxItems":8,"description":"Signal keys in format CAN_ID_HEX.SignalName[.SourceId]. Use search_signals to discover keys."},"message_names":{"type":"array","items":{"type":["string","null"]},"description":"Optional, parallel to signal_keys. Required when the same numeric CAN ID exists in both standard and extended form; entries may be null."},"channels":{"type":"array","items":{"type":["integer","null"],"minimum":0,"maximum":65535},"description":"Optional, parallel to signal_keys. Pins the CAN channel for a key; entries may be null. If omitted and the matched frames span multiple channels, that key returns an error."},"timestamps":{"type":"array","items":{"type":"number"},"minItems":1,"maxItems":50,"description":"Absolute timestamps in seconds. Any order; duplicates allowed; echoed in request order."}},"required":["signal_keys","timestamps"],"additionalProperties":false}""";

    private readonly IChatToolContext _context;

    public SampleSignalsAtTool(IChatToolContext context, ILogger<SampleSignalsAtTool> logger)
        : base(
            "sample_signals_at",
            "Sample signal values at absolute timestamps. For each signal, returns the last frame at or before each timestamp (sample-and-hold; no interpolation and no nearest-frame lookup). Each sample reports the source frame time and age so stale or missing data is visible. Requires a loaded DBC and trace. When multiple sources are loaded every key must carry a .<source_id> suffix; for multi-channel sources pass the optional channels array to pin a channel.",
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
        if (!TryReadSignalKeys(args, out var keys, out var messageNames, out var error))
            return Task.FromResult(InvalidArgsJson(error));
        if (!TryReadTimestamps(args, out var timestamps, out error))
            return Task.FromResult(InvalidArgsJson(error));
        if (!TryReadChannels(args, keys.Count, out var channels, out error))
            return Task.FromResult(InvalidArgsJson(error));

        var sources = _context.LoadedSourceIds;
        if (sources.Count == 0)
            return Task.FromResult("""{"error":"no trace loaded"}""");

        var signals = new JsonArray();
        var usedSources = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < keys.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            AddSignal(dbc, sources, keys[i], messageNames[i], channels[i],
                timestamps, usedSources, signals);
        }

        var root = new JsonObject
        {
            ["signals"] = signals,
            ["backend_info"] = new JsonObject
            {
                ["source_count"] = usedSources.Count,
                ["composed_frame_count"] =
                    usedSources.Sum(id => _context.GetFrames(id).Count),
            },
        };
        return Task.FromResult(root.ToJsonString());
    }

    private void AddSignal(
        DbcDocument dbc,
        IReadOnlyList<string> sources,
        string key,
        string? messageName,
        ushort? channelPin,
        IReadOnlyList<double> timestamps,
        HashSet<string> usedSources,
        JsonArray signals)
    {
        var keyRef = new SignalKeyRef(key, messageName);
        if (!SignalKeyResolver.TryResolve(
                dbc, keyRef, out var msg, out var sig, out var keySourceId, out var resolveError))
        {
            signals.Add(new JsonObject { ["key"] = key, ["error"] = resolveError });
            return;
        }
        if (keySourceId == "")
        {
            signals.Add(new JsonObject
            {
                ["key"] = key,
                ["error"] = "invalid key format (empty source id)",
            });
            return;
        }

        string sourceId;
        if (keySourceId is not null)
        {
            if (!sources.Contains(keySourceId, StringComparer.Ordinal))
            {
                signals.Add(new JsonObject
                {
                    ["key"] = key,
                    ["error"] = $"unknown source '{keySourceId}' (loaded: {string.Join(", ", sources)})",
                });
                return;
            }
            sourceId = keySourceId;
        }
        else if (sources.Count == 1)
        {
            sourceId = sources[0];
        }
        else
        {
            signals.Add(new JsonObject
            {
                ["key"] = key,
                ["error"] = $"multiple sources loaded; append .<source_id> (loaded: {string.Join(", ", sources)})",
            });
            return;
        }

        usedSources.Add(sourceId);
        var frames = _context.GetFrames(sourceId);
        var matched = frames
            .Where(f => GetSignalOverviewTool.MatchesSignalFrame(f, msg.Id))
            .ToList();

        if (matched.Count == 0)
        {
            signals.Add(BuildUnsamplable(key, sourceId, sig.Unit, channelPin,
                "no frames for this signal", timestamps, "no_frames_for_signal"));
            return;
        }

        int? resolvedChannel;
        if (channelPin is ushort pin)
        {
            matched = matched.Where(f => f.Channel == pin).ToList();
            if (matched.Count == 0)
            {
                signals.Add(BuildUnsamplable(key, sourceId, sig.Unit, pin,
                    $"no frames for this signal on channel {pin}",
                    timestamps, "no_frames_for_signal"));
                return;
            }
            resolvedChannel = pin;
        }
        else
        {
            var channels = matched.Select(f => f.Channel).Distinct().ToList();
            if (channels.Count > 1)
            {
                signals.Add(BuildUnsamplable(key, sourceId, sig.Unit, null,
                    $"ambiguous channels: {string.Join(", ", channels)}; pass channels to pin one",
                    timestamps, "channel_ambiguous"));
                return;
            }
            resolvedChannel = channels[0];
        }

        if (sig.Length == 0 || sig.Length > 64)
        {
            signals.Add(BuildUnsamplable(key, sourceId, sig.Unit, resolvedChannel,
                $"invalid signal definition (length {sig.Length})",
                timestamps, "invalid_signal_definition"));
            return;
        }

        // 只对新建的 per-key 副本排序；GetFrames 返回的列表可能是 store 共享引用。
        var sorted = matched.OrderBy(f => f.Timestamp).ToList();
        var samples = new JsonArray();
        foreach (var t in timestamps)
        {
            var idx = LastAtOrBefore(sorted, t);
            if (idx < 0)
            {
                samples.Add(NullSample(t, null, null, "before_first_frame"));
                continue;
            }

            var frame = sorted[idx];
            var frameT = Math.Round(frame.Timestamp, 6);
            var age = Math.Round(t - frame.Timestamp, 4);
            var effectiveLength = Math.Min(frame.Data.Length, frame.Dlc);
            var requiredBytes = (sig.StartBit + sig.Length - 1) / 8 + 1;
            if (effectiveLength < requiredBytes)
            {
                samples.Add(NullSample(t, frameT, age, "payload_too_short"));
                continue;
            }

            var v = SignalDecoder.Decode(frame.Data.AsSpan(0, effectiveLength), sig);
            if (!double.IsFinite(v))
            {
                samples.Add(NullSample(t, frameT, age, "non_finite_value"));
                continue;
            }

            var sample = new JsonObject
            {
                ["t"] = t,
                ["v"] = Math.Round(v, 4),
                ["frame_t"] = frameT,
                ["age"] = age,
            };
            var enumLabel = SignalDecoder.TryDecodeEnumText(sig, v, dbc);
            if (enumLabel is not null)
                sample["enum_label"] = enumLabel;
            samples.Add(sample);
        }

        signals.Add(new JsonObject
        {
            ["key"] = key,
            ["source_id"] = sourceId,
            ["unit"] = sig.Unit,
            ["channel"] = ToNode(resolvedChannel),
            ["samples"] = samples,
        });
    }

    private static string InvalidArgsJson(string? error) =>
        new JsonObject { ["error"] = error ?? "invalid arguments" }.ToJsonString();

    private static bool TryReadSignalKeys(
        JsonObject args,
        out List<string> keys,
        out List<string?> messageNames,
        out string? error)
    {
        keys = new List<string>();
        messageNames = new List<string?>();
        error = null;

        if (args["signal_keys"] is not JsonArray keyNodes || keyNodes.Count is < 1 or > 8)
        {
            error = "missing or invalid 'signal_keys'";
            return false;
        }
        foreach (var node in keyNodes)
        {
            if (node is not JsonValue value
                || !value.TryGetValue<string>(out var key)
                || string.IsNullOrWhiteSpace(key))
            {
                error = "signal_keys entries must be non-empty strings";
                return false;
            }
            keys.Add(key);
        }

        if (args.TryGetPropertyValue("message_names", out var namesNode) && namesNode is not null)
        {
            if (namesNode is not JsonArray nameNodes || nameNodes.Count > keys.Count)
            {
                error = "'message_names' must be an array no longer than signal_keys";
                return false;
            }
            for (var i = 0; i < keys.Count; i++)
            {
                string? name = null;
                if (i < nameNodes.Count && nameNodes[i] is not null)
                {
                    if (nameNodes[i] is not JsonValue nameValue
                        || !nameValue.TryGetValue<string>(out var s))
                    {
                        error = "'message_names' entries must be strings or null";
                        return false;
                    }
                    name = string.IsNullOrWhiteSpace(s) ? null : s;
                }
                messageNames.Add(name);
            }
        }
        else
        {
            messageNames.AddRange(Enumerable.Repeat<string?>(null, keys.Count));
        }
        return true;
    }

    private static bool TryReadChannels(
        JsonObject args, int keyCount, out List<ushort?> channels, out string? error)
    {
        channels = new List<ushort?>();
        error = null;
        if (!args.TryGetPropertyValue("channels", out var channelsNode) || channelsNode is null)
        {
            channels.AddRange(Enumerable.Repeat<ushort?>(null, keyCount));
            return true;
        }
        if (channelsNode is not JsonArray nodes || nodes.Count > keyCount)
        {
            error = "'channels' must be an array of integers 0..65535 no longer than signal_keys";
            return false;
        }
        for (var i = 0; i < keyCount; i++)
        {
            if (i >= nodes.Count || nodes[i] is null)
            {
                channels.Add(null);
                continue;
            }
            if (nodes[i] is not JsonValue value
                || !value.TryGetValue<int>(out var channel)
                || channel is < 0 or > 65535)
            {
                error = "'channels' must be an array of integers 0..65535 no longer than signal_keys";
                return false;
            }
            channels.Add((ushort)channel);
        }
        return true;
    }

    private static bool TryReadTimestamps(
        JsonObject args, out List<double> timestamps, out string? error)
    {
        timestamps = new List<double>();
        error = null;
        if (args["timestamps"] is not JsonArray nodes || nodes.Count is < 1 or > 50)
        {
            error = "missing or invalid 'timestamps'";
            return false;
        }
        foreach (var node in nodes)
        {
            if (node is not JsonValue value
                || !value.TryGetValue<double>(out var t)
                || !double.IsFinite(t))
            {
                error = "timestamps must be finite numbers";
                return false;
            }
            timestamps.Add(t);
        }
        return true;
    }

    /// <summary>最后一个 Timestamp ≤ t 的索引；无则 -1。要求输入按时间升序且稳定。</summary>
    private static int LastAtOrBefore(List<ReplayFrame> sorted, double t)
    {
        var lo = 0;
        var hi = sorted.Count - 1;
        var result = -1;
        while (lo <= hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (sorted[mid].Timestamp <= t)
            {
                result = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return result;
    }

    private static JsonObject BuildUnsamplable(
        string key,
        string sourceId,
        string? unit,
        int? channel,
        string error,
        IReadOnlyList<double> timestamps,
        string reason)
    {
        var samples = new JsonArray();
        foreach (var t in timestamps)
            samples.Add(NullSample(t, null, null, reason));
        return new JsonObject
        {
            ["key"] = key,
            ["source_id"] = sourceId,
            ["unit"] = unit,
            ["channel"] = ToNode(channel),
            ["error"] = error,
            ["samples"] = samples,
        };
    }

    private static JsonObject NullSample(
        double t, double? frameT, double? age, string reason) =>
        new()
        {
            ["t"] = t,
            ["v"] = null,
            ["frame_t"] = frameT is null ? null : JsonValue.Create(frameT.Value),
            ["age"] = age is null ? null : JsonValue.Create(age.Value),
            ["reason"] = reason,
        };

    private static JsonNode? ToNode(int? channel) =>
        channel is null ? null : JsonValue.Create(channel.Value);
}
