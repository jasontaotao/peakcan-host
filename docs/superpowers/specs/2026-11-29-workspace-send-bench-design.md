# 第 6a 批子 spec：Send / MultiFrame / Bench 工作区迁移

- 日期：2026-12-03（草稿）
- 状态：已实施（Send/MultiFrame/Bench 于 2026-12-03 迁移 `3a075849`；随后统一发送视图于 2026-12-06 取代 Send/MultiFrame 并退役旧视图 `36304c46`，Bench 保留并进入目录；2026-12-28 按 main 核对回填。原状态：待评审；未开始实施）
- 上级：总 spec §12.2 第 6 项、§9.2「总线发送」「台架操作」预设、§10 文档边界
- 同批兄弟文档：`2026-11-29-workspace-dbc-stats-record-design.md`（DBC / Stats / Record）

本批只做三件事：把 Send 发送族、MultiFrame、Bench 接进工作区目录；把
「关窗/隐藏/移动是否改变发送语义」钉死；把全局 Stop 对发送族的完成判据
从「调用了停止命令」收紧到「服务真的停了」。不重写 DBC 编码器、J1939 传输层、
Bench 调度器或 MultiFrame 序列发送服务。

## 1. 现状（回源码核实）

### 1.1 目录与入口

| 能力 | 当前宿主 | 目录状态 | 旧入口 |
|---|---|---|---|
| Send | `send` 已注册，右栏 `Docked` | 已迁移 | 菜单 `ShowSend`、`Ctrl+Shift+1`、右栏标签 |
| MultiFrame | 独立 `MultiFrameSendWindow` + `WindowHostService` | **未注册** | 菜单 `OpenMultiFrame`、SendView「批量发送…」 |
| Bench | 独立 `BenchPanelWindow` + `BenchPanelView` | **未注册** | 菜单 `ShowBenchPanel` |

`WorkspaceViewCatalog` 目前只有 `send`；`multiframe`、`bench` 的入口基线
`newLocation` 分别是 `view:multiframe`、`view:bench`，`migrationStatus` 仍是
`pending`（`2026-11-29-canoe-workspace-entry-map.json`）。

### 1.2 Send 内部

`SendView.xaml` 是单个滚动页，包含四个功能区：

1. **发送帧**：ID/数据/扩展/CAN FD/RTR/BRS/ESI、目标通道、单次发送、批量发送入口。
2. **J1939 多帧**：PGN/优先级/SA/DA/模式（单帧/BAM/RTS-CTS）、载荷、周期、
   单次/开始循环/停止循环。
3. **循环发送**：裸帧周期发送的开始/停止、间隔、成功/失败计数。
4. **帧库**：保存当前帧、加载/删除已存帧。
5. **DBC 模式**：消息下拉、信号值表、单次发送、周期发送开始/停止、限流拒绝计数。

对应 VM 分片：`SendViewModel/FrameSendFlow`、`CyclicFlow`、`LibraryFlow`、
`J1939SendViewModel`、`DbcSendViewModel`。这些子 VM 都是 DI 单例，Send 视图
只负责绑定；本批不改这些链路。

### 1.3 MultiFrame 现状

- `MultiFrameSendViewModel` 是 DI 单例，持有 `Rows`、并发/顺序模式、迭代次数、
  进度、序列库；`SequenceSendService` 按行构建帧并发送。
- `MultiFrameSendWindow` 由 `WindowHostService` 缓存；菜单与 SendView 按钮
  共用同一缓存，所以不会并存两个窗口，但**窗口关闭后序列继续跑**：
  窗口 `Closed` 没有停序列，VM 也不会销毁。
- 全局 Stop 的 `send.multiframe` 参与者执行 `StopCommand`（只 `Cancel()` CTS），
  `IsRunning` 要等 `SendAsync` 的 `finally` 才变 false；参与者却立即返回
  `Stopped`，全局 Stop 可能在序列仍在收尾时宣称已停止。

### 1.4 Bench 现状

- `BenchPanelView` 是 `UserControl`，`BenchPanelWindow` 只负责承载；
  `BenchPanelViewModel` 是 DI 单例，持有卡片/组/武装/发送计划/布局存储。
- 关闭窗口走 `ShowBenchPanel` 里挂的 `Closed` → `BenchPanelViewModel.OnWindowClosed()`：
  停调度器、清所有卡武装、状态回「已停止」，**不删除卡片和值**。
- 图形锁回：控制卡的 `IsUnlocked` 双向绑定 `BenchCardViewModel.IsGraphicallyUnlocked`；
  控件基类有松手/Esc/窗口失活/Unloaded/禁用五条锁回路径，外加「失去选中」。
  当前没有「切换 Tab / 视图被隐藏」这条路径——切走 Bench 标签时控件可能
  仍在视觉树里保持解锁。
- 全局 Stop 的 `bench.cyclic` 参与者调用 `StopAllGroups()`：停表、把所有有控制卡的
  组置为停发、写布局文件；这比手动 `Stop()` 更强，会把「组停发」状态持久化。

### 1.5 全局 Stop 的现状覆盖

`MeasurementParticipantFactory` 已列出全部发送族参与者：

| ParticipantId | 停止入口 | 当前 StopAsync 是否等待真实停止 |
|---|---|---|
| `send.cyclic` | `CyclicSendService.Stop()` | 是（Stop 同步） |
| `send.cyclic.dbc` | `CyclicDbcSendService.Stop()` | 是（Stop 同步） |
| `send.cyclic.j1939` | `J1939CyclicSendService.Stop()` | **否**：BAM/RTS-CTS 在途 tick 不等待 |
| `send.multiframe` | `MultiFrame.StopCommand.Execute` | **否**：只取消，运行任务异步收尾 |
| `bench.cyclic` | `BenchPanelViewModel.StopAllGroups()` | **否**：不等待在途 tick |

`MeasurementParticipantFactoryTests` 目前只有 `send.cyclic` 真正执行了底层停止；
其余四条只断言清单存在。清单全绿不能证明停得住。

## 2. 视图映射与生命周期

### 2.1 注册项

| ViewTypeId | 标题 | 目录 | 能力 | 实例 | 默认放置 | MenuOrder |
|---|---|---|---|---|---|---|
| `send` | 发送 | right | Online \| Write | Single | Docked | 50（不变） |
| `multiframe` | 批量发送 | right | Online \| Write | Single | Floating | 76 |
| `bench` | 台架 | main | Online \| Write | Single | Docked | 55 |

`bench` 只在 `AppShellViewModel.BenchPanel` 非 null 时注册——与 `xcp.realtime`
的可选注册同款；既有测试不注入 Bench 时目录少一项，生产组合根必须注入。

### 2.2 `DefaultPlacement.Floating` 的真实语义

当前 `WorkspaceDockLayoutBuilder.Build` 会把 `Floating` 视图先放进停靠树再
`Float()`，等于**启动就打开一个浮动窗**。MultiFrame 是低频工具，启动即弹窗
不可接受。本批把语义收紧为：

- `Docked`：进入默认骨架，启动可见。
- `Hidden`：不进入默认骨架，菜单/命令打开时物化并停靠。
- `Floating`：**不进入默认骨架**；首次物化（用户从菜单或 SendView 打开）后
  立即 `Detach` 成浮动窗。用户若把它停回主布局，后续唤回保持停靠状态，
  「默认」只影响第一次。

实现点：`WorkspaceViewController.Materialize` 在 `Attach` 成功后，若
descriptor 的 `DefaultPlacement == Floating` 且实例尚未浮动，调用
`IWorkspaceDockHost.Detach(viewInstanceId)`。`WorkspaceDockLayoutBuilder`
跳过 `Floating`（与 `Hidden` 一样不进默认树），但仍保留在目录与菜单里。
宿主尚未 Loaded 时 `Detach` 只建立浮动模型、显示延迟到 Loaded（XCP 批次
已落地的 `ShowWhenHostWindowIsLoaded` 语义）。`Materialize` 不得因此调用一个
会抛错的同步 `Activate`；本批给 `IWorkspaceDockHost.Activate` 一个确定语义：

- 浮动控件已存在：`anchorable.IsActive = true` + `window.Activate()`（现有行为）；
- 浮动模型已建、但承载控件尚未创建（宿主未 Loaded）：只设
  `anchorable.IsActive = true` 并返回，不抛 `InvalidOperationException`；
  浮动窗在 Loaded 后显示时，内容自然成为活动内容；
- 已停靠：只设 `IsActive`（现有行为）。

这样「首次物化 → 浮动 → 激活」在无头 STA 测试和真实启动路径都可执行，
不需要异步等待或修改接口签名。

恢复快照里已经有该实例的锚点（用户上次把 MultiFrame 停回并保存）时，
控制器不按 `DefaultPlacement` 重新浮动：宿主以 `IsViewPlaced` 回答
「骨架里本来有没有它」，只有首次物化且没有锚点时才 `Detach`。

**与总 spec §9.2 的关系**：§9.2 的「总线发送」是**布局预设**，其中
MultiFrame「默认浮动打开」。本批尚未实现预设切换机制；默认骨架不是该预设，
因此不把 MultiFrame 预先打开，避免每次启动都弹一个空的批量发送窗。预设
落地时由预设显式把 `multiframe` 加进布局并浮动；本批的
`Materialize → Detach` 逻辑正好复用。若未来把 MultiFrame 加进默认骨架，
必须同时更新本 spec 与 `WorkspaceDockLayoutBuilderTests`，不能靠改
`DefaultPlacement` 隐式改变启动行为。

### 2.3 关闭策略

关闭策略继续由 `AppShell.ResolveClosePolicyCore` 按类型解析（本批不搬到
`ViewDescriptor`，避免扩大改动面）。

| ViewTypeId | 去向 | 修饰 | 领域停止 | 理由 |
|---|---|---|---|---|
| `send` | Hide | 无 | 无 | 周期发送继续；全局 Stop 是唯一停止入口 |
| `multiframe` | Hide | 无 | 无 | **关窗后台语义**：序列继续跑，可唤回查看进度 |
| `bench` | Remove | DomainStop | `OnWindowClosed()`：停表 + 清武装 + 全部图形锁回 | 旧窗口关闭的既有安全语义，不得退化成静默 Hide |
| `dbc` / `stats` / `record` | Hide | 无 | 无 | 见兄弟文档 |

`bench` 不追加 `Confirm`：旧窗口关闭没有确认，追加会让用户多一次无预期弹窗。
刷写才需要确认；Bench 的停止是可恢复动作（重新武装即可）。

### 2.4 移动 / 隐藏 / 关闭矩阵

| 动作 | Send | MultiFrame | Bench |
|---|---|---|---|
| 拖动为浮动 | 视图/VM 不重建；周期发送继续 | 序列继续 | 卡片/值/武装保留；控件应锁回 |
| 从浮动停回 | 同上 | 同上 | 同上 |
| Hide（关闭标签） | 周期发送继续 | **序列继续** | 不适用（策略是 Remove） |
| Remove（关闭视图） | 不适用 | 不适用 | 停表 + 清武装 + 锁回；卡片和值保留 |
| 应用退出 | 宿主 Dispose；服务停止 | 宿主 Dispose；CTS 取消 | 宿主 Dispose；调度器停 |

「视图/VM 不重建」是宿主契约：`Detach`/`Reattach`/`Hide`/`Show` 只移动
`LayoutAnchorable`，不调用工厂。测试用 `ReferenceEquals` 钉住。

### 2.5 单宿主规则

迁移后每个视图只允许一个宿主：

- `ShowBenchPanel` 改为 `ViewActivated?.Invoke("bench")`，不再
  `WindowHostService.Show(WindowKey.BenchPanel, ...)`。
- `OpenMultiFrame` 与 SendView「批量发送…」都改为激活 `multiframe`；
  SendView 通过 `SendViewModel` 的 `MultiFrameOpenRequested` 事件把意图交给壳，
  壳调用 `ViewActivated("multiframe")`。事件无订阅者时状态栏明确提示不可用，
  不静默无反应。
- `MultiFrameSendWindow` / `BenchPanelWindow` 不再由生产路径创建；窗口类可删除，
  或仅保留给既有窗口级测试，禁止与工作区视图并存。MultiFrame 的 XAML 内容
  抽成 `MultiFrameSendView`（`UserControl`），窗口标题栏的关闭按钮不再进入
  视图；视图关闭由工作区标签的关闭入口统一处理。
- `WindowKey.MultiFrame` / `WindowKey.BenchPanel` 枚举值保留（旧窗口几何状态文件
  仍可反序列化），但生产打开路径不再使用；入口基线把 `window:*` 标
  `sourceRetired`，验证指向目标视图 ID。

### 2.6 持久化边界

- 工作区布局只保存视图 ID、停靠位置、浮动几何；不保存发送任务、序列内容、
  Bench 卡片值/武装。
- Bench 卡片、组、调色板、周期继续走 `BenchPanelStore`（`bench-panel.json`），
  与工作区布局是两份文件、两个所有者，不得互相覆盖。
- MultiFrame 序列库继续走 `SequenceLibrary`；工作区恢复不重建序列。
- 武装是会话级（总 spec §6.2），既不进工作区布局，也不进 Bench 布局。

### 2.7 共享上下文与不共享状态（总 spec §10.5）

本批**不新增** `WorkspaceContext` 发布者：

- Send / MultiFrame / Bench 的选中项、运行状态、卡片和序列不进入共享上下文。
- 既有 Trace 选中帧 → Signal/UDS 的联动不受影响；打开 Send/Bench 不应改变
  `WorkspaceContext` 的当前证据。
- Bench 的 `SelectedCard`、MultiFrame 的 `SelectedRow`、Send 的目标通道和
  各输入框都是视图本地状态，不广播、不持久化到工作区布局。
- 如果后续要把「Bench 卡片选中」作为证据发布，必须另开子 spec，定义来源 ID、
  证据字段和反向定位；本批不得顺手加。

## 2.8 与布局预设的关系

本批只改默认骨架与运行时物化，不实现 §9.2 的预设切换。`Docked`/`Floating`/
`Hidden` 的语义按 §2.2 执行；预设落地时由预设提供视图组合，不能再让
`WorkspaceDockLayoutBuilder.Build` 承担「哪个预设包含谁」的职责。

## 3. 行为设计

### 3.1 Send 内部保留

本批不拆分 Send 的四个功能区，也不把 J1939/DBC 子面板提升为独立视图。
总 spec §9.4 的入口基线继续覆盖 Send 菜单、快捷键和标签；内部按钮不属于
Shell 入口，由本 spec 的 §4 测试逐项确认可达：

- 单帧发送、循环开始/停止、帧库保存/加载/删除；
- J1939 单次/周期开始/停止；
- DBC 模式单次/周期开始/停止；
- 「批量发送…」仍能打开 MultiFrame 视图。

### 3.2 MultiFrame 后台语义

**裁决：关闭/隐藏 MultiFrame 视图不停序列。**

- 序列运行中 Hide 视图 → `SequenceSendService` 继续；`IsRunning` 保持 true；
  重新激活时进度、状态文本、行内容原样显示。
- 只有三种情况停止序列：用户点视图内「停止」、全局 Stop、应用退出。
- 视图关闭不得销毁 VM；VM 是 DI 单例，窗口/视图只是宿主。
- 浮动静默关闭（AvalonDock 浮动窗 X）必须走同一 Hide 语义。AvalonDock 5.1
  在 `CanClose/CanHide=false` 时会静默取消 X，因此宿主通过
  `LayoutFloatingWindowControlCreated/Closing` 取消库关闭并上报
  `IWorkspaceDockHost.CloseRequested`；壳用与标签关闭相同的
  `TryClose(ConfirmClose)` 执行策略。**验收以「隐藏后 `IsRunning` 仍为 true、
  唤回后同一 VM 且进度连续」为准，不以窗口是否还存在为准。**

### 3.3 发送族全局 Stop 的完成判据

全局 Stop 返回时，对每个发送族参与者必须满足：

1. 不会再有新的周期 tick/序列帧被发起；
2. **底层服务/调度器**的运行标志为 false（`CyclicSendService.IsRunning` /
   `CyclicDbcSendService.IsRunning` / `J1939CyclicSendService.IsRunning` /
   `MultiFrame` 的运行任务已结束 / `BenchCyclicScheduler.Status.IsRunning`），
   不能只断言 VM 的 `IsRunning`——VM 标志可能先于底层停表翻转；
3. 已在途的**单帧**发送允许完成（总 spec §6.3），但不得因此让状态又回到
   「运行中」；协调器最终状态必须是 Stopped 或 Faulted，不能是 Running；
4. 失败/未完成必须进 `StopReport`，不得把没停的算成 `Stopped`；
5. 测试还要在 Stop 返回后观察一个时间窗（或测试计时器的下一拍），断言没有
   新帧/新 tick 到达，不能只看一个布尔值。

为此需要三个行为修正：

- **MultiFrame**：`MultiFrameSendViewModel` 暴露可等待的运行任务
  （例如 `Task? ActiveRun` 或 `StopAndWaitAsync()`）。`ActiveRun` 必须在
  `SendAsync` 的**第一个 await 之前**同步登记，否则 Stop 抢在任务登记前会
  误以为「没有在跑」。参与者执行停止命令后 `await` 该任务完成，再返回
  `Stopped`。取消仍在帧间生效；在途单帧发送完成。测试要覆盖「开始后立即
  Stop」这一竞态，不能只测「运行一会儿再 Stop」。
- **J1939**：`J1939CyclicSendService` 增加可等待的停止口。`Stop()` 保持同步语义
  （宿主 Dispose 用），新增 `StopAsync()`：先停表，再等待当前 `_inFlight` 的
  BAM/RTS-CTS 发送完成。BAM 是 7 帧序列，不能只停表中途丢包。
- **Bench**：`BenchCyclicScheduler` 增加可等待的停止口（或 `StopAsync`），
  停表后等待 `_tickInFlight` 归零；`BenchPanelViewModel.StopAllGroupsAsync()`
  供参与者使用。UI 的同步 `StopAllGroups()` 保留给按钮。等待期间必须有
  「停止中」护栏：200ms 状态轮询不得把 `IsRunning` 提前翻成 false，
  `Start`/`SendOnce` 必须保持禁用；同步「全部停发」在异步停止进行中直接
  返回，不得清掉护栏。

`CyclicSendService` / `CyclicDbcSendService` 的 `Stop()` 已是同步停表；在途
单帧发送按第 3 条允许完成。如果实现发现它们没有「停表后不再回调」的保证，
需要补同款等待口，不能靠时序侥幸。

### 3.4 Bench 图形锁回

在现有六条路径之外新增**视图级**锁回：

- `BenchPanelViewModel.LockAllGraphics()`：遍历所有卡，`IsGraphicallyUnlocked = false`。
- `BenchPanelView.IsVisibleChanged`：当 `IsVisible == false` 时调用它（切 Tab、
  Hide、被其他视图盖住）；`Unloaded` 也调用（换模板/移除视觉树兜底）。
- `OnWindowClosed()`（工作区关闭的 DomainStop）也调用它，然后清武装。
- Detach/Reattach 期间若 WPF 没有触发 `Unloaded`，由 `IsVisibleChanged` 或
  控制器的关闭路径覆盖；验收不依赖「视觉树恰好卸载」。

锁回只改解锁态，不改卡片值、组、调色板、周期、武装（关闭时清武装是
`OnWindowClosed` 的既有语义，不是锁回做的）。

### 3.5 Bench 关闭与武装

工作区关闭 `bench` 等价于旧窗口关闭：

1. `BenchCyclicScheduler.Stop(Manual)`，等待在途 tick（如可用）；实现保留
   `BenchPanelViewModel.OnWindowClosed()` 这一既有领域停止入口名称（既有测试
   直接调用），文档注明它现在同时服务工作区关闭；
2. `IsRunning=false`，状态回「已停止」；
3. 所有卡 `IsArmed=false`、`IsGraphicallyUnlocked=false`；
4. 卡片、值、组、调色板、周期照旧保存在 `BenchPanelStore`；
5. 重新打开视图显示停止态，需要重新武装并再次确认启动清单。

`StopAllGroups()` 的「组停发」是用户可见状态，会持久化；全局 Stop 使用它，
因此全局 Stop 后重新启动应用仍显示组停发。这是既有语义，本批只补文档和测试，
不改成一次性停止。

### 3.6 错误、空态与危险确认

- 无活动通道启动 Bench：保持现有「无活动通道」禁用原因，不静默失败。
- DBC 重载期间启动/停止：保持 `_reloadGeneration` 守卫；本批不重写。
- MultiFrame 空序列发送：保持「No frames to send.」。
- 全局 Stop 确认框：必须列出 Send/MultiFrame/Bench 的真实显示名与停止顺序；
  J1939 周期、MultiFrame 序列、Bench 周期各自一项，不能合并成「发送」。
- 关闭 Bench 不做额外确认；停止结果通过状态区显示，失败不得吞。

## 4. 测试与反向验证

### 4.1 自动测试

| 测试类 | 新增/修改 | 断言 |
|---|---|---|
| `ViewRegistryTests` / `WorkspaceDockLayoutBuilderTests` | 目录含 `multiframe`、`record`、条件含 `bench`；`multiframe` 不在默认骨架 | 注册项、默认放置、工厂复用 VM 单例 |
| `AppShellDockShellTests` | 真实 WPF detach/reattach/hide | Send/Stats/DBC/Record 视图与 VM `ReferenceEquals`；Bench 卡片值保留 |
| 同上 | MultiFrame 首次物化浮动 | 宿主未 Loaded 时 `Detach` 已建浮动模型；随后 `Activate` 不抛「窗口控件不存在」、不空前置 |
| 同上 | MultiFrame 后台 | 序列运行 → Hide → `IsRunning` true；再次激活同一 VM、进度连续 |
| 同上 | Bench 锁回 | 解锁 → 切 Tab/Hide/Detach → `IsGraphicallyUnlocked` 全 false；值/武装按路径保留 |
| 同上 | Bench 关闭 | `TryClose("bench")` → 停表、清武装、锁回；卡片和值仍在 |
| `MeasurementParticipantFactoryTests` | 逐条执行真实停止 | DBC 周期、J1939 周期、MultiFrame、Bench 的 StopAsync 返回后**底层服务/调度器**运行标志为 false，且在下一拍观察窗内无新帧；用可控帧 sink/计时器证明，不只看布尔值 |
| 同上 | 开始后立即 Stop | MultiFrame 在第一个 await 前已登记运行任务；StopAsync 仍等待任务结束，不漏停 |
| 同上 | 在途单帧 | 允许在途单帧完成，但 Stop 返回后不得再发起新帧 |
| 新增发送族 Stop 集成测试 | 真实 `AppHostBuilder` + 参与者 | 停后不再有新帧；取消确认零停止；重复 Stop 幂等 |
| `AppShellViewModelTests` | 入口路由 | `OpenMultiFrame` / `SendViewModel.MultiFrameOpenRequested` / `ShowBenchPanel` 都激活工作区视图，不再创建窗口 |
| `EntryBaselineReconciliationTests` | 基线更新与方法级校验 | `window:BenchPanel` / `window:MultiFrame` 标 `sourceRetired`；verification 写 `Class.Method`，方法体必须出现目标视图 ID；`cmd:ShowBenchPanel` / `cmd:OpenMultiFrame` 的验证指向真实路由测试方法，不能只写类名 |
| 同上 | 方法级校验兼容性 | 既有类名条目全部保持通过；`Class.Method` 方法不存在、方法存在但正文缺 needle 两条反向用例变红 |
| `BenchPanelViewRenderingTests` | 锁回扩展 | 新增 `IsVisibleChanged` 路径；不得只测 Unloaded |

### 4.2 真实 WPF 操作验收

1. 从菜单打开 Bench → 解锁一张控制卡 → 切到 Trace 标签 → 切回：
   卡片已锁回，值未变。
2. Bench 运行中关闭视图 → 调度器停、组停发、武装清空；重开卡片还在、值为关闭前值。
3. 打开 MultiFrame → 配置两行并发序列 → 开始 → 关闭视图 → 全局 Stop：
   序列在 Stop 返回前已停；`IsRunning=false`。
4. MultiFrame 运行中隐藏再唤回 → 同一 VM、进度连续、无第二个序列。
5. 全局 Stop 确认框列出「裸帧周期发送 / DBC 周期发送 / J1939 周期发送 /
   多帧发送 / 台架周期发送」中正在运行的项目；取消后全部仍在跑。
6. Send 视图浮动/停回，单帧、DBC、J1939、帧库控件仍可用。

### 4.3 反向验证（先改坏 → 红 → 还原 → 绿）

| 改坏点 | 应该变红的测试 |
|---|---|
| MultiFrame 参与者恢复为「只 Cancel 不等待」 | Stop 返回后 `IsRunning` 仍 true 的用例 |
| J1939 `StopAsync` 不等待 `_inFlight` | 停后仍收到 BAM 帧的用例 |
| 只把 VM `IsRunning` 置 false、底层服务照跑 | 底层服务仍为运行/下一拍仍有帧的用例 |
| `Materialize` 在宿主未 Loaded 时直接 `Activate` 浮动窗 | 首次物化浮动不抛异常/不空前置的用例 |
| Bench `StopAsync` 不等待 tick | 停后仍有新帧的用例 |
| `ResolveClosePolicyCore("bench")` 改回 `Hide()` | Bench 关闭停表/清武装用例 |
| 删除 `LockAllGraphics` 的 `IsVisibleChanged` 调用 | 切 Tab 锁回用例 |
| `Materialize` 不处理 `Floating` | MultiFrame 首次打开仍停靠的用例 |
| `ShowBenchPanel`/`OpenMultiFrame` 恢复窗口路径 | 单宿主/目录激活用例 |

## 5. 验收

### 5.1 本批认领

- 总 spec §12.2 第 6 项的 Send / MultiFrame / Bench 部分；
- §13.2#8 的发送族子集：全局 Stop 真正停止发送任务；
- §13.2#10 的发送族子集：取消零停止、重复 Stop 幂等、部分失败如实显示；
- §13.2#2 的 Bench 子项：图形锁回但卡片值与配置不丢；
- §13.2#11 的「快速切换 Tab 不堆积重复实例」中，发送族/台架部分；
- 入口基线：`window:BenchPanel` / `window:MultiFrame` 标 `sourceRetired` 并
  指向目标视图；`cmd:ShowBenchPanel` / `cmd:OpenMultiFrame` 的 verification
  指向真实路由测试方法（`Class.Method`），不能只靠类名共现。

### 5.2 不认领

- §13.2#5/#13：离线只读写守卫仍搁置（3a-2 无触发主体），本批不造机制。
- HIL、Script、ECU Editor（第 7 批）。
- DBC 编码器、J1939 传输层、Bench 调度器内部算法重写。
- MultiFrame 序列库格式、Bench 布局文件格式变更。
- 浮动几何跨重启恢复（工作区批次，§13.2#1 注）。

## 6. R1 评审处置对照

| R1 项 | 处置 |
|---|---|
| MultiFrame 默认浮动与总 spec §9.2「总线发送」预设冲突 | §2.2 写明预设与默认骨架的区别；§2.8 明确本批不实现预设，预设立项时由预设显式包含并浮动 |
| 缺 §10.5 共享上下文边界 | 新增 §2.7：不新增发布者，Bench 选中/序列/发送状态均为本地状态 |
| 首次物化浮动的 Loaded 时序无用例 | §2.2 补时序约束；§4.1/§4.3 补「未 Loaded 时 Detach 后 Activate 不抛错」用例 |
| 停止完成判据只断言 VM 标志会假绿 | §3.3 改为底层服务/调度器 + 下一拍无新帧；§4.1/§4.3 补反向用例 |
| MultiFrame 首次激活不能只写「等待窗口」 | §2.2 改为 `Activate` 对「浮动模型已建、控件未创建」只设 `IsActive` 并返回；§4.1 补 STA 用例 |
| Stop 可能抢在运行任务登记前 | §3.3 要求 `ActiveRun` 在第一个 await 前登记；§4.1 补「开始后立即 Stop」用例 |

## 7. 明确不做

- 不把 Send 的四个功能区拆成独立视图。
- 不改变 Bench 启动确认清单的内容与顺序。
- 不改变全局 Start 的「不自动启动 MultiFrame/周期发送/Bench」规则。
- 不在本批引入新的发送服务或新的 CAN 发送路径。
- 不把 `WindowKey.MultiFrame` / `WindowKey.BenchPanel` 从枚举里删除（旧状态文件兼容）。
