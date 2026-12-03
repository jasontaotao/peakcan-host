# 第 7 批子 spec：HIL / Script / ECU Editor 工作区迁移

- 日期：2026-12-03（草稿）
- 状态：已实施（2026-12-03）；实施台账见
  `.superpowers/sdd/2026-12-03-workspace-hil-script-spec/7-implementation.md`
- 上级：总 spec §12.2 第 7 项、§9.2「HIL 自动化」预设、§9.3 默认浮动、§10 文档边界
- 同批兄弟文档：`2026-11-29-workspace-dbc-stats-record-design.md`（第 6b 批）

本批把 HIL、Script、ECU Script Editor 三个 surface 从「窗口 / 旧主标签混合宿主」
收敛为工作区视图，并补齐关闭安全、全局 Stop、编辑器脏确认和入口基线。不改
HIL 执行器、脚本引擎、ECU JSON 校验器的内部算法。

## 1. 现状（回源码核实）

### 1.1 目录与入口

| 能力 | 当前宿主 | 目录状态 | 旧入口 |
|---|---|---|---|
| HIL | `HilWindow`（`HilView` 作为内容） | **未注册** | 菜单 `ShowHil`、窗口宿主 `WindowKey.Hil` |
| Script | 已注册 `script`，主区域 `Docked` | 已迁移（骨架批次） | 菜单 `ShowScript`、`Ctrl+4`、旧主标签、`ShowScriptTab` 可见性偏好 |
| ECU Script Editor | `EcuScriptEditorWindow` | **未注册** | 菜单 `ShowEcuScriptEditor`、HIL 视图「打开 ECU 编辑器」、窗口宿主 `WindowKey.EcuScriptEditor` |

入口基线现状：

- `cmd:ShowHil`、`window:Hil`：`newLocation=view:hil`，
  `currentLocation=window:Hil`，`migrationStatus=pending`。
- `cmd:ShowEcuScriptEditor`、`window:EcuScriptEditor`：
  `newLocation=view:ecu.editor`，`currentLocation=window:EcuScriptEditor`，
  `migrationStatus=pending`。
- `cmd:ShowScript`、`key:Control+D4`、`tab:Script` 已是
  `newLocation=view:script`、`migrated`。
- `pref:ShowScriptTab`：`newLocation=pref:visible-main-tabs`，当前是
  AppShell「主标签」子菜单里的脚本可见性开关。
- `window:TraceViewer` 仍是 `pending`，不属于本批。

### 1.2 HIL

`HilView.xaml` 是单页结构，内部按 Tab 分为「用例 / 结果 / 历史 / 报告」：

- 顶部：模式选择、DBC / 套件 / Trace / ECU 脚本 / 矩阵路径、SecOC 配置、
  每 case 报文日志、故障注入、分析开关。
- 运行控制：`RunCommand` / `StopCommand` / `TrialRunEnvironmentCommand` /
  `AnalyzeCommand` / `OpenReportCommand` / `RerunFailedCommand`。
- 结果：`Results`、`ResultsTree`、`TrialDiagnostics`、`EnvironmentStats`、
  `RunHistory`、`LatestReportPath`；报告 Tab 内嵌 WebView2（`ReportWebView`），
  初始化失败时由 `OnReportWebView2InitFailed` 写 `ReportError` 并显示
  fallback（`ReportFallbackText` 已存在）。
- `HilViewModel` 是 DI 单例；`IsRunning` / `IsTrialing` 是运行真值。
  `OperationGate` 保证刷写、HIL 正式运行、HIL 试运行三者互斥。
- 面板状态（路径、模式、勾选用例、SecOC 路径）由 `HilPanelStateStore`
  持久化；当前只在 `HilWindow.Loaded` 读取、`HilWindow.Closing` 写回。
- **恢复缺口**：`HilViewModel.ApplyPanelState` 没有给 `SuitePath` 赋值，
  却紧接着用 `SuitePath` 加载用例；新 VM 上套件与勾选用例无法恢复。
  `CapturePanelState` 保存了 `SuitePath`，恢复端必须补上，顺序为
  `SuitePath → LoadCaseList → SelectedCaseIds`。
- `OpenEcuEditorRequested` 事件由 `HilViewModel` 发出，`AppShellViewModel`
  转成 `ShowEcuScriptEditorCommand`。
- 每次运行的 `SecOcConfigPath` 是套件级配置，**不**与顶部全局 SecOC 设置合并
  （总 spec §9.1）。

### 1.3 Script

- `script` 已注册：主区域、`Offline | Write`、Single、`Docked`、MenuOrder 40。
- `ScriptView` 承载 WebView2 + CodeMirror；浮动/隐藏期间不销毁 WebView2，
  重新挂载只推送权威文本，不重建页面（既有实现）。
- WebView2 初始化/导航失败时 `ScriptViewModel.IsEditorReady=false`，
  `EditorError` 在视图原位显示 fallback（既有实现）。
- `ScriptViewModel` 是 DI 单例：`ScriptText`、`IsRunning`、`CurrentFilePath`、
  `HasUnsavedChanges`、`OutputLines` 都在 VM；草稿由 `ScriptDraftStore`
  在输入静止 2 s 后落盘，退出时 `FlushScriptDraft()`。
- `ExecutionFlow`：`RunAsync` 置 `IsRunning=true`；`Stop` 调 `ScriptEngine.Stop()`
  **并立即置 `IsRunning=false` / `StatusText="Stopped"`**。
- `ScriptEngine.Stop()` 只取消并中断执行，**不等待**后台任务收尾；
  `ScriptEngine.IsRunning` 要等 `_executionTask` 真正完成后才变 false。
  因此现有 VM 的「已停止」是提前上报，且 `CanRun()` 会允许后台未退出时再次运行。
- **关闭缺口**：关闭策略已声明 `script => RemoveWithStopAndConfirm`，但
  `DomainStopForClose` 只处理 `bench` 与 `uds.*`，关闭脚本视图**不会停止**
  正在运行的脚本；`ConfirmClose` 也只对 `uds.*` 计算理由，脚本的 `Confirm`
  从不弹框。未保存脚本和运行中脚本都会被静默关闭。
- **打开缺口**：`ShowScript` 只调 `TryNavigate("script")`，而
  `TryNavigate → TrySelectMainTab` 在索引已经是脚本时不会发
  `PropertyChanged`，壳也就不会激活视图；先打开脚本、再激活 HIL/ECU 编辑器
  后按 `Ctrl+4` 可能毫无反应。
- **偏好缺口**：`ShowScriptTab=false` 时 `TrySelectMainTab` 直接返回 false，
  菜单与 `Ctrl+4` 都无法打开脚本。脚本改为浮动后，「旧主标签不可见」不应
  再是打开浮动视图的前置条件。
- **保存分派缺口**：`Ctrl+S` / `Ctrl+Shift+S` / `Ctrl+N` 只看
  `SelectedMainTabIndex == ScriptTabIndex`。先打开脚本、再激活 HIL/ECU 编辑器
  后，索引仍停在脚本，保存快捷键会误操作后台脚本，违反总 spec §9.1
  「按活动视图 ID 与能力分派」。

### 1.4 ECU Script Editor

- `EcuScriptEditorViewModel` 是 DI 单例：`EditorText`、`FilePath`、
  `HasUnsavedChanges`、`IsValidEcuScript`、`ErrorMessage`、`StatusMessage`。
- `Open` / `Save` / `SaveAs` / `Format` 命令齐全；保存前必须通过
  `EcuScriptLoader.Parse` 校验，非法 JSON 不写文件。
- `HasUnsavedChanges` 是计算属性，但 `EditorText` / 文件装载 / 保存都没有
  发 `PropertyChanged(nameof(HasUnsavedChanges))`，界面无法可靠显示脏状态。
- 当前窗口关闭时 `Closed += Reset()`：**不询问**直接丢弃未保存编辑。
- `LoadInitialPath(_hilViewModel.EcuScriptPath)` 只在窗口首次创建时调用；
  窗口缓存复用期间不会重复装载。`LoadInitialPath` 自身没有空白会话守卫，
  直接调用会覆盖当前内容。
- 编辑器不依赖 WebView2；纯 WPF `TextBox`。
- **Reset 时机缺口**：若把 `Reset()` 放在关闭策略的 `DomainStop`，控制器会
  先 Reset、再调宿主 `Close`；浮动视图 `Close` 有失败路径，失败时视图还在，
  内容却已被清空。

### 1.5 全局测量

`MeasurementParticipantFactory` 已注册：

- `script`：`IsActive = ScriptEngine.IsRunning`，Stop 调 `ScriptEngine.Stop()`，
  返回 `Task.CompletedTask`。
- `hil.run`：`IsActive = Hil.IsRunning`，Stop 调 `Hil.StopCommand`，立即返回。
- `hil.trial`：`IsActive = Hil.IsTrialing`，Stop 调
  `TrialRunEnvironmentCommand.Cancel()`，立即返回（不能改用 `StopCommand`；
  它只取消 `_runCts`，对试运行无效）。

`MeasurementParticipant.StopAsync` 在 stop 委托完成后直接产出
`StopStatus.Stopped`，`StopReport` 汇总为「已停止 N 项」。对上述三个异步
任务，这是**提前宣称已停止**：取消请求发出后执行任务可能仍在收尾。

本批不新增参与者，但必须修正它们的完成语义与汇总文案。

### 1.6 退出安全现状

`AppShell.OnClosing` 已有 `ShouldCancelExit`，当前风险项只有：

- 刷写进行中；
- 脚本有未保存改动（声明会保留为草稿）。

没有覆盖：脚本正在运行、HIL 正式运行/试运行中、ECU 编辑器有未保存编辑。
静态确认函数只有两个风险参数，三项新风险都需要显式接入真实 `OnClosing`，
不能只改纯函数。

## 2. 视图映射与生命周期

### 2.1 注册项

| ViewTypeId | 标题 | 目录 | 能力 | 实例 | 默认放置 | MenuOrder |
|---|---|---|---|---|---|---|
| `hil` | HIL 测试 | main | Online \| Write | Single | Floating | 46 |
| `ecu.editor` | ECU 脚本编辑器 | main | Offline \| ReadOnly | Single | Floating | 47 |

- `hil` 的 `Write` 指 HIL 运行会向总线发送/注入；编辑器本身不写 ECU。
- `ecu.editor` 只读写本机 JSON 文件，不写总线/ECU，能力位是 `ReadOnly`。
- 两者都不进入默认骨架：`WorkspaceDockLayoutBuilder` 只展开 `Docked` 视图。
  首次从菜单或 HIL 按钮打开时浮动；允许用户拖回停靠区。
- 目录工厂复用壳的 DI 单例 VM：
  - `new HilView { DataContext = shell.HilPanel, PanelStateStore = shell.HilPanelStateStore }`；
  - `new EcuScriptEditorView { DataContext = shell.EcuEditor }`。
- `AppShellViewModel` 增加只读属性 `HilPanel` / `EcuEditor` /
  `HilPanelStateStore`（或等价命名），供目录与服务层取同一个单例；
  不得在工厂里 `new` 第二个 VM。
- 视图物理路径：`Views/HilView.xaml` 保持不动；新建
  `Views/EcuScriptEditorView.xaml`。`HilViewLayoutTests` 的路径常量不变。

### 2.2 Script 默认放置、显式打开与偏好退役

`script` 从 `Docked` 改为 `Floating`（总 spec §9.3：Script 默认浮动，可停靠）。

- 默认骨架不再包含脚本标签；首次打开走菜单 `ShowScript` / `Ctrl+4`，
  物化后浮动。
- `ShowScript` **必须显式发 `ViewActivated("script")`**，不能只靠
  `TryNavigate` 改索引：
  - 索引解析/赋值只作兼容状态（尽量让 `SelectedMainTabIndex` 指向脚本）；
  - 索引已经是脚本、或标签可见性偏好为 false 时，仍必须激活视图；
  - 不再使用 `TrySelectMainTab` 的可见性门控作为打开前置条件。
- **`ShowScriptTab` 完整退役**：
  - 删除 AppShell「主标签」子菜单里的「脚本」勾选项；
  - 删除 `AppShellViewModel.ShowScriptTab` 属性、`_showScriptTab` 字段、
    `SetShowField` 的 script 分支、XAML 绑定与 `Shell_Xaml_Wires_The_Preferences`
    的对应项；
  - `RestoreVisibleMainTabs` 跳过脚本 key（`S`），`PersistedVisibleMainTabs`
    永不输出 `S`；`MainTabs[ScriptTabIndex].IsVisible` 恒为 true；
  - `OmitHiddenMainTabs` 不再处理脚本；
  - 脚本不参与 `VisibleMainTabCount`、「至少保留一个主标签」守卫、
    `FirstVisibleMainTabIndex` 兜底与「全部可见 → 持久化 null」判断；
    这些只统计仍有骨架的 Docked 主标签，允许空工作区（总 spec §5.4）；
  - `FirstVisibleMainViewId` / `EnsureMainViewActivated` 的候选集排除
    Floating 视图；空工作区不得用浮动脚本兜底；
  - 删除入口基线 `pref:ShowScriptTab`（基线 89 → 88）；
  - 旧布局里的 `"TRS"` 等可见子集仍可反序列化，`S` 被忽略，不产生脚本隐藏。
- **启动恢复不得自动弹浮动脚本**：
  - 恢复期间暂停 `SelectedMainTabIndex → Activate` 的索引桥；
  - 恢复完成后只激活「恢复后的停靠树里已存在的实例」或「默认骨架内的
    Docked 视图」；`Floating` 视图不在树里时不激活；
  - 旧 `SelectedMainTabIndex` 指向脚本时，停在首个骨架内视图，不创建
    浮动脚本窗口。测试用 `StateOf("script")==NotCreated`、
    `IsAttached("script")==false`、无对应浮动窗断言；当前实现的 `GetView`
    对未挂载实例会抛，不得用作「不存在」断言。
- `MainTabs` 仍保留脚本项：脏标记桥、兼容索引依赖它；本批不删除
  `MainTabs` 里的脚本项。

### 2.3 入口迁移

| 旧入口 | 新路径 |
|---|---|
| 菜单 `ShowHil` | `ShowHilCommand` 只发 `ViewActivated("hil")`，不再创建 `HilWindow` |
| `WindowKey.Hil` | 删除枚举值与窗口注册；旧 `window-state.json` 中的 `Hil` 键留作惰性数据 |
| 菜单 `ShowEcuScriptEditor` | `ShowEcuScriptEditorCommand` 只发 `ViewActivated("ecu.editor")` |
| `WindowKey.EcuScriptEditor` | 删除枚举值与窗口注册；旧 `window-state.json` 中的键留作惰性数据 |
| HIL 视图「打开 ECU 编辑器」 | `OpenEcuEditorRequested` → 同一个 `ShowEcuScriptEditorCommand`；仍只有一个入口 |
| `Ctrl+4` | 仍绑 `ShowScriptCommand`；命令显式激活脚本视图，不新增 HIL / ECU 快捷键 |

删除 `Windows/HilWindow.xaml(.cs)` 与 `Windows/EcuScriptEditorWindow.xaml(.cs)`；
`ViewSwitchFlow` 不再引用 `WindowHostService` 打开这两个 surface。禁止窗口与
工作区视图两个宿主并存。

### 2.4 关闭策略

| ViewTypeId | 去向 | 修饰 | 理由 |
|---|---|---|---|
| `hil` | Hide | 无 | 关闭视图只收起界面；HIL 正式运行/试运行继续，结果与进度保留。停止入口是视图内「停止」、试运行取消和全局 Stop。 |
| `script` | Remove | DomainStop + Confirm | 运行中先确认再发停止请求；有未保存改动先确认；取消则视图、任务、内容都不变。 |
| `ecu.editor` | Remove | Confirm | 有未保存改动先确认；**确认后不在此阶段 Reset**。只有宿主真正移除成功后才 Reset。 |
| `trace` / `record` | Hide | 无 | 不变。 |

`hil` 不得改成 `RemoveWithStop`：HIL 运行可能是长任务，关闭视图不应静默中止；
全局 Stop 和视图内 Stop 是唯一停止入口。运行中关闭视图后，顶部
`MeasurementStatusText` 仍必须显示 HIL 正在运行（协调器从服务真值推导）。

脚本与编辑器的 `Confirm` 必须真正生效：`ConfirmClose` 不能只看 `uds.*`。
确认取消时控制器不得执行 DomainStop，也不得移除视图。

**ECU Editor 的 Reset 时机**：`DomainStop` 阶段不 Reset。控制器
`CompleteRemoval` 会触发 `ViewInstanceRemoved`；壳在该事件里按
`ResolveTypeId(viewInstanceId) == "ecu.editor"` 执行 `Reset()`。这样：

- 宿主 `Close` 成功 → 移除完成 → Reset；
- 宿主 `Close` 抛出但视图仍附着 → 不触发移除事件 → 内容保留；
- 宿主 `Close` 抛出但视图已脱离 → 控制器按实际状态 `CompleteRemoval`，
  Reset 与真实移除一致。

### 2.5 移动 / 隐藏 / 关闭矩阵

| 动作 | HIL | Script | ECU Editor |
|---|---|---|---|
| 拖动为浮动 | View/VM 不重建；运行/试运行状态、结果、历史、报告路径保留 | View/VM 不重建；WebView2 不重新导航；脚本文本、运行状态保留 | 文本、文件路径、脏状态保留 |
| 从浮动停回 | 同上 | 同上 | 同上 |
| Hide（关闭标签/浮动窗 X） | 视图折叠；运行/试运行继续 | 不适用（Remove） | 不适用（Remove） |
| Remove（显式关闭） | 不适用 | 先确认；确认后发停止请求并移除 | 先确认；确认并成功移除后 Reset |
| 重新打开 | 同一 VM；继续显示当前运行/结果 | 同一 VM；文本与输出保留 | Remove 后是新会话（已 Reset）；Hide 不存在 |
| 应用退出 | 有运行/试运行则确认；确认后退出 | 有运行或未保存则确认；草稿已 flush | 有未保存则确认；取消则不退出 |

### 2.6 HIL 面板状态

`HilPanelStateStore` 的读写从 `HilWindow` 生命周期迁到 `HilView` 生命周期：

- 视图首次挂载时读取一次并 `ApplyPanelState`，同时 `LoadHistory()`；
  移动/浮动往返不得重复 Apply，否则用户刚改的路径会被磁盘旧值覆盖。
  使用**独立**的 `_panelStateApplied` 标记，不能复用 `_isLoaded`
  （后者每次 `Unloaded` 都会复位）。
- `ApplyPanelState` 必须先恢复 `SuitePath`，再 `LoadCaseList(SuitePath)`，
  最后按 `SelectedCaseIds` 勾选；否则 `AvailableCases` 为空，勾选永远丢失。
- 视图卸载（隐藏、浮动、移除）时 `CapturePanelState` 写回；隐藏后台运行
  不影响状态保存。
- 应用退出时由壳再捕获一次，但**必须在 `ShouldCancelExit` 返回 false 之后**：
  用户取消退出时应用仍在运行，不得提前写盘。
- 面板状态与工作区布局文件分离：布局只保存视图 ID/位置/可见性，不保存
  DBC/套件/Trace/ECU/矩阵路径、模式或勾选用例。`SecOcConfigPath` 继续
  存在 `HilPanelStateStore`，不与全局 SecOC 设置合并。

## 3. 行为设计

### 3.1 HIL：运行、试运行与报告

- **运行不随视图走**：`IsRunning` / `IsTrialing` 由 VM 持有；Hide/浮动/
  停回不取消任务、不清结果。关闭视图后重新打开，进度、结果树、诊断、
  历史、报告路径都还在。
- **停止入口唯一且明确**：
  - 视图内「停止」→ `StopCommand`（正式运行）或 `TrialRunEnvironmentCommand.Cancel()`；
  - 全局 Stop → `MeasurementParticipantFactory` 的 `hil.run` / `hil.trial`；
  - 关闭视图不是停止入口。
- **互斥**：刷写、HIL 正式运行、HIL 试运行仍由 `OperationGate` 互斥；本批
  不改变租约顺序和错误文案。
- **试运行**：`CanTrial` 仍要求 Hardware 模式、已连接通道、套件路径有效、
  非运行/非试运行/非分析中；隐藏视图不改变这些条件。
- **结果与报告**：结果/历史/报告继续作为 HIL 视图内部 Tab，不在本批拆成
  独立工作区视图。报告 WebView2 初始化失败时，原视图位置显示 `ReportError`
  fallback（`ReportWebView` 隐藏、`ReportFallbackText` 可见），不得让整个
  HIL 视图或壳创建失败。
- **SecOC**：每次运行的 `SecOcConfigPath` 是套件级配置；顶部全局 SecOC
  设置不注入 HIL 请求。二者不合并、不互相覆盖。
- **空态**：未加载套件、筛选无匹配、无运行历史、无报告分别保持现有空态，
  不合并成一句「没有数据」。
- **错误**：预检 critical、套件解析失败、运行异常、报告生成失败都在
  `StatusMessage` / `PreflightWarning` / `ReportError` 中明确上报，不静默。

### 3.2 Script：显式打开、活动页分派与停止状态

- **显式打开**：`ShowScript` 发 `ViewActivated("script")`；索引与旧可见性
  偏好不再阻挡。`Ctrl+4` 与菜单共用该命令。
- **活动页分派**：
  - `MeasurementFlow` 增加独立的 `ActivePageViewInstanceId` 与
    `_activePageViewReported`（不能复用 `ActiveViewInstanceId` 的 null：
    它同时表示「无活动主视图」，无法区分「壳已上报 null」与「从未上报」）。
  - 壳的 `OnActiveViewChanged` 在**右栏早退之前**调用
    `SetActivePageView(instanceId)`；主区域的顶部数据来源与
    `ActiveViewInstanceId` 语义保持不变，`CloseActiveView` 仍针对主视图。
  - 双 seam 是有意的：右栏 Send/Stats 激活时
    `ActivePageViewInstanceId="send"/"stats"`，但 `ActiveViewInstanceId`
    仍是上一个主区域视图，顶部数据来源不跳。两者不得合并成
    「一个属性兼两职」。
  - `ShortcutFlow.IsScriptViewActive`：
    `_activePageViewReported ? ActivePageViewInstanceId == "script" :
    SelectedMainTabIndex == ScriptTabIndex`。
  - `Ctrl+S` / `Ctrl+Shift+S` / `Ctrl+N` 均使用该判定；脚本失活后不得再
    操作后台脚本。
- **运行中关闭**：`ConfirmClose` 必须给出原因（脚本仍在运行）；用户取消 →
  视图保留、脚本继续；确认 → `DomainStopForClose("script")` 调停止入口，
  再移除视图。
- **停止状态不得提前翻转**：
  - `ScriptViewModel.Stop` 只调用 `ScriptEngine.Stop()` 并置
    `StatusText="正在停止..."`；**不**立即把 `IsRunning` 置 false。
  - `IsRunning` 由 `RunAsync` 的真实 `finally` 回落；`CanRun` 必须同时
    要求 `!IsRunning` 且 `!ScriptEngine.IsRunning`，执行任务收尾前禁止再次
    运行。
  - 执行任务最终以取消结束时，`RunAsync` 的收尾把 `StatusText` 定为
    `Stopped`、`IsRunning=false`；不得在 `Stop()` 当拍写成 `Stopped`。
  - 关闭流程不得在 UI 线程同步等待；移除视图后，顶部状态继续按
    `ScriptEngine.IsRunning` 显示脚本仍在运行，直到执行任务真正结束。
  - 测试必须等待真实任务收尾（有界超时），不得在调用 Stop 的同一拍断言
    `IsRunning=false`。
- **未保存关闭**：`ScriptViewModel.HasUnsavedChanges` 为 true 时必须确认。
  取消 → 不停止、不移除；确认 → 草稿机制保持现状（草稿仍在），视图移除。
  运行与未保存同时存在时合并成一条风险清单，不弹两次。
- **浮动**：`DefaultPlacement.Floating` 不改变 `ScriptView` 的 WebView2
  生命周期处理；浮动/停回不得重建页面、不得清空 `ScriptText` / `OutputLines`。
  必须增加内部导航计数接缝 `ScriptView.NavigationCountForTest`（每次
  `NavigateToString` 递增），测试断言移动前后计数不增加、同一 View/VM。
- **WebView2 缺失**：初始化/导航失败时在脚本视图原位显示 `EditorError`
  fallback（既有实现），不影响其他视图；移动/停回后允许重试。
- **草稿**：`ScriptDraftStore` 防抖与退出 flush 不变；关闭视图不清理草稿。

### 3.3 ECU Editor：种子、脏状态与关闭

- **视图提取**：把 `EcuScriptEditorWindow.xaml` 内容原样迁为
  `Views/EcuScriptEditorView.xaml`（UserControl）。工具栏（Open/Save/
  Save As/Format）、状态行、错误条、等宽 TextBox 全部保留。
- **唯一种子层**：`EcuScriptEditorViewModel` 增加
  `SeedIfEmpty(string? path)`（或等价命名），内部先判空白会话：
  `string.IsNullOrEmpty(EditorText) && string.IsNullOrEmpty(FilePath) &&
  !HasUnsavedChanges`，满足才 `LoadInitialPath(path)`。所有入口只调这个方法：
  - `ShowEcuScriptEditorCommand` 在 `ViewActivated` 前调用；
  - HIL「打开 ECU 编辑器」复用同一命令；
  - 视图工厂**不**做种子。
  已有内容（即使已保存）不得被 HIL 当前路径覆盖；HIL 路径后续变化不自动
  改写编辑器。`Reset()` 后再次打开恢复为空白会话，可重新种子。
- **脏状态**：`EditorText` 变化、装载文件、保存成功、`Reset` 都必须发出
  `PropertyChanged(nameof(HasUnsavedChanges))`；界面可据此显示未保存提示。
- **关闭**：`Remove + Confirm`。有未保存内容时确认；取消 → 视图保留、
  内容不变；确认 → 移除宿主，成功移除后再 `Reset()`（见 §2.4）。
  无未保存内容直接移除并 Reset，不产生多余提示。宿主关闭失败且视图仍附着时，
  不得 Reset、不得丢内容。
- **保存安全**：保存前校验 ECU JSON；非法内容不写文件，`ErrorMessage`
  明确原因。保存失败保留原文件与编辑内容，不静默。
- **能力边界**：编辑器只读写本机文件，不写总线/ECU；不得因为 HIL 使用
  ECU 脚本就把它标成 `Write`。

### 3.4 退出安全

`AppShell` 的退出风险判定改为显式风险集合（建议
`record ExitRisks(bool Flashing, bool UnsavedScript, bool ScriptRunning,
bool HilRunning, bool HilTrialing, bool UnsavedEcuEditor)`），至少包含：

- 刷写进行中（既有）；
- 脚本有未保存改动（既有，说明会保留为草稿）；
- 脚本正在运行（新增：退出会中止执行；真值取 `ScriptEngine.IsRunning`）；
- HIL 正式运行或试运行中（新增：退出会中止运行；真值取
  `Hil.IsRunning` / `Hil.IsTrialing`）；
- ECU 编辑器有未保存改动（新增：退出会丢失编辑）。

任一风险存在时弹出一次汇总确认；取消则取消退出，不停止任何任务、不丢内容、
不进入草稿 flush、不捕获 HIL 面板状态。确认后按现有退出流程处理（脚本草稿
先 flush；HIL 由进程结束终止，不再额外制造「安全停止」假象）。

测试必须同时覆盖：

- 纯函数/风险集合：各风险单独与组合出现的文案、取消返回、确认放行；
- 真实 `AppShell.Close()` 接线：每种新风险取消后窗口仍可见、`IsClosing`
  未置位、脚本引擎未停止、HIL 任务未取消、编辑器未 Reset。
- `AppShellViewModelTests.NewVm` 必须新增 `hilVm:` / `ecuEditorVm:`（或等价）
  注入点，供真实 Close 用例注入阻塞 runner / 编辑器；同时新增
  `hilPanelStateStore:` 注入点，使用临时路径的 `HilPanelStateStore`，
  取消退出前后比较文件内容或 mtime，避免误写生产用户目录、避免断言无
  实际观测对象。

### 3.5 全局 Stop 的真实完成语义

`script` / `hil.run` / `hil.trial` 的 stop 委托不能只发取消就返回
`Task.CompletedTask`，否则 `StopReport` 会把仍在收尾的任务汇总成
「已停止 N 项」。要求：

- `script`：`ScriptEngine` 新增公共方法
  `WaitForCompletionAsync(CancellationToken)`（包装现有私有
  `_executionTask`，不改 V8 生命周期）；stop 先取消再等待，带有界超时。
- `hil.run`：`StopCommand` 取消后等待 `RunCommand.ExecutionTask`
  （`[RelayCommand]` 生成的 `IAsyncRelayCommand` 提供该属性）。
- `hil.trial`：`TrialRunEnvironmentCommand.Cancel()` 后等待其
  `ExecutionTask`。
- 超时或任务仍未收尾时，不新增第四态：`MeasurementParticipant` 增加
  **可选**的 `recheckActiveAfterStop`（仅 `script` / `hil.run` / `hil.trial`
  开启）。stop 委托返回后若 `IsActive` 仍为 true，产出
  `StopStatus.PartiallyStopped`，detail 明确写「任务仍在收尾，已发取消
  请求」；只有 `IsActive == false` 才产出 `Stopped`。其他既有参与者行为
  不变，复用总 spec §6.3 既有三态契约，`StopReport.Summary` 的
  「部分停止（…）」文案已能承载；不得复用「硬件仍连接」的残余文案。
- 阻塞 runner/trial/脚本测试：取消后、放行前 `StopAsync` 必须报
  `PartiallyStopped`（或尚未完成），不得报 `Stopped`；放行后 `IsActive`
  变 false，再次 Stop 才报 `Stopped`。
- 协调器对 `PartiallyStopped` 沿用现有非失败语义：释放 busy、不得标
  `Faulted`；顶部宏观状态按活动参与者继续显示「运行中 + 任务名」，再次
  Stop 重新等待。补 `GlobalMeasurementCoordinatorStopTests` 的部分停止
  用例，不能只测参与者工厂。

### 3.6 持久化边界

- 工作区布局：只保存 `hil` / `script` / `ecu.editor` 的视图 ID、位置、
  可见性。不保存 HIL 路径/模式/用例、脚本文本、编辑器内容或文件路径。
- HIL 面板状态：继续由 `HilPanelStateStore` 独立持久化（见 §2.6）。
- 脚本：`ScriptDraftStore` 继续保存未保存文本；`RecentScriptsStore` 不变。
- ECU 编辑器：文件内容由用户显式 Save 写盘；本批不新增自动保存或草稿。
- 三者的状态都不进入工作区 `.workspace.json` 的资源引用字段。

### 3.7 共享上下文与不共享状态

本批**不新增** `WorkspaceContext` 发布者：

- HIL 的套件、结果、报告、运行状态不发布为共享证据；不与 Trace 选中联动。
- Script 的脚本文本、输出、运行状态不进入共享上下文。
- ECU Editor 的文本/文件路径不进入共享上下文。
- 打开/关闭这三个视图不得改写当前证据、光标或数据来源。

### 3.8 错误、空态与危险确认

- HIL 视图构造失败（含报告 WebView2 初始化失败）由控制器显示失败占位，
  其他视图不受影响；报告失败时视图内 WebView 隐藏、错误文本可见。
- HIL 运行中隐藏视图不弹确认（Hide 不是停止）；顶部状态必须继续显示任务。
- Script 运行中/未保存关闭必须确认；文案写清「会请求停止脚本」或
  「未保存修改将保留为草稿，但不会写入原文件」。
- ECU Editor 未保存关闭必须确认；文案写清「丢弃将无法恢复」。
- 全部空态沿用各视图现有 EmptyStatePanel / fallback，不新增伪造数据。

## 4. 测试与反向验证

### 4.1 STA / offscreen 约定

所有真实 WPF 视图用例必须走
`AppShellDockShellTests.NewShell + ShowShell + Pump`（或等价 helper），
沿用既有 offscreen 约定：`ShowActivated=false`、`ShowInTaskbar=false`、
主窗与浮动窗移出屏幕（`Left/Top = -32000`）。不得直接 `shell.Show()`
把测试窗口弹到用户桌面。

### 4.2 自动测试

#### 4.2.1 目录、布局与既有测试的新期望

| 测试 | 新期望 |
|---|---|
| `WorkspaceDockLayoutBuilderTests.ExpectedDockedIds` | 删除 `script`；保留 trace/dbc/replay/send/signal.data/signal.graphics/stats/record + UDS 6 项 |
| `ExpectedRegisteredIds` | `ExpectedDockedIds` + `multiframe` + `script` + `hil` + `ecu.editor` |
| `Build_Preserves_Menu_Order_Inside_Each_Tab_Group` | 主标签序列改为 `trace, dbc, replay, uds.session, uds.did, uds.routine, uds.dtc, uds.flash, uds.logAnalysis`（无 script）；右栏不变 |
| `AppShellDockShellTests.ExpectedVisibleMainViews` | `{ "trace", "replay" }` |
| `AllMainViews` | `{ "trace", "dbc", "replay" }` |
| `AllDockedViews` / `VisibleDockedViews` | 由上述数组 + `UdsViews` + `RightViews` 重新拼成；不含 script/hil/ecu.editor |
| `FourViewSplitJson` | **保留** script，表示「用户把浮动脚本停回后的存档」；使用它的断言期望为基础集合 ∪ `{ "script" }` |
| `MainOnlySplitJson` | 删除 script，保持「4b 之前的旧存档」语义（trace/dbc/replay，无右栏无 UDS）；恢复后 union 只补 Docked 视图，期望 `AllDockedViews`（无 script） |
| `Restore_Adds_Back_Visible_Views_Missing_From_The_Snapshot` | 快照显式含 script → 期望 `AllDockedViews + script`；union 不得再补入其它 Floating 视图 |
| `Restore_Keeps_Hidden_Views_Out_Even_When_The_Snapshot_Contains_Them` | `VisibleMainTabs="TRS"` 中 `S` 被忽略；快照含 script → 期望 `VisibleDockedViews + script`；DBC 仍被摘除 |
| `Corrupt_Dock_Layout_Falls_Back_To_Default` / 无快照恢复 | 期望 `AllDockedViews`（无 script） |
| `Restore_Prunes_Snapshot_Ids...` | 快照不含 script → union 不补 Floating → 期望 `AllDockedViews` |
| `AvalonDockLayoutSnapshotTests` | `Capture_Preserves_Tab_Order_And_Active_Index` 用 `new DockModel()` 显式构造、不经过目录，**无需改动**；`RightViewIds` 不变 |
| `ViewRegistryTests` | 新增 `hil` / `ecu.editor` 注册断言；`script` 放置改 `Floating` |

#### 4.2.2 `AppShellViewLayoutTests` 迁移（`ShowScriptTab` 退役）

| 测试 | 新做法 |
|---|---|
| `Cannot_Hide_The_Last_Visible_Main_Tab` | 去掉 `ShowScriptTab=false`；只隐藏 DBC/Replay，Trace 作为最后一个可见标签仍拒绝隐藏 |
| `Navigating_To_A_Hidden_Tab_Is_Refused_With_A_Message` | 改用 `ShowDbcTab=false` + `ShowDbcCommand`，断言仍拒绝并提示 |
| `Rejected_Hide_Does_Not_Raise_The_Dock_Visibility_Bridge` | 去掉 `ShowScriptTab=false`；隐藏 DBC/Replay，Trace 拒绝即可 |
| `Restoring_The_Persisted_Subset_Does_Not_Fire_The_Dock_Visibility_Bridge` | 输入改 `"TR"`；断言 DBC 隐藏，脚本 `MainTabs[3].IsVisible` 恒 true |
| `Persisted_Subset_Round_Trips_By_Key` | 用 `ShowReplayTab=false`（键 `R`），期望 `"TD"`；恢复后 Replay 隐藏、脚本仍可见 |
| `Shell_Xaml_Wires_The_Preferences` | 移除 `ShowScriptTab` 项（菜单已删） |
| `Preference_Properties_Are_Real_On_The_ViewModel` | 移除 `ShowScriptTab`（属性已删） |
| `Main_Tabs_Carry_Stable_View_Type_Ids` | 不变（脚本仍第 4 项，用于脏标记/兼容索引） |
| 新增「脚本不参与可见计数」 | 隐藏 DBC/Replay 后隐藏 Trace 仍被拒绝；全部 Docked 隐藏时 `FirstVisibleMainTabIndex` 不返回 script |
| `Show_Commands_Still_Land_On_The_Same_Tabs` | `ShowScriptCommand` 同时断言 `ViewActivated` 意图；纯 VM 仍可断言索引落到脚本 |

#### 4.2.3 行为与入口

| 测试类 | 新增/修改 | 断言 |
|---|---|---|
| `ViewRegistryTests` | `hil` / `ecu.editor` | Single、Floating、main；工厂 VM 分别 `BeSameAs(shell.HilPanel / shell.EcuEditor)` |
| `AppShellDockShellTests` | HIL 首次打开浮动、移动/停回/隐藏 | 同一 View/VM；`DbcPath`、`SuitePath`、`SelectedMode`、勾选用例、结果集合保留；隐藏后 `IsRunning` 仍 true |
| 同上 | HIL 面板状态 | 首次挂载应用完整 DTO（含 `SuitePath` + `SelectedCaseIds`）；移动/停回不重复 Apply；隐藏写回；`shell.Close()` 且确认退出后再读回仍是新值；取消退出时不写盘 |
| 同上 | HIL 隐藏不取消 | 阻塞 `IHilRunnerService`：Hide 后 runner 任务未完成、取消令牌未触发；放行后结果更新。试运行同样用阻塞 `ITrialRunService` 验证 |
| 同上 | Script 浮动/停回 | 同一 `ScriptView`/VM；`ScriptText`、`OutputLines`、`IsRunning` 保留；`NavigationCountForTest` 不增加 |
| 同上 | ECU Editor 浮动/停回 | 同一 VM；`EditorText`、`FilePath`、`HasUnsavedChanges` 保留 |
| 同上 | ECU Editor 关闭 | 脏内容确认取消 → 视图保留、内容不变、Reset 未调用；确认 → 移除后 Reset；宿主 Close 抛错且仍附着 → 内容保留 |
| 同上 | 启动恢复旧脚本索引 | `SelectedMainTabIndex=3`、无 dock 快照：`StateOf("script")==NotCreated`、`IsAttached("script")==false`、无浮动窗、停在骨架内视图 |
| 同上 | 空工作区不弹脚本 | 隐藏全部 Docked 主标签（合法空工作区）后启动/唤回：不得用浮动脚本兜底激活，`StateOf("script")==NotCreated` |
| `AppShellViewModelTests` | `ShowHilCommand_Activates_The_Hil_View` | 只发 `ViewActivated("hil")`；`WindowHost.OpenWindows` 为空；删除旧窗口用例 |
| 同上 | `ShowEcuScriptEditorCommand_Activates_The_Ecu_Editor_View` | 只发 `ViewActivated("ecu.editor")`；`WindowHost.OpenWindows` 为空；删除旧窗口用例 |
| 同上 | HIL「打开 ECU 编辑器」 | 事件最终只激活 `ecu.editor`，不创建窗口；空白会话才种子，非空白不覆盖 |
| `AppShellDockShellTests`（真实壳） | 脚本显式打开 | 索引已是脚本、再激活 HIL/ECU 后执行 `ShowScriptCommand` → 脚本视图被激活；`ShowScriptTab` 已不存在 |
| 同上 | 活动页保存分派 | 依次 脚本 → Send → 脚本 → HIL → ECU Editor，断言 `Ctrl+S`/`Ctrl+Shift+S`/`Ctrl+N` 只在脚本活动时调脚本命令；右栏 Send 激活时顶部主区域数据来源不变；壳上报 null 后回退被禁用 |
| `WorkspaceClosePromptTests`（新增） | 关闭确认纯函数 | 在 `AppShell` 内新增 `internal static string? ClosePromptReasonForView(viewTypeId, isScriptRunning, hasUnsavedScript, hasUnsavedEcuEditor, isUdsView, isLastLiveUds, isFlashing, hasUnsavedTransportEdits)`；保留旧 `ClosePromptReasonForTest` 作 UDS-only 入口并内部转发。脚本运行/未保存、编辑器未保存各自给出理由；取消返回 false；无风险返回 true；组合风险不重复弹两次 |
| `AppShellDockShellTests` 或 `WorkspaceClosePromptTests` | Script DomainStop | 阻塞脚本执行任务；确认关闭后 `ScriptEngine.Stop` 被调用，`RunCommand.CanExecute` 为 false；等待任务收尾（有界超时）后 `IsRunning=false`；收尾前不得宣称已停 |
| `MeasurementParticipantFactoryTests` | `hil.run` / `hil.trial` / `script` | 阻塞 runner/trial/脚本；取消后、放行前 stop 不得报 `Stopped`（必须 `PartiallyStopped` 或未完成）；`hil.trial` 必须触发试运行 token 取消（不以 `IsTrialing` 立即变 false 为判据）；放行后报 `Stopped` |
| `GlobalMeasurementCoordinatorStopTests` | 部分停止 | 阻塞任务下 Stop 汇总为 `PartiallyStopped`；busy 释放、不得 Faulted；顶部状态按活动参与者显示 Running；放行后再次 Stop 报 `Stopped` |
| `EcuScriptEditorViewModelTests` | 脏状态通知 | 编辑、装载、保存、Reset 后发 `PropertyChanged`；`SeedIfEmpty` 只对空白会话装载，非空白不覆盖 |
| `EntryBaselineReconciliationTests` | 目录 21 项 | `expectedViewIds` 与 `migratedViewIds` 两个硬编码列表都加 `hil`、`ecu.editor`；断言消息「19 个」改「21 个」；`pending` 最终恰好是 `cmd:ShowTraceViewer` + `window:TraceViewer` |
| 同上 | 菜单守卫 | `openCommandByView` 新增 `["hil"]="ShowHilCommand"`、`["ecu.editor"]="ShowEcuScriptEditorCommand"`；`["script"]` 保留 |
| 同上 | 基线字段终态 | 见 §5.1；`pref:ShowScriptTab` 删除，`HaveCount(89)` 改 `HaveCount(88)`，注释演进链补「7：89 → 88」 |
| `AppShellExitGuardTests` | 退出风险集合 | 各风险单独/组合文案；真实 `AppShell.Close()` 四类新风险取消后窗口可见、`IsClosing=false`、任务未取消、编辑器未 Reset、HIL 面板未写盘；既有三条真实 Close 用例改构造 `ExitRisks`，断言不变 |
| `HilViewLayoutTests` / `HilViewFailureCopyTests` | 迁移后不回归 | 空态、失败文案保持；新增报告 fallback 可视断言：`ReportWebView.Visibility=Collapsed`、`ReportFallbackText.Visibility=Visible` |
| `ScriptViewTests` | 移动语义 | `NavigationCountForTest` 移动前后不增加；`IsEditorReady`/`EditorError` 不被移动重置 |
| `NoRawColorGuardTests` | 文件清单 | 删除 `Windows/EcuScriptEditorWindow.xaml`，改为 `Views/EcuScriptEditorView.xaml` |

### 4.3 真实 WPF 操作验收

1. 菜单「HIL 测试」→ 浮动窗口打开；加载套件、选择用例、开始运行 →
   关闭视图（Hide）→ 顶部仍显示 HIL 正在运行 → 菜单唤回：进度、结果、
   历史保留；视图内「停止」后任务结束。
2. HIL 运行中执行全局 Stop → 正式运行停止；再跑试运行 → 全局 Stop →
   试运行取消；顶部状态如实更新，重复 Stop 不报错；停止请求收尾期间不显示
   「已停止」。
3. HIL 浮动 → 停回主区域 → 再浮动：路径、模式、勾选用例、结果不重置；
   SecOC 配置路径与全局 SecOC 设置互不影响。
4. 菜单「脚本」/`Ctrl+4` → 浮动的脚本编辑区；先打开脚本，再激活 HIL /
   ECU 编辑器，再按 `Ctrl+4`：脚本视图重新激活；`Ctrl+S` 不会保存后台脚本
   （自动等价已由 `AppShellDockShellTests` 的活动页保存分派用例覆盖，人工
   只核对状态栏提示）。
5. 脚本输入文本、运行脚本 → 浮动/停回 → 文本和输出保留；关闭时若仍在
   运行/有未保存，出现一次确认；取消后视图和脚本都还在。
6. 脚本视图在 WebView2 Runtime 缺失时原位显示错误 fallback，其他视图正常。
7. HIL 视图点「打开 ECU 编辑器」→ 浮动的 ECU 编辑器加载 HIL 当前 ECU
   脚本（仅空白会话）；编辑后关闭 → 出现未保存确认；取消不丢内容；
   确认后重开为空白会话并重新种子。
8. 编辑器保存非法 JSON → 不写文件并显示错误；保存合法 JSON → 文件内容
   与编辑一致。
9. 退出应用时同时存在 HIL 运行与编辑器未保存 → 一次汇总确认；取消不退出、
   任务继续；确认后退出。
10. 旧布局文件里 `SelectedMainTabIndex` 指向脚本：启动不弹浮动脚本窗口，
    只停在骨架内视图；随后菜单/Ctrl+4 可正常打开。

### 4.4 反向验证（先改坏 → 红 → 还原 → 绿）

| 改坏点 | 应该变红的测试 |
|---|---|
| `hil` 关闭策略改成 `RemoveWithStop` | 隐藏后阻塞 runner 未取消的用例 |
| 把 `script` 的 `DomainStop` 分支删掉 | 关闭后等待引擎收尾超时的用例 |
| 去掉脚本/编辑器的 `Confirm` 理由 | 关闭确认纯函数与取消不损失的用例 |
| 编辑器关闭确认后立即 Reset（不等移除成功） | Close 抛错仍附着时内容保留的用例 |
| `ShowHil` / `ShowEcuScriptEditor` 恢复窗口路径 | 视图激活意图与 `OpenWindows` 为空的用例 |
| 目录不注册 `hil` 或 `ecu.editor` | 目录/布局/入口基线用例 |
| 把 `script` 默认放置改回 `Docked` | 默认骨架不含脚本的用例 |
| `ShowScript` 退回只改索引 | 索引已为脚本、激活 HIL 后按 Ctrl+4 的激活用例 |
| 恢复期间不暂停索引桥 | 旧索引指向 script 不自动弹窗的用例 |
| HIL 面板状态在每次 `Loaded` 都 Apply | 移动不覆盖用户刚改路径的用例；退出取消仍写盘 |
| `ApplyPanelState` 不恢复 `SuitePath` | 套件/勾选用例往返用例 |
| 删除 `HasUnsavedChanges` 通知 | 编辑器脏状态通知用例 |
| 退出风险清单漏掉脚本运行/HIL/编辑器 | 退出汇总确认与真实 Close 用例 |
| 把 `hil.trial` 的 stop 改成 `StopCommand` | 试运行 token 未被取消，`IsTrialing` 一直 true |
| 保存快捷键退回索引判定 | 激活 Send/HIL/ECU 后 Ctrl+S 不操作脚本的用例 |
| `ScriptViewModel.Stop` 立即把 `IsRunning=false` | 阻塞执行任务收尾前 `RunCommand.CanExecute` 仍为 true 的用例（即 Script DomainStop 行） |
| 全局 Stop 委托立即返回 `CompletedTask` | 阻塞任务下 `StopReport` 报「已停止」而非 `PartiallyStopped` 的用例 |
| `ReportWebView`/`ReportFallbackText` 可见性反转 | HIL 报告 fallback 可视断言 |
| 删除 `ShowScriptTab` 菜单项但不删基线 | stale-entry 对账用例 |

## 5. 验收

### 5.1 本批认领

- 总 spec §12.2 第 7 项：HIL、Script、ECU Editor 最终接入；
- §13.2#10 的 HIL 正式运行/试运行与 Script 全局 Stop 子集；
- §13.1 生命周期：关闭不绕过 HIL/脚本安全语义；移动不重建实例；
- §13.2#12 的 Script WebView2 缺失原位降级子集（ECU 编辑器不依赖 WebView2）；
- 入口基线最终字段：

| oldEntryId | newLocation | currentLocation | migrationStatus | sourceRetired | verification |
|---|---|---|---|---|---|
| `cmd:ShowHil` | `view:hil` | `view:hil` | `migrated` | — | `AppShellViewModelTests.ShowHilCommand_Activates_The_Hil_View` |
| `window:Hil` | `view:hil` | `view:hil` | `migrated` | `true` | `AppShellViewModelTests.ShowHilCommand_Activates_The_Hil_View` |
| `cmd:ShowEcuScriptEditor` | `view:ecu.editor` | `view:ecu.editor` | `migrated` | — | `AppShellViewModelTests.ShowEcuScriptEditorCommand_Activates_The_Ecu_Editor_View` |
| `window:EcuScriptEditor` | `view:ecu.editor` | `view:ecu.editor` | `migrated` | `true` | `AppShellViewModelTests.ShowEcuScriptEditorCommand_Activates_The_Ecu_Editor_View` |
| `pref:ShowScriptTab` | — | — | 删除 | — | 随「主标签 → 脚本」退役；基线 89 → 88 |

- `cmd:ShowHil` / `cmd:ShowEcuScriptEditor` 的新方法必须真实执行命令并断言
  `ViewActivatedForTest` 收到 `hil` / `ecu.editor`，且 `OpenWindows` 为空；
  不能只声明变量或写字符串。
- 目录从 19 项增至 21 项，默认骨架移除 `script`。
- `ShowScriptTab` 属性、菜单、基线条目全部退役；旧布局仍可反序列化，
  `S` 被忽略；显式打开不受影响。
- `pending` 迁移后恰好为 `cmd:ShowTraceViewer` 与 `window:TraceViewer`。

### 5.2 不认领

- TraceViewer 迁移（`window:TraceViewer` 仍 pending）。
- §13.2#5/#13 离线只读写服务层守卫（3a-2 搁置）。
- 布局预设（§9.2 七套命名预设）。
- 把 HIL 的 Results/History/Report 拆成独立工作区视图。
- 工作区资源引用（§8 资源持久化批次）。
- HIL 执行器、脚本引擎、ECU JSON 校验器的内部算法。
- 应用退出时对 HIL 做「安全停止并等待完成」的协议级收尾；退出仍按进程
  终止处理，但必须先确认。

## 6. 设计与取舍

### 6.1 HIL 关闭：Hide 还是 RemoveWithStop

- **选择 Hide**：与 MultiFrame/Record 的「界面关闭不等于任务停止」一致；
  HIL 运行可能持续很久，误关标签不应静默中止。
- 代价：浮动窗 X 只隐藏，不销毁；用户需从菜单唤回。与 MultiFrame 现有
  行为一致，不新增心智负担。
- 备选 `RemoveWithStopAndConfirm` 被否决：会让「关个标签」变成高风险
  操作，且与全局 Stop 的单一停止入口冲突。

### 6.2 Script 默认浮动与旧偏好退役

- **选择 Floating**：总 spec §9.3 明确 Script 默认浮动；编辑器需要独立
  空间，且脚本不再是启动必看页。
- 代价：默认启动不显示脚本标签；必须显式打开。旧 `ShowScriptTab`
  可见性偏好不再有主标签可控制，随菜单项、属性与基线条目一起退役。
- 备选保持 `Docked` 被否决：与总 spec §9.3 冲突，且本批目标就是最终接入。

### 6.3 ECU Editor 关闭：Remove+Confirm 还是 Hide

- **选择 Remove + Confirm，Reset 延后到成功移除后**：保持旧窗口「关闭即
  结束编辑会话」的语义，同时补上旧窗口缺失的脏确认，并避免关闭失败丢内容。
- 备选 Hide 被否决：关闭后内容仍驻留，用户再次打开会看到上次未完成的
  编辑，与「关闭编辑器」的直觉不符；且会让 HIL 的「重新种子」规则复杂化。

### 6.4 HIL 面板状态放在哪里

- **选择视图生命周期（`HilView` Loaded/Unloaded）**：与旧 `HilWindow`
  行为最接近，改动面小；目录工厂把 store 交给视图，并使用独立
  `_panelStateApplied` 标记。
- 备选壳层统一管理：需要在 `ViewStateChanged` 里区分首次挂载/移动/隐藏，
  状态机更复杂，容易在移动时重复 Apply。

### 6.5 Script 停止语义与全局 Stop 汇总

- **选择请求语义 + 可等待收尾**：视图关闭不阻塞 UI，但 `Stop` 不提前翻转
  `IsRunning`；全局 Stop 的参与者等待执行任务（有界超时），超时报
  `PartiallyStopped` + 「任务仍在收尾」，只有真正收尾才报 `Stopped`。
- 备选同步等待被否决：WPF 关闭路径不能 await，UI 线程阻塞会死锁或冻结。
- 备选立即返回 `CompletedTask` 被否决：会把仍在收尾的任务汇总成「已停止」，
  违反总 spec §6.3 的真实停止要求。

## 7. 明确不做

- 不把 HIL 结果/历史/报告拆成独立视图。
- 不新增 HIL / 脚本 / 编辑器的快捷键。
- 不改变 HIL 运行/试运行的互斥规则、执行器或报告格式。
- 不改变脚本引擎的 V8 生命周期、草稿格式或输出缓冲策略。
- 不为 ECU 编辑器新增自动保存、草稿或 WebView2 编辑器。
- 不把 HIL 的 SecOC 配置与全局 SecOC 设置合并。
