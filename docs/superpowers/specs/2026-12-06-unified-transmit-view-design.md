# 统一发送视图（发送列表）设计

**日期：** 2026-12-06
**状态：** 已实施（`49f88a55` / `7a4a84a0` / `36304c46` 等，2026-12-06 落地并在 v3.72.0 发布；2026-12-28 按 main 核对回填。原状态：待评审（修订 2））
**关联：** `2026-11-29-canoe-workspace-design.md`（目录是唯一入口来源）、`2026-12-06-menu-bar-information-architecture-design.md`（本 spec 取代其中「批量发送」一条）

## 0. 评审后确认的产品语义

| 主题 | 决定 |
|---|---|
| 周期运行中的编辑 | 结构锁定（增删行、类型、ID、标志位、通道、周期）；**数据/信号值/载荷可改**，tick 读取最新值 |
| 周期运行中的一次性发送 | **允许并存**；周期定时器继续，单次发送单独汇总 |
| 周期启停 | 全局一对 + **选中行独立开始/停止** |
| 指定通道不可用 | **严格失败**，写 `LastError`，绝不回落其他通道 |

## 1. 背景

发送能力目前分裂在两个视图、两套数据模型里：

1. **`view:send`（发送）**——单帧发送、原始帧周期、J1939 面板、帧库、DBC 模式面板各占一块；`DbcSendViewModel` 和 `J1939SendViewModel` 是两个嵌套子 VM。
2. **`view:multiframe`（批量发送）**——独立行列表（Raw/DBC），有并发/顺序/次数、序列库，但没有通道选择、没有 J1939、默认浮动、单例状态跨打开保留。

两边的库不互通（`send-library.json` 与 `sequences.json`），周期发送由三个**单帧**服务分别承担（`ICyclicSendService`、`ICyclicDbcSendService`、`J1939CyclicSendService`），无法表达「多行不同周期同时发送」。测量生命周期里发送相关参与者有四个；旧布局导入把 `MultiFrame` 浮动窗口映射到 `multiframe`。

本次把两者合并为一个视图、一张发送列表、一个执行器、一个库。

## 2. 目标

- 一个「发送」视图，一张列表；每行一帧，类型可选 Raw / DBC / J1939。
- 行级周期（ms，0=单次）与行级通道（新行继承视图默认通道，留空=ActiveChannel）。
- 「发送选中 / 发送全部」保留并发 / 顺序 / 间隔 / 次数，并可与周期发送并存。
- 库合并为「发送配置库」，条目 = 整张列表；旧的两个库一次性迁移，旧文件不动可回滚。
- 入口收敛：`multiframe` 退役，旧工作区规范化到 `send`。

## 3. 非目标

- **不扩展 `J1939TpLayer` 的通道维度**。该层是「活动通道单活动会话」，BAM / RTS-CTS 无通道参数。
- 不做信号发生器、发送触发条件、发送历史、报文回放。
- 不改变「台架」视图的发送能力。
- 不把快捷键目录化；`Ctrl+Shift+1` 仍手写在 `AppShell.xaml`。
- 不提供脚本 API。
- **J1939 TP 帧不受 `RateLimitedSendService` 限流**：TP 层直接接 `CoreSendService`（`AppHostBuilder.cs:270-282`），本次不改这条接线；限流 chip 只统计非 TP 帧。
- 不支持「运行中改结构后即时生效」；结构改动必须停止后生效。

## 4. 数据模型

### 4.1 `TransmitRow`

新类型，替换 `MultiFrameSequenceRow`。UI 集合为 `ObservableCollection<TransmitRow>`。

| 字段 | 类型 | 说明 |
|---|---|---|
| `Kind` | `TransmitRowKind`（Raw / Dbc / J1939） | 切换时保留通用字段，清空另一类专属字段 |
| `RawId` | `uint` | Raw 行 CAN ID（支持 29 位） |
| `DataHex` | `string` | Raw 数据，空格/连字符分隔，奇位数前补 0 |
| `IsExtended` / `IsFd` / `IsRtr` / `IsBitRateSwitch` / `IsErrorStateIndicator` | `bool` | Raw 标志位 |
| `DbcMessageName` | `string?` | DBC 消息名 |
| `SignalValues` | `ObservableCollection<DbcSignalValue>` | DBC 信号值 |
| `PgnHex` / `Priority` / `SourceAddressHex` / `DestinationAddressHex` | `string` | J1939 字段 |
| `TpMode` | `TpMode`（Single / Bam / RtsCts） | J1939 发送模式 |
| `PayloadHex` | `string` | J1939 载荷 |
| `Channel` | `ChannelId?` | null = ActiveChannel |
| `PeriodMs` | `int` | 0 = 单次；>0 = 周期，范围 1..60000 |
| `SuccessCount` / `FailureCount` / `LastError` | 运行时 | 计数只统计周期发送；每次行级/全局开始周期时该行清零。`LastError` 由任何失败更新。不持久化 |

`DbcSignalValue` 目前定义在 `Models/MultiFrameSequenceRow.cs`，删除旧文件时移到 `Models/DbcSignalValue.cs`。

`TransmitRow` 只承载输入与运行时结果，不含发送逻辑。

### 4.2 行校验

| 类型 | 校验 |
|---|---|
| Raw | ID 解析（hex）；标准 ≤ 0x7FF / 扩展 ≤ 0x1FFFFFFF；数据非空且为合法 hex；RTR + FD 拒绝；非 FD 数据 ≤ 8 字节，FD 数据 ≤ 64 字节 |
| DBC | 已选消息且存在于当前 DBC 文档；空白信号值表示该信号不编码（线上按 0）；未知信号名 → 行失败；编码失败按行失败上报 |
| J1939 单帧 | PGN / 优先级（0–7）/ SA 解析；PDU1 PGN 必须带 DA，PDU2 PGN 必须不带 DA；载荷 1–8 字节 |
| J1939 TP | 载荷必须 > 8 字节且 ≤ `J1939TpOptions.MaxPayloadBytes`；RTS-CTS 必须带 DA；BAM 的 DA 必须为空或 0xFF |
| J1939 周期 | 在上面的基础上：单帧 + PDU2 不允许周期（沿用现有提示） |
| 周期 | `PeriodMs` 为 0 或 1..60000；越界只写行状态，不启动该行 |

校验失败只写行状态，不弹窗、不中断其他行。

### 4.3 通道语义

- Raw / DBC / J1939 单帧：发送走 `SendService.SendAsync(frame, channel)`；`Channel == null` 走 `SendAsync(frame)`（ActiveChannel）。
- **指定通道不可解析时该行失败**：通道断开、不在发送快照或 id 失效，一律写 `LastError = "通道不可用：…"`，不得回落其他通道。`TransmitExecutor` 通过 `SendService` 新增的 `IsChannelAvailable(ChannelId)`（或等价查询）在执行前判定。
- **J1939 BAM / RTS-CTS：行通道不可用**。TP 层无通道参数，走活动通道；UI 禁用通道单元格并提示「TP 发送走活动通道」。
- DBC 行在启动时解析并持有 `Message` 引用；运行中重载 DBC 不改变在途行，新一次发送使用新文档。消息在启动时找不到 → 行失败并写状态。

### 4.4 配置持久化模型

```csharp
public sealed record SavedTransmitConfig(
    string Name,
    ChannelId? DefaultChannel,
    TransmitRunMode Mode,
    int DelayMs,
    int Iterations,
    IReadOnlyList<SavedTransmitRow> Rows,
    DateTimeOffset SavedAt);
```

`SavedTransmitRow` 与 `TransmitRow` 字段一一对应（不含运行时计数）。运行时状态、选中行、进度不保存。

## 5. 执行语义

### 5.1 `TransmitExecutor`

放在 `Services/Transmit/`，负责一次性运行与多行周期调度。**执行器不直接改行状态**；它产出结果事件，由 VM 在 UI 调度器上应用。

```csharp
public enum TransmitRunMode { Concurrent, Sequential }

public sealed record TransmitRowResult(TransmitRow Row, bool Success, string? Error, long Generation);
public sealed record TransmitRunResult(int SentCount, int FailureCount, int IterationsCompleted);

public sealed class TransmitExecutor : IDisposable, IAsyncDisposable
{
    event EventHandler<TransmitRowResult>? RowCompleted; // 已封送到 UI 调度器

    bool IsRunning { get; }
    bool IsCyclicRunning { get; }
    bool IsBusy => IsRunning || IsCyclicRunning;

    Task<TransmitRunResult> SendOnceAsync(
        IReadOnlyList<TransmitRow> rows, TransmitRunMode mode,
        int delayMs, int iterations, IProgress<int>? progress, CancellationToken ct);

    void StartCyclic(IReadOnlyList<TransmitRow> rows); // 仅 PeriodMs > 0
    void StartCyclic(TransmitRow row);
    Task StopCyclicAsync(TransmitRow? row, CancellationToken ct);
    Task StopAllAndWaitAsync(CancellationToken ct);
}
```

- 注入 `IUiDispatcher`（或现有 `DispatcherExtensions` 的等价抽象），所有结果回调封送到 UI 线程。
- 每次启动生成 `Generation`；VM 丢弃旧 generation 的结果，避免停止后的延迟 tick 污染新一轮计数。
- `TransmitViewModel` 自己持有 `[ObservableProperty] IsRunning / IsCyclicRunning / IsBusy`，订阅执行器事件更新；**测量参与者以 VM 为 stateSource**，保证 `PropertyChanged` 触发。
- 同步 `Dispose` 与 `DisposeAsync` 都停止定时器并释放；宿主注册方式见 §8.5。

### 5.2 一次性发送

- 「发送选中」：只对选中行执行一次（忽略 `PeriodMs`）；无选中行时禁用。
- 「发送全部」：对全部行执行；`Concurrent` 用 `Task.WhenAll`（忽略 `DelayMs`），`Sequential` 逐行发送、行间 `DelayMs`；`Iterations` 重复整表。
- **Raw / DBC 行**：每轮先构建全部帧；构建失败的行计失败并跳过，其余照发。
- **J1939 TP 行是会话作业**：不做「先构建帧」。并发模式下 TP 会话与其他行同时启动；顺序模式下按行等待整包完成。成功计数 = 一次完整 BAM / RTS-CTS 完成。
- **同键仲裁同样适用于一次性发送**：一次运行内出现重复 BAM `(PGN, SA)` 或 RTS-CTS `(SA, DA)` 时，后出现者计失败并写 `LastError`，不并发发出。
- **周期运行中允许一次性发送**：周期定时器继续；单次结果只计入完成摘要，不写行周期计数。
- 取消：迭代之间、顺序行之间、TP 等待全部响应同一个 `CancellationToken`。

### 5.3 周期发送

- 「开始周期」为每个 `PeriodMs > 0` 的行建立独立定时器；不同行频率互不影响。
- **行级启停**：可对选中行单独开始/停止；全局开始 = 对所有合格行启动，全局停止 = 停止全部。
- **值可改**：Raw 数据、DBC 信号值、J1939 载荷在运行中允许修改，tick 读取最新值；行类型、ID、标志位、通道、周期锁定。
- J1939 TP 行每 tick 发起一次完整传输；行级 in-flight 闸跳过重叠 tick。
- **跨行同键仲裁**：启动前校验被启动的行集合：
  - BAM：重复 `(PGN, SA)` 拒绝启动；
  - RTS-CTS：重复 `(SA, DA)` 拒绝启动；
  - 被拒绝的行写 `LastError`，其余行照常启动。
  TP 层只对 RTS-CTS 做会话互斥，BAM 的并发避让必须由执行器承担。
- 行失败只计该行失败并继续下个 tick。

### 5.4 停止

- `StopCyclicAsync(row, ct)`：取消该行（或全部周期行）的定时器，并把 `ct` 透传给 `SendBamAsync` / `SendRtsCtsAsync`；等待在途任务结束后返回。
- `StopAllAndWaitAsync(ct)`：先取消一次性运行，再执行上面的周期停止；测量链和「停止」按钮都用它。
- PEAK 写路径忽略 `CancellationToken`（同步 SDK），停止的真实语义是「不再发起新 tick + 取消 TP 等待 + 等待当前调用收尾」，不能中止已进入 SDK 的写。
- 等待上限 2 秒；超时保留活动真值，由测量协调器按 `recheckActiveAfterStop` 报 `PartiallyStopped`。
- 停止期间 UI 显示「正在停止」。

### 5.5 互斥

| 操作 | 周期运行中 | 一次性运行中 |
|---|---|---|
| 增删行 / 复制 / 上移下移 / 清空 | 禁用 | 禁用 |
| 行类型 / ID / 标志位 / 通道 / 周期 | 禁用 | 禁用 |
| Raw 数据 / DBC 信号值 / J1939 载荷 | **允许** | **允许** |
| 发送选中 / 发送全部 | **允许** | 禁用 |
| 开始周期（行级或全局） | 允许（新增行周期） | 禁用 |
| 停止周期（行级或全局） | 允许 | 允许 |
| 库保存 / 加载 / 删除、默认通道 | 禁用 | 禁用 |

VM 用 `IsBusy` 驱动 `CanExecuteChanged`；行值字段不进入禁用集合。

### 5.6 失败、计数与状态

- 单行构建失败、发送失败、编码异常都写 `LastError`，计 `FailureCount`；不抛到 UI 调度器、不弹窗。
- 周期性启动时该行计数清零；一次性运行不清零周期计数，单独在完成摘要中报告。
- 一次性完成摘要：`Sent X / failed Y / iterations Z`；取消后同样给出摘要（`Cancelled at …`，含已发/失败/完成迭代数）。
- 周期状态：「正在周期发送：N 行」；停止后「已停止（M 行）」。
- 线程模型：tick 在线程池；所有行状态更新经 `IUiDispatcher` 回调 + generation 过滤。

### 5.7 限流

- 非 TP 帧经 `SendService`（已被 `RateLimitedSendService` 装饰）。
- **TP 帧绕过限流**（§3）；限流 chip 只反映非 TP 帧，UI 不声称对 TP 生效。
- 顶部一个聚合「限流拒绝: N」，0 时隐藏，沿用 `RateLimitStatus.Refresh` 与 200 ms 轮询。

## 6. 视图

`TransmitView.xaml`，视图 ID 仍为 `send`，标题「发送」，右栏停靠、单实例、`Ctrl+Shift+1`、能力位保持 `Online | Write`。

### 6.1 结构

```
发送   [默认通道 ▾]   [库 ▾ 加载 删除]  [名称____ 保存当前]   [发送选中][发送全部]
       [模式:(并发|顺序) 间隔[100] 次数[1]]  [开始周期][停止周期]  [开始选中][停止选中]   限流拒绝: N
──────────────────────────────────────────────────────────────────────────────
[+ 行] [删除] [复制] [▲] [▼] [清空]
┌ 发送列表 ──────────────────────────────────────────────────────────────────┐
│ 类型      ID / PGN      数据 / 消息       通道  周期(ms)  成功/失败  状态   │
└────────────────────────────────────────────────────────────────────────────┘
状态: …
```

### 6.2 列

类型、ID/PGN、数据/消息、通道、周期、成功/失败、状态（`LastError`）。错误只在行内显示。

### 6.3 行详情

按 `Kind` 切换三套模板：

- Raw：ID、数据 hex、扩展 / FD / RTR / BRS / ESI；勾选 FD 时禁用 RTR（沿用现状）。
- DBC：消息下拉 + 信号表。**选中消息后按 DBC 定义自动重建信号行**，列包含名称、类型、位数、范围、单位；允许删除单个信号行，值留空表示不编码。
- J1939：PGN / 优先级 / SA / DA / 模式 / 载荷；TP 模式时通道单元格禁用并提示。

### 6.4 默认值与新增行

- 顶部默认通道；新增行继承，行内可改或清空。
- 新增行默认：Raw、`0x100`、`DEADBEEF`、周期 0、通道=默认。
- 新增 J1939 行默认沿用现状：PGN `0x0200`、优先级 `6`、SA `0xF4`、DA `0x56`、单帧、空载荷、周期 0。
- 视图打开时**预置一行**（沿用批量视图习惯）；用户清空后显示空态「添加一行开始」。
- 「复制」复制该行全部用户字段（三类行一致），不复制运行时计数。

### 6.5 空态与运行态

- 列表为空：空态面板。
- DBC 行未选消息：信号表空态「先选一条 DBC 消息」。
- 运行中：顶部状态与「正在停止」；结构编辑与库操作禁用，值编辑保留。

## 7. 库与迁移

### 7.1 `TransmitLibrary`

- 新文件 `%APPDATA%\PeakCan.Host\transmit-library.json`，版本化，原子写（tmp + replace，沿用现有库模式）。
- 启动时加载（不是首次打开视图才读）；保存/删除失败必须在状态栏与日志上报。
- 命令：加载、删除、保存当前（名称必填；同名 last-wins）。
- 新库文件损坏：显示空库并在状态栏提示「发送配置库损坏，已忽略」，不静默。
- 每个条目保存 §4.4 的完整配置。

### 7.2 旧库迁移

`TransmitLibrary.LoadOrMigrate()` 返回 `MigrationReport { Imported, Skipped, Warnings }`，由 `TransmitViewModel` 在启动时调用并在状态栏提示。

- 读取 `send-library.json`：每条 → 单行 Raw 配置，模式顺序、间隔 0、次数 1。
- 读取 `sequences.json`：每条 → 多行配置，模式/间隔/次数原样保留。
- **同名处理**：
  - 同一个旧文件内部的同名条目**全部保留**，第二条起加 ` (2)`、` (3)` 后缀；不得静默合并。
  - 两个旧库之间同名：后到者加 `（帧）` / `（序列）` 后缀。
- 逐条用 `JsonDocument` 反序列化，单条失败只跳过该条并计入 `Skipped`；整文件不可读计入 `Warnings`。
- **旧文件只读、不修改、不删除**；删除新文件即可回滚。
- 迁移器只依赖旧 JSON 结构（最小 DTO），不复用旧库公开 API。

## 8. 入口与生命周期

### 8.1 目录

`WorkspaceViewCatalog`：

- `send`：`TransmitView` + `shell.Transmit`，`DefaultPlacement.Docked`，`ViewInstancePolicy.Single`，`ViewCapability.Online | Write`，`MenuOrder` / `MenuGroup`（「发送与台架」）/ `ShortcutText` 保持。
- 删除 `multiframe` 注册项。
- 同步修改 `2026-12-06-menu-bar-information-architecture-design.md` 的分组表和验收标准，移除「批量发送」。

### 8.2 旧工作区规范化

必须发生在 `WorkspaceStore.Load` 的校验**之前**（`WorkspaceDocumentValidator` 要求单实例 `InstanceId == TypeId`，停靠树 leaf/tabs id 必须能在 views 中找到）：

新增 `WorkspaceDocumentNormalizer.NormalizeRetiredViewIds(document)`：

1. `views[]`：`type == "multiframe"` → `type = "send"`、`instance = "send"`；若已存在 `send`，删除 multiframe 条目并保留 `send`。
2. DockTree 与所有浮动 layout：leaf / tabs 的 `multiframe` 全部改为 `send`，重复项去重。
3. `activeViewInstanceId`：`multiframe` → `send`。
4. 规范化后再交给现有 validator。别名表集中在这个规范化器里，恢复路径不再单独替换。

测试必须覆盖：旧文档同时含 `send` 与 `multiframe` 时的合并结果、浮动 `multiframe` 的落点、`activeViewInstanceId`。

### 8.3 旧布局导入

`LegacyWorkspaceImporter.WindowStateFloatingViews` 当前命中 `MultiFrame` 会**无条件创建浮动窗口组**（`LegacyWorkspaceImporter.cs:706-722`），不能简单改 id。处理规则：

- `windowState` 中的 `MultiFrame` 几何**丢弃**，不生成浮动窗口；
- `instanceTypes` / `dockLayout` 中 `multiframe` 改写为 `send`，导入到右栏停靠树；
- 若导入文档已含 `send`，合并为一处。

### 8.4 测量生命周期

`MeasurementParticipantFactory`：

- 删除 `send.cyclic`、`send.cyclic.dbc`、`send.cyclic.j1939`、`send.multiframe` 四项。
- 新增 `send.transmit`，`stopOrder: 1`：
  - `isActive: () => d.Transmit.IsBusy`
  - `stop: ct => d.Transmit.StopAllAndWaitAsync(ct)`（不再丢弃协调器的 token）
  - `stateSource: d.Transmit`，`activePropertyNames` 包含 `IsRunning` / `IsCyclicRunning`
  - `recheckActiveAfterStop: true`（2 秒超时后由协调器报部分停止）
- 同步修改：`MeasurementParticipantDependencies` 字段、`AppServicesFlow` 构造实参、`MeasurementParticipantFactoryTests` 的精确 id 清单与 Stop 行为测试。

### 8.5 壳接线与 DI

- `AppShellViewModel`：
  - 属性 `SendViewModel` → `TransmitViewModel Transmit`；
  - 构造参数、字段、`RightTabs` 中的 `new SendView { DataContext = _sendViewModel }`（`AppShellViewModel.cs:630-637`）全部替换为 `TransmitView` + `Transmit`；
  - `BuildLegacyImportContext` 的 `RightTabViewTypeIds` 随 `RightTabs` 自动更新；
  - 删除 `MultiFrameOpenRequested`、`OnMultiFrameOpenRequested`、`OpenMultiFrame`。
- `AppHostBuilder`：
  - `TransmitViewModel`、`TransmitExecutor`、`TransmitLibrary` 全部注册为**单例**；
  - `TransmitViewModel` 同时以同实例注册 `IHostedService`，`StopAsync` 停周期并等待在途；
  - `TransmitExecutor` 提供同步 `Dispose`（宿主退出走 `host.Dispose()`，`App.xaml.cs:306-319`）；
  - 删除旧 VM 与三个单帧周期服务的注册（已核对生产消费者仅为旧 VM、测量工厂与 DI）。
- 测试辅助 `AppShellViewModel.NewVm`、`AppShellLayoutPersistenceTests` 的手工构造同步替换。

## 9. 退役与复用

| 退役 | 说明 |
|---|---|
| `Views/SendView.xaml(.cs)`、`Views/MultiFrameSendView.xaml(.cs)` | 由 `TransmitView` 取代 |
| `Windows/MultiFrameSendWindow.xaml(.cs)` | 直接消费 `MultiFrameSendViewModel`，不删会编译断；XAML 守卫清单同步 |
| `SendViewModel` + 4 partial | 由 `TransmitViewModel` 取代 |
| `MultiFrameSendViewModel` + 5 partial | 由 `TransmitViewModel` + `TransmitExecutor` 取代 |
| `DbcSendViewModel` + 3 partial | 逻辑进入行编辑器与执行器 |
| `J1939SendViewModel` | 解析/校验/分派进入执行器 |
| `ICyclicSendService` / `CyclicSendService`、`ICyclicDbcSendService` / `CyclicDbcSendService`、`J1939CyclicSendService` | 由行级调度取代 |
| `SendFrameLibrary` / `SequenceLibrary` 公开 API | 仅迁移器读取旧 JSON |
| `Models/MultiFrameSequenceRow.cs` | `DbcSignalValue` 先移出到独立文件 |

**保留复用**：`SendService`、`RateLimitedSendService`、`DbcEncodeService`、`DbcService`、**`DbcFrameFactory`**（DBC 行统一用它构造：bit31 扩展帧、DLC>8 自动 FD）、`J1939TpLayer`、`J1939Id`、`EmptyStatePanel`、`RateLimitStatus`。

`J1939SendSpec` 从 `J1939CyclicSendService.cs` 拆到 `Services/Transmit/J1939TransmitSpec.cs`，随 VM 退役改为 `internal`。

`WindowKey.MultiFrame` 保留为惰性旧键（`WindowStateStore` 只在内存保留、不落盘），本次不清理，避免 `WindowStateStoreTests` 的旧键测试失效。

## 10. 测试计划

新增：

1. `TransmitRowTests`：三类行校验（含 Raw 长度上限、J1939 PDU1/PDU2 DA 规则、周期范围）；改类型字段清理；新增行默认值；复制保留全部字段。
2. `TransmitExecutorTests`：
   - 一次性并发/顺序/间隔/次数；单行构建失败不中断；取消与完成摘要。
   - 周期：每行独立计时；行级启停；停止等待在途（含 TP）；旧 generation 结果丢弃。
   - 运行中改值：tick 读取最新数据/信号值。
   - 一次性与周期并存。
   - 通道严格失败：指定通道不可用 → 行失败、不回落。
   - J1939 跨行同键：BAM `(PGN,SA)` / RTS-CTS `(SA,DA)` 重复时拒绝启动；非重复正常。
   - TP 会话作业：成功计数 = 整包完成；停止 token 透传。
3. `TransmitLibraryTests`：保存/加载/删除；启动加载；损坏文件提示；IO 失败上报；迁移（旧帧库内部同名保留、跨库同名后缀、逐条跳过报告、旧文件不变）。
4. `TransmitViewModelTests`：命令接线；`IsBusy` / `IsRunning` / `IsCyclicRunning` 属性通知；结构禁用但值编辑可用；库操作禁用；`StopAllAndWaitAsync` 传 token；状态文本。
5. 目录/布局：
   - 目录只剩 `send`（22 → 21），`ViewRegistryTests` 改写；
   - `WorkspaceDocumentNormalizer`：views/instance、dock leaf/tabs、floating layout、activeViewInstanceId 全部映射；与已有 `send` 合并；
   - 旧 window-state `MultiFrame` 不产生浮动窗口，导入为停靠 `send`。
6. 测量：`send.transmit` 参与者存在、层 1、`IsBusy` 通知、停止 token 与部分停止。
7. XAML 守卫 + 离屏冒烟：`TransmitView` 绑定 `Rows`；三类 RowDetails；旧面板（批量发送按钮、J1939 面板、DBC 模式、两个库 Expander）不存在；`AppShell` 离屏创建后 `Transmit.Rows` 可用。
8. 入口基线：`cmd:OpenMultiFrame`（不是 `OpenMultiFrameSend`）与 `window:MultiFrame` 标记退役并更新 `newLocation / currentLocation / verification`；`view:multiframe → view:send` 迁移记录；`EntryBaselineReconciliationTests` 的 22 项与 migratedViewIds 同步。

需要改写的既有测试（至少）：
`SendViewModelTests`、`MultiFrameSendViewModelTests`、`DbcSendViewModel*Tests`、`J1939SendViewModelTests`、`SendFrameLibraryTests`、`CyclicSendServiceRaceTests`、`CyclicDbcSendServiceTests`、`SendViewTests`、`EmptyStateCoverageTests`、`ViewRegistryTests`、`WorkspaceDockLayoutBuilderTests`、`WorkspaceFileOffscreenTests`（multiframe 夹具）、`AppShellDockShellTests`（multiframe 浮动用例）、`AppShellViewModelTests.NewVm`、`AppShellLayoutPersistenceTests`、`AppHostBuilderTests`（SendViewModel 同实例断言）、`MeasurementParticipantFactoryTests`、`NoRawColorGuardTests`（XAML 文件清单）、`MultiFrameSendWindowReopenRegressionTests`（删除，保留单实例状态意图）。

## 11. 风险与对策

| 风险 | 对策 |
|---|---|
| 旧数据迁移丢条目 | 同名全部保留；逐条隔离；旧文件只读；删除新文件可回滚 |
| 旧工作区损坏或视图丢失 | Load 前完整规范化 + 校验测试；`multiframe` 与 `send` 合并规则 |
| 多定时器停止不彻底 | 停止 token 透传、2 秒上限、`recheckActiveAfterStop` |
| 测量停止顺序回归 | `send.transmit` 保持层 1，顺序测试守卫 |
| 执行器状态不通知 | VM 持有 `[ObservableProperty]`，参与者以 VM 为 stateSource |
| 通道静默错投 | 严格失败 + 多通道测试 |
| TP 跨行并发损坏报文 | 启动前同键仲裁 + 并发测试 |
| WPF 绑定静默失败 | XAML 守卫 + 反射路径守卫 + 离屏冒烟 |
| 一个 VM 再次膨胀 | 行模型/执行器/库独立；VM 只做命令与状态 |

## 12. 验收标准

- 顶层只有一个发送入口，`multiframe` 从目录、菜单、旧布局中消失（旧工作区规范化到 `send`，含浮动与 instance id）。
- 列表支持 Raw / DBC / J1939 三类行；每行有通道与周期；新增行继承默认通道。
- J1939 的 PDU1/PDU2 DA 规则、载荷长度、TP 模式限制按 §4.2 生效。
- 「发送选中 / 发送全部」支持并发、顺序、间隔、次数；单行失败不中断；可与周期并存。
- 「开始周期 / 停止周期」支持全局与选中行；周期运行中数据/信号值可改并即时生效，结构字段锁定。
- 指定通道不可用时该行失败且不回落；J1939 TP 行禁用通道并提示。
- 停止会取消 TP 等待并在 2 秒内返回；超时由测量协调器报部分停止。
- 发送配置库启动即加载，可保存/加载/删除整张列表；旧两库迁移保留同名条目，旧文件未被修改。
- 测量停止链中发送作为层 1 参与者，停止后活动真值为假。
- 定向测试全绿，不新增弹窗、不影响桌面。
