# 第 8 批子 spec：TraceViewer 接入工作台

- 日期：2026-12-03
- 状态：已实施（8a，2026-12-03，最终 HEAD `98baafa0`）；R5 生命周期 / R6 测试均 APPROVE。
  实施后按实际行为收紧 spec：`AppShell.Dispose` 的 UI 线程约束、活动 anchor 取 union 前
  保存快照、恢复候选按解析后的实例 id 去重/拒绝、两条测试行的控制器级/壳级覆盖分层。
- R1（三路 fable：架构/生命周期、测试可证伪性、代码接地）：均 REQUEST_CHANGES；
  已吸收「活动 anchor 优先级、顶部离线来源、AncestorType=Window、AppShell.Dispose、
  图表填充清理、双重失败事务、测试替身/基线/旧用例处置」等修订。
- R2（架构 + 测试两路）：REQUEST_CHANGES；已吸收「宿主 Close 结构化结果、
  双失败不得用 IsAttached 猜测、Activate 抛错仍要兜底、已排队图表/NM 回调守卫、
  保存先校验 VM、活动 anchor 用激活序列而非终态断言、Series 退订用例」。
- R3（架构 + 测试两路）：REQUEST_CHANGES；已吸收「两态 Close 与五态映射、
  逐实例失败缓存与事件顺序、rejectedThisRestore 排除集、结构化失败上报、
  NM 双分支 disposed 守卫、保存异步 disposed 检查、Dispatcher token、
  测试 seam/可观察断言」。
- R4（架构 + 测试两路）：REQUEST_CHANGES；已收敛为两态宿主契约，修复
  「Visible 短路恢复、第三态清理死结、未知实例误判 Closed、TryClose 调用方
   false 分支、恢复 proxy 必须真实 host、保存 snapshot seam、host Close 双分支、
  queued 回调证明、HostProxy 调用序列」。
- R5：生命周期 **APPROVE**；测试 REQUEST_CHANGES（3 条 Important：首候选
  Materialize/Attach 前置、双失败拆 controller/真实壳、NM 无 Dispatcher 分支），
  已补。
- R6：测试 **APPROVE**（四条 Important 闭合，无新增问题）。
- 上级：`2026-11-29-canoe-workspace-design.md`（总 spec）§4.2、§5.1、§5.3、§5.4、
  §7.2、§7.6、§7.7、§9.3、§9.4、§12.2、§13.1、§13.2
- 同批边界：本批只做 **8a：TraceViewer 窗口 → 工作区视图**。3a-2 离线只读写守卫
  （总 spec §13.2#5/#13）在本批完成后才有触发主体，另立 8b，不在本批认领。
- 与总 spec 文档边界的关系：总 spec §10 引用的
  `2026-11-29-workspace-traceviewer-nm-ai-design.md` **在仓内从未存在**；AI 部分已由
  `2026-12-02-workspace-ai-handoff-design.md` 以收窄范围落地，NM 已有既有设计与实现。
  本文只补 TraceViewer 视图迁移，不重做 AI/NM，也不重命名既有引用。

本批把 `TraceViewerView` 从顶级 `Window` 收敛为工作区视图，删除
`WindowKey.TraceViewer` 与 `WindowHostService` 的 TraceViewer 宿主路径，保留多源、
主时钟、绿/蓝锚点、X 轴同步、J1939 离线重组/TP 注解、NM 面板和 AI 对话页。不改
TraceViewer 的数据模型、图表算法、NM 分析算法或 AI Handoff 语义。

## 1. 现状（回源码核实）

### 1.1 入口与宿主

| 能力 | 当前宿主 | 目录状态 | 旧入口 |
|---|---|---|---|
| TraceViewer | `TraceViewerView : Window` | **未注册** | 菜单 `ShowTraceViewer`、`WindowKey.TraceViewer`、窗口菜单项 |

- `TraceViewerView.xaml` 根元素是 `Window`，`Title="追踪查看器"`，
  `Width="1200" Height="800"`；内容主体已经是稳定的 `DockPanel`，无需重写
  图表、NM 或 AI 面板。
- `ShowTraceViewer` 走 `WindowHostService.Show(WindowKey.TraceViewer, ...)`：
  缓存窗口、设置 `Owner`、把窗口登记到「窗口」菜单；再次点击只 `Show/Activate`
  已有窗口。
- `TraceViewerViewModel` 在 DI 中注册为 **transient**：每个窗口解析一个新实例；
  会话级状态（sources / watch 列表 / 分组 / master / 过滤）保存在
  `ITraceSessionService` / `ITraceSessionRegistry` 单例中。
- 窗口 `Closed` 事件负责 `UnsubscribeAllCompletedHandlers()`、退订
  `ChartViewModel.Series.CollectionChanged` 并 `TraceViewerViewModel.Dispose()`。
- `TraceViewerViewModel` 构造函数调用
  `_chatToolContext.AttachTraceViewHost(this)`；`Dispose()` 调用
  `DetachTraceViewHost(this)`。AI 工具与证据链接依赖这个宿主。
- 文件菜单「保存会话」(`AppShellViewModel.SessionFlow.SaveSessionAsync`) 从
  `WindowHost.GetCached(WindowKey.TraceViewer)?.DataContext` 取 VM；窗口未打开时
  提示用户先打开窗口。
- 入口基线 `cmd:ShowTraceViewer` / `window:TraceViewer` 仍是 `pending`，
  `newLocation=view:traceviewer`，`currentLocation=window:TraceViewer`。
- 窗口专属依赖不止一处：
  - code-behind 的 `DbcTreePickerWindow { Owner = this }`；
  - XAML 里 4 处 `RelativeSource AncestorType=Window`（SetMaster、比较源、RemoveTrace、
    RemoveFromWatch），迁移后必须改成视图类型，否则按钮在独立 `UserControl`
    加载或非 Window 宿主中会**静默失绑**；
  - `Closed` 生命周期与 `Title` / 固定 `Width` / `Height`。
  其余 DPI、鼠标、Popup、图表交互都只依赖 `Visual`/`FrameworkElement`。

### 1.2 本批必须补的缺口

1. **窗口绕过工作区**：无法停靠、Tab、移动、恢复；关窗直接销毁 VM，和
   「移动不重建实例」的工作区契约不一致。
2. **AI 宿主生命周期**：挂/摘在 VM 构造/Dispose 上，迁移后必须由视图移除驱动，
   不能由窗口 `Closed` 驱动。
3. **保存会话依赖窗口缓存**：迁移后没有 `WindowKey.TraceViewer`，必须改为从
   当前视图 VM 取。
4. **恢复路径空白风险**：如果存档把 `traceviewer` 锚点存为活动项，
   `ApplyModel` 只建空骨架；`EnsureMainViewActivated` 当前看到「有活动 anchor」
   就提前返回，可能留下空白主区域。必须处理「活动骨架尚未物化」。
5. **入口基线**：两条 pending 必须迁为 `migrated`，`window:TraceViewer` 标
   `sourceRetired`，pending 归零。
6. **顶部来源映射**：`WorkspaceViewController.ResolveDataSource` 当前只把
   `replay` 识别为回放，其他一律 `Realtime`；`traceviewer` 迁入后会错误显示
   「实时」，违反 §6.4。
7. **窗口专属绑定**：XAML 4 处 `AncestorType=Window` 会在独立 `UserControl`
   或非 Window 宿主中静默失绑。
8. **应用退出清理**：窗口 `Closed` 兜底消失后，`AppShell.Dispose` 不释放
   TraceViewer VM，NM/图表填充/session 订阅/AI 宿主会泄漏。
9. **测试债**：现有 `ShowTraceViewerCommand_Opens_The_TraceViewer_Window`、
   `SaveSessionAsync_WithOpenTraceViewerWindow`、`WindowHostServiceTests` /
   `WindowStateStoreTests` 的 `WindowKey.TraceViewer` 用法都需要改写。

## 2. 视图映射与生命周期

### 2.1 注册项

| ViewTypeId | 标题 | 目录 | 能力 | 实例 | 默认放置 | MenuOrder |
|---|---|---|---|---|---|---|
| `traceviewer` | 追踪查看器 | main | `Offline \| ReadOnly` | Single | Floating | 48 |

- 能力位表达「离线 ASC/BLF 分析，零总线写」；**本批只登记元数据，不实现
  服务层写守卫**。守卫是 8b。
- **数据来源必须如实上报**：`WorkspaceViewController.ResolveDataSource` 对
  `traceviewer` 返回 `ViewDataSource.OfflineReadOnly`，顶部显示「离线只读」，
  不得沿用当前「除 replay 外一律 Realtime」的规则把它显示成「实时」。
  这不等于实现写守卫，只是 §6.4 的顶部状态语义。
- 不进入默认骨架：`WorkspaceDockLayoutBuilder` 只展开 `Docked` 视图。首次从
  菜单打开时浮动；允许用户拖回停靠区。
- 目录工厂复用壳的 transient 工厂：
  - `AppShellViewModel` 新增只读属性 `TraceViewer`（当前 VM，未物化时为 null）
    与内部方法 `CreateTraceViewerViewModel()`；
  - 工厂先调 `shell.CreateTraceViewerViewModel()`，再
    `new TraceViewerView(vm)`；不得在工厂里 `new` 第二个 VM；
  - 构造视图抛异常时释放刚创建的 VM，避免 transient VM 泄漏。
- 视图物理路径保持 `Views/TraceViewerView.xaml`；XAML 根元素改为
  `UserControl`，去掉 `Title` / 固定 `Width` / `Height`，保留
  `MinWidth`/`MinHeight` 由内容决定。窗口标题统一取目录 `Title`。

### 2.2 VM 生命周期

`TraceViewerViewModel` 仍保持 transient：每个 `traceviewer` 物化周期一个实例。
这样保留既有「关窗后重开是新 VM」的语义，同时避免把图表/大文件状态提升为
应用级单例。

- **创建**：`CreateTraceViewerViewModel()` 调 `_traceViewerFactory()`，把结果存到
  壳的 `_traceViewerViewModel`，并由工厂构造视图。若已有当前 VM，直接抛
  `InvalidOperationException`（单实例策略下不应发生；失败由控制器显示失败占位）。
- **移动/浮动/停回**：View 与 VM 都是同一引用；不得重新构造、不得重新加载
  ASC/BLF、不得重新导航图表。
- **隐藏**：`TraceViewer` 关闭策略是 Remove，不提供 Hide；若测试或将来通过
  `SetVisible(false)` 折叠，VM 仍保留，重新显示不重建。
- **移除**：控制器 `CompleteRemoval` 触发 `ViewInstanceRemoved`；壳按
  `ResolveTypeId == "traceviewer"` 调 `DisposeCurrentTraceViewer()`：
  - 先清空 `_traceViewerViewModel`，再 `vm.Dispose()`；
  - VM Dispose 内部依次退订 registry/session/DBC、取消 NM、detach AI 宿主；
  - **必须清理图表填充链路**：`_fillEngine.Dispose()`（`CancelAll`）、清空
    `_activeFillRequests` / `_activePlots`、断开 series/request 的
    `RefreshCallback`。`FillRequest.RefreshCallback` 是可变属性，必须置为
    空操作而不是 null，避免填充任务在取消竞态中调用到 null；series 的回调
    置 null。否则填充任务仍可能在已移除的视图上回调，并钉住
    `WpfPlot`/VM 对象图；
  - 视图订阅 VM 的新增 `Disposed` 事件，在事件中
    `UnsubscribeAllCompletedHandlers()`、退订
    `ChartViewModel.Series.CollectionChanged` 并退订 `Disposed` 自身；
    顺序必须在 VM 的填充回调清理之后，防止图表完成事件把视图钉在 VM 上。
  - **已排队的回调必须自带守卫**：`TraceViewerView` 的填充完成/拟合回调在
    执行前检查视图 `_disposed`；`TraceViewerViewModel.RunNmAnalysisAsync`
    入口先检查 VM disposed 并直接返回；`OnNmProfileFilesChanged` 的
    **无 Dispatcher 直接重算分支**和 **Dispatcher 排队分支**都检查
    disposed/代数，不得在 Dispose 后重新创建 `_nmCts` 或启动分析；
    `ChartFillEngine` 把取消令牌传给 Dispatcher 调度，并在回调开头检查；
    清空 `ChartViewModel.PlotResolver`。只取消任务、不封住已入队回调是不够的。
- **物化失败**：`Attach → Detach → 失败回滚` 必须当成事务处理，且不能靠
  `IsAttached` 猜测内容是否还在。
  - 先修宿主契约：`IWorkspaceDockHost.Close` 返回具名
    `WorkspaceDockCloseResult` **两态**：
    `Closed`（内容、附件、布局清理全部完成）与
    `ContentRetained`（任何内容/附件/布局仍存活，包括只清理了一半）。
    **不存在“内容已脱离但布局未清”的成功态。** 失败时宿主必须先尝试把
    内容/附件恢复到可继续运行的状态；恢复不了就抛异常，控制器一律按
    `ContentRetained` 处理。`AvalonDockWorkspaceHost.Close` 不得在 `finally`
    中无条件 `_attachments.Remove`；只有完全关闭才能移除附件。未知实例只在
    宿主**同时确认**无 Content、无附件、无布局锚点时才返回 `Closed`；
    任一存在或无法确认都返回 `ContentRetained`。
    `InMemoryWorkspaceDockHost`、测试 `HostProxy` 同步
    实现两态，不保留旧 `void Close` 兼容层。
  - **两态映射必须写死**：
    - `Closed`：Materialize 回滚路径 Dispose VM、状态 `Failed`、释放
      allocation，允许下次新建；正常 `TryClose` 走 `CompleteRemoval`。
    - `ContentRetained`：不 Dispose、不 `CompleteRemoval`、不发
      `ViewInstanceRemoved`、不替换真实 Content。Materialize 回滚路径保留
      `ViewInstance`/VM/allocation 并把状态置 `Failed`；正常关闭路径保持
      原状态，但必须写入逐实例失败原因，`TryClose` 返回 false 并由调用方
      上报。失败原因供 `FailureReasonOf` 读取，状态保持不等于没有失败。
  - 控制器按实例记录 `failedViewInstance + CloseResult`；**先写失败结果，再
    `SetState(Failed)` 发事件**，保证壳收到 `ViewStateChanged` 时
    `FailureLeavesContentAttached(id)` 已可读。失败记录只在成功移除或新实例
    建立时失效；旧实例的晚到事件必须按实例 ID 校验，不得替换新实例 Content。
    `ContentRetained` 时不释放 allocation；Failed 重试若命中该缓存，只复用
    实例做关闭/清理，禁止工厂、`Attach`、激活、占位和 Dispose。
  - 结构化失败不抛异常时，`TryClose`/Materialize 调用方必须显式上报
    失败原因（状态栏/日志），不能因为「没抛」就静默成功。`TryClose` 返回
    false 时，调用方用 `FailureReasonOf(id)`/结构化结果区分「确认取消」与
    「关闭失败」：前者无失败原因、不报错；后者必须上报。
  - 三个生产关闭入口 `OnCloseActiveViewRequested`、`OnFloatingCloseRequested`、
    `RemoveActiveTraceInstance` 都要显式处理 false：记日志/写状态栏；
    只有 true/`Closed` 才能继续执行 `WireDockSkeleton`、清活动实例等
    成功后的同步动作。不得把 false 当成功继续跑。
  - 工厂构造视图失败：工厂负责 `vm.Dispose()` 并清空壳的当前 VM；控制器
    未拿到 ViewInstance，下次重试可以新建 VM。
  - `Attach` 后 `Detach` 失败且回滚 `Close` 返回「已完全关闭」：内容已脱离，
    壳在 `ViewStateChanged` 看到 `traceviewer` 的 `Failed` 时
    `DisposeCurrentTraceViewer()`；下次重试得到新 VM。
  - `Detach` 失败且回滚 `Close` 返回「内容仍保留」：`Failed` 但真实 View
    仍挂在宿主/视觉树里。控制器必须保留已创建的 `ViewInstance`（失败实例
    缓存）；壳**不得** Dispose 当前 VM、不得用失败占位替换
    `anchorable.Content`、重试不得再调工厂。重试只允许复用该实例做
    **清理性关闭**，不得把失败实例重新激活；关闭成功后才允许按新实例重开。
    无法清理时保持原内容和失败提示「请重启应用」类终态错误。
  - 所有「是否可安全 Dispose」的判断都由控制器的结构化失败结果提供
    （例如 `FailureLeavesContentAttached(id)`），不得由壳或 `IsAttached`
    自行推断。
- **重开**：移除后再次打开必须得到新 VM；会话级 sources/watch/filter/master
  仍在单例服务中，重新打开后由 VM 构造时的 `OnRegistrySourcesChanged` 恢复。
- **应用退出**：进程结束，不额外做「安全停止」，也不走控制器 `TryClose`
  （避免在退出路径引入新的异步等待）。但 `AppShell.Dispose` 必须幂等调用
  `DisposeCurrentTraceViewer()`，与正常 Remove 共用同一清理函数。否则迁移后
  不再有窗口 `Closed` 兜底，NM 后台任务、profile `FileSystemWatcher`、
  session 订阅和 AI 宿主都会泄漏到已关闭的 VM 上。
  该清理必须在 **UI 线程**执行（生产路径为 `OnClosed`）。非 UI 线程
  （如 DI 容器在测试/退出线程释放窗口）不得读取
  `FrameworkElement.DataContext`：用 `Dispatcher.CheckAccess()` 守卫，
  非 UI 线程记录警告并把清理延后到 UI 线程关闭路径，不得抛
  `VerifyAccess`，也不得静默吞掉。

### 2.3 关闭策略

| ViewTypeId | 去向 | 修饰 | 理由 |
|---|---|---|---|
| `traceviewer` | Remove | 无 | 离线分析视图，没有需要跨关闭继续执行的领域任务；图表填充/NM 分析是视图级后台工作，Remove 时取消并清理。关闭应释放 VM 与图表内存；会话级 sources/watch/filter 在单例服务中，重开可恢复；只有 VM 级图表/锚点状态重置，与迁移前关闭窗口一致。 |

- 不使用 Hide：TraceViewer 没有需要跨关闭继续执行的任务，Hide 会让浮动窗 X
  变成「永久隐藏」，用户无法释放大文件和图表内存。
- 不使用 DomainStop：没有领域停止动作；NM 分析在 VM Dispose 中取消即可。
- 不使用 Confirm：没有未保存文档概念；`.tmtrace` 保存是显式命令，自动会话
  快照继续由 `TraceSessionAutoSaver` 管理。用户点 X / 「关闭当前视图」即移除，
  与旧窗口关闭行为一致。
- 浮动窗 X 与显式关闭走同一 `ViewClosePolicy.Remove()`；不得让 AvalonDock
  自己的 `CanClose=false` 静默吞掉。

### 2.4 保存会话

`AppShellViewModel.SessionFlow.SaveSessionAsync` 不再查 `WindowHost` 缓存：

- 取壳的 `TraceViewer` 当前 VM，并校验壳维护的 `TraceViewerUsable`：
  控制器状态为 `Visible` / `Hidden` 时为 true，`NotCreated` / `Removed` /
  `Failed` 时为 false（由壳在 `ViewStateChanged` 回写）；
- 只要视图曾成功物化且未移除（包括隐藏/浮动/停靠），就可以保存；
- 从未创建、已移除或处于 `Failed` 时，提示「请先打开追踪查看器视图」并返回，
  不写文件；不得用失败/已释放的 VM 保存；
- **先校验再弹保存对话框**：当前实现先 `ShowSaveDialog` 再查缓存窗口；迁移后
  必须先用 `TraceViewerUsable`/当前 VM 拒绝未打开场景，避免用户白选一次路径；
  对话框返回后再次校验 VM/状态，若期间被 Remove，则不写文件并提示；
- **异步写盘竞态**：`TraceViewerViewModel.SaveSessionAsync` 在入口、
  `BuildSnapshotAsync` 返回后、真正 `_sessionLibrary.Save` 前都检查
  `_disposed`；任一时刻已 Dispose 就中止，不写文件、不写 RecentSessions。
  不得只在对话框前后校验而把异步写盘期间的 Dispose 留给调用方猜。
  `TraceSessionLibrary` 是 sealed、`Save` 非 virtual，`BuildSnapshotAsync`
  也非 virtual；为测试注入可控 snapshot/save 委托（或等价内部 seam），让
  「Dispose 后放行仍零 Save」可观察，不能只靠文件不存在判断；
- 保存路径、`.tmtrace` 内容、`RecentSessions` 记录逻辑不变；
- 不得为了保存而自动物化视图——那会让「保存会话」变成隐式打开。

### 2.5 启动恢复与活动骨架

`traceviewer` 是 Floating，默认不进入骨架；若用户把它停靠并保存，快照里会有
`traceviewer` 锚点。恢复路径必须满足：

- 快照包含 `traceviewer` 时，控制器按目录注册/adopt 该实例；`Prune` 不得把它
  当成未知视图删掉；
- 恢复期间仍然暂停 `SelectedMainTabIndex` / `SelectedRightTabIndex` 的索引桥；
- **恢复统一走单一候选循环，不以 Visible/Hidden 作为“已点亮”判据**：
  `ApplyModel` 后按「主区域活动 anchor → `SelectedMainTabIndex` 对应视图 →
  可见 Docked 主视图」构造候选列表并去重；恢复索引期间不先激活任何视图。
  活动 anchor 的权威来源是 **union 前的保存快照**（`DockTabs.ActiveIndex`）：
  `UnionMissingDockedViews` / `MoveToTab` 会把活动索引改写成最后并入的视图，
  因此不得用 union 后的运行时树或 `SelectedContentIndex` 推断用户上次活动视图；
  仅当没有保存快照时才回退到运行时 `IsActive`。
  恢复流程维护 `rejectedThisRestore`（`HashSet<string>`），由
  `RestoreLayout`、`EnsureMainViewActivated`、候选查询共用。
  对每个候选先跳过排除集，再调用 `TryActivateMainView(id)` 并消费布尔结果：
  - true → 停止，本轮恢复完成；
  - false → 把该实例加入排除集并继续下一个候选。
  去重与排除集必须键在 `ResolveInstanceForActivation(candidate)` 解析后的
  **实例 id** 上，而不是原始候选字符串：多实例视图的候选可能是类型 id
  （如 `trace`），解析后才是 `trace#2`；否则失败实例会被类型候选再次解析并重试，
  破坏「失败候选本轮只尝试一次」。
  `Materialize` 成功但宿主 `Activate` 抛错时，控制器状态可能仍是 `Visible`；
  不得因此提前返回或认为已点亮，必须继续尝试下一个候选。活动 anchor 也必须
  实际调用一次 `TryActivateMainView`，不能因为它是 `Visible`/`Hidden` 就直接
  “保持”。
- 候选查询返回**可枚举/带排除集**的结果，不能只返回单个
  `FirstVisibleMainViewId`；`FirstVisibleMainViewId` 的 `Failed` 过滤保留，
  但不能替代排除集。最终无成功候选时保留失败提示，不得停在空白。
- 若活动 anchor 不存在或不可恢复，仍落到候选列表后续项；不得用未物化的浮动
  `traceviewer` 当启动兜底。
- 浮动窗口几何仍不在本批持久化范围（总 spec §5.3 的骨架批次豁免尚未解除）：
  - 用户曾把 `traceviewer` 停靠并保存：快照里有锚点，重启后按停靠位置恢复；
  - 用户上次只是让 `traceviewer` 浮动：浮动项不在当前布局快照，重启后
    **不会自动打开**，必须从菜单重新打开；
  - 重新打开后的浮动窗口尺寸/位置使用宿主默认值，不恢复上次几何。
  这是已知缺口，必须写进实施台账，不得声称「浮动布局已保存」。

### 2.6 旧窗口入口退役

- 删除 `WindowKey.TraceViewer` 枚举值与 `WindowHostService.DisplayNameOf` 分支；
  旧 `window-state.json` 中的字符串键读入后无人查询，自然失效。
- `ShowTraceViewerCommand` 只发 `ViewActivated("traceviewer")`，不再创建窗口。
- 删除 `ViewSwitchFlow` 对 `_windowHost.Show(WindowKey.TraceViewer, ...)` 的调用；
  菜单「追踪查看器」不再带省略号（它不再是模态窗口）。
- `WindowHostService` 继续服务其他二级窗口；不得为了本批重构整个 WindowHost。

### 2.7 入口基线

| oldEntryId | newLocation | currentLocation | migrationStatus | sourceRetired | verification |
|---|---|---|---|---|---|
| `cmd:ShowTraceViewer` | `view:traceviewer` | `view:traceviewer` | `migrated` | — | `AppShellViewModelTests.ShowTraceViewerCommand_Activates_The_TraceViewer_View` |
| `window:TraceViewer` | `view:traceviewer` | `view:traceviewer` | `migrated` | `true` | `AppShellViewModelTests.ShowTraceViewerCommand_Activates_The_TraceViewer_View` |

- 基线总数保持 88；本批不新增/删除入口，只把两条 pending 迁为 migrated。
- 迁移后 `pending` 为空；`EntryBaselineReconciliationTests` 中所有“pending 非空”
  的守卫必须改为“pending 为空”，并保留 `wontfix` 合法三态。

## 3. 行为设计

### 3.1 多源、锚点与图表

- 多源加载、主时钟选择、比较源、绿/蓝锚点、X 轴同步、Fit、J1939 离线重组/
  TP 注解、采样表全部保留；本批只换承载壳，不改 ViewModel 数据流。
- 移动/浮动/停回不得重新加载文件、不得重建 `ChartViewModel.Series`、不得重置
  用户缩放或滚动。`TraceViewerView` 现有的 `Loaded`/`SizeChanged` 图表接线
  继续工作；ScottPlot `WpfPlot` 在同一视图实例内保持同一 `Plot` 引用。
- 关闭视图才释放 VM。重新打开得到新 VM 时，`ChartViewModel.Series` 从空集合
  起步，用户已勾选的 Plot opt-in 不跨重开保留；sources/watch/filter/master 由
  单例 session/registry 恢复。这与既有窗口关闭后的行为一致，不得把它写成
  「重开恢复全部图表状态」。

### 3.2 AI 与 NM

- `TraceViewerViewChatPanel` 继续绑定单例 `AiConversationViewModel`，与独立
  `ai` 视图共享同一份历史；两处仍是不同控件实例。
- `TraceViewerViewModel` 仍是 `TraceChatToolContext.CurrentTraceViewHost` 的唯一
  注册者：
  - 创建 VM 时 Attach；隐藏/移动/停靠期间保持；
  - Remove 时 Dispose → Detach；旧 VM 晚到的 Detach 不得抹掉新 VM；
  -  `ai` 视图在无宿主时按既有行为降级，不新增第二套工具上下文。
- NM 面板继续作为 TraceViewer 内部 Tab；本批不把 NM 拆成独立工作区视图。

### 3.3 窗口专属代码的替换

- `DbcTreePickerWindow { Owner = this }` 改为
  `Window.GetWindow(this)`；无宿主（单元测试/设计器）时 owner 为 null，
  仍可 `ShowDialog()`。停靠时 owner 是 AppShell，选择器按工作区模态阻塞主窗；
  这是从「只阻塞 TraceViewer 窗口」到「阻塞承载窗」的可见变化，实施台账要写明。
- XAML 中 4 处 `RelativeSource AncestorType=Window` 改为
  `AncestorType={x:Type local:TraceViewerView}`（新增
  `xmlns:local="clr-namespace:PeakCan.Host.App.Views"`），覆盖 SetMaster、
  比较源单选、RemoveTrace、RemoveFromWatch。不得改成 `AncestorType=UserControl`
  后赌最近祖先恰好是本视图——嵌套控件可能截胡，绑定会静默失败。
- `Title` 由目录标题提供；删除 Window 的 `Width/Height`，只保留
  `MinWidth/MinHeight`，避免停靠时固定尺寸撑破窗格。
- `Closed` 生命周期改为 VM `Disposed` 生命周期；`TraceViewerView` 不再实现
  窗口关闭副作用。
- `TraceViewerView` 其余鼠标、DPI、Popup、剪贴板、图表代码不变。

### 3.4 错误、空态与能力边界

- 文件加载失败、DBC 解析失败、图表初始化失败、NM 分析失败继续在原有
  `ErrorMessage` / 空态 / fallback 中上报；不得因为换宿主而静默。
- 失败占位只能替换「没有真实内容」的锚点。`Failed` 但控制器报告
  `FailureLeavesContentAttached == true` 时，`ReportActivationFailure` 不得把
  `anchorable.Content` 换成占位——那会把仍存活的真实 View 永久遮住，重试也
  无法恢复。
- `traceviewer` 只读能力位不改变现有服务行为；本批不新增写守卫、不改变
  Send/Replay/UDS/XCP 的写路径。8b 才验证「所有写操作在服务层不可达」。
- 不新增 `WorkspaceContext` 发布者；TraceViewer 的选中/锚点/NM 状态不进入
  共享上下文。

## 4. 测试与反向验证

### 4.1 STA / offscreen 约定

所有真实 WPF 视图用例走 `AppShellDockShellTests.NewShell + ShowShell + Pump`
（或等价 helper），沿用 `ShowActivated=false`、`ShowInTaskbar=false`、主窗与
浮动窗移出屏幕的约定；不得把测试窗口弹到用户桌面。

### 4.2 自动测试

#### 4.2.1 目录、布局与入口基线

| 测试 | 新期望 |
|---|---|
| `WorkspaceDockLayoutBuilderTests.ExpectedRegisteredIds` | 增加 `traceviewer`；`ExpectedDockedIds` 不变 |
| `WorkspaceDockLayoutBuilderTests.Build_Does_Not_Preopen_Floating_Views` | 在现有 `NotContain("multiframe")` 后追加 `NotContain("traceviewer")`；这样把 traceviewer 错注册为 Docked 时该用例本身也会红 |
| `ViewRegistryTests` | 新增 `traceviewer` 断言：main、`Offline\|ReadOnly`、Single、Floating、MenuOrder 48；工厂返回 `TraceViewerView` 且 VM 与 `shell.TraceViewer` 同一引用 |
| `EntryBaselineReconciliationTests.Every_View_Location...` | 视图目录 22 项；`expectedViewIds` / `migratedViewIds` 增加 `traceviewer` |
| 同上 `Every_Catalog_View_Has_A_Menu_Entry...` | `openCommandByView["traceviewer"]="ShowTraceViewerCommand"` |
| 同上 `Pending_Entries...` | 改为 `Pending_Entries_Are_Empty`：`pending` 为空；`wontfix` 仍合法 |
| 同上 `Every_Entry_Has_A_Migration_Status...` | 删除 `baseline.Should().Contain(e => e.MigrationStatus == "pending")` 守卫（本批完成后它必红）；总数仍 88，`migrated/wontfix` 合法态保留 |
| 同上 `Source_Evidence_Matches_The_Extractor` | `cmd:ShowTraceViewer` 行号由提取器回填；`window:TraceViewer` 标 `sourceRetired` 跳过 |
| `ViewClosePolicyTests` | `AppShell.ResolveClosePolicyForTest("traceviewer")` = Remove，无 Confirm/DomainStop |
| `ViewDataSourceTests` | `NewController()` 必须扩注册 `traceviewer`（`Offline \| ReadOnly`），否则 `ResolveDataSource("traceviewer")` 会走未知实例路径；新增 `TraceViewer_Reports_OfflineReadOnly`，并把 `No_View_Returns_OfflineReadOnly` 改成「只有 traceviewer 返回它，`replay` 仍为 Replay、`trace` 仍为 Realtime，其余视图不返回」 |
| `AppShellDockShellTests` | `TraceViewer_Reports_OfflineReadOnly_At_The_Top`：激活 traceviewer 后 `ActiveDataSource==OfflineReadOnly`，顶部文案含「离线只读」 |

#### 4.2.2 视图生命周期与真实壳

| 测试类 | 新增/修改 | 断言 |
|---|---|---|
| `AppShellViewModelTests` | `ShowTraceViewerCommand_Activates_The_TraceViewer_View` | 只发 `ViewActivated("traceviewer")`；`WindowHost.OpenWindows` 为空；命令**不触发 VM 工厂**，因此沿用默认 `Substitute.For<TraceViewerViewModel>()` 也不会抛 `TypeLoadException`；删除旧窗口用例 |
| 同上 | 入口基线方法级验证 | 方法正文出现 `traceviewer`，供基线 needle 命中 |
| `AppShellViewModelMessageBoxPromptTests` | `SaveSessionAsync_WithoutTraceViewer_PromptsToOpenTheView` | 未物化时提示「追踪查看器视图」，不写文件 |
| `AppShellDockShellTests` | `TraceViewer_First_Open_Floats_With_The_Catalog_Title` | `StateOf("traceviewer")==Visible`；anchorable `IsFloating`；标题「追踪查看器」；`DockHost.GetViewModel` 与 `shell.TraceViewer` 同一引用 |
| 同上 | `TraceViewer_Move_Keeps_The_Same_View_And_Chart_State` | Detach/Reattach 后同一 View/VM；`ChartViewModel.Series` 集合与 `WpfPlot.Plot` 引用不变；不重新加载 source |
| 同上 | `TraceViewer_Remove_Disposes_The_Vm_And_Detaches_The_Ai_Host` | `TryClose` 后 `StateOf==Removed`、`shell.TraceViewer==null`、VM `Disposed` 事件触发、AI 宿主为空 |
| 同上 | `TraceViewer_Remove_Unsubscribes_Series_CollectionChanged` | 在 `TraceViewerView` 增加**handler 累计调用次数**接缝（如 `SeriesChangedInvocationCountForTest`，不是订阅者数量）；先真实 Add 一次得到非零基线，再 Remove/Dispose，之后 Add/Remove/Clear，断言次数与 completion registry 均不再变化；不能只用 `Disposed`/AI 宿主用例替代 |
| `AiDualHostTests` | `TraceViewer_Stale_Dispose_Does_Not_Clear_The_New_Host` | 构造 VM A → Attach；构造 VM B → Attach（host=B）；再调 A.Dispose → `CurrentTraceViewHost==B`，验证 `DetachTraceViewHost` 的 `ReferenceEquals` 判据 |
| 同上 | `TraceViewer_Reopen_Creates_A_Fresh_Vm_But_Keeps_Session_State` | 重开后 VM 引用不同；sources/watch/filter 仍在单例 session；新 VM 重新 Attach 宿主 |
| 同上 | `TraceViewer_SaveSession_Uses_The_Materialized_View_Vm` | 真实壳打开 TraceViewer 后保存 `.tmtrace` 成功；隐藏态同样可保存；不依赖 `WindowHost` 缓存 |
| 同上 | `TraceViewer_SaveSession_Without_Vm_Does_Not_Show_Dialog` | 未物化时 `DidNotReceive().ShowSaveDialog`，不写文件、不写 Recent |
| 同上 | `TraceViewer_SaveSession_Removed_During_Dialog_Does_Not_Write` | 可计数 `IFileDialogService` 在 `ShowSaveDialog` 回调内真实 Remove 后返回合法路径：对话框恰一次、二次拒绝提示一次、目标路径不在 `RecentSessions`、文件与 `.tmp` 均不存在 |
| 同上 | `TraceViewer_SaveSession_Aborts_When_Disposed_During_Snapshot` | 用可控快照 seam 让 `BuildSnapshotAsync` 挂起；Dispose VM 后放行，断言 `_sessionLibrary.Save` 未被调用、文件不存在 |
| 同上 | `TraceViewer_AppShell_Dispose_Disposes_The_Vm` | `shell.Dispose()`（不经过控制器 TryClose）后 VM `Disposed` 触发、AI 宿主为空、NM 订阅释放；再次 Dispose 幂等 |
| 同上 | `TraceViewer_Restore_With_Active_Docked_View_Materializes_It` | 新增 helper `TraceViewerActiveAnchorJson()`：traceviewer 位于主区域活动位、`SelectedMainTabIndex` 指向别的视图；记录激活序列，断言 traceviewer 是**第一个**被激活的主区域视图、`SelectedMainTabIndex` 指向的视图**没有**被物化（工厂调用/`StateOf==NotCreated`），不能只断言最终 `Visible`——否则「先激活 Trace 再激活 traceviewer」也会绿 |
| 同上 | `TraceViewer_Restore_With_Active_Skeleton_Does_Not_Reuse_Failed_Candidate` | `FirstVisibleMainViewId` 跳过 `Failed`，活动骨架激活失败后落到下一个可物化主视图 |
| 同上 | `TraceViewer_Restore_When_Activate_Throws_Falls_Back` | factory 必须返回真实 `AvalonDockWorkspaceHost`（`TryRestoreDockLayout` 会拒绝非真实 host），通过 internal `Activate` 故障委托按实例注入一次异常并记录调用序列；先断言存档已采用、**第一候选已成功 Materialize/Attach 且 Activate 恰一次并真实抛错**，再断言第二候选完成 Materialize/Activate；不能只检查最终 `Visible` 或非空 |
| 同上 | `TraceViewer_Restore_With_Unrecoverable_Active_Skeleton_Falls_Back` | 活动骨架无法物化时落到首个可见主视图，主区域不空白 |
| 同上 / `WorkspaceViewControllerTests` | `TraceViewer_Materialization_Failure_Releases_The_Transient_Vm` | 工厂构造失败后 `shell.TraceViewer==null`；用 `Detach` 抛错但回滚 `Close` 成功的假宿主验证控制器 `Failed` 路径也释放 VM（`Disposed` 事件触发），下一次重试得到新 VM，不叠加第二个宿主。**覆盖分层**：控制器级由 `Materialization_Failure_Disposes_The_Created_Disposable_Vm` 断言 `Closed` 回滚释放 VM；壳级由 `TraceViewer_Remove_Disposes_The_Vm_And_Detaches_The_Ai_Host` 与双失败用例断言 VM/AI 宿主，不要求单条同名壳级用例 |
| 同上 / `WorkspaceViewControllerTests` | `TraceViewer_Double_Failure_Does_Not_Create_A_Second_Vm` | 复用/扩展 `HostProxy`（记录 Factory/Attach/Detach/Activate/Close 调用序列）让 `Detach` 失败、回滚 `Close` 返回 `ContentRetained`：断言工厂/Attach 均一次、VM 未 Dispose、AI host 不变；重试只做 cleanup/关闭、不再调工厂、不撞 `already attached` |
| `AppShellDockShellTests` | `TraceViewer_Double_Failure_Keeps_Real_Content` | 用真实壳 + host internal seam 制造双失败：断言原 View/VM 引用、`anchorable.Content`、`Parent`、`GetViewModel` 均不变，失败提示只写状态栏，不被占位替换 |
| 同上 / `AvalonDockHostApplyModelTests` | `Close_Detach_Failure_Keeps_Content_Attached` / `Close_PaneCleanup_Failure_Keeps_Content_Attached` | 给 `AvalonDockWorkspaceHost` 加 internal 故障 seam，分别覆盖 `DetachContent` 失败与 pane cleanup 失败；两者都必须显式返回 `WorkspaceDockCloseResult.ContentRetained`（或抛错，由控制器按 retained 处理），`IsAttached`、internal 附件计数、原 `anchorable.Content`/`Parent`、`GetViewModel` 全部保持；不得在 `finally` 无条件删附件，也不得返回 `Closed`。不得把契约测试降级成假宿主替身 |
| `WorkspaceViewControllerTests` | `Close_ContentRetained_Does_Not_CompleteRemoval` | 假宿主 `Close` 返回「内容仍保留」时：不触发 `ViewInstanceRemoved`、不 `CompleteRemoval`、状态保持、VM 未 Dispose；`TryClose` 必须返回失败/抛错而不是假成功 |
| `AppShellDockShellTests` | `TraceViewer_Close_ContentRetained_Reports_Failure` | `TryClose` 返回 false 且控制器报告内容仍保留时，`OnCloseActiveViewRequested`/浮动 X 必须把失败原因写状态栏，不能因为未抛异常而静默；视图内容保留；`WireDockSkeleton`/活动实例清理等成功同步动作不得执行 |
| 同上 | `Close_False_Does_Not_Run_Success_Path` | 对 `OnCloseActiveViewRequested`、`OnFloatingCloseRequested`、`RemoveActiveTraceInstance` 分别注入 false 结果，断言不执行成功后的骨架/活动实例清理 |
| 同上 | `TraceViewer_Failed_With_Live_Content_Is_Not_Replaced_By_Placeholder` | 通过宿主 internal failure seam 制造「内容仍保留」的 `Failed`：`anchorable.Content` 仍是真实 `TraceViewerView`，失败只写状态栏/提示，不换成失败占位 |
| 同上 | `TraceViewer_Remove_During_Chart_Fill_Stops_Callbacks` | 用可控填充 seam（测试 gate 阻塞在填充循环中）启动填充；先断言 Remove 前 `RefreshCallback` 至少被调过 N 次，再 Remove 并释放 gate，断言回调计数不再增长；不得只靠反射读 `_fillEngine` 判断「任务已取消」，也不得让真实填充在 Remove 前自然跑完 |
| 同上 | `TraceViewer_Remove_Drops_Queued_Chart_And_Nm_Callbacks` | 使用独立于填充 gate 的 Dispatcher/回调队列 seam：先证明 refresh、fit、NM dispatcher 三条队列在「未 Remove 时放行必执行一次」，再重新入队→Dispose→放行，分别断言图表回调与 `RunNmAnalysisAsync` 入口零增长、`_nmCts` 仍为 null；不得依赖 `Pump` 的偶然排布。**覆盖分层**：chart/NM 两条由 VM 级 `Dispose_Cancels_Fill_And_Drops_Queued_Callbacks` / `Dispose_Drops_Queued_Nm_Dispatch` 覆盖，fit 由壳级 `TraceViewer_Remove_Drops_Queued_Fit_Callback` 覆盖；不要求单条壳级用例同时驱动三队列 |
| 同上（VM 级 STA/非 WPF） | `TraceViewer_Nm_Direct_Branch_Does_Not_Run_After_Dispose` | 确保 `Application.Current == null`，走 `OnNmProfileFilesChanged` 无 Dispatcher 直接重算分支：未 Dispose 时 `RunNmAnalysisAsync` 计数 +1；Dispose 后触发同分支计数不增、`_nmCts` 仍为 null |
| `AiDualHostTests` | VM 级用例不动；宿主级用例改为在真实 AppShell 中物化 `traceviewer` 视图 | 仍验证 TraceViewer 面板与 `ai` 视图共享同一对话 VM；VM/视图移除后宿主为空。**现文件只构造 VM 与 ChatPanel，并没有构造 `TraceViewerView`，不得写成“全部改 UserControl 构造”** |

#### 4.2.3 既有测试的机械更新

| 测试 | 更新 |
|---|---|
| `AppShellViewModelMessageBoxPromptTests` | 删除 `SaveSessionAsync_WithOpenTraceViewerWindow_SavesThroughWindowVm`（由真实壳 `TraceViewer_SaveSession_Uses_The_Materialized_View_Vm` 取代）；`SaveSessionAsync_WithNoTraceViewerWindow_ShowsGuidance_AndDoesNotSave` 的提示文案改为含「追踪查看器视图」，与新用例 `SaveSessionAsync_WithoutTraceViewer_PromptsToOpenTheView` 合并或保留一条，避免重复 |
| `AppShellViewModelTests` | 删除 `ShowTraceViewerCommand_RoutesThrough_WindowHostService` / `ShowTraceViewerCommand_Opens_The_TraceViewer_Window`；保留命令存在性 smoke 或并入激活用例 |
| `WindowHostServiceTests` | `WindowKey.TraceViewer` 改用 `WindowKey.MultiFrame` / `BenchPanel`，只测试通用缓存/菜单 |
| `WindowStateStoreTests` | 所有 `WindowKey.TraceViewer` 引用（`Set_ThenLoadAcrossInstances_RoundTrips` 等）改用 `WindowKey.MultiFrame`；新增 `Load_WhenJsonContainsTraceViewerKey_TreatsItAsOrphan`：手写含 `"TraceViewer": {...}` 的 JSON，`LoadAsync` 不抛、其它键仍可读 |
| `AppHostBuilderTests` | 保留 `TraceViewerViewModel` transient 断言；`TraceViewerView` 仍不由 DI 注册，理由改为「目录工厂负责 UserControl 创建」 |
| `TraceViewerViewXamlTests` | 路径不变；新增根元素是 `UserControl`、且不再出现 `AncestorType=Window` 的结构断言；真实壳用例执行 SetMaster / RemoveTrace / RemoveFromWatch，断言 VM 命令被调用 |
| `ShellEntryExtractorTests` | 把 `ShowTraceViewer` / `WindowKey.TraceViewer` 字面量夹具改为视图激活入口，避免继续教提取器识别旧窗口 |
| `AppShellLayoutPersistenceTests` | 默认 `traceViewerFactory` 仍可保持替身；不要新增执行工厂的用例，否则 sealed 替身会抛 |
| `TraceViewerViewCompletionGuardTests` / `TraceViewerViewSeriesChangeTests` | 纯逻辑测试不变 |
| `NoRawColorGuardTests` | 文件清单不变 |
| `AppShellViewModelTests.NewVm` | `traceViewerFactory` 注入点保留；真实壳用例用它创建真实 VM |

### 4.3 反向验证（先改坏 → 红 → 还原 → 绿）

| 改坏点 | 应该变红的测试 |
|---|---|
| `ShowTraceViewer` 退回 `WindowHostService` | 激活意图 / `OpenWindows` 为空用例 |
| `traceviewer` 注册为 `Docked` | 默认骨架不含 traceviewer 用例 |
| 关闭策略改成 `Hide` | Remove/Dispose/宿主 detach 用例 |
| Remove 时只清字段、不 Dispose VM | `TraceViewer_Remove_Disposes...` 与重开新 VM 用例 |
| 视图移除时不退订 `ChartViewModel.Series.CollectionChanged` | `TraceViewer_Remove_Unsubscribes_Series_CollectionChanged`：Remove 后 Add/Remove series，视图处理程序不得再被调用 |
| 工厂里 `new` 第二个 `TraceViewerViewModel` | 不能只比 `GetViewModel==shell.TraceViewer`（抓不到构造后被丢弃的实例）：需工厂/构造计数为 1、AI host 不变、旧实例未被 Dispose |
| 保存会话退回 `WindowHost` 缓存 | 断言 `WindowHost.GetCached(WindowKey.TraceViewer)` 查询零次（或用真实壳证明缓存为空仍保存成功）；隐藏视图保存与未物化提示用例 |
| 恢复时把活动骨架当已点亮，或先按 `SelectedMainTabIndex` 激活 | 活动 anchor 用例必须断言 traceviewer 是第一个被激活的主视图、选中索引指向的视图未被物化；只断言终态 Visible 会假绿 |
| `FirstVisibleMainViewId` 不跳过 `Failed` | 失败锚点反复重试 / 启动兜底用例 |
| 恢复兜底只看 `Visible`、不看 `TryActivateMainView` 结果 | `TraceViewer_Restore_When_Activate_Throws_Falls_Back` |
| `ResolveDataSource` 对 traceviewer 仍返回 Realtime | 顶部「离线只读」用例 |
| XAML 保留 `AncestorType=Window` | `TraceViewerViewXamlTests` 的「根元素是 UserControl 且不再出现 `AncestorType=Window`」结构断言直接变红；SetMaster / RemoveTrace / RemoveFromWatch 真实执行只作行为补充，不能替代静态结构守卫 |
| `AppShell.Dispose` 不释放 TraceViewer VM | AppShell Dispose 后 VM 未 Dispose / AI 宿主残留用例 |
| `Host.Close` 在 `finally` 无条件删附件 | `Close_Failure_Keeps_Content_Attached` 的 Detach 分支与 pane cleanup 分支分别变异，对应两条独立测试；不能合并成一条 |
| 结构化 Close 返回失败但不抛异常，调用方静默 | `TraceViewer_Close_ContentRetained_Reports_Failure` |
| false 后仍执行成功同步动作 | `Close_False_Does_Not_Run_Success_Path` |
| Failed 且内容仍存活时仍替换占位 | `TraceViewer_Failed_With_Live_Content_Is_Not_Replaced_By_Placeholder` |
| Remove 时不清理 `_fillEngine` / `RefreshCallback` | 填充中 Remove 后仍回调已移除视图的用例 |
| Remove/Dispose 后已入队的图表或 NM 回调仍执行 | `TraceViewer_Remove_Drops_Queued_Chart_And_Nm_Callbacks` |
| Dispose 后 NM 无 Dispatcher 直接分支重新启动分析 | `TraceViewer_Nm_Direct_Branch_Does_Not_Run_After_Dispose` |
| 保存会话先弹文件框后校验 VM | `TraceViewer_SaveSession_Without_Vm_Does_Not_Show_Dialog` / `...Removed_During_Dialog...` |
| 异步快照期间 Dispose 仍写文件 | `TraceViewer_SaveSession_Aborts_When_Disposed_During_Snapshot` |
| 双重失败后重试仍调工厂或仍替换占位 | controller 级 `TraceViewer_Double_Failure...`（调用序列/工厂次数）+ 真实壳 `TraceViewer_Double_Failure_Keeps_Real_Content`（Content/Parent 不变） |
| 基线保留 pending 或删除 `window:TraceViewer` | 基线 pending 归零 / stale 对账用例 |
| 把 `Every_Entry_Has...` 的 `Contain(pending)` 守卫加回 | 标注为一次性人工变异验证：本批完成后该测试必须红；若要求长期防回归，另加「测试源码不得包含 `Contain(pending)`」结构守卫 |
| `window:TraceViewer` 未标 `sourceRetired` | 旧窗口入口退役对账用例 |

### 4.4 真实 WPF 验收（人工/后续自动化）

1. 菜单「追踪查看器」→ 浮动打开；加载两个 ASC + DBC，设置主时钟、绿/蓝锚点，
   观察图表与 NM 面板。
2. 拖动为浮动 → 停回主区域 → 再浮动：多源、缩放、滚动、锚点、AI 面板内容
   不重置；ScottPlot 图表仍绘制。
3. 关闭视图（浮动 X / 关闭当前视图）→ VM 释放、AI 宿主注销；重开为新 VM，
   会话源仍在。
4. 停靠/浮动状态下保存 `.tmtrace`：保存成功；未打开时提示先打开视图。
5. 旧存档把 `traceviewer` 存为活动锚点：启动后主区域自动物化 TraceViewer，
   不出现空白窗格。
6. 确认浮动几何**不**持久化（已知缺口，属 §5.2 不认领项）：上次仅浮动的
   `traceviewer` 重启后不自动打开，需菜单重开；在实施台账「已知缺口」段落
   记录，不把这项 negative 计入本批验收。
7. AI 面板与独立 AI 视图同时打开：历史一致；关闭 TraceViewer 后独立 AI 视图
   仍可用，工具按无宿主降级。

## 5. 验收

### 5.1 本批认领

- 总 spec §12.2 剩余入口：`cmd:ShowTraceViewer` / `window:TraceViewer` 迁入
  `view:traceviewer`；入口基线 `pending` 归零。
- §13.1 生命周期：移动不重建 View/VM；真实关闭才 Dispose。构造失败或
  `Detach` 失败但回滚 `Close` 返回 `Closed` 时可恢复并释放；返回
  `ContentRetained` 时保留实例/VM/allocation、不再调工厂并提示终态错误，
  **不视为可回滚**。
- §13.2#7 的 TraceViewer 子集：保存并重启恢复布局，`traceviewer` 锚点可恢复。
- §9.4：两条入口的 `verification` 指向真实执行命令的方法。
- §7.2：TraceViewer 以 `Offline | ReadOnly` 视图身份注册；能力位为 8b 提供
  唯一触发主体（本批不实现守卫）。

### 5.2 不认领

- 3a-2 离线只读写守卫（§13.2#5/#13）；本批只解除前置阻塞。
- 完整工作区文件 §8、资源引用/指纹、旧布局一次性导入。
- §9.2 七套布局预设；TraceViewer 进入「离线复核」预设留给预设批次。
- §5.3 浮动窗口几何持久化与跨屏钳制。
- TraceViewer 内部多源/锚点/J1939/NM/AI 算法改动。
- 把 NM 或 AI 拆成独立工作区视图。

## 6. 设计与取舍

### 6.1 默认 Floating 还是 Docked

- **选择 Floating**：保留迁移前「独立分析窗口」的使用习惯；不改变启动骨架，
  用户显式打开时才出现；仍可拖回停靠区。
- 备选 Docked 被否决：会改变默认启动布局，且 TraceViewer 是多源大视图，
  首次启动就占主区域不合理。

### 6.2 关闭 Remove 还是 Hide

- **选择 Remove**：没有后台任务；关闭应释放大图表和 VM，符合旧窗口关闭语义。
  会话级数据在单例服务中，重开可恢复；只有 VM 级图表/锚点状态重置。
- 备选 Hide 被否决：浮动 X 会变成永久隐藏，用户无法释放内存；且 TraceViewer
  不是 HIL/Record 那种必须跨关闭继续运行的任务。

### 6.3 transient VM 还是 singleton

- **选择 transient**：保留既有生命周期和测试语义；每个视图实例一个 VM，
  Remove 时 Dispose，避免图表/大文件状态泄漏到应用级。
- 备选 singleton 被否决：会让一次打开的大文件永久驻留，且与现有 DI 注册
  （transient）和 `AppHostBuilderTests` 契约冲突。

### 6.4 关闭策略仍留在组合根

- **沿用 `AppShell.ResolveClosePolicy` 单点解析**，本批不把关闭策略搬进
  `ViewDescriptor`。现有 21 个视图全走该解析函数；只为 `traceviewer` 单独
  引入目录字段会造成两套真值。
- 总 spec §4.1 的「策略移入目录」欠账不在本批顺手做；它需要一次覆盖全部视图
  的重构，应归入统一工作区批次。本批只保证新增分支仍落在同一个解析函数里。

### 6.5 8a / 8b 拆分

- **选择先 8a 后 8b**：8a 只做视图迁移，可用真实 WPF 移动/恢复验收；8b 的
  离线写守卫需要 `traceviewer` 作为触发主体，且会触及 Send/Bench/MultiFrame/
  Script/UDS/XCP 六条写路径，混在一起无法归因。
- 备选合并被否决：与第 3 批 3a/3b 的拆分理由相同——两套机制互不依赖，
  合并只会让失败无法定位。

## 7. 明确不做

- 不重写 TraceViewer 的多源、锚点、图表、J1939、NM、AI 内部算法。
- 不把 NM 或 AI 拆成新的工作区视图。
- 不实现 §9.2 布局预设。
- 不实现 §8 工作区文件、资源引用或旧布局导入。
- 不实现浮动窗口几何持久化。
- 不新增 TraceViewer 快捷键或菜单入口。
- 不改变 TraceViewer 的只读能力边界以外的写路径。
