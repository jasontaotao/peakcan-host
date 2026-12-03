# 第 6b 批子 spec：DBC / Stats / Record 工作区迁移

- 日期：2026-12-03（草稿）
- 状态：已实施（2026-12-03）；实施台账见
  `.superpowers/sdd/2026-12-03-workspace-send-bench-spec/6b-implementation.md`
- 上级：总 spec §12.2 第 6 项、§9.2「总线发送」预设、§10 文档边界
- 同批兄弟文档：`2026-11-29-workspace-send-bench-design.md`（Send / MultiFrame / Bench）

本批把 DBC、Stats、Record 三个视图的入口、移动状态和关闭语义钉死；不改 DBC
解析器、信号位布局算法、StatisticsService 采样逻辑或 RecordService 写文件格式。

## 1. 现状（回源码核实）

### 1.1 目录与入口

| 能力 | 当前宿主 | 目录状态 | 旧入口 |
|---|---|---|---|
| DBC | `dbc` 已注册，主区域 `Docked` | 已迁移 | 菜单 `ShowDbc`、`Ctrl+2`、主标签 |
| Stats | `stats` 已注册，右栏 `Docked` | 已迁移 | 菜单 `ShowStats`、`Ctrl+Shift+3`、右栏标签 |
| Record | AppShell 底部常驻 `Expander` | **未注册** | 工具栏 ToggleButton、`Ctrl+R` |

入口基线现状：

- `cmd:IsRecordingPanelOpen`：`currentLocation=panel:recording`，
  `newLocation=view:record`，`migrationStatus=pending`。
- `key:Control+R`：`currentLocation=panel:recording#toggle`，
  `newLocation=view:record#toggle`，`pending`。
- `cmd:ShowDbc`、`cmd:ShowStats`、`righttab:发送/统计` 已是 `migrated`。

### 1.2 DBC

`DbcView.xaml` 是单页结构：

- 打开 DBC / 导出 CSV；加载失败时「重试 / 查看日志 / 打开目录」。
- 搜索框、清除搜索、空态（未加载 DBC / 搜索无匹配）。
- 消息 DataGrid；行详情里嵌 `ByteLayoutView`（位布局、信号行、`CellPopup`）。
- mux 下拉（`HasMux` / `MuxValues` / `SelectedMuxValue`）与按 mux 过滤后的
  `VisibleSignals` / `LayoutRows`。
- 实时值列（`LiveValue`）由 `DbcViewModel/LiveFlow` 订阅帧更新；视图只读。

`DbcViewModel` 是 DI 单例；搜索条件、选中消息、mux 选择、布局快照都在 VM。
`ByteLayoutView` 的 `CellPopup` 在 `Unloaded` 时关闭（已有实现）。

### 1.3 Stats

`StatsView.xaml` 只有只读图表与总计/错误计数；`StatsViewModel` 持有
`FpsSeries`、`LoadSeries`、`PlotModel`、`TotalFrames`、`ErrorFrames`。
`StatisticsService` 以 1 Hz 推送；VM 是 DI 单例，视图隐藏时采样继续。

无命令、无写路径；目录能力位是 `Offline | ReadOnly`。

### 1.4 Record

- `RecordViewModel` 是 DI 单例：`OutputPath`、`Format`、`IsRecording`、
  `IsArmed`、`FrameCount`、`Status`；200 ms 轮询服务真值。
- `RecordView.xaml`：输出路径 + 浏览、格式（ASC 只读）、开始/停止、
  「转为环境...」、帧数、武装勾选。
- 当前挂在 `AppShell.xaml` 底部 `Expander`，由工具栏 ToggleButton 与
  `Ctrl+R` 控制 `IsRecordingPanelOpen`；收起面板不停止录制。
- `RecordService.StartRecording` 首行在已录制时先 `StopRecordingInner()` 再以
  `append:false` 重开同一文件——**手动「开始」在录制中会静默截断当前文件**。
  全局 Start 有 `RecordParticipant` 的 `IsRecording` 短路保护，手动命令没有。
- `TraceToEnvironmentRequested` 由 `AppShellViewModel` 订阅，打开
  `TraceToEnvironmentWindow`；面板收起不影响该事件。

### 1.5 全局 Stop 中的 Record

`RecordParticipant`：

- `StopAsync` → `RecordService.StopRecording()`（同步 flush/footer）；
- `StartAsync` → 已录制短路；未武装返回 null；路径为空返回明确的未启动原因；
- 停止顺序 5（最后停，避免文件尾部异常）。

## 2. 视图映射与生命周期

### 2.1 注册项

| ViewTypeId | 标题 | 目录 | 能力 | 实例 | 默认放置 | MenuOrder |
|---|---|---|---|---|---|---|
| `dbc` | DBC | main | Offline \| ReadOnly | Single | Docked | 20（不变） |
| `stats` | 统计 | right | Offline \| ReadOnly | Single | Docked | 70（不变） |
| `record` | 录制 | right | Online \| ReadOnly | Single | Docked | 75 |

`record` 进入右栏标签组，排在 Stats 之后；底部 `Expander` 与
`RecordView` 的重复宿主删除。工作区视图工厂返回
`new RecordView { DataContext = shell.RecordingPanel }`，复用同一个 VM 单例。
能力位用 `ReadOnly` 是指**不写总线/ECU**（与 `ViewCapability.ReadOnly` 的
定义一致），录制写的是本机文件；不得因为图标叫「录制」就误标 `Write` 并把
它卷进未来的总线写守卫。

### 2.2 Record 的工具栏与快捷键

工具栏改成 **Command + OneWay 镜像**，避免属性 setter 与控制器互相递归：

- ToggleButton：`IsChecked="{Binding IsRecordingPanelOpen, Mode=OneWay}"` +
  `Command="{Binding ToggleRecordingPanelCommand}"`。
- `IsRecordingPanelOpen` 只做显示镜像，setter 不触发任何激活/隐藏。
- `ToggleRecordingPanelCommand` 由壳执行：先读控制器真值
  `WorkspaceViewController.StateOf("record")`（`Visible`/`Hidden`/`Removed`/
  `Failed`），再决定 Hide / 激活 / 重新物化 / 重试；执行完调用同一个
  `SyncRecordingPanelOpen(actual)` 回写镜像。
- 菜单项「视图 → 录制」也必须绑定 `ToggleRecordingPanelCommand`。目录守卫
  `Every_Catalog_View_Has_A_Menu_Entry_That_Opens_It` 要求每个已注册视图都有
  菜单入口，不能只保留工具栏 + 快捷键。
- 菜单、其他代码路径导致视图显示/隐藏时，也走 `SyncRecordingPanelOpen`；
  镜像回写不反向触发命令。用户手势到控制器只有一条数据流。外部关闭/Hide 的
  统一回写点是控制器新增的 `ViewStateChanged` 事件；壳只更新镜像，不得在该
  事件里再次调用 Toggle（否则外部关闭会被立刻改回显示）。
- 用户手势路径调用 `SyncRecordingPanelOpen(actual, forceNotify: true)`：
  ToggleButton/MenuItem 点击时会先本地翻转 `IsChecked`；若命令失败、镜像值
  没变，普通 OneWay 绑定不会把控件拉回真值，必须强制发一次 `PropertyChanged`。
- **可见性真值是工作区状态**，不是 `IsRecordingPanelOpen` 这个可能滞后的镜像。
  判断顺序：`Visible` → Hide；`Hidden`/`NotCreated` → 激活；`Removed` →
  重新物化；`Failed` → 重试并上报。
- `Ctrl+R` 仍绑定 `ToggleRecordingPanelCommand`，仍是**显示/隐藏**，绝不映射成
  开始/停止录制——录制是写文件动作，不能用面板可见性代替。
- 入口基线：工具栏不再以 `IsChecked="{Binding IsRecordingPanelOpen}"` 作为
  入口，新增 `cmd:ToggleRecordingPanel`；旧的 `cmd:IsRecordingPanelOpen`
  标 `sourceRetired`（属性仍存在，但不再是入口），`key:Control+R` 不变。

### 2.3 关闭策略

| ViewTypeId | 去向 | 修饰 | 理由 |
|---|---|---|---|
| `dbc` | Hide | 无 | 纯只读；搜索/选中/布局状态保留 |
| `stats` | Hide | 无 | 纯只读；采样继续，重开看到当前窗口 |
| `record` | Hide | 无 | **关闭视图不停录**；全局 Stop 是唯一统一停止入口 |

`record` 不得用 `DomainStop`：`RecordService` 是后台文件任务，关闭面板只是
收起界面；旧 Expander 收起也从不停录。停止录制的入口只有视图内「停止」和
全局 Stop。

### 2.4 移动 / 隐藏 / 关闭矩阵

| 动作 | DBC | Stats | Record |
|---|---|---|---|
| 拖动为浮动 | 视图/VM 不重建；搜索/选中/mux 保留 | 序列与 PlotModel 保留 | 路径/格式/武装/录制状态保留 |
| 从浮动停回 | 同上 | 同上 | 同上 |
| Hide（关闭标签） | 搜索/选中保留；采样/实时值继续 | 采样继续 | **录制继续**；`TraceToEnvironment` 仍可用 |
| 重新打开 | 同一 VM；视图可能新建但状态在 VM | 同一 VM；图表数据在 VM | 同一 VM；录制不中断 |
| 应用退出 | 无领域任务 | 无领域任务 | 宿主 Dispose 停录（既有） |

## 3. 行为设计

### 3.1 DBC：搜索、ByteLayout、mux、Popup

- 搜索条件、匹配结果、选中消息、mux 选择全部在 `DbcViewModel`，移动/隐藏
  不重置；视图重建只重建控件，不重建 VM。
- `ByteLayoutView` 的 `CellPopup` 必须在 `Unloaded` 与视图隐藏时关闭；
  不允许浮动/隐藏后留下一个脱离父窗口的 Popup。
- DBC 视图只读：能力位 `Offline | ReadOnly` 保持不变；本批不新增任何写总线
  路径，也不把 DBC 发送入口搬进 DBC 视图（发送在 Send 视图，见兄弟文档）。
- 加载失败的重试/日志/打开目录三条出路保持可达；空态与搜索无匹配仍是两个
  不同状态，不得合并成一句「没有数据」。
- `DbcTreePickerWindow` 是 Bench/TraceViewer 的模态选择器，不属于 DBC 视图；
  本批不迁移、不改 owner 逻辑。

### 3.2 Stats：移动状态与采样

- `PlotModel`、`FpsSeries`、`LoadSeries` 都在 VM；视图浮动/停回不重建 VM，
  图表重新挂载后应显示同一批点。
- 视图隐藏时 `StatisticsService` 继续推送；重开显示当前 60 点窗口，不补历史、
  不清零。
- 无关闭副作用：关闭 Stats 不停采集、不停全局测量。
- 无命令入口；能力位保持 `Offline | ReadOnly`。

### 3.3 Record：单一宿主与录制安全

**单一宿主**：底部 Expander 删除，`record` 视图是唯一界面；工具栏与 `Ctrl+R`
只控制视图可见性。禁止同时存在 Expander 与视图两个 `RecordView` 实例。

**手动开始不得截断**（本批行为修正）：

- `RecordViewModel.Start` 在执行前读服务真值 `IsRecordingNow`；已录制时拒绝并
  在 `Status` 写明「正在录制，先停止再开始」，不得调用 `StartRecording`。
- 校验与服务调用必须在同一个 UI 线程同步段内完成，并用 0/1 重入闸挡住快速
  重复点击；不能先 `await` 再检查——那会给第二次点击留出穿过校验的窗口。
- 重入闸必须能独立验证：测试绕过 `CanExecute`、直接把闸置 1 后执行命令，
  断言 `StartRecording` 未被调用。只测连续两次点击会被服务真值守卫掩盖，
  闸删除后测试仍然全绿。
- 录制中 `OutputPath`、`Format`、`Browse`、`Start` 不可编辑/不可执行；
  `Stop` 与「转为环境...」按既有规则（后者本来就要求未录制）。
- 解除录制后恢复编辑与开始。
- 全局 Start 的 `RecordParticipant` 短路逻辑不变；这是第二道保护，不是替代。

**武装**：`IsArmed` 仍是会话级显式 opt-in；关闭视图不清武装（只有应用重启
或用户取消勾选才丢）。全局 Start 仍只在已武装且路径有效时开录。

**关闭**：Hide 不停录；录制中关闭视图后，顶部 `MeasurementStatusText` 仍显示
「记录」为活动参与者（协调器从服务真值推导，不依赖视图）。

**转为环境**：`TraceToEnvironmentRequested` 继续由 `AppShellViewModel` 订阅；
视图浮动/隐藏不影响；模态窗口 owner 保持主窗口（本批不改）。

### 3.4 持久化边界

- 工作区布局只保存 `dbc` / `stats` / `record` 的视图 ID、位置、可见性；
  不保存 DBC 文件内容、搜索条件、图表数据或录制路径。
- DBC 文件引用写入工作区布局属于总 spec §8 的资源持久化批次；本批不认领，
  保持现有「本次会话加载」的行为。
- `OutputPath` / `Format` 本批不写入工作区偏好；`IsArmed` 明确不持久化
  （总 spec §6.2）。若后续批次要把输出配置写进工作区，必须另开验收，不得
  在本批悄悄加。
- Record 的录制文件由 `RecordService` 独占写；工作区保存/恢复不得触碰该文件。

### 3.5 共享上下文与不共享状态（总 spec §10.5）

本批**不新增** `WorkspaceContext` 发布者：

- DBC 的 `SelectedMessage` / `SelectedMuxValue` 不发布为证据；它们只是 DBC
  视图的本地选择。既有 Trace 选中帧 → Signal/UDS 的联动不变。
- Stats 没有选中对象，不发布上下文。
- Record 的输出路径、格式、武装、录制状态不进入共享上下文；它们由
  `RecordService` 和 `RecordViewModel` 自己持有。
- 打开/关闭这三个视图不得改写 `WorkspaceContext` 的当前证据或光标。
- 如果后续要让 DBC 选中消息参与 AI/Trace 联动，必须另开子 spec 定义来源 ID
  与证据字段；本批不得顺手加。

### 3.6 错误、空态与危险确认

- DBC 未加载 / 搜索无匹配 / 加载失败 / 资源缺失分别显示，不合并。
- DBC 导出 CSV 的保存失败保持现有错误上报，不静默。
- Record 路径为空/目录创建失败/开始失败：`Status` 明确写原因，保留用户输入。
- Record 录制中关闭视图不算危险操作，不弹确认；停止录制由用户显式点「停止」
  或全局 Stop 触发。
- Stats 无数据时显示空图/零值，不伪造采样。

## 4. 测试与反向验证

### 4.1 自动测试

| 测试类 | 新增/修改 | 断言 |
|---|---|---|
| `ViewRegistryTests` / `WorkspaceDockLayoutBuilderTests` | 目录含 `record`；右栏顺序 send→signal.data→signal.graphics→stats→record | 注册项、工厂复用 `RecordingPanel` |
| `AvalonDockLayoutSnapshotTests` | 默认骨架右栏集合补 `record` | 默认分屏/比例用例的右栏视图清单与目录一致，不得因新增 Docked 视图漏更新 |
| `AppShellDockShellTests` | DBC 浮动/停回 | 同一 VM；`SearchText`、`SelectedMessage`、`SelectedMuxValue` 保留 |
| 同上 | Stats 浮动/停回 | 同一 VM；`PlotModel` 引用不变；series 点数保留 |
| 同上 | Record 浮动/停回/隐藏 | 同一 VM；`OutputPath`、`Format`、`IsArmed` 保留；`IsRecordingNow` 不变 |
| 同上 | Record 关闭不停录 | `TryClose("record")` 后 `IsRecordingNow` 仍 true；全局 Stop 后 false |
| `AppShellShortcutLayoutTests` | `Ctrl+R` | 仍绑定 `ToggleRecordingPanelCommand`。`Record_Ctrl_R_Only_Toggles_Visibility_Not_Recording` 必须建真实 `AppShell`（测试窗口移屏）打开视图→开始录制→执行同一命令，断言控制器 `Hidden` 且 `IsRecordingNow` 仍 true；纯 VM 没有订阅者，命令空转会让「录制不变」恒真 |
| `AppShellDockShellTests` | `Record_Toolbar_Toggle_Activates_And_Hides_The_View` | 工具栏命令以控制器状态为真值；显示→Hide→再显示，视图实例/VM 不重建；`IsRecordingPanelOpen` 只是 OneWay 镜像 |
| 同上 | `Record_External_Close_Writeback_Does_Not_Reenter` | 从菜单/其他路径关闭后属性回写，且不再次触发 Hide/Activate；回写由 `ViewStateChanged` 驱动 |
| 同上 | `Record_Visibility_Uses_Controller_State_Not_Lagging_Property` | 属性与控制器状态故意不一致时，Toggle 以控制器状态为准 |
| 同上 | `Record_Toggle_Recreates_A_Removed_View_With_The_Same_Vm` | Removed 后 Toggle 重新物化新控件，但复用同一个 `RecordViewModel` |
| `RecordViewModelTests` | 录制中开始 | 不调用 `StartRecording`，文件不截断；`Status` 明确 |
| 同上 | 重入闸 | 直接把闸置 1 后执行命令，断言 `StartRecording` 未被调用；仅连续点击两次会被服务真值守卫掩盖 |
| `RecordViewModelTests` | 录制中编辑 | `Browse`/`Start` 不可执行；停止后恢复 |
| `ByteLayoutView` 视图测试 | Popup 生命周期 | 隐藏/Unloaded 后 `CellPopup.IsOpen=false` |
| `EntryBaselineReconciliationTests` | 基线更新与方法级校验 | 新增 `cmd:ToggleRecordingPanel` → `view:record#toggle`（migrated，sourceEvidence 取提取器首次命中的菜单行）；`cmd:IsRecordingPanelOpen` 标 `sourceRetired`；`key:Control+R` 保持并改 `view:record#toggle`。verification 写 `Class.Method`，方法体必须同时出现 `record`、`ToggleRecordingPanel` 和 `Control+R`；方法不存在或不含 needle 判失败 |
| 同上 | 方法级校验兼容性 | 既有类名条目全部保持通过；`Class.Method` 方法不存在、方法存在但正文缺 needle 两条反向用例变红 |

### 4.2 真实 WPF 操作验收

1. DBC 加载一份文件 → 搜索一条消息 → 选中消息并切换 mux → 浮动再停回：
   搜索文本、选中消息、mux 分支、位布局行不丢。
2. DBC 悬浮时打开位布局 Popup → 隐藏/停回：Popup 关闭，不留下孤儿窗口。
3. Stats 运行几分钟 → 浮动再停回：曲线点数和最新值连续；关闭视图再打开：
   采样未停，图表显示当前窗口。
4. 录制中浮动 Record → 隐藏 → 从菜单/`Ctrl+R` 唤回：文件继续增长，
   帧数连续，路径/武装未变。
5. 录制中关闭 Record 视图 → 全局 Stop：文件停止增长，顶部状态显示记录已停。
6. 录制中再次点「开始」：不截断文件，状态行给出原因；先「停止」再「开始」
   才开新文件。
7. 工具栏「录制」高亮状态与 Record 视图可见性一致；`Ctrl+R` 只切换可见性。

### 4.3 反向验证（先改坏 → 红 → 还原 → 绿）

| 改坏点 | 应该变红的测试 |
|---|---|
| `ResolveClosePolicyCore("record")` 改为 `RemoveWithStop` | 关闭后录制仍在的用例 |
| Record `Start` 删除 `IsRecordingNow` 守卫 | 录制中开始不截断的用例 |
| 删除 `Start` 的重入闸 | 快速重复开始用例 |
| Toggle 以 `IsRecordingPanelOpen` 代替控制器状态 | 可见性真值用例 |
| 回写时直接调用 Toggle | 外部关闭重入用例 |
| 删除 `record` 目录注册 | 目录/布局/入口用例 |
| 删除 `record` 的菜单项 | `Every_Catalog_View_Has_A_Menu_Entry_That_Opens_It` |
| 删除控制器 `ViewStateChanged` 事件订阅 | `Record_External_Close_Writeback_Does_Not_Reenter` |
| 把 `Ctrl+R` 用例退回纯 VM（不建壳） | 该断言应被视为假绿；录制不变恒真，无法证明命令不碰录制 |
| 删除 `ByteLayoutView` 的 `Unloaded` 关闭 Popup | Popup 生命周期用例 |
| 移动时重建 Stats VM | `ReferenceEquals` 与 series 保留用例 |
| 恢复底部 Expander 与视图并存 | 单宿主用例（两个 RecordView 实例） |

## 5. 验收

### 5.1 本批认领

- 总 spec §12.2 第 6 项的 DBC / Stats / Record 部分；
- §13.2#11 的「连续快速切换 Tab 不堆积 Dispatcher 或重复实例」中，
  DBC/Stats/Record 部分；
- §13.2#10 的 Record 子集：全局 Stop 后文件不再增长、重复 Stop 幂等；
- 入口基线：工具栏与 `Ctrl+R` 从 panel 迁到 `view:record#toggle`，且验证指向
  **具体测试方法**：
  - 新增 `cmd:ToggleRecordingPanel` →
    `AppShellDockShellTests.Record_Toolbar_Toggle_Activates_And_Hides_The_View`
    （断言命令、`record` 视图、显示→Hide→再显示、实例/VM 不重建）；
  - `key:Control+R` →
    `AppShellShortcutLayoutTests.Record_Ctrl_R_Only_Toggles_Visibility_Not_Recording`
    （断言快捷键绑定到 `ToggleRecordingPanelCommand`，并在真实 `AppShell` 上
    执行该命令后视图 `Hidden`、录制状态不变；纯 VM 断言视为假绿）；
  - `cmd:IsRecordingPanelOpen` 标 `sourceRetired`（属性保留为镜像，但不再是从
    XAML 提取到的入口），验证指向 `record` 目标视图。
- 当前 `EntryBaselineReconciliationTests` 的 `verification` 只接受类名；本批
  扩展为支持 `Class.Method`：方法必须存在，且方法体正文出现对应 needle；
  写 `Class.Method` 但方法不存在或方法体不含 needle 判失败。既有类名条目
  必须继续通过；本批 Record 入口必须用方法名，不能退回类名共现。

### 5.2 不认领

- §13.2#5/#13：离线只读写的服务层守卫仍搁置（3a-2），本批不造机制。
- DBC 文件引用写入工作区布局（§8 资源持久化批次）。
- Record 输出路径/格式跨重启持久化（总 spec §6.2 的「可保存」留待工作区偏好
  批次；本批明确不做）。
- DBC 解析、位布局算法、StatisticsService 采样频率、RecordService 文件格式。
- TraceViewer / NM / AI 的 DBC picker 入口。

## 6. R1 评审处置对照

| R1 项 | 处置 |
|---|---|
| 缺 §10.5 共享上下文边界 | 新增 §3.5：不新增发布者；DBC 选中/Stats/Record 状态均为本地状态 |
| Record 入口基线验证只要求出现类名/裸词 | §4.1/§5.1 改为 `Class.Method` 与具体断言：工具栏、`Ctrl+R`、外部关闭回写、重入保护 |
| Record 可见性以滞后属性为真值 | §2.2 改为以控制器 `StateOf("record")` 为真值；属性只作镜像 |
| Record 快速重复开始可能穿过校验 | §3.3 增加 0/1 重入闸，校验与 `StartRecording` 同一同步段；§4.1/§4.3 补用例 |
| Record 属性与控制器可能双向递归 | §2.2 改为 Command + OneWay 镜像；单一路径「命令 → 控制器 → Sync 回写」；新增 `cmd:ToggleRecordingPanel` |
| R2：入口基线只写类名是假覆盖 | §4.1/§5.1 改为 `Class.Method`；扩展基线测试支持方法级，保留类名兼容，并加两条反向用例 |

## 7. 明确不做

- 不把 DBC 发送面板搬进 DBC 视图；发送仍在 Send 视图。
- 不新增 Stats 命令或导出功能。
- 不把 Record 拆成多个视图（路径/武装/状态仍在一个面板）。
- 不改变全局 Start 的「已武装记录才开录」规则。
- 不改变 `RecordService.StartRecording` 的既有重开语义；只在 VM 层阻止
  用户无意触发它。
