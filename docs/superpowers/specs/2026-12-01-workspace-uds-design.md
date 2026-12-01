# UDS 领域子 spec

- 日期：2026-12-01
- 状态：**第二轮草案（已按 fable 审核修订），待用户评审**
- 上级：`2026-11-29-canoe-workspace-design.md`（总 spec）
- 目标项目：`peakcan-host`
- 负责总 spec §12.2 第 4 批的 UDS 部分：UDS 面板迁入工作区、组合关闭动作、在线事务证据定位
- **不覆盖**：AI Handoff（`2026-11-29-workspace-traceviewer-nm-ai-design.md`）；UDS 协议栈本身（`2026-06-22-uds-diagnostic-stack-design.md`）

> 本文所有「现状事实」均于 2026-12-01 回源码核实，对应 commit `886e9d7a`。
> 行号在实施前需重新核对。

### 修订记录

| 日期 | 变更 | 触发 |
|---|---|---|
| 2026-12-01 | 初稿 | 总 spec §12.2 第 4 批界定 |
| 2026-12-01 | **按 fable 审核修订**：抓帧位置从「适配器旁路最近一帧」改为「`IsoTpLayer` 两个并行事件」（原方案拿不到请求帧、多帧串线、在 CAN-ID 过滤之前）；NRC 0x78 单独建模；超时改读运行时 P2* 并加调度；刷写栈纳入追踪；关闭机制改为补完既有 `ViewClosePolicy`/`DomainStop` 而非新加 `Action`；补事务列表归属、控件归属清单、保存边界、退出路径、定位失败语义；修正基线 SHA 与引用计数 | fable 审核：5 Blocking / 8 Important / 3 Minor，判定「不能进 writing-plans」 |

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

### 3.2a 事务列表放在哪个视图（审核 Important）

**原 spec 的缺口：定义了 `UdsTransaction` 模型，但没说它显示在哪、谁发布证据。**

事务列表**放进 `uds.session` 视图**，作为该视图下半部的第二个区块（上半部是会话/安全/TesterPresent 控制，下半部是通信参数与事务列表）。

**为什么放 `uds.session` 而不是新开一个视图**：
- 事务列表是「诊断面发生了什么」的全局视图，不属于任何一个功能 Tab（DID 的事务和 DTC 的事务在同一个时间轴上）。
- 单开一个 `uds.transactions` 视图会让视图数变成 7 个，且它永远和 `uds.session` 一起用，没有独立存在的场景。

**选中链路**：

| 环节 | 实现 |
|---|---|
| 控件 | `uds.session` 视图内的 `DataGrid`，绑定 `UdsViewModel.Transactions`（`ObservableCollection<UdsTransaction>`，环形缓冲的镜像） |
| 选中属性 | `UdsViewModel.SelectedTransaction`（`UdsTransaction?`） |
| 发布者 | 新增 `Workspace/Context/UdsSelectionPublisher`，订阅 `UdsViewModel.SelectedTransaction`，发布 `EvidenceRef(Origin: Uds, FrameIdRaw: tx.RequestFrameIdRaw, ...)` |
| 生命周期 | 与 `uds.session` 视图实例绑定；视图移除时退订（同 `TraceSelectionPublisher` 的模式） |

**`uds.session` 视图内部的布局**（自上而下）：

1. 会话切换（默认/扩展/编程）× 安全访问按钮 × TesterPresent 开关
2. 通信参数只读区块（P2/P2*/STmin/BS/N_Bs/N_Cr/CAN ID）
3. **事务列表**（新增，本批）
4. 共享输出日志（见 §3.2b）

### 3.2b 旧窗口的控件归属清单（总 spec §10 第 3 项）

`UdsWindow.xaml`（956 行）除了 6 个 Tab，还有若干**不属于任何 Tab** 的共享控件。删窗口前必须逐项定归属，否则它们会静默消失或被重复创建。

| 旧控件 | 位置 | 归属 | 说明 |
|---|---|---|---|
| 会话条（会话 / 安全等级 / TesterPresent） | `UdsWindow.xaml:30-102` | → `uds.session` 视图顶部 | 已在主窗口状态栏常驻显示，视图内是操作入口 |
| ODX 导入按钮 | `UdsWindow.xaml` 工具区 | → `uds.did` 视图工具条 | 它服务于 DID 数据库 |
| 刷写锁定横幅 | `UdsWindow.xaml` 顶部 | → 主窗口状态栏 | 刷写中锁住其他面板的提示，跨视图，必须全局可见 |
| 共享输出日志 `RichTextBox` | `UdsWindow.xaml` 底部 | → `uds.session` 视图底部 | 所有面板 `AttachLog(OutputLog)` 共享一个集合 |
| 日志着色 + 500 行裁剪（code-behind） | `UdsWindow.xaml.cs:143-185` | → 新建 `UdsSessionView.xaml.cs` | **必须搬**：直接绑 `ObservableCollection` 到 `RichTextBox` 会丢失着色与裁剪 |
| 6 个 Tab 内容 | `UdsWindow.xaml:103-955` | → 各自的视图 | 见 §3.1 |

**共享日志的挂载/退订**：现在是 `UdsWindow.DataContextChanged` 里 `vm.OutputLog.CollectionChanged += ...`，`Unloaded` 里退订。视图化后改挂到 `uds.session` 视图的 `Loaded` / `Unloaded`。**`UdsViewModel` 是单例，日志集合也是单例**——关掉 `uds.session` 再打开，历史日志仍在（这是期望行为，与窗口时代的「关窗即清」不同，需在 UI 上说明或提供清空按钮）。

### 3.3 复合入口

原来一个窗口切 6 个 Tab，现在 6 个视图。用户不该每次手动摆 6 个。

新增菜单命令「打开 UDS 诊断」（`cmd:ShowUds` 的替代），一次打开常用组合：`uds.session` + `uds.did` + `uds.dtc`，按默认 Tab 顺序叠成一组。其余三个（例程 / 刷写 / 日志分析）由视图菜单单独打开。

**「常用组合」的判定**：会话是控制面、DID 与 DTC 是最高频的两个读取面。例程与刷写是低频高危操作，不该在「打开诊断」时自动出现；日志分析是离线功能，与在线诊断无关。

**实现方式（审核 Minor）**：不需要新的批量 API。`ShowSignals` 已有先例——连续两次 `ViewActivated?.Invoke(...)`，壳逐次执行激活（`ViewSwitchFlow.cs:52-66`）。UDS 复合入口照做：

```csharp
ViewActivated?.Invoke("uds.session");
ViewActivated?.Invoke("uds.did");
ViewActivated?.Invoke("uds.dtc");
```

**必须定义的三件事**（先例没覆盖的）：

| 问题 | 规定 |
|---|---|
| 最终可见的是谁 | `uds.dtc`（最后激活者）。三者同属主区域标签组，最后激活的成为可见标签 |
| 某个工厂失败怎么办 | 已打开的保留，失败的那个显示错误占位；不因一个失败回滚其他 |
| 已经开着的怎么办 | `Activate` 幂等——已存在的实例只切换可见性，不重建 |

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

### 4.2 抓帧位置：两个边界，不是「最近一帧」

**原方案（`IsoTpSinkAdapter` 旁路记「最近一帧」）被审核否决，原因有三条，全部成立：**

1. **请求帧根本不经过 `IsoTpSinkAdapter`。** 适配器只实现入站 `IFrameSink.OnFrame`（`IsoTpSinkAdapter.cs:81-95`）。请求是 `IsoTpLayer` 通过构造时注入的 `sendFrameAsync` 委托直接发到 `CoreSendService` 的（`LifecycleFlow.cs:49`、`MultiFrameTransportFlow.cs:42,69`）。旁路观测只能看到响应侧。
2. **「最近一帧」在多帧消息下必错。** `MessageReceived` 在 SF 立即触发（`ReceiveFlow.cs:59-63`），但多帧要等到**最后一个 CF**（`ReceiveFlow.cs:112-127`）。中途收到的 CF 会覆盖掉 FF 的身份。
3. **旁路位置在 CAN-ID 过滤之前。** `IsoTpLayer.ProcessFrame` 第 34 行才做 `if (frame.Id.Raw != rt.Config.ResponseId) return;`。观测放在 `OnFrame` 开头会把总线上所有帧都记下，包括与 UDS 无关的。

**正确设计：在消息的「发送边界」与「重组边界」各取一次身份。**

```
请求侧（发送边界）
  IsoTpLayer 发出 SF 或 FF 时 → 记录 { 时间戳, 通道, CAN ID, 格式 }
  挂在 sendFrameAsync 委托里 —— 这是唯一能看到出站首帧的地方

响应侧（重组边界）
  IsoTpLayer.MessageReceived(byte[]) 触发时 → 记录 { 时间戳, 通道, CAN ID, 格式 }
  由 ReceiveFlow 在调用 MessageReceived 之前取一次帧身份
```

**这需要改 Core 层的 `IsoTpLayer`**，而不是绕开它。具体做法：给 `IsoTpLayer` 增加一个**可选**的可观测钩子，不影响既有 `MessageReceived(byte[])` 签名：

```csharp
/// <summary>
/// 一条完整消息的重组结果 + 它「首帧」的 CAN 身份（ISO-TP 多帧时是 FF，单帧时是 SF）。
/// 与 MessageReceived 并行存在，二者都触发；新代码用这个，旧代码不动。
/// </summary>
public event Action<byte[], CanFrame>? MessageReassembled;
```

- `HandleSingleFrame` 里 `MessageReassembled?.Invoke(payload, frame)`，紧挨现有的 `MessageReceived?.Invoke(...)`。
- `HandleFirstFrame` 记下 FF 的 `CanFrame` 到接收状态；`HandleConsecutiveFrame` 重组完成时用它。**同一重组内的 CF 不覆盖 FF 身份**——这是原方案错的地方。
- 发送侧同样加一个 `Action<CanFrame>? RequestFrameSent`，在 `SendCanFrameAsync` 的 `frameIndex == 0` 分支触发。

**为什么不再坚持「不改 Core 契约」**：原方案绕开 Core 的代价是**根本拿不到请求帧**，还引入了多帧串线。审核的第 1、2 条 Blocking 说明这个取舍是错的。加两个**并行事件**（不修改既有签名）的侵入面远小于设计缺陷的代价。

**并发正确性**：`MessageReassembled` 与 `RequestFrameSent` 都在触发线程上同步调用，身份随消息走，不存在「最近一帧」这种共享可变状态。两个通道、诊断栈与刷写栈并发时，各自的事件参数独立。

**已知限制（必须写进 UI 文案）**：多帧请求由 FF + N×CF 组成，本模型记的是**首帧**身份。用户定位到的是这条请求的第一帧，不是全部帧。这是正确语义（「这条 UDS 请求从这一帧开始」），但界面要说清楚，否则用户以为只收到一帧。

### 4.3 事务追踪器

新类型 `Services/Uds/UdsTransactionTracker.cs`：

```csharp
public enum UdsTransactionState
{
    Pending,            // 请求已发，响应未到（含收到 0x78 后继续等）
    Completed,          // 收到正响应
    NegativeResponse,   // 收到 0x7F 终态否定响应（NRC != 0x78）
    TimedOut,           // 超过 P2* + 余量仍未闭合
    Orphan,             // 响应无对应请求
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
    string Origin,                      // "diag" 或 "flash"——两套 ISO-TP 栈，见 §4.6
    int ResponsePendingCount = 0,       // 收到过多少次 0x78
    ulong? ResponseTimestampMicroseconds = null,
    uint? ResponseFrameIdRaw = null,
    byte? NegativeResponseCode = null);
```

**`TimedOut` 与 `Orphan` 是两个状态**：前者是「有请求、响应没来」，后者是「有响应、请求找不到」。UI 上分开显示，归因完全不同。

**配对规则**：

1. 请求：`RequestFrameSent` 发出首帧 + `UdsClient` 的请求 payload。**请求侧不需要猜 SID**——它是从发送边界来的。
2. 响应：`MessageReassembled(payload, frame)` 的 payload 首字节 `sid`。
3. `0x40 ≤ sid ≤ 0x7E` → 正响应，闭合。
4. `sid == 0x7F`：
   - 第三字节 NRC == **`0x78`**（requestCorrectlyReceivedResponsePending）→ **不是终态**。保持 `Pending`，把该事务的 `ResponsePendingCount` 加一，继续等。
   - 其他 NRC → `NegativeResponse`，闭合。
5. 响应配对到**最早的**匹配 `Pending` 事务（按原请求 SID 匹配；`0x7F` 用第二字节）。
6. 无匹配 → 新建 `Orphan` 事务（只有响应侧数据）。

**NRC 0x78 必须单独建模（审核 Blocking #4）**：`UdsClient` 自己就是这么处理的——收到 0x78 只延长 P2* 超时并 `return`，不完成请求（`TransportFlow.cs:477-505`）。追踪器若把所有 0x7F 一律当终止，会把正常的长响应提前判失败，随后真正的正响应变成 Orphan。

**超时必须有触发机制（审核 Blocking #4）**：
- `Pending` 事务记录 `LastActivityUtc`（请求发出时间，或最近一次 0x78 的时间）。
- 追踪器**不使用固定 5 秒**，而是读 `UdsClient` 当前生效的 P2* 超时（`UdsTimer.P2StarTimeout`，0x78 会重置它），再加一个安全余量。
- 超时扫描由**一次定时检查**驱动：追踪器在 `RequestFrameSent` 时确保有一个 `PeriodicTimer` 在跑（或由 UI 的刷新节拍驱动），每 tick 扫一遍超时项。**没有这个调度入口，`Pending` 永远不会转 `Orphan`。**
- 扫描间隔 = min(1 秒, P2* / 2)。

**为什么不能写死 5 秒**：P2* 是可在通信参数面板里改的（`TransportParamsViewModel` 有可编辑的 P2/P2* 表单），写死 5 秒在用户改过之后就是错的。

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

**`EvidenceRef` 只加一个字段：`Origin`。** 不加 `TransactionRef`——事务序号是本视图内部的关联键，不需要跨视图传播，Trace 收到后只需要跳到那一帧。

> **修正（审核 Important）**：本节早期版本写「不扩 `EvidenceRef` 的字段」，与决策 C2 的「加 `Origin` 枚举」直接矛盾。现统一为：**加 `Origin`，不加其他**。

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

**UDS 定位失败必须有明确行为（审核 Important）。** 现有 `EvidenceLocator` 不只是分派——它负责失败文案、清选中、unresolved 标记（`EvidenceLocator.cs:137-239`）。UDS 走 `LocateTrace` 时必须覆盖：

| 情况 | 行为 |
|---|---|
| Trace 视图未创建 / 已被移除 | 不静默：显示「追踪视图未打开，无法定位」 |
| 目标帧已被 `MaxRows` 淘汰 | 显示「该帧已不在追踪缓冲内（超过 N 行）」 |
| 目标帧被过滤隐藏 | 复用现有行为：清过滤或提示「目标帧被当前过滤隐藏」 |
| 源已断开（`SourceId` 失效） | 复用现有 `ReportStale` 文案 |
| 全部正常 | 选中并滚动到目标帧 |

### 4.6 两套 ISO-TP 栈：诊断与刷写

**审核 Blocking #3 成立。** 刷写不用诊断那个 DI 单例：

| 栈 | 创建方式 | 位置 |
|---|---|---|
| 诊断栈 | DI 单例，应用生命周期 | `AppHostBuilder.cs:225-265` |
| 刷写栈 | **每轮刷写 `Build` 新建一个** | `SecondaryFlashStack.cs:225-249` |

刷写栈有自己的 `IsoTpLayer`、`UdsClient`、`IsoTpSinkAdapter`，全部随本轮刷写创建与销毁。

**本批决定：追踪刷写，共享一个追踪器实例。**

- 追踪器是 DI 单例，两个栈都往里写。
- `SecondaryFlashStack` 构造时把追踪器传给它的 `IsoTpLayer`，析构时摘除。
- 事务的 `Origin` 字段区分 `"diag"` / `"flash"`，UI 分行显示。
- **刷写事务不进共享环形缓冲**：刷写一轮可能产生数千条，会把诊断历史挤掉。刷写事务单独存「本轮刷写事务」列表，随 `SecondaryFlashStack` 释放。

**为什么不干脆不追踪刷写**：§13.2#3 要的是「UDS 证据定位原始帧」，刷写是 UDS 最重要的场景——用户最需要回溯的恰恰是刷写期间到底发了什么。

**代价**：`SecondaryFlashStack` 多一个构造参数；多一处挂/摘追踪器的生命周期。计划里要显式列步骤。

## 5. 组合关闭动作

### 5.1 触发条件：最后一个 `uds.*` 视图关闭

关掉 `uds.did` 但 `uds.dtc` 还开着 → **不停**。
关掉最后一个 `uds.*` → 停 5 项（§2.1 的清单）。

**为什么不是「关任一个就停」**：工作区里 UDS 是 6 个独立视图。用户只想关掉不用的 DID 页，结果 TesterPresent 被断了——那是误伤。现有窗口的「关窗 = 关整个诊断面」语义，前提是「一个窗口 = 整个诊断面」，这个前提在视图结构下不成立。

### 5.2 实现挂点：复用 `ViewClosePolicy`，不新建平行机制

**原方案（给 `ViewDescriptor` 加 `Action? OnLastInstanceClosed`）被审核否决。** 现有代码**已经有一套完整的关闭编排**，新加一套会形成两条分派路径与两套确认顺序：

- `ViewClosePolicy`（`Workspace/Registry/ViewClosePolicy.cs`）：`CloseDestination{Hide,Remove}` × `CloseModifier{Confirm,DomainStop}`，可组合。
- `WorkspaceViewController.TryClose`（`WorkspaceViewController.cs:234-285`）：**Confirm 在 DomainStop 与宿主移除之前**；取消返回 `false` 且零副作用。
- `AppShell.ResolveClosePolicy`（`AppShell.xaml.cs:1489-1499`）：按**类型 ID** 解析，未知类型落默认 `Hide`。
- `DomainStopForClose`（`AppShell.xaml.cs:1501+`）：**当前是无参占位实现**，注释明写「批次 2 接 UI 关闭入口时改为按视图分派（Replay/Bench/UDS 各自的停止规则）」。

**本批要做的正是那个注释里写的事**——把 `DomainStopForClose` 从无参占位改成按视图分派。这不是新机制，是补完既有机制。

具体改动：

1. **`ResolveClosePolicy` 增加 UDS 分支**：6 个 `uds.*` 类型全部返回 `ViewClosePolicy.RemoveWithStop()`。确认修饰（`Confirm`）**不放在 policy 里**——它是条件性的（只在刷写中需要），而 policy 是静态的。确认交给 `DomainStop` 的实现按当前状态决定。
2. **`DomainStopForClose` 改成按视图分派**：

```csharp
private void DomainStopForClose(string viewInstanceId)
{
    var typeId = _viewController?.ResolveTypeId(viewInstanceId);
    if (typeId is null || !typeId.StartsWith("uds.", StringComparison.Ordinal)) return;

    // 只有「最后一个 uds.* 视图」才停 5 项。
    if (_viewController?.HasOtherLiveInstanceOfPrefix(viewInstanceId, "uds.") == true) return;

    // 刷写中要确认（复用现有 IMessageBoxPrompt 通道）。
    if (_udsViewModel.Flash.IsFlashing && !_prompt.Confirm(...)) return;  // ← 见下方说明

    _udsViewModel.Session.StopForWindowClose();
    _udsViewModel.Flash.StopForWindowClose();
    _udsViewModel.Dtc.StopForWindowClose();
    _udsViewModel.LogAnalysis?.StopForWindowClose();
    _udsViewModel.Params.StopPolling();
}
```

3. **`WorkspaceViewController` 新增 `bool HasOtherLiveInstanceOfPrefix(string instanceId, string prefix)`**：判定「除自己外，还有没有同前缀的实例处于 `Visible` / `Hidden` 状态」。

**「存活」的判定集合（审核 Important）**：`ViewInstanceState` 有 5 个值。本批定义：

| 状态 | 算不算「还活着」 | 理由 |
|---|---|---|
| `Visible` | **算** | 用户正看着 |
| `Hidden` | **算** | 实例保留、可唤回，`StopForWindowClose` 会断掉它背后的 TesterPresent |
| `NotCreated` | **不算** | 目录里有但从未物化，没有后台任务可停 |
| `Removed` | 不算 | 已经关了 |
| `Failed` | 不算 | 实例化失败，没有后台任务 |

**确认的时机问题（审核 Blocking #5 的核心）**：`TryClose` 里 `Confirm` 在 `DomainStop` **之前**。但 UDS 的确认条件（是否在刷写）是运行时状态，不是静态 policy。所以：

- **不用 `CloseModifier.Confirm`**（它是静态的，会让所有 UDS 关闭都弹框）。
- 在 `DomainStopForClose` 内部检查 `IsFlashing` 并弹确认。**问题**：此时 `DomainStop` 已经在 `TryClose` 里被调用，而 `TryClose` 的 `confirm` 回调已经执行过——顺序上变成了「先停再问」。
- **正确做法**：给 `TryClose` 的 `confirm` 回调传入更多信息，或者把 UDS 的条件确认放进 `confirm` 回调里。具体是让 `AppShell` 的 `confirm` 委托知道 `viewInstanceId` 与「这是不是最后一个」，从而决定弹不弹。

**这一处需要改动 `TryClose` 的签名或 `confirm` 委托的形状。** 计划里必须显式设计这个改动，不能假设「加个 Action 就完事」。

### 5.2a 产品关闭入口

**审核指出：现有承载库的 Close/Hide 被禁用了**（`AvalonDockWorkspaceHost.cs:183-211`），显式 Remove 只有 Trace 一个入口。如果本批不新增 UI 命令，§9.2 的真实 WPF 验收根本执行不了。

本批必须新增：视图菜单里的「关闭当前视图」命令（或每个 UDS 视图上的关闭按钮），走 `TryClose(instanceId, confirm, policyOverride: ViewClosePolicy.Remove())`。这是 §5 能被验收的前提。

### 5.3 刷写确认与两条关闭路径

现有 `UdsWindow.OnClosing` 在刷写中弹确认框。视图结构下：

- **关闭 `uds.flash` 视图本身**：不确认。刷写继续跑（它在 `uds.flash` 之外也有状态，主窗口状态栏能看到）。
- **关闭最后一个 `uds.*` 视图**：确认。文案沿用现有「刷写进行中，关闭诊断会立即中止正在进行的刷写…」。
- **应用退出**：见下。

**`ShouldSkipCloseConfirm` 不能「保留」（审核 Important）**

现有实现是 `UdsWindow.Owner is AppShell { IsClosing: true }`（`UdsWindow.xaml.cs:58-72`）——它依赖「UdsWindow 是 AppShell 的 owner」这个窗口级关系。删掉 `UdsWindow` 后，这个判定**没有调用点**，写「逻辑保留」是假的。

本批必须定义两条独立路径：

| 路径 | 触发 | 行为 |
|---|---|---|
| **用户关闭视图** | 视图菜单「关闭当前视图」/ 关闭按钮 | 走 `TryClose`；刷写中要确认；取消则零副作用 |
| **应用退出** | `AppShell` 关闭 / `App.OnExit` | **不弹 UDS 确认**——主窗口已经在退出，确认框给的是假选择。刷写由 `App.OnExit` 既有的 `Flash.CurrentRunTask` 等待（5 秒上限）与 `StopForWindowClose` 处理 |

**应用退出必须走全局 Stop 而非视图关闭钩子**：3b 已把 `uds.flash` 与 `uds.testerpresent` 纳入 `GlobalMeasurementCoordinator`。退出时由协调器统一停，而不是逐个视图触发 `DomainStopForClose`。

**验收必须覆盖退出路径**（现有 `AppShellExitGuardTests` 是基础）：新增「刷写中退出应用」用例，断言不弹 UDS 确认、刷写被取消、原生句柄按序释放。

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

### 7.1a 保存边界（总 spec §10 第 6 项）

总 spec §8 的完整 `.pcworkspace.json` 不属本批（§8.3a）。本批只定义**哪些状态明确不持久化**，避免计划里出现虚假的往返验收。

| 状态 | 本批行为 | 理由 |
|---|---|---|
| 会话选择（默认/扩展/编程） | **不保存** | 会话是 ECU 侧真值，重启后 ECU 已回默认会话，保存旧值等于说谎 |
| 安全等级 | **不保存** | 同上 |
| TesterPresent 开关 | **不保存** | 它是运行中任务，不是配置 |
| DID / DTC / 例程的选中行与过滤 | **不保存** | 属「每实例展示状态」，与 Trace 的 §7.1 裁决 B 一致（本批沿用，不额外实现） |
| 事务历史（`Transactions`） | **不保存** | 环形缓冲是运行时诊断轨迹，非用户数据 |
| 输出日志 | **不保存** | 同上 |
| 通信参数（P2/P2*/STmin/BS/CAN ID） | **保存**（沿用既有 `TransportParamsViewModel` 的存储） | 这是配置，不是运行时状态；现有代码已持久化，本批不改其行为 |
| 刷写配置（CAN ID / 固件路径 / 步骤） | **保存**（沿用既有 `FlashConfigurationService`） | 同上 |
| 日志分析的打开文件与报告 | **不保存** | 资源恢复属工作区批次（§8.3a） |

**本批不得声称任何布局往返验收已通过**——本批不产出 `.pcworkspace.json`，只沿用骨架批次的布局快照。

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
| `RequestFrameSent` 在发送首帧时触发一次（SF 与 FF 各一例） | `Core/Uds/IsoTpLayerObservabilityTests` |
| `MessageReassembled` 携带**首帧**身份，多帧时不被 CF 覆盖 | 同上（**关键回归**：这条挡住审核 Blocking #2） |
| 两个事件不改变既有 `MessageReceived(byte[])` 行为 | 同上 |
| 事务配对：请求→正响应 | `Services/Uds/UdsTransactionTrackerTests` |
| 事务配对：请求→否定响应（终态 NRC） | 同上 |
| **NRC 0x78 不闭合事务，后续正响应正确配对** | 同上（**关键**：审核 Blocking #4） |
| 事务超时转 `TimedOut`（可控时钟 + 运行时 P2*） | 同上 |
| 响应无请求 → `Orphan` | 同上 |
| 环形缓冲淘汰最旧 | 同上 |
| 多帧请求只记首帧身份 | 同上 |
| 刷写栈的事务进「本轮刷写事务」列表，`Origin == "flash"` | `Services/Uds/FlashTransactionTrackingTests` |
| 刷写事务不挤占诊断环形缓冲 | 同上 |
| 选中事务发布正确 `EvidenceRef`（origin = Uds） | `Workspace/UdsEvidencePublishTests` |
| Signal 证据仍走 `LocateTrace`（回归） | `Workspace/EvidenceLocatorTests`（既有，加断言） |
| Trace 证据仍走 `LocateSignal`，不回定位自己（回归） | 同上 |
| UDS 定位失败的各分支文案 | 同上（Trace 未创建 / 帧被淘汰 / 帧被过滤 / 源断开） |
| 关 `uds.did` 但 `uds.dtc` 还在 → 不停 | `Workspace/UdsViewCloseTests` |
| 关最后一个 `uds.*` → 停 5 项 | 同上 |
| `Hidden` 的 `uds.*` 算「还活着」，阻止组合关闭 | 同上（**审核 Important**：状态集合定义） |
| `NotCreated` / `Failed` 不算活着，不阻止 | 同上 |
| 刷写中关最后一个 → 确认在停止**之前** | 同上（断言顺序，不只看结果） |
| 刷写中关 `uds.flash` 本身 → 不确认 | 同上 |
| 刷写中退出应用 → 不弹 UDS 确认，走全局 Stop | `Windows/AppShellExitGuardTests`（扩展既有） |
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
| ~~**C：抓帧位置**~~ | ~~`IsoTpSinkAdapter` 旁路读 PCI~~ | **已否决（审核 Blocking #1/#2）**：请求帧不经过适配器；多帧会串线；旁路在 CAN-ID 过滤之前 | — |
| **C（修订）：抓帧位置** | `IsoTpLayer` 新增两个并行事件：`RequestFrameSent(CanFrame)`（发送边界）与 `MessageReassembled(byte[], CanFrame)`（重组边界） | 适配器只能看到入站；「最近一帧」在多帧下必错。并行事件不改既有 `MessageReceived(byte[])` 签名 | 改 Core 层，波及 `IsoTpLayer` 的测试；需保证两个栈（诊断/刷写）都接上 |
| **C2：定位分派** | `EvidenceRef` 加 `Origin` 枚举 | 靠「有无 SignalName」猜来源会把 UDS 送错分支；靠「有无 FrameIdRaw」猜会改变 Trace 既有行为。显式标记是唯一不破坏现状的办法 | `EvidenceRef` 是共享值对象，加字段要保证默认值兼容所有既有构造点 |
| **C3：NRC 0x78** | 单独建模为「未终止」，不闭合事务 | `UdsClient` 自己就是这么处理的（`TransportFlow.cs:477-505`）；一律当终止会把长响应提前判失败 | 需要 `ResponsePendingCount` 与超时重算 |
| **C4：超时** | 读运行时 P2*，不用固定 5 秒；需要定时扫描 | P2* 可在通信参数面板改；写死 5 秒在改过之后就是错的。没有调度入口则 Pending 永不超时 | 引入一个 `PeriodicTimer`，需定义其生命周期 |
| **C5：刷写栈** | 追踪，共享一个追踪器，`Origin` 区分 | 刷写是用户最需要回溯的场景；不追踪等于砍掉最有价值的部分 | `SecondaryFlashStack` 加构造参数 + 挂/摘生命周期；刷写事务单独存储不进环形缓冲 |
| **D：关闭触发** | 最后一个 `uds.*` 视图关闭时才停 | 多视图下「关任一个就全停」会误伤 | 「存活」判定要定义 `Hidden`/`NotCreated`/`Failed` 的归属 |
| ~~**D2：关闭机制**~~ | ~~给 `ViewDescriptor` 加 `Action`~~ | **已否决（审核 Blocking #5）**：现成有 `ViewClosePolicy` + `DomainStop` 编排，新加一套会形成两条分派路径，且确认顺序会变成「先停再问」 | — |
| **D2（修订）：关闭机制** | 补完既有 `DomainStopForClose`（它现在是注释里写着「批次 2 接 UI 关闭入口时改为按视图分派」的占位实现） | 复用既有编排，确认仍在停止之前 | `TryClose` 的 `confirm` 委托要能拿到「是不是最后一个」才能做条件确认，需改签名 |
| **E：旧窗口** | 直接删除 `UdsWindow` | 不留双真相源 | 回退粒度粗；23 处引用 + 2 个测试文件要一并处理 |
| **F：事务容量** | 常驻，环形缓冲 5000 条 | 可回溯 + 内存有上限 | 超出后最旧的事务不可见（证据已发布的不受影响） |
| **G：会话视图命名** | `uds.session` | 它装会话切换/安全访问/TesterPresent，是诊断会话的控制面 | 通信参数也在这个视图里，名字略窄 |

## 11. 实施风险

| 风险 | 说明 |
|---|---|
| **`UdsViewModel` 的窗口级状态要清理** | `LogAnalysisTabIndex` / `TransportParamsTabIndex` / `IsOnlineTab` / `IsLogAnalysisTab` 在视图结构下无意义。2026-12-01 精确计数：`UdsWindow.xaml` 6 处，`.cs` 与测试 20 处，合计 26 处。删除时要连带改 `UdsWindowLayoutTests`（该测试按 XAML 顺序核对常量） |
| **6 个视图共享 1 个单例 VM** | 视图的挂载/卸载不等于 VM 的生命周期。`Params.StartPolling` 现在挂在窗口的 `DataContextChanged`，要改挂到 `uds.session` 视图的挂载。输出日志同理（见 §3.2b） |
| **`IsoTpLayer` 要改 Core 层** | 新增 `RequestFrameSent` / `MessageReassembled` 两个并行事件。必须保证既有 `MessageReceived` 行为零变化，且刷写栈（`SecondaryFlashStack` 每次新建的 `IsoTpLayer`）也接上 |
| **`EvidenceRef` 是共享值对象** | 加 `Origin` 字段影响 `WorkspaceContext`、`EvidenceLocator` 与全部发布者。默认值必须是 `Trace`，`SignalSelectionPublisher` 要显式改传 `Signal`。改错会让 Signal→Trace 联动静默失效 |
| **删除窗口影响 22 个文件 / 90 处** | 2026-12-01 按 `.cs`+`.xaml` 口径精确计数。需要逐个确认是「构造窗口」还是「引用类型名」。`UdsWindowTests.cs`（530 行）与 `UdsCloseGuardTests.cs`（78 行）要迁移或删除 |
| **`UdsLogAnalysisView` 已是独立 `UserControl`** | 根节点就是 `<UserControl>`（`Views/UdsLogAnalysisView.xaml:1`），现在只是在 TabItem 内设 `DataContext="{Binding LogAnalysis}"`。**不需要改控件类型**；真正要做的是给它一个视图工厂、处理 `DataContext` 所有权与关闭/清空语义 |
| **`TryClose` 的 `confirm` 委托要改** | UDS 的确认条件是运行时状态（是否刷写中），不能塞进静态 `ViewClosePolicy`。要么改 `TryClose` 签名，要么让 `confirm` 委托能拿到 `viewInstanceId` 与「是否最后一个」。这是本批唯一的既有 API 改动 |
| **产品关闭入口缺失** | 承载库的 Close/Hide 被禁用（`AvalonDockWorkspaceHost.cs:183-211`），显式 Remove 只有 Trace。不新增 UI 命令，§9.2 的验收无法执行 |

## 12. 明确不做

- Trace → UDS 反查（从帧推事务）
- 通信参数独立视图
- 日志分析的数据来源、文件指纹、恢复策略（工作区批次）
- AI Handoff（独立子 spec）
- `view:uds.online` 的向后兼容别名（该 ID 从未实现）
- **UDS 协议逻辑的行为变更**：本批给 `IsoTpLayer` 加的是**只读观测事件**，不改它的发送、重组、超时、流控逻辑
- `UdsWindow` 的双入口共存
- 每实例展示状态的持久化（DID/DTC 选中行与过滤，沿用 Trace §7.1 裁决 B）
- 事务历史的持久化（运行时轨迹，不写盘）
- `Hidden` 状态的 UDS 视图的独立后台行为（隐藏即「还活着」，不额外定义）
