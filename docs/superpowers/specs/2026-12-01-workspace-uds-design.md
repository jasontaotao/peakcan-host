# UDS 领域子 spec

- 日期：2026-12-01
- 状态：已实施（batch 4a–4d：`d5ae400f` UDS 六个 tab 迁入工作区、`366f237a` 组合关闭等，2026-12-02 落地；后续证据坐标与离线交接见 `2026-12-05` / `2026-12-06` 系列；2026-12-28 按 main 核对回填。原状态：第三轮草案，待用户评审）
- 上级：`2026-11-29-canoe-workspace-design.md`（总 spec）
- 目标项目：`peakcan-host`
- 负责总 spec §12.2 第 4 批的 UDS 部分：UDS 面板迁入工作区、组合关闭动作、**响应侧**证据定位
- **不覆盖**：AI Handoff（`2026-11-29-workspace-traceviewer-nm-ai-design.md`）；UDS 协议栈本身（`2026-06-22-uds-diagnostic-stack-design.md`）

> 本文所有「现状事实」均于 2026-12-01 回源码核实。
> 行号在实施前需重新核对。

### 修订记录

| 日期 | 变更 | 触发 |
|---|---|---|
| 2026-12-01 | 初稿 | 总 spec §12.2 第 4 批界定 |
| 2026-12-01 | 第一轮修订：抓帧位置改 `IsoTpLayer` 并行事件；NRC 0x78 单独建模；补事务列表归属、控件清单、保存边界、退出路径 | fable 第一轮：5 Blocking / 8 Important |
| 2026-12-01 | **第二轮修订：证据从「定位请求帧」缩为「定位响应帧」**。技术验证查明出站帧的 `Channel` 与 `Timestamp` 均为 `default`（`SendFlow.cs:110-117`），而 `EvidenceLocator.LocateTrace` 要求四项精确匹配——请求侧定位在现有架构下不可实现。回显方案（`PCAN_ALLOW_ECHO_FRAMES`）虽可行，但代价是改连接初始化、全部 sink 多收一份、自建请求侧重组，且项目从未启用。改为只做响应侧：响应从接收路径来，天然带真实通道与时间戳。**因此不开回显、不改连接初始化、不影响任何 sink**（但 `IsoTpLayer` 与 `UdsClient` 各加一处可选注入，见 §4.2 末的修正说明）。同时修掉第二轮指出的伪修复（FC 帧误判、`IsoTpFrame` 非 `CanFrame`、刷写栈创建点、timer 访问路径、关闭取消链、`TimedOut` 与 `Orphan` 冲突） | fable 第二轮：判定「不能进 writing-plans」+ spike |
| 2026-12-01 | **第三轮修订**：① `HandleConsecutiveFrameLocked` 改返回 `(byte[], CanFrame)?`——完成分支清空状态后 return，锁外拿不到首帧身份（第三轮 Blocking 1a/1b）；② 重置清单补到**五处**，含我前两版都漏的 `Reset()`（`LifecycleFlow.cs:183`）；③ 功能寻址 0x28 绕过 `SendRequestInternalAsync`，明确「不产生事务」；④ 删掉 `?? 0` 兜底，改由发布者拒绝构造无身份证据；补 `Orphan` 可定位、`Pending`/`TimedOut` 不可；⑤ 多实例定位从「一句话规则」改为 `EvidenceLocator` 的依赖重构 + 专属失败文案；⑥ 控件清单补清空按钮、ODX 按钮归 `uds.session`（不是 DID，它跨在线/离线）、converters；⑦ 修 §5.2a 自己写的 `policyOverride` 矛盾句 | fable 第三轮：6 条最小集合，2 条硬阻塞 |
| 2026-12-01 | **第四轮修订**（只验第三轮 6 条是否闭合，结果 3 闭合 / 1 闭合但带新缺陷 / 2 未闭合 / 1 额外阻塞）：① §3.2a 发布者仍写 `tx.RequestFrameIdRaw`——事务模型里没有这个字段，按文档实施直接编译失败（额外阻塞）。改为 `ResponseFrameIdRaw` + `ResponseFrameIsExtended`；② 拒绝条件漏了 `ResponseFrameIsExtended`，为 null 时 `LocateTrace` 的格式比较被整个跳过，退化成三项匹配，可能选中同号异格式的帧。四个响应字段全部改为必需；③ 多实例定位的 `Func<string?>` + `FirstExistingTraceInstanceId()` 是悬空调用——`TraceInstanceHub.Instances` 只有 VM 不带 ID，无接口能枚举实例 ID。改为 `Func<IReadOnlyList<string>>`（来源 `AppShell._traceInstances.Keys`）+ `Func<string?>`（来源 `IWorkspaceDockHost.ActiveViewInstanceId`），并给出真实实例 ID 的取得方式；④ 我写「`LocateTrace` 内 11 处 `_trace.`」是错的——只有 5 处在 `LocateTrace`，其余 6 处散在 `LocateSignal`/报告方法/清空分支，改造必须覆盖全部 11 处；⑤ ODX 按钮归 `uds.session` 一处仍不够，`uds.logAnalysis` 单独打开时导入入口消失。两个视图各放一个，且命令不同源（后者 DataContext 是 `UdsLogAnalysisViewModel`）；⑥ converters 清单只写「逐个核对」没给结论，现逐个核完，`UdsEnumDisplayConverter` 未进 `App.xaml`，需提升；⑦ **自查又发现两处**：`Origin` 默认 `Trace` 会让 `SignalSelectionPublisher` 方向反掉，必须显式传 `Signal`；`EvidenceOrigin` / `PublishUdsEvidence` 只写了用法没给定义 | fable 第四轮：3 CLOSED / 1 CLOSED-BUT-NEW-DEFECT / 2 NOT-CLOSED / 1 额外阻塞 |

## 1. 范围与依赖

### 1.1 本子 spec 负责

| 项 | 内容 |
|---|---|
| 视图迁移 | `UdsWindow` 的 6 个 Tab 拆为工作区视图；删除旧窗口 |
| 组合关闭 | 关闭最后一个 `uds.*` 视图时停止 5 类在途工作 |
| 在线事务模型 | 新造 UDS 事务追踪：请求与响应配对，**证据指向响应帧** |
| 证据定位 | 选中 UDS 事务 → Trace 定位到**该事务的 ECU 响应帧**（单向） |

### 1.1a 证据语义：为什么是响应帧，不是请求帧

**总 spec §13.2#3 写的是「UDS 证据定位原始帧」，没有规定必须是请求帧还是响应帧。** 本批选响应帧，理由是可实现性：

| | 请求帧 | 响应帧 |
|---|---|---|
| 来源 | `IsoTpLayer.SendCanFrameAsync` 构造 | `PeakCanChannel` 读循环从 PCAN 读回 |
| 通道 | `default`（`SendFlow.cs:113-117`） | 真实 `Id` |
| 时间戳 | `default` | `PCANBasic.Read` 的 `TPCANTimestamp`（`NativeBindings.cs:32`） |
| 能否被 `LocateTrace` 匹配 | **不能**（四项匹配缺两项） | 能 |

**这个取舍的代价必须说清**：用户看到的是「这条 UDS 请求换回了哪一帧 ECU 响应」，看不到「我们发出去的是哪一帧」。对诊断排障这仍然是有效的——异常几乎总是从响应侧暴露（NRC、超时、异常数据）。

**如果将来要补请求侧**，路径是开启 `PCAN_ALLOW_ECHO_FRAMES`（SDK 支持，项目未启用），届时请求帧会以接收帧身份回来。这属于独立的、影响全部 sink 的变更，不在本批。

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

精确计数（2026-12-01，四个成员按词边界）：`UdsWindow.xaml` **6 处**，`.cs` 与测试 **20 处**，合计 **26 处**。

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

**第二轮审核指出我写错了：它不是只读的。** `TransportParamsViewModel` 有可编辑表单与「应用 / 重载 / 恢复默认」按钮（`UdsWindow.xaml:856-947`，编辑逻辑在 `TransportParamsViewModel.Editing.cs`）。

它同时是：
- **观测面板**：2Hz 轮询显示 P2/P2*/STmin/BS/N_Bs/N_Cr/CAN ID 的**当前生效值**；
- **配置表单**：用户改 P2/P2* 等参数并应用。

拆成独立视图会让用户以为它能离线用（它依附在线诊断栈）。**保留为 `uds.session` 视图内的一个区块**，`StartPolling` / `StopPolling` 随 `uds.session` 视图的挂载/卸载。

**未保存编辑的关闭语义（第二轮审核 Important）**：`TransportParamsViewModel.HasUnsavedEdits`（`TransportParamsViewModel.Editing.cs:98-169`）表示表单有改动未应用。关闭 `uds.session` 视图时：

- 若有未保存编辑，**在 `confirm` 委托里加一条确认**（与 §5.2.1 的刷写确认并列）。
- 用户点「否」→ 关闭取消，视图保留，编辑内容还在。
- 用户点「是」→ 关闭继续，未应用的编辑丢弃（**这是现有窗口的行为吗？不是——现有窗口关闭时直接丢弃，没有提示。本批是改进**）。

**必须写明**：本批改变了现有行为（从「静默丢弃」到「提示」）。这是修复，不是回归，但要在验收里明确。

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
| 发布者 | 新增 `Workspace/Context/UdsSelectionPublisher`，订阅 `UdsViewModel.SelectedTransaction`，发布 `EvidenceRef(Origin: Uds, FrameIdRaw: tx.ResponseFrameIdRaw, FrameIsExtended: tx.ResponseFrameIsExtended, ...)`。**字段名以 §4.6 的发布代码为准**——事务模型里没有 `RequestFrameIdRaw`，本批证据只指向响应帧（§1.1a） |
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
| 会话条（会话 / 安全等级 / TesterPresent） | `UdsWindow.xaml:37-50` | → `uds.session` 视图顶部 | 已在主窗口状态栏常驻显示，视图内是操作入口 |
| **ODX 导入按钮** | `UdsWindow.xaml:45-47`（顶部工具条） | → **`uds.session` 顶部 + `uds.logAnalysis` 顶部，两处都要，但命令不同源** | **第三轮修正：不是 `uds.did`。** 第四轮指出我归到 `uds.session` 一处仍不够：`uds.session` 可独立关闭，用户只开 `uds.logAnalysis`（纯离线）时导入入口消失——而旧窗口里它恰恰在日志分析页**保留**（`UdsWindow.xaml:37` 注释原文：「选中『日志分析』时隐藏在线控件；『加载 ODX…』保留（只影响下一次分析）」）。**但两处不能绑同一个命令**：`uds.logAnalysis` 的 DataContext 是 `UdsLogAnalysisViewModel`（`UdsWindow.xaml:952`），不是 `UdsViewModel`，它上面没有 `LoadOdxCommand`。正确做法：`uds.session` 用 `UdsViewModel.LoadOdxCommand`（`UdsViewModel.cs:222` 的 `LoadOdxAsync`），`uds.logAnalysis` 用 `UdsLogAnalysisViewModel` 上新增的一个 `LoadOdxCommand`，内部同样走单例 `OdxImportViewModel.ImportAsync`（`AppHostBuilder.cs:651` 已注册为单例）——`UdsLogAnalysisViewModel` 本来就持有它（构造参数 `_odxImport`，`UdsLogAnalysisViewModel.cs:34`），且已订阅 `LastStatus` 刷新 `OdxStatusSummary`（:118-121）。**两个入口写的是同一个 ODX 库**（单例 `OdxImportViewModel` + 单例 `DidDatabase`/`RoutineDatabase`），状态不重复 |
| 刷写锁定横幅 | `UdsWindow.xaml` 顶部 | → 主窗口状态栏 | 刷写中锁住其他面板的提示，跨视图，必须全局可见 |
| 共享输出日志 `RichTextBox` | `UdsWindow.xaml:86-102` | → `uds.session` 视图底部 | 所有面板 `AttachLog(OutputLog)` 共享一个集合 |
| **「清空」日志按钮** | `UdsWindow.xaml:88-89`（`ClearOutputCommand`） | → `uds.session` 视图，紧邻日志区 | 第三轮指出我漏了它。与日志同进同退 |
| 日志着色 + 500 行裁剪（code-behind） | `UdsWindow.xaml.cs:143-185` | → 新建 `UdsSessionView.xaml.cs` | **必须搬**：直接绑 `ObservableCollection` 到 `RichTextBox` 会丢失着色与裁剪 |
| **窗口级 converters / resources** | `UdsWindow.xaml:17-29` 的 `Resources` 段 | → 各新视图**各自本地注册**（沿用项目既有模式） | 第三轮指出清单没列，第四轮指出我只写了「逐个核对」没给结论。**已逐个核对完**：`HexConverter`（`App.xaml:46`）、`BoolToVis`（`App.xaml:39`）、`NonEmptyStringToVisibilityConverter`（`App.xaml:50`，键名 `NonEmptyStringToVis`）三个在 `App.xaml` 有全局注册；`UdsEnumDisplayConverter` **只在 `UdsWindow.xaml:25` 注册，未进 `App.xaml`**。**但「全局有」不等于「视图可以只靠全局」**：本仓库既有视图一律本地重复注册（`Views/UdsLogAnalysisView.xaml:12`、`Views/Bench/BenchPanelView.xaml:19`、`Views/TraceViewerViewNmPanel.xaml:15` 都有各自的 `<conv:BooleanToVisibilityConverter x:Key="BoolToVis"/>`），原因写在注释里——STA 测试与设计器不加载 `App.xaml`，只靠 `StaticResource` 会在 XAML 解析阶段抛异常。**本批沿用这个模式**：每个新视图在自己 `UserControl.Resources` 里注册它用到的 converter |
| **`UdsEnumDisplayConverter` 的归属** | `Composition/Converters/UdsEnumDisplayConverter.cs` | → `uds.flash` 视图的 `Resources` 里注册（并顺手补进 `App.xaml` 供真实运行时用） | 第四轮指出。它只在 `UdsWindow.xaml:25` 注册、被 8 处使用（:426,:462,:484,:500,:547,:734,:758 等），**全部在刷写 Tab 内**（`UdsWindow.xaml:314-855`）。只有 `uds.flash` 需要它，所以放那个视图的本地资源，别污染其他 5 个视图。`App.xaml` 那份可选，加了也不影响 |
| 6 个 Tab 内容 | `UdsWindow.xaml:103-955` | → 各自的视图 | 见 §3.1 |

**`uds.session` 视图因此承载**：会话条 + ODX 按钮 + 通信参数区块 + 事务列表 + 输出日志 + 清空按钮。**这是本批最重的一个视图**，§11 风险表已记。

**`uds.logAnalysis` 也承载一个 ODX 按钮**（第四轮补充）：纯离线视图，但旧窗口里它在日志分析页保留导入入口。归到 `uds.session` 一处会让「只开日志分析」的用户失去导入入口。**命令不同源**：`uds.logAnalysis` 的 DataContext 是 `UdsLogAnalysisViewModel`，需在它上面新增 `LoadOdxCommand`，内部走已注入的单例 `OdxImportViewModel.ImportAsync`（详见 §3.2b 表）。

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

把「一次 UDS 请求-响应」变成一条可引用的记录，**证据指向该事务的响应帧**，供 Trace 定位使用。

### 4.2 抓帧位置：响应侧的重组边界

**不修改 `IsoTpLayer` 的任何既有公开成员，只新增一个事件。** 现有 `MessageReceived(byte[])`（`IsoTp/IsoTpLayer.cs:199`）只给重组后的字节，没有帧身份——但响应帧的原始 `CanFrame` 在 `ProcessFrame` 的入参里就有。新增 `MessageReassembled` 是**加法**（既有订阅者零影响），但它是公开面的一部分，验收里「既有 `MessageReceived(byte[])` 行为零变化」这条要真的跑回归。

`ProcessFrame(CanFrame frame)` 收到的是带真实通道与时间戳的接收帧（`ReceiveFlow.cs:27`）。问题只在于它把解码后的 `IsoTpFrame` 传给各 handler，原始 `CanFrame` 在这一层丢了。

**最小改动：在 `IsoTpLayer` 内部保存「当前重组中的首帧 `CanFrame`」，并新增一个并行事件。**

```csharp
// 新增字段（ReceiveFlow 的接收状态里）
private CanFrame? _rxFirstFrame;   // 当前重组的 FF（单帧时是 SF 本身）

// 新增事件，与既有 MessageReceived 并行，不修改它
public event Action<byte[], CanFrame>? MessageReassembled;
```

**改动点（都是私有方法，不动公开签名）**：

| 方法 | 改动 |
|---|---|
| `ProcessFrame` | 把 `frame`（`CanFrame`）透传给各 handler。现有 handler 的 `frame` 参数类型是 `IsoTpFrame`，**新增一个参数**而不是复用。 |
| `HandleSingleFrame` | 签名加 `CanFrame canFrame`；先 `MessageReceived?.Invoke(payload)`（原样），再 `MessageReassembled?.Invoke(payload, canFrame)` |
| `HandleFirstFrame` | 签名加 `CanFrame canFrame`；在 `lock (_rxLock)` 内 `_rxFirstFrame = canFrame` |
| `HandleConsecutiveFrame` | 签名加 `CanFrame canFrame`（虽然不用它，保持调用一致） |
| **`HandleConsecutiveFrameLocked`** | **返回值改为 `(byte[] Payload, CanFrame FirstFrame)?`** |

#### 完成路径必须把首帧身份带出锁（第三轮 Blocking 1a/1b）

现有 `HandleConsecutiveFrameLocked`（`ReceiveFlow.cs:146-181`）在完成分支里**先清空 `_rxBuffer` 再 `return complete`**：

```csharp
if (_rxReceivedLength >= _rxExpectedLength)
{
    var complete = _rxBuffer;
    _rxInProgress = false;
    _rxBuffer = null;          // ← 状态已清
    CancelReceiveWatchdog();
    return complete;           // ← 锁外的 HandleConsecutiveFrame 拿不到 _rxFirstFrame
}
```

**锁外的 `HandleConsecutiveFrame` 触发 `MessageReassembled` 时，`_rxFirstFrame` 已经在锁内被清或即将被清。** 所以必须改返回值：

```csharp
private (byte[] Payload, CanFrame FirstFrame)? HandleConsecutiveFrameLocked(IsoTpFrame frame)
{
    lock (_rxLock)
    {
        // ... 序号校验 ...
        if (_rxReceivedLength >= _rxExpectedLength)
        {
            var complete = _rxBuffer;
            var firstFrame = _rxFirstFrame;      // ← 先取出
            _rxInProgress = false;
            _rxBuffer = null;
            _rxFirstFrame = null;                 // ← 再清
            CancelReceiveWatchdog();
            return complete is null || firstFrame is null
                ? null
                : (complete, firstFrame);
        }
        // ...
    }
}
```

锁外的 `HandleConsecutiveFrame`：

```csharp
private void HandleConsecutiveFrame(IsoTpFrame frame, CanFrame canFrame)
{
    if (HandleConsecutiveFrameLocked(frame) is not { } result) return;
    try { MessageReceived?.Invoke(result.Payload); }
    catch (Exception ex) { /* 原逻辑不变 */ }
    try { MessageReassembled?.Invoke(result.Payload, result.FirstFrame); }
    catch (Exception ex) { /* 新事件的隔离，见下 */ }
}
```

#### `_rxFirstFrame` 的清理清单：**五处，不是三处**

第二轮我写「三条重置路径」是错的。第三轮精确清点：

| # | 位置 | 场景 |
|---|---|---|
| 1 | `ReceiveFlow.cs:80-81` | FF 长度超过 `MaxMessageLength` |
| 2 | `ReceiveFlow.cs:157-158` | CF 序号错误 |
| 3 | `ReceiveFlow.cs:174-175` | **重组完成**（取出后清） |
| 4 | `WatchdogFlow.cs:111-112` | N_Cr 看门狗超时 |
| 5 | **`LifecycleFlow.cs:183-184`（`Reset()`）** | 换 ECU / 重配，由 `ApplyReconfigure` 调用 |

**第 5 处是第三轮审核抓到的，我前两版都漏了。** `Reset()` 清空全部 rx 状态，如果不清 `_rxFirstFrame`，下一次重组会拿到上一台 ECU 的首帧身份——证据会指向错误的帧。

#### 异常隔离

现有 `MessageReceived` 在 CF 路径有 try/catch（`ReceiveFlow.cs:124-133`），SF 路径没有。`MessageReassembled` 是**新增**事件，订阅者是新代码，必须在 `IsoTpLayer` 内自己 try/catch 包住——不能让它把异常抛到 SDK 读线程（会把 sink 打成「每帧都抛」并被 router 自动摘除）。

两个事件的相对顺序：**先 `MessageReceived` 后 `MessageReassembled`**。这样既有订阅者行为完全不变。

**为什么这不再是「伪修复」**：第一轮我写的是在 `IsoTpSinkAdapter.OnFrame` 里旁路——那里拿不到重组结果；第二轮我写的是加 `RequestFrameSent`——但出站帧没有身份。这一版只在**接收侧**加，`ProcessFrame` 的入参就是带身份的 `CanFrame`，链路完整。

### 4.3 事务追踪器

新类型 `Services/Uds/UdsTransactionTracker.cs`：

```csharp
public enum UdsTransactionState
{
    Pending,            // 请求已发，响应未到（含收到 0x78 后继续等）
    Completed,          // 收到正响应
    NegativeResponse,   // 收到 0x7F 终态否定响应（NRC != 0x78）
    TimedOut,           // 超时未闭合
    Orphan,             // 响应无对应请求
}

public enum UdsStackOrigin { Diagnostic, Flash }

public sealed record UdsTransaction(
    int Index,
    byte RequestSid,
    string RequestName,                 // 中文，如「读取 DID 0xF190」
    UdsTransactionState State,
    UdsStackOrigin Origin,
    int ResponsePendingCount = 0,
    ulong? ResponseTimestampMicroseconds = null,   // ← 证据用它
    ushort? ResponseChannelHandle = null,          // ← 证据用它
    uint? ResponseFrameIdRaw = null,               // ← 证据用它
    bool? ResponseFrameIsExtended = null,          // ← 证据用它
    byte? NegativeResponseCode = null);
```

**请求侧从哪里来**：请求没有帧身份，但**有 SID 与 payload**。追踪器在 `UdsClient` 发起请求时被通知（不是帧边界，是调用边界）。

**挂钩点**：`UdsClient.SendRequestInternalAsync` 是**物理寻址**请求的唯一入口——`ReadDataByIdentifierAsync`、`SecurityAccessAsync`、`RoutineControlAsync`、`TesterPresentAsync`（经 `SendRequestAsync`）等全部经它发出（`TransportFlow.cs:10,59`）。

```csharp
// SendRequestInternalAsync 内，发出请求之前
_tracker?.OnRequestSent(
    sid: request[0],
    payload: request,
    name: UdsRequestNaming.Describe(request),
    p2: _timer.P2Timeout,
    p2Star: _timer.P2StarTimeout);
```

**功能寻址不经过它（第三轮审核 Blocking 2a）**：`CommunicationControlAsync`（0x28）直接调 `_isoTp.SendFunctionalAsync(...)`（`TransferFlow.cs:67-69`），**绕过** `SendRequestInternalAsync`。

**本批规定：功能寻址请求不产生事务。**

理由：功能寻址是广播，ECU 按协议**不应答**（`SendFunctionalAsync` 本身也不等响应）。事务模型的核心是「请求-响应配对」，没有响应的广播没有配对可言。强行记录只会产生一堆永远 `Pending` 的僵尸事务。

**这条要写进 UI**：`UdsRequestNaming` 的映射表里，0x28 只用于「如果它出现在响应侧时的命名」，**不产生请求事务**。`Orphan` 响应如果 SID 是 0x68（0x28 的正响应），会以 Orphan 形式出现——这是正确的（说明某个 ECU 还是应答了功能寻址）。

**这一处改动也是本批要动 Core 的地方**——`UdsClient` 需要持有一个可选的追踪器引用（构造注入，null = 不追踪）。与 `IsoTpLayer` 的 `MessageReassembled` 加起来，本批对 Core 共两处改动，都是**可选注入 + 只读观测**，不改协议逻辑。

**修正第二轮修订记录里「不改 Core」的说法**：那句针对的是「不改连接初始化、不开回显、不影响 sink」，在那个语境下成立。但本批**确实要动 Core 的两个文件**——`IsoTpLayer` 加一个事件、`UdsClient` 加一个可选构造参数。两处都是加法且默认关闭（`null` = 不追踪），不是行为变更。第二轮那句话容易读成「Core 一行不动」，别被它误导。

**第二轮的质疑「请求 payload 与中文名称的关联未定义」**——这里要给出确定答案：

- `sid` 与 `requestPayload`：由 `UdsClient` 的调用点提供，不是从帧解出来。
- `RequestName`（中文）：由一个**静态映射表** `UdsRequestNaming.Describe(sid, payload)` 产出，覆盖常用 SID（0x10 会话、0x11 复位、0x14 清 DTC、0x19 读 DTC、0x22 读 DID、0x27 安全访问、0x28 通信控制、0x2E 写 DID、0x31 例程、0x3E TesterPresent、0x34-0x37 传输）。未覆盖的 SID 回落为 `$"{sid:X2} 请求"`。**不解析 payload 语义**，只拼关键参数（如 0x22 拼 DID 号）。
- 同一 SID 连续发两次：按**先进先出**配对——最早的 Pending 配最早的响应。这是 ISO-TP 单通道串行请求的自然语义（`UdsClient` 有事务锁，同一时刻只有一个请求在途）。

**配对规则**：

1. 请求：`OnRequestSent` → 新建 `Pending`，记 `RequestSid` 与 `RequestName`。
2. 响应：`MessageReassembled(payload, frame)` 的 payload 首字节 `sid`。
3. `0x40 ≤ sid ≤ 0x7E` → 正响应，闭合，记录 `frame` 的四项身份。
4. `sid == 0x7F`：
   - NRC == **`0x78`** → **不闭合**，`ResponsePendingCount++`，继续等。
   - 其他 NRC → `NegativeResponse`，闭合。
5. 配对到**最早的**匹配 `Pending`（`0x7F` 用第二字节匹配 `RequestSid`）。
6. 无匹配 → 新建 `Orphan`（只有响应侧数据，`RequestSid` 取响应里的）。

**NRC 0x78 必须单独建模（第一轮 Blocking #4）**：`UdsClient` 收到 0x78 只延长 P2* 并 `return`（`TransportFlow.cs:477-505`）。一律当终止会把正常长响应提前判失败。

### 4.4 超时

**P2 与 P2\* 分段（第二轮审核指出）**：

- 请求发出后，首次响应应等待 **P2**（默认 50 ms）。
- 收到 0x78 后，切换到 **P2\***（默认 5000 ms）。
- 追踪器对每个 Pending 事务记录 `DeadlineUtc = now + (ResponsePendingCount == 0 ? P2 : P2Star)`。

**P2/P2\* 从哪里读**：`UdsTimer` 的 `P2StarTimeout` 是 public（`UdsTimer.cs:23`），`P2Timeout` 同理。但 `UdsClient` 的 `_timer` 字段是 private，只有 internal 的 `TimerForTesting` 暴露（第二轮审核指出）。

**解法**：给 `UdsClient` 加一个 `internal UdsTimer Timer => _timer;` 属性（同程序集可见，`InternalsVisibleTo` 已给测试）。追踪器与 `UdsClient` 都在 `PeakCan.Host.Core`——不对，追踪器在 App 层。

**最终方案**：追踪器不读 `UdsTimer`。**由 `UdsClient` 在 `OnRequestSent` 时把当前的 P2/P2\* 值一并传过来**（`UdsClient` 自己读得到 `_timer`）。这样追踪器不需要任何跨层访问，也自动跟随用户在通信参数面板的修改。

**调度（第二轮审核指出「没有触发机制」）**：

- 追踪器持有**一个** `PeriodicTimer`，首次有 Pending 时启动，Pending 清空后停止。
- 扫描间隔 = `Math.Clamp(最短Deadline剩余 / 4, 50ms, 1000ms)`——**有下界 50ms**（防止用户把 P2 设成 1ms 导致空转）**和上界 1s**。
- `Dispose` 时取消并释放（追踪器是 DI 单例，随宿主退出释放）。

### 4.5 两套 ISO-TP 栈

**第二轮审核指出我写错了创建点。** 事实修正：

| 栈 | 创建点 | 证据 |
|---|---|---|
| 诊断栈 | `AppHostBuilder.cs:225-265` 的 DI 单例 | — |
| 刷写栈 | **`SecondaryFlashStackFactory.Build`** 里 `new IsoTpLayer(...)` | `SecondaryFlashStack.cs:225-249` |

**本批决定：刷写也追踪，但用不同的挂接方式。**

- 追踪器是 DI 单例。
- `SecondaryFlashStackFactory.Build` 构造 `IsoTpLayer` 后，把追踪器传给它的 `MessageReassembled` 订阅，并标记 `Origin = Flash`。
- **摘除点**：`FlashPanelViewModel.TeardownStack`（`FlashPanelViewModel.cs:520-543`）——那里已经按 `Detach→Client→IsoTp→DllKey` 顺序释放副栈。在 `IsoTp.Dispose` 之前退订。**不是「析构式摘除」**（C# 没有这个），是显式的一次 `-=`。
- **刷写事务单独存**：`UdsTransactionTracker` 内部分两个容器——`_diagnostic`（环形缓冲 5000）与 `_flash`（本轮列表，随副栈释放清空）。**理由**：刷写一轮数千条，不能挤掉诊断历史。

**UI 显示（第二轮审核指出未定义）**：

- 事务表格（§3.2a）**只显示诊断事务**。刷写事务不混进去。
- 刷写事务在 `uds.flash` 视图的刷写步骤列表里以「该步骤发出了什么请求」的形式呈现，不单独做表格。
- **栈释放后刷写事务即消失**——这是明确的语义：刷写结束了，它的中间过程不再是「当前可查的东西」。这与「刷写最需要回溯」不矛盾：回溯发生在刷写**进行中**与**刚结束**，长期留存的应该是刷写报告（既有 `FlashPanelViewModel` 的报告机制），不是逐条事务。

### 4.6 证据发布

选中一条事务 → 发布 `EvidenceRef`：

```csharp
// UdsSelectionPublisher：响应字段不全时直接不发布（不是兜底成 0）
// 四个响应字段全都要有：FrameIsExtended 缺了会让定位器退化成三项匹配（见下）。
if (tx.ResponseChannelHandle is not { } channel
    || tx.ResponseTimestampMicroseconds is not { } ts
    || tx.ResponseFrameIdRaw is not { } frameId
    || tx.ResponseFrameIsExtended is not { } isExtended)
{
    _context.ClearSelectedEvidence();   // 清掉上一条，不构造假证据
    return;
}

_context.PublishUdsEvidence(new EvidenceRef(
    SourceId: <实时会话 ID>,
    ChannelHandle: channel,
    TimestampMicroseconds: ts,
    ViewInstanceId: <发布者视图实例>,
    FrameIdRaw: frameId,
    FrameIsExtended: isExtended,
    Origin: EvidenceOrigin.Uds));
```

**为什么 `FrameIsExtended` 也必须非空（第四轮 Blocking）**：`LocateTrace` 对格式的判定是 `if (evidence.FrameIsExtended is { } ext && ...)`（`EvidenceLocator.cs:187-188`）——**值为 null 时这一项比较被整个跳过**，退化成「同 ID + 同通道 + 同时间戳」的三项匹配。标准帧与扩展帧可以有相同的 `Raw`，于是会选中格式不同的一行，与「四项精确匹配」的承诺不符。`LocateSignal` 里的 `evidence.FrameIsExtended ?? false`（`EvidenceLocator.cs:141`）同理。所以发布者必须把格式也当成必需字段。

**不写 `?? 0` 兜底（第三轮 Blocking 4a）**：`0` 是一个合法但永不匹配的值——`LocateTrace` 会精确比对 `Channel.Handle != 0`，落到「原帧尚未出现在 Trace 窗口中」的文案。那是**误导**：真实原因是「这条事务没有响应帧」，不是「Trace 还没收到」。

**防线放在发布者，不放在 UI**：不依赖「DataGrid 行不可点」这种自觉约束——服务层直接拒绝构造无身份的证据。

**哪些事务能发布证据（第三轮 Blocking 4b，Orphan 语义缺失）**：

| 状态 | 能否发布证据 | 理由 |
|---|---|---|
| `Completed` | **能** | 有正响应帧 |
| `NegativeResponse` | **能** | 有否定响应帧——**这是最有价值的证据之一**，用户最想知道 NRC 是从哪一帧来的 |
| `Orphan` | **能** | 有响应侧数据。**Orphan 恰恰最需要定位**：查「这帧无主的 ECU 应答从哪来」 |
| `Pending` | 不能 | 响应未到 |
| `TimedOut` | 不能 | 响应没来 |

**UI 表达**：`Pending` / `TimedOut` 的行置灰且不可选中；其余四类可选中并发布证据。

**`EvidenceRef` 只加 `Origin` 一个字段**，默认 `Trace`。生产构造点只有 `TraceSelectionPublisher` 与 `SignalSelectionPublisher` 两处（`Workspace/Context/TraceSelectionPublisher.cs:55`、`SignalSelectionPublisher.cs:55`）。

**默认 `Trace` 只让 `TraceSelectionPublisher` 零改动，`SignalSelectionPublisher` 必须显式传 `Origin: Signal`**（第四轮自查发现的矛盾）：它是信号侧证据，构造时带 `MessageName` + `SignalName`（`SignalSelectionPublisher.cs:61-62`）。按 `Origin` 分派后，`Signal` 走 `LocateTrace`（信号 → 帧），`Trace` 走 `LocateSignal`（帧 → 信号）。若它沿用默认值 `Trace`，定位器会拿一条信号侧证据去做「帧 → 信号」，方向反了。**这一处是本批对既有 2b 代码的改动之一**，别被「只加一个字段」的说法骗了。

**两个新类型的完整定义**（第四轮：上一版只写了用法，没给定义——按文档实施会编译失败）：

```csharp
// Workspace/Context/EvidenceOrigin.cs
public enum EvidenceOrigin
{
    Trace,    // 帧侧证据（默认）：带 FrameIdRaw + FrameIsExtended，定位到信号
    Signal,   // 信号侧证据：带 MessageName + SignalName，定位到帧
    Uds,      // UDS 事务证据：带完整响应帧身份，定位到 Trace 里的那一行
}
```

```csharp
// WorkspaceContext：既有 PublishTraceEvidence / PublishSignalEvidence 都是
// Publish(...) 的别名，UDS 同样加一个别名，不新开路径。
public void PublishUdsEvidence(EvidenceRef evidence) => Publish(evidence);
```

**为什么不复用 `PublishTraceEvidence`**：三个别名现在走的是同一个 `Publish`，行为一致；分名是为了调用点自解释（读代码时一眼看出证据来自哪一侧），不是为了分派——分派由 `EvidenceRef.Origin` 决定，不由方法名决定。

### 4.7 `EvidenceLocator` 的改动

现有分支（`EvidenceLocator.cs:87-94`）：

```csharp
if (evidence.SignalName is not null) { LocateTrace(evidence); return; }
LocateSignal(evidence);
```

改为按 `Origin` 分派：

| `Origin` | 去向 |
|---|---|
| `Signal` | `LocateTrace`（补全信号 → 帧），现状 |
| `Trace` | `LocateSignal`，现状 |
| `Uds` | **`LocateTrace`（新增）**——已带完整响应帧身份 |

**UDS 定位失败的语义（第二轮审核指出「Trace 未创建」分支不存在）**：

现有 `EvidenceLocator` 固定持有 `TraceViewModel`（`EvidenceLocator.cs:15-27`），没有「Trace 视图未创建」的概念——因为 Trace 是默认视图，总是存在。

UDS 场景下这个假设可能不成立（用户可能关掉了所有 Trace 视图）。本批的处理：

| 情况 | 行为 |
|---|---|
| 目标帧在 `Entries` 里且未被过滤 | 选中并滚动 |
| 目标帧在但被过滤隐藏 | **复用现有文案**「目标帧被 Trace 的过滤条件隐藏，清除过滤后可见」（`EvidenceLocator.cs:202-205`）。**不清过滤**——现有行为就是报错，本批不改 |
| 目标帧已被 `MaxRows` 淘汰 | **复用现有文案**「原帧已被 MaxRows 淘汰，不在 Trace 窗口中」（`EvidenceLocator.cs:237-239`） |
| 源已断开 | 复用现有 `ReportStale` |
| 没有 Trace 视图实例 | 显示「没有打开的追踪视图，无法定位」——这是**新增分支**，需要 `EvidenceLocator` 能查询当前是否有 Trace 实例 |

**多 Trace 实例的改造（第三轮 Blocking 5a——我前两版低估了量级）**

现状：`EvidenceLocator` 固定持有**一个** `TraceViewModel`（`EvidenceLocator.cs:16,20-28`），全文 11 处 `_trace.` 使用。`TraceInstanceHub` 最多 4 个实例，各有独立行缓冲。

**11 处 `_trace.` 的分布（第四轮指出我数错了）**：只有 **5 处**在 `LocateTrace` 里（`EvidenceLocator.cs:183,202,211,217,229`）；其余 6 处是 `LocateSignal`（:141，`TryResolveMessage`）、四个报告方法（:104,112,126,133）、以及清空选中的分支（:67）。**改依赖形态要覆盖全部 11 处，不是只改 `LocateTrace` 一处。** 我上一版写「`LocateTrace` 内 11 处」是错的。

**要支持「按活动实例定位」，必须改依赖形态，不是改一句分支。**

**改造方案**（第四轮 Blocking 5a：上一版的 `Func<string?>` + `FirstExistingTraceInstanceId()` 是悬空调用——`TraceInstanceHub.Instances` 只给 `TraceViewModel`，**不带实例 ID**，没法从它反查 ID；也没有任何接口能枚举「全部实例 ID」）：

```csharp
// 构造参数：从固定的 TraceViewModel 改为「按实例 ID 解析 + 可枚举实例 ID」
public EvidenceLocator(
    WorkspaceContext context,
    Func<string, TraceViewModel?> resolveTrace,       // 实例 ID → VM，找不到返回 null
    Func<IReadOnlyList<string>> traceInstanceIds,     // 当前全部 Trace 实例 ID（按注册顺序）
    Func<string?> activeViewInstanceId,               // 当前活动视图的实例 ID（可能是非 Trace 视图）
    SignalViewModel signal)
```

**`traceInstanceIds` 的真实来源**：`AppShell._traceInstances`（`Dictionary<string, TraceViewModel>`，`AppShell.xaml.cs:99`）的 `Keys`。它既持有 ID 又持有 VM，是唯一能同时回答「有哪些实例」与「某 ID 对应哪个 VM」的登记处。接线：`() => _traceInstances.Keys.ToArray()`。**`TraceInstanceHub` 不够用**——它只有 VM 列表（`Services/Trace/TraceInstanceHub.cs:52-56`），没有 ID。

**线程**：`_traceInstances` 是普通 `Dictionary`，读写都在 UI 线程（增删在视图移除/新建路径，枚举在 `OnSelectedEvidenceChanged`）。`UdsSelectionPublisher` 订阅的是 `UdsViewModel.SelectedTransaction`，由 DataGrid 选中驱动，同样在 UI 线程。**两条路径同线程，不需要加锁**——但实现时不要把它挪到后台线程去调。

**`activeViewInstanceId` 的真实来源**：`IWorkspaceDockHost.ActiveViewInstanceId`（`Workspace/Wpf/IWorkspaceDockHost.cs:80`）。它是「活动视图」而不是「活动 Trace 实例」——用户可能正开着 `uds.did`，此时活动视图不是 Trace，要靠下面的回退逻辑。

`LocateTrace` 内部：

```csharp
private void LocateTrace(EvidenceRef evidence)
{
    var instanceId = ResolveTargetTraceInstanceId();
    if (instanceId is null) { ReportFailure("没有打开的追踪视图，无法定位"); return; }
    if (_resolveTrace(instanceId) is not { } trace) { ReportFailure("目标追踪视图不可用"); return; }

    // 以下 5 处 _trace. 用 trace 局部变量替代
    ...
}

/// <summary>
/// 目标实例：活动视图本身是 Trace 就用它；否则按注册顺序取第一个存在的实例。
/// 两者都没有 → null（无任何 Trace 视图）。
/// </summary>
private string? ResolveTargetTraceInstanceId()
{
    if (_activeViewInstanceId() is { } active && _resolveTrace(active) is not null)
        return active;
    foreach (var id in _traceInstanceIds())
        if (_resolveTrace(id) is not null) return id;
    return null;
}
```

**`ReportFailure` / `ReportStale` / `ClearFailure` / `ClearStale` 的写入目标（第三轮指出，第四轮确认仍未落实）**：现有实现固定写主实例的页头文案（`EvidenceLocator.cs:104,112,126,133`）。改造后**写解析出的目标实例的页头**——用户看的就是那个实例，错误提示必须出现在他眼前。若目标实例解析失败（无任何 Trace），退回写主实例（`_resolveTrace("trace")`，它总是存在）。

这四个方法要拿到「目标实例」这个局部变量。实现上不是每个方法各解析一次，而是把目标实例作为参数传进去：

```csharp
private void ReportFailure(string reason, TraceViewModel? target = null)
{
    _context.ReportLocateFailure(reason);
    (target ?? PrimaryTraceOrNull())?.LocateFailureText = reason;
    _signal.LocateFailureText = reason;
}
// ClearFailure / ReportStale / ClearStale 同形。
// 调用点传上 ResolveTargetTraceInstanceId() 解析出的 trace；拿不到就传 null 走主实例兜底。
```

**`LocateSignal` 的 :141 那处 `_trace.TryResolveMessage` 同样要换**：DBC 解析与实例无关（同一个 DBC），但**失败文案要写到目标实例**。所以 `LocateSignal` 也要先解析目标实例，用它调 `TryResolveMessage`，再用它上报。

**清空分支的 :67 那处**：`OnSelectedEvidenceChanged(null)` 里 `_trace.SelectedEntry = null`。多实例下这**只清主实例**，其余实例的选中还亮着——用户会看到「另一个 Trace 窗口里还高亮着一行，但 evidence 已经清了」。正确做法是对 `_traceInstanceIds()` 里每个实例都清。这是第四轮那 6 处之一，别漏。

**`PrimaryTraceOrNull()` 不是新概念**：它就是 `_resolveTrace("trace")`。主实例 ID 是常量 `"trace"`（`TraceInstanceFactory.cs:50`），且 `TraceInstanceFactory.Create("trace")` 保证它总是存在（必要时重新注册）。保留这个兜底是为了「所有 Trace 视图都关了」时错误文案还有个地方可写。

**「没有打开的追踪视图」这个新分支的判据**：`ResolveTargetTraceInstanceId()` 返回 null，即活动视图不是 Trace **且** `_traceInstanceIds()` 为空。注意**不能**用 `_resolveTrace("trace") is null` 判断——主实例 VM 可能还在 `_traceInstances` 里，只是它的视图被移除了（`OnViewInstanceRemoved` 会同时移除，见 `AppShell.xaml.cs:775-779`，所以正常路径下两者一致；但判断要按 ID 列表，不按单个 VM）。

**「不跨实例搜索」的文案必须换（第三轮 Blocking 5b）**

现有淘汰判定（`EvidenceLocator.cs:229-239`）是「同 ID + 同通道且时间戳更新 → 已淘汰；否则尚未收到」。多实例下这个判定会给出**错误结论**：目标帧可能好好地躺在另一个实例的缓冲里。

**新文案**：当目标实例里找不到目标帧时，**先检查其他实例是否持有该帧**：

| 情况 | 文案 |
|---|---|
| 其他实例有这一帧 | 「目标帧在另一个追踪实例中（`<该实例的 ID>`），本批不跨实例定位」 |
| 所有实例都没有，且时间戳早于最旧行 | **沿用现有文案**「原帧已被 MaxRows 淘汰，不在 Trace 窗口中」（`EvidenceLocator.cs:237-239`）——已有测试断言这句（`Views/LocateFailureBannerVisibilityTests.cs:209`），不新造文案 |
| 所有实例都没有，且时间戳晚于最新行 | **沿用现有文案**「原帧尚未出现在 Trace 窗口中（可能还没收到）」（`EvidenceLocator.cs:239`） |

**多查一遍其他实例是有代价的**（最多 4 个实例 × 各自 `Entries` 遍历），但这只发生在**定位失败**路径上，不是热路径。而「给错误的淘汰结论」是不可接受的——用户会以为数据丢了。

**实例名从哪来（第四轮 Blocking 5a 的第二半）**：文案里的 `<该实例的 ID>` 必须是**真实 ID**（`trace` / `trace#2` / …），不是写死的 `trace#2`。实现上遍历 `_traceInstanceIds()` 时，对每个 ID 调 `_resolveTrace(id)` 拿到 VM，再在它的 `Entries` 里查——**ID 与 VM 是同一次遍历里成对拿到的**，不存在「有 VM 没 ID」的问题。找到匹配的那对，就把那个 ID 填进文案。

```csharp
// 定位失败后，在全部实例里找目标帧
foreach (var id in _traceInstanceIds())
{
    if (id == targetInstanceId) continue;              // 已经查过目标实例
    if (_resolveTrace(id) is not { } other) continue;
    if (ContainsFrame(other, evidence))
    {
        ReportFailure($"目标帧在另一个追踪实例中（{id}），本批不跨实例定位", trace);
        return;
    }
}
// 全部实例都没有 → 再判「已淘汰」还是「尚未收到」（用目标实例的行做判据）
```

**`ContainsFrame` 的四项判定必须与 `LocateTrace` 的查找循环一致**（同 ID + 同格式 + 同通道 + 同时间戳，跳过 `IsEvicted`）。写成「只看 ID」会让「另一实例里同号不同帧」误报成「目标帧在那儿」。抽成一个私有方法，两处共用，不要各写一遍——第四轮那类「计数/匹配口径不一致」的缺陷就是这么来的。

**「已淘汰 vs 尚未收到」的判据保持在目标实例内**（`EvidenceLocator.cs:229-235` 的现有逻辑不变，只把 `_trace` 换成目标实例）。**不要**改成扫全部实例：`TraceInstanceHub.AppendBatchAsync`（`Services/Trace/TraceInstanceHub.cs:104-120`）把同一批帧扇出给所有已注册 sink，**同一时刻注册的实例看到完全相同的帧流**；晚注册的实例只是起点更晚，它最旧的行就已经比目标新。扫全部实例会把「这个实例根本没收到过（注册太晚）」误判成「已淘汰」——前者是「这个窗口看不到，早点开就能看到」，后者是「等不回来」。两种结论对用户的意义相反。

**注意这与上一段不矛盾**：「其他实例是否持有该帧」要扫全部实例（正查，找到了就说找到了）；「是否已淘汰」只看目标实例（负判，只能证明这个实例滚过了）。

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

**第二轮审核指出：这不是局部签名补充。** 现状是：

```csharp
// WorkspaceViewController.cs:23-24, 33-38
private readonly Action _domainStop;                    // 无参
// TryClose 里（:263-266）
if (policy.Modifiers.HasFlag(CloseModifier.DomainStop)) _domainStop();
```

改成按视图分派必须同时改**构造器参数类型**与**全部调用点**（`AppShell.xaml.cs` 里的构造）。

#### 5.2.1 最终方案：`DomainStop` 接收视图 ID，确认仍在它之前

**问题**：UDS 的确认条件是运行时状态（是否刷写中），不是静态 `ViewClosePolicy` 能表达的。而 `TryClose` 的 `confirm` 在 `DomainStop` **之前**。

**如果不改 `TryClose`，在 `DomainStop` 里弹确认会怎样**：用户点「否」，`DomainStop` 返回，但 `TryClose` 继续执行 `_host.Close(viewInstanceId)` 与 `CompleteRemoval`——**视图照样被移除**，取消不再是零副作用。这是第二轮 Blocking #5 的核心。

**最终方案：把确认前置到 `confirm` 委托里，`DomainStop` 只负责停。**

`AppShell` 构造 `WorkspaceViewController` 时传的 `confirm` 委托改成接收足够的信息：

```csharp
// 新签名：confirm 拿到实例 ID 与已解析的 policy
Func<string, ViewClosePolicy, bool> confirm = (instanceId, policy) =>
{
    // UDS 的条件确认：只在「关最后一个 uds.* 且正在刷写」时弹。
    if (_viewController.ResolveTypeId(instanceId) is { } t && t.StartsWith("uds.", StringComparison.Ordinal)
        && IsLastLiveUdsInstance(instanceId)
        && Uds.Flash.IsFlashing)
    {
        return _prompt.Confirm("刷写进行中", "关闭最后一个诊断视图会立即中止正在进行的刷写。…", Owner);
    }
    // 其余沿用既有逻辑（Replay/Script 的 Confirm 修饰）。
    return true;
};
```

`WorkspaceViewController.TryClose` 的 `confirm` 参数类型从 `Func<ViewClosePolicy, bool>` 改为 `Func<string, ViewClosePolicy, bool>`。**这是一处真实的公开签名改动**，影响 `TryClose` 的所有调用点与既有测试。

**为什么值得改**：不改的话，「取消」就是假的——用户点「否」视图还是没了。这是正确性问题，不是风格问题。

#### 5.2.2 `DomainStop` 的新签名

```csharp
// 构造器
public WorkspaceViewController(
    WorkspaceViewRegistry registry,
    IWorkspaceDockHost host,
    Func<string, ViewClosePolicy> closePolicyResolver,
    Action<string> domainStop)      // ← 从 Action 改为 Action<string>
```

`TryClose` 里改为 `_domainStop(viewInstanceId)`。

`AppShell` 的实现：

```csharp
private void DomainStopForClose(string viewInstanceId)
{
    var typeId = _viewController?.ResolveTypeId(viewInstanceId);
    if (typeId is null || !typeId.StartsWith("uds.", StringComparison.Ordinal)) return;

    // 确认已在 confirm 委托里做过（见 §5.2.1），这里只管停。
    _udsViewModel.Session.StopForWindowClose();
    _udsViewModel.Flash.StopForWindowClose();
    _udsViewModel.Dtc.StopForWindowClose();
    _udsViewModel.LogAnalysis?.StopForWindowClose();
    _udsViewModel.Params.StopPolling();
}
```

**注意：这里没有「是不是最后一个」的判断。** 因为 `ResolveClosePolicy` 对 UDS 返回的 policy 本身就该区分——见下。

#### 5.2.3 「最后一个」的判定放在 policy 解析里

`DomainStop` 只在 policy 带 `DomainStop` 修饰时才被调用。所以「是不是最后一个」决定的是**policy 返回什么**：

```csharp
private ViewClosePolicy ResolveClosePolicy(string viewInstanceId)
    => _viewController?.ResolveTypeId(viewInstanceId) switch
    {
        "trace" => ViewClosePolicy.Hide(),
        "replay" => ViewClosePolicy.RemoveWithStopAndConfirm(),
        "script" => ViewClosePolicy.RemoveWithStopAndConfirm(),
        { } t when t.StartsWith("uds.", StringComparison.Ordinal) =>
            // 最后一个 uds.* → 移除并停领域；否则只移除，不停。
            IsLastLiveUdsInstance(viewInstanceId)
                ? ViewClosePolicy.RemoveWithStop()
                : ViewClosePolicy.Remove(),
        _ => ViewClosePolicy.Hide(),
    };
```

**这解决了第二轮指出的「flash-last 冲突」**：关 `uds.flash` 本身时，若它还有别的 `uds.*` 同伴，policy 是 `Remove()`——不停、不确认。若它恰好是最后一个，policy 是 `RemoveWithStop()`，确认委托按 §5.2.1 弹框。**两条规则不冲突，因为「是不是最后一个」先于「是不是 flash」。**

#### 5.2.4 存活判定

`IsLastLiveUdsInstance(instanceId)` 基于 `WorkspaceViewController` 的现有状态表实现（`_states` 字典，`StateOf` 已暴露）：

| 状态 | 算不算「还活着」 | 理由 |
|---|---|---|
| `Visible` | **算** | 用户正看着 |
| `Hidden` | **算** | 实例保留、可唤回；`StopForWindowClose` 会断掉它背后的 TesterPresent |
| `NotCreated` | **不算** | 目录里有但从未物化，没有后台任务可停 |
| `Removed` | 不算 | 已经关了 |
| `Failed` | 不算 | 实例化失败，没有后台任务 |

实现上新增 `WorkspaceViewController.HasOtherLiveInstanceOfPrefix(string instanceId, string prefix)`，遍历 `_states` 即可。**不需要新增 `InstanceIds` 之类的接口**——`_states` 就在控制器里。

### 5.2a 产品关闭入口

**审核指出：现有承载库的 Close/Hide 被禁用了**（`AvalonDockWorkspaceHost.cs:183-211`），显式 Remove 只有 Trace 一个入口。如果本批不新增 UI 命令，§9.2 的真实 WPF 验收根本执行不了。

**新增命令**：视图菜单里的「关闭当前视图」，调用：

```csharp
_viewController.TryClose(
    activeInstanceId,
    confirm: (id, policy) => ConfirmClose(id, policy),
    policyOverride: null);        // ← 不传 override，让 ResolveClosePolicy 决定
```

**第二轮审核指出：传 `policyOverride: ViewClosePolicy.Remove()` 会绕过 `ResolveClosePolicy` 的 `RemoveWithStop()`，五项停止不会执行。** 这是真的——所以**必须传 `null`**，让解析器按 §5.2.3 决定。Trace 的显式移除仍可传 override（它本来就只要 `Remove`，没有领域停止）。

本批必须新增：视图菜单里的「关闭当前视图」命令（或每个 UDS 视图上的关闭按钮）。**它走 `policyOverride: null`（与上面 §5.2a 的代码块一致），让 `ResolveClosePolicy` 按 §5.2.3 决定 `Remove()` 还是 `RemoveWithStop()`。** 这是 §5 能被验收的前提。

### 5.3 刷写确认与两条关闭路径

现有 `UdsWindow.OnClosing` 在刷写中弹确认框。视图结构下：

- **关闭 `uds.flash` 视图本身**：不确认。刷写继续跑（它在 `uds.flash` 之外也有状态，主窗口状态栏能看到）。
- **关闭最后一个 `uds.*` 视图**：确认。文案沿用现有「刷写进行中，关闭诊断会立即中止正在进行的刷写…」。
- **应用退出**：见下。

**`ShouldSkipCloseConfirm` 不能「保留」（第二轮审核 Important，我上一版写错了现状）**

**现状核实（第二轮修正）**：

| 事实 | 证据 |
|---|---|
| 主窗口退出时**会**对刷写弹确认 | `AppShell.OnClosing` 调 `ShouldCancelExit(Prompt, IsFlashingNow(), HasUnsavedScriptNow(), this)`（`AppShell.xaml.cs:196-203`） |
| `ShouldSkipCloseConfirm` 依赖 `UdsWindow.Owner is AppShell { IsClosing: true }` | `UdsWindow.xaml.cs:58-72` |
| `App.RunShutdownAsync` **只调 `host.StopAsync`**，没有调协调器 | `App.xaml.cs:254-313` |
| 刷写实际靠 `ApplicationStopping` 链接 token 取消 | `FlashPanelViewModel` 的 `_linkedLifetimeCts`（`FlashPanelViewModel.cs:553-557`） |

所以：

- 我上一版写「应用退出不弹 UDS 确认」是**错的**——主窗口那一层会弹，而且应该弹。
- 我上一版写「退出由协调器统一 Stop」也是**错的**——协调器根本没接进 `App.RunShutdownAsync`。

**本批的实际规定**：

| 路径 | 触发 | 行为 |
|---|---|---|
| **用户关闭 UDS 视图** | 视图菜单「关闭当前视图」 | 走 `TryClose`；§5.2.1 的条件确认；取消则零副作用 |
| **应用退出** | `AppShell.OnClosing` → `App.OnExit` | **保持现状不动**。主窗口的 `ShouldCancelExit` 已经覆盖刷写确认；`App.OnExit` 的 `Flash.CurrentRunTask` 等待（5s 上限）已经覆盖句柄释放。**本批不改这条路径。** |

**删掉 `UdsWindow` 后 `ShouldSkipCloseConfirm` 的去向**：它随 `UdsWindow` 一起删除。**不需要替代品**——它的唯一作用是「级联关二级窗口时跳过重复确认」，而 UDS 变成工作区视图后不再是二级窗口，不存在级联关系。

**本批不把协调器接进 `App.RunShutdownAsync`**：那是 3b 的遗留缺口，属于全局测量批次的范围，不该在 UDS 子 spec 里顺手改。**记录为已知缺口**，在 §9.3 里标明。

**验收**（第二轮要求）：现有 `AppShellExitGuardTests` 覆盖「刷写中退出弹确认」。本批只加一条：**删掉 `UdsWindow` 后这条测试仍绿**（证明退出确认不依赖 UdsWindow 存在）。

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
| 事务超时（P2 或 P2* 到期） | 该事务标 **`TimedOut`**（不是 `Orphan`），UI 显示「响应超时」；不删除 |
| 响应无对应请求 | 建 `Orphan` 事务，UI 单列，不混进正常事务 |
| 刷写中关闭 `uds.flash` | 不确认，刷写继续；主窗口状态栏仍显示刷写中 |
| 刷写中关闭最后一个 `uds.*` | 确认框，文案同现状 |
| 主窗口退出 | 走 `AppShell.OnClosing` 的 `ShouldCancelExit`（刷写中会确认）。`ShouldSkipCloseConfirm` 随 `UdsWindow` 删除，不再有「级联跳过」这一层——工作区视图不是二级窗口 |
| 定位到已被环形缓冲淘汰的事务 | 事务已不在列表里，无法选中，无需处理；若证据已发布后被淘汰，Trace 仍能定位（证据自带帧身份） |

## 9. 验收映射

### 9.1 自动测试

| 项 | 测试 |
|---|---|
| 6 个视图注册且能力位正确 | `Workspace/ViewRegistryTests`（既有，加 UDS 用例） |
| 入口基线 `uds.online` 已无残留 | `Workspace/EntryBaselineReconciliationTests`（既有，加断言） |
| **`MessageReassembled` 携带首帧身份，多帧时不被 CF 覆盖** | `Core/Uds/IsoTpLayerTests`（既有，扩充；**关键**：第二轮 Blocking #2） |
| 单帧消息：`MessageReassembled` 携带 SF 自身的帧身份 | 同上 |
| **五处重置路径都清掉 `_rxFirstFrame`**（FF 超长 / 序号错误 / 重组完成 / N_Cr 超时 / `Reset()`） | 同上（**关键**：身份会跨轮泄漏） |
| `MessageReassembled` 订阅者抛异常不影响 `MessageReceived`，也不抛到读线程 | 同上（**第二轮 Important**：异常隔离） |
| 既有 `MessageReceived(byte[])` 行为零变化 | 同上（回归） |
| 事务配对：请求→正响应 | `Services/Uds/UdsTransactionTrackerTests`（新增） |
| 事务配对：请求→否定响应（终态 NRC） | 同上 |
| **NRC 0x78 不闭合事务，后续正响应正确配对** | 同上（**关键**：第一轮 Blocking #4） |
| 连续两次 0x78 后正响应 | 同上 |
| **首次响应等 P2，收到 0x78 后切 P2\*** | 同上（**第二轮 Blocking**：分段超时） |
| 超时转 `TimedOut`（可控时钟） | 同上 |
| 响应无请求 → `Orphan`（与 `TimedOut` 区分） | 同上 |
| 环形缓冲淘汰最旧 | 同上 |
| **扫描器：无 Pending 时不空转；Pending 清空后停止** | 同上（**第二轮要求**） |
| **扫描间隔下界 50ms**（P2=1ms 时不空转） | 同上 |
| **`RequestName` 映射：0x22 拼 DID 号，未知 SID 回落 `XX 请求`** | 同上 |
| 刷写栈事务进 `_flash` 容器，`Origin == Flash` | `Services/Uds/FlashTransactionTrackingTests` |
| 刷写事务不挤占诊断环形缓冲 | 同上 |
| **副栈 Dispose 时退订追踪器**（再发响应不再进 `_flash`） | 同上（**第二轮要求**） |
| 选中事务发布 `EvidenceRef`（origin = Uds，字段来自响应帧） | `Workspace/Context/UdsEvidencePublishTests`（新增） |
| **`Pending` / `TimedOut` 事务不发布证据** | 同上 |
| Signal 证据仍走 `LocateTrace`（回归） | `Workspace/Context/EvidenceLocatorTests`（既有，加断言） |
| Trace 证据仍走 `LocateSignal`，不回定位自己（回归） | 同上 |
| UDS 定位失败各分支（帧被过滤 / 已淘汰 / 源断开 / 无 Trace 实例） | 同上 |
| **多 Trace 实例时定位到活动实例，不跨实例搜索** | 同上（**第二轮 Important**） |
| **目标帧在另一实例时给出专属文案**（不是「已淘汰」） | 同上（**第三轮 Blocking 5b**） |
| `EvidenceLocator` 改造后 Signal 与 Trace 的既有定位行为不变 | `Workspace/Context/EvidenceLocatorTests`（回归） |
| **功能寻址 0x28 不产生请求事务** | `Services/Uds/UdsTransactionTrackerTests`（新增）（**第三轮 Blocking 2a**） |
| **`Orphan` 可选中并发布证据；`Pending`/`TimedOut` 不发布** | `Workspace/Context/UdsEvidencePublishTests`（新增）（**第三轮 Blocking 4b**） |
| **响应字段不全时不构造 `EvidenceRef`**（无 `?? 0` 兜底） | 同上（**第三轮 Blocking 4a**） |
| **`ResponseFrameIsExtended` 缺失时也不构造**（否则退化成三项匹配） | 同上（**第四轮 Blocking**） |
| **`SignalSelectionPublisher` 显式传 `Origin: Signal`**，信号侧证据仍走 `LocateTrace` | `Workspace/Context/SelectionPublisherTests`（既有）+ `EvidenceLocatorTests`（**第四轮自查**：默认值会让方向反掉） |
| **`EvidenceLocator` 清空选中时清全部实例**，不只主实例 | `Workspace/Context/EvidenceLocatorTests`（**第四轮**：:67 那处） |
| **`uds.logAnalysis` 单独打开时有 ODX 导入入口**，且与 `uds.session` 写同一个 ODX 库 | `Views/UdsLogAnalysisViewLayoutTests`（结构测试，照 `UdsWindowLayoutTests` 的 `XDocument` 模式）+ `ViewModels/Uds/UdsLogAnalysisViewModelTests` |
| **`Reset()` 清空 `_rxFirstFrame`**（换 ECU 后不串身份） | `Core/Uds/IsoTpLayerTests`（既有，扩充；**第三轮 Blocking 1a**） |
| 关 `uds.did` 但 `uds.dtc` 还在 → policy 是 `Remove()`，不停 | `Workspace/UdsViewCloseTests`（新增） |
| 关最后一个 `uds.*` → policy 是 `RemoveWithStop()`，停 5 项 | 同上 |
| **关闭入口传 `policyOverride: null`**（不绕过 `RemoveWithStop`） | 同上（**第二轮 Blocking**） |
| **确认在停止之前**：点「否」→ 视图仍在（`Visible`）、五项未停 | 同上（**第二轮 Blocking**：断言顺序与零副作用） |
| `Hidden` 的 `uds.*` 算活着，阻止组合关闭 | 同上 |
| `NotCreated` / `Failed` 不算活着，不阻止 | 同上 |
| **最后一个恰好是 `uds.flash` 时：policy 是 `RemoveWithStop()`，要确认** | 同上（**第二轮 Blocking**：flash-last 冲突） |
| 刷写中关 `uds.flash` 但还有别的 `uds.*` → 不确认 | 同上 |
| **通信参数有未保存编辑时关 `uds.session` → 要确认；点「否」视图保留** | 同上（**第二轮 Important**） |
| 删掉 `UdsWindow` 后 `AppShellExitGuardTests` 仍绿 | `Windows/AppShellExitGuardTests`（既有，不改） |
| 移动视图后表格状态不重置 | `Workspace/UdsViewMoveTests`（新增）（§13.2#2 的 UDS 子项） |
| **复合入口：三个视图依次打开，最终激活 `uds.dtc`；某个失败不回滚其他** | `ViewModels/Uds/AppShellViewModelUdsTests`（新增） |

### 9.2 真实 WPF 操作验收

1. 打开「UDS 诊断」复合入口，`uds.session` + `uds.did` + `uds.dtc` 三个视图出现且可并排拖动。
2. 连接 ECU，读一个 DID，选中该事务 → Trace 跳到对应的**响应**帧（§13.2#3 的 UDS 子项；本批只做响应侧，理由见 §1.1a）。
3. 把 `uds.did` 拖成浮动再停回，DID 表格的滚动位置与选中行不重置（§13.2#2）。
4. 开 TesterPresent，关闭 `uds.did`（`uds.session` 还开着）→ TesterPresent 仍在跑。
5. 再关闭 `uds.session`（最后一个 `uds.*`）→ TesterPresent 停止，主窗口状态栏徽章消失。
6. 刷写中关闭最后一个 `uds.*` → 弹出确认框；点「否」刷写继续。

### 9.3 本批不认领

| §13.2 | 原因 |
|---|---|
| **#3 的「定位请求帧」** | spike 结论：出站帧无通道/时间戳，`LocateTrace` 四项匹配缺两项，现有架构下不可实现。本批改为定位响应帧（§1.1a） |
| **#3 的 Trace→UDS 反向** | 从一帧 CAN 反查它属于哪条 UDS 事务，需要反向索引且多帧归属会变，属独立工作量 |
| **#6 / #14 的 AI 部分** | 属 AI Handoff 子 spec；本批只提供证据模型 |
| **#2 的 XCP 子项** | 属第 5 批 |
| **日志分析的数据来源与资源恢复** | 属工作区批次（总 spec §8 完整实现） |
| **协调器接入 `App.RunShutdownAsync`** | 3b 的遗留缺口（`App.xaml.cs:254-313` 只调 `host.StopAsync`）。属全局测量批次，不在 UDS 子 spec 里顺手改 |
| **PCAN 自发回显（`PCAN_ALLOW_ECHO_FRAMES`）** | 可行但代价大：改连接初始化、全部 sink 多收一份、自建请求侧重组。若将来要补请求侧定位，单独立项 |

## 10. 决策记录

| 决策 | 选择 | 理由 | 代价 |
|---|---|---|---|
| **A：范围** | 在线 5 个 Tab + 组合关闭；日志分析单列 | 日志分析是离线功能（读 ASC/BLF），与在线诊断的数据来源、资源恢复不同；混在一起会把「文件指纹」的设计摊薄 | 离线视图本批只有壳，资源恢复要等工作区批次 |
| **B：证据模型** | 在线建事务模型（本批做） | §13.2#3 的正解；AI Handoff 也依赖它 | 本批最大的新造件 |
| ~~**C：抓帧位置**~~ | ~~`IsoTpSinkAdapter` 旁路读 PCI~~ | **已否决（第一轮）**：请求帧不经过适配器；多帧会串线 | — |
| ~~**C（第二版）**~~ | ~~`IsoTpLayer` 加 `RequestFrameSent` + `MessageReassembled`~~ | **已否决（spike）**：出站帧的 `Channel`/`Timestamp` 是 `default`，`RequestFrameSent` 抓到的帧无法被 `LocateTrace` 匹配 | — |
| **C（最终）：抓帧位置** | 只在接收侧：`IsoTpLayer` 内部保存 `_rxFirstFrame`，新增 `MessageReassembled(byte[], CanFrame)` 一个事件 | 响应帧的 `CanFrame` 在 `ProcessFrame` 入参里就有真实通道与时间戳；只加一个事件，不动发送侧 | 改 Core 层的私有方法与一个公开事件；五处重置路径都要清 `_rxFirstFrame` |
| **C0：证据指向** | **响应帧**，不是请求帧 | 请求帧没有可定位身份（spike 结论）。响应帧天然有 | 用户看不到「我们发了什么」，只能看到「ECU 回了什么」 |
| **C2：定位分派** | `EvidenceRef` 加 `Origin` 枚举 | 靠「有无 SignalName」猜来源会把 UDS 送错分支；靠「有无 FrameIdRaw」猜会改变 Trace 既有行为。显式标记是唯一不破坏现状的办法 | `EvidenceRef` 是共享值对象，加字段要保证默认值兼容所有既有构造点 |
| **C3：NRC 0x78** | 单独建模为「未终止」，不闭合事务 | `UdsClient` 自己就是这么处理的（`TransportFlow.cs:477-505`）；一律当终止会把长响应提前判失败 | 需要 `ResponsePendingCount` 与超时重算 |
| **C4：超时** | 读运行时 P2*，不用固定 5 秒；需要定时扫描 | P2* 可在通信参数面板改；写死 5 秒在改过之后就是错的。没有调度入口则 Pending 永不超时 | 引入一个 `PeriodicTimer`，需定义其生命周期 |
| **C5：刷写栈** | 追踪，共享一个追踪器，`Origin` 区分 | 刷写是用户最需要回溯的场景；不追踪等于砍掉最有价值的部分 | `SecondaryFlashStack` 加构造参数 + 挂/摘生命周期；刷写事务单独存储不进环形缓冲 |
| **D：关闭触发** | 最后一个 `uds.*` 视图关闭时才停 | 多视图下「关任一个就全停」会误伤 | 「存活」判定要定义 `Hidden`/`NotCreated`/`Failed` 的归属 |
| ~~**D2：关闭机制**~~ | ~~给 `ViewDescriptor` 加 `Action`~~ | **已否决（审核 Blocking #5）**：现成有 `ViewClosePolicy` + `DomainStop` 编排，新加一套会形成两条分派路径，且确认顺序会变成「先停再问」 | — |
| **D2（修订）：关闭机制** | 补完既有 `DomainStopForClose`（它现在是注释里写着「批次 2 接 UI 关闭入口时改为按视图分派」的占位实现） | 复用既有编排，确认仍在停止之前 | `TryClose` 的 `confirm` 委托要能拿到「是不是最后一个」才能做条件确认，需改签名 |
| **E：旧窗口** | 直接删除 `UdsWindow` | 不留双真相源 | 回退粒度粗；22 个文件 / 90 处引用 + 2 个测试文件要一并处理 |
| **F：事务容量** | 常驻，环形缓冲 5000 条 | 可回溯 + 内存有上限 | 超出后最旧的事务不可见（证据已发布的不受影响） |
| **G：会话视图命名** | `uds.session` | 它装会话切换/安全访问/TesterPresent，是诊断会话的控制面 | 通信参数也在这个视图里，名字略窄 |

## 11. 实施风险

| 风险 | 说明 |
|---|---|
| **`UdsViewModel` 的窗口级状态要清理** | `LogAnalysisTabIndex` / `TransportParamsTabIndex` / `IsOnlineTab` / `IsLogAnalysisTab` 在视图结构下无意义。2026-12-01 精确计数：`UdsWindow.xaml` 6 处，`.cs` 与测试 20 处，合计 26 处。删除时要连带改 `UdsWindowLayoutTests`（该测试按 XAML 顺序核对常量） |
| **6 个视图共享 1 个单例 VM** | 视图的挂载/卸载不等于 VM 的生命周期。`Params.StartPolling` 现在挂在窗口的 `DataContextChanged`，要改挂到 `uds.session` 视图的挂载。输出日志同理（见 §3.2b） |
| **Core 层两处改动** | ① `IsoTpLayer`：新增 `MessageReassembled(byte[], CanFrame)` 事件 + `_rxFirstFrame` 字段，五处重置路径都要清它，且 `HandleConsecutiveFrameLocked` 改返回 `(byte[], CanFrame)?`。② `UdsClient`：`SendRequestInternalAsync` 里通知追踪器，需要构造注入一个可选追踪器引用。两处都是**可选注入 + 只读观测**，不改协议逻辑；null 时行为与现在完全一致 |
| **`TryClose` 的 `confirm` 签名要改** | 从 `Func<ViewClosePolicy, bool>` 改为 `Func<string, ViewClosePolicy, bool>`，`DomainStop` 从 `Action` 改为 `Action<string>`。影响全部调用点与既有测试。不改的话「取消关闭」是假的（视图照样被移除） |
| **`EvidenceRef` 是共享值对象** | 加 `Origin` 字段影响 `WorkspaceContext`、`EvidenceLocator` 与全部发布者。默认值必须是 `Trace`，`SignalSelectionPublisher` 要显式改传 `Signal`。改错会让 Signal→Trace 联动静默失效 |
| **删除窗口影响 22 个文件 / 90 处** | 2026-12-01 按 `.cs`+`.xaml` 口径精确计数。需要逐个确认是「构造窗口」还是「引用类型名」。`UdsWindowTests.cs`（530 行）与 `UdsCloseGuardTests.cs`（78 行）要迁移或删除 |
| **`UdsLogAnalysisView` 已是独立 `UserControl`** | 根节点就是 `<UserControl>`（`Views/UdsLogAnalysisView.xaml:1`），现在只是在 TabItem 内设 `DataContext="{Binding LogAnalysis}"`。**不需要改控件类型**；真正要做的是给它一个视图工厂、处理 `DataContext` 所有权与关闭/清空语义 |
| **`EvidenceLocator` 的依赖要重构** | 从固定持有 `TraceViewModel` 改为 `Func<string, TraceViewModel?>` + `Func<IReadOnlyList<string>>` + `Func<string?>`。全文 11 处 `_trace.` 使用点（5 处在 `LocateTrace`、1 处在 `LocateSignal`、4 个报告方法、1 处清空分支），以及报告方法的写入目标都要改。**这是本批对既有 2b 代码最大的改动**，回归面覆盖全部 Signal/Trace 定位测试 |
| **`uds.session` 视图过载** | 它承载：会话条 + ODX 按钮 + 通信参数（含编辑表单）+ 事务列表 + 输出日志 + 清空按钮。6 个职责挤在一个视图里。本批接受（它们共享同一个单例 VM，拆开反而要处理多个视图间的协调），但**若实施中发现布局不可用，允许拆出 `uds.transactions` 或 `uds.log`**——需在计划里留这个口子 |
| **`TryClose` 的 `confirm` 委托要改** | UDS 的确认条件是运行时状态（是否刷写中），不能塞进静态 `ViewClosePolicy`。要么改 `TryClose` 签名，要么让 `confirm` 委托能拿到 `viewInstanceId` 与「是否最后一个」。这是本批唯一的既有 API 改动 |
| **产品关闭入口缺失** | 承载库的 Close/Hide 被禁用（`AvalonDockWorkspaceHost.cs:183-211`），显式 Remove 只有 Trace。不新增 UI 命令，§9.2 的验收无法执行 |

## 12. 明确不做

- **请求帧定位**（出站帧无可定位身份；回显方案单独立项）
- Trace → UDS 反查（从帧推事务）
- 通信参数独立视图
- 日志分析的数据来源、文件指纹、恢复策略（工作区批次）
- AI Handoff（独立子 spec）
- `view:uds.online` 的向后兼容别名（该 ID 从未实现）
- **UDS 协议逻辑的行为变更**：本批给 `IsoTpLayer` 加的是**只读观测事件**（`MessageReassembled`），不改它的发送、重组、超时、流控逻辑。注意：保存 `_rxFirstFrame` 是新增状态，但它只被观测事件读取，不参与协议判定
- `UdsWindow` 的双入口共存
- 每实例展示状态的持久化（DID/DTC 选中行与过滤，沿用 Trace §7.1 裁决 B）
- 事务历史的持久化（运行时轨迹，不写盘）
- `Hidden` 状态的 UDS 视图的独立后台行为（隐藏即「还活着」，不额外定义）
- 协调器接入应用退出（3b 遗留缺口，属全局测量批次）
- PCAN 自发回显（`PCAN_ALLOW_ECHO_FRAMES`）
