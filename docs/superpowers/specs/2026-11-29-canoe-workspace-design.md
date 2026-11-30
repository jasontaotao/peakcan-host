# peakcan-host CANoe 式工作台重构 — 总体设计

> 状态：四路独立评审 + 实施就绪度审查后修订，设计待用户评审（2026-11-29）
>
> 冻结评审基线 SHA-256：`89e627166d0c758a46f85c73099c7220e80c51616ce21987b754b5c1f44136ee`（首轮评审前的冻结版本）；下文为吸收评审发现后的新版本，本轮补充来源作用域、Trace 多实例状态归属和保存失败语义。
>
> 本文是总 spec，约束工作台外壳、现有视图接入、共享上下文、全局测量和布局持久化。页面内部重构由七份领域子 spec 承担，不在本文顺手展开。
>
> 参考原型：`docs/canoe-ui-prototype.html`。原型只表达布局与操作方向，不作为实现或验收证据。

## 1. 已确认的决策

1. 保留 CANoe 用户熟悉的“全局测量控制 + 多视图同屏 + 可停靠布局”，不采用功能树或单任务流。
2. 工作区视图支持添加、关闭、拖动停靠、叠成 Tab、转为浮动窗口，并保存组合；不只是交换四个固定面板的位置。
3. Trace 统一显示在线实时帧和离线日志帧，切换数据源而不是学习第二套表格操作。
4. AI 是按需打开的可停靠分析视图，复用现有 TraceViewer 对话，不新建第二套聊天系统。
5. 采用渐进接入：新增工作台外壳与接入层，尽量保留领域 ViewModel、服务和安全状态机。
6. 总 spec 之外拆分七份领域子 spec：Trace/Replay、Send/Bench、TraceViewer/NM/AI、UDS、XCP、HIL/Script、DBC/Stats/Record。
7. 布局保存视图组合、视图状态、共享上下文和资源文件引用；不复制日志、TraceViewer 会话或标定参数内容。
8. 全局 Start/Stop 统一测量，但写操作受控。全局 Start 不启动刷写、HIL、批量发送、Bench、脚本或回放。

## 2. 现状与约束

### 2.1 当前外壳

- `AppShell.xaml` 当前由菜单、工具栏、底部状态栏、可展开 Record 面板、主 TabControl 和右侧 TabControl 组成。
- `AppShellViewModel.cs` 当前主 Tab 为 Trace、DBC、Replay、Script、XCP，右侧 Tab 为 Send、Signal、Stats。
- `ViewSwitchFlow.cs` 当前以固定 Tab 下标和非模态 WindowHost 管理 UDS、HIL、Bench、TraceViewer、ECU Script Editor、MultiFrame 等入口。
- `AppShell.xaml.cs` 当前布局只保存右栏宽度、主/右 Tab 选择、可见主 Tab 和表格密度。
- 现有 UDS 会话、安全等级、TesterPresent、刷写状态已经在主状态栏常驻，迁移后不得丢失。

### 2.2 必须保留的领域行为

- UDS 在线/离线具有不同控件与写边界；刷写具有独立寻址、配置锁、进度、停止与报告。
- XCP 具有 A2L 对象选择、DAQ/轮询、MDF 记录、触发记录、标定写回、MF4 回放、MAP 和参数集 diff。
- TraceViewer 已有多源、主时钟、监视列表、采样表、绿/蓝锚点、X 轴同步、NM 和 AI Handoff。
- TraceViewer 图表已有独立设计：`2026-09-04-trace-viewer-canoe-graph-parity-design.md`。本设计复用其交互，不重写图表内部。
- Bench 卡片具有添加/删除/排序、发送武装、组级停发、全部停发、mux、读回与布局保存；还包括可编辑 Gauge/Bar 的安全锁回、叠加信号、形态/配色和趋势显示。图形锁在失活、Unloaded、Esc、禁用等路径锁回是既有安全行为，不能被“移动不重置状态”覆盖。
- Signal 当前同时包含信号搜索/表格、绘图选择、曲线导出、OxyPlot 曲线和 min/max/avg/n 统计；Graphics/Data 是它的视图拆分，不是新增数据来源。
- J1939 有三类现有入口：Send 的多帧/周期发送，在线 Trace 的 PGN 高亮与 TP 会话事件，TraceViewer 的重组/采样 TP 注解与定位；三者分别归各自领域，不合并成一个孤立面板。
- Script、ECU JSON、HIL、MultiFrame 具有编辑器或长任务执行语义，不能压缩成只显示几个按钮的小面板。
- Connection、SecOC、DBC/A2L 对象选择、NM 补全、Trace→Environment 继续使用模态设置或向导。
- AI Provider/Key 当前是 ChatPanel 内嵌设置，不是模态窗口；本总 spec 不把模态化伪装成现状，是否调整由 TraceViewer/NM/AI 子 spec 评审。现有对话导出、清空、多 Key 管理、Provider/Model/API Base 和“静默”开关均须保留。

### 2.3 技术约束

- 目标仍是现有 WPF 桌面应用，不引入第二套 Web 应用。
- WebView2、ScottPlot、STA、DPI、多显示器和浮动窗口必须在停靠技术验证中实测。
- 视图移动不得触发大日志重读、A2L 重载、DBC 重载、XCP 重连或 UDS 会话重建。
- 所有现有离线只读和写操作守卫必须同时存在于命令/服务层，不能只靠按钮状态。
- 当前 CAN 接收随通道 Connect 启动，Trace 的 `IsPaused` 只是显示暂停；不能把全局 Stop 映射到 `IsPaused` 或 Disconnect。必须新增独立于连接的采集控制面，并用服务层读数证明接收和记录确已停止。
- 当前 Send 等底层服务没有全局“离线”概念。必须新增来源/模式感知的写入上下文，并在 Send、SequenceSend、周期发送、Replay、UDS、XCP、Bench、Script/HIL 等写入入口执行守卫；这是新增架构能力，不假定现状已经具备。

## 3. 目标与非目标

### 3.1 总 spec 目标

- 建立统一、可持久化的视图目录与停靠工作区。
- 建立来源明确、不会串日志的共享选中与时间上下文。
- 建立统一测量控制和受控任务停止语义。
- 建立完整功能映射，保证现有入口零遗失。
- 规定领域子 spec 的接口、验收和迁移边界。

### 3.2 非目标

- 不修改 CAN、ISO-TP、UDS、XCP、J1939、SecOC 等协议实现。
- 不在总 spec 内重排每个领域页面的全部控件。
- 不把 `.tmtrace`、参数集、Bench 卡片布局、日志内容合并进工作区文件。
- 不扩展脚本 API，不新增 AI 自动发送、AI 写总线或新的 AI Provider。
- 不处理移动端、远程台架或多人协同。
- 不用 HTML 原型通过浏览器测试替代真实 WPF 验收。

## 4. 总体架构

新增以下逻辑单元；名称是设计名，实施时可按项目命名规范调整，但职责不得合并成新的 AppShell 上帝类。

### 4.1 Workspace View Registry

视图目录是唯一入口来源，负责：

- 稳定 `viewTypeId`、标题、类别、默认布局、图标和工厂。
- 在线、离线、只读、写操作等能力声明。
- 单实例或多实例规则。
- 默认浮动或默认停靠。
- 关闭策略和所需资源类型。
- 生成“窗口”菜单、布局模板和唤回命令。

导航不得再依赖固定 Tab 下标。现有快捷键通过稳定视图 ID 解析目标。

### 4.2 Workspace Dock Controller

负责：

- 添加、唤回、关闭视图。
- 边缘停靠、Tab 组合、浮动、调整尺寸和激活。
- 维护布局树，不拥有领域数据。
- 浮动视图使用新的轻量外壳 Window；现有 WindowHost 只复用 Owner、几何恢复、唤回和屏幕边界钳制，不原样担任新视图实例所有者。
- 在移动视图时保持同一 View/ViewModel 实例，避免重载业务状态。

现有 UDS、TraceViewer、HIL、Bench 等领域内容先从 `Window` 拆成稳定的 `UserControl + ViewModel`；WorkspacePane 与浮动 Window 只是可替换外壳。必须区分 Move/Detach 与 UserClose/AppExit，移动不得触发领域 `Closed`。生命周期缓存键从单值 `WindowKey` 升级为 `viewInstanceId`，只有真实用户关闭才执行领域关闭动作。

### 4.3 Workspace Context

负责：

- 通道、选中证据和共享时间光标的**传播与订阅**；它不拥有数据来源本身。
- 联动组及每个视图的跟随选项。
- 活动 `viewInstanceId` 及视图能力，供快捷键按稳定 ID 和能力分派，不再用 Tab 下标判断活动页面。
- 向 AI Handoff 提供不可变证据快照。

**作用域必须分开**：连接和测量是全局状态；每个视图的数据来源（实时/回放/离线只读）和证据是视图或会话状态。Workspace Context 只广播"谁选中了什么"，不得做成全局 `DataSource` 单值。写守卫按调用上下文（哪个视图、哪个来源、什么动作）判定，不使用"应用当前处于离线模式"的全局开关。

它不替代 TraceViewer 的绿/蓝锚点，也不替代各领域自己的过滤和详情状态。

### 4.4 Global Measurement Coordinator

负责：

- 聚合连接、测量、记录、回放和受控任务状态。
- 执行全局 Start/Stop。
- 向顶部工具栏和状态栏提供统一状态。

它不接管 UDS 刷写状态机、HIL 状态机或 XCP 调度内部实现；优先调用现有公开控制面，缺失的采集控制、试运行停止或写入上下文通过明确适配器补齐，不得用显示暂停、断开连接或状态栏文本冒充真实控制。

### 4.5 Workspace Layout Store

负责：

- 工作区文件的版本化读取、校验、保存和原子恢复。
- 资源引用与指纹校验。
- 旧 `layout.json`、`window-state.json` 的一次性导入与停写协调。
- 打开指定工作区时协调 Trace/Replay 自动会话恢复，禁止旧 AutoSaver 再次覆盖已恢复资源。
- 保存失败时返回结构化结果、保留 dirty 和当前内存布局，并保留磁盘原文件。

## 5. 视图模型与生命周期

### 5.1 标识

每个打开视图具有：

- `viewTypeId`：稳定类型 ID，例如 `trace`、`uds.online`、`xcp.realtime`。
- `viewInstanceId`：本次工作区内的实例 ID；单例视图使用固定值，多实例视图唯一生成。
- `resourceRefs`：本视图使用的资源引用。
- `linkGroupId`：所属联动组，可不加入任何组。

Trace 允许多实例，以便同时保留完整报文和诊断过滤视图。其他视图默认单实例，确有需求时在领域子 spec 明确开放多实例。

**多实例的状态归属**（Trace 是首个必须拆清的视图）：

- **共享采集会话**：CAN 接收、记录、资源加载属于应用级单例，不随 Trace 实例复制。
- **每实例 ViewModel**：数据来源选择、过滤、选中证据、滚动/跟随状态、联动组归属必须各实例独立；不得共用一个 `TraceViewModel` 再靠切换过滤伪装多实例。
- **每实例 View 状态**：滚动位置、自动跟随、表格列宽等属于视图实例，移动/重新停靠时随 `viewInstanceId` 保留。

子 spec 必须逐项声明这三层的归属，并给出"两个 Trace 实例关闭其一，另一个过滤/滚动不受影响"的验收。

### 5.2 添加与唤回

- “窗口”菜单真正打开或唤回视图，不再只切换布局预设。
- 单例视图已打开时只激活，不重复创建。
- 布局预设只提供初始视图组合，用户修改后保存为当前工作区或命名布局。
- 视图创建失败时，在原位置显示错误与重试入口，其余视图不受影响。

### 5.3 移动与 Tab

- 拖到停靠区边缘改变位置。
- 拖到视图标题或 Tab 区叠成 Tab。
- 拖出工作区成为浮动窗口；浮动窗口可以重新停回。
- 移动只改变承载关系，不改变 `viewInstanceId`；移动前后领域 ViewModel 和内容 View 均须满足 `ReferenceEquals`，不得借重新执行工厂来伪装保留。
- Bench 可编辑图形在 Detach/Unloaded/失活时按既有规则锁回，这是允许且必须验证的安全副作用；卡片值、配置和其他业务状态不得因此丢失。

### 5.4 关闭

“仅隐藏”和“从工作区移除”是两个命令，不能共用现有 Window.Close 副作用。视图目录声明的是可组合动作，而不是四选一标签：

- **Hide**：仅从布局树隐藏，保留后台数据和任务，可重新唤回；Trace 默认使用此语义。
- **Deactivate**：停止视图刷新，但保留可恢复状态。
- **DomainStop**：执行领域既有规则，例如 Bench 真实关闭时停发并清武装。
- **Confirm**：存在刷写、未保存脚本、运行任务时先走确认和安全停止流程。

UDS 的真实关闭动作必须逐项保留：保留可复用 UDS ViewModel，同时停止 TesterPresent、确认并安全停止刷写、取消在途 DTC 但保留已显示结果、取消离线分析并丢弃当前报告、停止通信参数轮询。保留 ViewModel 不等于承诺 ECU 仍停留在原会话；不得把 UDS 标成单纯 Hide。如产品需要保留离线报告，应另设“隐藏视图”动作，不能复用 Close。

MultiFrame 保持当前“关窗后后台序列继续运行”的语义，顶部必须显示任务仍在运行；全局 Stop 必须能停止它。是否在关闭时增加停止选项属于 Send/Bench 子 spec 的独立行为变更，不在本总 spec 夹带。

关闭最后一个视图只显示空工作区和“窗口”入口，不退出应用、不断开硬件。重置布局默认只改变承载树并保留实例；模板中不存在但当前打开的视图只能保留或 Hide，不得批量走 Close。

## 6. 全局测量与写操作边界

### 6.1 状态分离

以下状态分别建模，不用一个布尔值混在一起：

- **全局状态**：硬件连接（未连接、连接中、部分连接、已连接、错误）、测量（停止、启动中、运行、停止中、故障）、受控任务（裸帧/DBC/J1939 周期发送、MultiFrame、Bench、脚本、HIL 正式运行与试运行、UDS TesterPresent、刷写、标定写回等各自状态）。
- **视图/会话状态**：每个视图的数据来源（实时、回放、离线只读）、证据引用、过滤和只读标志。

数据来源**不是**全局单值：同一时刻可以有一个 Trace 查看离线日志、另一个 Trace 跟随实时会话，Send 和用户显式启动的 Replay 仍可写总线。写守卫按调用上下文判定，不使用"应用处于离线只读模式"的全局开关。

### 6.2 Start

全局 Start 只启动当前配置允许的 CAN/XCP 采集和已武装记录。

“记录武装”是新增的显式 opt-in：输出配置有效且用户明确武装后才允许随 Start 开录；工作区可保存输出配置，但武装状态不跨应用重启恢复。XCP 启动顺序为先采集、后记录，停止顺序相反。XCP 采集启动包含既有 CONNECT/DAQ 配置等协议下发，属于本条款明确允许的测量准备，不得误写成“Start 零总线写入”。

全局 Start 不得自动启动：

- UDS 刷写或其他诊断写请求。
- HIL、Script、MultiFrame、周期发送或 Bench。
- CAN 回放写总线。
- XCP 参数集下发。

全局 Start 只在没有任何可用连接或采集配置时禁用，并显示”当前无在线采集源”。某个视图处于离线只读数据源时，只限制该视图的写操作，不禁用全局 Start。

### 6.3 Stop

全局 Stop：

- 通过新增采集控制面停止 CAN/XCP 接收与记录，服务层断言记录文件不再增长；不得使用显示暂停或 Disconnect 代替。
- 停止 Replay、裸帧/DBC/J1939 周期发送、MultiFrame、Bench、脚本、HIL 正式运行与试运行，使用各领域安全停止入口。
- 停止 TesterPresent，并提示 ECU 可能退出非默认会话；停止后不得继续把旧会话/安全状态显示为当前真值。
- 禁止新的写请求；已经在途的单次写入按领域规则完成或安全中止，并显示结果。
- 刷写不被简单强制取消；提示用户并调用现有安全停止流程。
- 全局 Stop 对 Replay 使用 Pause 以保留游标；用户在 Replay 内显式点击 Stop 时仍保留现有归零语义。
- 保留当前数据、选中位置、过滤和布局。

全局 Stop 采用两阶段：先生成停止计划并列出需确认的任务，再执行。用户在确认框取消时，计划中的任何任务都不得提前停止；重复 Stop 幂等。执行中若部分失败，不得回滚成“全部仍在运行”的假象，应显示各项真实成功/失败状态。记录状态读取使用服务真值（例如 `IsRecordingNow`），不得读取轮询缓存或状态栏文本。

### 6.4 顶部显示

顶部始终能区分：

- 正在采集/记录，还是正在查看历史位置。
- 实时、回放还是离线只读。
- 当前有哪些受控任务仍在运行。
- 刷写、TesterPresent、安全等级和 SecOC 异常。

## 7. 共享上下文与数据流

### 7.1 证据引用

跨窗口传递的不是一个裸时间或 CAN ID，而是来源明确的证据引用：

- `sourceId`：实时会话或具体文件的稳定标识。
- `sourceFingerprint`：文件内容指纹；实时会话使用会话标识。
- `channelId`：实际通道。
- `timestamp`：源时间轴上的位置。
- 可选 `frameRef`、`transactionRef`、`signalRef`、`xcpObjectRef`、`nmEventRef`。

多源 TraceViewer 必须同时携带主源/比较源身份，相同时间戳不能跨源自动当成同一证据。

源卸载、替换或外部删除后，相关证据引用进入 `unresolved`：共享选中停止跟随，视图显示缺失原因，AI 快照保留原证据说明但链接不可用时明确提示。禁止自动切换 TraceViewer 主源；原始引用保留到用户重新定位或明确移除，后续保存不得静默删除未解析引用。

### 7.2 联动组

每个视图可选择：

- 跟随选中证据。
- 跟随时间光标。
- 跟随可视时间范围。
- 跟随过滤集合。

默认共享选中证据和时间光标；过滤与时间缩放不强制覆盖全部视图。用户可建立独立 Trace 实例并加入不同联动组。

### 7.3 在线/离线 Trace

**本阶段保留两个 surface（2026-11-29 决策 A3）**：

- **Trace**：只承载实时帧，由 `TraceService` 扇出到最多 4 个实例。
- **TraceViewer**：只承载离线 ASC/BLF，多源、图表、J1939 离线重组沿用现有 `TraceSessionRegistry`。

原因：现状 `TraceViewModel` 没有数据来源概念，而离线多源加载与图表已在 `TraceViewerViewModel` 落地。把实时接进 registry（统一为一个 surface）会重写数据层，超出本阶段「渐进接入」范围。统一数据源切换列为后续里程碑，需单独立项并修订本节。

- 两个 surface 的表格操作（过滤、高亮、右键、导出、定位）尽量保持一致，但**不承诺共用实现**。
- 顶部必须明确当前是实时还是离线，以及具体来源。
- TraceViewer 的离线分析数据源是纯只读；命令/服务层按该视图和该数据来源拒绝发送、标定写入和其他副作用，不使用“打开过文件就全局禁写”的总开关。
- Replay 是独立的受控写总线任务，连接状态下用户显式启动仍允许写；Replay 发送路径不得被当作 Trace 离线展示数据源，回放帧也不得未经证据标记混入实时 Trace。
- UDS 日志分析继续负责 ISO-TP 重组和事务解释；Trace 只显示原始帧，双方通过证据引用定位。

### 7.4 历史查看

选择历史帧只停止该视图的自动跟随，不停止后台采集或记录。顶部显示类似“记录中｜查看 12.480 s 历史位置”，并提供“回到实时”。

### 7.5 UDS 关联状态

UDS 视图必须区分：

- 当前帧属于某个诊断事务。
- 当前帧不是诊断帧。
- 当前来源中看到了请求但未看到响应。
- 当前来源无法完成重组或存在不可判定项。

选择普通 CAN 帧时不得继续显示旧事务并暗示已经关联。最近事务可作为独立历史保留，但必须与当前选中状态分开。

### 7.6 TraceViewer 锚点

共享时间光标只用于跨窗口定位。现有绿/蓝锚点继续用于双时刻比较，X 轴同步和 Fit 继续沿用既有 Graph spec。

### 7.7 AI Handoff

- AI 视图可停入任何布局，默认收起。
- Trace、NM、UDS、XCP 的“在 AI 中分析”复用同一个现有对话服务。
- 当前 Handoff 固定打开 TraceViewer Window，payload 只有提示与选中事务摘要；本设计明确要求把目标改为可停靠 AI 视图，并扩展 payload 为以下来源完整的证据快照，不能只做窗口换皮。
- 每次 Handoff 创建不可变证据快照，包含来源、指纹、通道、时间范围、选中对象及 DBC/ODX/A2L 引用。
- 后续选择其他帧不修改已有讨论上下文；添加新证据必须明确操作。
- 未发送草稿继续执行现有确认；Handoff 与 NM 解读路径只预填、不自动发送。现有建议按钮点击后直接发送的行为不属于 Handoff，不在本设计内改变。
- AI 回答中的证据链接通过 `sourceId + evidenceRef` 定位原视图，不打开第二份无来源文本报告。
- AI Provider/Key 保留现有内嵌设置及多 Key 管理，是否改模态由领域子 spec 决定；凭据不进入布局文件。“静默”AutoConfirm 保持现有行为，不得被 Handoff 规则误伤。

## 8. 布局与资源持久化

### 8.1 工作区文件

新增版本化 `.pcworkspace.json` 工作区文件，逻辑内容包括：

- 格式版本和布局名称。
- 打开的视图类型与实例 ID。
- 停靠树、Tab 顺序、激活项、浮动窗口位置与尺寸。
- 联动组和各视图跟随选项。
- 各视图需要恢复的状态。
- 共享选中证据与时间光标。
- 资源文件引用、路径和指纹。

TraceViewer/Replay 只保存 `.tmtrace` 等会话引用和纯展示状态，会话内容仍由各自 bundle 恢复，不在 workspace `state` 中复制。共享证据必须在会话恢复完成后重绑定，无法解析则进入 `unresolved`。

示例只表达结构，不要求实施时照搬字段拼写：

```json
{
  "schemaVersion": 1,
  "name": "诊断复核",
  "views": [
    { "type": "trace", "instance": "diagnostic", "state": {} },
    { "type": "uds.logAnalysis", "instance": "default", "state": {} },
    { "type": "ai", "instance": "default", "state": {} }
  ],
  "dockTree": {},
  "linkGroups": [],
  "resources": [
    { "id": "source-log", "kind": "blf", "path": "logs/field.blf", "fingerprint": "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" }
  ]
}
```

### 8.2 资源职责

- `.tmtrace` 继续拥有 TraceViewer 会话内容。
- 标定参数集继续拥有参数值与 A2L 指纹。
- Bench 继续拥有自己的卡片布局。
- DBC、ODX、A2L、ASC/BLF/MF4 继续是独立资源。
- 工作区文件只保存引用与恢复所需状态，不复制上述内容，不保存凭据。

### 8.3 恢复

- 先解析、校验并构造完整恢复计划，再修改当前工作区。
- 文件缺失、路径变化或指纹不匹配时明确列出，允许重新定位、继续使用新文件或跳过该资源。
- 用户选择前不得把旧资源静默替换为新版本，也不得用空白视图冒充恢复成功。
- 恢复计划必须建立“资源—视图—证据”依赖图，列出跳过资源影响的所有视图、主源和共享证据；禁止自动换主源。
- 未知视图类型在原尺寸和位置显示灰化占位，标题包含原始 `typeId`；保留原始 JSON 子树和未知字段，保证旧版本打开并保存后，新版本仍可无损读回。
- 相对路径统一相对于 workspace 文件目录，不按进程 CWD；Save As 时重写相对基准。路径以平台完整路径规范化比较，指纹使用 SHA-256，在恢复前对实际打开内容计算；读取失败按缺失处理，不登记空指纹。
- 保存采用临时文件加原子替换；保存 API 返回结构化成功/失败，只有替换成功才清 dirty。失败保留原文件、当前内存布局和临时文件诊断信息，退出确认不得只依赖日志。**不得直接复用现有 `LayoutStateStore`/`WindowStateStore` 的保存路径**——两者当前在失败时吞掉异常并删除临时文件（各自 `Persist` 方法），新 Store 必须把失败结果向上返回。

### 8.4 重置与旧布局

- “重置当前布局”只恢复当前预设初始组合，需确认。
- “恢复出厂布局”只恢复应用默认组合，需确认。
- 两者均不删除日志、会话、参数集或 Bench 卡片。
- 旧 `layout.json` 与 `window-state.json` 各导入一次：workspace 接管后旧 Store 停止写入，旧文件只读保留；导入完成标记随用户配置持久化。导入失败保留旧文件并提示，不反复覆盖用户工作区。导入后崩溃但尚未写入完成标记时，可从旧文件重建；已有有效 workspace 时以 workspace 为准。
- 普通启动且用户未指定工作区时，保留现有 Trace/Replay AutoSaver 提示；打开指定工作区时抑制这两条旧自动应用，由唯一恢复协调器先恢复 bundle，再重绑定共享证据，避免双写和双提示。

## 9. 现有功能映射

### 9.1 全局与模态

| 现有能力 | 新位置 |
|---|---|
| 多通道连接、波特率、CAN FD | 顶部连接状态 + Connection 模态设置 |
| 全局 SecOC 密钥/PDU 与状态 | 顶部状态 + SecOC 模态设置；Trace 保留徽标；HIL 每次运行的 SecOcConfigPath 是独立套件配置，不与全局设置合并 |
| CAN Record | 可停靠小面板，可全局启停；保留 Trace→Environment |
| DBC/ODX/A2L | 各资源所属视图加载，工作区保存引用 |
| UDS 会话/安全/TesterPresent/刷写状态 | 底部全局状态，不随视图隐藏丢失；真实关闭或全局 Stop 后按实际动作更新 |
| AI Provider/Key | 保留 ChatPanel 内嵌设置；是否模态化由领域子 spec 决定 |
| Signal → Graphics/Data | Graphics 承载曲线、绘图选择、导出和统计图；Data 承载搜索、原始/物理值、值表、单位及数值统计；共享现有 SignalViewModel，不新建解码链 |
| AppShell 文件/会话/MRU、显示偏好、全部快捷键 | 文件菜单与工作区命令统一接管；主 Tab 可见性和紧凑表格进入新视图/布局偏好；页面快捷键按活动视图 ID 与能力分派 |
| DBC/A2L 对象选择、NM 补全、过滤构建器 | 保留模态或 Popup，不改成全局常驻栏 |

### 9.2 布局预设

| 预设 | 初始视图组合 | 说明 |
|---|---|---|
| 台架分析 | Trace、Graphics、Data、UDS/XCP Tab 组 | 默认联动演示与日常观察起点 |
| 总线发送 | Trace、DBC、Send、Stats/Record | MultiFrame 默认浮动打开 |
| 离线复核 | TraceViewer、Watch/Sample（含 J1939 重组/TP 注解）、NM、AI | Replay 写总线控制与纯离线分析明确分开 |
| 诊断 | UDS Online、Trace、UDS Log Analysis、AI | 在线写与离线只读明确分态 |
| 标定 | XCP Realtime、Graphics、MDF/Writeback、XCP Replay/MAP/diff | 回放态禁止写回 |
| HIL 自动化 | HIL、Results/History/Report、Trace、Script/ECU Editor | 编辑器和 HIL 默认浮动，可停靠 |
| 台架操作 | Bench、Trace、DBC、Stats/Send | Bench 卡片操作保持内部语义 |

这些组合是初始模板，不是固定四窗口上限。

### 9.3 独立与浮动

- MultiFrame、HIL、Script、ECU JSON 默认浮动，以保留编辑或执行空间。
- “默认浮动”不等于禁止停靠；需要并排观察时可停入工作区。
- DBC、Stats、Record、Send、AI 等默认可停靠。
- 页面内部哪些子 Tab 提升为独立视图，由领域子 spec 决定；总目录必须保留原能力的可达性。

### 9.4 机器可读入口映射基线

新增 `docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json`，每条记录至少包含：

- `oldEntryId`：稳定的旧入口标识。
- `sourceEvidence`：源文件与符号名。
- `entryKind`：菜单、快捷键、主/右 Tab、独立窗口、嵌套功能或模态入口。
- `newLocation`：视图 ID、全局命令或模态入口。
- `ownerSpec`：总 spec 或七份领域子 spec 之一。
- `verification`：对应自动测试或真实 WPF 验收用例。

Shell 层测试从 AppShell 的 Command/KeyBinding、MainTabs/RightTabs 和 WindowKey 注册提取入口并与基线对账；嵌套功能由各领域清单逐项对账。基线自身不能成为唯一证据，新增源码入口未登记或映射无验收用例均判失败。目录插入新视图后，旧快捷键和命令仍必须解析到原目标。

## 10. 领域子 spec 契约

每份子 spec 必须包含：

1. 当前 XAML、ViewModel、命令、服务和测试的真实入口盘点。
2. 视图注册项、单/多实例、默认浮动/停靠、资源与关闭策略。
3. 页面内部布局，以及保留、拆分、合并的控件清单。
4. 在线、离线、回放、写操作和运行任务的可用性矩阵。
5. 发布/订阅的共享上下文，及明确不共享的本地状态。
6. 与工作区状态和现有资源文件的保存边界。
7. 错误状态、空态、不可判定态和危险操作确认。
8. 单元、集成和真实 WPF 操作验收。

七份文档边界：

- `2026-11-29-workspace-trace-replay-signal-design.md`：Trace 在线/离线、Replay、J1939 在线事件，以及 Signal 拆成 Graphics/Data 的全部保留功能。
- `2026-11-29-workspace-send-bench-design.md`：Send 单帧/DBC/J1939、MultiFrame 全局 Stop 与关窗后台语义、Bench 图形锁回/叠加/配色/趋势。
- `2026-11-29-workspace-traceviewer-nm-ai-design.md`：多源、绿蓝锚点、J1939 离线重组/TP 注解、NM、AI 设置/导出/清空/静默与 Handoff。
- `2026-11-29-workspace-uds-design.md`：DID/例程/DTC/刷写/通信参数/日志分析及组合关闭动作。
- `2026-11-29-workspace-xcp-design.md`：采集、记录、写回、回放、MAP、diff 与协议写边界。
- `2026-11-29-workspace-hil-script-design.md`：HIL 正式运行/试运行、套件内 SecOC 配置、报告、Script 与 ECU Editor。
- `2026-11-29-workspace-dbc-stats-record-design.md`：DBC 搜索、ByteLayout/mux/Popup、Stats、CAN Record 与 Trace→Environment。

总 spec 附录的入口映射基线负责 AppShell 文件/会话/MRU、显示偏好、快捷键和窗口注册；不得把 Shell 层入口推给领域子 spec。

子 spec 未获批前，不得借总 spec 之名重写对应页面内部。

## 11. 错误处理与可恢复性

- **布局损坏**：不修改当前工作区；显示错误并允许打开其他布局。
- **资源缺失**：列出缺失项和引用视图，提供重新定位或跳过。
- **指纹变化**：明确旧/新引用，不静默混用证据。
- **重复单例**：激活已有实例，不创建第二份。
- **视图创建失败**：局部占位、错误、重试；其他视图继续可用。
- **视图移动失败**：恢复原布局位置，不销毁业务状态。
- **保存失败**：保留原文件与未保存标记，退出前继续提示。
- **后台任务仍在运行**：关闭视图或退出时按领域规则提示，不用“界面已关”冒充“任务已停”。
- **空结果**：区分无数据、过滤无命中、未加载、资源缺失、无法解析和不可判定。

## 12. 技术验证与迁移顺序

### 12.1 最小技术切片

先用 Trace、Graphics、Data 验证：

- 添加、关闭、边缘停靠、Tab、浮动与恢复。
- 视图移动前后 ViewModel 实例和业务状态不变。
- WebView2/ScottPlot 在停靠与浮动时的输入和渲染。
- STA、DPI、多显示器和布局序列化。
- 建立大帧量 Trace 基准：移动过程中文件重读次数为 0、不执行文件 I/O，单次移动 UI 线程阻塞目标小于 200 ms；若现有基线已更严格则沿用更严格值，并记录实测结果。**注意**：`TraceViewModel.Entries` 受 `MaxRows` 截断（默认 5 000，上限 50 000），进程内单测无法构造百万行；"百万帧"必须在真实 WPF 应用里加载大文件后测移动耗时，进程内单测只负责证明"移动不触碰数据层"。
- 进程内 STA 测试负责真实 Window/UserControl 的创建、Measure/Arrange、视觉树和状态断言；鼠标拖放至少增加一条 UI Automation 或人工验收，不能用 DOM/浏览器事件替代。

切片未通过，不扩展到全部页面；需要调整停靠技术选型时先修订本总 spec。

### 12.2 垂直迁移顺序

1. 停靠骨架、视图目录和功能映射基线；只验收通用外壳，不验收尚未迁移的领域行为。
2. Trace、Graphics、Data 与共享选中/时间光标；先获批 Trace/Replay/Signal 子 spec，验收 Trace 过滤/滚动和 Signal 绘图/数值状态保留。
3. Trace/Replay、数据来源和全局测量；依赖同一子 spec，验收采集/记录真停止、Replay 写总线对照和游标语义。
4. UDS 与 AI Handoff；先获批 UDS 与 TraceViewer/NM/AI 子 spec，再验收 UDS 组合关闭动作、证据关联和 AI 往返定位。
5. XCP 采集、记录、写回和离线视图；先获批 XCP 子 spec，并在本批验收 XCP 移动状态与写回守卫。
6. Send、Bench、Stats、DBC、Record；先获批对应子 spec，验收全部发送族全局 Stop、MultiFrame 后台语义和 Bench 图形锁回。
7. HIL、Script、ECU Editor 最终接入；先获批 HIL/Script 子 spec，并验收正式运行/试运行和编辑器安全。

每批只声明本批已存在能力的验收结果，§13.2 按视图所属批次拆分执行；前一批未通过，不扩大下一批。

## 13. 测试与验收

### 13.1 自动测试

- 视图目录：稳定 ID、单/多实例、菜单生成、唤回和关闭策略；插入新视图后旧快捷键仍指向原目标，并按活动实例分派页面动作。
- 停靠模型：添加、关闭、移动、Tab、浮动、序列化往返和未知版本处理；移动前后 View 与 ViewModel 分别用 `ReferenceEquals` 验证。
- 生命周期：关闭不绕过 Bench/刷写/脚本等安全语义；UDS 组合关闭动作逐项验证，MultiFrame 关窗后台语义与全局 Stop 分开验证。
- 全局测量：Start 不启动用户写任务但允许明确的 XCP 测量配置；Stop 覆盖规定的受控任务、TesterPresent 和 HIL 试运行；刷写走安全停止；Stop 取消/重复/部分失败均有确定结果。
- 共享上下文：来源、通道、时间和对象完整传播；多源不串证据；源卸载/删除后引用进入 unresolved，不自动换主源。
- UDS 关联：普通帧不冒充事务，迟到/孤立/未闭合状态不丢失。
- AI：Handoff 快照不可变、草稿确认、Handoff 不自动发送；点击回答中的证据链接能反向定位正确源视图、帧或事务。
- 离线安全：只读视图的写入在服务层被拒绝；对照证明连接状态下用户显式 Replay 仍可写总线。
- 布局：资源缺失、指纹变化、损坏、磁盘满/保存失败、原子恢复、未知 JSON 无损往返、旧布局幂等导入和 AutoSaver 不重复覆盖。
- 功能映射：按 §9.4 机器可读基线对账，新增入口无映射或无验收用例即失败。

### 13.2 真实 WPF 操作验收

至少验证：

1. 从空工作区添加 Trace、Graphics、Data，组成 Tab 后再拆为浮动并停回。
2. 移动视图后，Trace 数据、过滤、滚动位置和 Graphics 数据不重置；XCP/UDS 分别在所属迁移批次补验。Bench 图形锁允许按安全规则锁回，但卡片值与配置不丢。
3. Trace 选中帧联动 Graphics/Data/UDS；Graphics 反向定位 Trace；UDS 证据定位原始帧。
4. 后台记录继续时查看历史帧，顶部状态明确且可回到实时。
5. 离线 ASC/BLF 下所有写操作在服务层不可达。
6. AI 从 UDS/NM/Trace 接收正确证据，切换选中后旧讨论上下文不被改写。
7. 保存并重启恢复布局；缺失或替换资源时出现明确恢复选择。
8. 全局 Start/Stop 按第 6 节执行，刷写和未保存内容不被粗暴中断。
9. 采集时关闭全部视图再重开 Trace，数据续接；两个 Trace 实例关闭其一时，另一个过滤/滚动不受影响。
10. 全局 Stop 确认取消时无任何任务提前停止，重复 Stop 幂等，部分失败显示真实分项结果。
11. 浮动窗口被拖出屏幕或次屏断开后可唤回可视区域；连续快速切换 Tab 不堆积 Dispatcher 或重复实例。
12. 磁盘满时保存保留原文件与 dirty；WebView2 Runtime 缺失时 Script/Editor 在原视图位置降级，不影响其他窗口。
13. 离线只读下分别尝试 Send、Bench、MultiFrame、Script、UDS、XCP 写入均被服务层拒绝；连接状态下显式 Replay 写总线作为对照通过。Trace 视图打开离线日志时，另一视图的在线 Send 和用户显式启动的 Replay 仍可写总线（证明只读是视图级，不是全局开关）。
14. 当前源被卸载或外部删除后，AI 证据链接与共享光标进入 unresolved；重新定位后可恢复。

§13.2 中进程内 STA 可覆盖真实 WPF 创建、布局、状态和视觉树断言；涉及实际鼠标拖动的场景至少由 UI Automation 自动执行一次，未引入 UI Automation 前作为人工 checklist，不得标记为自动测试通过。

### 13.3 完成标准

- 所有现有功能入口零遗失，无只有界面没有后端的新控制。
- 视图可增删、停靠、叠 Tab、浮动并恢复，移动不重置业务状态。
- 共享上下文来源明确，跨日志不串证据。
- 全局测量与写操作边界符合第 6 节。
- 现有全量测试、新增自动测试和本设计真实 WPF 验收全部通过。
- 七份领域子 spec 分别完成评审与各自验收后，才能宣称“连页面内部一起重构”全部完成。
