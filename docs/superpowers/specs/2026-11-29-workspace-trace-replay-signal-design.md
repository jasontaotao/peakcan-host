# Trace / Replay / Signal 领域子 spec

- 日期：2026-11-29
- 状态：草案，待用户评审（§10 两个决策已于 2026-11-29 拍板：A3、B1）
- 上级：`2026-11-29-canoe-workspace-design.md`（总 spec）
- 目标项目：`peakcan-host`
- 覆盖视图：Trace（在线原始帧）、Replay（受控写总线回放）、Signal Graphics / Signal Data、J1939 在线会话事件面板
- 不覆盖：TraceViewer 多源/图表/NM/AI（`2026-11-29-workspace-traceviewer-nm-ai-design.md`）；Send/Bench（`2026-11-29-workspace-send-bench-design.md`）

> 本文所有「现状事实」均于 2026-11-29 回源码核实，行号对应当时 HEAD。

## 1. 范围与依赖

本子 spec 负责总 spec §12.2 第 2、3 批：Trace/Graphics/Data 接入工作台，以及 Trace/Replay 的数据来源与全局测量。

依赖：
- 总 spec §4（View Registry / Dock Controller / Context / Measurement Coordinator / Layout Store）。
- 总 spec §5.3「移动不重建实例」、§6（Start/Stop 边界）、§7（证据引用）。
- 停靠技术验证切片通过（总 spec §12.1）。本子 spec 不选停靠库。

## 2. 现状入口盘点

### 2.1 Trace（在线原始帧）

| 类型 | 位置 | 事实 |
|---|---|---|
| 视图 | `Views/TraceView.xaml` | 单 `UserControl`，无独立窗口 |
| ViewModel | `ViewModels/TraceViewModel.cs:54` + 16 个 partial（`ViewModels/TraceViewModel/`） | `Entries` 为 `BatchObservableCollection`，`EntriesView` 为 `ListCollectionView` |
| DI | `Composition/AppHostBuilder/ViewModelsBatch2Flow.cs:158` | `AddSingleton`，全应用**唯一实例** |
| 数据入口 | `Services/TraceService.cs:49` | `BackgroundService`，持有 `_vm`（`:54`），200 ms 批量调用 `AppendBatchAsync`（`:145`） |
| 数据源 | 无 | 只接收实时帧，**没有任何「数据来源」概念** |
| 暂停语义 | `TraceView.xaml:20` → `IsPaused` | 仅停止表格追加显示，**不影响接收**（总 spec §2.3） |

命令（`[RelayCommand]`）：`Clear`、`ExportCsv`、`ExportAllCsv`、`ClearFilters`、`ClearExcludedIds`、`OpenFilterBuilder`、`CloseFilterBuilder`、`AddFilterCondition`、`AddHighlightRule`、`RemoveHighlightRule`、`ShowOnlyThisId`、`ExcludeThisId`、`HighlightThisId`、`SetFilterToId`。

控件清单（`TraceView.xaml`）：
- 工具栏：清空帧 / 导出 CSV / 导出全部 / 暂停 / 仅错误帧 / 清除过滤 / 清除排除（`:14-27`）。
- 高级过滤 Expander：ID 列表、PGN、SA、DA、DBC 消息、通道、整体取反、载荷 offset/mask/value（`:31-79`）。
- 过滤 chip 条 + 条件构建器 Popup（`:82-229`）。
- 状态行：过滤错误、显示计数、MaxRows（范围 100–50000，提交式绑定）、MaxRows 错误（`:233-244`）。
- 高亮规则 Expander（`:247-300`）。
- 主 `DataGrid`：时间/通道/ID/类型/Sim/DLC/SecOC/数据/解码（`:305-429`），行样式区分错误帧、FD、Sim、高亮色。
- 两个空态面板（无帧 / 过滤全挡）（`:433-467`）。
- 报文统计 Expander（Top-20，可「设为过滤」）（`:472-519`）。
- J1939TP 会话事件 Expander（`:523-583`）。

测试：`TraceViewModelTests`、`TraceViewModelFilterTests`、`TraceFilterSpecTests`、`TraceFilterParsingTests`、`TraceFilterChipTests`、`TraceFilterBuilderTests`、`TraceHighlightRuleTests`、`TraceStatsTests`、`TraceRowContextTests`、`TraceEmptyStateTests`、`TraceViewModelDbcTests`、`TraceViewModelJ1939SessionTests`、`TraceViewModelSecOcResolverTests`、`TraceChartViewModelTests`、`TraceToEnvironment*`。

### 2.2 Replay（受控写总线）

| 类型 | 位置 | 事实 |
|---|---|---|
| 视图 | `Views/ReplayView.xaml` | `UserControl`；裸 `←/→` 走帧绑定在视图层（`:22-25`） |
| ViewModel | `ViewModels/ReplayViewModel.cs` + 8 个 partial | `IsLoaded` 驱动传输条可用性 |
| DI | `ViewModelsBatch1Flow.cs:67` | `AddSingleton`，单实例 |
| 服务 | `Core/Replay/IReplayService.cs` | `LoadAsync/Play/Pause/Resume/Seek/SetSpeed/Stop/Reset`，`Loop`、`CanIdFilter`、`StartTimestamp`/`EndTimestamp`、`ActiveLoopRegion` |
| 写总线 | `ReplayFrameSinkAdapter` | 回放帧经 sink 写入总线；**连接状态下用户显式播放即写总线** |
| 持久化 | `TraceSessionLibrary` bundle + `RecentSessionsService` + `ReplaySessionAutoSaver` | 会话内容由 bundle 拥有，不在布局文件复制 |

控件：打开/保存会话/打开会话/最近打开；播放/暂停/停止/上一帧/下一帧/加书签/加循环区间/清除区间；时间轴 Slider + 热力条 + 倍速；循环、CAN ID 过滤、起止时间；书签表（可改名）、循环区间表；错误文本。

测试：`ReplayViewModelTests`、`ReplayTimelineHeatTests`、`ReplayViewModelPartialSplitTests`、`ReplaySessionSaveThreadingTests`、`ReplayViewLayoutTests`、`ReplaySessionAutoSaverTests`；Core 侧 `IReplayServiceTests`、`ReplayLoopRewindTests`、`ReplayServiceBlfLoadTests`。

### 2.3 Signal（Graphics / Data）

| 类型 | 位置 | 事实 |
|---|---|---|
| 视图 | `Views/SignalView.xaml` | 单 `UserControl`，表格 + OxyPlot 图 + 统计条（`:36-170`） |
| ViewModel | `ViewModels/SignalViewModel.cs` + 4 个 partial | 持有 `SignalChartViewModel`（`:134-142`） |
| DI | `ViewModelsBatch2Flow.cs:209-210` | `SignalChartViewModel` 与 `SignalViewModel` 均 `AddSingleton` |
| 数据入口 | `Services/DbcDecodeBackgroundService.cs:167` | 解码后调用 `_signalVm.ApplyFrame(frame, msg)`；33 ms 批量落地 |
| 图表 | `Views/SignalView.xaml:137` `oxy:PlotView` | 绑定 `ChartModel`；`HasChart` 控制显隐 |

控件：全部绘图/取消绘图/导出 CSV/已绘图计数；搜索框 + 计数；`DataGrid`（Plot 勾选、消息、信号、原始、物理值、值表、单位）；`GridSplitter`；OxyPlot；统计条（min/max/avg/n）。

测试：`SignalViewModelTests`、`SignalChartViewModelTests`、`SignalViewModelClickHandlerTests`、`SignalViewLayoutTests`。

### 2.4 J1939 在线事件

事件由 `Composition/J1939TpSessionEventSink.cs` 汇入 `TraceViewModel.J1939SessionEvents`（30 Hz drain）。归属 Trace，不单独成视图。离线重组归 TraceViewer 子 spec。

## 3. 视图注册与生命周期

### 3.1 注册项

| viewTypeId | 标题 | 类别 | 实例 | 默认承载 | 关闭语义 | 资源 |
|---|---|---|---|---|---|---|
| `trace` | 追踪 | 分析 | **多实例（上限 4，决策 B1）** | 停靠 | Hide | 无（实时流） |
| `signal.graphics` | 信号曲线 | 分析 | 单实例 | 停靠 | Hide | DBC |
| `signal.data` | 信号数据 | 分析 | 单实例 | 停靠 | Hide | DBC |
| `replay` | 回放 | 控制 | 单实例 | 停靠 | DomainStop + Confirm | ASC/BLF 或 bundle |

- `trace` 多实例上限 4，超限时「窗口」菜单给出明确拒绝原因，不静默忽略。上限理由见 §3.3 内存约束。
- **多实例是最终形态，但落地在本子 spec 的实现批次，不是骨架批次。** 骨架批次把 `trace` 按 `Single` 注册、工厂返回现有单例 `TraceViewModel`；只有 `ITraceFrameSink` 扇出（§3.2）落地后，才切换为 `Multiple`。在扇出未实现前注册 `Multiple`，界面能开两个实例但数据串在一起，是假实现——见总 spec §5.1 的同名约束。
- `replay` 的关闭动作（顺序不可颠倒）：**捕获当前运行状态 → 若正在播放则确认「停止回放」；用户取消则无任何副作用，视图保留、播放继续 → 执行 `IReplayService.Stop()`（保留文件与游标按领域规则）→ 从工作区移除**。**不使用 Hide 冒充**：回放是写总线任务，隐藏不等于停止。
  - 早期措辞"停止播放 → 若正在播放则确认"不可执行：第一步执行完，"正在播放"这个前提已经不成立，确认分支永远进不去。必须先捕获状态、再确认、最后停止。
- `signal.graphics` / `signal.data` 共用同一个 `SignalViewModel` 单例，见 §4.2。

**过渡期约定（骨架批次 → 本子 spec 批次）：** 本子 spec 要求 Signal 拆成 `signal.graphics` + `signal.data` 两个视图，但拆分本身属于本子 spec 的实现批次。骨架批次只做外壳替换、不拆视图，因此：

- 骨架批次**用 `signal.data` 这个最终 ID 承载尚未拆分的 `SignalView`**（当前 `SignalView` 的内容整体视为"数据"部分）。不另造 `signal` 这种中间 ID——那会让入口基线、快捷键映射和目录各改一次，且第 2 批还要再改回。
- 拆分落地时，新增 `signal.graphics`，`signal.data` 保留原 ID 与位置。入口基线里指向 `signal.data` 的记录不需要改动。
- 骨架批次必须在该视图的目录项注释里写明"暂未拆分，`signal.graphics` 待本子 spec 批次落地"，避免后人误以为拆分已完成。

### 3.2 Trace 多实例的架构改动（本子 spec 的硬前置）

现状 `TraceService` 只绑定一个 `TraceViewModel`（`TraceService.cs:54`），无法支撑多实例。必须改为扇出：

```csharp
// 设计名，实施时按项目命名规范调整
public interface ITraceFrameSink
{
    ValueTask AppendBatchAsync(IReadOnlyList<CanFrame> frames);
}
```

- `TraceService` 维护 `IReadOnlyList<ITraceFrameSink>`，每 200 ms 批次广播给全部 sink。
- 每个 `trace` 实例的 `TraceViewModel` 实现该接口并注册；Hide 不注销，UserClose 才注销。
- 扇出顺序与失败隔离：单个 sink 抛异常只记录并继续广播其余 sink，不中断采集。

### 3.3 多实例的状态归属与内存

按总 spec §5.1 的三层拆分：

| 层 | 归属 | 说明 |
|---|---|---|
| 采集流 | 应用级单例 | `TraceService`、`ChannelRouter`、`RecordService`；不随实例复制 |
| 每实例 ViewModel | `viewInstanceId` | `Entries`、过滤 spec、高亮规则、选中行、MaxRows、J1939 事件集合 |
| 每实例 View 状态 | `viewInstanceId` | `DataGrid` 滚动位置、自动跟随标志、列宽 |

- 行缓冲每实例独立，受各自 `MaxRows` 约束。内存上界 = 实例数 × MaxRows × 单行大小；4 × 50 000 行按当前 `TraceEntry` 估算约数十 MB，需在技术切片中实测并记录，超出预算则下调实例上限或 MaxRows 默认值。
- **禁止**共享 `Entries` 再用切换 `ListCollectionView.Filter` 伪装多实例——那会让两个视图的过滤互相污染，且滚动位置无法独立。

### 3.4 移动与关闭

- 移动（Detach / 停靠 / Tab）只换承载壳，`TraceViewModel` 与 `TraceView` 实例必须 `ReferenceEquals` 保持不变（总 spec §5.3）。
- `TraceView` 的 `Loaded`/`Unloaded` 已做幂等订阅（`TraceView.xaml.cs:40-52`），移动触发 Unloaded→Loaded 时必须重连 `BatchAppended`，验收覆盖。
- `signal.graphics` / `signal.data` 任一关闭只移除该视图，不 Dispose 共享 `SignalViewModel`。

## 4. 页面内部布局与控件去留

### 4.1 Trace

保持现有单表结构，仅调整承载：

| 区域 | 处理 | 理由 |
|---|---|---|
| 工具栏（清空/导出/暂停/过滤清除） | 保留 | 高频动作，原位可用 |
| 高级过滤 Expander | 保留，默认折叠 | 熟练路径，不提升为全局栏 |
| chip 条 + 条件构建器 Popup | 保留 | 总 spec §9.1「过滤构建器保留模态或 Popup」 |
| 状态行 + MaxRows | 保留 | 计数与错误必须在常驻位置 |
| 高亮规则 Expander | 保留 | 无跨视图共享语义 |
| 主 DataGrid | 保留全部列 | SecOC 徽标是现有安全证据，不得丢 |
| 两个空态面板 | 保留 | 区分「无帧」与「过滤全挡」 |
| 报文统计 Expander | 保留；「设为过滤」只作用于本实例 | 统计是视图内派生 |
| J1939TP 会话事件 Expander | 保留 | 在线事件归 Trace |
| **新增：来源徽标** | 新增只读「实时」徽标 + 通道 | 决策 A3 后 Trace 只有实时来源；徽标用于和 TraceViewer 的离线视图区分 |

### 4.2 Signal 拆分为 Graphics / Data

总 spec §9.1 要求：Graphics 承载曲线、绘图选择、导出和统计图；Data 承载搜索、原始/物理值、值表、单位及数值统计。当前二者在同一 `SignalView`。

- 共享同一个 `SignalViewModel` 单例，不新建解码链，不复制 `ApplyFrame` 订阅。
- `signal.data` 视图：搜索框 + `DataGrid`（Plot 勾选、消息、信号、原始、物理值、值表、单位）。
- `signal.graphics` 视图：绘图工具条（全部绘图/取消绘图/导出 CSV/已绘图数）+ OxyPlot + 统计条。
- Plot 勾选在 Data 视图操作、在 Graphics 视图生效——这是有意的跨视图联动，通过共享 VM 的 `IsSelected` 实现，不属于「共享证据」。
- 两个视图同时打开时，`SignalView.xaml.cs:26` 的 `CellEditEnding` / `OnPlotCheckboxClick` 只挂在 Data 视图；Graphics 不重复挂载。
- 迁移后原「信号」右栏 Tab 由这两个注册视图替代；总 spec §9.1 的「Signal → Graphics/Data」映射以此为准。

### 4.3 Replay

控件全部保留，仅承载变化。裸 `←/→` 保持在视图层（`ReplayView.xaml:22-25`），窗口级仍是 `Ctrl+←/→`。工作台快捷键按活动 `viewInstanceId` 分派时，不得把视图层裸键提升到窗口级（会吞焦点导航，原因见该文件注释）。

## 5. 可用性矩阵

按决策 A3：Trace 只有实时来源；离线 ASC/BLF 由 TraceViewer 承担，不在本表。

| 动作 | 在线实时（Trace） | 回放（Replay，连接态且用户显式启动） | 离线只读（TraceViewer 打开文件） |
|---|---|---|---|
| Trace 接收新帧 | 受全局测量控制 | 否（回放帧不得混入实时 Trace） | 不适用（TraceViewer 不接收实时流） |
| Trace 清空/过滤/高亮/统计/导出 | 是 | 是 | 不适用 |
| TraceViewer 加载/浏览/图表 | 否（归离线 surface） | 否 | 是 |
| Replay 加载文件 | 是 | 是 | 是 |
| Replay 播放（写总线） | 是 | 是 | **否（服务层拒绝）** |
| Replay 暂停/走帧/seek/倍速/循环 | 是 | 是 | 是（不写总线） |
| Signal 解码显示 | 是（需 DBC + 帧） | 否 | 否 |
| Signal 绘图/导出/统计 | 是 | 否 | 否 |
| 全局 Start 启动 Trace 采集 | 是 | — | — |
| 全局 Stop | 停采集/停回放（Pause 保留游标） | 同左 | — |

写守卫规则：
- Replay 写总线按调用上下文判定：`IReplayService.Play` 前检查「当前是否处于离线只读上下文」。离线只读上下文来自**该视图自己的数据来源**，不是全局开关。
- Trace 视图本身没有写动作；其「离线只读」只影响该视图能否加载离线帧（见 §10 决策 A），不影响其他视图。
- 服务层必须拒绝，不能只靠按钮 `IsEnabled`（总 spec §2.3）。

## 6. 共享上下文与本地状态

### 6.1 发布

| 事件 | 发布者 | 订阅者 |
|---|---|---|
| 选中证据（sourceId + 通道 + 时间 + frameRef） | 任意 Trace / Signal / Replay | 联动组内视图 |
| 时间光标 | 同上 | 跟随「时间光标」的视图 |
| 可视时间范围 | 同上 | 跟随「可视范围」的视图 |
| 测量状态 | Global Measurement Coordinator | 顶部工具栏、状态栏、全部视图 |

### 6.2 明确不共享（每实例本地）

- `Entries` 与 `EntriesView`、过滤 spec、chip 列表、高亮规则、MaxRows。
- `DataGrid` 滚动位置、自动跟随标志、列宽。
- Replay 的游标、书签、循环区间、倍速（属于 Replay 视图状态）。
- Signal 的搜索文本、Plot 勾选（属于 Signal VM，跨两个投影共享，但不进联动组）。
- J1939TP 会话事件集合。

### 6.3 证据引用

- Trace 选中帧发布 `sourceId = 实时会话标识`、`channelId`、`timestamp`、`frameRef = (IdRaw, TimestampMicroseconds, ChannelHandle)`（与 `TraceEntryKey` 一致）。
- Signal 选中行发布 `signalRef = (MessageName, SignalName)` + 当前值的 `timestamp`；无帧时间时不发布时间光标。
- Replay 发布 `sourceId = 当前 bundle/文件标识` + `timestamp`，**不**发布为实时证据；回放帧带来源标记，Trace 不接收。
- 源卸载/文件删除 → 引用进入 `unresolved`，不自动换主源（总 spec §7.1）。

## 7. 持久化边界

| 内容 | 归属 | 是否进 `.pcworkspace.json` |
|---|---|---|
| Trace 实例列表、停靠位置、Tab 顺序 | 工作区 | 是 |
| Trace 每实例过滤/高亮/MaxRows/滚动 | 工作区 `views[].state` | 是（纯展示状态） |
| Trace 行数据 | 不持久化 | 否 |
| Replay 当前文件引用、路径、指纹、游标、书签、循环区间 | 工作区 `views[].state` + 资源引用 | 是（仅引用与展示状态） |
| Replay 会话内容（帧） | `TraceSessionLibrary` bundle | **否** |
| Signal 搜索文本、Plot 勾选、窗口秒数 | 工作区 `views[].state` | 是 |
| Signal 解码数据 | 不持久化 | 否 |
| DBC 文件 | 独立资源 | 仅引用 + 指纹 |

- Replay 的 bundle 恢复与工作区恢复的协调：打开工作区时，唯一恢复协调器先恢复 bundle，再重绑定游标/书签；旧 `ReplaySessionAutoSaver` 在该路径下抑制，避免双写（总 spec §8.4）。
- 相对路径相对 workspace 文件目录；指纹 SHA-256；读取失败按缺失处理。
- **不复用** `LayoutStateStore`/`WindowStateStore` 的保存路径（失败吞异常并删 tmp）。新 Store 返回结构化结果。

## 8. 错误、空态、不可判定与危险操作

| 场景 | 行为 |
|---|---|
| 无帧 | 空态「还没有收到帧」，不提供无效按钮 |
| 过滤全挡 | 空态 + 「清除过滤」出路，显示已收到条数 |
| 过滤输入非法 | 红字「过滤未生效」，chip 冻结在上一有效 spec，不静默放宽 |
| MaxRows 越界 | 红字提示，不提交 |
| 多实例超上限 | 明确拒绝原因，不静默忽略 |
| 视图创建失败 | 局部占位 + 重试，其余视图不受影响 |
| 移动失败 | 恢复原位置，不销毁 VM |
| 回放文件缺失/损坏 | 明确错误 + 保留当前已加载内容，不置为「已加载」 |
| 回放中关闭视图 | 确认停止；取消则视图保留、播放继续 |
| 离线只读下播放 | 服务层拒绝并提示原因，不静默失败 |
| 源删除后证据 | `unresolved`，显示缺失原因，不自动换源 |
| Signal 无 DBC / 无帧 | 空态区分「未加载 DBC」与「尚未收到帧」 |
| 全局 Stop 部分失败 | 显示各项真实结果，不回滚成「全部仍在运行」 |

## 9. 验收

### 9.1 单元 / 集成（进程内，可自动化）

1. `TraceService` 扇出：两个 sink 收到同一批次；一个 sink 抛异常时另一个仍收到。
2. 两个 `TraceViewModel` 实例过滤互不影响：实例 A 加 ID 过滤后，实例 B 的 `EntriesView.Count` 不变。
3. 实例上限：第 5 个 `trace` 注册被拒绝，返回明确原因。
4. Trace 移动模拟：Detach→重新挂载后 `TraceViewModel` 与 `TraceView` 均 `ReferenceEquals`；`BatchAppended` 仍只订阅一次（防重复订阅）。
5. Signal 拆分：`signal.data` 勾选 Plot 后 `signal.graphics` 的 `ChartModel` 新增 series；两个视图共享同一 `SignalViewModel` 实例。
6. Replay 写守卫：离线只读上下文调用 `Play` 被服务层拒绝；同一进程中另一在线 Replay 仍可 `Play`。
7. 工作区往返：Trace 两实例的过滤/高亮/MaxRows/滚动序列化后恢复一致；Replay 只保存引用不保存帧。
8. 证据引用：Trace 发布 → Signal 定位到对应信号行；源删除后进入 `unresolved`。
9. 现有测试全绿：§2 列出的全部测试类不得回归。

### 9.2 真实 WPF 操作验收

1. 空工作区添加两个 Trace，分别设不同过滤，关闭其一后另一个过滤与滚动不受影响。
2. 把 Trace 拖成浮动再停回；数据、过滤、滚动位置、列宽均不重置。
3. 打开 Signal Graphics 与 Signal Data 并排；在 Data 勾选 Plot，Graphics 立即出现曲线；在 Graphics 导出 CSV 内容与统计一致。
4. 在线接收时查看历史位置，顶部显示「记录中｜查看 …」，可「回到实时」；后台采集不中断。
5. 连接状态下 Replay 播放写总线；断开后播放被拒并给出原因。
6. 全局 Stop 时 Replay 走 Pause 保留游标；在 Replay 内显式 Stop 仍归零。
7. 全局 Stop 确认框取消 → 任何任务都未提前停止；重复 Stop 幂等。
8. 保存并重启：两个 Trace 实例与 Signal 双视图恢复；缺失 DBC 时给出重新定位选项。
9. 保存失败（模拟磁盘只读）→ 原文件保留、dirty 保留、退出时仍提示。

## 10. 已拍板的决策（2026-11-29）

### 决策 A：离线原始帧由谁承载 → **A3**

保留两个 surface：**Trace = 实时帧，TraceViewer = 离线 ASC/BLF**。总 spec §7.3 已同步修订。

- 本子 spec 只做 Trace 的实时接入与多实例；离线表格、图表、J1939 离线重组仍归 TraceViewer 子 spec。
- 总 spec §7.3 中「同一 Trace 视图承载实时和离线」的产品目标**本阶段不实现**，列为后续里程碑，需单独立项。
- §5 可用性矩阵中「离线只读」一列仅适用于 TraceViewer 与 Replay 的对照，不适用于 Trace。

### 决策 B：Trace 多实例上限 → **B1（上限 4）**

- `trace` 最多 4 个实例，各实例独立行缓冲。
- 技术切片实测 4 实例内存占用并写回本 spec；若超出可接受预算，降到 2 并说明。
- 第 5 个实例请求被拒绝，返回明确原因（不是静默忽略）。

### 因此

本子 spec 的 §2–§9 在 A3/B1 下自洽，可以进入实施计划编写。唯一仍需技术验证的是停靠库选型（总 spec §12.1），与本子 spec 的领域契约无关。
