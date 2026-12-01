# UDS 领域子 spec

- 日期：2026-12-01
- 状态：**草案，待评审**
- 上级：`2026-11-29-canoe-workspace-design.md`（总 spec）
- 目标项目：`peakcan-host`
- 负责总 spec §12.2 第 4 批的 UDS 部分：UDS 面板迁入工作区、组合关闭动作、在线事务证据定位
- **不覆盖**：AI Handoff（`2026-11-29-workspace-traceviewer-nm-ai-design.md`）；UDS 协议栈本身（`2026-06-22-uds-diagnostic-stack-design.md`）

> 本文所有「现状事实」均于 2026-12-01 回源码核实，对应 commit `ed844ea1`。
> 行号在实施前需重新核对。

## 1. 范围与依赖

### 1.1 本子 spec 负责

| 项 | 内容 |
|---|---|
| 视图迁移 | `UdsWindow` 的 6 个 Tab 拆为工作区视图；删除旧窗口 |
| 组合关闭 | 关闭最后一个 `uds.*` 视图时停止 5 类在途工作 |
| 在线事务模型 | 新造 UDS 事务追踪，把请求/响应关联回原始 CAN 帧 |
| 证据定位 | 选中 UDS 事务 → Trace 定位到请求首帧（单向） |

### 1.2 依赖

- 总 spec §4（View Registry / Dock Controller / Context）、§6（全局测量）、§7.1（证据引用）、§9.3（独立与浮动）。
- `2026-11-29-workspace-trace-replay-signal-design.md` 已落地的证据基础设施：`EvidenceRef`、`EvidenceLocator`、`WorkspaceContext`。
- 3b 已落地的 `GlobalMeasurementCoordinator` 与 `WriteGate`（`uds.testerpresent` / `uds.flash` 已是参与者）。
- 停靠骨架（第 1 批，commit `6bed89ae`）与 2a/2b/2c。

### 1.3 批次边界

本子 spec 只认领总 spec §12.2 第 4 批的 **UDS 部分**。AI Handoff 的验收项（§13.2#6、#14 的 AI 部分）不在本批——本批只提供它们将来要用的证据模型。

## 2. 现状事实（2026-12-01 回源码核实）

### 2.1 UDS 现在是独立窗口

| 事实 | 位置 |
|---|---|
| `UdsWindow.xaml`，956 行，6 个 Tab | `Windows/UdsWindow.xaml` |
| Tab 顺序：DID / 例程 / DTC / 刷写 / 通信参数 / 日志分析 | 同上，`TabItem Header=` |
| `UdsViewModel` 编排 6 个面板，DI 单例 | `ViewModels/Uds/UdsViewModel.cs:18-54` |
| 关窗停 5 项在途工作 | `Windows/UdsWindow.xaml.cs:119-134`（`OnWindowClosed`） |
| 刷写中关窗需确认 | `Windows/UdsWindow.xaml.cs:75-88`（`OnClosing`） |
| 会话/安全/TesterPresent 在主窗口状态栏常驻 | `AppShell.xaml:224-245` |

**关窗时停的 5 项**（`OnWindowClosed` 的调用序列）：

1. `Session.StopForWindowClose()` —— 停 TesterPresent + 失效安全等级
2. `Flash.StopForWindowClose()` —— 取消在途刷写（原生 DLL 句柄由其 `finally` 按 `Detach→Client→IsoTp→DllKey` 顺序释放）
3. `Dtc.StopForWindowClose()` —— 取消在途 DTC 读取，保留已显示数据
4. `LogAnalysis?.StopForWindowClose()` —— 取消离线分析并丢弃报告
5. `Params.StopPolling()` —— 停通信参数 2Hz 轮询

### 2.2 入口基线

`docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json` 里两条 `pending`：

```
cmd:ShowUds   → newLocation: view:uds.online, currentLocation: window:Uds
window:Uds    → newLocation: view:uds.online, currentLocation: window:Uds
```

`view:uds.online` 从未实现过。本批把它改成本文 §3 定义的 6 个视图 ID。

### 2.3 证据模型现状

`Workspace/Context/EvidenceRef.cs` 是唯一证据值对象：

```csharp
public sealed record EvidenceRef(
    string SourceId, ushort ChannelHandle, ulong TimestampMicroseconds,
    string ViewInstanceId, uint? FrameIdRaw = null, bool? FrameIsExtended = null,
    string? MessageName = null, string? SignalName = null);
```

`EvidenceLocator` 只认 Trace 与 Signal 两个参与者（`LocateTrace` / `LocateSignal`）。**没有任何 UDS 分支。**

### 2.4 在线 UDS 没有事务模型

| 事实 | 位置 |
|---|---|
| 在线日志是纯文本 | `UdsLogLine(string Timestamp, string Level, string Message)` |
| `IsoTpLayer.MessageReceived` 只给重组后的字节，无帧身份 | `Core/Uds/IsoTp/IsoTpLayer.cs:199` |
| 离线有事务模型，但在线没有 | `Core/Analysis/Uds/UdsOfflineTransaction.cs` 只服务于 ASC/BLF 分析 |

**这是本批最大的新造件。** §13.2#3 的「UDS 证据定位原始帧」在现状下无法实现——没有东西能把「这条 UDS 请求」对回「哪一帧 CAN」。

### 2.5 窗口级状态在视图结构下失去意义

| 成员 | 现状 | 拆分后 |
|---|---|---|
| `UdsViewModel.LogAnalysisTabIndex = 5` | 硬编码 Tab 索引 | 无意义 |
| `UdsViewModel.TransportParamsTabIndex = 4` | 同上 | 无意义 |
| `UdsViewModel.IsOnlineTab` / `IsLogAnalysisTab` | 控制窗口内控件可见性 | 无意义 |
| `UdsWindowLayoutTests` | 按 XAML 实际顺序核对索引常量 | 随窗口一起删 |

这些属性在 `UdsWindow.xaml` 里被引用 6 处，在 `.cs` 与测试里被引用共 23 处。

## 3. 视图注册项

### 3.1 注册表

| 视图 ID | 标题 | 能力位 | 实例策略 | 默认位置 | MenuOrder |
|---|---|---|---|---|---|
| `uds.session` | 诊断会话 | `Online \| Write` | Single | 主区域 | 80 |
| `uds.did` | DID | `Online \| Write` | Single | 主区域 | 81 |
| `uds.routine` | 例程 | `Online \| Write` | Single | 主区域 | 82 |
| `uds.dtc` | DTC | `Online \| Write` | Single | 主区域 | 83 |
| `uds.flash` | 刷写 | `Online \| Write` | Single | 主区域 | 84 |
| `uds.logAnalysis` | 日志分析 | `Offline \| ReadOnly` | Single | 主区域 | 85 |

> **MenuOrder 取值说明**：现有目录已占用 10/20/30/40/45/50/60/65/70（`WorkspaceViewCatalog.cs`）。UDS 一族取 80 起，排在现有全部视图之后，不挤占既有顺序。

**为什么全是 Single**：`UdsViewModel` 及其 6 个面板 VM 都是 DI 单例，共享同一个 `IsoTpLayer` 与同一个 `UdsClient`。多实例在协议层就站不住（两个视图会争同一个 CAN ID 的响应）。总 spec §4.3 已规定「其他视图默认单实例」。

**为什么 `uds.session` 是 `Write`**：它能切诊断会话、做安全访问、开 TesterPresent——全都写 ECU。

**为什么 `uds.logAnalysis` 是 `Offline | ReadOnly`**：它读 ASC/BLF 文件，零总线写路径。

### 3.2 通信参数不单独成视图

`TransportParamsViewModel` 是只读的 P2/P2*/STmin/BS/N_Bs/N_Cr/CAN ID 观测面板，依附于在线诊断栈。拆成独立视图会让用户以为它能离线用。**保留为 `uds.session` 视图内的一个只读区块**，`StartPolling` / `StopPolling` 的时机随 `uds.session` 视图的挂载/卸载。

### 3.3 复合入口

原来一个窗口切 6 个 Tab，现在 6 个视图。用户不该每次手动摆 6 个。

新增菜单命令「打开 UDS 诊断」（`cmd:ShowUds` 的替代），一次打开常用组合：`uds.session` + `uds.did` + `uds.dtc`，按默认 Tab 顺序叠成一组。其余三个（例程 / 刷写 / 日志分析）由视图菜单单独打开。

**「常用组合」的判定**：会话是控制面、DID 与 DTC 是最高频的两个读取面。例程与刷写是低频高危操作，不该在「打开诊断」时自动出现；日志分析是离线功能，与在线诊断无关。

### 3.4 入口基线改写

`entry-map.json` 的两条 `pending` 条目改写：

| oldEntryId | newLocation（改前） | newLocation（改后） |
|---|---|---|
| `cmd:ShowUds` | `view:uds.online` | `view:uds.session`（复合入口，见 §3.3） |
| `window:Uds` | `view:uds.online` | `view:uds.session` |

同时 `migrationStatus` 由 `pending` 改 `migrated`。新增的 5 个视图（`uds.did` 等）不是「旧入口」，它们是从同一个窗口拆出来的子页签，在 `entryKind: nested` 下各记一行。

## 4. 在线事务模型

### 4.1 目标

把「一次 UDS 请求-响应」变成一条可引用的记录，带原始 CAN 帧身份，供证据定位使用。

### 4.2 抓帧位置：`IsoTpSinkAdapter` 旁路

```csharp
public void OnFrame(CanFrame frame)
{
    // 旁路：只读 PCI 高 4 位判帧类型，不做任何重组。
    // SF(0x0) 与 FF(0x1) 是新消息的开头，记下它的身份。
    _tracker?.ObserveFrame(frame);
    try { _isoTp.ProcessFrame(frame); }
    catch (ArgumentException ex) { /* 原逻辑不变 */ }
}
```

**为什么不改 `IsoTpLayer` 的契约**：`MessageReceived(byte[])` 的签名被全部 UDS 消费者依赖。改成 `MessageReceived(byte[], CanFrame)` 会波及 Core 层的每一个测试与调用点。适配器只读首字节高 4 位（ISO 15765-2 §9.2 的 PCI 编码），职责仍然很窄——**它不重组、不缓存、不判断完整性**。

**已知限制（必须写进 UI 文案）**：多帧请求由 FF + N×CF 组成，本模型记的是**首帧**身份。用户定位到的是这条请求的第一帧，不是全部帧。这是正确语义（「这条 UDS 请求从这一帧开始」），但界面要说清楚，否则用户以为只收到一帧。

### 4.3 事务追踪器

新类型 `Services/Uds/UdsTransactionTracker.cs`：

```csharp
public enum UdsTransactionState
{
    Pending,            // 请求已发，响应未到
    Completed,          // 收到正响应
    NegativeResponse,   // 收到 0x7F 否定响应
    Orphan,             // 响应无对应请求（或请求已超时被清理）
}

public sealed record UdsTransaction(
    int Index,                          // 1 起，报告内唯一序号
    byte RequestSid,
    string RequestName,                 // 中文，如「读取 DID 0xF190」
    ulong RequestTimestampMicroseconds,
    ushort RequestChannelHandle,
    uint RequestFrameIdRaw,
    bool RequestFrameIsExtended,
    UdsTransactionState State,
    ulong? ResponseTimestampMicroseconds = null,
    uint? ResponseFrameIdRaw = null,
    byte? NegativeResponseCode = null);
```

**配对规则**：

1. `MessageReceived` 的 payload 首字节 `sid`。
2. `0x40 ≤ sid ≤ 0x7E` 或 `sid == 0x7F` → 响应。`sid == 0x7F` 时第二字节是原请求 SID，第三字节是 NRC。
3. 其余 → 请求。
4. 请求 → 新建 `Pending` 事务，带上刚观测到的帧身份。
5. 响应 → 配对到**最早的**匹配 `Pending` 事务（按请求 SID 匹配；`0x7F` 用第二字节）。闭合它。
6. 无匹配 → 新建 `Orphan` 事务（只有响应侧数据）。
7. `Pending` 超过 **5 秒**未闭合 → 标 `Orphan` 并在 UI 上注明「响应超时」。

**为什么 5 秒**：UDS 的 P2 默认 50 ms、P2* 默认 5000 ms（ISO 14229-2）。5 秒是 P2* 的上界，超过它 ECU 已按协议放弃。

### 4.4 生命周期与容量

**常驻，环形缓冲 5000 条。** 超出丢最旧。

理由：用户随时能回溯最近的诊断；内存有硬上限（每条事务约 100 字节，5000 条约 500 KB）。与 `TraceViewModel.MaxRows`（默认 5000）同思路。

追踪器挂在 `IsoTpSinkAdapter` 上，后者是 DI 单例且常驻挂载——所以「常驻」不需要额外机制。

**`IsoTpSinkAdapter` 是诊断类 sink**（`IMeasurementSink` 的分类守卫已钉住这一点，见 `MeasurementSinkClassificationTests`）：全局 Stop 关闭采集门时它继续接收，这是正确的——UDS 诊断必须能在「停止采集」后工作。

### 4.5 证据发布

选中一条事务 → 发布 `EvidenceRef`：

```csharp
new EvidenceRef(
    SourceId: <实时会话 ID>,
    ChannelHandle: tx.RequestChannelHandle,
    TimestampMicroseconds: tx.RequestTimestampMicroseconds,
    ViewInstanceId: <发布者视图实例>,
    FrameIdRaw: tx.RequestFrameIdRaw,
    FrameIsExtended: tx.RequestFrameIsExtended)
```

**不扩 `EvidenceRef` 的字段。** 现有字段已足够表达「哪一帧」；`TransactionRef` 是本视图内部的关联键，不需要跨视图传播——Trace 收到后只需要跳到那一帧。

**必须改 `EvidenceLocator`。** 现有分支条件（`EvidenceLocator.cs:87-94`）是：

```csharp
if (evidence.SignalName is not null) { LocateTrace(evidence); return; }
LocateSignal(evidence);
```

即「有 `SignalName` → 去 Trace 补全并定位；否则 → 去 Signal 定位」。

**UDS 证据没有 `SignalName`，会被送进 `LocateSignal`**——空转，用户点了没反应且不报错。

**不能简单改成「有帧引用就 LocateTrace」**：Trace 自己发布的证据也是 `SignalName == null` 且 `FrameIdRaw != null`（`TraceSelectionPublisher.cs:48-54`），按那个判据会把 Trace 证据送进 `LocateTrace`，**改变既有行为**（现状下 Trace 的选中只驱动 Signal，不回定位自己）。

**正确做法：加一个显式的来源标记，而不是靠字段组合猜。**

`EvidenceRef` 新增可选字段 `EvidenceOrigin`（枚举：`Trace` / `Signal` / `Uds`，默认 `Trace` 保持既有构造点不变）。定位器改为按 origin 分派：

| `Origin` | 去向 |
|---|---|
| `Signal` | `LocateTrace`（补全信号 → 帧），现状行为 |
| `Trace` | `LocateSignal`，现状行为 |
| `Uds` | **`LocateTrace`（新增）**——UDS 已带完整帧身份，无需补全 |

**默认值必须是 `Trace`**：既有两个发布者里 `TraceSelectionPublisher` 不传新字段（默认 `Trace`，行为不变），`SignalSelectionPublisher` 显式传 `Signal`。这样既有测试构造点零改动。

**这是一处对既有代码的修改。** 实施时必须补：
- Signal 证据的回归测试（origin = Signal 仍走 `LocateTrace`）
- Trace 证据的回归测试（origin = Trace 仍走 `LocateSignal`，不回定位自己）

## 5. 组合关闭动作

### 5.1 触发条件：最后一个 `uds.*` 视图关闭

关掉 `uds.did` 但 `uds.dtc` 还开着 → **不停**。
关掉最后一个 `uds.*` → 停 5 项（§2.1 的清单）。

**为什么不是「关任一个就停」**：工作区里 UDS 是 6 个独立视图。用户只想关掉不用的 DID 页，结果 TesterPresent 被断了——那是误伤。现有窗口的「关窗 = 关整个诊断面」语义，前提是「一个窗口 = 整个诊断面」，这个前提在视图结构下不成立。

### 5.2 实现挂点

`ViewDescriptor` 新增可选 `Action? OnLastInstanceClosed`。`WorkspaceViewController` 在移除实例后判定：若该实例的类型 ID 以 `uds.` 开头，且目录中已无其他 `uds.*` 实例存活，则调用它。

**这是本批对视图目录的唯一结构改动。** 总 spec §4.1 的「骨架批次豁免」允许关闭策略暂不放进目录；本批把 UDS 这一族的关闭语义放进去，是解除该豁免的第一步。其余视图仍走既有路径，不做一次性迁移。

### 5.3 刷写确认

现有 `UdsWindow.OnClosing` 在刷写中弹确认框。视图结构下：

- **关闭 `uds.flash` 视图本身**：不确认。刷写继续跑（它在 `uds.flash` 之外也有状态，主窗口状态栏能看到）。
- **关闭最后一个 `uds.*` 视图**：确认。文案沿用现有「刷写进行中，关闭诊断会立即中止正在进行的刷写…」。
- **主窗口退出级联**：跳过确认（现有 `ShouldSkipCloseConfirm` 逻辑保留）。

### 5.4 5 项的停止顺序

沿用现有顺序（会话 → 刷写 → DTC → 日志分析 → 通信参数轮询）。理由：会话先失效能防止晚到的 0x27 握手把「已解锁」写回共享单例；刷写次之（它有原生句柄要释放）；其余是取消类操作。

## 6. 可用性矩阵

| 动作 | 在线（已连接） | 在线（未连接） | 日志分析 |
|---|---|---|---|
| 读 DID | 是 | 否（按钮置灰 + 说明） | 不适用 |
| 写 DID | 是 | 否 | 不适用 |
| 例程控制 | 是 | 否 | 不适用 |
| 读 DTC | 是 | 否 | 不适用 |
| 刷写 | 是 | 否 | 不适用 |
| 切会话 / 安全访问 / TesterPresent | 是 | 否 | 不适用 |
| 通信参数观测 | 是（2Hz 轮询） | 显示占位符 | 不适用 |
| 打开 ASC/BLF | 不适用 | 不适用 | 是 |
| 事务 → Trace 定位 | 是 | 否（无实时源） | 否（离线事务不走本模型） |
| 全局 Stop 停止本视图的工作 | 停 TesterPresent / 刷写（已是参与者） | — | 停分析 |

**未连接时全局 Start 的行为**：`uds.session` / `did` / `routine` / `dtc` / `flash` 都要求在线，未连接时它们的操作按钮置灰。但**视图本身仍可打开**——用户需要看到「未连接」的明确说明，而不是菜单里没有这个视图。

## 7. 共享上下文与本地状态

### 7.1 发布

| 事件 | 发布者 | 订阅者 |
|---|---|---|
| 选中 UDS 事务 → `EvidenceRef` | 各 `uds.*` 视图（选中一行时） | `WorkspaceContext` → `EvidenceLocator` → Trace |

### 7.2 不共享的本地状态

- 各面板的表格滚动位置、列宽、过滤文本、选中行 —— 视图本地。
- `uds.logAnalysis` 的报告、证据表、筛选 —— 视图本地（离线数据与实时无关）。

### 7.3 与全局测量的关系

`uds.testerpresent` 与 `uds.flash` 已经是 `GlobalMeasurementCoordinator` 的参与者（3b 落地）。本批**不重复定义**它们的停止入口，只在视图关闭时额外调一次 `StopForWindowClose`——两者幂等，重复调用无副作用。

**两套入口的关系必须写清**：全局 Stop 是「用户主动停止全部采集」，视图关闭是「用户不再看这个面板」。前者停得更彻底（含记录、回放等），后者只停 UDS 自己的在途工作。

## 8. 错误状态与危险操作

| 场景 | 行为 |
|---|---|
| 未连接时打开 `uds.did` | 视图正常打开，操作按钮置灰，显示「未连接，无法读取」 |
| 事务响应超时（>5s） | 该事务标 `Orphan`，UI 显示「响应超时」；不删除 |
| 响应无对应请求 | 建 `Orphan` 事务，UI 单列，不混进正常事务 |
| 刷写中关闭 `uds.flash` | 不确认，刷写继续；主窗口状态栏仍显示刷写中 |
| 刷写中关闭最后一个 `uds.*` | 确认框，文案同现状 |
| 主窗口退出级联 | 跳过确认（现有 `ShouldSkipCloseConfirm`） |
| 定位到已被环形缓冲淘汰的事务 | 事务已不在列表里，无法选中，无需处理；若证据已发布后被淘汰，Trace 仍能定位（证据自带帧身份） |

## 9. 验收映射

### 9.1 自动测试

| 项 | 测试 |
|---|---|
| 6 个视图注册且能力位正确 | `Workspace/ViewCatalogUdsTests` |
| 入口基线 `uds.online` 已无残留 | `Workspace/EntryBaselineReconciliationTests`（既有，加断言） |
| 事务配对：请求→正响应 | `Services/Uds/UdsTransactionTrackerTests` |
| 事务配对：请求→否定响应（NRC） | 同上 |
| 事务超时转 Orphan | 同上（用可控时钟） |
| 响应无请求 → Orphan | 同上 |
| 环形缓冲淘汰最旧 | 同上 |
| 多帧请求只记首帧身份 | 同上 |
| 选中事务发布正确 `EvidenceRef`（origin = Uds） | `Workspace/UdsEvidencePublishTests` |
| Signal 证据仍走 `LocateTrace`（回归） | `Workspace/EvidenceLocatorTests`（既有，加断言） |
| Trace 证据仍走 `LocateSignal`，不回定位自己（回归） | 同上 |
| 关 `uds.did` 但 `uds.dtc` 还在 → 不停 | `Workspace/UdsViewCloseTests` |
| 关最后一个 `uds.*` → 停 5 项 | 同上 |
| 刷写中关最后一个 → 确认 | 同上（复用 `IMessageBoxPrompt` 替身） |
| 刷写中关 `uds.flash` 本身 → 不确认 | 同上 |
| 移动视图后表格状态不重置 | `Workspace/UdsViewMoveTests`（§13.2#2 的 UDS 子项） |

### 9.2 真实 WPF 操作验收

1. 打开「UDS 诊断」复合入口，`uds.session` + `uds.did` + `uds.dtc` 三个视图出现且可并排拖动。
2. 连接 ECU，读一个 DID，选中该事务 → Trace 跳到对应请求帧（§13.2#3 的 UDS 子项）。
3. 把 `uds.did` 拖成浮动再停回，DID 表格的滚动位置与选中行不重置（§13.2#2）。
4. 开 TesterPresent，关闭 `uds.did`（`uds.session` 还开着）→ TesterPresent 仍在跑。
5. 再关闭 `uds.session`（最后一个 `uds.*`）→ TesterPresent 停止，主窗口状态栏徽章消失。
6. 刷写中关闭最后一个 `uds.*` → 弹出确认框；点「否」刷写继续。

### 9.3 本批不认领

| §13.2 | 原因 |
|---|---|
| **#3 的 Trace→UDS 反向** | 从一帧 CAN 反查它属于哪条 UDS 事务，需要反向索引且多帧归属会变，属独立工作量 |
| **#6 / #14 的 AI 部分** | 属 AI Handoff 子 spec；本批只提供证据模型 |
| **#2 的 XCP 子项** | 属第 5 批 |
| **日志分析的数据来源与资源恢复** | 属工作区批次（总 spec §8 完整实现） |

## 10. 决策记录

| 决策 | 选择 | 理由 | 代价 |
|---|---|---|---|
| **A：范围** | 在线 5 个 Tab + 组合关闭；日志分析单列 | 日志分析是离线功能（读 ASC/BLF），与在线诊断的数据来源、资源恢复不同；混在一起会把「文件指纹」的设计摊薄 | 离线视图本批只有壳，资源恢复要等工作区批次 |
| **B：证据模型** | 在线建事务模型（本批做） | §13.2#3 的正解；AI Handoff 也依赖它 | 本批最大的新造件 |
| **C：抓帧位置** | `IsoTpSinkAdapter` 旁路读 PCI | 不动 Core 层 `MessageReceived(byte[])` 契约（它被全部 UDS 消费者依赖） | 适配器要知道 ISO-TP 帧格式（只读 PCI 高 4 位） |
| **C2：定位分派** | `EvidenceRef` 加 `Origin` 枚举 | 靠「有无 SignalName」猜来源会把 UDS 送错分支；靠「有无 FrameIdRaw」猜会改变 Trace 既有行为。显式标记是唯一不破坏现状的办法 | `EvidenceRef` 是共享值对象，加字段要保证默认值兼容所有既有构造点 |
| **D：关闭触发** | 最后一个 `uds.*` 视图关闭时才停 | 多视图下「关任一个就全停」会误伤 | 需要在 `ViewDescriptor` 加关闭钩子，解除总 spec §4.1 的骨架批次豁免 |
| **E：旧窗口** | 直接删除 `UdsWindow` | 不留双真相源 | 回退粒度粗；23 处引用 + 2 个测试文件要一并处理 |
| **F：事务容量** | 常驻，环形缓冲 5000 条 | 可回溯 + 内存有上限 | 超出后最旧的事务不可见（证据已发布的不受影响） |
| **G：会话视图命名** | `uds.session` | 它装会话切换/安全访问/TesterPresent，是诊断会话的控制面 | 通信参数也在这个视图里，名字略窄 |

## 11. 实施风险

| 风险 | 说明 |
|---|---|
| **`UdsViewModel` 的窗口级状态要清理** | `LogAnalysisTabIndex` / `TransportParamsTabIndex` / `IsOnlineTab` / `IsLogAnalysisTab` 在视图结构下无意义，但被 23 处引用。删除时要连带改 `UdsWindowLayoutTests`（该测试按 XAML 顺序核对常量） |
| **6 个视图共享 1 个单例 VM** | 视图的挂载/卸载不等于 VM 的生命周期。`Params.StartPolling` 现在挂在窗口的 `DataContextChanged`，要改挂到 `uds.session` 视图的挂载 |
| **`IsoTpSinkAdapter` 新增依赖** | 它现在只依赖 `IsoTpLayer` + logger。加 `UdsTransactionTracker` 后要保证可选（null = 不追踪），否则既有测试构造点全要改 |
| **`EvidenceRef` 是共享值对象** | 加 `Origin` 字段影响 `WorkspaceContext`、`EvidenceLocator` 与全部发布者。默认值必须是 `Trace`（既有 Trace 发布者的隐含语义），`SignalSelectionPublisher` 要显式改传 `Signal`。改错会让 Signal→Trace 联动静默失效 |
| **删除窗口影响 90 处引用** | `grep UdsWindow` 命中 22 个文件（含测试）。需要逐个确认是「构造窗口」还是「引用类型名」 |
| **`UdsLogAnalysisView.xaml` 已存在** | 日志分析视图的 XAML 是现成的（`Views/UdsLogAnalysisView.xaml`），但它现在是 `UdsWindow` 里的一个 Tab 内容，不是独立视图。需要改成可独立承载 |

## 12. 明确不做

- Trace → UDS 反查（从帧推事务）
- 通信参数独立视图
- 日志分析的数据来源、文件指纹、恢复策略（工作区批次）
- AI Handoff（独立子 spec）
- `view:uds.online` 的向后兼容别名（该 ID 从未实现）
- UDS 协议栈本身的行为变更（本批只做外壳与证据，不改 `UdsClient` / `IsoTpLayer` 的协议逻辑）
- `UdsWindow` 的双入口共存
