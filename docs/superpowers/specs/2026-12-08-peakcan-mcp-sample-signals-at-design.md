# PeakCan Host MCP v2：`sample_signals_at` 设计

- 日期：2026-12-08
- 状态：已实施（`20ff3af9 feat(mcp): add sample_signals_at for timestamped signal sampling`，2026-12-08；原状态：已评审，架构评审 findings 与裁定见 §5.9）
- 上游：`docs/superpowers/specs/2026-12-07-peakcan-mcp-server-design.md` §5.3 / §12
- worktree：`.claude/worktrees/peakcan-mcp`（分支 `worktree-peakcan-mcp`）

## 1. 背景与目标

v1 把 13 个分析工具 + 5 个会话工具暴露给外部 agent，但砍掉了 watch list / 分组 / 别名 / `seek_to` / `get_anchor_info`：这些工具在 headless 下没有读回路径（v1 spec §5.3）。v1 §12 把「headless 定向分析原语 `sample_signals_at(ts, keys)`」列为 v2。

v1 现状下，agent 想知道「这组信号在若干关键时刻的值」只能：

- `get_signal_overview`：全 trace 的 min/max/首末/跳变，没有任意时刻取值；
- `search_signal_trace`：时间窗内 LTTB 降采样曲线，点取值的精度和输出尺寸都不合适，且需要给窗口。

**目标**：新增一个无状态、只读的 MCP 工具 `sample_signals_at`，输入一组信号键与一组绝对时间戳，返回每个信号在每个时刻的**保持值**（last-at-or-before），并给出所用帧时间与 age，让 agent 能判断值是否过期。它替代的是 headless 下的 watch-list 工作流，不是桌面 watch list 本身。

**成功标准**：多源/多通道场景不产生静默错误值；短 payload、非有限值、信号缺失都以结构化原因返回；桌面行为零改动；MCP 工具面 18 → 19。

## 2. 范围与非目标

**做**：

- 新工具 `sample_signals_at`（Analysis 层实现，仅在 MCP 注册）。
- last-at-or-before 采样；批量时间戳（1..50）；批量信号（1..8）。
- 多 source 显式约束；多 channel 可选 pin 与歧义报错。
- payload 覆盖检查、非有限值防护、J1939 虚拟帧采样。
- instructions、`docs/mcp-usage.md`、注册/契约/E2E 测试同步。

**不做**：

- 不复活 watch list / pin / alias / 分组 / 播放游标。
- 不做插值、不做 nearest 模式、不做逐帧时间序列（那是 `search_signal_trace` 的职责）。
- 不加缓存层（会话失效问题不值得为点采样引入）。
- 不注册到桌面 chat（`AiConversationViewModel.BuildChatTools` 不动）。
- 不新增全局通道过滤，不改 `ChannelFilter`。
- 不做时间戳相对锚点（headless 没有锚点）。

## 3. 事实与复用（已核实）

| 事实 | 证据 |
|---|---|
| `ReplayFrame` 带 `Channel`（`ushort`，默认 0），ASC/BLF 解析器均填充 | `src/PeakCan.Host.Core/Replay/ReplayFrame.cs:26`、`AscFormat.cs:283`、`BlfParser/CanMessageFlow.cs:46` |
| `SignalDecoder` 对 payload 不足**静默补 0**；零长度返回 0；长度 >64 抛异常 | `peakcan-hil-core/src/PeakCan.HIL.Core/Dbc/SignalDecoder.cs:16-19,52-57,95-101` |
| `SignalDecoder.TryDecodeEnumText` 可用（按 `(long)decodedValue` 查值表） | `SignalDecoder.cs:142-153` |
| MCP 上下文 `GetFrames` 已并入 J1939 虚拟帧，并按 source 缓存 | `src/PeakCan.Host.Mcp/Context/HeadlessChatToolContext.cs:36-42` |
| 无虚拟帧时 `SessionFrameComposer.Compose` 原样返回 store 列表引用 | `SessionFrameComposer.cs:15-17` |
| 帧匹配谓词 = 裸 ID 相等 + `IsExtended` 相等（DBC 侧用带 IDE 位的 `Message.Id`） | `GetSignalOverviewTool.cs:105-121` |
| `SignalKeyResolver.TryParse` 接受空 source 后缀（`0x182.Foo.`） | `SignalKeyResolver.cs:48-68` |
| 桌面绿线锚点使用 **nearest**（`BinarySearchNearestFrame`），不是 last-at-or-before | `GreenLineAnchorFlow.cs:148-158,206-220` |
| 无 TP 帧时 composed 列表可能未全局排序；有虚拟帧时 `raw.Concat(virtual)` 也不保证有序 | `SessionFrameComposer.cs:15-17` |

**复用**：`SignalKeyResolver`（键解析/消歧）、`GetSignalOverviewTool.ParseSignalRefs` 的并行数组约定（但本工具做更严格的运行时校验）、`McpToolAdapter` 的输出预算、`ChatToolBase` 的错误/取消封装。

## 4. 工具契约

### 4.1 名称与描述

工具名：`sample_signals_at`

Description（MCP 层，英文，无 UI 词汇）：

> Sample signal values at absolute timestamps. For each signal, returns the last frame at or before each timestamp (sample-and-hold; no interpolation and no nearest-frame lookup). Each sample reports the source frame time and age so stale or missing data is visible. Requires a loaded DBC and trace. When multiple sources are loaded every key must carry a .&lt;source_id&gt; suffix; for multi-channel sources pass the optional channels array to pin a channel.

### 4.2 输入 schema

```json
{
  "type": "object",
  "properties": {
    "signal_keys": {
      "type": "array",
      "items": {
        "type": "string",
        "pattern": "^0x[0-9A-Fa-f]+\\.[A-Za-z0-9_]+(\\.[A-Za-z0-9_-]+)?$"
      },
      "minItems": 1,
      "maxItems": 8,
      "description": "Signal keys in format CAN_ID_HEX.SignalName[.SourceId]. Use search_signals to discover keys."
    },
    "message_names": {
      "type": "array",
      "items": { "type": ["string", "null"] },
      "description": "Optional, parallel to signal_keys. Required when the same numeric CAN ID exists in both standard and extended form; entries may be null."
    },
    "channels": {
      "type": "array",
      "items": { "type": ["integer", "null"], "minimum": 0, "maximum": 65535 },
      "description": "Optional, parallel to signal_keys. Pins the CAN channel for a key; entries may be null. If omitted and the matched frames span multiple channels, that key returns an error."
    },
    "timestamps": {
      "type": "array",
      "items": { "type": "number" },
      "minItems": 1,
      "maxItems": 50,
      "description": "Absolute timestamps in seconds. Any order; duplicates allowed; echoed in request order."
    }
  },
  "required": ["signal_keys", "timestamps"],
  "additionalProperties": false
}
```

### 4.3 参数校验

JSON Schema 不是所有客户端都会强制，工具必须**运行时**校验；校验失败返回顶层 `{"error": "..."}`（沿用 v1 工具风格），不做静默截断或跳过：

- `signal_keys`：必须是数组，长度 1..8；每个元素必须是非空字符串。
- `timestamps`：必须是数组，长度 1..50；每个元素必须是 finite `double`（NaN / ±Inf / 字符串 / null 均报错）。
- `message_names`：若出现，必须是数组，长度 ≤ `signal_keys` 长度；元素为 string 或 null；空白字符串按 null 处理（与现有工具一致）。超长 → 顶层参数错误。
- `channels`：若出现，必须是数组，长度 ≤ `signal_keys` 长度；元素为 0..65535 的整数或 null；超长或越界 → 顶层参数错误。
- 负时间戳允许（通常得到 `before_first_frame`），不另设错误分支。
- 未知属性忽略（与现有工具一致）。

顶层错误文案建议：

- `missing or invalid 'signal_keys'`
- `too many signal_keys (max 8)`
- `signal_keys entries must be non-empty strings`
- `missing or invalid 'timestamps'`
- `too many timestamps (max 50)`
- `timestamps must be finite numbers`
- `'message_names' must be an array no longer than signal_keys`
- `'channels' must be an array of integers 0..65535 no longer than signal_keys`

### 4.4 解析与采样算法

对每个 key（按 `signal_keys` 索引，与 `message_names` / `channels` 对齐）：

1. **解析键**：`SignalKeyResolver.TryParse`。失败、`SignalName` 为空、或 `sourceId == ""`（例如 `0x182.Foo.`）→ per-key `error`。
2. **解析报文/信号**：`SignalKeyResolver.TryResolve(dbc, keyRef, ...)`，`message_names[i]` 用于标准/扩展同数值消歧。失败（not found / ambiguous）→ per-key `error`。
3. **解析 source**：
   - key 带 `.SourceId`：必须是 `_context.LoadedSourceIds` 中的一项；否则 per-key `error:"unknown source 'x' (loaded: a, b, c)"`。
   - key 不带后缀：
     - 已加载 0 个 source → 顶层 `{"error":"no trace loaded"}`（在逐 key 前提前返回）。
     - 恰好 1 个 source → 使用它（隐式，不要求后缀）。
     - 多于 1 个 source → per-key `error:"multiple sources loaded; append .<source_id> (loaded: a, b, c)"`。
4. **取帧**：`frames = _context.GetFrames(sourceId)`（MCP 上下文中已含 J1939 重组虚拟帧）。`frames.Count == 0` → 信号级 `error:"no frames for this signal"`，样本全部 `reason:"no_frames_for_signal"`，跳到下一个 key。
5. **过滤**：`matched = frames.Where(f => MatchesSignalFrame(f, msg.Id)).ToList()`。`matched.Count == 0` → 信号级 `error:"no frames for this signal"`，样本全部 `reason:"no_frames_for_signal"`，跳到下一个 key。
   - **必须构造新列表**；不得对 `GetFrames` 返回的列表做任何原地操作（`Sort` / 索引赋值）。
   - `MatchesSignalFrame` 谓词从 `GetSignalOverviewTool.DecodeSignalFrames` 抽出共用：
     ```csharp
     internal static bool MatchesSignalFrame(ReplayFrame f, uint messageId)
     {
         var isExtended = (messageId & 0x80000000u) != 0;
         return (f.Id & 0x7FFFFFFFu) == (messageId & 0x7FFFFFFFu)
             && f.IsExtended == isExtended;
     }
     ```
6. **通道处理**：
   - `channels[i]` 有值 → `matched = matched.Where(f => f.Channel == pin).ToList()`；为空 → 信号级 `error:"no frames for this signal on channel N"`，样本全部 `reason:"no_frames_for_signal"`。
   - `channels[i]` 为 null/未给 → 若 `matched.Select(f => f.Channel).Distinct().Count() > 1`，信号级 `error:"ambiguous channels: 0, 1; pass channels to pin one"`，样本全部 `reason:"channel_ambiguous"`。
   - 单通道时正常采样，不要求显式给 channel。
7. **信号定义防护**：`sig.Length == 0` 或 `sig.Length > 64` → 信号级 `error:"invalid signal definition (length N)"`，样本全部 `reason:"invalid_signal_definition"`（避免 `SignalDecoder` 抛异常炸掉整批）。
8. **排序**：`sorted = matched.OrderBy(f => f.Timestamp).ToList()`（LINQ `OrderBy` 稳定）。不假设输入有序；不原地排序。
9. **逐 timestamp**（按请求顺序）：在 `sorted` 上二分查找最后一个 `Timestamp <= t` 的帧。
   - 无命中 → `{t, v:null, frame_t:null, age:null, reason:"before_first_frame"}`。
   - 同刻多帧：稳定排序后取**最后一条**（composed 顺序是原始帧在前、虚拟帧在后，因此同刻虚拟帧优先）。
10. **解码**：
    - 有效载荷长度 `eff = Math.Min(frame.Data.Length, frame.Dlc)`（经典 BLF 的 `Data` 恒 8 字节，`Dlc` 才是有效长度；ASC 两者一致；FD 两者一致；J1939 虚拟帧 `Dlc = min(payload.Length, 0xFF)`）。
    - 信号所需字节数 `required = (sig.StartBit + sig.Length - 1) / 8 + 1`（小端/大端在 `SignalDecoder` 中都按 `StartBit + i` 计算绝对位，公式相同）。
    - `eff < required` → `{t, v:null, frame_t, age, reason:"payload_too_short"}`。**不回退到更早的完整帧**（那会把"最新帧损坏"伪装成旧值）。
    - `v = SignalDecoder.Decode(frame.Data.AsSpan(0, eff), sig)`；`!double.IsFinite(v)` → `{t, v:null, frame_t, age, reason:"non_finite_value"}`（防止 `JsonNode` 序列化 NaN/Inf 抛异常）。
    - 成功后：`v` 四舍五入 4 位；`frame_t` 四舍五入 6 位；`age = Math.Round(t - frame.Timestamp, 4)`；`t` 原样回显。
    - `enum_label = SignalDecoder.TryDecodeEnumText(sig, v, dbc)`，命中才输出该字段。
11. **取消**：每个 key 开始前调用 `ct.ThrowIfCancellationRequested()`；`ChatToolBase` 已把取消映射为 `{"error":"cancelled","hint":...}`，本工具不单独改契约。

**性能预期**：每 key 一次 O(F) 过滤 + 对匹配帧 O(K log K) 稳定排序 + 每个 timestamp O(log K) 二分；只解码 ≤8×50 个命中帧。与 `get_signal_overview`（每信号全量解码）同量级或更轻。无缓存。

### 4.5 响应

```json
{
  "signals": [
    {
      "key": "0x182.BatteryVoltage.src1",
      "source_id": "src1",
      "unit": "V",
      "channel": 1,
      "samples": [
        { "t": 4.5, "v": 11.0, "frame_t": 4.0, "age": 0.5 },
        { "t": 10.0, "v": 12.0, "frame_t": 8.0, "age": 2.0, "enum_label": "On" },
        { "t": 100.0, "v": 12.0, "frame_t": 8.0, "age": 92.0 }
      ]
    },
    {
      "key": "0x999.Nope",
      "error": "signal not found"
    }
  ],
  "backend_info": {
    "source_count": 1,
    "composed_frame_count": 5
  }
}
```

规则：

- **解析失败**（键格式/报文/信号/source/多源无后缀）：信号对象只有 `{key, error}`，没有 `samples`。
- **解析成功但不可采样**（无帧/通道歧义/信号定义非法）：信号对象为 `{key, source_id, unit, channel, error, samples}`，`samples` 仍是完整 key × timestamps 矩阵，每项 `v:null` + 对应 `reason`；`channel` 为 pin 值或 `null`。
- **成功**：`{key, source_id, unit, channel, samples}`；`channel` 是实际命中的唯一通道（或 pin 值）。
- 每个成功样本字段固定为 `t/v/frame_t/age`，`enum_label` 仅在值表命中时出现。
- 不输出 `t_label` / `frame_t_label`：headless 的 `WallClockOrigin` 恒为 `null`，标签只是数字重复。
- `backend_info.source_count` = 本次调用中被至少一个 key 解析出的 distinct source 数（解析失败不计）。
- `backend_info.composed_frame_count` = 这些 source 当前 `GetFrames(sourceId).Count` 之和（含 J1939 虚拟帧）。

### 4.6 样本形状与原因码

| 场景 | 样本形状 |
|---|---|
| 正常 | `{t, v, frame_t, age, [enum_label]}` |
| `t` 早于该信号首帧 | `{t, v:null, frame_t:null, age:null, reason:"before_first_frame"}` |
| 命中帧 payload 不覆盖信号位跨度 | `{t, v:null, frame_t, age, reason:"payload_too_short"}` |
| 解码结果非有限 | `{t, v:null, frame_t, age, reason:"non_finite_value"}` |
| 信号在该 source（及通道）无帧 | `{t, v:null, frame_t:null, age:null, reason:"no_frames_for_signal"}` |
| 同 source 多通道同 ID 且未 pin | `{t, v:null, frame_t:null, age:null, reason:"channel_ambiguous"}` |
| 信号长度 0 或 >64 | `{t, v:null, frame_t:null, age:null, reason:"invalid_signal_definition"}` |

## 5. 设计决策

### 5.1 last-at-or-before，而不是 nearest

用户已拍板：`t` 时刻的值 = 不晚于 `t` 的最后一帧。理由：CAN 信号是 sample-and-hold，"此刻总线上的值"就是最近一次收到的值；nearest 可能返回 `t` 之后才到达的"未来值"，会污染两个信号的相关性分析。

桌面绿线锚点用的是 nearest（`GreenLineAnchorFlow.BinarySearchNearestFrame`），因此**同一时刻的桌面锚点值与 MCP 采样值可能不同**。这是有意的：v2 替代的是 watch-list 工作流，不是像素级复刻桌面锚点。工具描述与 `docs/mcp-usage.md` 必须写明。

### 5.2 多 source：显式 `.SourceId`

用户已拍板：加载多个 source 时，key 不带 `.SourceId` → 该 key 报错并列出可用 source。理由：把不同录制的时间轴混在一起取"最后一帧"会静默产生错误值。

- 单 source：后缀可省（不产生歧义）。
- 空后缀（`0x182.Foo.`）不是"省略"，是非法键。
- 未知后缀不回退到唯一 source。
- 带 master 的 key 没有特殊优先级；source 只按后缀/唯一性解析。

### 5.3 多 channel：可选 `channels` + 歧义报错

同一个 source 内，同一 ID 可能出现在多个通道（网关型日志）。`DecodeSignalFrames` 只比较 ID + 扩展位，不区分通道；直接采样会取到另一条总线的值。

- 不给 `channels` 且命中帧跨多个通道 → 该 key 报错，列出实际通道。**不静默混采**。
- 给了 `channels[i]` → 只在该通道取帧；该通道无帧 → 明确报错。
- 单通道时不要求显式给（避免噪音）。

**对评审建议的偏差**：架构评审建议"只报错、不加 channel 参数"。本设计加了可选 `channels`，理由：只报错没有恢复路径（key 格式不带 channel），agent 只能退回 `search_signal_trace`——而该工具静默聚合全部通道，等于把 agent 推向更坏的结果。NM 面板已有显式通道选择的先例。`channels` 是平行数组，不改变键格式，也不引入状态。

### 5.4 payload 覆盖与非有限值

`SignalDecoder` 对缺字节静默补 0（其文档明确说明）。若直接解码短帧，会返回看似合法的假值。因此：

- 用 `min(Data.Length, Dlc)` 作为有效载荷（经典 BLF 的 `Data` 固定 8 字节，`Dlc` 才是有效长度）。
- 信号位跨度不覆盖时返回 `payload_too_short`，保留 `frame_t/age`（帧存在，但读不出该信号）。
- 非有限解码结果（IEEE NaN/Inf、DBC factor/offset 异常）返回 `non_finite_value`，避免 `JsonNode` 序列化抛异常把整次调用变成顶层错误。
- `sig.Length == 0` 或 `> 64` 在工具层拦截为信号级错误，避免 `SignalDecoder` 抛 `ArgumentOutOfRangeException`。

### 5.5 帧序与 tie-break

composed 列表不保证全局升序（`raw.Concat(virtual)`；无虚拟帧时也可能因文件本身乱序）。因此：

- 过滤后**构造新列表**再 `OrderBy(Timestamp)` 稳定排序；禁止对 `GetFrames` 返回列表原地排序（无虚拟帧时它就是 store 的共享列表，原地排序会污染后续所有工具与缓存）。
- 同刻多帧：稳定排序后取最后一条。composed 顺序是原始帧在前、虚拟帧在后，稳定排序保持该顺序，因此同刻虚拟帧优先（与 `J1939VirtualFrameMerger.Merge` 的"同刻原始帧在前"规则一致）。

### 5.6 共享谓词，只解码命中帧

`DecodeSignalFrames` 返回 `(T,V)` 且按输入顺序、全量解码；采样需要帧对象（channel、Dlc、payload、时间戳）且只需命中帧。因此把匹配谓词抽成 `GetSignalOverviewTool.MatchesSignalFrame`，两处共用；采样先过滤/排序/二分，再只解码命中的 ≤400 帧。

### 5.7 无状态、无缓存

工具不保存 pin/alias/分组；每次调用只读会话状态。不新增缓存，避免 `remove_trace`/`load_trace`/J1939 重组失效的连锁问题。

### 5.8 MCP-only 注册

只在 `src/PeakCan.Host.Mcp/ToolCatalog.cs` 的 analysis 数组注册；桌面 `AiConversationViewModel.BuildChatTools` 不动（桌面已有 watch list + 锚点）。桌面 22 工具回归测试保持不变——本 spec 不重构桌面注册列表（生产列表是私有实例方法，为一条断言把它抽成工厂属于过度改动；MCP-only 由显式注册与代码评审保证）。

### 5.9 评审裁定记录（2026-12-08）

| 评审项 | 严重度 | 裁定 |
|---|---|---|
| F1 多通道同 ID 静默混采 | Critical | 采纳，扩展为可选 `channels` + 歧义报错（§5.3 偏差说明） |
| F2 短 payload 假值 / 非有限值 | Critical | 采纳（§5.4） |
| F3 原地排序污染共享列表 | Critical | 采纳（§5.5 + store 帧序不变测试） |
| F4 schema 上限运行时强制 | Important | 采纳（§4.3） |
| F5 空/未知 source 后缀 | Important | 采纳（§4.4 步骤 3） |
| F6 同刻 tie-break | Important | 采纳（§5.5，虚拟帧优先） |
| F7 复用 `DecodeSignalFrames` 不妥 | Important | 采纳（§5.6） |
| F8 instructions 例外句 | Important | 采纳（§7） |
| F9 桌面 nearest 差异 | Important | 采纳：文档显式说明（§5.1） |
| F10 输出命名/形状 | Minor | 部分采纳：`enum_label`、满矩阵、null 字段固定；`backend_info` 用 `composed_frame_count`（帧含虚拟帧，叫 raw 不准确） |
| F11 测试改动点 | Minor | 采纳；桌面"不含新工具"不做运行时断言（§5.8 说明） |

## 6. 实现落点

- 新增 `src/PeakCan.Host.Analysis/ChatTools/SampleSignalsAtTool.cs`。
- 修改 `src/PeakCan.Host.Analysis/ChatTools/GetSignalOverviewTool.cs`：抽出 `internal static bool MatchesSignalFrame(ReplayFrame, uint)` 并在 `DecodeSignalFrames` 中使用；行为不变。
- 修改 `src/PeakCan.Host.Mcp/ToolCatalog.cs`：注册新工具；`load_trace` / `list_loaded_sources` 的描述把"聚合所有 source"改成带例外的措辞。
- 修改 `src/PeakCan.Host.Mcp/Instructions.cs`：新增 `sample_signals_at` 的多源/多通道规则，并明确"其他非 NM 工具仍然聚合"。
- 修改 `docs/mcp-usage.md`：工具数 18 → 19、调用顺序示例、多 trace 语义例外、`sample_signals_at` 语义与原因码、与桌面锚点 nearest 的差异。
- 测试：
  - 新增 `tests/PeakCan.Host.App.Tests/Services/ChatTools/SampleSignalsAtToolTests.cs`；
  - 修改 `tests/PeakCan.Host.App.Tests/Services/ChatTools/FakeChatToolContext.cs`：新增可选 `FramesBySource`（`Dictionary<string, List<ReplayFrame>>`），配置时 `GetFrames` 按 source 返回，未配置时回退现有 `Frames`；现有测试零改动；
  - 修改 `tests/PeakCan.Host.Mcp.Tests/ToolCatalogTests.cs`：18 → 19，加精确工具名集合；
  - 修改 `tests/PeakCan.Host.Mcp.Tests/E2E/StdioEndToEndTests.cs`：两处 18 → 19；
  - 修改 `tests/PeakCan.Host.Mcp.Tests/Tools/ToolFieldContractTests.cs`：加一条真实 fixture 上的顶层字段契约；
  - `ChatToolsRegressionTests` 保持 22 不变。

## 7. 文档与 instructions

`Instructions.Text` 相关行改为（保持英文）：

```
4. Analysis tools: NM tools take source_id / channel; sample_signals_at takes one source per key; other non-NM tools aggregate all sources.
...
- Non-NM analysis tools aggregate every loaded source and channel, except sample_signals_at: with multiple sources each key must carry a .<source_id> suffix, and a multi-channel source needs channels to pin one.
```

`ToolCatalog` 的 `load_trace` / `list_loaded_sources` 描述同步加 "except sample_signals_at"。

`docs/mcp-usage.md` 新增小节：

- `sample_signals_at` 输入/输出示例；
- last-at-or-before vs 桌面 nearest 的差异；
- 原因码表；
- 多源/多通道规则；
- 与 `search_signal_trace`（窗口曲线）、`get_signal_overview`（全 trace 统计）的分工。

## 8. 测试计划

### 8.1 `SampleSignalsAtToolTests`（合成帧，App.Tests）

复用 `ChatToolTestDbc.BuildBmsStatusDbc()`（`0x182.BatteryVoltage` 等）与 `FakeChatToolContext.Frames`：

1. `Samples_Use_LastFrameAtOrBefore`：帧 0/2/4/6/8；timestamps `[1,4,5,9]` → 依次 10@0、12@4、12@4(age 1)、10@8(age 1)。
2. `Timestamp_ExactlyOnFrame_UsesThatFrame`：`t=4` → 12、`frame_t=4`。
3. `BeforeFirstFrame_ReturnsNullReason`：`t=-1` 或首帧前 → `v:null, reason:"before_first_frame"`，`frame_t/age:null`。
4. `AfterLastFrame_ReportsUncappedAge`：`t=100` → 末帧值，`age=92`。
5. `DuplicateAndUnsortedTimestamps_EchoInRequestOrder`：`[9,1,4,4]` 输出顺序与输入一致，重复项都在。
6. `MultipleSources_WithoutSuffix_PerKeyError_ListsSources`：`FramesBySource` 两源，key 无后缀 → `error` 含两个 source_id。
7. `ExplicitSuffix_SamplesOnlyThatSource`：两源同 ID 不同值，`.src2` 只取 src2。
8. `UnknownSuffix_Errors`、`EmptySuffix_InvalidKey`。
9. `AmbiguousStandardExtended_RequiresMessageName`：`BuildDualFormatDbc()`，`0x100.Foo` → 歧义错误；带 `message_names:["ExtMsg"]` → 成功。
10. `AmbiguousChannels_WithoutPin_Errors`：同 source 同 ID 两通道 → 信号级错误，样本 `reason:"channel_ambiguous"`。
11. `ChannelPin_FiltersFrames`：`channels:[1]` → 只取通道 1 的值；`channels:[9]` → `no_frames_for_signal` 错误。
12. `ShortPayload_ReturnsPayloadTooShort_NotZero`：`Data.Length=2, Dlc=2`，信号在 byte 4 → `payload_too_short`，不返回 0。
13. `NonFiniteDecode_ReturnsNonFiniteValue`：IEEE Float NaN 位型或 factor=NaN → `non_finite_value`。
14. `NoFramesForSignal_StillReturnsFullMatrix`：DBC 有信号、source 无该 ID 帧 → 信号级 error + 全矩阵 `no_frames_for_signal`。
15. `SignalLengthAbove64_ReturnsInvalidSignalDefinition`：程序化 DBC，长度 65 → `invalid_signal_definition`，不抛异常。
16. `ParameterValidation`（Theory）：0/9 个 key；0/51 个 timestamp；NaN/Inf/字符串 timestamp；`message_names` 超长；`channels` 超长/越界 → 顶层参数错误。
17. `StoreFrameOrder_Unchanged`：给假 context 一个乱序帧列表，调用前后列表逐项相同（钉住"不得原地排序"）。
18. `PreCancelledToken_ReturnsCancelled`：预取消 token → `{"error":"cancelled",...}`。
19. `NoDbc_NoTrace_Errors`。
20. `ValueTable_ReturnsEnumLabel`：程序化 DBC + `ValueTable`（`ValueTable("BmsState", {1:"On"})`）→ 命中时输出 `enum_label`。
21. `J1939VirtualFrame_IsSampled`：复用 `HeadlessChatToolContextTests` 的 BAM/TP.DT 构造，经真实 `HeadlessChatToolContext`（`SessionFrameComposer`）采样重组 PGN；程序化 DBC 的 `Message.Id` 按 DBC 惯例带 IDE 位（`0x80000000 | J1939Id.Compose(6, 0x00FEF1, 0x01)`），断言取到虚拟帧 payload 解码值。

### 8.2 注册 / 契约 / E2E

- `ToolCatalogTests`：19 个工具、无重名；精确名称集合包含 `sample_signals_at`；每个 inputSchema 可解析。
- `Instructions` 断言：包含例外句（"except sample_signals_at" 或等价措辞）。
- `StdioEndToEndTests`：`tools/list` 19；初始化后调用 `sample_signals_at`（真实 fixture + `search_signals` 发现的 key）返回 `signals`/`backend_info`；stdout 无污染。
- `ToolFieldContractTests`：真实 `Logging.asc` + `pure_electric_v4.6.dbc` 上断言顶层 `signals`、`backend_info`、样本字段集合。
- 架构测试不变（Analysis/Mcp 不引 WPF/Infrastructure）。
- 真实 fixture 的 enum 命中若不存在，新增最小测试 DBC，不手写 enum 成功预期。

### 8.3 反向验证（实现完成后逐条做）

| 临时改动 | 应变红的测试 |
|---|---|
| 二分条件从 `<= t` 改为 `< t` | #2 精确帧 |
| 改为 nearest | #1/#2 |
| 删除 payload 覆盖检查 | #12 |
| 删除非有限值检查 | #13 |
| 删除通道歧义检查 | #10 |
| 删除多 source 后缀检查 | #6 |
| 对 `GetFrames` 返回列表原地排序 | #17 |
| 同刻改为"第一条"或反转 composed 顺序 | 同刻虚拟帧优先用例（#21 或新增 #11.5） |
| 删除运行时数量校验 | #16 |

## 9. 验收标准

1. `tools/list` 返回 19 个工具，`sample_signals_at` 的 schema 可解析；工具名集合与预期一致。
2. 上述语义逐条有测试：last-at-or-before、批量顺序、source 规则、channel 规则、payload/非有限、tie-break、无帧矩阵、参数校验、store 帧序不变、取消。
3. J1939 虚拟帧经真实 headless 上下文可被采样。
4. 反向验证：§8.3 每个变异都让对应测试转红。
5. 桌面零改动：`AiConversationViewModel.cs`、`ChatToolsRegressionTests.cs` 不在 diff 中；桌面 22 工具测试仍绿。
6. `Instructions.Text` 与 `docs/mcp-usage.md` 同步；instructions 断言通过。
7. `PeakCan.Host.Mcp.Tests` 全绿；定向 App.Tests（`SampleSignalsAtToolTests`）全绿；NetArchTest 仍绿。
8. 多源/多通道歧义的响应包含可执行的恢复提示（可用的 source_id / channel 列表）。
9. 输出预算：最大 8×50 样本，无 `events` 数组，不触发 `McpToolAdapter` 截断；`enum_label` 仅在命中时出现。

## 10. 不在本 spec

- 桌面端使用该工具（桌面已有 watch list + 锚点）。
- 按时间戳数组与信号键做笛卡尔积之外的聚合（统计、差分、相关性）——agent 可自行在结果上计算。
- 插值、nearest 模式、相对锚点时间。
- 通道自动选择 / 按 NM 报文推断通道。
- 采样结果缓存、会话级 pin 状态。
- 对 `search_signal_trace` 的多通道聚合语义做改造（v1 行为保持不变，属于另一个立项）。
