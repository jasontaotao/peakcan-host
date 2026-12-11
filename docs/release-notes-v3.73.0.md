# v3.73.0 发布说明 — 小版本：无界面 MCP 分析服务 + NM 通道选择

**发布日期:** 2026-12-08

本版把 PeakCan 的离线分析能力搬出 WPF，做成一个 stdio MCP 服务器，让外部 agent（Claude Code、Codex 等）直接查询 DBC 与 trace；同时修掉 NM 面板在多通道 trace 上必然失败的问题。设计见 `docs/superpowers/specs/2026-12-07-peakcan-mcp-server-design.md` 与 `docs/superpowers/specs/2026-12-08-peakcan-mcp-sample-signals-at-design.md`。

## 无界面 MCP 服务器

新增 `src/PeakCan.Host.Mcp`（`net10.0`，不依赖 WPF / PCAN SDK），把 13 个分析工具与 5 个会话工具暴露给支持 MCP 的客户端，共 19 个工具。

分析工具的实现从 `PeakCan.Host.App` 迁到新的 `PeakCan.Host.Analysis` 层，桌面端与 MCP 端共用同一份代码；`NetArchTest` 保证 Analysis / Mcp 不引用 WPF 或 Infrastructure。桌面行为不变，桌面仍是 22 个工具的注册列表。

### `sample_signals_at`

v2 新增的定向采样原语：给一组信号键和一组绝对时间戳，返回每个信号在每个时刻的**保持值**。

- **last-at-or-before**：取不晚于该时刻的最后一帧，不插值、不取最近帧。CAN 信号是 sample-and-hold，nearest 会返回「未来值」，污染相关性分析。
- 每个样本带 `frame_t` 与 `age`，过期数据一眼可见。
- 批量：1–8 个信号 × 1–50 个时间戳，输出按请求顺序回显。
- **多 source 不混采**：加载多个 trace 时每个 key 必须带 `.SourceId` 后缀，否则该 key 报错并列出可用 source。
- **多通道不混采**：同一 source 内同 ID 跨通道时，用可选 `channels` 平行数组钉住一个通道；未钉则报错，绝不静默取另一条总线的值。
- 结构化原因码：`before_first_frame`、`payload_too_short`、`non_finite_value`、`no_frames_for_signal`、`channel_ambiguous`、`invalid_signal_definition`。

短 payload 与非法信号定义在工具层拦截：`SignalDecoder` 对缺字节静默补 0、对长度 >64 抛异常，两者都会让调用方拿到看似合法的假值或顶层崩溃。

### 注册方式

仓库**不提供** MCP 配置文件——exe 路径因机器而异，提交进仓库对别人无效。每台机器自行注册：

```bash
claude mcp add -s user peakcan -- "D:\path\to\peakcan-mcp.exe"
```

Codex 改 `~/.codex/config.toml`。详见 `docs/mcp-usage.md`。

## NM 通道选择器

「网络管理」面板此前没有通道选择入口，而 `NmAnalysisService.EnsureSingleChannel` 对多通道 trace 明确拒绝（规范 §8.1「跨通道不混算」），因此多通道 trace 在面板里必然失败。

现在面板顶部增加显式「通道」选择器：

- 单通道 trace：选择器不出现，行为与之前完全一致（不传 channel）。
- 多通道 trace：显示选择器与引导文案，用户选中后才分析；不再走红色「分析失败」。
- 导出的兜底查询与打开补全同样带上所选通道；快照的通道与当前选择不一致时按失效处理，避免切换通道后导出旧通道的报告。
- 不自动选通道，也不按 NM 报文推断通道——选择必须由用户显式做出。

## 验证

- `PeakCan.Host.Mcp.Tests` 30 项通过（含 stdio 端到端、19 工具契约、J1939 虚拟帧采样）。
- NM 定向测试 473 项通过。
- 采样工具的 10 项反向验证逐条确认：二分条件、tie-break、payload 检查、非有限值、通道歧义、多 source 后缀、原地排序、运行时数量校验各自都能让对应测试转红。
- 架构测试：Analysis / Mcp 不引用 WPF 与 Infrastructure。
- **人工冒烟待做**：加载多通道 ASC → 打开「网络管理」→ 出现通道下拉 → 选择后出结果；单通道 trace 行为不变。
