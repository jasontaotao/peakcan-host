# PeakCan MCP 服务器使用说明

`peakcan-mcp` 是一个 stdio 传输的 MCP 服务器，把 PeakCan 的 DBC / Trace 分析能力暴露给支持 MCP 的 agent 客户端（Claude Code 等）。本文覆盖构建、配置、验证与典型调用方式。

## 1. 构建

```bash
dotnet build src/PeakCan.Host.Mcp/PeakCan.Host.Mcp.csproj
```

产物：`src/PeakCan.Host.Mcp/bin/Debug/net10.0/peakcan-mcp.exe`（以及同目录的 `peakcan-mcp.dll`）。

- 目标框架 `net10.0`，不依赖 WPF / PCAN SDK。
- 企业标准 profile（`profiles/base/`、`profiles/oem/`）会随构建复制到输出目录的 `profiles/` 下。

## 2. `.mcp.json` 配置

仓库根目录的 `.mcp.json` 是示例配置：

```json
{
  "mcpServers": {
    "peakcan": {
      "command": "${PEAKCAN_MCP_EXE}",
      "args": []
    }
  }
}
```

要点：

- `PEAKCAN_MCP_EXE` 必须指向**已构建的** `peakcan-mcp.exe`：Debug 产物位于 `src/PeakCan.Host.Mcp/bin/Debug/net10.0/peakcan-mcp.exe`，或使用下面的 publish 产物。Claude Code 会从**环境变量**展开 `${VAR}`；换机器或换仓库目录时只需改这个变量，变量未设置或路径不存在时服务器启动失败。
- **不得使用 `dotnet run`**：`dotnet run` 会把 build 日志写到 stdout，污染 MCP 协议帧并直接破坏会话。
- **发布版**：用发布产物指向变量，例如

  ```bash
  dotnet publish src/PeakCan.Host.Mcp/PeakCan.Host.Mcp.csproj -c Release -o artifacts/peakcan-mcp
  ```

  然后把 `PEAKCAN_MCP_EXE` 设为 `artifacts/peakcan-mcp/peakcan-mcp.exe`（绝对路径）。
- 服务器只使用 stdio：stdout 只输出 MCP 协议帧，日志全部写 stderr。
- 修改 `.mcp.json` 后需要重启客户端（或在 Claude Code 中重新加载项目）才会生效。

## 3. 用 `/mcp` 检查连接

在 Claude Code 中执行 `/mcp`：

- `peakcan` 应显示为 connected；
- 工具列表应有 18 个工具（13 个分析工具 + 5 个会话工具）；
- 若显示 failed，先确认 `PEAKCAN_MCP_EXE` 环境变量已设置且指向存在的 exe，再手工运行一次该 exe 确认能启动（进程会等待 stdin，Ctrl+C 退出）。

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
4. 分析工具：`channel` / `source_id` 只有 NM 工具（`get_nm_*`）使用；非 NM 分析工具不接受这两个参数，会聚合全部已加载源与全部通道。依赖 DBC 的分析工具在未加载 DBC 时返回明确的 `no DBC loaded` 错误，不是空结果；`get_trace_info` 不需要 DBC，`get_dbc_info` 在无 DBC 时返回零计数。

会话工具：`load_dbc`、`load_trace`、`remove_trace`、`reset_session`、`list_loaded_sources`。

## 5. 相对路径与 cwd

- 工具内部用 `Path.GetFullPath` 按**服务器进程的当前工作目录**解析相对路径；该 cwd 取决于客户端启动进程时的工作目录，不一定是仓库根目录。
- `load_trace` 失败时返回 `cwd` 与 `resolved_path`，便于定位；`load_dbc` 失败返回 `{ ok, error, hint, previous_retained }`，不含 cwd/resolved_path。
- `list_loaded_sources` 会返回 `cwd`。
- 建议 agent 一律使用绝对路径；相对路径只在确认 cwd 后使用。

## 6. 多 trace 聚合语义

- 单个会话可加载多个 trace（上限 10 个）；首个加载的是 master。
- 非 NM 分析工具（`get_signal_overview`、`anomaly_scan`、`search_signal_trace`、`analyze_timing_sequence`）**聚合全部已加载源和全部通道**，没有按源/通道过滤；帧匹配同时比较 CAN ID 与扩展位。
- 要针对某个具体信号，用 `signal_key`（携带 source/id 消歧）定位。
- NM 工具（`get_nm_*`）是唯一接受 `source_id` / `channel` 的分析工具：多源时必须显式传 `source_id`；多通道 trace 必须显式传 `channel`，NM 分析不混合通道。
- `remove_trace` 删除 master 时，master 回退到剩余源中的第一个；删除后该源的 J1939 重组缓存失效。
- `reset_session` 清空全部 trace、DBC 与分析缓存。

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

## 8. 限制

- **工具面**：只暴露 18 个工具。不提供 watch list、分组、别名、`seek_to`、`get_anchor_info`（headless 下没有读回路径）。
- **无 HIL**：不提供 HIL 套件工具、脚本引擎或测试报告能力。
- **无硬件**：不提供 CAN 收发、ECU 模拟或在线标定；所有分析都基于已加载的离线 trace。
- **stdio only**：单会话、单客户端；不支持 HTTP 传输或多客户端共享。
- **输出预算**：所有工具结果统一截断——任意 `events` 数组超过 200 条只保留前 200 条（附 `truncated:true` / `total_events`），任意字符串超过 8192 字符会被截断并附 `…(truncated)`。
- **锚点**：headless 会话没有锚点，`search_signal_trace` 的 `window_ref` 必须使用 `absolute`（或 `t_start`/`t_end`）。
