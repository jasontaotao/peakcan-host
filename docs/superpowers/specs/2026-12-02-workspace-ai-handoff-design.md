# 工作台 AI Handoff 子 spec

- 日期：2026-12-02
- 状态：**设计已定稿，尚未实施**。本文件是总 spec §12.2 第 4 批中 AI Handoff 部分的子 spec；UDS 部分由 `2026-12-01-workspace-uds-design.md` 覆盖（已实施至 4d）。
- 上级：`2026-11-29-canoe-workspace-design.md`（总 spec），特别是 §7.7（AI Handoff）、§13.2#6、§13.2#14、§12.2 第 4 批。
- 目标项目：`peakcan-host`
- 覆盖：**AI Handoff 如何接入停靠工作台**——可停靠 AI 视图、不可变证据快照、Trace/NM/UDS 三入口、证据链接反查、草稿与不自动发送。
- **不覆盖**：多源、绿蓝锚点、J1939 离线重组/TP 注解、NM 分析本身（各有既有 spec 且已实现）；AI Provider/Key 设置与多 Key 管理；「静默」AutoConfirm 行为。
- **XCP 入口不在本批**：总 spec §7.7 列了「Trace、NM、UDS、XCP」四入口，但 XCP 当前无选中语义（§7 开头详述），需先做 XCP 领域设计。
- **共享光标的 unresolved 不在本批**：2b 设计过 `TimeCursorChanged` 但未实现（§6.3 注）。

> **与总 spec 引用名的关系**：总 spec §10、以及 `2026-11-29-workspace-trace-replay-signal-design.md` §1 与 `2026-12-01-workspace-uds-design.md` §1 都引用
> `2026-11-29-workspace-traceviewer-nm-ai-design.md` 作为「TraceViewer 多源/图表/NM/AI」的子 spec。该文件**从未存在**——本文件是它的实际落地，但**范围收窄**为工作台 AI Handoff（多源/NM/J1939 已有各自已实现的 spec）。总 spec 的引用名保持不变，本文件在实施时补一条交叉引用注记即可，**不重命名既有引用**。

---

## 1. 范围与依赖

### 1.1 本批认领的验收项

| 验收项 | 原文（总 spec §13.2） | 本 spec 的覆盖 |
|---|---|---|
| **#6** | AI 从 UDS/NM/Trace 接收正确证据，切换选中后旧讨论上下文不被改写 | §4 快照 + §5 消息携带引用；切换选中只影响下一次 Handoff |
| **#14**（AI 部分） | 当前源被卸载或外部删除后，AI 证据链接与共享光标进入 unresolved；重新定位后可恢复 | §6 链接反查 + unresolved 处理 |

§13.1 的「AI：Handoff 快照不可变、草稿确认、Handoff 不自动发送；点击回答中的证据链接能反向定位正确源视图、帧或事务」同由本 spec 覆盖。

### 1.2 依赖（已具备）

- 总 spec §4.3 `WorkspaceContext`（2b 落地）。
- 4d 的 `EvidenceRef` / `EvidenceOrigin` / `EvidenceLocator`（`2026-12-01-workspace-uds-design.md` §4.6/§4.7，已提交 `02d7b469` 之后）。**Trace 与 UDS 的证据链接直接复用它，不新造定位器。**
- 视图目录 + 停靠控制器（第 1 批，`6bed89ae`）。
- 既有 AI 对话：`TraceViewerViewModel/ChatFlow.cs`（transient VM 的 partial class）、`IChatToolContext`、30 个 `Services/ChatTools/*`。
- 会话状态单例：`ITraceSessionService`（监视列表 / 信号分组 / 锚点持久状态）。

### 1.3 现状事实（2026-12-02 回源码核实）

| 事实 | 位置 |
|---|---|
| AI 对话是 `TraceViewerViewModel` 的 partial class，**不是独立 VM** | `ViewModels/TraceViewerViewModel/ChatFlow.cs` |
| `TraceViewerViewModel` 注册为 **transient**（每次开窗新建） | `Composition/AppHostBuilder/ViewModelsBatch2Flow.cs:97`（`AddTransient`）；消费点 `AppHostBuilder.cs:696-701` |
| 会话级状态（`WatchedSignals`/`SignalGroups`/`XcpWatchedObjects`）在 **singleton** `ITraceSessionService` | `Services/Trace/ITraceSessionService.cs:24-33` |
| `IChatToolContext` 由 `TraceViewerViewModel` **直接实现** | `TraceViewerViewModel.cs:37`；`ChatToolContextFlow.cs` |
| 工具上下文含**窗口级**成员：`_anchorTimestampSeconds`、`_j1939VirtualFrames`、`PlotSignalFromTableRow`、`RefreshFrameCounts` | `ChatToolContextFlow.cs:30-60, 249-263` |
| Handoff 现状：`UdsLogAnalysisViewModel` → `TraceViewerChatHandoffService` → **强制打开 TraceViewer 窗口** | `Services/Uds/TraceViewerChatHandoffService.cs` |
| Handoff payload 只有 `Prompt/Hint/ReportId/ReportSummary/SelectedTransaction` | `Services/Uds/UdsChatHandoffPayload.cs` |
| `_udsHandoff` 是**单字段，每次 Handoff 覆盖**——这是 §7.7「后续选帧不改写」的违规点 | `ChatFlow.cs:139,147-150` |
| NM 的「在 AI 中解读/总结」直接拼 prompt 文本、不构造快照 | `NmPanelFlow.cs:2099-2136` |
| AI 页由 `ChatPanelContent`（`TraceViewerViewChatPanel`）承载，DataContext = `TraceViewerViewModel` | `ChatFlow.cs:96-118`；`Views/TraceViewerView.xaml:412` |
| 文件指纹能力已存在 | `PeakCan.Host.Core/Services/AscContentHasher.cs`（`IAscContentHasher`） |
| 无 `ai` 视图注册；视图 ID `ai` 未占用 | `WorkspaceViewCatalog.cs` 15 个注册项中无 `ai` |

---

## 2. 设计决策

### 2.1 决策表

| # | 决策点 | 裁决 | 理由 | 错了的代价 |
|---|---|---|---|---|
| D1 | 子 spec 范围 | **只做工作台集成**：可停靠 AI 视图 + 证据快照 + 三入口 + 链接反查 + 草稿。多源/NM/J1939 引用既有 spec | 总 spec §12.2 列的范围过宽，其中多项已有独立且已实现的 spec，重复定义会冲突 | 若评审要求覆盖全部，需重写为多份 spec 的并集，工作量翻倍且与既有实现打架 |
| D2 | AI 视图架构 | **抽出 `AiConversationViewModel` 单例**；TraceViewer 的 AI 页与 `ai` 视图共享同一实例 | §7.7「复用同一个现有对话服务」+「可停入任何布局」；两份历史不共享就不算复用 | 若单例化后出现跨窗口状态串扰（见 §3.3 边界），需退回 per-host 实例 |
| D3 | 快照模型 | **独立不可变 `HandoffEvidence` record + 消息携带引用** | §7.7「不可变证据快照」；`EvidenceRef` 只有坐标、无指纹/资源/时间范围，不足以承载 | 若复用 `EvidenceRef` 扩展，会改动 4d 刚定的共享值对象，波及全部既有构造点 |
| D4 | 证据链接 | **受控标记 `[[evidence:<id>]]` + 按 `Origin` 路由**；Trace/Uds 复用 4d 的 `EvidenceLocator` | §7.7「通过 sourceId + evidenceRef 定位原视图」；4d 已建好定位链路 | 若用自由文本 + 全局搜索，无法区分「源已失效」与「从未存在」，#14 无法验收 |
| D5 | TraceViewer AI 页去留 | **保留页，改绑共享 VM** | 用户习惯在 TraceViewer 里直接聊；移除页会改动其 TabControl 索引 | 若移除，需迁移全部 ChatFlow 测试且用户失去就近入口 |
| D6 | 工具能力边界 | **工具始终可用；窗口级副作用降级为可选宿主回调 `ITraceViewHost`** | 监视列表在 singleton session 里，集合操作始终可用；`PlotSignalFromTableRow` 依赖窗口图表，无窗口时 no-op | 若工具随宿主变化，同一对话在两处能力不一致，AI 行为不可预测 |

### 2.2 D6 的落地细节（本 spec 最重的改动）

`IChatToolContext` 的 **20 个成员**按归属分三类：

| 类别 | 成员 | 迁移方式 |
|---|---|---|
| **会话级**（`ITraceSessionService` / `ITraceSessionRegistry` / `DbcService` 已持有） | `WatchedSignals`、`SignalGroups`、`CurrentDbc`、`LoadedSourceIds`、`GetDbcInfo`、`CreateGroup`/`AddToGroup`/`RemoveFromGroup`/`SetGroupNotes`/`SetSignalAlias`、`GetNmSnapshotAsync` | `TraceChatToolContext` 直接委托给这些单例服务 |
| **混合（会话级主体 + 窗口级读数）** | `Seek`、`GetTraceInfo` | 主体走 `ITraceSessionRegistry`。**实施修正**：`_masterService` 只是 `registry.GetService(MasterSourceId)` 的缓存（`SourceFlow.cs:206,218,252`），所以两者都能从 registry 推导，无宿主时**不降级**——`Seek` 在有源时仍可用，只有「没有任何源」时返回 false。这比初稿的降级方案强，见实施台账 |
| **窗口级**（`TraceViewerViewModel` 私有，依赖 OxyPlot / 窗口 UI 状态） | `AnchorTimestampSeconds`、`BlueAnchorTimestampSeconds`、`AddWatchedSignals`（含画图）、`RemoveWatchedSignal`（含撤曲线）、`RefreshAtAnchor`、`RefreshAtAnchorBlue` | 抽出 `ITraceViewHost` 承接；无宿主时降级（见下） |
| **混合**（主体在会话级，但要并入窗口级数据） | `GetFrames` | `TraceChatToolContext.GetFrames` = `_registry.GetFrames(sourceId)` **合并 `ITraceViewHost.J1939VirtualFrames`** |

**为什么 `GetNmSnapshotAsync` 归会话级**：它依赖 `ITraceSessionRegistry` 的 source 与 `NmAnalyzer`，与窗口无关（`ChatToolContextFlow.cs` 的 `GetFrames`/`LoadedSourceIds` 都从 `_registry` 取；NM 分析器是无状态单例）。

> **实施补充**：分析主体、报告缓存与 profile 选择（`NmExplicitProfilePath` / `NmProfileOptOut`）已整体抽成单例 `NmAnalysisService`。单看 `GetNmSnapshotAsync` 的入参是会话级，但它原先读的是 `NmFlow.cs` 里的 5 组**实例字段**（缓存 + profile 选择 + 测试接缝）——直接委托回 transient 窗口 VM 会让单例对话捕获某个已关闭窗口。profile 选择本就是会话语义（关窗不该丢），所以连同缓存一起搬到单例是正确归属，不是扩大范围。

> **`Seek` / `GetTraceInfo` 不是纯会话级**（第四轮评审，已核实）：两者都读 `_masterService`——`Seek` 直接 `_masterService.Seek(...)`，`GetTraceInfo` 的 `TotalDuration` / `CurrentTimestamp` 来自它（`ChatToolContextFlow.cs:108-112,130,136`）。`_masterService` 是窗口级（主源播放控制器）。所以归「混合」类，无宿主时降级：`Seek` 返回 false，时间字段给 0。

> **`GetFrames` 为什么不能纯会话级**（第三轮评审阻断 3，已核实）：`ChatToolContextFlow.cs:249-259` 的实现是 `_registry.GetFrames(sourceId)` 再 `.Concat(_j1939VirtualFrames)`。J1939 多帧报文（BRM/BCP）在原始帧里只有 TP.CM/TP.DT，不并入虚拟帧则 `get_signal_overview` / `search_signal_trace` / `anomaly_scan` / `analyze_timing_sequence` 全部零命中。
>
> **无宿主时的边界（第四轮评审，已核实）**：虚拟帧由 `RebuildJ1939Views` 从 `_masterService.LoadedFrames` 重组（`J1939Flow.cs:44-64`），**纯窗口级**。所以 `ai` 视图独立打开时 `J1939VirtualFrames` 为空——AI 查 J1939 多帧信号会零命中。
>
> 这是**已知且可接受**的边界，但**不允许静默**：`TraceChatToolContext.GetFrames` 在 `ITraceViewHost == null` 时必须让调用方知道「当前无 J1939 重组数据」。实现方式：`ITraceViewHost` 加 `bool HasJ1939Reassembly { get; }`，工具层在为空且请求的 source 含 TP 帧时，返回带说明的结果而不是空列表。**不能**为此把 J1939 重组迁到会话级服务——那要重做 `_masterService` 的所有权，远超本 spec 范围（§11）。

**`ITraceViewHost`（新接口，取代初稿的 `IChartHost`）**：

```csharp
// Services/ChatTools/ITraceViewHost.cs
/// <summary>
/// TraceViewer 窗口级副作用的抽象。AI 工具在无 TraceViewer 窗口时以 null 宿主运行：
/// 监视列表集合照常变更，图表不画、锚点值为 NaN、刷新 no-op——下次开窗时图表自然重绘。
/// </summary>
public interface ITraceViewHost
{
    /// <summary>当前绿锚点秒数；NaN = 无锚点。无窗口时返回 NaN。</summary>
    double AnchorTimestampSeconds { get; }

    /// <summary>当前蓝锚点秒数；NaN = 无锚点。无窗口时返回 NaN。</summary>
    double BlueAnchorTimestampSeconds { get; }

    /// <summary>把新加入监视列表的行画到图表上。无窗口时 no-op。</summary>
    void PlotSignal(WatchedSignalRow row);

    /// <summary>把从监视列表移除的行从图表上撤下。无窗口时 no-op。</summary>
    /// <remarks>`ChatToolContextFlow.cs:86` 的 `remove_watched_signal` 会调
    /// `UnplotSignalFromTableRow`。只给 Plot 不给 Unplot，移除后曲线会留在图上
    /// 直到重绘——用户看到「列表里没了但图里还在」。</remarks>
    void UnplotSignal(WatchedSignalRow row);

    /// <summary>刷新监视行的帧数/最新值。无窗口时 no-op。</summary>
    void RefreshFrameCounts();

    /// <summary>
    /// J1939 重组虚拟帧（无窗口时为空）。`GetFrames` 必须并入它们，
    /// 否则多帧报文信号在 AI 工具里零命中（见 §2.2 表下注）。
    /// </summary>
    IReadOnlyList<ReplayFrame> J1939VirtualFrames { get; }

    /// <summary>
    /// 当前是否有 J1939 重组数据。无窗口时为 false——工具层据此给出
    /// 「无重组数据」的明确答复，而不是静默返回空列表。
    /// </summary>
    bool HasJ1939Reassembly { get; }

    /// <summary>按锚点重算监视行值。无窗口时 no-op。</summary>
    void RefreshAtAnchor(double timestampSeconds);

    /// <summary>蓝锚点版本。</summary>
    void RefreshAtAnchorBlue(double timestampSeconds);

    // ---- 以下为 BuildSystemMessage 需要的窗口级上下文 ----

    /// <summary>主源当前播放时间戳（秒）；无窗口/无主源时为 0。</summary>
    double MasterCurrentTimestamp { get; }

    /// <summary>图表当前视口范围（XMin~XMax）；无图表时为空。</summary>
    IReadOnlyList<(double XMin, double XMax)> CaptureChartViewports();

}
```

> **为什么 `ITraceViewHost` 还要管 `BuildSystemMessage` 的依赖**（第三轮评审补）：`BuildSystemMessage` 除了锚点，还读 `_masterService?.CurrentTimestamp`、`ChartViewModel.CaptureViewports()`——这两个是窗口级（`TraceViewerViewModel.cs:97,193`；`ChatFlow.cs:365-372`）。它们不属 `IChatToolContext`，但系统提示需要它们。放进 `ITraceViewHost` 是最小侵入：无窗口时给安全默认值（0 / 空），AI 只是少知道一点当前视图状态，不影响基于快照的回答。
>
> **`AutoConfirm` 不进 `ITraceViewHost`**（第四轮评审，已核实）：它是 `ChatFlow.cs:83` 的 `_autoConfirm` 字段，**随对话一起迁入 `AiConversationViewModel`**（§5.1 表）。它同时被 XAML 的设置开关和 `BuildSystemMessage` 读——放进 Host 会造成「单例设置 + 窗口宿主」双来源，无宿主时被强制 false，用户在 `ai` 视图里打开的静默模式会失效。**唯一来源是 `AiConversationViewModel`**。

**注册/注销**：`TraceViewerViewModel` 在窗口创建时把自己注册进 `TraceChatToolContext`（`AttachTraceViewHost(this)`），窗口关闭时注销（`DetachTraceViewHost(this)`）。`TraceChatToolContext` 持 `ITraceViewHost?`，为 null 时按上表降级。

```csharp
// TraceChatToolContext（singleton）上暴露当前宿主，供工具层与 EvidenceLinkResolver 共用。
// 命名用 Current* 表明「此刻」——它随窗口开关变化，调用方不得缓存。
public ITraceViewHost? CurrentTraceViewHost { get; private set; }

public void AttachTraceViewHost(ITraceViewHost host) => CurrentTraceViewHost = host;
public void DetachTraceViewHost(ITraceViewHost host)
{
    // 只有仍是自己时才清空：避免「新窗口已注册 → 旧窗口晚到的 Detach 把它抹掉」。
    if (ReferenceEquals(CurrentTraceViewHost, host)) CurrentTraceViewHost = null;
}
```

> `DetachTraceViewHost` 的 `ReferenceEquals` 判据是必须的：TraceViewer 是 transient，可能出现「关旧窗 → 开新窗 → 旧窗的 Dispose 晚到」的时序。无条件置 null 会让新窗口的宿主凭空消失，AI 工具突然全部降级——这类时序 bug 只在快速开关窗口时出现，很难复现。

> **线程**：`AttachTraceViewHost` / `DetachTraceViewHost` 与工具调用都在 UI 线程（工具循环 `ConfigureAwait(true)`）。`TraceChatToolContext` 的 `_traceViewHost` 字段不需要锁，但**不要**把注册/注销挪到后台线程。

---

## 3. 组件设计

### 3.1 组件清单

| 组件 | 文件 | 生命周期 | 职责 |
|---|---|---|---|
| `HandoffEvidence` | `Workspace/Context/HandoffEvidence.cs`（新） | 值对象 | 不可变证据快照 |
| `HandoffOrigin` / `HandoffSelectedObject` 层次 | 同上 | 枚举/record | 来源与选中描述 |
| `HandoffCoordinator` | `Workspace/Context/HandoffCoordinator.cs`（新） | singleton | 构造快照、投递给对话 VM |
| `AiConversationViewModel` | `ViewModels/Ai/AiConversationViewModel.cs`（新） | singleton | 对话状态 + 发送/工具循环 + Handoff 接收 |
| `TraceChatToolContext` | `Services/ChatTools/TraceChatToolContext.cs`（新） | singleton | 实现 `IChatToolContext` |
| `ITraceViewHost` | `Services/ChatTools/ITraceViewHost.cs`（新） | — | 窗口级副作用抽象（图表/锚点） |
| `EvidenceLinkResolver` | `ViewModels/Ai/EvidenceLinkResolver.cs`（新） | singleton | 解析标记、按 Origin 路由定位 |
| `AiChatView` | `Views/Ai/AiChatView.xaml`（新） | — | 复用 `TraceViewerViewChatPanel` 的布局，DataContext = `AiConversationViewModel` |
| `TraceViewerViewModel`（改） | 既有 | transient | 实现 `ITraceViewHost`；窗口生命周期内注册/注销；AI 页改绑共享 VM |

### 3.2 数据流

```
┌────────────────────────────────────────────────────────────────┐
│ 入口（三处）                                                    │
│  Trace 工具栏「在 AI 中分析」   NM「在 AI 中解读」   UDS 离线页   │
│         │                          │                    │      │
│         └──────────┬───────────────┴────────────────────┘      │
│                    ▼                                           │
│          HandoffCoordinator.FromXxx(...)                       │
│                    │ 构造不可变 HandoffEvidence                │
│                    ▼                                           │
│          AiConversationViewModel.AcceptChatHandoff(evidence)   │
│                    │ 追加一条用户消息（携带 evidence 引用）    │
│                    ▼                                           │
│          工具循环（IChatToolContext + ITraceViewHost?）             │
│                    │ AI 回答含 [[evidence:<id>]]               │
│                    ▼                                           │
│          EvidenceLinkResolver.Resolve(id)                      │
│                    │ Trace/Uds → WorkspaceContext.Publish*     │
│                    │            → 4d EvidenceLocator 定位      │
│                    │ Nm → 激活 NM 面板并选中事件               │
│                    └ unresolved → 显示失效提示，不换主源       │
└────────────────────────────────────────────────────────────────┘
```

### 3.3 单例对话 VM 的边界（D2 的风险点）

`AiConversationViewModel` 是单例，但**不持有任何视图**：

- 它依赖 `ITraceSessionService`（会话状态）、`IChatToolContext`（工具）、`ITraceViewHost?`（可选窗口级副作用——图表、锚点、播放时间、视口，见 §2.2）。`AutoConfirm` **不在这里**——它是对话自己的设置（§2.2 注）。
- 它**不知道** TraceViewer 窗口是否存在，也不知道 `ai` 视图是否可见。
- 两处宿主各自 `new AiChatView { DataContext = aiVm }`（**不能复用同一个 UserControl 实例**——WPF 一个控件不能同时挂两棵视觉树）。

**风险**：两个宿主同时可见时，用户在一处输入、另一处也会实时同步（同一 VM 的属性）。这是**预期行为**（同一对话），不是缺陷。但 `ChatInputFocusTicket` 的聚焦行为在另一宿主上也会触发——实施时需确认不会把焦点从用户正在打字的窗口抢走。若出现抢焦点，改为「只有当前活动的宿主响应 FocusTicket」（见 §9.2 待验证项）。

### 3.4 `ai` 视图注册

```csharp
// aiVm 来自 DI 容器单例：WorkspaceViewCatalog.Build 已持有 shell（AppShellViewModel），
// 新增 AiConversationViewModel 参数由组合根传入；工厂闭包捕获它。
// 不要每次 new AiConversationViewModel()——那会让两处宿主各持一份对话。
registry.Register(new ViewDescriptor(
    "ai", "AI 分析", WorkspaceDockLayoutBuilder.MainCategory,
    ViewCapability.ReadOnly, ViewInstancePolicy.Single,
    DefaultPlacement.Hidden,           // 新增枚举值：默认收起（§3.4.1）
    _ => new ViewInstance(new AiChatView { DataContext = aiVm }, aiVm),
    MenuOrder: 90));
```

> `aiVm` 的注入路径：`WorkspaceViewCatalog.Build` 的签名加一个 **可选** 参数 `AiConversationViewModel? aiVm = null`（与既有 `traceFactory = null` 同款模式），组合根在 `InitializeDockShell` 里 `sp.GetRequiredService<AiConversationViewModel>()` 后传入。**不要**在工厂 lambda 里调 `GetRequiredService`——工厂可能被多次调用，每次解析都应是同一单例，但闭包捕获更明确。
>
> **为什么必须给默认值（第三轮评审重要 5，已核实）**：`Build` 现有 **21 处调用点**（1 处生产 `AppShell.xaml.cs:733`、1 处测试挂钩 `AppShell.xaml.cs:88` 的 `TestViewRegistry`、19 处测试）。加必填参数会一次性打断全部测试，而绝大多数测试不关心 AI。给默认值后：
> - `aiVm == null` 时**不注册 `ai` 视图**（测试里的目录少一项，断言需按需放宽）。
> - 只有生产组合根传非 null，`ai` 视图才存在。
>
> 这比「加必填参数 + 改 21 处」安全：目录项数变化被限制在显式传参的路径上。**代价**：`ViewRegistryTests` 里那些断言「目录恰好 N 项」的用例要么传 `aiVm`，要么在断言里排除 `ai`——实施时必须逐个核对（`ViewRegistryTests.cs:102,125,165,182,197,215` 与 `EntryBaselineReconciliationTests.cs:340,395`）。

#### 3.4.1 `DefaultPlacement.Hidden`（新增）

`WorkspaceDockLayoutBuilder.Build` 遍历目录时，`DefaultPlacement.Hidden` 的视图**不放进骨架**，但仍注册在目录里（菜单、快捷键、入口基线都能看到它）。用户经菜单打开时由控制器正常物化。

理由：现有 `OmitHiddenMainTabs` 是「用户持久化隐藏」机制，用它承载「默认隐藏」会让语义混淆（用户没关过它，却像被关过）。新增枚举值更清晰。

**风险**（已核源码）：`DefaultPlacement` 是既有枚举（`Docked`/`Floating`），加第三值**不会**波及 switch 穷尽分支——仓库里只有两处 `== DefaultPlacement.Floating` 的**等值比较**（`WorkspaceDockLayoutBuilder.cs:29`、`AppShell.xaml.cs:473`），没有 `switch` 穷尽。真正要改的是：
1. `WorkspaceDockLayoutBuilder.Build` 的遍历逻辑：`Hidden` 的视图跳过 `PlaceDocked`。
2. **`AppShell.UnionMissingDockedViews`（`AppShell.xaml.cs:473`）必须把 `Hidden` 与 `Floating` 一起跳过**——否则布局恢复时会把 `ai` 视图补回骨架，违反「默认收起」。这不是可选的语义扩展，是必须改的 bug 风险点。
3. `LayoutStateStore` 的序列化往返：已打开的 `ai` 视图恢复时不应被 Hidden 再次隐藏（§9.2 待确认项 3）。

主要风险在**序列化**，不在 switch 穷尽。

### 3.5 菜单入口

`AppShell.xaml` 的「视图」菜单加：

```xml
<!-- §7.7：AI 视图可停入任何布局，默认收起；此菜单是它的唯一入口。 -->
<MenuItem Header="AI 分析(_A)" Command="{Binding ShowAiViewCommand}" />
```

- 助记符 `(_A)` 需先确认「视图」子菜单内无冲突（既有守卫 `Menu_Mnemonics_Are_Unique_Within_Each_Submenu`）。
- `ShowAiViewCommand` 在 `ViewSwitchFlow.cs`，`ViewActivated?.Invoke("ai")`。

### 3.6 入口基线同步（必做，否则守卫红）

新增 `ai` 视图 + 菜单项会触发两处守卫：

1. **`Every_Catalog_View_Has_A_Menu_Entry_That_Opens_It`**（`EntryBaselineReconciliationTests.cs:386`）：`openCommandByView` 字典必须加 `["ai"] = "ShowAiViewCommand"`。
2. **`HaveCount(87)`**（同文件 `:527`）：新增 `cmd:ShowAiView` 与 `view:ai` 两条基线记录后改为对应数字；`2026-11-29-canoe-workspace-entry-map.json` 同步追加。

> 4b 的教训：入口基线是机器可读对账，漏同步会让「目录有新视图但基线没有」成为假绿。

---

## 4. `HandoffEvidence` 模型

```csharp
// Workspace/Context/HandoffEvidence.cs
namespace PeakCan.Host.App.Workspace.Context;

/// <summary>证据快照来自哪个入口。</summary>
public enum HandoffOrigin { Trace, Nm, Uds }

/// <summary>
/// 不可变证据快照（总 spec §7.7）。每次 Handoff 产生一个实例；
/// 之后的选择变化不修改它——消息持有的是这个实例的引用。
/// </summary>
/// <param name="EvidenceId">稳定 ID，回答里的链接引用它。</param>
/// <param name="SourceId">实时会话 ID 或文件指纹（与 <see cref="EvidenceRef.SourceId"/> 同域）。</param>
/// <param name="ResourceFingerprint">离线源文件内容的 SHA-256；实时源为 null。</param>
/// <param name="ChannelHandle">选中对象所在通道；NM 聚合视图可为 null。</param>
/// <param name="Range">选中对象的时刻或时间范围。</param>
/// <param name="Selected">各来源自己的选中描述。</param>
/// <param name="Resources">DBC / ODX / A2L 引用。</param>
/// <param name="Anchor">可选：复用 4d 的证据坐标，供 Trace/Uds 链接反查。</param>
public sealed record HandoffEvidence(
    string EvidenceId,
    HandoffOrigin Origin,
    string SourceId,
    string? ResourceFingerprint,
    ushort? ChannelHandle,
    TimeRange? Range,
    HandoffSelectedObject Selected,
    IReadOnlyList<ResourceRef> Resources,
    EvidenceRef? Anchor);

public sealed record TimeRange(ulong FromMicroseconds, ulong ToMicroseconds);

/// <summary>资源引用。Kind ∈ {"dbc","odx","a2l"}。</summary>
public sealed record ResourceRef(string Kind, string? Path, string? Fingerprint);

/// <summary>各来源的选中对象摘要。用 record 层次而非裸字符串，避免拼文本后再解析。</summary>
public abstract record HandoffSelectedObject;
public sealed record TraceSelected(
    uint FrameIdRaw, bool IsExtended, ulong TimestampMicroseconds,
    string? MessageName, string? SignalName) : HandoffSelectedObject;
public sealed record NmSelected(
    double T, string Type, string Subject, int EpisodeIndex) : HandoffSelectedObject;
public sealed record UdsSelected(
    int TransactionIndex, byte RequestSid, string RequestName,
    string State, byte? Nrc) : HandoffSelectedObject;
```

**`EvidenceId` 的生成**：`HandoffCoordinator` 用 `Origin + SourceId + ChannelHandle + 选中对象哈希` 的短 SHA-256（前 12 位十六进制）。同一选中重复 Handoff 得到同一 ID（幂等）；不同选中必不同。

> **`ChannelHandle` 必须参与哈希（4e-1 复审）**：同源两通道上同 ID 同微秒的帧是两条不同的证据。
> 漏了它，链接会跳到另一个通道的同号帧——用户看不出区别，但数据是错的。
> 同样，`Anchor` **不参与**：它是定位坐标，同一选中重新发布时可能带不带 anchor
> （无响应帧的 UDS 事务），参与哈希会让同一条事务得到两个 ID。

---

## 5. `AiConversationViewModel` 与消息模型

### 5.1 从 `ChatFlow` 抽出的成员

> **清单必须按 XAML 反查，不能凭印象**（第三轮评审阻断 2 + 第四轮补正，已逐项核实）：
>
> `TraceViewerViewChatPanel.xaml` 的绑定分两层：
> - **面板级（DataContext = 视图 VM）**：**24 个**顶层 + **2 个** `DataContext.XxxCommand`（`RelativeSource AncestorType=UserControl`，正则容易漏）+ **1 个 code-behind 直调**（`xaml.cs:83` 的 `SetChatApiKeyInput`）= **27 个**。
> - **消息项级（DataTemplate 内，DataContext = `ChatMessageViewModel`）**：`Content`/`IsUser`/`IsAssistant`/`IsToolLog`/`IsStreaming`/`Tools`/`DisplayName`/`Name`/`IsActive`/`Result`/`DataContext`——**不需要迁移**，留在 `ChatMessageViewModel` 上。
>
> 只抽 `ChatFlow` 会让面板级 27 个里的一半落空——WPF 静默失败，用户看到空白的设置面板。**反射断言应按「面板级 27 个」建表，不能把消息项绑定混进来**（否则断言对象错位）。

| 迁入 | 来源 partial | 说明 |
|---|---|---|
| `ChatMessages`（`ObservableCollection<ChatMessageViewModel>`）、`ChatInput`、`IsChatBusy`、`ChatPrefillHint`、`ErrorMessage`、`ChatInputFocusTicket`、`HasMessages`、`HasNoMessages`、`HasChatPrefillHint` | ChatFlow | `[ObservableProperty]` / 计算属性；`ChatMessageViewModel` 保留类、加 `Evidence` 属性（§5.2） |
| `SendMessageCommand`、`SendSuggestionCommand`、`RunChatLoopAsync`、`BuildSystemMessage` | ChatFlow | 发送与工具循环 |
| `_chatHistory`、`_chatProvider`、`_chatTools`、`_chatToolDefs` | ChatFlow | 私有字段 |
| `ConfirmReplaceDraft`、`AcceptChatHandoff`、`PrefillChatInput` | ChatFlow | Handoff 接收 |
| **`ShowChatSettings`、`ChatProviders`、`ChatSelectedProvider`、`ChatModelInput`、`ChatCustomApiBase`、`ChatNewKeyAlias`、`ChatSavedKeys`、`ChatConnectionStatus`、`IsCustomChatProvider`、`IsTestingChatConnection`** | **ChatSettingsFlow** | 设置面板的绑定目标。**不迁则 XAML 绑定全空** |
| **`ToggleChatSettingsCommand`、`ExportChatCommand`、`ClearChatCommand`、`TestAndSaveChatKeyCommand`、`ResetChatConfigCommand`、`SwitchChatKeyCommand`、`DeleteChatKeyCommand`** | **ChatSettingsFlow** | 设置/导出/清空命令 |
| **`AutoConfirm`** | ChatFlow（`_autoConfirm`，`ChatFlow.cs:83`） | 静默模式开关，同时被 `BuildSystemMessage` 读。**唯一来源**（§2.2 注） |
| **`SetChatApiKeyInput(string)`** | ChatSettingsFlow | 不是绑定，是 code-behind 调用（`TraceViewerViewChatPanel.xaml.cs:83`）。漏了它，`PasswordBox` 的密码永远传不进 VM |

**迁入方式**：`ChatSettingsFlow` 整体并入 `AiConversationViewModel`（同一个类，分两个 partial 文件 `AiConversationViewModel.Settings.cs`）。理由：两个宿主复用同一份 XAML，设置面板必须和对话在同一个 DataContext 上——做成嵌套子 VM 会要求改 XAML 的 `DataContext` 路径，反而破坏复用。

**`_chatCts` 生命周期改造（必须写进迁入表，不能只写风险）**：现状 `TraceViewerViewModel.Dispose` 会 `_chatCts?.Cancel(); Dispose(); = null`（`TraceViewerViewModel.cs:433-435`）。对话 VM 变单例后：
- `_chatCts` 迁入 `AiConversationViewModel`，由它持有。
- `TraceViewerViewModel.Dispose` **不再**取消在途聊天（窗口关闭 ≠ 对话结束）。
- 取消只发生在：应用退出（DI 容器释放单例）、或用户显式「停止」按钮。
- **必须补一条测试**：`Closing_TraceViewer_Does_Not_Cancel_InFlight_Chat`（关窗后 `IsChatBusy` 仍为 true 且流继续）。

**不迁入**：`ChatPanelTabIndex`、`RightPanelSelectedIndex`（TraceViewer 的右侧 Tab 索引，属窗口）。`TraceViewerViewModel` 保留一个转发属性，让旧 XAML 与 NM 的「切到 AI 页」逻辑继续工作。

### 5.2 消息携带快照引用

**不能换成新 record**：`ChatMessages` 的元素类型是 `ChatMessageViewModel`（**class**，`ObservableObject`），`TraceViewerViewChatPanel.xaml:186-215` 绑定它的 `Role` / `Content` / `IsUser` / `IsAssistant` / `IsToolLog` / `Tools`。换成 `ChatTurn` record 会一次性打断这些绑定与 `IsStreaming` 流式更新。

改法：**在既有 `ChatMessageViewModel` 上加一个属性**：

```csharp
// ViewModels/ChatMessageViewModel.cs（扩充，不换类型）
public sealed partial class ChatMessageViewModel : ObservableObject
{
    // ... 既有 Role / Content / IsStreaming / Tools / IsUser / IsAssistant / IsToolLog 不动 ...

    /// <summary>
    /// 这条消息引用的不可变证据快照（用户消息通常非空，AI 回复通常为空）。
    /// 由发送路径在追加消息时赋值一次；后续选帧不修改它（§13.2#6）。
    /// </summary>
    /// <remarks>
    /// **不能用 `init`**：Handoff 只暂存证据（§5.3 两段式），消息本身由
    /// `RunChatLoopAsync` 创建，赋值发生在创建之后。用 `internal set`。
    /// </remarks>
    internal IReadOnlyList<HandoffEvidence> Evidence { get; set; }
        = Array.Empty<HandoffEvidence>();
}
```

> 现有 ctor 是 `ChatMessageViewModel(string role, string content = "")`。加属性用 `init` 或可选参数，保持既有构造点零改动。

**兼容约束**：`Evidence` 是**新增**属性，不改任何既有绑定路径。渲染层（§6.1 的链接解析）从 `ChatMessageViewModel.Evidence` 读快照。

### 5.3 「后续选帧不改写」的机制（§13.2#6）

现状违规：`_udsHandoff` 单字段，每次 `AcceptChatHandoff` 覆盖。注意现状 `AcceptChatHandoff`（`ChatFlow.cs:147-174`）**只预填输入框、不追加消息**——这是 §7.7「不自动发送」的体现，必须保留。

改为（**两段式：Handoff 暂存，发送时落盘**）：

1. `AcceptChatHandoff(HandoffEvidence evidence)` **不追加消息**，只把快照存进 `_pendingHandoff`（待发送证据），并沿用现有行为：预填 `ChatInput`、设 `ChatPrefillHint`、`ConfirmReplaceDraft` 草稿确认、`ChatInputFocusTicket++`。

> **`ConfirmReplaceDraft` 必须由组合根一次性安装（4e-1 复审 I3）**：
> 现状它只在 `TraceViewerChatHandoffService` 打开 TraceViewer 窗口时 `??=` 设置。
> 对话 VM 变单例后，这个做法有两个漏洞：
> - `ai` 停靠视图永远没有确认对话框；
> - 未来 Trace 入口若直接调 `AiConversationViewModel.AcceptChatHandoff` 且输入框有草稿，
>   会因委托为 null 被**静默拒绝**（只显示 hint，用户以为按钮坏了）。
>
> 正确做法：在 `AiConversationViewModel` 的单例注册工厂里安装 MessageBox 实现；
> 服务侧保留 `??=` 仅作测试/非 DI 路径兜底。必须有守卫测试断言「DI 构造的单例已装好」。
2. 用户点发送 → `SendMessageCommand` → `RunChatLoopAsync` 在**它原本就有的**「追加 user 消息」那一处（`ChatFlow.cs:237-238`），把 `_pendingHandoff` 挂到该条 `ChatMessageViewModel.Evidence` 上，然后清空 `_pendingHandoff`。
3. `BuildSystemMessage` 从**已落盘消息引用的快照列表**构造证据边界说明，不再读单个 `_udsHandoff`。
4. 用户后续选帧**不触发任何 Handoff**；只有显式点击「在 AI 中分析」才创建新快照并进入待发送状态。

> **为什么必须是两段式（评审第 4 轮，重要 3）**：`RunChatLoopAsync` 自己会 `ChatMessages.Add(new ChatMessageViewModel("user", userText))`（`ChatFlow.cs:237-238`）。若 `AcceptChatHandoff` 也追加一条，用户发送后会看到**两条一模一样的用户消息**——一条带证据、一条不带。而且 Handoff 后用户若改主意不发送，那条凭空出现的消息就永久留在对话里，违反「不自动发送」。
>
> 代价：`Evidence` 不能是 `init`（发送时才赋值）。改为 `internal set` 或 `[ObservableProperty]`，渲染层不依赖它的变更通知（只在渲染整条消息时读一次）。

**边界**：Handoff 后用户清空输入框不发送 → `_pendingHandoff` 必须一并清空（否则下次发送会误挂旧快照）。这条要落测试。

#### 5.3.1 多快照并存时的系统提示规则（第三轮评审重要 6）

现状 `_udsHandoff` 是单字段，提示词写的是「只用该报告证据，不调用无关工具」（`ChatFlow.cs:409-421`）。多条 Handoff 消息并存后，必须裁决三件事：

| 问题 | 裁决 |
|---|---|
| 系统提示里列几个快照？ | **全部**（按追加顺序）。每个带 `EvidenceId`、来源、时间范围、选中对象。 |
| AI 能否跨快照比较？ | **能**。这正是「保留历史讨论」的价值——用户可以先后 Handoff 两个事务，问「这两次的 NRC 为什么不同」。 |
| 工具可用范围？ | **不限制**。旧的「只用该报告证据」是为了防止单快照时 AI 乱查；多快照下这个约束会自相矛盾（要比较就得查）。改为：**允许查，但引用时必须用受控标记指明是哪个快照的证据**（§6.1）。 |

提示词模板（替换现有那段）：

```
当前对话中有 {N} 份证据快照（按时间顺序）：
1. [ev_ab12cd34] Trace，源 ses-001，帧 0x7E8 @ 5.000000s，消息 DID_Read，信号 VIN
2. [ev_ef56gh78] UDS，源 ses-001，事务 #12 读取 DID 0xF190，已完成

规则：
- 可以跨快照比较与推理，也可以调用工具补充数据。
- 引用任何具体数据时，必须用 [[evidence:<id>]] 标明来自哪份快照；不要自造 ID。
- 快照是**当时**的证据，后续选帧不会改变它。若需要当前选中，先请用户重新 Handoff。
```

> 这条规则必须落成测试：`The_System_Message_Lists_All_Snapshots_In_Order`（3 条 Handoff → 提示词含 3 个 ID 且顺序正确）与 `The_System_Message_Allows_Cross_Snapshot_Tool_Use`（断言提示词不含「不调用无关工具」这类禁止语）。

**明确不做**：Handoff **不自动发送**（§7.7）——`AcceptChatHandoff` 只预填输入框并暂存证据，用户按发送才走 `SendMessageCommand`（§5.3 两段式）。

---

## 6. 证据链接反查

### 6.1 标记格式

AI 回答中的证据引用写作：

```
[[evidence:<evidenceId>]]
```

- 系统提示明确：引用证据必须用该标记，不得自造 ID；可用 ID 只来自当前消息引用的快照。
- 渲染层 `EvidenceLinkParser` 把标记替换为可点击链接（显示文本取快照的 `Selected` 摘要，如「帧 0x7E8 @ 5.000s」）。

### 6.2 路由（`EvidenceLinkResolver`）

```csharp
// Published = 已发布证据（Uds 分支，locator 被动定位）；
// Located = Trace 分支已确认选中帧；StaleSource = 源已卸载；
// TargetGone = 目标帧/事件在目标视图里找不到；UnknownEvidence = ID 不在当前对话里；
// NoHost = 没有可用的 Trace 宿主（AI 视图独立打开且无 TraceViewer 窗口）。
public enum LinkOutcome { Located, Published, StaleSource, TargetGone, UnknownEvidence, NoHost }

public sealed record LinkResult(LinkOutcome Outcome, string? Message);

public sealed class EvidenceLinkResolver(
    WorkspaceContext context,
    Func<ITraceFrameNavigator?> navigator)   // 每次解析时取当前宿主，可能为 null
{
    public LinkResult Resolve(HandoffEvidence evidence);
}
```

> **`navigator` 为什么是 `Func<>` 而不是直接注入（第四轮评审阻断 A）**：`ITraceFrameNavigator` 由 `TraceViewerViewModel` 实现，而后者是 **transient**（每次开窗新建）。构造时注入会钉住某个已关闭窗口的实例。用 `Func<ITraceFrameNavigator?>` 让 resolver 在点击那一刻取**当前**宿主；没有宿主时返回 `NoHost`。
>
> **`NoHost` 与 `TargetGone` 必须分开**：前者是「没开 TraceViewer 窗口」，用户开窗就能定位；后者是「开了但帧不在」。混成一个会让用户对着一个能解决的提示干等。

**注册位置**：`EvidenceLinkResolver` 由 `AppShell` 构造（与 `EvidenceLocator` 同处，`AppShell.xaml.cs` 的 `InitializeDockShell`），`navigator` 委托读 `TraceChatToolContext.CurrentTraceViewHost as ITraceFrameNavigator`——**同一个宿主实例**，不新增注册表。

> **`TryNavigate` 必须按 `anchor.SourceId` 解析目标源，禁止固定用主源（4e-1 复审 I1）**：
> `_masterService` 只是「主源」的播放控制器。多源会话下证据可能来自非主源，固定用主源有两种错误：
> 1. 帧确实在别的源里 → 一律报「尚未出现/已淘汰」，明明能定位却说不能；
> 2. **更糟**：主源里恰有同 ID / 同通道 / 同微秒的帧 → 匹配成功但 Seek 到**错误的源数据**。
>
> 两个源录同一条总线时第二种并非理论风险。正确实现：`_registry.GetService(anchor.SourceId)`，
> 找不到该源时返回明确失败（「该证据的源不在当前 Trace 窗口中」），**不回退主源**。
> 必须有「非主源证据不得命中主源」的反向测试。

| `Origin` | 路由 |
|---|---|
| `Trace` | **不能走 4d 的 `EvidenceLocator`**（见下）。`Anchor` 为 null → `TargetGone`；`navigator()` 为 null → `NoHost`；否则 `TryNavigate(anchor, out failure)` → true = `Located`，false = `TargetGone(failure)` |
| `Uds` | `Anchor` 为 null → `TargetGone`（事务没有完整响应身份，§7.3）；否则 `context.PublishUdsEvidence(anchor with { Origin = Uds })` → 4d 定位 Trace 行；同时激活 `uds.session` 并选中该事务 → `Published` |
| `Nm` | 无帧坐标 → 激活 NM 面板，按 `(T, Type, EpisodeIndex)` 在事件表中查找并选中；找不到 → `TargetGone` |

> **每个分支都必须先判 `Anchor` 是否为空**（第四轮评审阻断 B）：§7.3 明确「UDS 事务四字段不全时不构造 Anchor，但**仍可 Handoff**」，§6.3 的 `context.IsUnresolved(evidence.Anchor!)` 会直接 NRE。`Anchor` 为 null 时：Trace/Uds → `TargetGone("该证据没有可定位的帧坐标")`；Nm 本来就不依赖 Anchor。**判空必须在 `IsUnresolved` 之前**。

> **为什么 `Trace` 不能复用 4d 的 locator（第三轮评审阻断 1，已核实源码）**：4d 的分派是 `EvidenceOrigin.Trace → LocateSignal`（`EvidenceLocator.cs:140-147`）——它的语义是「帧侧证据 → 选中**信号表**里的行」，是 2b 的 Signal↔Trace 联动方向。而 AI 链接要的是「回到**帧**」。两者方向相反，直接把 `Origin.Trace` 的证据发进去，结果是信号表高亮、Trace 列表纹丝不动——用户点链接看到的是「什么都没发生，但别的表格亮了一下」。
>
> 而且 4d 的 `resolveTrace` 解析的是工作台主区域的 `TraceViewModel` 实例，**不是 TraceViewer 窗口的 `TraceViewerViewModel`**。AI 链接要回到的是后者（TraceViewer 窗口的帧列表）。

**新增 `ITraceFrameNavigator`**（与 `ITraceViewHost` 同一宿主实现）：

```csharp
// Services/ChatTools/ITraceFrameNavigator.cs
/// <summary>
/// 「回到某一帧」的导航能力。与 ITraceViewHost 由同一个 TraceViewerViewModel 实现，
/// 但语义独立：Host 是给 AI 工具用的副作用，Navigator 是给证据链接用的跳转。
/// </summary>
public interface ITraceFrameNavigator
{
    /// <summary>
    /// 回到指定帧。返回 false 时 <paramref name="failure"/>
    /// 说明原因（帧不在缓冲 / 被过滤隐藏 / 已淘汰），**不跳到近似帧**。
    /// </summary>
    bool TryNavigate(EvidenceRef anchor, out string? failure);
}
```

> **实施修正（4e-1 已核实源码）**：TraceViewer 窗口**没有帧列表**——它只有
> 「监视列表」与「采样表」两个 Tab，两者都是**信号**维度（`TraceViewerView.xaml`
> 的 `WatchedSignals` / `SamplingRows`），没有逐帧的 DataGrid，也就不存在
> `SelectedEntry`。初稿写的「选中帧列表中的行」在 TraceViewer 窗口里无处落地。
>
> 因此 `TryNavigate` 的落点是**把播放位置 Seek 到该帧的时间戳**（并在匹配失败时
> 给出三种失败文案）。这仍是「回到那一帧」的正确语义——用户看到图表/监视值跳到
> 该时刻。若将来窗口真的加了帧表，只需在 `TryNavigate` 末尾补一行
> `SelectedEntry = target`，帧匹配逻辑不变。

实现复用 4d `LocateTrace` 已写好的**帧匹配与失败文案**（同 ID + 格式 + 通道 + 时间戳；「已淘汰」/「尚未收到」），只把落点从 `SignalViewModel` 换成播放位置。

**Uds 仍走 4d locator**：4d 的 `Origin.Uds → LocateTrace` 方向是对的（UDS 响应帧 → Trace 行），继续复用。

**机制**：`EvidenceLocator` 没有公开的「定位」方法——它**订阅** `WorkspaceContext.SelectedEvidenceChanged`，证据一变就自动定位（4d 改造后的形态）。所以 `EvidenceLinkResolver` 对 Uds 分支**不需要**拿 locator 的三委托，只调 `context.PublishUdsEvidence(...)`。这让 resolver 只依赖 `WorkspaceContext` + 可选的 `ITraceFrameNavigator`。

**代价**：Uds 分支拿不到「定位是否成功」——`EvidenceLocator` 把失败写进 `LocateFailureText` / `LastLocateFailure`，不返回。所以 Uds 的 `LinkOutcome.Published` 只表示「已发布证据」。Trace 分支有 `TryNavigate` 的布尔返回，能给精确结果。实施时若 Uds 也要精确结果，给 `EvidenceLocator` 加 `TryLocate(EvidenceRef, out string? failure)` 公开方法，而不是让 resolver 重写匹配。

### 6.3 unresolved（§13.2#14）

```csharp
// 顺序不能换：Anchor 可能为 null（§7.3 允许无响应帧的 UDS 事务 Handoff）。
if (evidence.Anchor is not { } anchor)
    return new LinkResult(LinkOutcome.TargetGone,
        "这条证据没有可定位的帧坐标（例如事务没有收到响应帧）");

if (context.IsUnresolved(anchor))
    return new LinkResult(LinkOutcome.StaleSource,
        $"这条证据的来源已卸载（{evidence.SourceId}），无法定位；重新加载源后可再次点击");
```

- 复用 `WorkspaceContext.Unresolved` 集合与 `MarkUnresolved`/`MarkResolved`。
- **不自动换主源**：总 spec §13.2#14 要求「重新定位后可恢复」，不是「自动切到别的源」。
- 恢复：源重新加载 → `MarkResolved` → 链接可再次点击成功。

> **共享光标不在本 spec 范围**：总 spec §13.2#14 原文同时提到「AI 证据链接**与共享光标**进入 unresolved」。共享光标（`WorkspaceContext.TimeCursorChanged`）在 2b 子 spec 的设计图里出现过，但**实际未实现**（`WorkspaceContext.cs` 只有 `SelectedEvidenceChanged`/`UnresolvedChanged`/`LocateFailureChanged`）。本 spec 只处理 AI 证据链接的 unresolved；共享光标的 unresolved 属 2b 欠账，不在此批。

### 6.4 NM 链接的边界

`NmSelected` 只有 `(T, Type, Subject, EpisodeIndex)`，没有原始帧坐标。定位依赖 NM 面板重新分析出同一份事件列表：

- trace 未重新加载、事件列表不变 → 定位成功。
- trace 已重载、事件列表变化 → `EpisodeIndex` 可能对不上 → `TargetGone`，显示「事件已不在当前分析结果中」，**不静默跳到近似行**。

---

## 7. 三入口接线

> **为什么是「三入口」而非总 spec §7.7 写的「Trace、NM、UDS、XCP」**：XCP 当前**没有 AI 入口，也没有「选中对象」概念**（`ViewModels/Xcp/` 下无 AI 相关代码；XCP 视图是实时测量面板，无行选中）。给 XCP 做 Handoff 需要先定义「XCP 选中什么」——这属于 XCP 领域的新设计，不是工作台集成的接线工作。本 spec 明确排除 XCP 入口，待 XCP 有选中语义后另立子项。

### 7.1 Trace

- Trace 视图工具栏加「在 AI 中分析」`RelayCommand`（`CanExecute = SelectedEntry != null`）。
- **选帧本身不 Handoff**：`SelectedEntry` 变化只走 2b 的 `WorkspaceContext` 定位；只有点这个按钮才创建快照并追加消息（§5.3 第 4 点）。
- 命令调 `HandoffCoordinator.FromTrace(selectedEntry, sessionService, dbcService)` → 构造 `HandoffEvidence(Origin: Trace, Anchor: EvidenceRef(Origin: Trace, ...))` → `aiVm.AcceptChatHandoff(...)`。
- 无 Trace 窗口时不可用（命令在 Trace 视图上，天然无入口）。

### 7.2 NM

- `InterpretNmEventInAi` / `SummarizeNmInAi` 改为：先构造 `HandoffEvidence(Origin: Nm, Selected: NmSelected(...))`，再 `AcceptChatHandoff`。
- 现有 `BuildNmEventAiPrompt` / `BuildNmSummaryAiPrompt` 的文本可保留作为消息正文，但**必须同时携带快照**——不能只有文本。

### 7.3 UDS

- `UdsLogAnalysisViewModel.Handoff` 改为投递给 `AiConversationViewModel`，**不再强制打开 TraceViewer 窗口**。
- 构造 `HandoffEvidence(Origin: Uds, Anchor: EvidenceRef(Origin: Uds, FrameIdRaw: tx.ResponseFrameIdRaw, ...))`。四个响应字段不全时（4d 的规则）不构造 Anchor，但**仍可 Handoff**（AI 可解读没有响应帧的事务），只是链接反查不可用。
- `TraceViewerChatHandoffService` 保留（TraceViewer 窗口内的旧入口仍可用），但改为委托给 `HandoffCoordinator`。

---

## 8. 测试策略

### 8.1 自动测试

| 测试类 | 覆盖 | 反向验证锚点 |
|---|---|---|
| `HandoffEvidenceTests` | record 不可变（`with` 不改原对象）；`EvidenceId` 幂等（同选中同 ID）；三入口字段正确 | 把 record 改 class + setter → 不可变断言红 |
| `AiConversationTests` | Handoff 只暂存不追加消息；发送时挂到**那一条** user 消息上（消息数不翻倍）；Handoff 后清空输入不发送 → 暂存一并清空；后续 Handoff 不改旧消息 `Evidence`；草稿确认保留；`BuildSystemMessage` 按序列出全部快照且不含禁止跨快照的措辞 | 改成 Handoff 即追加 → 消息数翻倍断言红；不清暂存 → 串味断言红；提示词改回单快照 → 列表断言红 |
| `TraceChatToolContextTests` | `GetFrames` 并入 `J1939VirtualFrames`；`RemoveWatchedSignal` 调到 `UnplotSignal`；无宿主时降级为安全默认值 | 去掉 J1939 并入 → 多帧信号查询断言红；去掉 Unplot → 撤曲线断言红 |
| `ChatSettingsMigrationTests` | 迁移后 `AiConversationViewModel` 上存在**面板级 27 个**绑定目标（24 顶层 + 2 `DataContext.Xxx` + `SetChatApiKeyInput`，反射逐项断言；消息项绑定不在本表） | 删任一成员 → 反射断言红 |
| `EvidenceLinkResolverTests` | Trace → `Located`（宿主 `TryNavigate` 返回 true）；无宿主 → `NoHost`；`Anchor` 为 null → `TargetGone`（**不得 NRE**）；Uds → `Published`；NM → 选中事件；unresolved → `StaleSource` 且不换主源；帧不在 → `TargetGone`；未知 ID → `UnknownEvidence` | 删 Anchor 判空 → 无响应帧用例 NRE 红；删 unresolved 检查 → 失效测试红；换主源 → 不换主源断言红 |
| `AiViewRegistrationTests` | `ai` 注册存在；`DefaultPlacement.Hidden` 不进默认骨架；菜单命令打开它 | 改回 Docked → 默认不显示断言红 |
| `EntryBaselineReconciliationTests`（扩充） | `openCommandByView["ai"]`；基线条数同步 | 删映射 → 守卫红 |
| `AppShellDockShellTests`（扩充） | `ai` 视图与 TraceViewer 窗口共享同一 `AiConversationViewModel` 实例（`BeSameAs`） | 工厂改 `new()` → 共享断言红 |
| `TraceChatToolContextTests` | 无 `ITraceViewHost` 时 `AddWatchedSignals` 仍改集合、不抛；有 host 时调用 `PlotSignal`/`RefreshFrameCounts` | 把 no-op 改成抛异常 → 无 host 测试红 |
| `TraceFrameNavigatorTests`（4e-1 复审 I1 补） | 精确帧匹配 → Seek 到该时间戳；空缓冲 → 失败且不 Seek；同 ID 同时间戳不同通道 → **不匹配**；标准 vs 扩展同数值 ID → **不匹配**；**非主源证据不得命中主源帧**；null 锚点 → 抛 | 删通道比较 → 红；删扩展位比较 → 红；改回 `_masterService` → 非主源用例红 |
| `AiDualHostTests`（advisor 补） | 真构造窗口 VM：Attach/Detach、ChatPanelContent 绑同一 VM、两处控件实例不同、XAML 资源运行时解析、发送按钮 `IsChatBusy` 状态 | 去掉 Attach → 红；去掉 Detach → 红；删 DataTrigger → 红 |
| `AppHostBuilderTests`（扩充，B1/I3 守卫） | 经 DI 构造的窗口 `_fileDialog`/`_hasher` 非 null；单例 `ConfirmReplaceDraft` 已安装；缺 AI 依赖时工厂 fail-fast | 工厂删 fileDialog → 红；删 hasher → 红；去掉组合根安装 → 红 |
| `TraceViewerUdsHandoffTests`（扩充，I2） | 窗口侧 `AcceptChatHandoff(payload)`：预填 + 切 Tab + 暂存证据 + 不发送；**选中事务进入快照**（不撞同一 ID）；草稿确认保留 | 改回 ReportSummary → 红 |
| `HandoffCoordinatorTests`（扩充） | 不同通道 → 不同 ID；未知子类型 → 抛 | 去掉通道参与哈希 → 红 |

### 8.2 测试纪律

- 只跑定向测试（`--filter`），**禁止全量**。
- 每个新测试必须「去掉修复就变红」。
- 改 `IChatToolContext` 实现归属后，必须跑既有 `Services.ChatTools` 全部测试 + `TraceViewerViewModel` 的 chat 相关测试。

### 8.3 人工验收（§13.2#6/#14）

| 步骤 | 预期 |
|---|---|
| Trace 选帧 → 「在 AI 中分析」→ 发送 | AI 拿到该帧证据；回答里的 `[[evidence:…]]` 可点击并**把 TraceViewer 的播放位置跳到该帧时刻**（窗口没有帧表，见 §6.2 实施修正；不是定位到信号表） |
| 连续 Handoff 两个不同事务 → 问「这两次 NRC 为什么不同」 | AI 能跨快照比较；回答里的引用分别指向两个不同 `EvidenceId` |
| `ai` 视图独立打开（无 TraceViewer 窗口）→ 让 AI 查 J1939 多帧报文信号 | **明确答「没有 J1939 重组数据」**，不是静默零命中。重组依赖窗口的 `_masterService`（`J1939Flow.cs:22,62`），无窗口即无虚拟帧——这是事实，不该假装能查到 |
| `ai` 视图独立打开 → 打开设置面板 | 面板完整（Provider 列表、Key 列表、模型输入框都在），不是空白 |
| 再选另一帧 → 再 Handoff | 新消息追加，旧消息的快照不变 |
| 关闭 trace 源 → 点击旧消息里的链接 | 显示「来源已卸载」，不跳到别的源 |
| 重新加载同一源 → 再点链接 | 定位成功 |
| 在 `ai` 视图里 Handoff，同时开 TraceViewer 窗口 | 两处看到同一对话；AI 工具可用（改监视列表生效） |
| 关掉 TraceViewer 窗口后在 `ai` 视图里让 AI 加监视列表 | 监视列表集合变化，图表在下次开窗时重绘 |
| 两处宿主同时可见：在一处输入文字 | 另一处同步显示；焦点留在正在打字的窗口（不被 `FocusTicket` 抢走） |
| 输入框有未发送草稿时点「在 AI 中分析」 | 弹 `ConfirmReplaceDraft` 确认；拒绝则保留原草稿 |

---

## 9. 风险与开放问题

### 9.1 已识别的风险

| 风险 | 影响 | 缓解 |
|---|---|---|
| `DefaultPlacement` 加第三值 | 无 switch 穷尽（已核）；但 `WorkspaceDockLayoutBuilder` 与 `AppShell.UnionMissingDockedViews` 的 `== Floating` 分支需扩展；序列化往返可能静默写错值 | 全仓搜 `DefaultPlacement`（12 个文件），补全两处分支与序列化往返测试（§3.4.1） |
| 单例对话 VM 跨宿主抢焦点 | 用户在一处打字，另一处的 `ChatInputFocusTicket` 触发抢焦点。已核实聚焦逻辑在 `TraceViewerViewChatPanel.xaml.cs:49` 硬绑 `ChatInputFocusTicket`，双宿主必然各监听一次 | 实施时验证；若出现，改为「仅活动宿主响应 FocusTicket」（给 `AiChatView` 加 `IsActiveHost` 依赖属性） |
| `ChatSettingsFlow` 迁移遗漏绑定 | 复用 XAML 的 20+ 个设置绑定落空，设置面板空白且无报错（WPF 静默失败） | 用 `ChatSettingsMigrationTests` 反射逐项断言**面板级 27 个**绑定目标存在（§5.1） |
| `Build` 加参数打断 21 处调用点 | 测试大面积编译失败，掩盖真实回归 | 用可选参数 + `aiVm == null` 不注册 `ai`；逐个核对「目录恰好 N 项」的断言 |
| **TraceViewer 显式工厂漏传既有可选依赖**（B1，实测发生过） | 「添加追踪…」不可用、会话 ContentHash 恒空、重定位失效——**全都不报错** | 工厂逐项 `GetRequiredService`；补 `_fileDialog`/`_hasher` 反射守卫；见 §10 批次修正 3 |
| **`TryNavigate` 固定用主源**（I1） | 非主源证据假阴性；主源有同坐标帧时 Seek 到错误数据 | 按 `anchor.SourceId` 解析；非主源反向测试 |
| **`ConfirmReplaceDraft` 只在 UDS 入口安装**（I3） | `ai` 视图无确认对话框；未来入口静默拒绝 Handoff | 组合根一次性安装 + 守卫测试 |
| `ChatMessages` 类型改造破坏既有 XAML 绑定 | `TraceViewerViewChatPanel.xaml` 大量绑定 | 实施时先读 XAML 全部绑定路径，保持字段名或同步改 |
| 工具从 `TraceViewerViewModel` 剥离后行为漂移 | `AddWatchedSignals` 的图表副作用丢失 | 用 `ITraceViewHost` 承接；既有 `ChatToolContextFlow` 的测试迁到 `TraceChatToolContextTests` |
| 入口基线漏同步 | 守卫红（会被发现，不是假绿） | §3.6 明确列出两处必改点 |

### 9.2 待实施时确认

1. `ChatMessageViewModel` 加 `Evidence` 属性后，`TraceViewerViewChatPanel.xaml` 的既有绑定是否全部不受影响（§5.2 已核：`Role`/`Content`/`IsUser`/`IsAssistant`/`IsToolLog`/`Tools`/`IsStreaming` 均保留）。
2. `TraceViewerViewChatPanel` 能否直接复用作 `AiChatView`（DataContext 类型从 `TraceViewerViewModel` 改为 `AiConversationViewModel` 后，XAML 里绑定的属性是否全部存在于新 VM）。**已定**：面板级 27 个全部迁入（§5.1），消息项 11 个留在 `ChatMessageViewModel`；实施时用 `ChatSettingsMigrationTests` 反射断言，不靠人工核。
3. `DefaultPlacement.Hidden` 与 `LayoutStateStore` 的序列化：已打开的 `ai` 视图恢复时不应被 Hidden 再次隐藏。
4. `ChatPanelTabIndex` 转发：TraceViewer 右侧 Tab 的「AI 对话」页保留后，`RightPanelSelectedIndex` 仍指向它。
5. ~~`_chatCts` 的 Dispose 语义变化~~ → **已升格为必做项**，见 §5.1「`_chatCts` 生命周期改造」与配套测试 `Closing_TraceViewer_Does_Not_Cancel_InFlight_Chat`。
6. **`BuildSystemMessage` 的窗口级依赖**：除 `ITraceViewHost` 已列的三项，还要确认 `Sources`（`_registry.Sources`，session 级 ✅）与 `NmPromptRules.BuildM1()`（静态，无依赖 ✅）不引入新的窗口依赖。
7. **`TraceViewerViewChatPanel.xaml.cs:49` 的聚焦逻辑**：`Loaded` 时硬绑 `ChatInputFocusTicket`。双宿主下需改为按 `IsActiveHost` 判定（§9.1 风险表）。
8. **`EvidenceLocator` 是否加 `TryLocate` 公开方法**：Uds 链接分支目前拿不到精确定位结果（§6.2）。若实施时发现 `Published` 语义不够用，加方法而不是重写匹配。

---

## 10. 批次切分

| 批 | 内容 | 验收 |
|---|---|---|
| **4e-1** | `HandoffEvidence` 模型 + `HandoffCoordinator` + `AiConversationViewModel` 抽出（含 `ChatSettingsFlow` 整体、`TraceChatToolContext`、`ITraceViewHost`、`ITraceFrameNavigator` 的**实现与注册**）+ TraceViewer AI 页改绑 + **`ai` 视图注册与菜单 + `DefaultPlacement.Hidden` 最小骨架处理** | §13.2#6 的「正确证据」+「不改写旧讨论」；**两处宿主共享同一 VM 的 `BeSameAs` 断言**（`AppShellDockShellTests`）；`ai` 视图默认不落骨架；**`TraceChatToolContext.CurrentTraceViewHost` 在开/关 TraceViewer 时正确置位/清空** |
| **4e-2** | 布局恢复路径跳过 `Hidden`（`UnionMissingDockedViews`）+ 入口基线同步（`openCommandByView["ai"]` + 条数） | 已打开的 `ai` 视图恢复后不被再次隐藏；入口基线守卫绿 |
| **4e-3** | 三入口接线（Trace/NM/UDS）+ `EvidenceLinkResolver` + unresolved | §13.2#6 全量 + §13.2#14 AI 部分 |

依赖顺序：4e-1 → 4e-2 → 4e-3。4e-1 是最大工作量（抽出对话 VM 与工具上下文）。

> **宿主注册归属（第四轮评审重要 5）**：`ITraceViewHost` 与 `ITraceFrameNavigator` 由**同一个** `TraceViewerViewModel` 实例实现，注册/注销都在 `AttachTraceViewHost` / `DetachTraceViewHost`（§2.2）。这两个接口**必须同在 4e-1 落地**——若 4e-1 只注册 Host、4e-3 才定义 Navigator，4e-3 就得回头改 4e-1 的注册代码，跨批接线悬空。`TraceChatToolContext.CurrentTraceViewHost` 是唯一取宿主的入口，`EvidenceLinkResolver` 与工具层都读它。

> **批次修正 1（评审第 2 轮）**：原切分把 `ai` 视图放在 4e-2，但 4e-1 的「共享同一 VM」验收需要两个宿主同时存在——只有 TraceViewer AI 页一个宿主时无法证明共享。现把 `ai` 视图注册与菜单并入 4e-1。
>
> **批次修正 2（评审第 3 轮，重要 7）**：`DefaultPlacement.Hidden` **不能**留在 4e-2。4e-1 里 `ai` 视图一旦以 `Docked` 形态注册，就会落进默认骨架——4e-1 结束时的验收状态是「AI 视图默认可见」，而 spec 要求默认收起。所以 4e-1 必须同时交付 `Hidden` 枚举值 + `WorkspaceDockLayoutBuilder` 跳过它的最小处理；4e-2 只负责**布局恢复路径**（`UnionMissingDockedViews` 跳过 `Hidden`）与入口基线——那是「已打开的视图恢复后不被再次隐藏」这一独立问题。

> **批次修正 3（4e-1 复审阻断 B1——最容易踩的坑）**：`TraceViewerViewModel` 的 ctor 有
> **多个可选参数**。若把它从 `AddTransient<TraceViewerViewModel>()` 改成显式工厂，
> **必须显式传入全部既有可选依赖**，否则它们会静默落回 null 兜底：
>
> | 依赖 | 漏传后果 |
> |---|---|
> | `IFileDialogService` | 「添加追踪…」永远提示服务不可用（`SourceFlow.cs:52`） |
> | `IAscContentHasher` | 手动保存的 `.tmtrace` 里 `ContentHash` 恒为空，文件移动后 SHA-256 重定位失效 |
> | `IAscLocator` | 同上（重定位路径） |
> | `TraceSessionSnapshotBuilder` | 会话快照构建退化 |
> | `J1939ReassemblyService` | 每窗口自建实例，与注册单例不同源 |
>
> **这些都不会报错，只会静默退化。** 因此：显式工厂必须逐项 `GetRequiredService`，
> 并补「DI 构造的窗口确实拿到了对话框/哈希器」的守卫测试（读私有字段或调真实路径）。
> MS DI 的隐式构造在这里是「能填就填、填不了留 null」——这正是要用显式工厂的原因，
> 但代价是必须自己列全依赖。

---

## 11. 明确不做

- 多源、绿蓝锚点、J1939 离线重组/TP 注解、NM 分析——引用既有 spec。
- **AI Provider/Key 设置的「新功能」**——不改 Provider 协议、不新增多 Key 策略、不改设置面板的交互设计。**但 `ChatSettingsFlow` 的既有成员必须随对话一起迁入 `AiConversationViewModel`**（§5.1），否则复用 XAML 的 20+ 个绑定全部落空。这是「搬家」不是「改功能」。
- 「静默」AutoConfirm——保持现有行为，不被 Handoff 规则误伤（§7.7）。
- 现有建议按钮点击即发送——不属于 Handoff，不改。
- Trace → UDS 反查、请求帧定位——4d 已明确不做。
- AI 回答里自由文本的全局搜索定位——只做受控标记。
- **打开第二份无来源文本报告**——§7.7 明确要求证据链接定位原视图，不另开报告；本 spec 的链接只做反查（§6）。
- **XCP 的 Handoff 入口**——XCP 无选中语义，需先做领域设计（§7 开头）。
- **共享光标的 unresolved**——2b 欠账，`WorkspaceContext` 尚未实现 `TimeCursorChanged`（§6.3 注）。
