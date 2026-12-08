# `sample_signals_at`（MCP v2）Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 给 PeakCan Host MCP 服务新增只读工具 `sample_signals_at`：按绝对时间戳返回一组信号的 last-at-or-before 保持值，带帧时间与 age，并正确处理多 source、多通道、短 payload、非有限值与 J1939 虚拟帧。

**Architecture:** 工具在 `PeakCan.Host.Analysis` 实现（与其余 13 个分析工具同层），复用 `SignalKeyResolver`、`SignalDecoder`、`IChatToolContext.GetFrames`。只在 `PeakCan.Host.Mcp.ToolCatalog` 注册，桌面 chat 不注册。工具无状态、无缓存；每个 key 过滤后构造自己的帧副本并稳定排序，再二分取 ≤ t 的最后一帧。

**Tech Stack:** .NET 10、xUnit、FluentAssertions、MCP SDK 2.4.1（`ModelContextProtocol`）、中央包管理（`Directory.Packages.props`）。

**Spec:** `docs/superpowers/specs/2026-12-08-peakcan-mcp-sample-signals-at-design.md`

**执行说明（重要）：** 用户禁止在未明确要求时 `git commit`。每个 Task 结束时**不要提交**；所有改动留在工作树，由控制方用 `git add -A && git write-tree` 生成树快照做评审。测试只跑本计划指定的定向集合，**绝不跑全量**。

## Global Constraints

- 工具面 18 → 19：13 个既有分析工具 + `sample_signals_at` + 5 个会话工具。
- 桌面零改动：不修改 `src/PeakCan.Host.App/ViewModels/Ai/AiConversationViewModel.cs`、`tests/PeakCan.Host.App.Tests/Services/ChatTools/ChatToolsRegressionTests.cs`。
- 采样语义 = **last-at-or-before**（`Timestamp <= t` 的最后一帧）；不插值、不取 nearest。
- 多 source：加载多个 source 时 key 必须带 `.SourceId`；单 source 可省；空后缀非法。
- 多通道：可选 `channels` 平行数组；未 pin 且命中帧跨通道 → 该 key 报错。
- payload 有效长度 = `min(Data.Length, Dlc)`；不足时不输出假值。
- 帧列表只能排序**新副本**，禁止原地排序 `GetFrames` 返回值。
- 注释语言：面向用户/业务用中文；技术 API/协议字段用英文。
- 定向测试命令中的过滤器必须原样使用；E2E 前先 build MCP 项目。

## Review Focus

1. 同 ID 跨 source / 跨通道混采 → Task 1 的 `MultipleSources_*`、`AmbiguousChannels_*`、`ChannelPin_*`。
2. 短 payload 被解码成 0 的假值 → Task 1 的 `ShortPayload_ReturnsPayloadTooShort_NotZero`。
3. 对共享帧列表原地排序污染后续工具 → Task 1 的 `StoreFrameOrder_Unchanged`。
4. 非有限值导致 JSON 序列化炸掉整批 → Task 1 的 `NonFiniteDecode_ReturnsNonFiniteValue`。
5. J1939 重组虚拟帧未被采样路径覆盖 → Task 2 的 `Samples_ReassembledTpMessage`。

---

## File Structure

| 文件 | 职责 |
|---|---|
| `src/PeakCan.Host.Analysis/ChatTools/SampleSignalsAtTool.cs` | 新工具：参数校验、source/channel 解析、采样、原因码输出 |
| `src/PeakCan.Host.Analysis/ChatTools/GetSignalOverviewTool.cs` | 抽出 `MatchesSignalFrame` 共享谓词（行为不变） |
| `src/PeakCan.Host.Mcp/ToolCatalog.cs` | 注册新工具；会话工具描述加例外句 |
| `src/PeakCan.Host.Mcp/Instructions.cs` | 多 source / 多通道规则与"其他工具仍聚合"的例外 |
| `tests/PeakCan.Host.App.Tests/Services/ChatTools/SampleSignalsAtToolTests.cs` | 新工具单测（合成帧） |
| `tests/PeakCan.Host.App.Tests/Services/ChatTools/FakeChatToolContext.cs` | 加 `FramesBySource` 多源支持 |
| `tests/PeakCan.Host.App.Tests/Services/ChatTools/ChatToolTestDbc.cs` | 加 enum / NaN factor / 超宽信号夹具 |
| `tests/PeakCan.Host.Mcp.Tests/Tools/SampleSignalsAtJ1939Tests.cs` | 临时 ASC+DBC 走真实 store/context 的 J1939 虚拟帧 e2e |
| `tests/PeakCan.Host.Mcp.Tests/ToolCatalogTests.cs` | 18 → 19，精确工具名集合 |
| `tests/PeakCan.Host.Mcp.Tests/E2E/StdioEndToEndTests.cs` | 18 → 19；instructions 断言；stdio 调用采样工具 |
| `tests/PeakCan.Host.Mcp.Tests/Tools/ToolFieldContractTests.cs` | 真实 fixture 上的顶层字段契约 |
| `docs/mcp-usage.md` | 19 工具、采样语义、原因码、多源/多通道例外 |

---

### Task 1: 工具实现 + 合成帧单测

**Files:**
- Create: `src/PeakCan.Host.Analysis/ChatTools/SampleSignalsAtTool.cs`
- Modify: `src/PeakCan.Host.Analysis/ChatTools/GetSignalOverviewTool.cs`（抽出 `MatchesSignalFrame`）
- Modify: `tests/PeakCan.Host.App.Tests/Services/ChatTools/FakeChatToolContext.cs`（加 `FramesBySource`）
- Modify: `tests/PeakCan.Host.App.Tests/Services/ChatTools/ChatToolTestDbc.cs`（加三个 builder）
- Test: `tests/PeakCan.Host.App.Tests/Services/ChatTools/SampleSignalsAtToolTests.cs`

**Interfaces:**
- Consumes: `IChatToolContext.CurrentDbc` / `LoadedSourceIds` / `GetFrames(string)`；`SignalKeyResolver.TryResolve(DbcDocument, SignalKeyRef, out Message?, out Signal?, out string?, out string?)`；`SignalKeyRef(string Key, string? MessageName)`；`SignalDecoder.Decode(ReadOnlySpan<byte>, Signal)`、`SignalDecoder.TryDecodeEnumText(Signal, double, DbcDocument)`。
- Produces:
  - `public sealed class SampleSignalsAtTool : ChatToolBase`，ctor `(IChatToolContext context, ILogger<SampleSignalsAtTool> logger)`。
  - `internal static bool GetSignalOverviewTool.MatchesSignalFrame(ReplayFrame frame, uint messageId)`。
  - `FakeChatToolContext.FramesBySource: Dictionary<string, List<ReplayFrame>>`（空时回退 `Frames`）。
  - `ChatToolTestDbc.BuildEnumDbc()` / `BuildNanFactorDbc()` / `BuildWideSignalDbc()`。

- [ ] **Step 1: 扩展测试夹具**

在 `FakeChatToolContext.cs` 的 `Frames` 属性后追加：

```csharp
    /// <summary>多源测试用：按 source 返回不同帧；为空时回退 <see cref="Frames"/>。</summary>
    public Dictionary<string, List<ReplayFrame>> FramesBySource { get; } = new(StringComparer.Ordinal);

    public IReadOnlyList<ReplayFrame> GetFrames(string sourceId) =>
        FramesBySource.TryGetValue(sourceId, out var frames) ? frames : Frames;
```

把原来的单行 `GetFrames` 删掉（避免重复定义）。

在 `ChatToolTestDbc.cs` 的 `BuildDualFormatDbc` 后追加：

```csharp
    /// <summary>带 VAL_ 值表的 8 位状态信号，用于 enum_label 测试。</summary>
    public static DbcDocument BuildEnumDbc()
    {
        var sig = new Signal("BmsState", 0, 8, ByteOrder.LittleEndian, DbcValueType.Unsigned,
            1, 0, 0, 255, "", Array.Empty<string>(), ValueTableName: "BmsStateTable");
        var msg = new Message(BmsCanId, "BMS_Enum", 8, "BMS",
            new List<Signal> { sig }, false, null);
        var table = new ValueTable("BmsStateTable", new Dictionary<long, string> { [1] = "On" });
        return new DbcDocument(
            "1",
            Array.Empty<Node>(),
            new List<Message> { msg },
            new Dictionary<uint, Message> { [BmsCanId] = msg },
            new Dictionary<string, ValueTable> { ["BmsStateTable"] = table },
            "");
    }

    /// <summary>factor=NaN 的信号，用于 non_finite_value 测试。</summary>
    public static DbcDocument BuildNanFactorDbc()
    {
        var sig = new Signal("NanSignal", 0, 8, ByteOrder.LittleEndian, DbcValueType.Unsigned,
            double.NaN, 0.0, 0, 0, "", Array.Empty<string>());
        var msg = new Message(BmsCanId, "BMS_Nan", 8, "BMS",
            new List<Signal> { sig }, false, null);
        return new DbcDocument(
            "1",
            Array.Empty<Node>(),
            new List<Message> { msg },
            new Dictionary<uint, Message> { [BmsCanId] = msg },
            new Dictionary<string, ValueTable>(),
            "");
    }

    /// <summary>65 位信号（SignalDecoder 会抛异常），用于 invalid_signal_definition 测试。</summary>
    public static DbcDocument BuildWideSignalDbc()
    {
        var sig = new Signal("TooWide", 0, 65, ByteOrder.LittleEndian, DbcValueType.Unsigned,
            1, 0, 0, 0, "", Array.Empty<string>());
        var msg = new Message(BmsCanId, "BMS_Wide", 8, "BMS",
            new List<Signal> { sig }, false, null);
        return new DbcDocument(
            "1",
            Array.Empty<Node>(),
            new List<Message> { msg },
            new Dictionary<uint, Message> { [BmsCanId] = msg },
            new Dictionary<string, ValueTable>(),
            "");
    }
```

- [ ] **Step 2: 写失败的测试文件**

Create `tests/PeakCan.Host.App.Tests/Services/ChatTools/SampleSignalsAtToolTests.cs`：

```csharp
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.Host.Analysis.ChatTools;
using PeakCan.Host.Core.Replay;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.ChatTools;

public sealed class SampleSignalsAtToolTests
{
    private static FakeChatToolContext NewContext()
    {
        var ctx = new FakeChatToolContext
        {
            CurrentDbc = ChatToolTestDbc.BuildBmsStatusDbc(),
        };
        ctx.LoadedSourceIds.Add("src1");
        // Fake 的 TraceInfo 不被本工具消费，但保留单源语义。
        ctx.TraceInfoValue = new TraceInfo(10, 1, true, null, 0, null,
            new[] { new TraceSourceInfo("src1", "Test", "test.asc", 0, null) });
        return ctx;
    }

    private static byte[] VoltageData(int raw)
    {
        var data = new byte[8];
        data[0] = (byte)((raw & 0xF) << 4);
        data[1] = (byte)((raw >> 4) & 0xFF);
        return data;
    }

    private static void AddVoltageFrames(FakeChatToolContext ctx)
    {
        var raws = new[] { 100, 110, 120, 110, 100 };
        for (var i = 0; i < raws.Length; i++)
            ctx.Frames.Add(new ReplayFrame(i * 2.0, 0x182, 8, VoltageData(raws[i]), FrameFlags.None));
    }

    private static async Task<JsonObject> RunAsync(FakeChatToolContext ctx, string args)
    {
        var tool = new SampleSignalsAtTool(ctx, NullLogger<SampleSignalsAtTool>.Instance);
        var raw = await tool.ExecuteAsync(args, CancellationToken.None);
        return JsonNode.Parse(raw)!.AsObject();
    }

    private static JsonObject FirstSignal(JsonObject json) =>
        json["signals"]!.AsArray()[0]!.AsObject();

    private static JsonArray Samples(JsonObject json) =>
        FirstSignal(json)["samples"]!.AsArray();

    [Fact]
    public async Task Samples_Use_LastFrameAtOrBefore()
    {
        var ctx = NewContext();
        AddVoltageFrames(ctx);

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1,4,5,9]}""");
        var samples = Samples(json);

        samples.Should().HaveCount(4);
        samples[0]!["v"]!.GetValue<double>().Should().BeApproximately(10.0, 1e-9);
        samples[0]!["frame_t"]!.GetValue<double>().Should().BeApproximately(0.0, 1e-9);
        samples[1]!["v"]!.GetValue<double>().Should().BeApproximately(12.0, 1e-9);
        samples[1]!["frame_t"]!.GetValue<double>().Should().BeApproximately(4.0, 1e-9);
        samples[2]!["v"]!.GetValue<double>().Should().BeApproximately(12.0, 1e-9);
        samples[2]!["age"]!.GetValue<double>().Should().BeApproximately(1.0, 1e-9);
        samples[3]!["v"]!.GetValue<double>().Should().BeApproximately(10.0, 1e-9);
        samples[3]!["age"]!.GetValue<double>().Should().BeApproximately(1.0, 1e-9);
        json["backend_info"]!["source_count"]!.GetValue<int>().Should().Be(1);
        json["backend_info"]!["composed_frame_count"]!.GetValue<int>().Should().Be(5);
    }

    [Fact]
    public async Task Timestamp_ExactlyOnFrame_UsesThatFrame()
    {
        var ctx = NewContext();
        AddVoltageFrames(ctx);

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[4]}""");
        var sample = Samples(json)[0]!;

        sample["v"]!.GetValue<double>().Should().BeApproximately(12.0, 1e-9);
        sample["frame_t"]!.GetValue<double>().Should().BeApproximately(4.0, 1e-9);
        sample["age"]!.GetValue<double>().Should().BeApproximately(0.0, 1e-9);
    }

    [Fact]
    public async Task SameTimestamp_LastInStableOrderWins()
    {
        var ctx = NewContext();
        ctx.Frames.Add(new ReplayFrame(1.0, 0x182, 8, VoltageData(100), FrameFlags.None));
        ctx.Frames.Add(new ReplayFrame(1.0, 0x182, 8, VoltageData(110), FrameFlags.None));

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1]}""");

        Samples(json)[0]!["v"]!.GetValue<double>().Should().BeApproximately(11.0, 1e-9);
    }

    [Fact]
    public async Task BeforeFirstFrame_ReturnsNullReason()
    {
        var ctx = NewContext();
        AddVoltageFrames(ctx);

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[-1]}""");
        var sample = Samples(json)[0]!;

        sample["v"].Should().BeNull();
        sample["frame_t"].Should().BeNull();
        sample["age"].Should().BeNull();
        sample["reason"]!.GetValue<string>().Should().Be("before_first_frame");
    }

    [Fact]
    public async Task AfterLastFrame_ReportsUncappedAge()
    {
        var ctx = NewContext();
        AddVoltageFrames(ctx);

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[100]}""");
        var sample = Samples(json)[0]!;

        sample["v"]!.GetValue<double>().Should().BeApproximately(10.0, 1e-9);
        sample["frame_t"]!.GetValue<double>().Should().BeApproximately(8.0, 1e-9);
        sample["age"]!.GetValue<double>().Should().BeApproximately(92.0, 1e-9);
    }

    [Fact]
    public async Task DuplicateAndUnsortedTimestamps_EchoInRequestOrder()
    {
        var ctx = NewContext();
        AddVoltageFrames(ctx);

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[9,1,4,4]}""");
        var samples = Samples(json);

        samples.Select(s => s!["t"]!.GetValue<double>())
            .Should().Equal(9.0, 1.0, 4.0, 4.0);
        samples.Select(s => s!["v"]!.GetValue<double>())
            .Should().Equal(10.0, 10.0, 12.0, 12.0);
    }

    [Fact]
    public async Task MultipleSources_WithoutSuffix_PerKeyError_ListsSources()
    {
        var ctx = NewContext();
        ctx.LoadedSourceIds.Add("src2");
        ctx.FramesBySource["src1"] = new List<ReplayFrame>
        {
            new(0, 0x182, 8, VoltageData(100), FrameFlags.None),
        };
        ctx.FramesBySource["src2"] = new List<ReplayFrame>
        {
            new(0, 0x182, 8, VoltageData(110), FrameFlags.None),
        };

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1]}""");
        var signal = FirstSignal(json);

        signal["error"]!.GetValue<string>().Should().Contain("src1").And.Contain("src2");
        signal.ContainsKey("samples").Should().BeFalse();
    }

    [Fact]
    public async Task ExplicitSuffix_SamplesOnlyThatSource()
    {
        var ctx = NewContext();
        ctx.LoadedSourceIds.Add("src2");
        ctx.FramesBySource["src1"] = new List<ReplayFrame>
        {
            new(0, 0x182, 8, VoltageData(100), FrameFlags.None),
        };
        ctx.FramesBySource["src2"] = new List<ReplayFrame>
        {
            new(0, 0x182, 8, VoltageData(110), FrameFlags.None),
        };

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage.src2"],"timestamps":[1]}""");
        var signal = FirstSignal(json);

        signal["source_id"]!.GetValue<string>().Should().Be("src2");
        signal["samples"]!.AsArray()[0]!["v"]!.GetValue<double>()
            .Should().BeApproximately(11.0, 1e-9);
    }

    [Fact]
    public async Task UnknownSuffix_Errors()
    {
        var json = await RunAsync(NewContext(),
            """{"signal_keys":["0x182.BatteryVoltage.nope"],"timestamps":[1]}""");

        FirstSignal(json)["error"]!.GetValue<string>().Should().Contain("nope");
    }

    [Fact]
    public async Task EmptySuffix_InvalidKey()
    {
        var json = await RunAsync(NewContext(),
            """{"signal_keys":["0x182.BatteryVoltage."],"timestamps":[1]}""");

        FirstSignal(json)["error"]!.GetValue<string>().Should().Contain("empty source id");
    }

    [Fact]
    public async Task AmbiguousStandardExtended_RequiresMessageName()
    {
        var ctx = NewContext();
        ctx.CurrentDbc = ChatToolTestDbc.BuildDualFormatDbc();
        ctx.Frames.Add(new ReplayFrame(0, 0x100, 8,
            new byte[] { 5, 0, 0, 0, 0, 0, 0, 0 }, FrameFlags.None, true));

        var ambiguous = await RunAsync(ctx,
            """{"signal_keys":["0x100.Foo"],"timestamps":[0]}""");
        FirstSignal(ambiguous)["error"]!.GetValue<string>().Should().Contain("ambiguous");

        var resolved = await RunAsync(ctx,
            """{"signal_keys":["0x100.Foo"],"message_names":["ExtMsg"],"timestamps":[0]}""");
        Samples(resolved)[0]!["v"]!.GetValue<double>().Should().BeApproximately(5.0, 1e-9);
    }

    [Fact]
    public async Task AmbiguousChannels_WithoutPin_Errors()
    {
        var ctx = NewContext();
        ctx.Frames.Add(new ReplayFrame(0, 0x182, 8, VoltageData(100), FrameFlags.None, false, 1));
        ctx.Frames.Add(new ReplayFrame(0, 0x182, 8, VoltageData(110), FrameFlags.None, false, 2));

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1]}""");
        var signal = FirstSignal(json);

        signal["error"]!.GetValue<string>().Should().Contain("ambiguous channels");
        Samples(json)[0]!["reason"]!.GetValue<string>().Should().Be("channel_ambiguous");
    }

    [Fact]
    public async Task ChannelPin_FiltersFrames()
    {
        var ctx = NewContext();
        ctx.Frames.Add(new ReplayFrame(0, 0x182, 8, VoltageData(100), FrameFlags.None, false, 1));
        ctx.Frames.Add(new ReplayFrame(0, 0x182, 8, VoltageData(110), FrameFlags.None, false, 2));

        var pinned = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"channels":[2],"timestamps":[1]}""");
        Samples(pinned)[0]!["v"]!.GetValue<double>().Should().BeApproximately(11.0, 1e-9);

        var missing = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"channels":[9],"timestamps":[1]}""");
        FirstSignal(missing)["error"]!.GetValue<string>().Should().Contain("channel 9");
        Samples(missing)[0]!["reason"]!.GetValue<string>().Should().Be("no_frames_for_signal");
    }

    [Fact]
    public async Task ShortPayload_ReturnsPayloadTooShort_NotZero()
    {
        var ctx = NewContext();
        // BatteryVoltage 从 bit 4 开始、16 位 → 需要 3 字节；这里只有 2 字节。
        ctx.Frames.Add(new ReplayFrame(0, 0x182, 2,
            new byte[] { 0x00, 0x00 }, FrameFlags.None));

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1]}""");
        var sample = Samples(json)[0]!;

        sample["v"].Should().BeNull();
        sample["reason"]!.GetValue<string>().Should().Be("payload_too_short");
        sample["frame_t"]!.GetValue<double>().Should().BeApproximately(0.0, 1e-9);
    }

    [Fact]
    public async Task NonFiniteDecode_ReturnsNonFiniteValue()
    {
        var ctx = NewContext();
        ctx.CurrentDbc = ChatToolTestDbc.BuildNanFactorDbc();
        ctx.Frames.Add(new ReplayFrame(0, 0x182, 8, new byte[8], FrameFlags.None));

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.NanSignal"],"timestamps":[1]}""");
        var sample = Samples(json)[0]!;

        sample["v"].Should().BeNull();
        sample["reason"]!.GetValue<string>().Should().Be("non_finite_value");
    }

    [Fact]
    public async Task NoFramesForSignal_StillReturnsFullMatrix()
    {
        var ctx = NewContext();
        ctx.Frames.Add(new ReplayFrame(0, 0x999, 8, new byte[8], FrameFlags.None));

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1,2,3]}""");
        var signal = FirstSignal(json);

        signal["error"]!.GetValue<string>().Should().Contain("no frames");
        signal["samples"]!.AsArray().Should().HaveCount(3);
        signal["samples"]!.AsArray()
            .Select(s => s!["reason"]!.GetValue<string>())
            .Should().AllBe("no_frames_for_signal");
    }

    [Fact]
    public async Task SignalLengthAbove64_ReturnsInvalidSignalDefinition()
    {
        var ctx = NewContext();
        ctx.CurrentDbc = ChatToolTestDbc.BuildWideSignalDbc();
        ctx.Frames.Add(new ReplayFrame(0, 0x182, 8, new byte[8], FrameFlags.None));

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.TooWide"],"timestamps":[1]}""");
        var signal = FirstSignal(json);

        signal["error"]!.GetValue<string>().Should().Contain("invalid signal definition");
        Samples(json)[0]!["reason"]!.GetValue<string>().Should().Be("invalid_signal_definition");
    }

    [Fact]
    public async Task ValueTable_ReturnsEnumLabel()
    {
        var ctx = NewContext();
        ctx.CurrentDbc = ChatToolTestDbc.BuildEnumDbc();
        var data = new byte[8];
        data[0] = 1;
        ctx.Frames.Add(new ReplayFrame(0, 0x182, 8, data, FrameFlags.None));

        var json = await RunAsync(ctx,
            """{"signal_keys":["0x182.BmsState"],"timestamps":[1]}""");

        Samples(json)[0]!["enum_label"]!.GetValue<string>().Should().Be("On");
    }

    [Fact]
    public async Task StoreFrameOrder_Unchanged()
    {
        var ctx = NewContext();
        ctx.Frames.Add(new ReplayFrame(4.0, 0x182, 8, VoltageData(120), FrameFlags.None));
        ctx.Frames.Add(new ReplayFrame(0.0, 0x182, 8, VoltageData(100), FrameFlags.None));
        ctx.Frames.Add(new ReplayFrame(2.0, 0x182, 8, VoltageData(110), FrameFlags.None));
        var before = ctx.Frames.Select(f => f.Timestamp).ToArray();

        await RunAsync(ctx,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1,3,5]}""");

        ctx.Frames.Select(f => f.Timestamp).Should().Equal(before);
    }

    [Fact]
    public async Task PreCancelledToken_ReturnsCancelled()
    {
        var ctx = NewContext();
        AddVoltageFrames(ctx);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var tool = new SampleSignalsAtTool(ctx, NullLogger<SampleSignalsAtTool>.Instance);
        var raw = await tool.ExecuteAsync(
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1]}""", cts.Token);

        JsonNode.Parse(raw)!["error"]!.GetValue<string>().Should().Be("cancelled");
    }

    [Fact]
    public async Task NoDbc_NoTrace_Errors()
    {
        var noDbc = NewContext();
        noDbc.CurrentDbc = null;
        (await RunAsync(noDbc,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1]}"""))
            ["error"]!.GetValue<string>().Should().Be("no DBC loaded");

        var noTrace = NewContext();
        noTrace.LoadedSourceIds.Clear();
        (await RunAsync(noTrace,
            """{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1]}"""))
            ["error"]!.GetValue<string>().Should().Be("no trace loaded");
    }

    [Theory]
    [InlineData("""{"signal_keys":[],"timestamps":[1]}""")]
    [InlineData("""{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[]}""")]
    [InlineData("""{"signal_keys":[""],"timestamps":[1]}""")]
    [InlineData("""{"signal_keys":["0x182.BatteryVoltage"],"timestamps":["x"]}""")]
    [InlineData("""{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1e400]}""")]
    [InlineData("""{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1],"message_names":["a","b"]}""")]
    [InlineData("""{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[1],"channels":[99999]}""")]
    public async Task InvalidArguments_ReturnTopLevelError(string args)
    {
        var json = await RunAsync(NewContext(), args);

        json["error"].Should().NotBeNull();
        json.ContainsKey("signals").Should().BeFalse();
    }

    [Fact]
    public async Task TooManyKeysOrTimestamps_ReturnTopLevelError()
    {
        var keys = string.Join(",", Enumerable.Repeat("\"0x182.BatteryVoltage\"", 9));
        var tooManyKeys = await RunAsync(NewContext(),
            $$"""{"signal_keys":[{{keys}}],"timestamps":[1]}""");
        tooManyKeys["error"].Should().NotBeNull();

        var tss = string.Join(",", Enumerable.Repeat("1", 51));
        var tooManyTimestamps = await RunAsync(NewContext(),
            $$"""{"signal_keys":["0x182.BatteryVoltage"],"timestamps":[{{tss}}]}""");
        tooManyTimestamps["error"].Should().NotBeNull();
    }
}
```

- [ ] **Step 3: 运行测试，确认 RED**

Run:

```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SampleSignalsAtToolTests"
```

Expected: 编译失败，`CS0246` / `CS0117`（`SampleSignalsAtTool`、`FramesBySource`、三个 builder 不存在）。这就是 RED 证据。

- [ ] **Step 4: 抽出共享谓词**

在 `GetSignalOverviewTool.cs` 的 `DecodeSignalFrames` 上方/内部加入：

```csharp
    /// <summary>帧与 DBC 报文的匹配谓词：裸 ID 相等 + 扩展位相等。</summary>
    internal static bool MatchesSignalFrame(ReplayFrame f, uint messageId)
    {
        // canId 是 Message.Id（带 IDE 位），f.Id 是裸 11/29 位 ID。数值和格式
        // 都要比：否则标准 0x100 与扩展 0x100 会互相取到对方的帧。
        var isExtended = (messageId & 0x80000000u) != 0;
        return (f.Id & 0x7FFFFFFFu) == (messageId & 0x7FFFFFFFu)
            && f.IsExtended == isExtended;
    }
```

把 `DecodeSignalFrames` 内原来的两行判断替换为：

```csharp
            if (!MatchesSignalFrame(f, canId))
                continue;
```

（`isExtended` / `rawId` 局部变量删除；其余不变。）

- [ ] **Step 5: 实现工具**

Create `src/PeakCan.Host.Analysis/ChatTools/SampleSignalsAtTool.cs`：

```csharp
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
```

- [ ] **Step 6: 运行测试，确认 GREEN**

Run:

```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SampleSignalsAtToolTests"
```

Expected: 全部通过（21 个测试方法，Theory 展开后更多）。

- [ ] **Step 7: 回归既有 chat tool 测试（定向）**

Run:

```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~GetSignalOverviewToolTests|FullyQualifiedName~SearchSignalTraceToolTests|FullyQualifiedName~ChatToolsRegressionTests"
```

Expected: 全绿（谓词抽取与 fake 扩展不改变既有行为）。

- [ ] **Step 8: 不提交**

按用户纪律：不要 `git commit`。把改动留在工作树。

---

### Task 2: J1939 虚拟帧端到端（真实 store/context）

**Files:**
- Test: `tests/PeakCan.Host.Mcp.Tests/Tools/SampleSignalsAtJ1939Tests.cs`

**Interfaces:**
- Consumes: `HeadlessTraceStore.LoadAsync(string, CancellationToken)`；`HeadlessChatToolContext`；`SessionTools.LoadDbcAsync(string, CancellationToken)`；`SessionFrameComposer.Compose(IReadOnlyList<ReplayFrame>, J1939ReassemblyService)`；`TpCmMessage.Bam(ushort, byte, uint).Encode()`；`TpDtMessage(byte, byte[]).Encode()`；`J1939Id.Compose(byte, uint, byte, byte?)`。
- Produces: 无生产代码；characterization test。

- [ ] **Step 1: 写测试文件**

Create `tests/PeakCan.Host.Mcp.Tests/Tools/SampleSignalsAtJ1939Tests.cs`：

```csharp
using System.Globalization;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.J1939;
using PeakCan.Host.Analysis.ChatTools;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Analysis.J1939;
using PeakCan.Host.Analysis.Nm;
using PeakCan.Host.Core.J1939;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Mcp.Context;
using PeakCan.Host.Mcp.Session;
using PeakCan.Host.Mcp.Tools;
using Xunit;

namespace PeakCan.Host.Mcp.Tests.Tools;

public sealed class SampleSignalsAtJ1939Tests
{
    [Fact]
    public async Task Samples_ReassembledTpMessage()
    {
        var payload = Enumerable.Range(0, 49).Select(i => (byte)(i + 1)).ToArray();
        var cm = TpCmMessage.Bam((ushort)payload.Length, 7, 0x00FEF1).Encode();
        var lines = new List<string>
        {
            $"   1.000000 01  {J1939Id.Compose(6, 0x00EC00, 0x01, 0xFF):X8}x  8  {Convert.ToHexString(cm)}",
        };
        for (var i = 0; i < 7; i++)
        {
            var chunk = payload.Skip(i * 7).Take(7).ToArray();
            var data = new TpDtMessage((byte)(i + 1), chunk).Encode();
            var ts = (1.01 + i * 0.01).ToString("F6", CultureInfo.InvariantCulture);
            lines.Add($"   {ts} 01  {J1939Id.Compose(6, 0x00EB00, 0x01, 0xFF):X8}x  8  {Convert.ToHexString(data)}");
        }

        var ascPath = Path.Combine(Path.GetTempPath(), $"tp-{Guid.NewGuid():N}.asc");
        var dbcPath = Path.Combine(Path.GetTempPath(), $"tp-{Guid.NewGuid():N}.dbc");
        await File.WriteAllLinesAsync(ascPath, lines);
        try
        {
            await using var store = new HeadlessTraceStore();
            var load = await store.LoadAsync(ascPath, default);
            var rawCount = store.GetFrames(load.SourceId).Count;

            var composed = SessionFrameComposer.Compose(
                store.GetFrames(load.SourceId), new J1939ReassemblyService());
            composed.Count.Should().BeGreaterThan(rawCount);
            // Compose 把虚拟帧追加在原始帧之后；第一条虚拟帧就是重组消息。
            var virtualFrame = composed[rawCount];

            var dbc = new DbcService(NullLogger<DbcService>.Instance);
            var nm = new NmAnalysisService(store, dbc);
            using var ctx = new HeadlessChatToolContext(store, dbc, nm);
            var session = new SessionTools(store, dbc, ctx);

            var dbcId = 0x80000000u | virtualFrame.Id;
            await File.WriteAllTextAsync(dbcPath, $"""
VERSION ""
BO_ {dbcId} TpMsg: 8 ECU
 SG_ TpSig : 0|16@1+ (1,0) [0|65535] "" ECU
""");
            (await session.LoadDbcAsync(dbcPath, default)).Should().Contain("\"ok\":true");

            var tool = new SampleSignalsAtTool(ctx, NullLogger<SampleSignalsAtTool>.Instance);
            var key = $"0x{dbcId:X8}.TpSig";
            var rawJson = await tool.ExecuteAsync(
                $$"""{"signal_keys":["{{key}}"],"timestamps":[2.0]}""", default);
            var json = JsonNode.Parse(rawJson)!.AsObject();
            var signal = json["signals"]!.AsArray()[0]!.AsObject();

            signal.ContainsKey("error").Should().BeFalse(
                signal["error"]?.GetValue<string>());
            var sample = signal["samples"]!.AsArray()[0]!;
            sample["v"]!.GetValue<double>().Should().BeApproximately(513, 1e-9);
            sample["frame_t"]!.GetValue<double>().Should().BeGreaterThan(1.0);
        }
        finally
        {
            File.Delete(ascPath);
            File.Delete(dbcPath);
        }
    }
}
```

- [ ] **Step 2: 运行，记录 RED 证据（characterization test 的 RED 方式）**

Run:

```bash
dotnet test tests/PeakCan.Host.Mcp.Tests/PeakCan.Host.Mcp.Tests.csproj --filter "FullyQualifiedName~SampleSignalsAtJ1939Tests"
```

Expected: 首次运行很可能直接 GREEN（工具在 Task 1 已覆盖虚拟帧——它只消费 `GetFrames`）。若 GREEN，按下面做一次**临时反向验证**证明测试真的钉住虚拟帧链路：

1. 把 `composed` 替换为 `store.GetFrames(load.SourceId)`（即跳过 `SessionFrameComposer`），重新运行 → 测试必须 RED（`signals[0].error` 为 `no frames for this signal` 或找不到 key）。
2. 恢复 `composed`，重新运行 → GREEN。

若首次运行是 RED，先读错误：通常是 DBC ID/时序假设不成立，按实际 `virtualFrame.Id`/`frame_t` 修正测试（不要改产品代码）。

- [ ] **Step 3: 不提交**

---

### Task 3: MCP 注册 + instructions + 契约/E2E 测试

**Files:**
- Modify: `src/PeakCan.Host.Mcp/ToolCatalog.cs`
- Modify: `src/PeakCan.Host.Mcp/Instructions.cs`
- Modify: `tests/PeakCan.Host.Mcp.Tests/ToolCatalogTests.cs`
- Modify: `tests/PeakCan.Host.Mcp.Tests/E2E/StdioEndToEndTests.cs`
- Modify: `tests/PeakCan.Host.Mcp.Tests/Tools/ToolFieldContractTests.cs`

**Interfaces:**
- Consumes: Task 1 的 `SampleSignalsAtTool`。
- Produces: `ToolCatalog` 19 工具；`Instructions.Text` 含 `sample_signals_at` 例外句。

- [ ] **Step 1: 先改测试（RED）**

`ToolCatalogTests.cs` 整体替换为：

```csharp
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.Analysis.ChatTools;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Analysis.Nm;
using PeakCan.Host.Mcp;
using PeakCan.Host.Mcp.Context;
using PeakCan.Host.Mcp.Session;
using PeakCan.Host.Mcp.Tools;
using Xunit;

namespace PeakCan.Host.Mcp.Tests;

public sealed class ToolCatalogTests
{
    [Fact]
    public void Catalog_Has19ToolsWithValidSchemas()
    {
        // SessionTools 需要与 store/dbc 同源的 HeadlessChatToolContext（R15）；
        // 分析工具的上下文只需满足 IChatToolContext 契约，与清单无关。
        var store = new HeadlessTraceStore();
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        var nm = new NmAnalysisService(store, dbc);
        var sessionCtx = new HeadlessChatToolContext(store, dbc, nm);
        var session = new SessionTools(store, dbc, sessionCtx);

        var ctx = Substitute.For<IChatToolContext>();

        var catalog = ToolCatalog.Build(ctx, session);

        var expected = new[]
        {
            "search_signals", "get_signal_overview", "anomaly_scan",
            "get_dbc_signal", "get_dbc_message", "find_related_signals",
            "search_signal_trace", "analyze_timing_sequence",
            "get_trace_info", "get_dbc_info",
            "get_nm_profile", "get_nm_overview", "get_nm_events",
            "sample_signals_at",
            "load_trace", "remove_trace", "load_dbc",
            "reset_session", "list_loaded_sources",
        };

        catalog.Tools.Should().HaveCount(19);
        catalog.Tools.Select(t => t.Name).Distinct().Should().HaveCount(19);
        catalog.Tools.Select(t => t.Name).Should().BeEquivalentTo(expected);
        catalog.Tools.Should().OnlyContain(
            t => t.InputSchema.ValueKind == System.Text.Json.JsonValueKind.Object);
        catalog.Executors.Count.Should().Be(19);
    }
}
```

`StdioEndToEndTests.cs`：

- 两处 `18` 改成 `19`。
- 在 `init["instructions"]` 断言后加：

```csharp
        init["instructions"]!.GetValue<string>().Should().Contain("sample_signals_at");
```

- 在 `firstSignalKey` 定义（`var firstSignalKey = ...`）之后、`analyze_timing_sequence` 调用之前插入：

```csharp
        var sampleReply = Result(await server.RequestAsync("tools/call", new
        {
            name = "sample_signals_at",
            arguments = new
            {
                signal_keys = new[] { firstSignalKey },
                timestamps = new[] { loaded["duration"]!.GetValue<double>() / 2 },
            },
        }));
        sampleReply["isError"]!.GetValue<bool>().Should().BeFalse();
        var sampleJson = JsonNode.Parse(Text(sampleReply))!;
        sampleJson["signals"].Should().BeOfType<JsonArray>();
        sampleJson["backend_info"]!["source_count"]!.GetValue<int>().Should().Be(1);
```

`ToolFieldContractTests.cs` 追加（在最后一个 `[Fact]` 后）：

```csharp
    [Fact]
    public async Task SampleSignalsAt_Output_HasDocumentedTopLevelKeys()
    {
        var (store, ctx, _) = await LoadFixtureSessionAsync();
        await using var storeGuard = store;
        using var ctxGuard = ctx;

        var search = new SearchSignalsTool(ctx, NullLogger<SearchSignalsTool>.Instance);
        var searchJson = JsonNode.Parse(
            await search.ExecuteAsync("""{"terms":["temp"]}""", default))!;
        var key = searchJson["results"]!.AsArray()[0]!["signal_key"]!.GetValue<string>();

        var tool = new SampleSignalsAtTool(ctx, NullLogger<SampleSignalsAtTool>.Instance);
        var raw = await tool.ExecuteAsync(
            $$"""{"signal_keys":["{{key}}"],"timestamps":[0.5]}""", default);
        var json = JsonNode.Parse(raw)!.AsObject();

        json.ContainsKey("signals").Should().BeTrue();
        json["signals"].Should().BeOfType<JsonArray>();
        json["backend_info"].Should().BeOfType<JsonObject>();
        json["backend_info"]!["source_count"]!.GetValue<int>().Should().Be(1);
        json["backend_info"]!["composed_frame_count"]!.GetValue<int>().Should().BeGreaterThan(0);
    }
```

- [ ] **Step 2: 运行，确认 RED**

Run:

```bash
dotnet build src/PeakCan.Host.Mcp/PeakCan.Host.Mcp.csproj
dotnet test tests/PeakCan.Host.Mcp.Tests/PeakCan.Host.Mcp.Tests.csproj --filter "FullyQualifiedName~ToolCatalogTests|FullyQualifiedName~ToolFieldContractTests"
```

Expected: `ToolCatalogTests` 失败（18 != 19）。

- [ ] **Step 3: 注册工具与文案**

`ToolCatalog.cs` 的 analysis 数组里，在 `new SearchSignalTraceTool(...)` 之后加：

```csharp
            new SampleSignalsAtTool(ctx, nf.CreateLogger<SampleSignalsAtTool>()),
```

`load_trace` 描述改为：

```
"Load an ASC/BLF trace. First load becomes master. Returns source_id, channels, and DBC coverage. Non-NM analysis tools aggregate all loaded sources; sample_signals_at requires an explicit source per key when multiple are loaded.",
```

`list_loaded_sources` 描述改为：

```
"List only the currently loaded traces and DBC (not files on disk), including channels and master. Non-NM analysis tools aggregate all loaded sources; sample_signals_at requires an explicit source per key when multiple are loaded.",
```

`Instructions.cs` 整体替换为：

```csharp
namespace PeakCan.Host.Mcp;

public static class Instructions
{
    public const string Text = """
PeakCan trace analysis server.

Usage order:
1. load_dbc(path)            - absolute path; replaces any previously loaded DBC
2. load_trace(path)          - absolute path; first trace becomes master
3. list_loaded_sources()     - confirm source_id, channels, DBC path and counts
4. Analysis tools: NM tools take source_id / channel; sample_signals_at takes one source per key; other non-NM tools aggregate all sources.

Rules:
- Paths must be absolute; load_trace responses include the resolved path and cwd.
- NM tools (get_nm_*) take an explicit channel when the trace has more than one; NM analysis never mixes channels.
- Non-NM analysis tools aggregate every loaded source and channel, except sample_signals_at: with multiple sources each key must carry a .<source_id> suffix, and a multi-channel source needs channels to pin one.
- Multiple sources: NM tools require an explicit source_id.
- reset_session() clears everything.
""";
}
```

- [ ] **Step 4: 运行 GREEN**

Run:

```bash
dotnet build src/PeakCan.Host.Mcp/PeakCan.Host.Mcp.csproj
dotnet test tests/PeakCan.Host.Mcp.Tests/PeakCan.Host.Mcp.Tests.csproj --filter "FullyQualifiedName~ToolCatalogTests|FullyQualifiedName~ToolFieldContractTests"
```

Expected: 全绿。

- [ ] **Step 5: 跑 MCP 全套定向（含 E2E）**

Run:

```bash
dotnet build src/PeakCan.Host.Mcp/PeakCan.Host.Mcp.csproj
dotnet test tests/PeakCan.Host.Mcp.Tests/PeakCan.Host.Mcp.Tests.csproj
```

Expected: 全绿（含 `StdioEndToEndTests`、`SampleSignalsAtJ1939Tests`、架构测试）。E2E 依赖最新构建的 exe，所以先 build。

- [ ] **Step 6: 不提交**

---

### Task 4: 文档 + 反向验证 + 收尾

**Files:**
- Modify: `docs/mcp-usage.md`
- Verify: Task 1–3 的测试通过；逐条做反向验证（改动后必须还原）。

**Interfaces:**
- Consumes: 前三个 Task 的实现与测试。
- Produces: 文档与验证记录。

- [ ] **Step 1: 更新 `docs/mcp-usage.md`**

1. 工具数两处 `18` → `19`（"工具列表应有 19 个工具（14 个分析工具 + 5 个会话工具）"、"只暴露 19 个工具"）。
2. 在分析工具调用顺序示例后加一句：

```
5. `sample_signals_at`：按绝对时间戳采样一组信号；先用 `search_signals` 找 key。
```

3. 在「多 trace 聚合语义」小节追加：

```
- 例外：`sample_signals_at` 不聚合。多 source 时每个 key 必须带 `.SourceId`；单 source 可省略。
- 多通道：`sample_signals_at` 可用可选 `channels` 平行数组钉住通道；未钉且同 ID 跨通道时该 key 报错，不静默混采。
```

4. 新增小节「`sample_signals_at` 语义」：

```
- 取值为 last-at-or-before：不晚于 t 的最后一帧（保持语义），不插值、不取最近帧。
- 桌面绿线锚点使用 nearest，同一时刻的采样值可能与桌面锚点不同；这是有意差异。
- 每样本返回 `t / v / frame_t / age`；`age = t - frame_t`，用于判断信号是否过期。
- 原因码：`before_first_frame`、`payload_too_short`、`non_finite_value`、`no_frames_for_signal`、`channel_ambiguous`、`invalid_signal_definition`。
- 信号解析失败时该 key 只返回 `{key, error}`；解析成功但不可采样时仍返回完整 key × timestamps 矩阵。
- `backend_info.source_count` / `composed_frame_count` 描述本次调用实际用到的 source 与 composed 帧数。
```

5. 在「MCP 与桌面端工具输出差异」表格加一行：

```
| `sample_signals_at` | 仅 MCP 暴露 | 桌面不注册（桌面用 watch list + 锚点） |
```

- [ ] **Step 2: 定向回归（最终证据）**

Run:

```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SampleSignalsAtToolTests|FullyQualifiedName~GetSignalOverviewToolTests|FullyQualifiedName~SearchSignalTraceToolTests|FullyQualifiedName~ChatToolsRegressionTests"
dotnet build src/PeakCan.Host.Mcp/PeakCan.Host.Mcp.csproj
dotnet test tests/PeakCan.Host.Mcp.Tests/PeakCan.Host.Mcp.Tests.csproj
```

Expected: 两套全绿。

- [ ] **Step 3: 反向验证（逐条改、跑、还原）**

对下面每一行：做"临时改动"→ 跑指定 filter → 期望指定测试 RED → **还原**改动。

| 临时改动 | 运行 filter | 期望 RED 的测试 |
|---|---|---|
| `LastAtOrBefore` 的 `<=` 改为 `<` | `FullyQualifiedName~SampleSignalsAtToolTests` | `Timestamp_ExactlyOnFrame_UsesThatFrame` |
| `LastAtOrBefore` 命中后把 `lo = mid + 1` 改为 `hi = mid - 1`（同刻取第一条） | 同上 | `SameTimestamp_LastInStableOrderWins` |
| 删除 `channels.Count > 1` 分支 | 同上 | `AmbiguousChannels_WithoutPin_Errors` |
| 把 payload 检查改成 `if (false)` | 同上 | `ShortPayload_ReturnsPayloadTooShort_NotZero` |
| 删除 `!double.IsFinite` 分支 | 同上 | `NonFiniteDecode_ReturnsNonFiniteValue` |
| 删除多 source 无后缀分支（直接用 `sources[0]`） | 同上 | `MultipleSources_WithoutSuffix_PerKeyError_ListsSources` |
| 删除未知 source 校验（直接赋值） | 同上 | `UnknownSuffix_Errors` |
| 在过滤前对 `GetFrames` 返回列表做原地排序：`if (frames is List<ReplayFrame> shared) shared.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));` | 同上 | `StoreFrameOrder_Unchanged` |
| 删除 `signal_keys.Count > 8` / `timestamps.Count > 50` 校验 | 同上 | `TooManyKeysOrTimestamps_ReturnTopLevelError` |
| Task 2 测试里用 raw frames 替换 `composed` | `FullyQualifiedName~SampleSignalsAtJ1939Tests` | `Samples_ReassembledTpMessage` |

记录每条结果（RED 的测试名 + 还原后 GREEN）。

- [ ] **Step 4: 架构与桌面零改动检查**

Run:

```bash
git status --porcelain -- src/PeakCan.Host.App tests/PeakCan.Host.App.Tests/Services/ChatTools/ChatToolsRegressionTests.cs
```

Expected: 空输出（本计划不触碰桌面）。

- [ ] **Step 5: 不提交**

所有改动留在工作树；由用户决定提交/合并。

---

## Self-Review

**Spec coverage:**

| Spec 章节 | 覆盖任务 |
|---|---|
| §4.2 schema | Task 1 Step 5 |
| §4.3 参数校验 | Task 1 tests（`InvalidArguments_*`、`TooManyKeysOrTimestamps_*`） |
| §4.4 解析/采样算法 | Task 1 Step 5；多源/多通道/短 payload/非有限/定义防护均有测试 |
| §4.5 响应 | Task 1 tests（`backend_info`、`samples`、`enum_label`） |
| §4.6 原因码 | Task 1 tests 逐条覆盖 |
| §5.1 last-at-or-before | Task 1 `Samples_Use_LastFrameAtOrBefore` 等 |
| §5.5 帧序/tie-break | Task 1 `SameTimestamp_LastInStableOrderWins`、`StoreFrameOrder_Unchanged` |
| §5.6 共享谓词 | Task 1 Step 4 |
| §5.8 MCP-only | Task 3；Task 4 Step 4 |
| §7 文档/instructions | Task 3 Step 3、Task 4 Step 1 |
| §8.1/8.2 测试 | Task 1–3 |
| §8.3 反向验证 | Task 4 Step 3 |
| §9 验收 | Task 4 Step 2–4 |

**Placeholder scan:** 无 TBD/TODO/“类似 Task N”。每个代码步骤都有完整可粘贴内容。

**Type consistency:** `SampleSignalsAtTool` ctor、`MatchesSignalFrame(ReplayFrame, uint)`、`FramesBySource`、三个 builder、`composed_frame_count`、六个原因码在各 Task 中一致。

**Review Focus:** 五行均在 Task 1/2 有具体测试（见上文 Review Focus 小节）。
