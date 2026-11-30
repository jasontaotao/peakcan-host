# 工作台停靠切片验收 Checklist

- **日期**：2026-11-30
- **分支 / HEAD**：`worktree-workspace-docking-spike` / `b37bb0c3`
- **范围**：本文件是"停靠技术切片是否通过"的判定依据。只覆盖通用停靠外壳与两个重载控件，不覆盖尚未迁移的领域行为（Trace 过滤/滚动、Signal 绘图、Replay 游标等）。
- **依据**：总 spec `2026-11-29-canoe-workspace-design.md` §12.1、§13.2；ADR `2026-11-29-workspace-docking-adr.md`；实施计划 Task 9。
- **状态标签**：
  - **已自动验证**：有可重复执行的自动化证据，失败会红。
  - **仅人工**：没有自动化覆盖，或自动化只能覆盖等价路径，真实鼠标/真实应用路径必须人工执行。
  - **未验证**：当前环境不具备条件，结论未知，不得按通过计。

> **重要前提：真实应用尚未接入停靠壳。** 本切片按约束不修改 `AppShell.xaml` 与四个领域 VM，
> `AvalonDockWorkspaceHost` 只被探针和测试使用。因此凡是要求"在真实工作台里添加 Trace / 拖标签 /
> 切换 10 次 Tab"的验收项，**当前版本无法执行**；本文件给出的是接入后的操作步骤，切片阶段的
> 等价证据只来自探针（程序化 Float→DockAll）与定向单测。任何汇报不得把探针结果写成"真实应用已通过"。

---

## A. 自动化验证汇总（完整版）

### A.1 单元 / 定向测试（当前 HEAD 重跑前已有结果，来源见"证据"列）

| # | 验证项 | 状态 | 证据 / 来源 | 限定说明 |
|---|---|---|---|---|
| A1 | 入口基线提取（快捷键/菜单/工具栏/窗口/标签） | 已自动验证 | `ShellEntryExtractorTests` 11/11，Task 1 报告 | 字符串 fixture + 真实源码对账 |
| A2 | 入口基线对账（73 条、无丢失、无陈旧、owner 合法） | 已自动验证 | `EntryBaselineReconciliationTests` 4/4，Task 2 报告 | — |
| A3 | 停靠模型增删/切分/Tab/浮动/停回/序列化 | 已自动验证 | `DockModelTests` 19/19（简报 10 + 回归 9），Task 4 报告 | 纯内存模型，不含 WPF |
| A4 | 未知视图类型往返无损 | 已自动验证 | `DockModelTests.Unknown_Node_Kind_Preserves_Raw_Json`，Task 4 报告 | `"future-node"` / `"x":1` 原样保留 |
| A5 | `IWorkspaceDockHost` 身份契约（同 View/VM、重复 Attach、未知 id） | 已自动验证 | `WorkspaceHostReferenceIdentityTests` 3/3，Task 5 报告 | `InMemoryWorkspaceDockHost`，只证明契约允许不重建 |
| A6 | AvalonDock 不渗入 ViewModel 层 | 已自动验证 | `AvalonDockIsolationTests` 2/2，Task 5 报告 | 架构守卫 |
| A7 | 移动不触碰数据层（20000 帧、行引用不变、无 `CollectionChanged`） | 已自动验证 | `TraceMoveBenchmarkTests` 1/1，实测 `Detach+Reattach = 0.831 ms`，Task 7 报告 | **只对内存宿主有意义**；见人工项 H7 |
| A8 | 布局保存结构化失败 + 原目标保留 + tmp 清理 | 已自动验证 | `WorkspaceFileStoreTests` 5/5，Task 8 报告 | 失败用"目标路径是目录"确定性模拟，**不是字面只读目录** |
| A9 | 布局加载：缺失文件、损坏 JSON、超 8MB | 已自动验证 | `WorkspaceFileStoreTests`，Task 8 报告 | — |

**定向单测小计：45/45 通过**（11 + 4 + 19 + 3 + 2 + 1 + 5）。

### A.2 探针自动化（当前 HEAD `b37bb0c3` 各跑一次，见 §D）

| # | 验证项 | 状态 | 证据 / 来源 | 限定说明 |
|---|---|---|---|---|
| B1 | AvalonDock x86 构建 + 运行期 x86 | 已自动验证 | Task 3；HEAD 重跑 `--selftest` PASS `x86-process`；探针 Rebuild 0 error / 0 warning | 仅 build + 直接运行，未验证 publish/single-file |
| B2 | .NET 10 兼容（452 类型加载、窗口真实显示） | 已自动验证 | Task 3；HEAD `--selftest` PASS `net10-assembly-load` / `net10-window-shown` | — |
| B3 | 同一 View 跨普通 Window 重挂载（`ReferenceEquals`） | 已自动验证 | Task 3；HEAD `--selftest` PASS `remount-direct-window-referenceequals` | 程序化路径，不含鼠标拖拽 |
| B4 | AvalonDock Float → DockAll 同实例回停 | 已自动验证 | Task 3/5；HEAD `--selftest` PASS `float-dock-referenceequals` | 必须用 `DockAllFloatingWindows()`，单内容 `Dock()` 实测无效 |
| B5 | DPI 150% 单屏（DpiScale 1.50、无异常） | 已自动验证 | Task 3；HEAD `--selftest` PASS `dpi-150-single-monitor` | 探针带 PerMonitorV2 manifest；**主程序 manifest 已于 2026-11-30 补齐**（`src/PeakCan.Host.App/app.manifest` + csproj `ApplicationManifest`），但真实应用在双屏/混合 DPI 下的行为仍未人工验证 |
| B6 | 多显示器拖出/拖回 | **仅人工** | HEAD `--selftest` UNVERIFIED `multi-monitor-drag`；新增 `--mixed-dpi-drag` 程序化诊断 8/8 PASS | 本机已具备双屏（主 150% / 副 100%）；程序化路径见 B16，真实鼠标拖拽仍需人工（H4） |
| B7 | 许可为 Ms-PL（非 MIT） | 已自动验证（许可文本） | Task 3；HEAD `--selftest` PASS `license`，两包 LICENSE SHA-256 一致 | 用户已口头接受，**书面确认待补** |
| B8 | 真实 `TraceView` Float/停回实例保活 | 已自动验证 | Task 5；HEAD `--trace-identity` PASS `trace-attach/float/dock-referenceidentity` | 程序化路径；真实鼠标拖拽仅人工 |
| B9 | `BatchAppended` 订阅数移动前后保持 1 | 已自动验证 | Task 5；HEAD `--trace-identity` PASS `trace-batchappended-subscriptions`（baseline/float/dock = 1/1/1） | 探针反射统计事件订阅者，仅诊断手段 |
| B10 | 浮动状态下 Close | 已自动验证 | Task 5；HEAD `--trace-identity` PASS `trace-close-while-floating` / `trace-close-while-docked` | 浮动 Close 会顺带停回其它浮动窗（全局语义） |
| B11 | 双浮动窗 + 关闭其一 | 已自动验证 | Task 5；HEAD `--trace-identity` PASS `trace-dual-floating-close` | 关闭 A 后 B 仍在布局且实例不变 |
| B12 | WebView2 移动后内容/光标/选区/页面标记保留 | 已自动验证 | Task 6；HEAD `--control-remount` PASS `scriptview-remount-state`（sel `5-9` 保持、`navigationDuringMove=0`、`CoreWebView2Same=True`） | 程序化 Float→DockAll；真实鼠标拖拽与浮动窗内输入未验证 |
| B13 | WebView2 导航失败可重试、不假报就绪 | 已自动验证 | Task 6；HEAD `--control-remount` PASS `scriptview-navigation-failure-retry` | 仅覆盖 `NavigationCompleted(IsSuccess=false)`；渲染进程崩溃模态未覆盖 |
| B14 | ScottPlot 裸控件移动后数据/缩放/渲染保留 | 已自动验证 | Task 6；HEAD `--control-remount` PASS `scottplot-remount-state`（引用、1/1/1、200/200/200、轴范围、PNG 哈希、彩色像素一致） | 裸 `WpfPlot` + 生产 `PopulatePlot`；**不是**完整 `TraceViewerView` 窗口 |
| B15 | `PopulatePlot` 幂等（不新增曲线、不重置用户缩放） | 已自动验证 | Task 6；HEAD `--control-remount` PASS `scottplot-populate-idempotent` + 单测 | — |
| B16 | 混合 DPI：浮动窗在 100% 副屏时，主屏宿主的命中/overlay/target | 已自动验证（程序化路径） | HEAD `--mixed-dpi-drag` 8/8 PASS（commit `130e2095`）：`hit-icon-centers` 5/5 命中 | 反射调用 `DragService.UpdateMouseLocation`，**不含**真实鼠标的模态移动循环；真实拖拽仍见 H4 |

**探针小计：20 PASS / 21 checks，1 UNVERIFIED（B6 多显示器）。**
`--selftest` 在本机**按设计退出码为 1（partial）**，因为 B6 未验证；这不等于失败。任何 PASS→FAIL 或 `--selftest` 退出码 2 才是失败。

**环境变更（2026-11-30）**：本机已从单屏变为双屏——主屏 BOE 2560×1600 @150%，副屏 RTK2555
1920×1080 @100%（探针 PerMonitorV2 实测 `monitorCount=2`、`dpi=144x144` / `dpi=96x96`）。
因此 B6 的"环境不具备"前提已消失；但**真实鼠标拖拽路径仍未人工签字**，故 B6 状态改为「仅人工」而非「已自动验证」。

---

## B. 人工验收步骤（逐项可操作、含通过判据）

> 执行载体分三类：
> - **P = 交互探针**（现在可执行）：`spike/DockingProbe/bin/Release/net10.0-windows/DockingProbe.exe`（无参数）。
> - **D = 双屏环境**（自 2026-11-30 起本机已具备）：2 台显示器，主屏 150%、副屏 100%。
> - **R = 真实应用**（当前不可执行）：停靠壳尚未接入 `AppShell`，接入后按下列路径执行。
>
> 真实鼠标拖拽的空白：探针的 `Float` / `Dock` 按钮是程序化路径；`CanFloat=true` 时
> 也可以**直接拖动 "Trace Probe" 标签**生成浮动窗，这条是真实鼠标路径，P 类项目会用到。

### H1. 添加 Trace → 边缘停靠 → 拖成浮动 → 停回，ViewModel 实例不变

- **载体**：R（真实应用，待接入）；P（探针，仅等价控件 + 程序化身份验证）
- **真实应用步骤（接入后）**：
  1. 启动应用，保持空工作区。
  2. 通过"视图"菜单或 `Ctrl+D1` 添加 Trace。
  3. 按住 Trace 标签拖到主窗口左/右/下边缘，等到出现停靠指示框后松开。
  4. 再按住标签拖离停靠区，直到生成独立浮动窗。
  5. 把浮动窗的标签拖回主窗口的 Tab 组，松开。
- **探针等价步骤（现在可执行）**：
  1. 启动交互探针。
  2. 用鼠标把 "Trace Probe" 标签拖出主窗口，直到生成浮动窗（真实鼠标拖拽路径）。
  3. 点 `Dock` 按钮停回主窗口。
- **通过判据**：
  - 全程 `TraceViewModel` 实例不重建：过滤条件、滚动位置、列宽不重置；`BatchAppended` 订阅数恒为 **1**（订阅数只在 `--trace-identity` 探针中通过反射统计，交互探针与真实应用无此面板；人工路径以无重复订阅的可观察效果为准）。
  - 停回后主窗口视觉树中**恰好 1 个** `TraceView`，不存在重复实例。
  - 浮动窗生成/停回不抛异常、不出现空白面板。
- **当前状态**：核心断言（`ReferenceEquals` + 订阅数 1）**已自动验证**（B8/B9，程序化路径）；
  真实鼠标拖拽路径**仅人工**；真实应用路径因未接入**当前无法执行**。

### H2. Tab 之间切换 10 次，无重复实例、无 Dispatcher 堆积

- **载体**：R（真实应用，待接入）
- **步骤**：
  1. 在同一 Tab 组放入 Trace 与另一个视图。
  2. 在两个 Tab 之间点击切换 10 次；再用 `Ctrl+Tab` 快速切换 20 次。
  3. 切换后立即点击一个会响应的按钮（如 Connect/Disconnect 无关的只读按钮）。
- **通过判据**：
  - 每个视图在视觉树中**恰好 1 个实例**（用 Visual Studio 的 Live Visual Tree，或程序化 `FindVisualChildren` 计数；交互探针**没有**内建实例计数面板）。
  - 快速切换后界面立即响应，无可感知卡顿（按钮点击到反馈 < 200 ms）。
  - 任务管理器中 CPU/内存不随切换次数持续攀升；重复 10 次后无新增的排队 Dispatcher 操作（交互探针**没有** pending 计数；用 Visual Studio 诊断工具 / PerfView 观察 Dispatcher 队列，或人工确认无卡顿）。
  - 无异常、无重复订阅（订阅计数不随切换次数增长；探针只在 `--trace-identity` 的移动路径反射统计订阅者，不覆盖 Tab 切换）。
- **当前状态**：**仅人工，零自动化覆盖。** ADR §6 只列出移动路径中的重复订阅 / `Unloaded`·`Loaded` 幂等
  （对应本项"订阅计数不增长"，可参考 B9 的移动路径证据），**未覆盖**连续快速切换 Tab 或 Dispatcher
  队列增长；这两点没有 ADR 断言，也没有任何自动化证据。

### H3. 150% DPI 下移动窗口，无模糊、无尺寸跳变

- **载体**：P（单屏 150%，现在可执行）；D（混合 DPI，需双屏）
- **步骤**：
  1. Windows 设置 → 显示 → 缩放设为 150%（注销/重新登录确保生效）。
  2. 启动交互探针，确认窗口出现。
  3. 点 `Float`，用鼠标反复拖动浮动窗并拉伸其右下角。
  4. 点 `Dock` 停回。
- **通过判据**：
  - 文字与图标清晰，无模糊、无锯齿放大。
  - 浮动窗口 DPI scale = **1.50**：交互探针**不显示**该值；证据来自 `--selftest` 的 JSON 产物（`SelfTestRunner` 在浮动阶段记录 `FloatingDpiScale=1.50`），或用调试器读取 `VisualTreeHelper.GetDpi(浮动窗)`。
  - 拖动/拉伸时窗口尺寸连续变化，无突然跳变、无越界到不可见。
  - 停回后主窗口布局不塌陷、尺寸正常。
- **当前状态**：150% 单屏程序化路径**已自动验证**（B5）；真实鼠标拖动 = **仅人工**。
  **主程序 PerMonitorV2 manifest 已于 2026-11-30 补齐**（Task 5 遗留缺口），但真实应用在
  双屏/混合 DPI 下的行为**仍需人工验证**（H4），不在探针覆盖范围内。

### H4. 副屏拖出后断开副屏，窗口可唤回主屏

- **载体**：D（双屏环境）
- **步骤**：
  1. 双屏，至少主屏 150%、副屏不同缩放比；启动交互探针。
  2. 点 `Float`，把浮动窗拖到副屏。
  3. 在系统显示设置中禁用副屏，或直接拔掉副屏线缆。
  4. 通过任务栏/`Alt+Tab` 激活浮动窗，点 `Dock` 按钮。
  5. 重新连接副屏，观察窗口位置。
- **通过判据**：
  - 断开副屏后进程不崩溃、不无响应。
  - 浮动窗能出现在主屏可见区域内，或能通过 `Dock` 停回主窗口。
  - 重新连接副屏后窗口位置合理，不丢失内容与状态。
- **当前状态**：**未验证（双屏环境现已具备，仍待人工执行）。** 本机自 2026-11-30 起为双屏
  （主 150% / 副 100%），`--selftest` 的 `multi-monitor-drag` 因未执行人工步骤仍报 UNVERIFIED（B6）；
  `--mixed-dpi-drag` 已覆盖程序化的"浮动窗在副屏 → 主屏命中判定"（B16，8/8），
  但**不含**断开副屏、真实鼠标模态移动循环、运行时 DPI 切换，故不能替代本项。

### H4a. 副屏浮动窗拖回主窗时合并图标不显示（用户实测反馈）

- **载体**：P（交互探针，双屏环境，现已可执行）
- **现象（2026-11-30 用户报告）**：浮动窗在 100% 副屏时，拖回 150% 主窗"无合并图标"。
- **诊断结论**：**未复现为缺陷**。探针实测三次拖拽的 `WM_MOVING` / `WM_EXITSIZEMOVE` 序列完整，
  合并层（overlay）始终跟随**主窗口**移动（主窗被拖到副屏时 overlay 也在副屏，尺寸 ÷1.5 属正常缩放），
  最后一次松手命中 `DockingManagerDropTarget`。程序化诊断（B16）同样全绿。
- **解释**：合并图标只画在**目标窗口**上。浮动窗在副屏、主窗在主屏时，须把鼠标移到主窗上方图标才出现。
- **复验方式**：交互探针顶部有「保存日志」按钮；拖拽过程会记录 Win32 移动消息、库内部
  `host/overlay/dropTarget` 状态、鼠标物理坐标与主窗矩形，写入
  `bin/Release/net10.0-windows/drag-diagnostics.log`。

### H5. WebView2 编辑器移动后内容与光标保留

- **载体**：R（真实应用，待接入）；探针自动路径已覆盖等价行为
- **步骤（真实应用接入后）**：
  1. 打开 Script 视图，输入多行文本。
  2. 把光标放在文本中间某位置，并选中一段（如第 5 到第 9 个字符）。
  3. 把 Script 标签拖成浮动窗，在浮动窗内继续输入一个字符。
  4. 再拖回 Tab 组。
- **通过判据**：
  - 文本内容不丢失、不回退。
  - 光标/选区位置保持（移动前选中第 5–9 字符，移动后仍为 5–9）。
  - 页面未重新导航（探针 `--control-remount` 断言移动中 `NavigationCompleted=0`；真实应用可用 WebView2 的 `NavigationStarting` 事件或页面标记观察）；`CoreWebView2` 实例引用不变。
  - 页面内运行时标记（探针用例为 `marker-abc`）仍存在。
- **当前状态**：自动等价路径已验（B12，程序化 Float→DockAll；内容、选区、标记、`CoreWebView2` 全部保留）；
  真实鼠标拖拽与浮动窗内键盘输入 = **仅人工（待应用接入）**，按 C.2 需在真实应用里签字。

### H6. ScottPlot 图表移动后数据与缩放保留

- **载体**：R（真实应用，待接入）；探针自动路径已覆盖裸控件
- **步骤（真实应用接入后）**：
  1. 打开 TraceViewer 图表，加载数据。
  2. 用鼠标缩放到一个非默认范围（如 `X[2,3] × Y[-1,1]`）。
  3. 把图表标签拖成浮动窗，再拖回。
- **通过判据**：
  - 曲线数量、点数不变；轴范围保持用户缩放，不被 `AutoScale()` 重置。
  - 图表不白屏，数据像素正常绘制。
  - 控件与内部 `Plot` 对象引用不变（探针断言项）。
- **当前状态**：自动等价路径已验（B14/B15，裸 `WpfPlot` + 生产 `PopulatePlot`：引用、1/1/1、200/200/200、
  轴范围、PNG 哈希、彩色像素全部一致）；真实鼠标拖拽 = **仅人工（待应用接入与视图迁移）**，按 C.2 需在真实应用里签字。
  **完整 `TraceViewerView` 当前是顶级 `Window`**，未接入工作台。

### H7. 大帧量移动耗时 < 200 ms（真实应用加载大文件）

- **载体**：R（真实应用，待接入）
- **步骤（真实应用接入后）**：
  1. 打开一个大规模 ASC/BLF 日志（≥ 10 万帧，尽可能接近 100 万帧），等待加载完成。
  2. 记录本次实际生效的 `MaxRows` 配置与加载后的 live 行数：`TraceViewModel.Entries` 受 `MaxRows`
     截断（**默认 5 000，上限 50 000**，见总 spec §12.1），因此"百万帧"测试必须先写清实际行数上限。
  3. 准备一个可观察的计时方式（应用内诊断计时 / 外部 Stopwatch / 性能计数器）。
  4. 把 Trace 标签拖成浮动窗，再停回；记录移动过程中 UI 线程阻塞时长与文件读取次数。
- **通过判据**：
  - 单次移动不重读文件（文件 I/O 次数 **0**），不触发数据层重建。
  - UI 线程阻塞 **< 200 ms**（总 spec §12.1）。
  - 移动后数据、过滤、滚动位置不重置。
  - 记录本次 `MaxRows` 配置与 live 行数；只有在写明上限（默认 5 000 / 上限 50 000）与实际行数后，
    才能判定"大帧量"是否通过——不得把被截断到 5 000 行的结果声称为"百万帧通过"。
- **当前状态**：**仅人工，当前无法执行**（应用未接入；`TraceViewModel.Entries` 受 `MaxRows` 截断，进程内也无法构造百万行）。
  - 支撑证据（**不构成通过**）：Task 7 进程内 `Detach+Reattach = 0.831 ms`，但它跑的是
    `InMemoryWorkspaceDockHost`（字典标记），Task 7 报告自己承认这条耗时断言"几乎是空转"；
    Task 6 探针的 `floatSettleMs 363–366` / `dockSettleMs 49–59` 是**宿主稳定耗时**，不是 UI 线程阻塞，
    不能拿来判定 < 200 ms。

### H8. 保存到只读目录时返回错误且原文件不变

- **载体**：R / 独立小工具（字面只读目录）；探针自动用例已覆盖结构化失败路径
- **步骤**：
  1. 把工作区布局文件的目标目录设为只读（右键属性→只读；或在 NTFS 上给当前用户拒绝"写入"权限）。
  2. 在应用中修改布局并保存。
  3. 观察界面提示。
  4. 恢复目录权限，检查原文件内容与保存前一致、可正常加载；检查目录内无残留 `.tmp`。
- **通过判据**：
  - 界面显示**明确错误**（含失败原因），不得显示"已保存"。
  - 原文件字节内容不变（不得被删除/截断/替换）。
  - 无残留临时文件；未保存标记保持。
- **当前状态**：**已自动验证（结构化失败路径）**（A8：`Save` 返回 `Ok=false` + 错误串、原目标保留、tmp 清理）。
  **限定**：自动用例用"目标路径是目录"模拟确定性失败，**不是字面只读目录**；字面只读目录 = **仅人工**。

### H9. 未知视图类型往返无损

- **载体**：独立验证（可直接用 JSON 文件）；自动用例已覆盖核心断言
- **步骤**：
  1. 准备一个包含未知节点的工作区 JSON，例如
     `{"root":{"kind":"future-node","payload":{"x":1}},"floating":[]}`。
  2. 用当前版本加载并保存（若应用尚未接入加载 UI，可调用 `DockModel.Deserialize` → `Serialize` 做等价验证）。
  3. 用文本编辑器对比保存前后的 JSON。
- **通过判据**：
  - 未知 `kind` 与 `payload` 原样保留（`"future-node"`、`"x":1` 不丢失、不被改名）。
  - 不抛异常、不静默丢弃未知字段。
  - 已知节点结构不变。
- **当前状态**：**已自动验证**（A4，`DockModelTests`）。人工只需扫一眼往返结果，不需要重新推导规则。

---

## C. "切片通过"的定义

### C.1 自动项必须绿（缺一即不通过）

在当前 HEAD 执行以下定向命令，**全部通过**才算自动部分绿：

```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ShellEntryExtractorTests"          # 11
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EntryBaselineReconciliationTests"  # 4
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DockModelTests"                     # 19
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceHostReferenceIdentityTests" # 3
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AvalonDockIsolationTests"          # 2
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceMoveBenchmarkTests"            # 1
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceFileStoreTests"            # 5
```

```bash
dotnet build spike/DockingProbe/DockingProbe.csproj -c Release   # 0 error / 0 warning
DockingProbe.exe --selftest        --out <json>   # 8 PASS + 1 UNVERIFIED；退出码 1 属预期
DockingProbe.exe --trace-identity  --out <json>   # 8/8 PASS；退出码 0
DockingProbe.exe --control-remount --out <json>   # 4/4 PASS；退出码 0
```

- `--selftest` 的 **UNVERIFIED 只允许是 `multi-monitor-drag`**。任何 PASS 变 FAIL、或退出码 2，自动部分即失败。
- 单测 **45/45**（引用各 Task 报告结论，非 HEAD 重跑），探针 **20/21 PASS + 1 UNVERIFIED**。

### C.2 人工项必须签字，自动项按证据

按实施计划 Task 9 与简报第 2 步："**自动项绿 + 人工项签字**"才算切片完整通过。两类项的判定不同：

- **自动项（简报标"自动"的第 1 / 8 / 9 项）**：以自动证据为准，**不需要**人工签字。判定 = 指向对应的
  命名测试类或探针产物（例如 H1 核心身份 → `WorkspaceHostReferenceIdentityTests` + `--trace-identity`；
  H8 结构化失败 → `WorkspaceFileStoreTests`；H9 往返 → `DockModelTests`）。证据必须是在当前 HEAD 可复现的 GREEN。
- **人工项（第 2 / 3 / 4 / 5 / 6 / 7 项）**：必须签字。判定 = 执行人按 B 节步骤操作，判据全部满足，
  在该项后记录"通过 + 日期 + 环境（单/双屏、缩放假定、显示器型号）"。只写"看起来正常"不算签字，
  必须写出可观察现象（例如"订阅计数 1/1/1""轴范围保持 X[2,3]×Y[-1,1]""原文件 SHA-256 不变"）。

> **同一项内的双路径**：H1 / H5 / H6 / H7 / H8 同时含"自动已验的断言"和"真实鼠标 / 真实应用 / 字面只读"
> 的人工子路径。自动断言按自动项规则以证据为准；但真实路径子项仍须人工签字，**不能**用自动等价路径的绿替代。

**当前实际签字状态：人工项 0/6、真实路径子项 0/5；自动项（第 1 / 8 / 9 项）证据已绿（见 A / D）。** 其中：
- 现在可在交互探针执行、可签字：H3（150% 单屏）。H1 的**探针拖拽路径**只能签"库拖拽机制"——交互探针承载的是
  `ProbeView` / `ProbeViewModel`（`ProbeWindow.cs:28-35`），**不是** `TraceView` / `TraceViewModel`；
  H1 的"TraceViewModel 身份不变"判据只有 B8/B9 的程序化运行覆盖真实 `TraceView`，**不能**用探针拖拽签。
- 需双屏环境：H4、H4a、H3 的混合 DPI 部分。**该环境自 2026-11-30 起已具备**（主 150% / 副 100%），
  这些项从"环境阻塞"变为"待人工执行"。
- 需真实应用接入后才能执行：H1（真实 Trace 鼠标拖拽）、H2、H5、H6、H7、H8（字面只读）。
- H9 可直接按 JSON 往返执行，但核心断言已自动覆盖，人工只需扫一眼结果。

### C.3 任一失败的处理路径

1. **自动项失败**：停止，不进入领域迁移；先定位是产品缺陷还是测试缺陷。修复后重跑对应定向项，**不得**用放宽断言掩盖。
2. **多显示器（H4 / B6）失败**：不通过，先修订总 spec §4.2 的停靠技术路线（ADR §8.2 回退到自研简化停靠器），或锁定 AvalonDock 版本并重新验证。
3. **真实鼠标拖拽（H1/H2/H5/H6）失败**：视为停靠方案不满足，阻断迁移；记录失败步骤与复现条件，按 ADR §8 回退。
4. **大帧量（H7）超过 200 ms**：记录实测值；若数据层被触碰（文件重读、集合重建），按缺陷处理；若只是宿主开销，评估是否放宽门槛并**显式修订**总 spec §12.1，不得静默接受。
5. **字面只读目录（H8）失败**：检查 `WorkspaceFileStore` 是否吞掉 `UnauthorizedAccessException`；必须有结构化错误且原文件不变。
6. 任何失败都不得把 `--selftest` 的 `partial` 或未验证项重新标成 `pass`。

---

## D. 当前 HEAD 的证据与复现

在 `b37bb0c3` 上已各跑一次（2026-11-30）：

| 命令 | 结果 |
|---|---|
| `dotnet build spike/DockingProbe/DockingProbe.csproj -c Release -t:Rebuild` | 0 error / 0 warning（35 s） |
| `DockingProbe.exe --selftest --out .../head-b37bb0c3-selftest.json` | `verdict=partial`，9 checks：8 PASS + 1 UNVERIFIED，exit 1 |
| `DockingProbe.exe --trace-identity --out .../head-b37bb0c3-trace-identity.json` | `verdict=pass`，8/8，exit 0 |
| `DockingProbe.exe --control-remount --out .../head-b37bb0c3-control-remount.json` | `verdict=pass`，4/4，exit 0 |

报告 JSON 位于 `spike/DockingProbe/artifacts/`（gitignore，不提交）。
定向单测结果引用 Task 1/2/4/5/7/8 报告，本次未重跑（按任务约束）。

---

## E. 不在本切片"交付 / 自动化"范围，但仍属验收必需项

以下各项**本切片不交付、也不自动化**，但它们**仍是切片通过所必需的验收项**（按 C.2 人工签字，
不得据此从验收范围移除）：

- 真实应用工作台的停靠接入——第 1 批已接入主区域与右栏；H1（真实 Trace）/ H2 / H5 / H6 / H7 / H8（字面只读）的真实路径现在可执行（人工验收仍须按 C.2 签字）。
- 完整 `TraceViewerView`（顶级 `Window`）接入工作台——它阻塞 H6 的完整窗口路径。
- 真实鼠标拖拽路径（H1 / H5 / H6）——本切片全部为程序化 Float→DockAll，真实拖拽仍须人工。
- 多显示器 / 混合 DPI / 运行时修改缩放（H4、H4a、H3 混合 DPI 部分）——环境已具备（双屏 150%/100%），
  程序化路径已由 `--mixed-dpi-drag` 覆盖（B16），但真实鼠标拖拽与断屏唤回仍须人工。
- 百万帧真实应用性能（H7）。

**以下才是本切片明确不覆盖、也不属于当前验收必需项的范围：**

- 真实鼠标拖拽的 **UI Automation 自动化**（本切片全部为程序化路径 + 人工；人工路径本身仍须执行）。
- 布局序列化/恢复到 AvalonDock 的实际 XML 格式（本切片只验证了纯内存 `DockModel` + `WorkspaceFileStore`）。
- x86 publish / single-file 产物。
- WebView2 渲染进程崩溃模态（不触发 `NavigationCompleted` 的失败）。
