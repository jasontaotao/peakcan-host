using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core.Analysis.Chat;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.Analysis.ChatTools;

/// <summary>
/// v12 Step 3: Tool <c>get_signal_overview</c> - real-time lifecycle
/// statistics for signals over the entire trace. Decodes every frame
/// per signal to compute min/max/timestamps/transitions/events.
/// </summary>
/// <remarks>
/// No pre-computed cache. Performance: 5-8 signals x 100K frames < 1s;
/// 8 signals x 1M frames < 5s (SignalDecoder.Decode < 1us per frame).
/// </remarks>
public sealed class GetSignalOverviewTool : ChatToolBase
{
    private const string DefinitionSchema =
        """{"type":"object","properties":{"signal_keys":{"type":"array","items":{"type":"string","pattern":"^0x[0-9A-Fa-f]+\\\\.[A-Za-z0-9_]+(\\\\.[A-Za-z0-9_-]+)?$"},"minItems":1,"maxItems":8,"description":"Signal keys in format CAN_ID_HEX.SignalName[.SourceId]. SourceId is optional (for multi-source traces, use the key returned by get_anchor_info or search_signals). Use search_signals to discover keys."},"message_names":{"type":"array","items":{"type":"string"},"description":"Optional, parallel to signal_keys. Required when the same numeric CAN ID exists in both standard and extended form (e.g. standard 0x100 and extended 0x80000100): pass the DBC message name of the intended message. Entries may be null for keys that need no disambiguation."}},"required":["signal_keys"],"additionalProperties":false}""";

    private readonly IChatToolContext _context;

    public GetSignalOverviewTool(IChatToolContext context, ILogger<GetSignalOverviewTool> logger)
        : base(
            "get_signal_overview",
            "Get lifecycle statistics for signals over the entire trace. Returns min/max with timestamps, trend, transition count, and detected events. Use BEFORE search_signal_trace to identify WHERE to zoom in.",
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
        var keys = ParseSignalRefs(args);
        if (keys.Count == 0)
            return Task.FromResult("""{"error":"missing or invalid 'signal_keys'"}""");

        // Get all frames across all sources.
        var traceInfo = _context.GetTraceInfo();
        var allFrames = new List<ReplayFrame>();
        foreach (var src in traceInfo.Sources)
            allFrames.AddRange(_context.GetFrames(src.SourceId));

        if (allFrames.Count == 0)
            return Task.FromResult("""{"error":"no trace loaded"}""");

        double tMin = allFrames[0].Timestamp;
        double tMax = allFrames[^1].Timestamp;

        var signals = new JsonArray();
        foreach (var key in keys)
        {
            if (!TryResolveSignal(dbc, key, out var msg, out var sig, out var canId, out var error))
            {
                signals.Add(new JsonObject { ["key"] = key.Key, ["error"] = error });
                continue;
            }

            var decoded = DecodeSignalFrames(allFrames, canId, sig, ct);
            if (decoded.Count == 0)
            {
                signals.Add(new JsonObject { ["key"] = key.Key, ["error"] = "no frames for this signal" });
                continue;
            }

            var stats = ComputeStatistics(decoded);
            stats["key"] = key.Key;
            stats["unit"] = sig.Unit;
            stats["total_frames"] = decoded.Count;
            signals.Add(stats);
        }

        var root = new JsonObject
        {
            ["window"] = new JsonObject
            {
                ["t_min"] = tMin,
                ["t_max"] = tMax,
                ["frame_count"] = allFrames.Count,
            },
            ["signals"] = signals,
        };

        // 4e-3：零命中且帧里有 TP 时说明「没有重组数据」，不让 AI 把
        // 「工具没有数据」说成「总线上没有」。错误项不算有效命中。
        var hasEffectiveHit = signals.Any(s => s is JsonObject o && !o.ContainsKey("error"));
        var notice = J1939GapNotice.BuildMissingReassemblyNotice(
            _context, hasNoEffectiveResult: !hasEffectiveHit, allFrames);
        if (notice is not null) root["note"] = notice;

        return Task.FromResult(root.ToJsonString());
    }

    // === Shared decode + statistics logic (reused by SearchSignalTraceTool) ===

    /// <summary>帧与 DBC 报文的匹配谓词：裸 ID 相等 + 扩展位相等。</summary>
    internal static bool MatchesSignalFrame(ReplayFrame f, uint messageId)
    {
        // canId 是 Message.Id（带 IDE 位），f.Id 是裸 11/29 位 ID。数值和格式
        // 都要比：否则标准 0x100 与扩展 0x100 会互相取到对方的帧。
        var isExtended = (messageId & 0x80000000u) != 0;
        return (f.Id & 0x7FFFFFFFu) == (messageId & 0x7FFFFFFFu)
            && f.IsExtended == isExtended;
    }

    internal static List<(double T, double V)> DecodeSignalFrames(
        IReadOnlyList<ReplayFrame> frames, uint canId, Signal sig, CancellationToken ct)
    {
        var result = new List<(double T, double V)>();
        foreach (var f in frames)
        {
            if (!MatchesSignalFrame(f, canId))
                continue;
            double v = SignalDecoder.Decode(f.Data, sig);
            result.Add((f.Timestamp, v));
        }
        return result;
    }

    internal static JsonObject ComputeStatistics(List<(double T, double V)> decoded)
    {
        double first = decoded[0].V, firstT = decoded[0].T;
        double last = decoded[^1].V, lastT = decoded[^1].T;
        double min = double.MaxValue, minT = 0, max = double.MinValue, maxT = 0;
        double sum = 0;
        int transitions = 0;
        var events = new JsonArray();

        for (int i = 0; i < decoded.Count; i++)
        {
            var (t, v) = decoded[i];
            sum += v;
            if (v < min) { min = v; minT = t; }
            if (v > max) { max = v; maxT = t; }
            if (i > 0 && decoded[i].V != decoded[i - 1].V)
                transitions++;
        }

        double mean = sum / decoded.Count;

        // Detect significant events (sharp drops/rises, step changes).
        for (int i = 1; i < decoded.Count; i++)
        {
            var (t, v) = decoded[i];
            var (_, prevV) = decoded[i - 1];
            double range = max - min;
            if (range <= 0) continue;
            double delta = v - prevV;
            double relDelta = Math.Abs(delta) / range;

            if (relDelta > 0.1)
            {
                string type = delta < 0 ? "sharp_drop" : "sharp_rise";
                events.Add(new JsonObject
                {
                    ["type"] = type,
                    ["t"] = t,
                    ["from"] = prevV,
                    ["to"] = v,
                });
            }
        }

        string trend = DetermineTrend(decoded, min, max);

        return new JsonObject
        {
            ["statistics"] = new JsonObject
            {
                ["first"] = first,
                ["first_t"] = firstT,
                ["last"] = last,
                ["last_t"] = lastT,
                ["min"] = min,
                ["min_t"] = minT,
                ["max"] = max,
                ["max_t"] = maxT,
                ["mean"] = Math.Round(mean, 4),
                ["transition_count"] = transitions,
                ["trend"] = trend,
            },
            ["events"] = events,
        };
    }

    private static string DetermineTrend(List<(double T, double V)> decoded, double min, double max)
    {
        if (max == min) return "stable";
        int n = decoded.Count;
        int halfN = n / 2;
        double firstHalfMean = 0, secondHalfMean = 0;
        for (int i = 0; i < halfN; i++) firstHalfMean += decoded[i].V;
        for (int i = halfN; i < n; i++) secondHalfMean += decoded[i].V;
        firstHalfMean /= halfN > 0 ? halfN : 1;
        secondHalfMean /= (n - halfN) > 0 ? (n - halfN) : 1;

        double range = max - min;
        if (Math.Abs(secondHalfMean - firstHalfMean) < range * 0.05)
            return "stable";
        return secondHalfMean > firstHalfMean ? "rising" : "falling";
    }

    // === Signal key parsing (shared pattern) ===

    internal static List<string> ParseSignalKeys(JsonObject args)
        => ParseSignalRefs(args).Select(r => r.Key).ToList();

    /// <summary>
    /// Parse <c>signal_keys</c> plus the optional parallel <c>message_names</c>
    /// array. A missing/short/null entry means "no message name" (the key must
    /// then be unambiguous, or carry the IDE bit for extended messages).
    /// </summary>
    internal static List<SignalKeyRef> ParseSignalRefs(JsonObject args)
    {
        var keysNode = args["signal_keys"]?.AsArray();
        if (keysNode is null) return new List<SignalKeyRef>();
        var namesNode = args["message_names"]?.AsArray();
        var refs = new List<SignalKeyRef>();
        for (int i = 0; i < keysNode.Count; i++)
        {
            var key = keysNode[i]?.GetValue<string>() ?? "";
            if (string.IsNullOrWhiteSpace(key)) continue;
            var name = namesNode is not null && i < namesNode.Count
                ? namesNode[i]?.GetValue<string>()
                : null;
            refs.Add(new SignalKeyRef(key, string.IsNullOrWhiteSpace(name) ? null : name));
        }
        return refs;
    }

    internal static bool TryResolveSignal(
        DbcDocument dbc, SignalKeyRef keyRef,
        [NotNullWhen(true)] out Message? msg,
        [NotNullWhen(true)] out Signal? sig,
        out uint canId,
        out string? error)
    {
        canId = 0;
        if (!SignalKeyResolver.TryResolve(dbc, keyRef, out msg, out sig, out _, out error))
            return false;
        // 用 Message.Id（带 IDE 位）覆盖：下游 DecodeSignalFrames 需要靠 bit31
        // 区分标准/扩展帧，裸 29 位 ID 会丢掉格式信息。
        canId = msg.Id;
        return true;
    }
}
