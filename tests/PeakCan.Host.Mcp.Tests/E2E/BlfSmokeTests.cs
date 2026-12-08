using System.Globalization;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.Analysis.ChatTools;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Analysis.Nm;
using PeakCan.Host.Mcp.Context;
using PeakCan.Host.Mcp.Session;
using PeakCan.Host.Mcp.Tools;
using Xunit;

namespace PeakCan.Host.Mcp.Tests.E2E;

/// <summary>
/// spec §9 BLF 冒烟：至少一个 BLF fixture 走通 load_trace + search_signal_trace。
/// fixture 取自 Core.Tests 的 NM 真实数据（nm16.blf + bms.dbc），两者已在
/// Core.Tests 中用于 NM 分析，ID / 信号一致。
/// </summary>
public sealed class BlfSmokeTests
{
    private const uint IdeBit = 0x80000000u;
    private const uint IdMask = 0x7FFFFFFFu;

    private static (SessionTools Tools, HeadlessTraceStore Store, HeadlessChatToolContext Ctx) NewSession()
    {
        var store = new HeadlessTraceStore();
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        var ctx = new HeadlessChatToolContext(store, dbc, new NmAnalysisService(store, dbc));
        return (new SessionTools(store, dbc, ctx), store, ctx);
    }

    private static string FormatBareId(uint messageId) =>
        "0x" + (messageId & IdMask).ToString("X", CultureInfo.InvariantCulture);

    private static string FormatMergedId(uint messageId) =>
        "0x" + messageId.ToString("X", CultureInfo.InvariantCulture);

    [Fact]
    public async Task BlfFixture_LoadTraceAndSearchSignalTrace()
    {
        var (tools, store, ctx) = NewSession();
        var ct = CancellationToken.None;

        // 1) 先加载 DBC，load_trace 才能回报覆盖率。
        var dbcReply = JsonNode.Parse(
            await tools.LoadDbcAsync("Fixtures/Blf/bms.dbc", ct))!.AsObject();
        dbcReply["ok"]!.GetValue<bool>().Should().BeTrue(
            "bms.dbc 必须能被 DbcService 解析；error={0}", dbcReply["error"]);

        // 2) BLF 冒烟：加载、帧数、覆盖率形状。
        var traceReply = JsonNode.Parse(
            await tools.LoadTraceAsync("Fixtures/Blf/nm16.blf", ct))!.AsObject();
        traceReply["ok"]!.GetValue<bool>().Should().BeTrue(
            "nm16.blf 必须能被 BLF 解析器加载；error={0}", traceReply["error"]);

        var frameCount = traceReply["frames"]!.GetValue<int>();
        frameCount.Should().BeGreaterThan(0);
        var duration = traceReply["duration"]!.GetValue<double>();
        duration.Should().BeGreaterThan(0);

        // load_trace.dbc_coverage 的契约形状：未加载 DBC / 无帧时为 null；
        // 本例两者齐备，必须是含三个键的对象。
        var coverageNode = traceReply["dbc_coverage"];
        coverageNode.Should().NotBeNull(
            "DBC 与 trace 均已加载，覆盖率不得为 null");
        var coverage = coverageNode!.AsObject();
        var matchedIds = coverage["matched_ids"]!.GetValue<int>();
        var totalIds = coverage["total_ids_in_trace"]!.GetValue<int>();
        matchedIds.Should().BeGreaterThan(0);
        totalIds.Should().BeGreaterThanOrEqualTo(matchedIds);
        coverage["unmatched_sample"].Should().BeOfType<JsonArray>();

        var sourceId = traceReply["source_id"]!.GetValue<string>();
        var frames = store.GetFrames(sourceId);
        frames.Should().NotBeEmpty();

        // 3) 从「trace 里真实出现、且 DBC 有定义」的报文里挑候选。
        // ReplayFrame.Id 是裸 ID，格式由 IsExtended 表达；DBC 的 Message.Id
        // 对扩展帧带 bit31。两边按（数值 ID, 是否扩展）配对，避免同数值的
        // 标准帧 / 扩展帧互相误配。
        var presentIds = frames
            .Select(f => (Id: f.Id & IdMask, f.IsExtended))
            .ToHashSet();
        var matchedMessages = ctx.CurrentDbc!.Messages
            .Where(m => presentIds.Contains(
                (m.Id & IdMask, (m.Id & IdeBit) != 0)))
            .ToList();
        matchedMessages.Should().NotBeEmpty(
            "dbc_coverage.matched_ids={0} > 0 时按（数值 ID, 扩展位）配对应能找到报文",
            matchedIds);

        Console.WriteLine(
            $"[BLF smoke] frames={frameCount}, duration={duration}, " +
            $"matched_ids={matchedIds}, total_ids_in_trace={totalIds}, " +
            $"matched_messages={matchedMessages.Count}");

        // 4) 用 get_dbc_message 取候选报文的信号名，再拼规范 signal_key。
        // SearchSignalTraceTool 的 key 要带 IDE 位（扩展帧），这样它无需
        // message_names 也能唯一定位报文。
        var messageLookup = new GetDbcMessageTool(
            ctx, NullLogger<GetDbcMessageTool>.Instance);
        var traceSearch = new SearchSignalTraceTool(
            ctx, NullLogger<SearchSignalTraceTool>.Instance);

        var attempts = new List<string>();
        string? usedMessage = null;
        string? usedSignal = null;
        string? usedKey = null;
        var usedSampleCount = 0;

        foreach (var msg in matchedMessages)
        {
            var messageJson = JsonNode.Parse(await messageLookup.ExecuteAsync(
                new JsonObject { ["can_id_nhex"] = FormatBareId(msg.Id) }.ToJsonString(),
                ct))!.AsObject();
            messageJson["error"].Should().BeNull(
                "get_dbc_message 必须能按 trace 中出现的 ID 查到报文：{0}",
                messageJson["error"]);
            messageJson["name"]!.GetValue<string>().Should().Be(msg.Name);

            foreach (var signalNode in messageJson["signals"]!.AsArray())
            {
                var signalName = signalNode!["name"]!.GetValue<string>();
                var key = FormatMergedId(msg.Id) + "." + signalName;

                var result = JsonNode.Parse(await traceSearch.ExecuteAsync(
                    new JsonObject
                    {
                        ["signal_keys"] = new JsonArray(key),
                        ["window_ref"] = "absolute",
                        ["t_start"] = 0,
                        ["t_end"] = duration,
                    }.ToJsonString(), ct))!.AsObject();
                // 顶层 error 是系统性故障（无 DBC / 无 trace / 参数非法），
                // 换下一个信号也不会好，直接失败而不是静默跳过。
                result.ContainsKey("error").Should().BeFalse(
                    "search_signal_trace 对 {0} 返回顶层错误：{1}", key, result["error"]);

                var entry = result["signals"]!.AsArray().Single()!.AsObject();
                if (entry.ContainsKey("error"))
                {
                    attempts.Add($"{msg.Name}.{signalName}: {entry["error"]!.GetValue<string>()}");
                    continue;
                }

                var samples = entry["samples"]!.AsArray();
                if (samples.Count == 0)
                {
                    attempts.Add($"{msg.Name}.{signalName}: empty samples");
                    continue;
                }

                usedMessage = msg.Name;
                usedSignal = signalName;
                usedKey = key;
                usedSampleCount = samples.Count;
                break;
            }

            if (usedKey is not null) break;
        }

        usedKey.Should().NotBeNull(
            "nm16.blf 的 matched 报文中至少有一个信号应能解出采样点；attempts: {0}",
            string.Join("; ", attempts));
        usedSampleCount.Should().BeGreaterThan(0);

        Console.WriteLine(
            $"[BLF smoke] used message={usedMessage}, signal={usedSignal}, " +
            $"key={usedKey}, samples={usedSampleCount}, " +
            $"attempts={attempts.Count}");
    }
}
