# PeakCan Host 发布包

本目录是给目标机器的完整发布包，包含：

- `PeakCan.Host.exe` —— 桌面应用（win-x86，自包含 .NET 10，含 ZLG 原生库）
- `mcp\` —— MCP 服务器（win-x64，自包含 .NET 10）
  - `peakcan-mcp.exe`
  - `profiles\` —— 企业标准 NM profile
  - `register-mcp.cmd` —— 一键注册到 Claude Code

## 1. 运行桌面应用

双击 `PeakCan.Host.exe`。必须保留本目录内的所有文件（尤其是 `zlgcan.dll`、
`kerneldlls\`），不能只复制 exe。

## 2. 注册 MCP（每台电脑一次）

双击 `mcp\register-mcp.cmd`。脚本会：

1. 用 `%~dp0` 解析出 `peakcan-mcp.exe` 的绝对路径；
2. 删除 local / user 两个作用域里的同名旧注册；
3. 执行 `claude mcp add -s user peakcan -- "<绝对路径>"`。

`-s user` 表示注册到当前用户、所有项目可见；漏掉它只会对当前目录生效。

然后**重启 Claude Code**，执行 `/mcp`，应看到：

- `peakcan` 状态为 connected；
- 19 个工具（14 个分析 + 5 个会话）。

未安装 Claude Code CLI 时，脚本会打印手工命令。Codex 用户把下面内容加到
`%USERPROFILE%\.codex\config.toml`：

```toml
[mcp_servers.peakcan]
command = "D:/path/to/mcp/peakcan-mcp.exe"
args = []
```

## 3. 让 agent 正确使用

MCP 服务器的 `initialize.instructions` 会告诉客户端调用顺序：

```text
load_dbc(path)
  -> load_trace(path)
    -> list_loaded_sources()
      -> 分析工具（search_signals / sample_signals_at / analyze_timing_sequence ...）
```

几条硬规则：

- 路径必须用绝对路径（服务器工作目录不是你的项目目录）。
- NM 工具必须显式传 `source_id` / `channel`。
- 多源时，`sample_signals_at` 的 `signal_keys` 要带 `.<source_id>` 后缀，
  多通道用 `channels` 钉住。
- `window_ref` 只能用 `absolute`；headless 没有锚点。
- `get_trace_info.current_timestamp` 恒为 0（没有播放头）。
- 换文件先 `reset_session`，避免旧 DBC / trace 状态串台。

本文件已覆盖日常使用所需的全部步骤；更细的说明只在源码仓库的
`docs/mcp-usage.md` 中维护，不随包分发。

## 4. 故障排查

| 现象 | 处理 |
|---|---|
| `/mcp` 看不到 peakcan | 重启 Claude Code；用 `claude mcp get peakcan` 检查路径 |
| 状态 failed | 确认 `mcp\` 目录完整（dll、runtimeconfig.json、profiles 都在） |
| 工具数不是 19 | 注册到了旧的 exe；先 `claude mcp remove peakcan`（会从它所在的 scope 删除）再重跑注册脚本 |
| 启动报 `The application to execute does not exist` | 只复制了 exe；必须整目录复制 |
| NM 企业标准不生效 | `mcp\profiles\` 下的 `base` 或 `oem` 缺失 |
| 设备相关功能不可用 | MCP 只做离线 DBC/Trace 分析，不连硬件 |

目标机器不需要安装 .NET：两个 exe 都是自包含发布。
