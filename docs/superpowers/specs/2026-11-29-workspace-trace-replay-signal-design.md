# Trace / Replay / Signal 领域子 spec

- 日期：2026-11-29
- 状态：**2a 已提交（`8b464635`）、2b 已提交（`cbe4d74f`）、2c 已提交（`35eafa38`）、3a-1 + 3b 已提交（`2730999f`），人工冒烟均未执行**（2b/2c 无 CAN 硬件，用户决定跳过；§9.2#5–8 同样未执行）。**§12.2 第 3 批已拆为 3a-1 / 3a-2 / 3b**（决策 C 与 §11）：3a-1（视图级数据来源 + 顶部状态）与 3b（全局测量）**已实施**；3a-2（离线只读写守卫）搁置，解冻条件见决策 C。§10 三个决策已拍板：A3、B1、C
- 上级：`2026-11-29-canoe-workspace-design.md`（总 spec）
- 目标项目：`peakcan-host`
- 覆盖视图：Trace（在线原始帧）、Replay（受控写总线回放）、Signal Graphics / Signal Data、J1939 在线会话事件面板
- 不覆盖：TraceViewer 多源/图表/NM/AI（`2026-11-29-workspace-traceviewer-nm-ai-design.md`）；Send/Bench（`2026-11-29-workspace-send-bench-design.md`）

> 本文所有「现状事实」均于 2026-11-29 回源码核实，行号对应当时 HEAD。
> **2b 相关事实于 2026-12-01 在 2a 落地后重新核实**（§6.4 缺口表、§9.1#7–16、§9.2#3–4）。其余章节的行号仍对应 2026-11-29 的 HEAD，改动前请重新核对。
> **2c 已于 2026-12-01 实施**：§2、§3.2–§3.6、§7、§7.1、§9.1#17–25、§9.2#4–8 均已就地标注落地形态，标注块以「**2c 落地（2026-12-01）**」「**2c 裁决（2026-12-01）**」「**2c 更新（2026-12-01）**」开头。未标注的段落仍是 2c 之前的事实。

## 1. 范围与依赖

本子 spec 负责总 spec §12.2 第 2、3 批：Trace/Graphics/Data 接入工作台，以及 Trace/Replay 的数据来源与全局测量。

第 3 批已于 2026-12-01 拆为 3a-1 / 3a-2 / 3b（决策 C）：本子 spec 本阶段实现 **3a-1（视图级数据来源 + 顶部状态）** 与 **3b（全局测量）**，见 §11；**3a-2（离线只读写守卫）搁置**，解冻条件见决策 C。

依赖：
- 总 spec §4（View Registry / Dock Controller / Context / Measurement Coordinator / Layout Store）。
- 总 spec §5.3「移动不重建实例」、§6（Start/Stop 边界）、§7（证据引用）。
- 停靠技术验证切片通过（总 spec §12.1）。本子 spec 不选停靠库。
- 第 1 批（停靠骨架 + 视图目录）已落地，commit `6bed89ae`。

### 1.1 批次切分（2026-11-30 修订）

原定「第 2 批 = Trace/Graphics/Data + 共享上下文」一次性交付。2026-11-30 回源码复核后确认**该范围不可一次交付**：Trace 多实例是横切改动（同时动 DI、工厂签名、布局恢复、快捷键分派、关闭生命周期、入口基线），与 Signal 拆分、共享上下文无代码耦合，混在一批里任何失败都无法归因。

拆为三批：

| 批 | 主题 | 失败面 | 验收（总 spec §13.2） | 前置 |
|---|---|---|---|---|
| **2a** | Signal 拆分为 `signal.data` + `signal.graphics`，补齐复合入口 | XAML 结构、控件归属、测试迁移 | #2 的 Signal 部分 | 无 |
| **2b** | 共享上下文 + 选中证据双向定位（**Trace ↔ Signal Data**） | 事件订阅生命周期、回环抑制、证据失效、行身份稳定 | #3 的 Trace↔Data 双向、#14 的共享光标部分（**#3 的 Graphics 子项见下**） | 2a |
| **2c** | Trace 多实例（上限 4）：扇出 + 分配器 + 布局恢复 + 快捷键分派 + Remove 生命周期 | 横切：DI、恢复、快捷键、关闭 | #9、#11 的「不重复实例」部分 | 2b |

2c 已于 2026-12-01 实施完成并提交（`35eafa38`）：§9.1#17–25 的进程内验收全部有对应测试，§9.2#5–8 的人工冒烟未执行。

**§13.2#12 不由本子 spec 任一批认领。** 该条原文是「磁盘满时保存保留原文件与 dirty；WebView2 Runtime 缺失时 Script/Editor 在原视图位置降级」——属工作区文件批次与 HIL/Script 批次，与 Trace/Replay/Signal 的领域行为无关。早期草稿把它算进第 2 批是错的。

**#11 只部分由 2c 认领。** 原文含「浮动窗口被拖出屏幕或次屏断开后可唤回可视区域」——浮动几何持久化是 §8.3a 的既定边界，本批不做。#11 的「连续快速切换 Tab 不堆积 Dispatcher 或重复实例」由 2c 认领。

**§13.2#3 的 UDS 子项**（UDS 证据定位原始帧）归第 4 批；**#13 的离线写守卫**归第 3 批。

**§13.2#3 的「Graphics 反向定位 Trace」子项不由 2b 认领。** 2026-12-01 复核：`SignalGraphicsView.xaml`
只有工具条按钮、统计条 `ItemsControl` 和 `oxy:PlotView`，**没有任何行/系列选中入口**——`PlotView`
的 `Model` 是 `PlotModel`，未订阅鼠标事件。让曲线点击可定位需要给 OxyPlot 挂 `Series.MouseDown` /
`TrackerHitResult`，是独立工作量，与「共享上下文」不是同一件事。2b 做的是 **Trace ↔ Signal Data**
双向定位；Graphics 侧的反向定位列为后续待办（与 §9.2#3 的注一致）。**2b 验收时不得声称
「Trace↔Graphics 双向通过」。**

## 2. 现状入口盘点

> **本节的「现状事实」对应 2026-11-29 的 HEAD。** 2c 已改动其中的 DI、数据入口、J1939 汇入三行；
> 落地形态见 §3.2–§3.6，行号请以当前源码为准。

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
| 视图 | `Views/SignalView.xaml` | 单 `UserControl`；两个 `DockPanel.Dock="Top"` 的 StackPanel（绘图工具条 `:16-26`、搜索栏 `:28-34`）+ 三行 `Grid`（DataGrid `:45-89` / GridSplitter `:129-134` / PlotView `:137-139`）+ 底部统计条 `:142-170`。2a 拆分见 §4.2.1 |
| ViewModel | `ViewModels/SignalViewModel.cs` + 4 个 partial | 持有 `SignalChartViewModel`（`:134-142`） |
| DI | `ViewModelsBatch2Flow.cs:209-210` | `SignalChartViewModel` 与 `SignalViewModel` 均 `AddSingleton` |
| 数据入口 | `Services/DbcDecodeBackgroundService.cs:167` | 解码后调用 `_signalVm.ApplyFrame(frame, msg)`；33 ms 批量落地 |
| 图表 | `Views/SignalView.xaml:137` `oxy:PlotView` | 绑定 `ChartModel`；`HasChart` 控制显隐 |

控件：全部绘图/取消绘图/导出 CSV/已绘图计数；搜索框 + 计数；`DataGrid`（Plot 勾选、消息、信号、原始、物理值、值表、单位）；`GridSplitter`；OxyPlot；统计条（min/max/avg/n）。

测试：`SignalViewModelTests`、`SignalChartViewModelTests`、`SignalViewModelClickHandlerTests`；
布局契约在 2a 拆成 `SignalDataViewLayoutTests` / `SignalGraphicsViewLayoutTests`（原 `SignalViewLayoutTests` 已删）。

### 2.4 J1939 在线事件

事件由 `Composition/J1939TpSessionEventSink.cs` 汇入 `TraceViewModel.J1939SessionEvents`（30 Hz drain）。归属 Trace，不单独成视图。离线重组归 TraceViewer 子 spec。

**2c 后**：sink 不再直连某个 VM，改为调用 `TraceInstanceHub.AddJ1939SessionEvents(batch)`，由 hub 分发给全部实例（单个实例抛异常只记录，不中断其余）。

## 3. 视图注册与生命周期

### 3.1 注册项

| viewTypeId | 标题 | 类别 | 实例 | 默认承载 | 关闭语义 | 资源 | 落地批次 |
|---|---|---|---|---|---|---|---|
| `trace` | 追踪 | 分析 | **多实例（上限 4，决策 B1）** | 停靠 | Hide（隐藏）/ Remove（移除，见 §3.6） | 无（实时流） | 2c **已实施**（`ViewInstancePolicy.Multiple`，见 §3.3） |
| `signal.graphics` | 信号曲线 | 分析 | 单实例 | 停靠 | Hide | DBC | 2a |
| `signal.data` | 信号数据 | 分析 | 单实例 | 停靠 | Hide | DBC | 2a |
| `replay` | 回放 | 控制 | 单实例 | 停靠 | DomainStop + Confirm | ASC/BLF 或 bundle | 后续批 |

- `trace` 多实例上限 4，超限时「窗口」菜单给出明确拒绝原因，不静默忽略。上限理由见 §3.8 内存约束。
- **多实例是最终形态，但落在 2c，不是 2a/2b。** 骨架批次（第 1 批）与 2a/2b 期间 `trace` 按 `Single` 注册、工厂返回现有单例 `TraceViewModel`；只有 §3.2 的四路径扇出与 §3.3 的实例分配器落地后，2c 才切换为 `Multiple`。在扇出未实现前注册 `Multiple`，界面能开两个实例但数据串在一起，是假实现——见总 spec §5.1 的同名约束。
  - **2c 落地（2026-12-01）**：`WorkspaceViewCatalog.Build` 现为 `trace: ViewInstancePolicy.Multiple`，工厂 `instanceId => new TraceViewModel(...)` 按实例建 VM；`trace` 的裸 ID 仍映射到 shell 原有的主实例（`TraceInstanceFactory.Create("trace")` 返回主 VM，不新建），因此升级后旧布局里的 `trace` 不丢数据。
- `replay` 的关闭动作（顺序不可颠倒）：**捕获当前运行状态 → 若正在播放则确认「停止回放」；用户取消则无任何副作用，视图保留、播放继续 → 执行 `IReplayService.Stop()`（保留文件与游标按领域规则）→ 从工作区移除**。**不使用 Hide 冒充**：回放是写总线任务，隐藏不等于停止。
  - 早期措辞"停止播放 → 若正在播放则确认"不可执行：第一步执行完，"正在播放"这个前提已经不成立，确认分支永远进不去。必须先捕获状态、再确认、最后停止。
- `signal.graphics` / `signal.data` 共用同一个 `SignalViewModel` 单例，见 §4.2。

**过渡期约定（骨架批次 → 2a）：** 骨架批次（第 1 批，已完成）只做外壳替换、不拆视图，因此它**用 `signal.data` 这个最终 ID 承载尚未拆分的 `SignalView`**（当前 `SignalView` 的内容整体视为"数据"部分）。不另造 `signal` 这种中间 ID——那会让入口基线、快捷键映射和目录各改一次，且 2a 还要再改回。骨架批次已在该视图的目录项注释里写明「暂未拆分，`signal.graphics` 待本子 spec 批次落地」（`WorkspaceViewCatalog.cs:59-60`）。

2a 落地时：

- 新增 `signal.graphics` 注册项，`signal.data` 保留原 ID 与位置。
- 入口基线里指向 `signal.data` 的记录**需要**补 `signal.graphics`——见 §3.7。早期版本写「不需要改动」，只对 ID 稳定性成立，对功能可达性不成立：`SignalView` 拆走后，绘图工具条与曲线导出在 data 侧不存在了。
- `WorkspaceViewCatalog.cs` 里「暂未拆分」的注释随 2a 删除。

### 3.2 Trace 多实例的架构改动（2c 的硬前置）

**早期版本只把扇出写成一个点（`TraceService._vm`），这是不完整的。** 回源码复核（2026-11-30）确认：单 VM 耦合有**三条服务路径 + 一个 VM 属性**，只改第一条会让第二个实例成为半成品——有原始帧，但解码列为空、J1939 面板为空、导出缺最近解码窗口。

> **下表描述的是 2c 之前的现状**，行号对应 2026-11-30 的 HEAD。四条路径已在 2c 全部改为经 `TraceInstanceHub` 分发（见下方「扇出契约」），保留此表是为了记录「为什么必须一次改四条」的推理依据。

| # | 位置 | 现状 | 只改 TraceService 的症状 |
|---|---|---|---|
| 1 | `TraceService.cs:54,145` | `_vm.AppendBatchAsync(buf)` | 第二实例收不到帧 |
| 2 | `DbcDecodeBackgroundService.cs:185` | `_traceVm.TryCompletePending(key, out entry)` | 第二实例 `Decoded` 列永远空 |
| 3 | `J1939TpSessionEventSink.cs:121` | `_vm.AddJ1939SessionEvents(batch)` | 第二实例无 J1939 会话事件 |
| 4 | `ExportFlow.cs:13,22` | `FlushDecodedBeforeExport` 单值 `Action` | 后注册者覆盖前者，导出缺最近 33 ms 解码 |

另需处理（不属扇出，但同属 2c 硬前置）：

- **DI 单例**：`ViewModelsBatch2Flow.cs:156-162` 创建唯一 `TraceViewModel` 并只给这一份设置 `SecOcBadgeResolver`；`AppServicesFlow.cs:54-57` 与 `AppHostBuilder.cs:166-172` 都显式解析这一份。多实例需要「每实例一份 VM + 每实例一份 resolver」。
- **目录工厂返回同一份 VM**：`WorkspaceViewCatalog.cs:20-27` 的 `() => new ViewInstance(...)` 闭包捕获 `shell.TraceViewModel`。即使把 `Single` 改成 `Multiple`，所有实例仍共享 `Entries`、过滤和选中——这是**假多实例**，与总 spec §5.1 的 A2 缺陷同类。
- **DBC 事件无实例级退订**：`DbcBindingFlow.cs:15-19` 的 `dbc.DbcLoaded += OnDbcLoaded` 没有对应的 `-=`。真正 Remove 后实例无法回收。

#### 扇出契约

```csharp
// 2c 实际签名（Services/Trace/TraceInstanceHub.cs）
public interface ITraceFrameSink
{
    Task AppendBatchAsync(IReadOnlyList<CanFrame> batch);
}
```

- `TraceService` 不直接持有 sink 列表，而是持有 **`TraceInstanceHub`（DI 单例）**；hub 内部维护 sink 与实例两个快照，每 200 ms 批次广播给全部 sink。三条服务路径（`TraceService` / `DbcDecodeBackgroundService` / `J1939TpSessionEventSink`）都只跟 hub 打交道，不知道有几个实例。
- 每个 `trace` 实例的 `TraceViewModel` 实现该接口并注册；**Hide 不注销，Remove 才注销**（见 §3.6）。
- 扇出顺序与失败隔离：单个 sink 抛异常只记录并继续广播其余 sink，不中断采集。
- **签名与草案的差异**：`ValueTask` → `Task`（既有 `TraceViewModel.AppendBatchAsync` 已是 `Task`，换 `ValueTask` 要动 20+ 调用点且零收益）；参数名 `frames` → `batch`（CA1725 要求实现与接口同名）。两者都在草案预留的「实施时按项目命名规范调整」范围内。

#### 解码「一次、分发」（第 2 条的关键约束）

**DBC lookup 与 `FormatDecoded` 每帧最多执行一次**，不得每实例各跑一份解码——解码是 CPU 热点，4 实例会放大 4 倍。

契约：

1. `DbcDecodeBackgroundService` 对每个帧只做一次 DBC 查表与解码。
2. 解码结果分发给**所有**等待该 `TraceEntryKey` 的实例，不得「首个 sink 命中即停」。每个实例的 pending 表独立，同一 key 在多个实例里各有一行。
3. pending 回填缓冲仍按行引用管理（`TraceEntry` 未重写 `Equals`），淘汰行不保留。
4. 测试必须覆盖：两个 VM 持有**同 key、不同 `TraceEntry` 引用**时，两行都得到解码；一个实例 `Clear` 或 Remove 不影响另一个。

#### 导出 flush 的归属

`FlushDecodedBeforeExport` 是单值 `Action`，多实例下后注册者覆盖前者。二选一，实施时定：

- **方案 A**：改为每实例独立注册的委托列表，导出时只 flush 自己的。
- **方案 B**：改为全局 flush 一次（`DbcDecodeBackgroundService.FlushPendingDecoded` 本就是全局的，所有实例的 pending 一次清空）。

**不得保留「后注册者覆盖」的单值语义**——那会让除最后一个实例外的导出静默缺数据。选哪个方案须在计划里写明并加对应测试。

**2c 裁决（2026-12-01）：选 B（全局 flush 一次）。** `DbcDecodeBackgroundService._pendingDecoded` 本就按 `TraceEntry` 引用全局存放，与实例无关，一次 drain 覆盖全部实例的 pending。方案 A 要求 VM 知道哪些 pending 行属于自己，多一层簿记零收益。实现：`TraceInstanceHub.SetDecodedFlush(FlushPendingDecoded)` 由解码服务在构造时接上，hub 在 `Register(vm)` 时把每个实例的 `FlushDecodedBeforeExport` 指向同一个 flush。

代价：`FlushDecodedBeforeExport` 仍是 `Action` 单值属性，但**语义已从「后注册者覆盖」变成「全部指向同一个全局操作」**——这是安全的单值，不是草案禁止的那个单值。测试：`TraceInstanceHubTests.Register_Wires_The_Global_Decoded_Flush` + `DbcDecodeBackgroundServiceTests` 的导出钩子用例。

### 3.3 实例 ID 分配（2c）

现状 `WorkspaceViewController.cs:152-162` 把 `viewInstanceId` 直接当 `viewTypeId` 查目录，`ViewDescriptor.cs:49` 的工厂是 `Func<ViewInstance>` 无参。多实例需要：

- **分配器**：`Allocate(viewTypeId)` 返回唯一实例 ID。单实例视图返回 type ID 本身（与现状一致）；多实例返回 `trace#2`、`trace#3`…
- **工厂签名**：`Func<ViewInstance>` → `Func<string, ViewInstance>`，接收实例 ID 以便按实例建 VM。
- **实例元数据**：`trace#2` 是**不透明持久化 ID**，类型归属由控制器/分配器的显式映射维护，**不得靠字符串前缀临时猜类型**。所有「按 ID 查目录」的地方改为「先查实例元数据得 typeId，再查目录」。

**2c 落地形态（2026-12-01）**：

- 分配器为 `Workspace/Docking/ViewInstanceAllocator.cs`，方法名按项目习惯：`TryAllocate`（不是 `Allocate`，失败要带拒绝原因）、`Adopt`（恢复路径登记）、`Release`、`Reset`、`TryResolve`、`LiveCount`、`Snapshot`。上限常量 `DefaultMaxInstances = 4`。
- 控制器 `WorkspaceViewController` 内建分配器并转发：`TryAddInstance` / `AdoptInstance` / `ReleaseInstance` / `ResetInstances` / `ResolveTypeId` / `TryGetOrdinal` / `Allocations`。
- **持久化载体**：`LayoutStateDto` 新增 `instanceTypes` 字段（`InstanceTypeMap.Serialize/Deserialize`），记录 `{id, type, ordinal}` 三元组。**这是对 §3.4 末段「`LayoutStateStore` 只保存 `DockLayoutJson`」的事实更新**——它现在多存了一个映射字段，但仍不解释停靠树内容，仍不作为 `views[].state` 载体（§7.1 的裁决不受影响）。
- 拒绝文案：`「trace」最多 4 个实例，已达上限；请先移除一个再新建`，由 `AddTraceInstance` 写进 `shell.StatusMessage`，不是抛异常。
- 旧布局兼容：`instanceTypes` 缺失时按「instanceId == typeId」的约定回退解析（`WorkspaceViewController.ResolveTypeId`），因此 2c 之前保存的布局无需迁移。

上限语义：

- 检查上限与预留 ID 是**原子操作**。
- 工厂失败后释放预留，不占名额。
- 恢复已有 `trace#4` 后，新实例不得分到冲突 ID。
- 上限按**当前活动实例数**判断，不按历史最大序号。
- 第 5 个实例的拒绝结果要能直接给菜单显示（明确原因），不只是泛化异常文本。

**改工厂签名的既有测试影响**（机械迁移，不可遗漏）：`WorkspaceViewControllerTests.cs`、`ViewRegistryTests.cs`、`WorkspaceDockLayoutBuilderTests.cs`。

### 3.4 布局恢复按实例解析（2c）

**这是 2c 最容易翻车的点：当前恢复链路多处假定 `instanceId == typeId`，`trace#2` 会在重启时被静默删除。**

| 位置 | 现状 | 后果 |
|---|---|---|
| `AppShell.xaml.cs:312-321` `PruneRestoredViewsOutsideCatalog` | `_viewRegistry.TryGet(id, out _)` 直接按实例 ID 查目录 | `trace#2` 查不到 → `model.Close("trace#2")` |
| `:338-368` `UnionMissingDockedViews` | 按 descriptor 的 `ViewTypeId` 补缺失视图 | 只补回一个 `trace` |
| `:745-756` 标题解析 | 按实例 ID 查目录 | 多实例标题解析失败 |
| `:865-915` 锚点激活 | 按 typeId 回写 Tab 下标 | 无法识别活动 Trace 实例 |
| `:919-927` 激活入口 | 先按 typeId 查目录 | 同上 |

必须建立显式的 **instanceId → descriptor/typeId** 解析，贯穿 Materialize、恢复、标题、激活、关闭和快捷键。**这是「多实例重启后实例还在」的唯一保证**，不是可选优化。

**2c 落地（2026-12-01）：上表五处已全部改造，另发现两处上表未列、但不补就仍会复活 `trace` 的：**

| 位置 | 症状 | 修法 |
|---|---|---|
| `FirstVisibleMainViewId`（启动兜底） | 只按 `MainTabs` 的类型 ID 返回，无保存布局时启动兜底凭空建出 `trace` | 先扫停靠树里已存在的实例，类型匹配即用该实例 ID |
| `ActivateMainView`（主标签索引桥接） | 收「实例 ID 或类型 ID」，`SelectedMainTabIndex=0` 按类型 ID 调它，同样凭空建 `trace` | 新增 `ResolveInstanceForActivation`：实例 ID 直通；类型 ID 先找同类型已存在的可锚定项（优先可见），找不到才交类型 ID 给 `Materialize` |

这两处是「用户移除过基础实例」这一具体场景才暴露的：`trace` 不在树里，但类型 ID 仍在 `MainTabs` 里，任何按类型 ID 的兜底都会把它造回来。测试 `Union_Does_Not_Resurrect_The_Base_Trace_When_A_Secondary_Instance_Is_Present` 钉住。

另：`AdoptPersistedInstances` 必须 **先 `Reset()` 再 adopt**。`InitializeDockShell` 会先为默认骨架登记一批实例，快照随后整棵树替换它；不清空就留下「分配器里有、树里没有」的幽灵实例，保存时写回盘上、下次启动被并集复活。

`LayoutStateStore` 只保存 `DockLayoutJson` 字符串、不解释 ID，可继续作为骨架快照载体。但 §7 要求的每实例过滤/高亮/MaxRows/滚动、Signal 搜索/Plot/窗口秒数，当前**没有任何 `views[].state` 承载**——2c 必须明确这些是「本批实现」还是「显式批次缺口」，不得声称工作区往返已覆盖。

**2c 更新（2026-12-01）**：`LayoutStateDto` 新增 `instanceTypes` 字段（实例 ID → 类型/序号映射，见 §3.3）。它仍不解释停靠树内容、仍不是 `views[].state` 载体，所以本节「每实例展示状态无载体」的判断不变；§7.1 裁决 B 仍然成立。

### 3.5 快捷键按活动实例分派（2c）

`ShortcutFlow.cs:38,51,59,69` 的 `ToggleTracePause`/`ClearTraceFrames`/`ExportTraceCsv` 固定操作 `_traceViewModel` 字段（`AppShellViewModel.cs:121`），判据是 `SelectedMainTabIndex == TraceTabIndex`。

多实例下 Ctrl+P/L/E 会作用在第一个 Trace 上，无论用户在看哪个。必须改为按**活动 `viewInstanceId`** 分派到该实例的 VM。总 spec §4.3「活动 `viewInstanceId` 供快捷键按稳定 ID 和能力分派，不再用 Tab 下标判断活动页面」即指此。

**2c 落地（2026-12-01）**：`AppShellViewModel` 新增 `ActiveTraceInstanceId` 与 `SetActiveTraceInstance(instanceId, vm)`；`ShortcutFlow` 的 `ActiveTrace` 用 `_activeTraceReported` 标志区分两种来源——

- **已上报**（壳已激活过某个 Trace 实例）→ 用上报的 VM，**即使主标签不在 Trace 上**；
- **未上报**（启动后还没点过任何 Trace）→ 回退到旧的 `SelectedMainTabIndex == TraceTabIndex` 判据。

后者的必要性：`AppShellShortcutTests` 里有一批用例只设 `SelectedMainTabIndex` 不设活动实例，直接改成「必须有上报值」会让它们全红，而那些用例测的是标签门控本身。代价是存在一个短暂的双判据窗口，测试 `Before_Any_Report_The_Tab_Gate_Still_Applies` 与 `Reported_Null_Disables_Trace_Shortcuts_Even_On_The_Trace_Tab` 共同钉住两种状态。

### 3.6 隐藏与移除的区分（2c）

子 spec §3.2 写「Hide 不注销，UserClose 才注销」，但当前代码**没有可执行的 UserClose 入口**：

- `AvalonDockWorkspaceHost.cs:181-195` 禁用了承载库自己的 Close/Hide。
- `AppShell.xaml.cs:986-993` 的关闭策略是实例 ID switch，未知多实例落默认 `Hide`。
- `:995-1000` 的 `DomainStop` 是无参占位。

必须明确两个语义不同的动作：

| 动作 | 实例状态 | 订阅 | 布局位置 | 触发 |
|---|---|---|---|---|
| **隐藏** | `Hidden` | 保留（继续收帧） | 保留（可唤回） | 关闭按钮的默认行为 |
| **从工作区移除** | `Removed` | **注销** frame sink / decoded sink / J1939 sink / publisher / `DbcLoaded` 事件 | 不占 | 显式「移除」命令或「关闭全部」 |

**移除后的资源释放是必须的**，否则旧实例继续收帧、继续占内存，且 `DbcLoaded` 事件持有引用导致无法回收。

**2c 落地（2026-12-01）**：入口是两个菜单项「新建追踪 / 移除追踪」（`AddTraceInstanceCommand` / `RemoveActiveTraceInstanceCommand`），移除走 `TryClose(id, confirm, ViewClosePolicy.Remove())`。`AppShell.OnViewInstanceRemoved` 按**类型**分派清理，不是按实例 ID switch：

1. 释放该实例的 `TraceSelectionPublisher`；
2. `TraceViewModel.DetachDbc()`（`DbcLoaded` 退订）；
3. `TraceInstanceHub.Unregister(vm)`（frame sink + decoded sink + J1939 sink 一并注销）；
4. 若被移除的是活动实例，清空 `ActiveTraceInstanceId`；
5. `WorkspaceViewController` 释放分配器名额（`ReleaseInstance`）。

`DbcBindingFlow.DetachDbc` 的实现约束：**只退订、不清 `_dbcService` 字段**。清空会让 `RefreshDbcMessageNames` 因空引用提前返回，于是「退订」与「不退订」观察结果相同，测试就成了空转——反向验证时删掉 `-=` 那行仍会绿。保留引用后，删掉 `-=` 会看到 `DbcMessageNames` 仍含 `M1`（红），证明测试钉的是退订行为。

### 3.7 入口基线的复合入口（2a）

拆分后 `signal.graphics` 是独立视图，但三处旧入口当前只指向 `view:signal.data`，拆分会让绘图工具条、曲线导出、统计**失去旧入口**：

| 入口 | 基线位置 | 现指向 |
|---|---|---|
| `cmd:ShowSignals` | entry-map :235-241 | `view:signal.data` |
| `key:Control+Shift+D2` | entry-map :458-461 | `view:signal.data` |
| `righttab:信号` | entry-map :548-551 | `view:signal.data` |

处理：三处改为**同时打开 `signal.data` + `signal.graphics`**（多目标激活），并新增 `signal.graphics` 独立菜单项供单独打开。不能只把 `currentLocation` 改成 data 就宣称迁移完成——那只是 ID 稳定，不是功能可达。

多目标激活需要在 `WorkspaceViewController` 增加「按类型 ID 打开全部匹配视图」的能力，与单实例 `Activate` 并存。

**2a 实施时的修正（2026-11-30）：`righttab:信号` 不适用多目标激活。** 上表把三处并列，但第三处的
语义已经变了——右栏 `TabControl` 在第 1 批被删除，`signal.data` 现在是一个**独立的停靠标签**。
用户点「信号数据」标签表达的是「我要看数据」，不是「我要打开信号功能」；此时强行弹出曲线视图
违背用户意图，且会把 Data 挤到后台（两者同属一个标签组）。因此：

- `cmd:ShowSignals`、`key:Control+Shift+D2` → 多目标（已实现，`ShowSignals` 先 graphics 后 data）。
- `righttab:信号` → 单目标 `view:signal.data`（点标签只激活该视图），基线 `verification` 保持
  `AppShellViewModelTests`，语义由 `MainTabs_RightTabs_ExposeExpectedHeaders` 与
  `ShowSignalsCommand_Selects_RightTab1` 共同覆盖。
- 曲线视图的可达性由两条路径保证：复合入口（同时打开）与独立菜单项「信号曲线」（单独打开）。

这条修正只改语义说明，不改基线数据——`righttab:信号` 的 `newLocation` 本来就是 `view:signal.data`，
现在它是准确的，不再是"假装迁移完成"。

**入口基线的 schema 缺口（2a 必须裁决）**：`WorkspaceEntry.NewLocation` 是单个字符串，无法表达「一个入口打开两个视图」。现有测试 `Migrated_Entries_Record_Their_Target_As_Current_Location` 要求 `CurrentLocation == NewLocation`，`Every_View_Location_In_The_Entry_Map_Exists_In_The_View_Catalog` 按 `newLocation["view:".Length..].Split('#')[0]` 解析视图 ID——两者都会因多目标写法而红。二选一：

- **A**：`newLocation` 保持 `view:signal.data`，`verification` 改为断言「两个视图都被打开」。简单，但基线读起来仍像只开 Data。
- **B**：扩展 schema 支持多目标（如 `newLocation` 允许数组），并同步改上述两个测试。表达准确，但动到已提交的基线结构。

本子 spec 不预判哪个，但**要求 2a 的计划明确选一个并写明**，不得沿用现状假装复合入口已完整迁移。

**2a 裁决（2026-11-30 实施时）：选 A。** `newLocation` 保持单字符串，基线只记主视图；复合语义由
`AppShellViewModelTests.ShowSignals_Opens_Both_Data_And_Graphics` 钉住。理由：方案 B 要动已提交的
`WorkspaceEntry.NewLocation` 类型与 4 个解析测试，收益（表达准确）不抵本批成本。代价：单看基线
`cmd:ShowSignals → view:signal.data` 会以为只开一个视图，必须连同 `verification` 指向的测试一起读。

2a 实施时同步新增一条独立入口 `cmd:ShowSignalGraphics`（`newLocation: view:signal.graphics`），
使「信号曲线」可从菜单单独打开。

### 3.8 多实例的状态归属与内存

按总 spec §5.1 的三层拆分：

| 层 | 归属 | 说明 |
|---|---|---|
| 采集流 | 应用级单例 | `TraceService`、`ChannelRouter`、`RecordService`；不随实例复制 |
| 每实例 ViewModel | `viewInstanceId` | `Entries`、过滤 spec、高亮规则、选中行、MaxRows、J1939 事件集合 |
| 每实例 View 状态 | `viewInstanceId` | `DataGrid` 滚动位置、自动跟随标志、列宽 |

- 行缓冲每实例独立，受各自 `MaxRows` 约束。内存上界 = 实例数 × MaxRows × 单行大小；4 × 50 000 行按当前 `TraceEntry` 估算约数十 MB，需在技术切片中实测并记录，超出预算则下调实例上限或 MaxRows 默认值。
- **禁止**共享 `Entries` 再用切换 `ListCollectionView.Filter` 伪装多实例——那会让两个视图的过滤互相污染，且滚动位置无法独立。

**内存实测仍是未结项（2026-12-01）。** 2c 实现了「每实例独立行缓冲」（`TraceInstanceFactory` 为每个 `trace#N` 建独立 `TraceViewModel`，`MaxRows` 默认 5 000，测试 `Two_Instances_Keep_Independent_Filters` 与 `Second_Instance_Gets_A_Fresh_Empty_Buffer` 钉住不共享），但**没有实测 4 实例在 50 000 行下的真实占用**。本节要求的「技术切片实测并记录」**未执行**：

- 当前默认 `MaxRows = 5 000`（不是 50 000），按 4 实例估算是 4 × 5 000 行，远低于上界估算的 50 000 场景。
- 用户若把四个实例都调到 50 000，实际内存未测。
- 上限仍为 4（决策 B1 未改）。若后续实测超预算，按本节降上限或降默认 `MaxRows`，不在 2c 预设。

**不得把「没实测」汇报成「内存在预算内」。**

### 3.9 移动与关闭

- 移动（Detach / 停靠 / Tab）只换承载壳，`TraceViewModel` 与 `TraceView` 实例必须 `ReferenceEquals` 保持不变（总 spec §5.3）。
- `TraceView` 的 `Loaded`/`Unloaded` 已做幂等订阅（`TraceView.xaml.cs:40-52`），移动触发 Unloaded→Loaded 时必须重连 `BatchAppended`，验收覆盖。
- `signal.graphics` / `signal.data` 任一关闭只移除该视图，不 Dispose 共享 `SignalViewModel`。

**`Loaded`/`Unloaded` 不能承担实例销毁。** 它只管 `BatchAppended` 的 UI 重订阅，不覆盖以下四项，这些必须在 §3.6 的 Remove 路径里做：

- `TraceSelectionPublisher` 的实例级退订（§6.4）
- frame sink / decoded sink / J1939 sink 注销
- `dbc.DbcLoaded` 事件退订（`DbcBindingFlow.cs:15-19` 没有对应 `-=`）
- 实例资源释放

把新增的实例级订阅挂在 `Loaded`/`Unloaded` 上，会在浮动/停回时重复订阅（一次选中广播多次），并在真正 Remove 后继续持有 VM 引用。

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
- 两个视图同时打开时，`SignalView.xaml.cs:30` 的 `CellEditEnding` / `:61` 的 `OnPlotCheckboxClick` 只挂在 Data 视图；Graphics 不重复挂载。
- 迁移后原「信号」右栏 Tab 由这两个注册视图替代；总 spec §9.1 的「Signal → Graphics/Data」映射以此为准。

#### 4.2.1 拆分文件与控件归属（2a）

现状 `SignalView.xaml` 是单个 `DockPanel`：两个 `DockPanel.Dock="Top"` 的 StackPanel（绘图工具条、搜索栏）+ 一个三行 `Grid`（DataGrid / GridSplitter / PlotView）+ 一个 `DockPanel.Dock="Bottom"` 的统计条。**拆成两个 UserControl 要动 XAML 结构，不是复制粘贴。**

| 新文件 | 迁入内容 | 原 `SignalView.xaml` 行 |
|---|---|---|
| `Views/SignalDataView.xaml` | 搜索栏（`SearchText` + `FilteredSignals.Count`） | 28-34 |
| | DataGrid（`ItemsSource=FilteredSignals`，含 Plot 勾选列与全部数据列） | 45-89 |
| | 两个空态面板（「还没有解码出信号」/「没有匹配的信号」） | 93-127 |
| `Views/SignalGraphicsView.xaml` | 绘图工具条（全部绘图/取消绘图/导出 CSV/已绘图数） | 16-26 |
| | `oxy:PlotView`（`Model={Binding ChartModel}`） | 137-139 |
| | 统计条（`ChartStatistics`） | 142-170 |
| **删除** | 三行 `Grid` 的行定义 | 36-41 |
| | 表图之间的 `GridSplitter` | 129-134 |

- `SignalView.xaml` / `SignalView.xaml.cs` **删除**。两个新视图各自是 `UserControl`，由目录工厂创建。
- **两个空态面板随表格迁到 Data 侧**——它们描述的是「有没有数据行」，不是「有没有曲线」。早期草稿把 28-128 整体算作 Data 边界、把 splitter 算进 Graphics，是错的。
- Graphics 独立打开时需要一个**自己的空态**：无 `ChartModel`（未注入 chart VM）或「尚未选择信号绘图」。这条是新增，不是迁移。
- 两个视图共享 `shell.SignalViewModel` 单例（`WorkspaceViewCatalog.cs:65` 的引用保留），**不要为了拆视图拆掉这个单例引用**。
- Data 未打开时，Graphics 的「全部绘图 / 导出 CSV / 统计」仍须可操作——它们只依赖 `SignalViewModel`，不依赖 Data 视图存在。

#### 4.2.2 测试迁移（2a）

`SignalViewLayoutTests.cs` 按文件路径加载 `SignalView.xaml`（`LoadXaml()` 拼 `Views/SignalView.xaml`），拆分后必须改为加载 `SignalDataView.xaml`，并新增：

- Graphics 侧的空态与工具条可见性测试
- 两个视图共享同一 `SignalViewModel` 实例的断言
- `SignalViewModelClickHandlerTests` 的 `OnPlotCheckboxClick` 仍挂在 Data 侧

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
| Replay 播放（写总线） | 是 | 是 | 不适用（该列是 TraceViewer，它不是 Replay） |
| Replay 暂停/走帧/seek/倍速/循环 | 是 | 是 | 是（不写总线） |
| Signal 解码显示 | 是（需 DBC + 帧） | 否 | 否 |
| Signal 绘图/导出/统计 | 是 | 否 | 否 |
| 全局 Start 启动 Trace 采集 | 是 | — | — |
| 全局 Stop | 停采集/停回放（Pause 保留游标） | 同左 | — |

写守卫规则：

> **2026-12-01 更新（决策 C）**：本节三条随 **3a-2 搁置**。原第一条把「TraceViewer 打开文件」当成 Replay 的拒绝条件，是旧「全局离线模式」模型的残留，与总 spec §7.3「Replay 是独立受控写总线任务，连接状态下用户显式启动仍允许写」及 §13.2#13「连接状态下显式 Replay 写总线作为对照通过」直接矛盾。上表对应行已改。本节保留原文供 3a-2 解冻时参考，**当前无批次认领，实施时不得按它做**。

- ~~Replay 写总线按调用上下文判定：`IReplayService.Play` 前检查「当前是否处于离线只读上下文」。~~ 离线只读上下文来自**该视图自己的数据来源**，不是全局开关。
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

### 6.4 WorkspaceContext 的实现形态（2b）

总 spec §4.3 定义了 `WorkspaceContext` 的职责，仓库里**没有任何实现**（2026-11-30 复核：App 与 App.Tests 均无该类型）。2b 建立最小可用版本。

#### 依赖方向（硬约束）

`TraceViewModel` 与 `SignalViewModel` **不得引用 `WorkspaceContext`**。工作台概念塞进领域 VM 会让 VM 无法脱离工作台单独测试，也违反总 spec §4.3「Context 不拥有数据来源」。

采用适配器：VM 只暴露选中变化，适配器在**组合根**订阅并转发。

```
Workspace/Context/
  WorkspaceContext.cs            纯广播：SelectedEvidenceChanged / TimeCursorChanged
                                 + 联动组订阅表 + unresolved 集合
                                 + 实例移除事件（由 WorkspaceViewController 触发，见缺口表）
  EvidenceRef.cs                 证据引用值对象（sourceId + fingerprint + channelId
                                 + timestamp + frameRef/signalRef）
  TraceSelectionPublisher.cs     订阅 TraceViewModel.SelectedEntry → context
  SignalSelectionPublisher.cs    订阅 SignalViewModel.SelectedSignalKey → context
                                 ★ 不是 SelectedSignalEntry——行对象每 33 ms 换新
  EvidenceLocator.cs             反向：context.SelectedEvidenceChanged → 对方 VM 定位
```

**选中属性的类型由数据流决定，不能自由选：**

| 侧 | 选中属性 | 类型 | 为什么 |
|---|---|---|---|
| Trace | `SelectedEntry` | `TraceEntry?` **引用** | `Entries` 是 FIFO 集合，行对象入列后不变；引用可长期持有，淘汰时由 `MarkEvicted` 判定 |
| Signal | `SelectedSignalKey` | `(string Message, string Signal)?` **键** | `Upsert` 每 33 ms 用 `Latest[i] = newEntry` 整个替换；持有引用会在下一 drain 后指向已脱离集合的孤儿对象 |

两侧不对称是**事实决定的**，不是风格不一致。把 Signal 侧也做成引用类型，选中状态会在 33 ms 后指向一个不在 `Latest` 里的对象——`DataGrid.SelectedItem` 会显示为空，用户看到「刚点的行自己掉选了」。

#### 2b 必须先补的数据缺口

下表于 2026-12-01 逐条回源码复核（2a 落地后）。**带 ★ 的三项是设计前提错误，2b 的计划必须按修正后的写法做，照原稿写会做出跑不通的东西。**

| 缺口 | 现状（回源码核实） | 2b 要加 |
|---|---|---|
| Trace 选中不进 VM | `TraceView.xaml.cs:82,88,99,128` 直接读写 `TraceGrid.SelectedItem`，`TraceViewModel` 无该属性 | `TraceViewModel.SelectedEntry` + 变化通知 |
| Signal 选中不进 VM | `SignalDataView.xaml` 的 DataGrid 无行选中绑定；`SignalViewModel` 无选中属性 | 行选中属性 + 变化通知 |
| ★ Signal 证据元数据缺失 | `SignalEntry` 只有 `Message`/`Signal`/`Raw`/`Physical`/`Unit`/`ValueTableName`/`IsSelected`，无 channel / 帧时间戳 / frameRef。`ApplyFrame(CanFrame frame, Message msg)` **手里有** `frame.Channel`、`frame.Timestamp`、`frame.Id`，却全部丢弃 | **改数据流**：`ApplyFrame` 把 channel / timestamp / id 写进 entry。早期草稿写「由 `SignalViewModel` 在选中时从当前帧补齐」是**错的**——`SignalViewModel` 里没有「当前帧」这个概念，帧在 `ApplyFrame` 里就被降解成 `SignalEntry` 了 |
| ★ Signal 行身份不稳定 | `FrameIngestFlow.Upsert` 每次 drain（33 ms）执行 `Latest[i] = entry`（**整个对象替换成新的**） | 选中态与证据**只能存 `(Message, Signal)` 键**，**不得持有 `SignalEntry` 引用**——33 ms 后即悬空。早期草稿的 `SelectedSignalEntry` 若实现成引用类型，是错的 |
| ★★ **搜索过滤生效时每 33 ms 全量重建表格** | `ApplyFilter` 的节流第三条件是 `FilteredSignals.Count == Latest.Count`（`FilterFlow.cs:44`）。**只要搜索过滤掉任何一行，这个条件永远为假**，节流完全失效——实时采集时每 drain（33 ms）执行一次 `Clear()` + 全量重加。`DataGrid.SelectedItem` 因此每 33 ms 被清空一次 | **这是 2b 的头号阻塞，必须先修数据流**。**2026-12-01 实测修正**：原定的「改成只发 `Replace`」不够——`DataGrid` 在**被选中的那一行对象**发生 `Replace` 时同样清空 `SelectedItem`（替换未选中行才保留）。真正的修法是**行对象跨 drain 稳定**：`Upsert` 原地改值 + 逐字段 `PropertyChanged`，`ApplyFilter` 键序未变时不发任何集合事件、纯追加时只 `Add`、只有删行/顺序变化才 `Reset`。**不修则行选中在搜索过滤下永远稳不住**——用户点一行，33 ms 后视觉选中消失，§9.2#3 的「在 Signal 选中一行」根本做不到。既有缺陷（2a 前就有），但 2a 前没有行选中语义所以没暴露；2b 引入行选中即成为验收阻塞 |
| ★ Trace 侧无消息名 | `TraceEntry` 只有 `CanId Id`，没有 DBC 消息名；`TraceViewModel._dbcService` 是 private | Trace→Signal 定位需 `CanId` → DBC 查 `Message` → 信号名列表。须在 VM 上暴露只读查询或投影，不能让适配器直接摸 `_dbcService` |
| 实时会话无标识 | 全仓库无 `SessionId`/`SourceId`。§6.3 要求 `sourceId = 实时会话标识`，但**这个东西不存在** | 2b 需在连接建立时生成会话标识（如 `Guid`），或在 `WorkspaceContext` 里定义「同一连接 = 同一 sourceId」的判定。不得用 `channelId` 冒充——多通道共属一个会话 |
| 回环抑制 | 无 | `EvidenceLocator` 写选中属性时不得再次发布 |
| 实例销毁无事件 | `WorkspaceViewController` 有 `Removed` 状态，但**没有「实例已移除」事件**。`TryClose` 只改内部字典 | 发布者的 `Dispose` 需要触发点。2b 须在控制器（或宿主适配器）加实例移除事件；否则「Remove 后证据进 unresolved」没有挂载点 |

**没有前四项，§13.2#3 的双向定位做不完整**——只能单向广播一个对象，不能双向定位。

**DBC 未加载时 Trace→Signal 不可判定**：`TraceEntry` 没有消息名，DBC 未加载时 `CanId` 无法映射到 `Message`，定位无法完成。这不是「没找到信号」，是「不知道要找什么」——须按 §8 的错误表处理（已补），不得静默不定位。

#### 定位失败的两个层级，不得混用（2026-12-01 补）

`unresolved` 是**源级**状态（§7.1：源卸载/文件删除）。定位失败大多数情况下是**帧级或行级**的，不是源级。把帧级失败写成 `unresolved` 会让同源的全部合法证据一起失效——用户选中的其它帧明明好好的，却因为这一帧找不到而全部标成失效。

| 层级 | 情形 | 处置 |
|---|---|---|
| **源级** | 会话断开、文件被删、源被替换 | 进 `unresolved`（§7.1 语义），影响该 `sourceId` 的**全部**证据 |
| **帧级** | DBC 未加载；`CanId` 不在 DBC 中；命中的报文没有任何信号；目标帧已被 `MaxRows` 淘汰；目标帧尚未进入 Trace 窗口 | **不进** `unresolved`。给出该帧专属的原因，其它证据不受影响 |
| **行级** | Signal 侧找不到该行：被搜索过滤掉、被 `Reset` 清掉、DBC 换了导致该信号不存在、**该行还没解码出来**（帧刚到、drain 还没跑） | **不进** `unresolved`。给出该行专属的原因 |

**同一档内的不同情形也要文案不同。** 「帧还没到」和「帧被淘汰了」对用户是两个完全不同的处境——前者等一会儿就有，后者等多久都没有。合并成一句「找不到」等于没说。同理「行被过滤掉」和「行还没解码出来」也不能合并。§8 的空态区分原则在这里同样适用。

帧级/行级失败需要一个**独立的失败原因通道**，不能借用 `unresolved`。最小形态：`WorkspaceContext` 暴露 `LastLocateFailure`（`string?`，可空表示上次定位成功）与 `LocateFailureChanged` 事件；UI 在定位目标视图的页头显示该文案。**不得**用「什么都不发生」冒充成功——那正是 §8 反复禁止的静默。

**`LastLocateFailure` 的生命周期跟着「当前选中」走，不跟着「上一次操作」走。** 选中被清空（`Clear` / 右键空白区 / `Reset`）时一并清掉——它描述的是「为什么这条选中没定位成功」，选中没了就失去所指。成功定位（包括短路命中同一个已选中行）也要清，否则会卡在上一次的失败文案上。

**同一帧可能同时有多个失败原因**（例如 DBC 未加载且目标行被过滤）。按上表自上而下取第一个可判定的：源级 > 帧级 > 行级。这是「说清楚最根本的那个原因」，不是「全列出来」。

#### 源失效时证据保留，不清空（2026-12-01 裁决）

源被标 `unresolved` 后，`SelectedEvidence` **保留原引用，不清空**。

理由：§7.1 的原文是「共享选中**停止跟随**……原始引用保留到用户重新定位或明确移除」。停止跟随说的是「不要再拿它去定位」，不是「把它忘掉」。证据本身仍是一条合法记录——用户可能正想看到「我上次选的是哪一帧，为什么现在定位不了了」。清空反而让用户失去追查的线索。

落地要求：

- `MarkUnresolved(sourceId)` **不动** `SelectedEvidence`。
- 定位器（`EvidenceLocator`）收到属于 unresolved 源的证据时直接跳过，**不定位、不产生帧级失败**（`LastLocateFailure` 保持原值）。
- 视图层据此把该证据显示为「失效」样式（灰显/带失效标记），但内容仍在。
- 用户重新选中别的证据、或显式清空选中时，它才被替换/清掉。

**不得**把「停止跟随」实现成「静默丢弃」——那会让用户看到选中突然消失却没有任何解释。

#### 生命周期契约（2b 建立，2c 复用）

发布者订阅必须在**实例销毁**时退订，**不得挂在 `Loaded`/`Unloaded` 上**：

- AvalonDock 的浮动/停回会触发多次 `Unloaded → Loaded`（`TraceView.xaml.cs:40-52` 的 `BatchAppended` 幂等重订阅正为此）。
- 若发布者也挂同一生命周期，一次用户选中会广播多次，并触发多轮定位。
- 2b 先建 `IDisposable` 边界（发布者/定位器实现 `Dispose`），2c 的 Remove 生命周期直接复用。

#### 证据清除语义

**Trace 侧与 Signal 侧的触发条件不同，不得照搬。** `SignalViewModel.Latest` 是 upsert（每 `(Message,Signal)` 只留一行），没有 FIFO 淘汰；`TraceViewModel.Entries` 才是 FIFO。

| 场景 | Trace 侧 | Signal 侧 |
|---|---|---|
| 行被 FIFO 淘汰（`MaxRows`） | 帧级失败（不进 `unresolved`），不自动改选 | **不适用**——Signal 表无 FIFO |
| 行被搜索过滤移出 `FilteredSignals` | 不适用 | 行级失败（不进 `unresolved`），但**选中键保留**：清空搜索后同一行回来仍应处于选中态 |
| `Clear` 清空 | **必须发一次「无选中」**，见下 | 同左 |
| `Reset`（换 DBC） | 不适用 | 同 `Clear` |
| 视图 Hide | 证据保留（实例还在，可唤回） | 同左 |
| 视图 Remove | 证据进 `unresolved` | 同左 |
| 源卸载/文件删除 | 进 `unresolved`，不自动换主源（§7.1） | 同左 |

**`Clear` 时必须主动广播「无选中」，不能靠 `SelectedEntry` 变 null 后发布者静默 `return`。**

这是 2b 的一个具体陷阱：`TraceViewModel.Clear()` 会清空 `Entries`，视图的 `DataGrid.SelectedItem` 随之变 null，`SelectionChanged` 触发，`SelectedEntry` 变成 null。若发布者写成

```csharp
if (_vm.SelectedEntry is not { } entry) return;   // ← 错
```

则 context 里**上一条证据原样留着**，Signal 侧仍显示已定位，但 Trace 侧已经没有选中了——两边脱节，且用户无从察觉。正确做法是 null 也广播（发一条「无选中」通知），由 context 清空 `SelectedEvidence`，定位器据此清空对方的选中。

同一陷阱还出现在**右键空白区/表头**：`TraceView.xaml.cs:88` 在那里执行 `TraceGrid.SelectedItem = null`（防止右键菜单误作用于上一行）。这是既有行为，不改；但发布者必须正确处理 null，否则用户右键一下空白区就把两边状态搞散。

#### sourceId 与 viewInstanceId 的区别

- `sourceId` 是**证据来源**的标识（实时会话 ID 或文件指纹）。
- `viewInstanceId` 是**发布者**的标识（哪个视图实例发的）。
- 二者不得混用。多实例下两个 Trace 订阅同一实时流，`sourceId` 相同而 `viewInstanceId` 不同——这正是「同一帧在两个视图里都是合法证据」的表达方式。

**`sourceId` 当前不存在，2b 必须先造出来。** 全仓库无实时会话标识（`TraceService` 也没有）。
落地方式二选一，写进 2b 计划：

- **A（推荐）**：连接建立时由 `WorkspaceContext` 生成一个会话 `Guid`，该连接的整个生命周期内不变；
  断连重连产生新 `sourceId`，旧证据因此进 `unresolved`（符合 §7.1 的「源卸载」语义）。
- **B**：`sourceId` = `(通道集合 + 连接建立时间)` 的确定性哈希。好处是重启后可重建，坏处是
  同机同通道重连会被误判为同一会话。

**不得用 `channelId` 冒充 `sourceId`**——一个会话可跨多个通道，用通道 ID 会让同一会话的不同通道
被当成不同源，多通道联动直接失效。

## 7. 持久化边界

> **2c 之后的实际状态（2026-12-01）**：下表是**目标形态**，不是当前实现。当前 `LayoutStateStore`
> 只落盘 `DockLayoutJson` + `instanceTypes` 两个字段；表中所有标「工作区 `views[].state`」的行
> **都没有载体**。缺口已在 §7.1 裁决 B 中显式记录。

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

### 7.1 每实例状态当前无载体（2c 必须裁决）

上表「Trace 每实例过滤/高亮/MaxRows/滚动 → 工作区 `views[].state`」「Signal 搜索/Plot/窗口秒数 → `views[].state`」两行，**当前没有任何实现**：

- 骨架批次（第 1 批）只做 `LayoutStateDto.DockLayoutJson` 这一个字段，保存的是停靠树形状。
- 仓库中不存在 `views[].state` 的读写路径（2026-11-30 复核）。
- 因此「工作区往返…每实例展示状态序列化后恢复一致」这条要求，在 2c 范围内**无法成立**。

> **编号注（2026-12-01）**：本段早期版本三处写作「§9.1#7」，指的是当时 §9.1 里「工作区往返」那条。2b 收紧时 §9.1 按批重排，**#7 现在是「Trace 选中帧 → Signal 定位」**，与持久化无关。原文的编号引用已失效，改为按内容指代。§9.1 现行 #17–25 是 2c 条目，其中**没有任何一条**要求每实例展示状态持久化。

2c 必须在计划里二选一并写明：

- **A**：本批实现每实例展示状态的持久化（需新增 `views[].state` 载体，工作量不小）。
- **B**：显式记为工作区文件批次的缺口，2c 只保证「实例存在与布局位置恢复」，不保证「过滤/滚动恢复」。

**不得**把「实例恢复了但过滤丢了」汇报成「工作区往返通过」。

**2c 裁决（2026-12-01）：选 B。** 2c 只保证「实例存在 + 布局位置恢复」，每实例过滤/高亮/MaxRows/滚动/搜索/Plot 的持久化**显式记为工作区文件批次缺口**（§9.1 末的「后续批」清单已收录）。

理由：`views[].state` 载体在全仓库不存在，`LayoutStateDto` 在 2c 前只有 `DockLayoutJson`。造载体等于先设计版本化工作区文件 schema，那是工作区文件批次的本职。2c 的核心价值是「多实例不串数据」，B 能把它验完整。

代价：用户重启后要重设过滤。属于**已知、可见、可后续补齐**的缺口，不是静默丢失——验收时不得声称「工作区往返通过」。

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
| 多实例恢复时目录不认实例 ID | **不得静默 `Close`**；按 instanceId→typeId 解析后恢复，解析失败才降级并留日志 |
| 移除视图后订阅未退订 | 视为缺陷：旧实例继续收帧/占内存，必须修，不得当已知限制 |
| 证据指向已淘汰行 | **帧级失败**（不进 `unresolved`），不自动改选其它行，不显示为当前真值。2026-12-01 与 §6.4 对齐 |
| Trace 选中帧但 DBC 未加载 | 无法把 `CanId` 映射到信号行。显示「未加载 DBC，无法定位信号」并给出加载入口，**不静默不定位**、不假装「没有对应信号」 |
| Trace 选中帧的 `CanId` 不在 DBC 中 | 显示「该报文不在当前 DBC 中」，区别于上一条（DBC 有但没这个 ID） |
| Signal 选中行在 Trace 中已不在窗口内 | **帧级失败**（不进 `unresolved`）并说明「原帧已被 `MaxRows` 淘汰」，**不滚动到错误的近似帧**。2026-12-01 与 §6.4 对齐 |
| 回放文件缺失/损坏 | 明确错误 + 保留当前已加载内容，不置为「已加载」 |
| 回放中关闭视图 | 确认停止；取消则视图保留、播放继续 |
| 离线只读下播放 | 服务层拒绝并提示原因，不静默失败 |
| 源删除后证据 | `unresolved`，显示缺失原因，不自动换源 |
| Signal 无 DBC / 无帧 | 空态区分「未加载 DBC」与「尚未收到帧」 |
| 全局 Stop 部分失败 | 显示各项真实结果，不回滚成「全部仍在运行」 |

## 9. 验收

### 9.1 单元 / 集成（进程内，可自动化）

按批次分组。每项标注它归哪一批——**未完成批次的项不得计入「已通过」**。

**2a — Signal 拆分**

1. 拆分后 `signal.data` 与 `signal.graphics` 共享**同一** `SignalViewModel` 实例（`ReferenceEquals`）。
2. `signal.data` 勾选 Plot 后 `signal.graphics` 的 `ChartModel` 新增 series。
3. Data 侧两个空态（无信号 / 搜索无命中）随表格迁移，仍与 DataGrid 同格叠放且排在表格之后。
4. Graphics 独立打开时显示自己的提示，且**两种情形文案不同**：
   - 有 chart VM、未勾选任何信号 → 「还没有选择要绘制的信号」+ 指引去 Data 勾 Plot；
   - 未注入 chart VM → 「绘图组件不可用」（工具条与曲线都不可用，不能只留空白）。
   两条空态互斥（`HasChart` 一真一假），不会同时出现。
5. **两处**复合入口（`cmd:ShowSignals`、`key:Control+Shift+D2`）各打开两个视图。
   `righttab:信号` 只打开 `signal.data`——理由见 §3.7 的 2a 修正（点标签表达「看数据」，
   强行弹曲线会把 Data 挤到后台）。曲线可达性由复合入口与独立菜单项「信号曲线」保证。
6. 原 `SignalViewLayoutTests` 的**三条**断言逐条迁入 `SignalDataViewLayoutTests`
   （`Empty_State_Panels_Overlay_The_Grid` → `Data_View_Keeps_Both_Empty_States`，
   另两条同名保留），不是重写；Graphics 侧另建 `SignalGraphicsViewLayoutTests`
   覆盖工具条、曲线、统计模板与自身空态。

**2b — 共享上下文与双向定位**

7. Trace 选中帧 → context 广播 → Signal 定位到对应信号行。
   **定位按 `(MessageName, SignalName)` 键**，不是对象引用（§6.4 的 ★ 行）。
8. Signal 选中行 → context 广播 → Trace 定位到对应帧。
   **Trace 侧定位按 `(CanId, TimestampMicroseconds, ChannelHandle)` 三元组**（`TraceEntryKey` 同构）。
9. 反向定位写 `SelectedEntry` 时**不再触发**新一轮广播（回环抑制）。
10. 发布者 `Dispose` 后不再广播；重复 `Loaded` 不产生重复订阅。
    **前置**：2b 须先给 `WorkspaceViewController` 加实例移除事件——当前只有 `Removed` 状态，没有事件，
    `Dispose` 无挂载点（§6.4 缺口表末行）。没有这个事件，本条无法测。
11. **帧级/行级定位失败不得写进 `unresolved`**，且每种情形文案**各不相同**
    （§6.4「定位失败的两个层级」）。以下场景**分别有测试**：
    - **帧级**（Trace 发证据，定位到 Signal）：
      - DBC 未加载；
      - `CanId` 不在 DBC 中；
      - 命中的报文没有任何信号。
    - **行级**（Trace 发证据，定位到 Signal）：
      - 目标行被搜索过滤移出 `FilteredSignals`；
      - 目标行还没解码出来（DBC 有、表格里还没有）。
    - **帧级**（Signal 发证据，反查 Trace）：
      - 目标帧尚未收到；
      - 目标帧已被 `MaxRows` 淘汰。
    - **行级**（Signal 侧自身）：行被 `Reset` 清掉。
    <br/>**注 1**：早期草稿把「选中行被 FIFO 淘汰」算进 Signal 侧，是照搬 Trace 语义——
    `SignalViewModel.Latest` 是 upsert 而非 FIFO（每 `(Message,Signal)` 只留一行），不存在淘汰。
    Trace 侧的 `MaxRows` FIFO 淘汰是上面「帧级」那条。
    <br/>**注 2**：「被过滤」与「还没解码」必须文案不同——前者用户去清搜索词，后者要等帧。
    同理「尚未收到」与「已被淘汰」：前者等等就有，后者等多久都没有。合并成一句等于没说（§8）。
12. **源级 `unresolved` 只由源卸载/删除触发**，与上一条的帧级失败严格分开：
    断开连接 → 该 sourceId 进 `unresolved`，同源全部证据失效；重连产生新 sourceId。
    `sourceId` 与 `viewInstanceId` 分别正确，互不冒充。
    **前置**：`sourceId` 目前不存在（全仓库无实时会话标识）。2b 须先定义并落地：
    同一连接 = 同一 `sourceId`，由 `WorkspaceContext` 在连接建立时生成。
    **不得用 `channelId` 冒充 `sourceId`**——一个会话可跨多个通道。
    本条只验「同一 `sourceId` 下，Trace 与 Signal 两个不同 `viewInstanceId` 的发布者各自正确」；
    两个 Trace 实例同源属 2c（本批 `trace` 仍是 `Single`，见 §3.1）。
13. **`Clear` 与右键空白区必须广播「无选中」**：`TraceViewModel.Clear()` 或
    `TraceView.xaml.cs:88` 把 `SelectedEntry` 置 null 后，context 的 `SelectedEvidence`
    **必须被清空**，对方视图的选中同时清掉。
    反向验证：把发布者写成 `if (SelectedEntry is not { } e) return;` → 红
    （context 里留着旧证据，两边脱节）。
14. **Signal 行身份跨 drain 稳定**：`Upsert` 每 33 ms 把 `Latest[i]` 换成新对象（2b 前）。
    证据与选中态以 `(Message, Signal)` 键存活，**跨 drain 仍能定位到同一逻辑行**。
    **2026-12-01 修正**：2b Task 1 之后行对象本身也稳定了（原地改值），但键仍是选中的
    正确载体——键不依赖行对象身份，对未来的多实例/重建都成立。
    反向验证：临时让实现额外持有 `_selectedEntryRef` 并在断言里检查它已不在 `Latest` 中——
    证明引用方案会失效。**不要把属性类型改成引用类型**：那会让整个 VM 编译失败，
    「编译错 = 红」不是行为验证。
15. **搜索过滤下表格不再每 33 ms 全量重建**（§6.4 的 ★★ 行，2b 的**第一个任务**）：
    `SearchText` 非空且过滤掉部分行时，连续两次 drain 之间 `FilteredSignals` **不得发 `Reset`**。
    断言方式：订阅 `FilteredSignals.CollectionChanged`，三次 `ApplyFrame` + drain 后累计
    `NotifyCollectionChangedAction.Reset` 计数为 0。
    **2026-12-01 实测修正**：这条只测「没发 Reset」，不足以证明行选中稳得住——`Replace`
    被选中的行同样清空 `SelectedItem`。因此 15 的通过条件是必要条件而非充分条件，必须配 15a。
15a. **行对象跨 drain 稳定**（新增，2026-12-01）：同一 `(Message, Signal)` 的行对象在
    连续 drain 后仍是**同一实例**，且 `FilteredSignals` 与 `Latest` 持有同一实例。
    前置事实（已固化为 `Views/DataGridRowStabilityTests.cs`）：`Clear()` 丢选中、替换被选中行丢选中、
    替换未选中行保留、行对象不变只改值 + 通知则保留。
    反向验证：把 `Upsert` 改回 `Latest[i] = entry` → 红。
    新行出现时只 `Add`、不发 `Reset` 也要单独钉（`New_Row_Is_Added_Without_Reset`）。
16. **搜索过滤下行选中跨 drain 保持**：`SelectedSignalKey` 在 10 次连续 drain 后不变，
    且 `FilteredSignals` 中仍能找到该键对应的行。
    这条是 15 + 15a 的行为侧断言——15 测「没重建」，15a 测「行对象没被换」，16 测「用户看到的那一行还在」。

**2c — Trace 多实例（2026-12-01 实施，测试名已回填）**

17. `TraceService` 扇出：两个 sink 收到同一批次；一个 sink 抛异常时另一个仍收到。
    → `TraceInstanceHubTests.Two_Sinks_Receive_The_Same_Batch`、`One_Sink_Throwing_Does_Not_Stop_The_Others`
18. 解码一次分发：两个 VM 持有同 key、不同 `TraceEntry` 引用时，两行都得到解码；一个 `Clear` 不影响另一个。
    → `DbcDecodeBackgroundServiceTests.Decoded_Text_Reaches_Every_Instance`（反向验证过：给 `CompletePendingForAll` 加 `return;` 即红）
19. 两个 `TraceViewModel` 实例过滤互不影响：实例 A 加 ID 过滤后，实例 B 的 `EntriesView.Count` 不变。
    → `AppShellDockShellTests.Two_Instances_Keep_Independent_Filters`
20. 实例上限：第 5 个 `trace` 注册被拒绝，返回明确原因；工厂失败不占名额；恢复 `trace#4` 后新实例不冲突。
    → `ViewInstanceAllocatorTests.Fifth_Instance_Is_Rejected_With_A_Reason`、`Adopted_Instance_Does_Not_Collide_With_New_Allocations`、`Releasing_Frees_A_Slot_But_Does_Not_Rewind_The_Sequence`；`WorkspaceViewControllerTests.Factory_Failure_Releases_The_Reserved_Slot`；`AppShellDockShellTests.Adding_Trace_Instances_Stops_At_The_Limit_With_A_Readable_Reason`
21. **布局恢复**：含 `trace#2` 的快照重启后实例仍在（`PruneRestoredViewsOutsideCatalog` 不得删它）。
    → `AppShellDockShellTests.Restored_Secondary_Instance_Survives_Pruning`、`Secondary_Instance_Title_Carries_The_Ordinal`、`Union_Does_Not_Resurrect_The_Base_Trace_When_A_Secondary_Instance_Is_Present`
22. **快捷键分派**：活动实例为 `trace#2` 时 Ctrl+P/L/E 作用于 `trace#2`，不作用于 `trace`。
    → `AppShellShortcutTests.Shortcuts_Target_The_Active_Trace_Instance`、`Reported_Null_Disables_Trace_Shortcuts_Even_On_The_Trace_Tab`、`Before_Any_Report_The_Tab_Gate_Still_Applies`
23. Trace 移动模拟：Detach→重新挂载后 `TraceViewModel` 与 `TraceView` 均 `ReferenceEquals`；`BatchAppended` 仍只订阅一次。
    → 既有 `Workspace/TraceMoveBenchmarkTests`、`Workspace/WorkspaceHostReferenceIdentityTests` 未回归（2c 全批回归覆盖，未新增用例）
24. Remove 生命周期：移除后 frame/decoded/J1939 sink、publisher、`DbcLoaded` 事件全部退订，实例可回收。
    → `Views/TraceMultiInstanceTests.Removed_Instance_Stops_Receiving_Frames`、`DetachDbc_Stops_Reacting_To_Dbc_Reloads`（后者反向验证过：删掉 `-=` 即红）；`AppShellDockShellTests.Removing_One_Instance_Leaves_The_Other_Untouched`、`Hiding_A_View_Keeps_Its_Publisher_Alive`
25. 导出 flush 不覆盖：多实例导出时各自拿到最新解码（按 §3.2 选定方案断言）。
    → `TraceInstanceHubTests.Register_Wires_The_Global_Decoded_Flush`（方案 B：全部实例指向同一全局 flush）

**后续批（本子 spec 不认领，记录待办）**

- Replay 写守卫（第 3 批）
- 工作区往返的每实例状态持久化（工作区文件批次）
- Replay 关闭顺序（Replay 接入批次）

**回归**：§2 列出的全部测试类不得回归。

### 9.2 真实 WPF 操作验收

按批次标注。

**2a**

1. 打开 Signal Graphics 与 Signal Data（默认同属右栏标签组，可拖成并排或浮动）；在 Data 勾选 Plot，
   Graphics 立即出现曲线；在 Graphics 导出 CSV 内容与统计一致。
   <br/>**注**：两者同属 `RightCategory`，`WorkspaceDockLayoutBuilder` 默认把它们叠成同一标签组，
   不是并排。要并排需用户手动拖动——这属 §13.2#1 的浮动/拆分操作，不在 2a 自动验收范围。
   2a 只要求：**从 Data 勾选后切到 Graphics 标签能看到曲线**（跨视图联动在切换标签后仍成立）。
2. 把 Signal Data 拖成浮动再停回；搜索文本、Plot 勾选、滚动位置均不重置（§13.2#2 的 Signal 部分）。

**2b**

3. 在 Trace 选中一帧，Signal Data 定位到对应信号行；反向在 Signal 选中一行，Trace 滚到对应帧。
   <br/>**注**：Graphics 侧**没有行选中入口**（`SignalGraphicsView.xaml` 只有工具条按钮、统计条和
   `PlotView`，`PlotView` 的 `Model` 是 `PlotModel`，未订阅鼠标事件）。「Graphics 反向定位 Trace」
   本批**做不到**——曲线点击定位需要给 OxyPlot 挂 `Series.MouseDown` / `TrackerHitResult`，
   是独立工作量。2b 的双向定位在 **Trace ↔ Signal Data** 之间完成。
   §13.2#3 的「Graphics 反向定位 Trace」子项因此**降级为待办**，需在 2b 计划里明确写出，
   不得在验收时声称「Trace↔Graphics 双向通过」。
4. 选中后关闭源视图，证据显示 `unresolved` 且不自动换源。
   <br/>**注**：当前**没有任何 UI 关闭视图入口**（`AvalonDockWorkspaceHost.ApplyLibraryGuards`
   设了 `CanClose=false` / `CanHide=false`，`AppShell` 里也没有关闭命令）。
   `WorkspaceViewController.TryClose` 只有测试在调。本条验收前须先有 UI 入口，
   或改为「在测试里调 `TryClose` 后证据进 unresolved」的进程内验收。
   <br/>**2c 后的更新（2026-12-01）**：Trace **有了** UI 关闭入口——菜单「移除追踪」走
   `TryClose(..., ViewClosePolicy.Remove())`。但本条验收的对象是 **Signal 侧**的源视图，
   Signal 仍只有 Hide、没有 Remove 入口，因此本条仍不满足「真实 WPF 操作验收」的前置，
   维持原判断。

**2c**

5. 空工作区添加两个 Trace，分别设不同过滤，关闭其一后另一个过滤与滚动不受影响（§13.2#9）。
6. 保存并重启：两个 Trace 实例都恢复（不是只剩一个）。
7. 在两个 Trace 间快速切换，Ctrl+P/L/E 始终作用于当前活动的那个。
8. 连续快速切换 Tab 不堆积 Dispatcher、不重复创建实例（§13.2#11 的子项）。

**以上 5–8 条全部未执行**（2026-12-01，2c 实施完成时）。进程内的对应覆盖见 §9.1#17–25，
但**进程内测试通过不等于人工冒烟通过**——第 5、7 条测的是真实滚动位置与真实快捷键，第 6 条测的是真实磁盘往返，第 8 条测的是真实 Dispatcher 队列。验收时不得混为一谈。

**明确不属本子 spec 的验收**：§13.2#12（磁盘满保存 / WebView2 降级）、#11 的浮动窗唤回、#7 的缺失资源恢复选择。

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

### 决策 C：§12.2 第 3 批的切分 → **拆为 3a-1 / 3a-2 / 3b**（2026-12-01）

总 spec §12.2 第 3 批名义上含两套机制。2026-12-01 回源码复核后判定它们互不依赖，且其中一部分缺主角，因此拆开：

| 子批 | 内容 | 状态 |
|---|---|---|
| **3a-1** | 视图级数据来源 + 顶部状态显示（实时 / 回放 / 离线只读） | **本阶段实现** |
| **3a-2** | 离线只读写守卫 | **搁置**（理由见下） |
| **3b** | 全局测量 Coordinator + 两阶段 Start/Stop + 记录武装 | **本阶段实现** |

**为什么 3a-1 不能跟着 3a-2 一起搁置：** `replay` 是**已注册的工作区视图**（`WorkspaceViewCatalog.cs:45`）。用户激活 Replay 时，顶部状态若显示「实时」就是事实错误，直接违反总 spec §6.4「顶部始终能区分实时、回放还是离线只读」。这一半有主体、有验收项（#4 的「实时/回放」区分），必须做。

**3a-2 搁置的理由（不是排期问题，是「要防的场景不存在」）：**

- §13.2#13 两句都要看。第一句「离线只读下 Send/Bench/MultiFrame/Script/UDS/XCP 写入均被服务层拒绝」与第二句「Trace 打开离线日志时，另一视图仍可写」——**两句都以「存在一个离线只读的工作区视图」为前提**。
- 但按决策 A3，Trace 只有实时来源，**从来不能打开离线日志**；`replay` 的数据来源是回放文件，它是**受控写总线任务**（总 spec §7.3），不是离线只读。
- 唯一能看离线的 `TraceViewerView` 是**独立窗口**，不在工作区目录里，且**零总线写路径**（2026-12-01 复核：`TraceViewerView.xaml` 命令只有 AddTrace/ClearCanIdFilter/SetMaster/RemoveTrace/RemoveFromWatch/SeekToReassembled；`TraceViewerViewModel` 无 `SendService` 引用；`TraceViewerService.cs:8-12` 明写 "No sink injection — frames never reach the CAN bus"）。
- 因此「离线只读写守卫」今天没有可触发的路径。造一套没人会碰的机制，等于给自己发安慰奖。
- 现有保护已覆盖一部分：`SendService` 的 `ActiveChannel` 为 null 时返回 `Result.Fail(InvalidState, "No active channel")`，不抛异常，未连接时本就不能写。

**3a-2 的解冻条件**（任一成立即可重新评估）：
1. `TraceViewerView` 接入工作台成为可停靠视图；或
2. 任何工作区视图获得「离线只读」数据来源（例如 Trace 支持打开 ASC/BLF）。

**§5 数据来源矩阵的 Replay 行同时修正**（见 §5 的 2c 后更新）：原表写「TraceViewer 打开文件时 Replay 写总线 = 服务层拒绝」，这是旧「全局离线模式」模型的残留，与总 spec §7.3「Replay 是独立受控写总线任务，连接状态下用户显式启动仍允许写」及 §13.2#13「连接状态下显式 Replay 写总线作为对照通过」直接矛盾。3a-2 搁置后该规则无批次认领，改为随 3a-2 一并搁置，并在 §5 就地标注。

**3a-1 与 3b 的范围见 §11。**

### 因此

本子 spec 的 §2–§9 在 A3/B1 下自洽。停靠库选型（总 spec §12.1）已由第 1 批完成（Dirkster.AvalonDock 5.1.0），不再是待验项。

**实施计划按批次分别写**：2a / 2b / 2c / 3a-1 + 3b 均已实施并提交。3a-2 搁置。每批各自走「计划 → 评审 → 实施 → 验收」，不得合并成一个大计划。

### 3a-1 + 3b 落地形态（2026-12-01，commit `2730999f`）

本节记录**实际落地的形状**，与 §11 的规格描述有出入处以本节为准。

| §11 的规格 | 实际落地 | 差异原因 |
|---|---|---|
| `IMeasurementParticipant` 无 `StopOrder` | **加了 `int StopOrder`** | §11.6 的 DAG 分层需要它；规格漏了这个成员，实现时必须补 |
| `StopOutcome` / `StartOutcome` 定义在 `GlobalMeasurementCoordinator.cs` | 落在 `IMeasurementParticipant.cs` | 与接口同文件，避免循环依赖 |
| 3a-1 的来源提供者接口 `IViewDataSourceProvider` | **未建**；改为 `WorkspaceViewController.ResolveDataSource(instanceId)` 集中解析 | 本批只有 2 个来源，建一套每视图实现的接口是给 3a-2 造空壳。视图目录已持有类型→视图的映射，解析集中在目录侧即可 |
| CAN 采集参与者 `HasResidualAfterStop = true` | **`HasResidualAfterStop => _hasConnectedChannel()`**（动态） | 静态 `true` 会在「未连接」时也报残余。残余的本质是「硬件还连着」，必须读连接真值 |
| `StopReport` 只有 `Outcomes` | 加了 `Cancelled` 静态实例 + `WasCancelled` 标志 | 取消若返回 `Empty`，文案是「没有需要停止的任务」——有任务却被取消时是假话（终审 M1） |
| `Faulted` 由参与者翻转推导 | **`Faulted` 早退 + 显式 `ClearFault()`** | 参与者一翻转就 `RecomputeState` 会把故障态盖掉，用户永远看不到出过故障（终审 M3） |
| §6.3「禁止新的写请求」未在 §11 展开 | **新增 `WriteGate`**，装在 `CoreSendService`（Replay / IsoTp 直接解析它，绕过装饰器），安全停止流程走 `Suspend()` 豁免 | 规格只写了这句话没写机制。闸门若装在装饰器上，Replay 与 IsoTp 两个 §2.3 点名的入口会绕过它；不给安全停止流程豁免，闸门会锁死它要保护的那次关停 |
| §11.8 顶部状态 4 项 | 实现了「采集态 + 在跑任务 + 实时/回放」；**未做**「刷写 / TesterPresent / SecOC 异常」的顶部聚合 | 那三项在既有状态栏已有常驻徽章（总 spec §2.1 要求「迁移后不得丢失」），重复搬到顶部测量文字里会产生两个真相源。属未认领的缺口，不是已实现 |

**测试**：新增 `Services/Measurement/` 下 8 个测试文件（协调器 Start/Stop/状态推导、三态汇总、写闸门、记录参与者、参与者工厂）、`Workspace/ViewDataSourceTests`、`Workspace/AvalonDockHostActiveViewTests`、`Services/MeasurementSinkClassificationTests`（Roslyn 语法树扫描全仓库 `IFrameSink` 实现，防止新增 sink 忘记分类）、`Services/ChannelConnectionCoordinatorAcquisitionTests`、`Views/RecordViewArmingTests`、`ViewModels/AppShellViewModelMeasurementTests`。

**已知遗留**（不在本批）：
- `Views.ScriptViewTests.Dirty_Marker_Is_Bound_To_A_Real_TabSpec_Property` 是**既有红测试**，与 3b 无关：断言 `AppShell.xaml` 含 `{Binding IsDirty, ...}`，实际绑定是 `{Binding (local:AnchorableDirtyState.IsDirty), ...}`；`35eafa38`（2c）改绑定时未同步改断言。
- §13.2#4 的「查看历史帧 / 回顶部实时入口」仍未做（见 §11.9）。

### 修订记录

| 日期 | 变更 | 触发 |
|---|---|---|
| 2026-11-29 | 初版草案，A3/B1 拍板 | 总 spec 第 2 轮评审 |
| 2026-11-30 | §12.2 第 2 批拆为 2a/2b/2c；扇出从 1 点修正为 3 路径 + 1 属性；新增 §3.3–§3.7、§6.4、§7.1、§4.2.1–4.2.2；验收按批分组；撤回 §13.2#12 的认领 | 回源码复核 + fable 审核（发现布局恢复按实例、快捷键固定单例、Remove 生命周期缺失、Signal 证据元数据缺失、复合入口失效五类漏项） |
| 2026-12-01 | 2b 收紧：Signal 选中改键而非引用（`Upsert` 每 33 ms 换对象）；`sourceId` 不存在需 2b 先造；`SignalGraphicsView` 无行选中入口 → #3 的 Graphics 子项不归 2b；证据清除语义按 Trace/Signal 分列；`WorkspaceViewController` 无实例移除事件 → 发布者 `Dispose` 无挂载点；补 3 条错误态（DBC 未加载 / ID 不在 DBC / 原帧已淘汰） | 2a 落地后回源码复核 |
| 2026-12-01 | **2c 落地形态回写**（本节全部为「已实施」而非「待定」）：§3.1 注册项改 Multiple；§3.2 扇出落为 `TraceInstanceHub` 单例（签名 `Task`/`batch`）、flush 裁决 **B 全局一次**；§3.3 分配器落地 + `instanceTypes` 持久化 + 旧布局回退；§3.4 补两处计划未列的复活点（`FirstVisibleMainViewId`、`ActivateMainView`）与 `Reset`-then-adopt；§3.5 `_activeTraceReported` 双判据；§3.6 移除五步清理与 `DetachDbc` 只退订约束；§7.1 裁决 **B（每实例状态留缺口）**；§9.1#17–25 回填实际测试名 | 2c 实施完成，按计划收尾检查的「spec 回写」项执行 |
| 2026-12-01 | **§12.2 第 3 批拆为 3a-1 / 3a-2 / 3b**（决策 C）；新增 §11 定义 3a-1 与 3b 的范围、契约与验收映射；3a-2 搁置并写明解冻条件。**审核后重写**：CAN 改用 `ChannelRouter` 应用层采集门 + 服务层读数（原稿只 detach `TraceService`，「仅停止显示」是假话——Signal/Stats/J1939 仍在更新）；参与者清单补全 MultiFrame/Script/HIL/TesterPresent/刷写；`StopOutcome` 改三态（原 `bool` 表达不了部分停止）；刷写由 `CanStop=false` 改为「可安全停止 + 需确认」；XCP 纳入全局 Start（原稿把 §6.2 的澄清句读成反对句）；执行顺序改 DAG（原线性顺序与 XCP 的 `BeforeStopAsync` 冲突）；Start 加幂等保护（原会截断正在录的文件）；3a 拆出 3a-1（Replay 是工作区视图，顶部状态不能对它说谎）；§5 矩阵修正 Replay 拒绝规则（与总 spec §7.3/#13 矛盾）；总 spec §12.2/§13.2 同步拆分 | 界定第 3 批时回源码复核 + 独立审核（opus，回源码核实）发现 3 Blocking / 7 Important / 5 Minor |

| 2026-12-01 | **§12.2 第 3 批拆为 3a-1 / 3a-2 / 3b**（决策 C）；新增 §11 定义 3a-1 与 3b 的范围、契约与验收映射。3a-2（离线只读写守卫）搁置并写明解冻条件 | 界定第 3 批时回源码复核，并经独立审核：原稿把 3a 整体搁置，但 Replay 是工作区视图，顶部状态不能对它说谎 |
| 2026-12-01 | **3a-1 + 3b 落地形态回写**（commit `2730999f`）：新增「落地形态」小节，列出与 §11 规格的 8 处出入（补 `StopOrder`、来源解析改集中式、残余改读连接真值、`StopReport.Cancelled`、`Faulted` 早退 + `ClearFault`、新增 `WriteGate`、顶部状态未做 3 项聚合）；状态行改为已提交；记录既有红测试 | 3b 实施完成 + 用户质疑 spec 收紧后复核，按 2c 的收尾惯例执行 |

## 11. §12.2 第 3 批 a-1 与 b — 范围与契约

> 本章定义 **3a-1**（视图级数据来源 + 顶部状态）与 **3b**（全局测量）的实现边界。
> **3a-2**（离线只读写守卫）按决策 C 搁置，不在本章。

### 11.1 目标

- **3a-1**：让「当前视图的数据来源」成为一个可读的概念，顶部状态据此区分实时 / 回放。验收总 spec §13.2#4 的「顶部状态明确」那一半。
- **3b**：把总 spec §4.4 的 `Global Measurement Coordinator` 与 §6 的 Start/Stop 规则变成可运行机制。验收 §13.2#8、#10。

### 11.2 现状事实（2026-12-01 回源码核实）

| 机制 | 现状 |
|---|---|
| `GlobalMeasurementCoordinator` | **不存在**，全仓库零引用 |
| 全局 Start/Stop UI | **不存在**；工具栏现有设备设置、SecOC 设置、通道列表、连接/断开、录制面板开关，没有全局 Start/Stop |
| 记录武装 | **不存在**；`RecordViewModel.Start()` 是手动命令，没有 opt-in 标记 |
| 两阶段 Stop | **不存在** |
| CAN 采集的应用层控制 | **不存在**；`TraceService` 是 `BackgroundService`，宿主启动即在跑 |
| 视图级数据来源 | **不存在**；没有任何视图声明自己的来源 |
| XCP 采集 Start/Stop | 存在且真实（`XcpAcquisitionPanelViewModel.StartAsync` / `StopAsync`，后者含 `BeforeStopAsync` 先停记录的契约） |
| 记录 Start/Stop | 存在且真实（`RecordService.IsRecording` 为服务真值） |
| Replay Play/Pause/Stop | 存在且真实（`IReplayService`，`Pause` 保留游标、`Stop` 归零） |
| 周期发送 / Bench / MultiFrame / HIL / TesterPresent / 刷写 停止入口 | **全部存在**（见 §11.4 清单） |
| 刷写/HIL 互斥 | 存在（`DiagnosticOperationGate`） |

### 11.3 3a-1：视图级数据来源

**位置**：`Workspace/Context/ViewDataSource.cs`（枚举 + 提供者接口），实现挂在 `WorkspaceViewController` 或各视图 VM 上。

```csharp
/// <summary>一个视图当前的数据来源。不是全局状态——同一时刻不同视图可以有不同来源。</summary>
public enum ViewDataSource
{
    /// <summary>跟随实时采集流。</summary>
    Realtime,
    /// <summary>回放已录制的文件。</summary>
    Replay,
    /// <summary>只读查看离线文件，不写总线。</summary>
    OfflineReadOnly,
}

public interface IViewDataSourceProvider
{
    /// <summary>该视图实例当前的数据来源。</summary>
    ViewDataSource DataSource { get; }

    /// <summary>来源变更（例如 Replay 从「未加载」到「已加载」）。</summary>
    event EventHandler? DataSourceChanged;
}
```

**本批的判定规则**（刻意保持最小）：

| 视图 | 来源 | 依据 |
|---|---|---|
| `replay` | `Replay` | 它是回放视图，`WorkspaceViewCatalog.cs:45` |
| 其余所有工作区视图 | `Realtime` | 目前没有其他离线来源 |

**`OfflineReadOnly` 在本批没有任何视图会返回它**——那是 3a-2 搁置的内容。枚举值先定义，是因为它属于同一个概念域；但**不得有任何代码路径返回它**，否则就是给 3a-2 造了个假实现。

**顶部状态用法**：取当前活动视图的 `DataSource`，显示「实时」或「回放」。取不到活动视图时显示「—」，不得默认成「实时」。

### 11.4 3b 组件：`GlobalMeasurementCoordinator`

**位置**：`Services/Measurement/GlobalMeasurementCoordinator.cs`，DI 单例。

**职责**：聚合各领域状态、执行两阶段 Start/Stop。**不接管任何领域内部**（总 spec §4.4：「优先调用现有公开控制面」）。

```csharp
public enum StopStatus
{
    Stopped,           // 完全停止
    PartiallyStopped,  // 主功能已停，但有残余（如硬件仍在连接）
    Failed,            // 停止失败
}

public sealed record StopOutcome(
    string ParticipantId,   // 稳定标识，不是显示名——两个「周期发送」不能混淆
    string DisplayName,
    StopStatus Status,
    string? Detail);        // 残余说明或失败原因

public sealed record StartOutcome(string ParticipantId, string DisplayName, bool Succeeded, string? Detail);

/// <summary>一个可被全局 Start/Stop 管辖的领域。</summary>
public interface IMeasurementParticipant
{
    string ParticipantId { get; }    // 稳定标识
    string DisplayName { get; }      // 显示名

    /// <summary>该领域当前是否还有可停止的活动。必须读服务真值，不得读轮询缓存。</summary>
    bool IsActive { get; }

    /// <summary>
    /// 该领域停止后是否有残余（如 CAN 硬件仍连接、ISO-TP 仍在接收）。
    /// 为 true 时汇总必须报 PartiallyStopped，不得报 Stopped。
    /// </summary>
    bool HasResidualAfterStop { get; }

    /// <summary>停止前的确认文案；null = 无需额外确认。</summary>
    string? StopConfirmation { get; }

    /// <summary>执行停止。返回真实结果，不得吞异常后报成功。</summary>
    Task<StopOutcome> StopAsync(CancellationToken ct);

    /// <summary>全局 Start 时的动作。不参与 Start 的领域返回 null（不产生 StartOutcome）。</summary>
    Task<StartOutcome?> StartAsync(CancellationToken ct);

    /// <summary>活动状态变化。协调器据此刷新 Stop 按钮可用性与任务计数。</summary>
    event EventHandler? ActiveChanged;
}
```

**为什么 `IsActive` 和 `HasResidualAfterStop` 是两个属性**（回应审核的 I4）：
- `IsActive` 表示「Stop 还有事可做」，决定按钮可用性与任务计数；
- `HasResidualAfterStop` 表示「停了之后还有什么没停」，决定汇总文字与顶部状态。

CAN 采集门关闭后 `IsActive` 为 `false`（不再向测量 sink 分发），但 `HasResidualAfterStop` 为 `true`（硬件仍连接、ISO-TP 仍接收）。这两个维度分开后，Stop 按钮不会因为硬件常连而永久可用，汇总也不会把残余报成「已停止」。

**参与者清单（本批，按审核 B2 补全）**：

| 领域 | ParticipantId | 停止入口 | HasResidualAfterStop |
|---|---|---|---|
| CAN 采集 | `acquisition.can` | §11.5 采集门 | **true**（硬件仍连接） |
| 记录 | `record` | `RecordService.StopRecording` | false |
| XCP 采集 | `xcp.acquisition` | `XcpAcquisitionPanelViewModel.StopAsync`（内含先停记录） | false |
| Replay | `replay` | **`IReplayService.Pause()`**（保留游标，§6.3 原文） | false |
| Bench 周期发送 | `bench.cyclic` | `BenchPanelViewModel.StopAllGroups` | false |
| 裸帧周期发送 | `send.cyclic` | `CyclicSendService.Stop` | false |
| DBC 周期发送 | `send.cyclic.dbc` | `CyclicDbcSendService.Stop` | false |
| J1939 周期发送 | `send.cyclic.j1939` | `J1939CyclicSendService.Stop` | false |
| MultiFrame | `send.multiframe` | `MultiFrameSendViewModel.Stop` | false |
| Script | `script` | `ScriptEngine` 停止入口 | false |
| HIL 正式运行 / 试运行 | `hil.run` / `hil.trial` | `HilViewModel.Stop` | false |
| UDS TesterPresent | `uds.testerpresent` | `SessionPanelViewModel.StopTesterPresentLoop` | false |
| 刷写 | `uds.flash` | `FlashPanelViewModel.StopAsync`（**可安全停止 + 需确认**，见下） | false |

**刷写的语义修正**（回应审核 I3）：总 spec §6.3 说「刷写不被简单强制取消；**提示用户并调用现有安全停止流程**」。因此刷写参与者：

- `IsActive` = `IsFlashing`
- `StopConfirmation` = 「刷写进行中，将调用现有安全停止流程」
- `StopAsync` 调用 `FlashPanelViewModel.StopAsync`（取消 in-flight run）
- **不是** `CanStop = false`。原稿把它写成「不可停止」，与 §6.3 相反。

### 11.5 CAN 采集的应用层控制面（本批核心裁决）

**问题**：`ChannelRouter` 同时挂着 7 个 sink（`SinkWiringService.cs:99-107`：trace / stats / dbcDecode / record / isoTp / j1939 / benchHub）。只 detach `TraceService` 一个的话，**Signal、Stats、J1939 面板会继续更新**——「仅停止显示」是假话。

**方案**：在 `ChannelRouter.OnChannelFrame`（`FrameRouting.partial.cs:34-46`，唯一扇出点）加一个**采集门**。

```csharp
// ChannelRouter 新增
/// <summary>
/// 应用层采集门。关闭时，帧不再分发给「测量类」sink，但硬件读循环不受影响。
/// 与连接状态正交：可以「已连接 + 采集门关闭」。
/// </summary>
public bool IsAcquisitionOpen { get; }

/// <summary>门开时累计分发帧数；门关时累计丢弃帧数。服务层读数，用于证明采集确已停止。</summary>
public long DeliveredWhileOpen { get; }
public long DroppedWhileClosed { get; }

/// <summary>关闭采集门：此后帧只分发给诊断类 sink（ISO-TP / 记录），不分发给测量类 sink。</summary>
public void CloseAcquisition();

/// <summary>打开采集门：恢复向全部 sink 分发。</summary>
public void OpenAcquisition();
```

**「测量类」与「诊断类」sink 的划分**：

| 类 | sink | 门关时 |
|---|---|---|
| 测量类 | `trace`、`stats`、`dbcDecode`、`j1939`、`benchHub` | **不分发** |
| 诊断类 | `isoTpAdapter`、`record` | 继续分发 |

- **ISO-TP 继续**：UDS 诊断（含刷写）必须能在「停止采集」后继续工作，否则 Stop 会把正在进行的刷写打断。
- **记录继续**：记录是用户显式开启的独立任务；全局 Stop 会通过 `record` 参与者单独停它，不由采集门代劳。若采集门也拦记录，会出现「先关记录再关采集门」的顺序依赖，反而复杂。

**为什么这个方案优于「动硬件读循环」**：

- 只改一个扇出点，不碰读循环、缓冲、重连语义；
- 暴露 `DeliveredWhileOpen` / `DroppedWhileClosed` 两个服务层读数，满足总 spec §2.3「必须新增独立于连接的采集控制面，并用服务层读数证明接收和记录确已停止」；
- `CloseAcquisition` / `OpenAcquisition` 天然可逆，恢复触发点明确（见下）。

**恢复触发点**（回应审核 B1 的死路问题）：

| 场景 | 行为 |
|---|---|
| 全局 Start | `OpenAcquisition()` |
| 用户断开后重新连接 | `OpenAcquisition()`（`ChannelConnectionCoordinator` 的 Connect 路径） |
| Trace 视图的「恢复实时」命令（若有） | `OpenAcquisition()` |

**三个触发点缺一不可**。原稿只写「恢复走 AttachSink」，但没有任何代码路径会调它，用户按 Stop 后 Trace 永久冻结。

**状态文字**（不再说「仅停止显示」）：

| 状态 | 顶部显示 |
|---|---|
| 门开、已连接 | `CAN 采集中` |
| 门关、已连接 | `CAN 应用采集已停止；硬件仍连接并接收` |
| 未连接 | `无采集源` |

**残余的诚实表达**：`acquisition.can` 参与者 `HasResidualAfterStop = true`，汇总显示「部分停止：应用采集已停止，硬件仍连接」。这满足总 spec §2.3/§4.4/§6.3 对「不得用显示暂停冒充真实控制」的要求——因为**停的是应用层采集管线**，有服务层读数证明，不是伪装。

**仍有的限制**（必须写明，不得隐去）：硬件读循环仍在跑，`DroppedWhileClosed` 会持续增长。若将来要求「Stop 后硬件真的不接收」（省电、总线静默），需重做采集层，作为独立批次立项。

### 11.6 两阶段 Stop（总 spec §6.3）

```
StopCommand
  1. 计划：收集所有 IsActive 的参与者 → StopPlan
     - 空计划 → 直接返回成功，不弹框（幂等）
  2. 确认：弹框列出将停止的任务 + 各参与者的 StopConfirmation
     - 用户取消 → **不改任何状态**，不调用任何 StopAsync，返回
  3. 执行：按依赖顺序逐个 StopAsync
  4. 汇总：三态聚合
```

**执行顺序（DAG，不是线性列表）**——回应审核 I2：

| 层 | 参与者 | 理由 |
|---|---|---|
| 1. 先停写类 | `send.*`、`bench.cyclic`、`hil.*`、`script`、`uds.flash`、`uds.testerpresent` | 停止向总线写入，避免停采集后还有写请求 |
| 2. 停回放 | `replay`（用 `Pause`，保留游标） | 回放也是写总线任务 |
| 3. 停 XCP 采集 | `xcp.acquisition` | 它内部已实现「先停记录再停采集」（`BeforeStopAsync`），**不得由协调器代劳**，否则丢尾部样本 |
| 4. 停 CAN 采集门 | `acquisition.can` | 应用层停分发 |
| 5. 最后停记录 | `record` | 前面都停完再落盘，避免文件尾部异常 |

**XCP 的特殊处理**：协调器调用 `xcp.acquisition.StopAsync()` 即可，**不单独把 XCP 的记录当成全局 `record` 参与者去停**。XCP 的 `BeforeStopAsync` 已接到 `Record.StopBeforeAcquisitionAsync`，顺序由 XCP 自己保证。全局 `record` 参与者只负责**用户手动开的记录**，不碰 XCP 的记录。

**汇总规则**：

- 全部 `Stopped` → 「已停止 N 项」
- 存在 `PartiallyStopped` → 「已停止 N 项，其中 M 项部分停止」+ 逐项残余说明。**不得**说「全部已停止」
- 存在 `Failed` → 单列失败项与原因，**不得**把它们混进「已停止」
- 三态同时存在 → 三条都报

**幂等**：第二次 Stop 时若空计划则直接成功；CAN 的 `IsActive` 在门关后为 `false`，因此第二次 Stop 不会重复处理它（残余由顶部状态持续显示，不靠重复 Stop 表达）。

### 11.7 Start（总 spec §6.2）

```
StartCommand
  1. 检查可用连接/采集配置；没有 → 命令禁用 + 「当前无在线采集源」
  2. 对每个参与者调 StartAsync（参与者自己决定是否参与）
  3. 汇总
```

**参与 Start 的领域**（修正原稿的错误裁决）：

| 领域 | 参与 | 依据 |
|---|---|---|
| CAN 采集门 | 是：`OpenAcquisition()` | §6.2「启动当前配置允许的 CAN 采集」 |
| **XCP 采集** | **是**：`XcpAcquisitionPanelViewModel.StartAsync()` | §6.2 原文：「XCP 采集启动包含既有 CONNECT/DAQ 配置等协议下发，属于本条款**明确允许**的测量准备」。原稿把它排除，是把澄清句读成了反对句 |
| 已武装的记录 | 是 | §6.2 |
| 其余 | 否 | §6.2 明确不得自动启动 |

**XCP 的启动顺序**：先 XCP 采集、后记录（§6.2 原文）。若 XCP 与记录都参与 Start，协调器必须先调 XCP、再调记录。

**记录武装**：`RecordViewModel` 新增 `IsArmed`（`bool`，默认 `false`）。

- UI：录制面板加「下次全局开始采集时自动开录」勾选。
- **会话级，不进 `layout.json`**（§6.2：「武装状态不跨应用重启恢复」）。
- **Start 必须对已 active 的参与者做 no-op**（回应审核 I7）：`RecordService.StartRecording` 首行是 `if (_isRecording) StopRecordingInner()`，随后以 `append: false` 重开同一文件——记录中再次全局 Start 会**静默截断当前文件**。因此记录参与者 `StartAsync` 必须先判 `IsActive`，为 true 直接返回成功，不调 `StartRecording`。
- `IsArmed == true` 但 `OutputPath` 无效 → 不启动，汇总报「记录已武装但输出路径无效，未开始录制」（**不得**说成「未武装」，否则用户以为勾选丢了）。

**Start 幂等**：已 active 的参与者一律 no-op，不重复启动、不重开文件。

### 11.8 UI

工具栏（`AppShell.xaml` 的 `ToolBarTray`）在「连接/断开」之后、「录制」之前插入：

```
[▶ 开始] [■ 停止]   <状态文字>
```

状态文字按总 spec §6.4 区分四项：

| 项 | 来源 |
|---|---|
| 采集中 / 已停止 | Coordinator 的 `MeasurementState` |
| **实时 / 回放** | 当前活动视图的 `DataSource`（3a-1，§11.3） |
| 在跑的任务 | 参与者 `DisplayName` 列表（`IsActive == true`） |
| 刷写 / TesterPresent / SecOC 异常 | 既有徽章与状态字段 |

`StartCommand.CanExecute`：有可用连接或采集配置。
`StopCommand.CanExecute`：存在任一 `IsActive` 的参与者。
两者都订阅参与者的 `ActiveChanged` 刷新 `CanExecute`，不靠轮询。

**`MeasurementState` 的推导规则**（回应审核 I4 的缺失）：

```
Stopped  ← 所有参与者 IsActive == false
Running  ← 至少一个 IsActive == true，且没有 Start/Stop 在执行
Starting ← Start 执行中
Stopping ← Stop 执行中
Faulted  ← 最近一次 Start 或 Stop 有 Failed 项，且用户未清除
```

**只有 CAN 采集门开着且已连接时，`Stopped` 不可达**——这是正确的：应用采集确实还在进行。门关之后 `IsActive` 为 false，`Stopped` 可达。

### 11.9 验收映射（经审核修正）

| 总 spec §13.2 | 本批覆盖 | 说明 |
|---|---|---|
| **#8** 全局 Start/Stop 按 §6 执行，刷写和未保存内容不被粗暴中断 | **是** | 参与者清单已按 §6.3 补全（MultiFrame/Script/HIL/TesterPresent/刷写）；刷写走安全停止流程；CAN 用应用层采集门 + 服务层读数，不是显示暂停 |
| **#10** Stop 取消无副作用、重复 Stop 幂等、部分失败显示真实分项 | **是** | §11.6 三态聚合 + 取消零副作用 + 幂等 |
| **#4** 后台记录继续时查看历史帧，顶部状态明确且可回到实时 | **部分** | 顶部状态实现「采集中/已停止」+「实时/回放」（3a-1）。**「查看历史帧」不在本批**——它指 Trace 自身的暂停/滚动（`TraceViewModel.IsPaused`），不是 TraceViewer。需单独实现「暂停后回实时」的顶部入口 |
| #5 / #13 离线只读写守卫 | **N/A** | 属 3a-2，无主体（决策 C） |

**不得把 #4 汇报成「已通过」**，也不得把它的缺口归因给 TraceViewer——归因错了。

### 11.10 明确不做

- 离线只读写守卫（3a-2，决策 C）
- `OfflineReadOnly` 的任何真实实现（枚举值保留，无代码路径返回它）
- CAN 硬件读循环的真正暂停/恢复
- 记录武装状态的持久化（§6.2 明令不跨重启）
- TraceViewer 接入工作区
- Trace 的「暂停后回到实时」顶部入口（#4 的剩余部分）

### 11.11 写计划时必须裁决的项

无。原稿的两个待定项已在本版裁决：
- **XCP 纳入全局 Start** → 纳入（§11.7，依据 §6.2 原文）
- **CAN 的 `IsActive` 语义** → 门关后为 `false`，残余由 `HasResidualAfterStop` + 顶部状态表达（§11.4 / §11.5）
