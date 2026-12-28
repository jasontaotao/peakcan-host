# PeakCan Host MCP 服务（第一版：trace 分析）

> **状态：已实施（`f418fbcf feat(mcp): add headless stdio MCP server with 18 tools` 及 `c28c139f` 打包分发，2026-12-08 合入 `ac655378`）。** 设计第三版（2026-12-07，两轮独立架构评审后）。技术验证见 §7；评审处理见 §13。2026-12-28 按 main 核对回填。
> 目标客户端：Claude Code（MCP stdio 客户端）。

## 1. 背景与目标

peakcan-host 已经有一套完整的 AI 分析能力：22 个聊天工具 + `IChatToolContext`（`src/PeakCan.Host.App/Services/ChatTools/`），以及 `AiConversationViewModel` 的多轮工具循环。但这些能力只能从桌面程序的 AI 视图里使用。

本 spec 把**分析工具层单独拎出来**，做成一个常驻的 headless MCP 服务：

- 外部 agent（Claude Code）加载 ASC/BLF + DBC 后，做信号、时序、异常、NM 分析。
- 不需要打开桌面版，不需要界面在运行。
- 桌面版和 MCP **共用同一套分析工具实现**（拆公共库，不是复制）。

### 1.1 为什么不做「整句入口」

- MCP sampling（让客户端出模型）在 Claude Code 不可用：官方 issue [#1785](https://github.com/anthropics/claude-code/issues/1785) 自 2025-06 起仍 open；客户端能力矩阵把 Claude Code 的 sampling 标为 `ignored`。
- 若由 peakcan 自己出模型，一次问答会叠加两层 LLM（外部 agent 一轮 + 内部工具循环多轮），成本翻倍。
- 对 Claude Code 这类强客户端，**工具暴露后它自己就是「整句入口」**：用户照样用自然语言提问，agent 自己编排工具。

因此第一版**不做**整句入口；将来若需要给脚本/弱客户端用，再单独立项。

## 2. 范围与非目标

### 2.1 范围

- 新增 `PeakCan.Host.Mcp`（stdio MCP server）。
- 新增 `PeakCan.Host.Analysis` 公共类库，承载 13 个分析工具与无 UI 依赖的服务。
- 新增 5 个会话管理工具（§5.2）。
- MCP 暴露 **18 个工具** = 13 个分析工具 + 5 个会话工具。
- 工具调用**串行化**（§6.1）。
- `initialize` 返回 server instructions；`load_trace` 返回 DBC 匹配覆盖率（§5.4）。
- headless 下实现 J1939 多帧重组（§6.6）。

### 2.2 非目标

- **不做** `ask_peakcan_ai` / 整句入口 / MCP sampling。
- **不做** HIL 工具、硬件收发、ECU 模拟（后续版本）。
- **不做** UI 遥控（不桥接运行中的桌面会话）。
- **不做** HTTP/SSE 传输；只支持 stdio。
- **不暴露** watch list / 分组 / 别名 / `seek_to` / `get_anchor_info`（§5.3 说明理由）。
- **不迁** `TraceSessionService`、`TraceSessionRegistry`、`TraceSource`、调色板、`.tmtrace` 持久化——它们依赖 App/Infrastructure/ScottPlot，留在桌面端。
- **不改** 桌面版 UI、XAML、ViewModel 行为。
- **不改** 分析工具的参数 schema 与错误信封；工具描述允许在 MCP 适配层按 headless 场景覆盖（§6.2）。
- **不新增** 对 ASC/BLF 格式或 DBC 解析的支持范围。

## 3. 现状（回源码核实）

- 22 个工具在 `src/PeakCan.Host.App/Services/ChatTools/`，全部继承 `ChatToolBase`，依赖 `IChatToolContext`。
- 工具契约类型 `IChatTool` / `ChatToolDefinition` 来自 hil-core 包（`PeakCan.HIL.Core.Analysis.Chat`），跨层可复用。
- `TraceChatToolContext`（337 行）是**桌面实现**，含 8 处 `RunOnUi()`、2 处 `CollectionViewSource`、实现 `ITraceViewHostAccessor` → 不能迁入 `net10.0` 类库。
- `TraceSessionRegistry` 引用 `PeakCan.Host.Infrastructure.Channel.SecOc.SecOcVerdictTable`；Infrastructure 是 `net10.0-windows` → 不能迁入 `net10.0`。
- `TraceSource` 使用 `ScottPlot.Color` / `LineStyle`；`TraceSessionService` 第 141/218/351 行使用 ScottPlot `Color` → 都不能当作纯模型迁走。
- `DbcService.LoadAsync` 是 `Task`（无返回值），失败时发 `LoadFailed` 事件并 `return`，`Current` 保持旧值。
- `NmAnalysisService` 依赖 `ITraceSessionRegistry` + `ITraceSessionService` + `DbcService`；未传 `source_id` 时取 `session.MasterSourceId`，为空直接抛「没有已加载的 trace source」。
- 桌面版由 `SourceFlow.OnRegistrySourcesChanged` 把 master 设为第一个源；`TraceSessionRegistry.LoadAsync` 自己不设 master。
- `J1939ReassemblyService` + `J1939VirtualFrameMerger`（`App/Services/J1939/`）只依赖 hil-core / Core，无 UI 依赖。
- 13 个分析工具实际只使用 `IChatToolContext` 的 8 个成员：`CurrentDbc`、`WatchedSignals`（仅 `search_signals` 用于标注）、`GetFrames`、`GetTraceInfo`、`GetDbcInfo`、`GetNmSnapshotAsync`、`AnchorTimestampSeconds`、`BlueAnchorTimestampSeconds`。
- App csproj 以 `Content` 把 `../../profiles/**/*.nmstd.yaml` 复制到输出目录；MCP 工程不会继承。
- `ITraceSessionRegistry` 硬上限 10 个源；`DbcService` 只有单个 `Current` 槽位。
- 仓库含 `NetArchTest.Rules` 架构测试。
- 版本单一来源：`src/Directory.Build.props`。

## 4. 架构

```
Claude Code
    │  stdio (MCP JSON-RPC, newline-delimited)
    ▼
PeakCan.Host.Mcp (Exe, net10.0)
    ├── ServerInstructions
    ├── McpToolAdapter：IChatTool → McpServerTool（含描述覆盖、isError 判定）
    ├── SessionTools：load_trace / remove_trace / load_dbc / reset_session / list_loaded_sources
    ├── HeadlessTraceStore：多源 store（约 150 行，基于 Core.Replay.TraceViewerService）
    ├── HeadlessChatToolContext : IChatToolContext
    └── SerialGate：SemaphoreSlim(1,1)
    │  项目引用
    ▼
PeakCan.Host.Analysis (类库, net10.0, 无 UI)
    ├── ChatTools/（13 个分析工具 + ChatToolBase + IChatToolContext + DTO）
    ├── WatchedSignalRow / WatchedSignalGroup（接口需要；剥掉 Converters 引用）
    ├── DbcService
    ├── NmAnalysisService（依赖收窄为 ISessionSources，见 §6.7）
    └── J1939ReassemblyService / J1939VirtualFrameMerger
    │  项目引用
    ▼
PeakCan.Host.Core / hil-core

桌面 App (WinExe, net10.0-windows)
    ├── 引用 Analysis
    ├── 其余 9 个工具（watch/group/alias）保留
    ├── TraceChatToolContext（桌面实现）
    ├── TraceSessionRegistry / TraceSessionService / TraceSource（持久化、调色板、SecOc）
    └── 实现 ISessionSources 的适配器
```

### 4.1 目标框架

- `PeakCan.Host.Analysis`：`net10.0`（不引用 Infrastructure、WPF、PCAN SDK、ScottPlot）。
- `PeakCan.Host.Mcp`：`net10.0`。
- 桌面 App 保持 `net10.0-windows`。

## 5. 工具清单

### 5.1 MCP 暴露的 13 个分析工具

`search_signals`、`get_signal_overview`、`anomaly_scan`、`get_dbc_signal`、`get_dbc_message`、`find_related_signals`、`search_signal_trace`、`analyze_timing_sequence`、`get_trace_info`、`get_dbc_info`、`get_nm_profile`、`get_nm_overview`、`get_nm_events`。

名称、参数 schema、错误信封取现有 `ChatToolDefinition`。

### 5.2 新增 5 个会话管理工具

| 工具 | 参数 | 返回 |
|---|---|---|
| `load_trace` | `path` | `{ ok, source_id, display_name, frames, duration, channels, is_master, dbc_coverage, duplicate }` |
| `remove_trace` | `source_id` | `{ ok, removed, master_after }`；未知 id 返回 `ok:false` |
| `load_dbc` | `path` | `{ ok, messages, signals, replaced, old_path, previous_retained }` |
| `reset_session` | — | `{ ok, removed_sources, dbc_cleared }` |
| `list_loaded_sources` | — | `{ ok, cwd, traces[], dbc }` |

契约（全部写死，不留歧义）：

- **`load_trace`**
  - 首次加载自动设为 master；后续加载不改变 master。
  - 同一规范化绝对路径重复加载：返回已有 `source_id`，`duplicate=true`，不重复读盘。
  - 达到 10 源上限：返回结构化错误，提示先 `remove_trace` 或 `reset_session`。
  - 返回 `dbc_coverage`：DBC 已加载时给出 `{ matched_ids, total_ids_in_trace, unmatched_sample[] }`；未加载或 trace 无帧时为 `null`。
  - 返回的 `path` 是规范化后的绝对路径；错误信息带 `cwd`。
- **`remove_trace`**
  - 未知 id 返回 `{ ok:false, error:"unknown source_id" }`（不沿用 registry 的 no-op）。
  - 删除 master 时回退到剩余源中的第一个，并返回 `master_after`；无剩余源时为 `null`。
  - 使该源的 J1939 重组缓存失效。
- **`load_dbc`**
  - 必须检测加载失败：订阅 `DbcLoaded` / `LoadFailed`（或封装 `TryLoadAsync`），失败返回 `{ ok:false, error, hint }`。
  - 失败时旧 DBC 的行为写死：**保留旧文档**，返回 `previous_retained:true` 并附警告；不假装成功。
  - 成功且替换旧文档时 `replaced=true`，返回 `old_path`。
- **`reset_session`**
  - 清空 traces、DBC、NM 缓存、J1939 缓存；监视列表/分组在 headless 下不存在，无需处理。
- **`list_loaded_sources`**
  - 只列**当前会话已加载**的源与 DBC，不列磁盘文件；描述必须写明。
  - `traces[]` 元素：`{ source_id, path, display_name, frames, duration, channels, is_master }`。
  - `dbc`：`{ path, messages, signals }` 或 `null`。
  - 返回 `cwd`，便于 agent 解析相对路径问题。

### 5.3 为什么砍掉 9 个工具

`propose_to_watch_list`、`remove_from_watch_list`、`seek_to`、`get_anchor_info`、`create_group`、`add_to_group`、`remove_from_group`、`set_group_notes`、`set_signal_alias` 不暴露。

理由：

- watch list / 分组 / 别名在 headless 下**没有读回路径**（除 `get_anchor_info` 外没有任何工具消费它们），agent 按描述先写后读会拿到空或错误。
- `get_anchor_info` 依赖人工设置的锚点；headless 没有锚点来源。单为闭环补一个“无锚点”返回，只会让 `propose_to_watch_list` 变成“往一个没人看的清单里加名字”。
- `seek_to` 只移动播放游标，分析工具不消费游标；对 agent 没有价值。

这 9 个工具继续留在桌面 AI 视图，桌面行为不变。若将来需要 headless 定向分析，再以 `sample_signals_at(ts, keys)` 这类新原语立项，而不是复活 watch list。

### 5.4 server instructions 与诊断字段

`initialize` 响应的 `instructions` 字段（`McpServerOptions.ServerInstructions`，SDK 2.4.1 支持）返回固定文案：

```
PeakCan trace analysis server.

Usage order:
1. load_dbc(path)            — absolute path; replaces any previously loaded DBC
2. load_trace(path)          — absolute path; first trace becomes master
3. list_loaded_sources()     — confirm source_id, channels, DBC coverage
4. Analysis tools: pass source_id / channel explicitly when multiple exist.

Rules:
- Paths must be absolute; responses include the resolved path and cwd.
- Multi-channel traces require an explicit channel; analysis never mixes channels.
- Multiple sources: NM tools require an explicit source_id.
- Analysis tools aggregate all loaded sources; there is no per-source isolation.
- reset_session() clears everything.
```

诊断字段：

- `load_trace.dbc_coverage` 与 `get_trace_info.dbc_id_coverage`：DBC 报文 ID 与 trace 帧 ID 的交集比例；不匹配时 agent 能立刻看出 DBC 选错。
- `load_trace.channels` 与 `list_loaded_sources.traces[].channels`：多通道分析所需的通道清单在上下文压缩后仍可从会话工具恢复。

## 6. 关键设计决策

### 6.1 串行化：防交错，不保证顺序

`ModelContextProtocol` 2.4.1 默认**并发**派发同一批 `tools/call`；spike 中 `search_signals` 稳定跑在 `load_dbc` 之前（§7）。

- MCP 层用 `SemaphoreSlim(1,1)` 包裹所有工具调用，**只保证不交错**。
- 锁**不重排依赖**：如果 `search_signals` 先进入锁，它仍然先执行并返回「未加载 DBC」。这是明确契约，不是缺陷。
- `WaitAsync(ct)` 必须传入调用的 `CancellationToken`；工具内部所有后台分析（含 `GetNmSnapshotAsync` → `NmAnalyzer`）透传同一个 `ct`。
- 工具描述与 server instructions 明确写「先加载再分析」，依赖顺序由调用方负责，服务端不猜测。

### 6.2 适配层

新增 `McpToolAdapter`：

- 把 `IChatTool.Definition` 转成 `McpServerTool`；参数 schema 不变。
- **描述覆盖**：允许为 headless 场景替换 description / 通用 hint（例如去掉 "watch list / playback cursor / chart" 引用），参数 schema 与工具名不变。
- **isError 判定**：只有顶层 `error` 存在，或会话工具返回 `ok:false`，才置 `isError=true`。嵌套的逐项 `error`（`get_signal_overview` / `search_signal_trace` 的部分结果）保持成功。
- **输出预算**：对 `analyze_timing_sequence` 等可能很大的结果做截断（默认 200 条事件），附 `truncated` / `total_events`；不改变原工具 schema。

### 6.3 Headless 上下文

`HeadlessChatToolContext` 实现 `IChatToolContext`：

- `CurrentDbc` / `GetDbcInfo` → `DbcService`。
- `GetNmSnapshotAsync` → `NmAnalysisService`。
- `GetFrames` → `HeadlessTraceStore` 的帧 + J1939 虚拟帧（§6.6）。
- `GetTraceInfo` → 由薄 store 汇总（sources、duration、master、channels）。
- `WatchedSignals` → 空列表（watch 工具未暴露）。
- `AnchorTimestampSeconds` / `BlueAnchorTimestampSeconds` → `NaN`。
- 其余未使用成员（watch/group 写操作、`Seek`）抛 `NotSupportedException`，不做空实现。

`SearchSignalTraceTool` 的 `window_ref` 在 `green_anchor` / `blue_anchor` 模式下依赖锚点；headless 下必须返回明确错误：

```
{ "error": "headless 会话没有锚点", "hint": "window_ref 使用 absolute，或用 t_start/t_end" }
```

### 6.4 传输与日志

- stdio only；stdout 只允许 MCP 协议帧。
- 日志关闭或写 stderr；禁止任何 console sink 写 stdout（spike 已验证 `ClearProviders()` 后协议干净）。
- 客户端注册的 command 必须启动**已构建的** exe/dll，不得用 `dotnet run`（build 输出会污染 stdout 并破坏 MCP 帧）。
  <br>_后续变更：本 spec 原文写的是 `.mcp.json`，但该文件已改为不入库（每台机器自行注册绝对路径）。约束本身不变。_

### 6.5 生命周期与多 trace

- 单会话、多 trace；不做多客户端共享。
- 分析工具（`get_signal_overview`、`anomaly_scan`、`search_signal_trace`、`analyze_timing_sequence`）**聚合全部已加载源**；没有按源隔离的分析。这句必须写进 `load_trace` / `list_loaded_sources` 的描述与 server instructions。
- NM 工具多源时必须显式 `source_id`（沿用既有规范 §8.1）。
- 进程退出时释放全部 `TraceViewerService`。

### 6.6 J1939 多帧重组

- `J1939ReassemblyService` + `J1939VirtualFrameMerger` 迁入 Analysis（纯逻辑，无 UI）。
- `HeadlessChatToolContext.GetFrames` 在原始帧后并入 `ToVirtualFrames(Reassemble(raw))`，与桌面实现同一语义。
- 每个 source 的重组结果缓存，以 `sourceId + LoadVersion` 为键；`load_trace` / `remove_trace` / `reset_session` 时失效。
- `J1939GapNotice` 的桌面文案（「打开 TraceViewer 窗口后可重新查询」）在 headless 下不可执行；适配层必须替换为 headless 版本措辞，不得让 agent 按不存在的操作行动。

### 6.7 会话接口收窄（ISessionSources）

`NmAnalysisService` 迁入 Analysis 前，把它对 `ITraceSessionRegistry` + `ITraceSessionService` 的依赖收窄为 Analysis 内定义的窄接口：

```csharp
public interface ISessionSources
{
    string? MasterSourceId { get; }
    IReadOnlyList<string> SourceIds { get; }
    ITraceViewerService? GetService(string sourceId);
    IReadOnlyList<ReplayFrame> GetFrames(string sourceId);
}
```

- 桌面端：`TraceSessionRegistry` + `TraceSessionService` 通过一个约 30 行的适配器实现 `ISessionSources`，`NmAnalysisService` 的 DI 注册改用适配器。
- headless 端：`HeadlessTraceStore` 实现 `ISessionSources`。
- 这样 `NmAnalysisService` 不再依赖 App 的类型，同时不迁 Registry/TraceSource。

## 7. 技术验证结论（2026-12-07）

探针：`_spike/mcp-probe/`（临时，不提交）。用 `ModelContextProtocol` 2.4.1 + `PeakCan.Host.Core` + hil-core：

| 项 | 结果 |
|---|---|
| stdio 握手 | `initialize` 协商到 `2025-11-25`，`tools/list` 返回 4 个工具 |
| ASC 解析 | 100,000 帧，`channels=[1]` |
| DBC 解析 | 54 报文 / 434 信号 |
| 信号搜索 | `search_signals(pattern="Temp")` 命中 3 条，带报文名与 CAN ID |
| 串行调用 | 会话状态正确（load → search 命中） |
| 并发调用 | **乱序**：search 先于 load，返回「尚未加载 DBC」 |
| UI 依赖 | 探针未引用 App/WPF，编译运行通过 |

## 8. 迁移计划（2 批，每批桌面版测试必须绿）

### 批次 1：Analysis 公共库（分析工具 + 无 UI 服务）

新建 `src/PeakCan.Host.Analysis/`（`net10.0`，引用 Core），迁入：

- 13 个分析工具类（§5.1）+ `ChatToolBase` + `IChatToolContext`（完整接口，含未暴露成员）+ 被它们使用的 DTO/辅助类：`ChatToolDtos`、`NmToolDtos`、`NmToolOutput`、`NmEventPrivacy`、`NmPromptRules`、`J1939GapNotice`、`SignalKeyResolver`。
- `WatchedSignalRow` / `WatchedSignalGroup`（接口签名需要；剥掉对 `App.Composition.Converters` 的引用）。
- `DbcService`（含 partial 目录）。
- `NmAnalysisService`，并将依赖改为 `ISessionSources`（§6.7）。
- `J1939ReassemblyService` / `J1939VirtualFrameMerger`。

App 增加对 Analysis 的引用；删除已迁文件；新增 `TraceSessionRegistry` → `ISessionSources` 的适配器并改 DI。其余 9 个工具、`TraceChatToolContext`、`TraceSessionService`、Registry、TraceSource 留在 App。

验证：ChatTools、Trace、Nm、J1939 相关定向测试全绿；NetArchTest 规则同步更新。

### 批次 2：MCP 宿主

- 新建 `src/PeakCan.Host.Mcp/`（`net10.0`，引用 Analysis）。
- `HeadlessTraceStore`：多源 store（`ISessionSources` + 会话工具所需的 Load/Unload/List）。
- `HeadlessChatToolContext`、`McpToolAdapter`、`SerialGate`、5 个会话工具、`ServerInstructions`、DBC 匹配覆盖率。
- `PeakCan.Host.Mcp.csproj` 增加 `profiles/**/*.nmstd.yaml` 的 `Content` 复制（与 App 相同），否则 NM 企标 profile 静默失效。
- 客户端注册示例指向已构建的 exe/dll（给出 Debug 与 publish 两种路径）。
  <br>_后续变更：原为 `.mcp.json` 示例，现改为文档中的 `claude mcp add` / `~/.codex/config.toml` 注册示例。_
- 端到端测试：起进程 → `initialize` → `load_dbc` → `load_trace` → `list_loaded_sources` → `search_signals` → `analyze_timing_sequence` → `reset_session`。

不做：迁 `TraceSessionService` / Registry / TraceSource；改桌面 XAML/ViewModel。

## 9. 测试策略

- **搬迁不改变行为**：每批跑定向测试，断言与搬迁前一致。
- **MCP 端到端**：真实 stdio 进程 + JSON-RPC 客户端，覆盖 5 个会话工具与至少 3 个分析工具；断言 `tools/list` 返回 18 个工具、每个 `inputSchema` 可解析、无重名。
- **确定性并发测试**（替代“并发两者都成功”的时序断言）：
  - 先派发 `search_signals`（未加载 DBC），断言返回明确的 `no DBC loaded` 错误；
  - 再派发 `load_dbc` + `load_trace`，断言成功；
  - 最后重试 `search_signals`，断言命中。
- **会话往返**：`load → list → remove → reset`，断言 master 回退、缓存失效、状态清空。
- **DBC 失败**：加载不存在的 DBC，断言 `ok:false` 且 `previous_retained` 语义正确；加载不匹配的 DBC，断言 `dbc_coverage.matched_ids == 0`。
- **重复加载**：同一路径 `load_trace` 两次，断言 `duplicate:true` 且 `source_id` 不变。
- **J1939**：含 TP.CM/TP.DT 的 fixture 上 `search_signal_trace` 命中多帧信号；无 TP 帧的 trace 行为不变。
- **BLF 冒烟**：至少一个 BLF fixture 走通 `load_trace` + `search_signal_trace`。
- **stdout 纯净**：端到端测试断言 stdout 每一行都是合法 JSON-RPC 帧。
- **profiles 可见**：MCP 进程能解析 `AppContext.BaseDirectory/profiles` 下的 `.nmstd.yaml`。
- **反向验证**：移除串行锁，交错用例转红；移除 J1939 帧并入，J1939 用例转红。
- 架构测试：NetArchTest 对 `PeakCan.Host.Analysis` / `PeakCan.Host.Mcp` 断言不引用 `System.Windows` / `PresentationFramework` / `PeakCan.Host.Infrastructure`。

## 10. 风险

| 风险 | 说明 | 缓解 |
|---|---|---|
| 批次 1 迁移面 | `IChatToolContext` 引用 `WatchedSignalRow`，后者牵连 Converters/ViewModel 类型 | 先做依赖清单；剥 Converters；按编译错误逐个解耦 |
| NM 依赖收窄 | `ISessionSources` 改变 `NmAnalysisService` 的构造与 DI | 桌面适配器保持行为不变；NM 定向测试全绿 |
| 架构测试 | 新项目可能触发层次规则 | 批次 1 同步更新规则 |
| MCP SDK 版本 | `ModelContextProtocol` 仍处 pre-1.0 语义 | 固定 2.4.1；适配层隔离 |
| 输出体积 | `analyze_timing_sequence` 无截断 | 适配层统一预算（§6.2） |
| profiles | MCP 工程不继承 App 的 Content | 批次 2 显式复制并加测试 |

## 11. 验收标准（可自动验证）

1. `tools/list` 返回 18 个工具；每个 `inputSchema` 可解析为 JSON；无重名；`initialize.instructions` 非空。
2. 同一 fixture 下，`SearchSignalsTool` / `GetTraceInfoTool` / `GetNmOverviewTool` 在 `HeadlessChatToolContext` 与 `FakeChatToolContext`（或带假 host 的桌面上下文）上的 JSON 归一化后字段集合一致；差异字段在文档中显式列出。
3. 确定性并发测试通过：`search_signals` 在未加载 DBC 时返回明确错误；加载后重试成功。
4. `load_dbc` 失败返回 `ok:false`；成功替换返回 `replaced:true`。
5. 会话往返：`load → list → remove → reset` 后状态正确，master 回退正确。
6. 重复 `load_trace` 返回 `duplicate:true` 且 `source_id` 不变。
7. J1939 fixture 上多帧信号可被 `search_signal_trace` 命中；无 TP 帧的 trace 结果不变。
8. `search_signal_trace(window_ref="green_anchor")` 返回明确错误，不返回空成功。
9. 客户端注册指向已构建产物时，端到端进程测试通过；stdout 无日志污染。
   <br>_后续变更：原为 `.mcp.json`，该文件已不入库；验收语义不变。_
10. App.Tests 定向集合（ChatTools/、Trace/、Nm/、J1939/、Layout/）全绿；`*.xaml` 的 `git diff` 为空，`TraceViewerViewModel*.cs` 只允许命名空间与 DI 接线的机械改动（类型搬迁的必要后果）。
11. NetArchTest：Analysis/Mcp 不引用 `System.Windows`、`PresentationFramework`、`PeakCan.Host.Infrastructure`。

**v1 已知欠账**：§11.7 的 TP fixture 端到端未覆盖——仓库暂无 TP.CM/TP.DT fixture；重组与合帧由 `J1939ReassemblyServiceTests` 与 `HeadlessChatToolContextTests` 的真实 TP 消息单测覆盖。BLF 冒烟已由 `BlfSmokeTests` 关闭。

## 12. 后续（不在本 spec）

- v2：headless 定向分析原语 `sample_signals_at(ts, keys)`（替代 watch list 思路）。
- v1.1：为 MCP 场景重写 13 个工具的描述（去掉 UI 词汇）。
- HIL 套件工具（复用 `peakcan-hil` 引擎）。
- 硬件收发 / ECU 模拟工具。
- 整句入口（若出现脚本/弱客户端需求）。
- HTTP 传输 / 多客户端。

## 13. 评审记录（2026-12-07）

### 第一轮评审（10 条）

| # | 异议 | 处理 |
|---|---|---|
| 1 | `TraceChatToolContext` 含 WPF 依赖，不能随批次 1 迁走 | 采纳：上下文留 App |
| 2 | `seek_to` 在 headless 下并非能力缺失 | 采纳：后续从工具面移除（见第二轮） |
| 3 | `get_anchor_info` 报错与 `propose_to_watch_list` 描述矛盾 | 采纳：两者一并从 MCP 工具面移除 |
| 4 | 会话工具缺 `reset_session`、`load_dbc` 语义未定义 | 采纳（§5.2） |
| 5 | 验收第 2、5 条不可测 | 采纳：改写为 §11 |
| 6 | 三批迁移低估工作量 | 采纳：改为两批 |
| 7 | J1939 多帧在 headless 下静默零命中 | 采纳：第一期实现（§6.6） |
| 8 | 缺 server instructions 与 DBC 匹配诊断 | 采纳（§5.4） |
| 9 | 工具描述从 UI 视角写 | 采纳：适配层可覆盖描述（§6.2），v1.1 全面重写 |
| 10 | 串行门缺取消传递说明 | 采纳（§6.1） |

### 第二轮评审（补充的硬事实与修正）

| # | 结论 | 处理 |
|---|---|---|
| 1 | `TraceSessionRegistry` 依赖 `Infrastructure`（windows-only），不能迁 | 采纳：MCP 自写 `HeadlessTraceStore`（§4、§8） |
| 2 | `TraceSessionService` 的 ScottPlot `using` 不是死引用（用了 `Color`） | 采纳：不迁 |
| 3 | `TraceSource` 使用 ScottPlot 类型 | 采纳：不迁 |
| 4 | 锁不保证依赖顺序，「并发两者都成功」不可作为验收 | 采纳：改确定性测试（§6.1、§9） |
| 5 | `DbcService` 失败保留旧 `Current`，`load_dbc` 会假成功 | 采纳：必须检测事件（§5.2） |
| 6 | headless 未设置 master，NM 单源会抛 | 采纳：首个 `load_trace` 自动设 master（§5.2） |
| 7 | 9 个工具在 headless 无闭环 | 采纳：只暴露 18 个（§5.3） |
| 8 | MCP 工程不继承 profiles Content | 采纳（§8 批次 2、§9） |
| 9 | `isError` 判定需区分顶层与嵌套 error | 采纳（§6.2） |
| 10 | 客户端注册不能用 `dotnet run` | 采纳（§6.4）。原文写 `.mcp.json`，该文件后改为不入库 |
