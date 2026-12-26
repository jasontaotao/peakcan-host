# PeakCan MCP 服务器使用说明

`peakcan-mcp` 是一个 stdio 传输的 MCP 服务器，把 PeakCan 的 DBC / Trace 分析能力暴露给支持 MCP 的 agent 客户端（Claude Code 等）。本文覆盖构建、配置、验证与典型调用方式。

## 1. 构建

```bash
dotnet build src/PeakCan.Host.Mcp/PeakCan.Host.Mcp.csproj
```

产物：`src/PeakCan.Host.Mcp/bin/Debug/net10.0/peakcan-mcp.exe`（以及同目录的 `peakcan-mcp.dll`）。

- 目标框架 `net10.0`，不依赖 WPF / PCAN SDK。
- 企业标准 profile（`profiles/base/`、`profiles/oem/`）会随构建复制到输出目录的 `profiles/` 下。

## 2. 注册到客户端（每台机器各配一次）

**仓库不提供 MCP 配置文件**：exe 的绝对路径因机器而异，提交进仓库的配置必然对别人无效。每台机器自己注册一次，配置只存在本机。

### 2.0 从发布包安装（另一台电脑）

如果拿到的是 `PeakCan-Host-<版本>` 发布包，MCP 已经编译在 `mcp\` 子目录里，不需要再装 SDK：

1. 整个目录复制到目标机（**不能只拷 `mcp\peakcan-mcp.exe`**）。
2. 双击 `mcp\register-mcp.cmd`，它会用绝对路径执行
   `claude mcp add -s user peakcan -- "<...>\mcp\peakcan-mcp.exe"`。
3. 重启 Claude Code，执行 `/mcp` 检查。

发布包由 `scripts\publish-release.cmd` 生成；脚本在出包前会跑 MCP 测试，
并用 `PEAKCAN_MCP_E2E_EXE` 把 E2E / 分发冒烟测试指向打包后的 `mcp\`。

### 2.1 准备产物

推荐发布到固定目录（比 `bin/Debug` 稳定，重新 build 不会清掉）：

```bash
dotnet publish src/PeakCan.Host.Mcp/PeakCan.Host.Mcp.csproj -c Release -o artifacts/peakcan-mcp
```

产物为 `artifacts/peakcan-mcp/peakcan-mcp.exe`。

**只有 build 产物（`bin/Debug` / `bin/Release`）也可以**，但有两条限制：

1. **必须整个目录一起用，不能只拷 `peakcan-mcp.exe`。** exe 只是启动壳，真正的程序在同名 `peakcan-mcp.dll` 里，还依赖同目录约 40 个 dll 与 `peakcan-mcp.runtimeconfig.json`。只拷 exe 会报 `The application to execute does not exist: '...\peakcan-mcp.dll'`。
2. **该目录会被后续 `dotnet build` 覆盖。** 想长期使用或跨机器复制，用 publish 产物。

默认产物**不自带 .NET 运行时**，目标机器需已安装 .NET 10。若目标机器没有运行时，改用自包含发布：

```bash
dotnet publish src/PeakCan.Host.Mcp/PeakCan.Host.Mcp.csproj -c Release -r win-x64 --self-contained true -o artifacts/peakcan-mcp
```

体积会增至约 70–80 MB，但不再依赖目标机器的运行时。

### 2.2 Claude Code

```bash
claude mcp add -s user peakcan -- "D:\path\to\peakcan-mcp.exe"
```

`-s user` 把服务器注册到当前用户（所有项目可见）；漏掉 `-s` 时默认是
`local` 作用域，只在当前目录的 Claude Code 会话里生效。发布包里的
`mcp\register-mcp.cmd` 已封装同一命令。

配置写入本机 `~/.claude.json`，不进仓库。

### 2.3 Codex

编辑 `~/.codex/config.toml`：

```toml
[mcp_servers.peakcan]
command = "D:/path/to/peakcan-mcp.exe"
args = []
```

Codex 不做 `${VAR}` 展开，必须写绝对路径。

### 2.4 其他 MCP 客户端

任何支持 stdio 的客户端，把 command 设为该 exe 的绝对路径、args 留空即可。

要点：

- **不得使用 `dotnet run`**：`dotnet run` 会把 build 日志写到 stdout，污染 MCP 协议帧并直接破坏会话。
- 服务器只使用 stdio：stdout 只输出 MCP 协议帧，日志全部写 stderr。
- 注册或修改配置后需要重启客户端才会生效。

## 3. 用 `/mcp` 检查连接

在 Claude Code 中执行 `/mcp`：

- `peakcan` 应显示为 connected；
- 工具列表应有 20 个工具（15 个分析工具 + 5 个会话工具）；
- 若显示 failed，先确认注册时填的 exe 路径存在（`claude mcp get peakcan` 可查看），再手工运行一次该 exe 确认能启动（进程会等待 stdin，Ctrl+C 退出）。

`initialize` 响应里的 `instructions` 字段会返回推荐调用顺序，客户端通常会自动带给模型。

## 4. 典型调用顺序

服务端**不猜测依赖顺序**：串行门只保证工具调用不交错，不会把 `load_dbc` 排到 `search_signals` 前面。调用方必须按顺序：

```
load_dbc(path)
  → load_trace(path)
    → list_loaded_sources()
      → 分析工具（search_signals / get_signal_overview / anomaly_scan / ...）
```

说明：

1. `load_dbc`：加载或替换 DBC。失败返回 `ok:false`，旧 DBC 保留（`previous_retained:true`）。
2. `load_trace`：加载 ASC/BLF。首个 trace 自动成为 master；重复加载同一路径返回原 `source_id` 且 `duplicate:true`。
3. `list_loaded_sources`：确认 `source_id`、通道、master 与当前 DBC；上下文被压缩后可用它恢复会话状态。
4. 分析工具：`channel` / `source_id` 由 NM 工具（`get_nm_*`，多源/多通道时必须显式给出）与 `query_evidence`（`source_id`+`revision` 成对，`channel_handle` 可选，headless `revision` 恒为 0）使用。其余非 NM 分析工具聚合全部已加载源；其中信号类工具（`sample_signals_at`、`get_signal_overview`、`search_signal_trace`）不混合通道，可用可选 `channels` 平行数组钉住通道，未钉且匹配帧跨多通道时该 key 报 `ambiguous channels` 错误（`sample_signals_at` 详见第 5 条）。依赖 DBC 的分析工具在未加载 DBC 时返回明确的 `no DBC loaded` 错误，不是空结果；`get_trace_info` 不需要 DBC，`get_dbc_info` 在无 DBC 时返回零计数。
5. `sample_signals_at`：按绝对时间戳采样一组信号；先用 `search_signals` 找 key。需要时间窗曲线用 `search_signal_trace`，需要全 trace 统计用 `get_signal_overview`（分工见第 8 节）。

会话工具：`load_dbc`、`load_trace`、`remove_trace`、`reset_session`、`list_loaded_sources`。

## 5. 相对路径与 cwd

- 工具内部用 `Path.GetFullPath` 按**服务器进程的当前工作目录**解析相对路径；该 cwd 取决于客户端启动进程时的工作目录，不一定是仓库根目录。
- `load_trace` 失败时返回 `cwd` 与 `resolved_path`，便于定位；`load_dbc` 失败返回 `{ ok, error, hint, previous_retained }`，不含 cwd/resolved_path。
- `list_loaded_sources` 会返回 `cwd`。
- 建议 agent 一律使用绝对路径；相对路径只在确认 cwd 后使用。

## 6. 多 trace 聚合语义

- 单个会话可加载多个 trace（上限 10 个）；首个加载的是 master。
- 非 NM 分析工具（`get_signal_overview`、`anomaly_scan`、`search_signal_trace`、`analyze_timing_sequence`）聚合全部已加载源；帧匹配同时比较 CAN ID 与扩展位。
- 通道：`sample_signals_at`、`get_signal_overview`、`search_signal_trace` 均可用可选 `channels` 平行数组钉住通道；未钉且同 ID 匹配帧跨多通道时该 key 报 `ambiguous channels` 错误，不静默混采。`anomaly_scan` / `analyze_timing_sequence` 仍跨通道聚合。
- 例外：`sample_signals_at` 不按源聚合。多 source 时每个 key 必须带 `.SourceId`；单 source 可省略。
- 要针对某个具体信号，用 `signal_key`（携带 source/id 消歧）定位。
- NM 工具（`get_nm_*`）要求显式 `source_id` / `channel`（多源/多通道时）；`query_evidence` 另接受 `source_id`+`revision`（成对）与 `channel_handle`（headless `revision` 恒为 0）。NM 分析不混合通道。
- `remove_trace` 删除 master 时，master 回退到剩余源中的第一个；删除后该源的 J1939 重组缓存失效。
- `reset_session` 清空全部 trace、DBC 与分析缓存。
- `query_evidence` 提供摘要查询（`kind`、可选成对的 `source_id`+`revision`、通道、时间窗、`offset`/`max_results` 分页）；MCP 端仅产出 Frame 摘要（`revision` 恒为 0），其余 kind 返回空页。

## 7. DBC 覆盖率诊断

- `load_trace` 返回 `dbc_coverage`：`{ matched_ids, total_ids_in_trace, unmatched_sample[] }`，表示 DBC 报文 ID 与 trace 帧 ID 的交集。
- `get_trace_info` 提供会话级元数据（`dbc_loaded` / `dbc_path`、源列表、时长等），并附加 `dbc_id_coverage`（对象形状与 `load_trace.dbc_coverage` 相同）。
- 未加载 DBC 或 trace 无帧时 `dbc_coverage` / `dbc_id_coverage` 为 `null`。
- 若 `matched_ids` 为 0 或远小于 `total_ids_in_trace`，通常说明 DBC 与 trace 不匹配（选错文件或版本），`unmatched_sample` 列出前 10 个未匹配 ID。
- 扩展帧 ID 比较时会同时兼容带/不带 IDE 位的写法。

### MCP 与桌面端工具输出差异

`get_trace_info` 在 MCP 适配层被包装，以附加覆盖率；其余分析工具与桌面端共用同一实现（字段契约由测试覆盖）。

| 工具 / 字段 | headless（MCP） | 桌面端 |
|---|---|---|
| `get_trace_info.total_duration` | 所有已加载源时长的最大值 | master 源的时长 |
| `get_trace_info.wall_clock_origin` | 恒为 `null` | 取自 trace 的墙钟起点 |
| `get_trace_info.sources[].can_id_filter` | 恒为 `null` | trace 加载时的 ID 过滤配置 |
| `get_trace_info.current_timestamp` | 恒为 `0` | master 源的播放游标 |
| `get_trace_info.dbc_id_coverage` | MCP 包装层附加：`{ matched_ids, total_ids_in_trace, unmatched_sample[] }`；无 DBC 或 master 源无帧时为 `null`（键仍存在） | 不返回该字段 |
| `search_signals` / `get_nm_overview` | 与桌面端同一工具实现，顶层字段集合一致 | 同左 |
| `sample_signals_at` | 仅 MCP 暴露 | 桌面不注册（桌面用 watch list + 锚点） |

## 8. `sample_signals_at` 语义

- 取值为 last-at-or-before：不晚于 t 的最后一帧（保持语义），不插值、不取最近帧。
- 桌面绿线锚点使用 nearest，同一时刻的采样值可能与桌面锚点不同；这是有意差异。
- 每样本返回 `t / v / frame_t / age`；`age = t - frame_t`，用于判断信号是否过期；`enum_label` 仅在值表命中时出现。
- 信号解析失败时该 key 只返回 `{key, error}`；解析成功但不可采样时仍返回完整 key × timestamps 矩阵（每项 `v:null` + `reason`，信号项带 `error`）。
- `backend_info.source_count` / `composed_frame_count` 描述本次调用实际用到的 source 与 composed 帧数。
- **工具分工**：`sample_signals_at` = 若干绝对时刻的保持值；`search_signal_trace` = 时间窗内 LTTB 降采样曲线（连续形状）；`get_signal_overview` = 全 trace 统计（min/max、首末、跳变）。要"某几个时刻各信号是多少"用本工具；要看趋势/形状用 `search_signal_trace`；要先用统计定位异常区间用 `get_signal_overview`。

### 8.1 输入与请求示例

`signal_keys` 必填，1..8 个，格式 `0x<HEX_ID>.<SignalName>[.<SourceId>]`（如 `0x182.BatteryVoltage.src1`）；多 source 时每个 key 必须带 `.SourceId`，单 source 可省略。`timestamps` 必填，1..50 个秒值，任意顺序、可重复，响应按请求顺序原样回显。可选数组均与 `signal_keys` 平行、长度可更短、元素可为 `null`：`message_names[i]` 仅在标准帧/扩展帧同数值 ID 歧义时用于消歧；`channels[i]` 为 0..65535，用于钉住同一 source 内跨通道的同 ID 信号。先用 `search_signals` 发现 key。

```json
{
  "signal_keys": [
    "0x182.BatteryVoltage",
    "0x182.BmsState",
    "0x182.BmsStatus",
    "0x999.Nope"
  ],
  "message_names": [null, null, null, null],
  "channels": [1, 1, 9, null],
  "timestamps": [10.0, 4.5, 4.5]
}
```

### 8.2 响应示例

响应顶层为 `signals[]` 与 `backend_info`；下面同时展示成功项、不可采样项（带 `error`，`samples` 每项 `v:null` + `reason`）和解析失败项（只有 `key` / `error`）。

```json
{
  "signals": [
    {
      "key": "0x182.BatteryVoltage",
      "source_id": "src1",
      "unit": "V",
      "channel": 1,
      "samples": [
        { "t": 10.0, "v": 12.0, "frame_t": 8.0, "age": 2.0 },
        { "t": 4.5, "v": 11.0, "frame_t": 4.0, "age": 0.5 },
        { "t": 4.5, "v": 11.0, "frame_t": 4.0, "age": 0.5 }
      ]
    },
    {
      "key": "0x182.BmsState",
      "source_id": "src1",
      "unit": "",
      "channel": 1,
      "samples": [
        { "t": 10.0, "v": 0.0, "frame_t": 8.0, "age": 2.0 },
        { "t": 4.5, "v": 1.0, "frame_t": 4.0, "age": 0.5, "enum_label": "On" },
        { "t": 4.5, "v": 1.0, "frame_t": 4.0, "age": 0.5, "enum_label": "On" }
      ]
    },
    {
      "key": "0x182.BmsStatus",
      "source_id": "src1",
      "unit": "",
      "channel": 9,
      "error": "no frames for this signal on channel 9",
      "samples": [
        { "t": 10.0, "v": null, "frame_t": null, "age": null, "reason": "no_frames_for_signal" },
        { "t": 4.5, "v": null, "frame_t": null, "age": null, "reason": "no_frames_for_signal" },
        { "t": 4.5, "v": null, "frame_t": null, "age": null, "reason": "no_frames_for_signal" }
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

### 8.3 样本形状与原因码

| 场景 | 样本形状 |
|---|---|
| 正常 | `{t, v, frame_t, age, [enum_label]}` |
| `t` 早于该信号首帧 | `{t, v:null, frame_t:null, age:null, reason:"before_first_frame"}` |
| 命中帧有效载荷不覆盖信号位跨度 | `{t, v:null, frame_t, age, reason:"payload_too_short"}` |
| 解码结果非有限（NaN/Inf） | `{t, v:null, frame_t, age, reason:"non_finite_value"}` |
| 信号在该 source（及通道）无帧 | `{t, v:null, frame_t:null, age:null, reason:"no_frames_for_signal"}` |
| 同 source 多通道同 ID 且未 pin | `{t, v:null, frame_t:null, age:null, reason:"channel_ambiguous"}` |
| 信号长度 0 或 >64 | `{t, v:null, frame_t:null, age:null, reason:"invalid_signal_definition"}` |

## 9. 限制

- **工具面**：只暴露 20 个工具。不提供 watch list、分组、别名、`seek_to`、`get_anchor_info`（headless 下没有读回路径）。
- **无 HIL**：不提供 HIL 套件工具、脚本引擎或测试报告能力。
- **无硬件**：不提供 CAN 收发、ECU 模拟或在线标定；所有分析都基于已加载的离线 trace。
- **stdio only**：单会话、单客户端；不支持 HTTP 传输或多客户端共享。
- **输出预算**：所有工具结果统一截断——任意 `events` 数组超过 200 条只保留前 200 条（附 `truncated:true` / `total_events`），任意字符串超过 8192 字符会被截断并附 `…(truncated)`。
- **锚点**：headless 会话没有锚点，`search_signal_trace` 的 `window_ref` 必须使用 `absolute`（或 `t_start`/`t_end`）。
