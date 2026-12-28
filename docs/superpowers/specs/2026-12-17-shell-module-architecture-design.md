# 功能架构统一：模块注册面与四核心对象设计

- 日期：2026-12-17（Rev 2，按架构评审修订）
- 状态：已实施（Phase 0–3 于 `ce169489` / `a2e4592b` / `cfd03892` 落地，Phase 3.3 `query_evidence` 于 `c229c2d8` 落地；真机 WPF 布局/缩放/快捷键保留人工验收。2026-12-28 按 main 核对回填。原状态：草案（待复审））
- 关联：`2026-11-29-canoe-workspace-design.md`（目录、停靠、协调器、共享上下文的基础）、`2026-12-16-signal-channel-identity-design.md`（多通道身份与连接 epoch）
- 范围：App 层功能组织方式。保留 WPF、AvalonDock、Microsoft.Extensions.DependencyInjection 与现有 Analysis 独立项目，不改变业务语义和现有工作区文件格式。

## 1. 背景与问题

### 1.1 保留的基础

以下能力已经成立，本次只扩展、不替换：

- `WorkspaceViewRegistry` / `ViewDescriptor`：视图目录与唯一入口来源，菜单分组已由 `ViewMenuGroups` 派生。
- `WorkspaceViewController` 与 AvalonDock：视图实例分配、物化、激活、关闭策略（`ViewClosePolicy` 两层模型）以及工作区状态编解码注册表（`WorkspaceViewStateCodecRegistry`）。
- `GlobalMeasurementCoordinator` + `IMeasurementParticipant`：全局启停、停止顺序、残余与失败分类。
- `WorkspaceContext` + `EvidenceRef` + `EvidenceLocator` + `HandoffCoordinator`：选中证据广播、跨视图定位与 AI Handoff。
- `PeakCan.Host.Analysis`：独立分析项目，通过 `ISessionSources` / `IChatToolContext` 等只读接口读取原始数据；`PeakCan.Host.Mcp` 只引用 Analysis 与 Core，不引用 App。
- `IViewPresenter`、`ConnectedChannelsSource`（含 `Epoch`）、`WorkspaceRecoveryHost.Commit/Discard` 等小型服务抽象。

这些基础证明了「目录 + 停靠 + 协调器 + 证据上下文 + 独立分析层」方向可行；问题在接入新功能时仍要改动壳，以及资源、任务、数据来源与证据的身份散落在多处。

### 1.2 当前摩擦点

1. **新增视图要改多处**：`WorkspaceViewCatalog.Build` 固定注册 20 个视图（外加可选 `ai`），工厂直接读取 `shell.DbcViewModel`、`shell.ReplayViewModel`、`shell.Transmit` 等 20 余处 `shell.*`；`OpenView` 里还保留 `record` / `ecu.editor` / `bench` 的按 viewTypeId 分支；菜单和快捷键分别在 `AppShell.xaml` 手写；关闭策略在 `AppShell.xaml.cs` 的 `ResolveClosePolicyCore` 里按类型和运行时状态分派。
2. **壳直接协调领域 ViewModel**：`AppShellViewModel` 构造函数注入 30 多个依赖并持有所有领域 VM，且公开透传属性（`TraceViewModel`、`DbcViewModel`、`ReplayViewModel`、`ScriptViewModel`、`Transmit`、`SignalViewModel`、`StatsViewModel`、`HilPanel`、`EcuEditor`、`BenchPanel`、`XcpViewModel`、`Uds`、`RecordingPanel` 等）供目录工厂使用；`ShortcutFlow` 直接引用 `_replayViewModel`（8 处）、`_scriptViewModel`（4 处）、`_udsViewModel` 等；保存动作按焦点页面在 `SaveCurrentAsync` 中上下文分派。
3. **壳的 code-behind 承担领域分派**：`AppShell.xaml.cs` 约 2600 行，除了停靠/激活/布局恢复，还包含 `DomainStopForClose`、`StopUdsDomainForClose`、`ClosePromptReasonForView` 等领域分支；关闭刷写页时"是否是最后一个存活的 `uds.*`（含 `uds.logAnalysis`）"决定 Confirm/DomainStop。
4. **四个核心对象没有统一载体**：
   - 资源：持久化层已有 `WorkspaceResourceEntry`（Id/Kind/Path/Fingerprint/OwnerViews/Raw）与 `WorkspaceSessionBinding`，但运行期各 loader 各自持有路径与生命周期，没有"先登记、后引用"的统一台账，也没有事务/卸载语义。
   - 测量任务：`GlobalMeasurementCoordinator` 已有参与者模型，但 `MeasurementParticipantFactory.Build(d)` 是硬编码的 11 个参与者列表，不来自模块声明；一个模块实际可对应多个参与者（UDS 两个、HIL 两个、Replay 一个、Script 一个等）。
   - 数据来源：`ViewDataSource` 只有 4 个枚举值（Realtime/Replay/OfflineReadOnly/Unknown），不能表达"哪个文件、哪路通道、什么时间基准、哪套解析配置、哪轮连接、文件第几次重载"；`ConnectedChannelsSource.Epoch` 与 `EvidenceRef.SourceId` 各自独立，跨视图只靠裸字符串 `SourceId`；`EvidenceLocator` 尚无 Replay 定位分支。
   - 分析证据：`EvidenceRef` 面向"定位"，没有版本与统一类别；`HandoffCoordinator.BuildId` 尚未包含来源版本；Analysis 原始数据工具（如 `SampleSignalsAtTool`）需要 DBC、原始帧、通道、信号身份与歧义处理，不能被一个摘要查询接口代替。
5. **"一次注册"不存在**：没有模块描述符类型；所有接线都在 `AppShellViewModel` 构造、`WorkspaceViewCatalog`、`AppShell.xaml`、`AppShell.xaml.cs` 与各 Flow partial 里手工完成。
6. **迁移前已有基线债务**：入口基线定向测试当前有 2 个已知失败（缺少 `cmd:ExportCurrentData` 的映射；部分 `sourceEvidence` 已与源码位置不一致）。`ShellEntryExtractor` 只按静态 XAML 的 `KeyBinding`/菜单 `Command` 提取入口；若迁移为参数化 `RouteCommand` 或运行时生成 `InputBindings`，不升级提取器会出现多个入口折叠到同一命令或漏识别的假绿/假红。

### 1.3 最终目标与非目标

最终目标：**功能模块可以独立扩展，跨模块行为保持统一**。新增功能模块只声明一次，即获得视图目录、菜单入口、快捷键、默认布局、状态编解码、关闭策略、测量任务与证据能力；模块目录（`ShellModuleMetadataCatalog` / `ShellModuleRuntime`）只负责收集、校验、分发模块声明，不承担业务执行、资源存储、测量控制或证据查询。

非目标：

- 不改 UI 视觉与交互，不替换 AvalonDock，不引入新 UI 框架。
- 不做动态插件加载（多程序集、反射发现、热加载）。
- 不新建 .NET 项目，不把四对象强行合并进一个核心层。
- 不改工作区文件 JSON 的既有字段与语义；未知字段继续保留。
- 不重写各领域服务行为（DBC/回放/UDS/XCP/HIL/CAN 采集的逻辑不动）。
- 不破坏现有入口基线：目录视图、菜单入口、快捷键目标与工作区恢复行为保持等价。

## 2. 目标模型

### 2.1 职责与生命周期

| 单元 | 生命周期 | 唯一 owner | 现有落点 | 目标契约 |
|---|---|---|---|---|
| 模块注册面 | 编译期注册、应用生命周期 | `ShellModuleMetadataCatalog`（静态）+ `ShellModuleRuntime`（绑定） | `WorkspaceViewCatalog` + `AppHostBuilder` | `IFeatureModule` + 两阶段目录 |
| 工程与资源 | 文档/应用会话级 | `IProjectResources`（带事务） | loader + `WorkspaceResourceEntry` | `ProjectResourceRef` + `IProjectResourceTransaction` |
| 测量任务 | 连接/应用会话级 | `GlobalMeasurementCoordinator` | `IMeasurementParticipant` + 硬编码工厂 | 模块声明的任务描述符列表，协调器不变 |
| 数据来源 | 视图/会话级 | `IDataSourceRegistry` + `IDataSourceSession` | `ViewDataSource` + `ConnectedChannelsSource` + `EvidenceRef.SourceId` | `DataSourceKey` + `DataSourceRef` + 会话 |
| 分析证据 | 值对象 + 会话广播总线 | `WorkspaceContext`（选择/广播）；`IEvidenceQuery`（只读摘要查询） | `EvidenceRef` + `EvidenceLocator` + `HandoffCoordinator` | 扩展 `EvidenceRef` + `EvidenceSummary` + 版本校验 |

原则：

- 四对象不是四层平行抽象。每类只有一个 owner、一个明确生命周期；Core 只放值对象与可跨项目引用的接口，App 放服务实现，Analysis 只读消费。
- 模块注册面是第五块，也是最先落地的部分；没有它，四对象不会成为统一入口。
- 所有新增契约以兼容方式接入：现有 `ViewDescriptor`、`IMeasurementParticipant`、`EvidenceRef`、`WorkspaceResourceEntry`、`IWorkspaceViewStateCodec`、`ViewClosePolicy` 继续使用，不另起一套。
- 模块声明与运行时绑定分两阶段，保证 DI 无环、视图工厂惰性。

### 2.2 模块注册面（两阶段）

#### 2.2.1 接口与数据形状

模块描述符定义在 App 层（依赖 WPF 的 `ViewInstance` 与现有 `ViewDescriptor`），但拆成"静态元数据"和"运行时绑定"两段：

```csharp
namespace PeakCan.Host.App.Workspace.Modules;

public interface IFeatureModule
{
    // 阶段一：只声明元数据与任务工厂；不得解析 AppShellViewModel、不得创建 View/WPF 控件。
    FeatureModuleMetadata DescribeMetadata(IServiceProvider services);

    // 阶段二：AppShell 与 WorkspaceViewController 已就绪后调用；只返回闭包，不物化视图/VM。
    FeatureModuleBinding Bind(FeatureModuleBindingContext context);
}

public sealed record ViewMetadata(
    string ViewTypeId,
    string Title,
    string Category,
    ViewCapability Capabilities,
    ViewInstancePolicy InstancePolicy,
    DefaultPlacement DefaultPlacement,
    int MenuOrder = 0,
    string? MenuGroup = null,
    string? ShortcutText = null);

public sealed record FeatureModuleMetadata(
    string ModuleId,
    string DisplayName,
    IReadOnlyList<ViewMetadata> Views,
    IReadOnlyList<MeasurementTaskDescriptor> MeasurementTasks,
    IReadOnlyList<ResourceKind> ResourceKinds,
    DataSourceKind? DefaultDataSourceKind = null);

public sealed record FeatureModuleBinding(
    IReadOnlyDictionary<string, Func<string, ViewInstance>> ViewFactories, // key = ViewTypeId
    IReadOnlyList<ShellCommandDescriptor> Commands,
    IReadOnlyList<ViewStateCodecBinding> StateCodecs,
    IReadOnlyList<ViewClosePolicyBinding> ClosePolicies,
    IViewActivationHandler? ActivationHandler = null);

public sealed class FeatureModuleBindingContext
{
    public required IServiceProvider Services { get; init; }
    // 仅迁移期给 LegacyCatalogModule 兼容旧工厂；迁完后删除该属性。
    public AppShellViewModel? LegacyShell { get; init; }
    public required IViewPresenter Presenter { get; init; }
}

public sealed record ViewStateCodecBinding(string ViewTypeId, IWorkspaceViewStateCodec Codec);

// 运行时策略解析器：关闭策略依赖当前实例与其他存活实例，不能用静态记录。
public sealed record ViewClosePolicyBinding(
    string ViewTypeId,
    Func<ViewCloseContext, ViewClosePolicy> Resolve);

public sealed record ViewCloseContext(
    string ViewInstanceId,
    string? ViewTypeId,
    Func<string, bool> HasOtherLiveInstanceOfType);

public interface IViewActivationHandler
{
    // 返回 true 表示该 viewTypeId 由模块自行处理激活（不物化目录视图），如录制面板切换。
    bool TryHandle(string viewTypeId, IViewPresenter presenter);
}
```

`ViewDescriptor` 的工厂不进入元数据：`ShellModuleRuntime` 用 `ViewMetadata` + `ViewFactories[viewTypeId]` 构造现有 `ViewDescriptor`。要求：

- 元数据与绑定按 `ViewTypeId` 集合严格对账：缺工厂、多工厂、重复类型 ID 都在构建时抛出。
- 工厂保持惰性：`Bind` 只存闭包，不创建 ViewModel/View；`TraceViewer` 等仍由首次 `Materialize` 按需创建、关闭时释放，现有 `TraceInstanceFactory` / `DisposeCurrentTraceViewer` 行为不变。
- 可选模块（`ai`、`bench`、`xcp`）允许 `Views` 为空或在服务缺失时不声明对应视图，保持现有"未配置则不注册/提示"语义。

#### 2.2.2 两阶段目录与 DI 生命周期

**阶段一：静态元数据（不依赖 Shell）**

- `AppHostBuilder` 用 `services.AddSingleton<IFeatureModule, ...>()` 注册各模块，每个模块一行。
- `ShellModuleMetadataCatalog` 在容器解析时收集 `DescribeMetadata` 结果并校验：`ModuleId` 唯一、`ViewTypeId` 唯一、`TaskId` 唯一；只读暴露元数据与 `MeasurementTaskDescriptor` 列表。
- 协调器构造只依赖元数据的任务描述符与既有 `MeasurementParticipantFactory` 产物，不依赖 Shell：

```text
IFeatureModule(静态注册) -> FeatureModuleMetadata / MeasurementTaskDescriptor
                        -> IMeasurementParticipant 列表
                        -> GlobalMeasurementCoordinator
                        -> AppShellViewModel
                        -> AppShell
                        -> ShellModuleRuntime（此时才 Bind 视图/命令/codec/关闭策略）
```

- 这打破草案 Rev 1 的循环风险：`AppShellViewModel → GlobalMeasurementCoordinator → ShellModuleCatalog → LegacyCatalogModule → AppShellViewModel` 不会出现，因为元数据阶段不出现 `LegacyShell`，旧目录工厂只在 `ShellModuleRuntime` 阶段绑定。

**阶段二：运行时绑定（Shell 与 WorkspaceViewController 就绪后）**

- `ShellModuleRuntime` 在 Shell 构造完成后（与现有状态 codec 注册时机一致，位于 `WindowAndHostedServicesFlow`）收集所有模块的 `Bind(context)`，校验 `ViewFactories` 与元数据一致，产出：
  - `WorkspaceViewRegistry`（唯一入口来源）；菜单分组与排序规则不变；
  - `IShellCommandRouter` 命令表（校验 `CommandId` 唯一、同手势冲突）；
  - `WorkspaceViewStateCodecRegistry` 投稿、`ViewClosePolicy` 解析器映射；
  - `IViewActivationHandler` 列表。
- 新增/旧目录兼容：迁移期 `LegacyCatalogModule` 的元数据来自当前 `WorkspaceViewCatalog` 的 20 个固定项（可加 `ai`），`Bind` 时复用旧工厂闭包（仍通过 `context.LegacyShell` 取 VM）；每迁走一个视图，该模块少一项；Phase 3 末删除 `LegacyCatalogModule` 与 `WorkspaceViewCatalog.Build(shell)`。
- 启动校验：元数据阶段和绑定阶段都做唯一性/完整性校验，失败立即抛出明确异常，不静默跳过。
- **禁止** `ShellModuleMetadataCatalog`/元数据阶段调用 `GetRequiredService<AppShellViewModel>()` 或创建 WPF 控件；组合根测试用一个需要 Shell 才能绑定的假模块验证 DI 无环。

#### 2.2.3 命令路由：统一上下文与解析

不能只靠 `OwnerViewTypeId` 门控：现有快捷键按焦点上下文分派（Ctrl+S 在脚本页保存脚本、回放页保存回放会话、TraceViewer 保存追踪会话、普通观察页保存工作区、无活动页面提示；Trace 多实例导出必须命中当前实例）。

```csharp
namespace PeakCan.Host.App.Workspace.Modules;

public sealed record ShellCommandContext(
    string? FocusedViewInstanceId,
    string? FocusedViewTypeId,
    string? ActivePageViewInstanceId,
    string? CommandArgument);

public sealed record ShellCommandResolution(
    string? TargetId,         // 如 "script" / "replay" / "traceviewer:<instance>" / "workspace" / null
    string Title,             // 菜单标题与操作反馈共用
    bool CanExecute,
    string? DisabledReason = null);

public sealed record ShellCommandDescriptor(
    string CommandId,
    string? Gesture,          // 规范化手势，如 "Ctrl+S"；null 表示无默认快捷键
    Func<ShellCommandContext, ShellCommandResolution> Resolve,
    Func<ShellCommandContext, Task> ExecuteAsync);

public interface IShellCommandRouter
{
    IReadOnlyList<ShellCommandDescriptor> Commands { get; }
    ShellCommandResolution Resolve(string commandId, ShellCommandContext context);
    Task ExecuteAsync(string commandId, ShellCommandContext context);
}
```

- `ShellCommandContext` 由 `WorkspaceViewController` 的焦点实例、`FocusedViewInstanceId`、`FocusedViewTypeId`、`ActivePageViewInstanceId` 与菜单/快捷键参数构成；`Resolve` 的结果（`TargetId`/`Title`/`CanExecute`/`DisabledReason`）同时供菜单标题、命令可用态、快捷键执行与状态栏反馈使用，保证同一命令只有一套判定。
- 同一规范化手势只生成一个 WPF 绑定（`RouteCommand` + 参数，或启动时由命令表生成的单一 `KeyBinding`）；由 Router 决定实际执行目标。菜单继续由 `ViewMenuGroups` 生成，`OpenView` 的 `record` / `ecu.editor` / `bench` 特例移入模块 `IViewActivationHandler`。
- 模块命令实现必须是包装现有 VM 命令的适配器（例如 `ReplayPrevFrame` 调回放 VM 的走帧命令），不复制业务逻辑。
- 保留 Script 编辑器内部快捷键转发（WebView2/编辑器先消费再轮到窗口级绑定），并加回归测试。
- `AppShellViewModel` 的 `SaveCurrentAsync` 按焦点分派改为 `file.save` 命令的 `Resolve`/`ExecuteAsync`；菜单 `SaveMenuHeader` 绑定 `router.Resolve("file.save", context).Title`。

### 2.3 工程与资源（带事务与卸载）

运行时统一台账，不改变持久化结构：

```csharp
namespace PeakCan.Host.Core.Resources;

public enum ResourceKind { Dbc, Odx, A2l, ChannelConfig, Log, TestSuite, Script, Other }
public enum ResourceState { Loaded, Missing, Stale }

public sealed record ProjectResourceRef(
    ResourceKind Kind,
    string Id,
    string? Path,
    string? Fingerprint,
    string? Version = null,
    ResourceState State = ResourceState.Loaded,
    string? PersistedKind = null);

public interface IProjectResources
{
    IReadOnlyList<ProjectResourceRef> All { get; }
    event Action? Changed;

    IProjectResourceTransaction BeginTransaction();
    bool TryGet(string id, out ProjectResourceRef reference);
    void Unregister(string id);
}

public interface IProjectResourceTransaction : IDisposable
{
    ProjectResourceRef Stage(ResourceKind kind, string id, string? path, string? fingerprint,
        string? version = null, string? persistedKind = null);
    void UpdateState(string id, ResourceState state);
    void Commit();
}
```

- **事务生命周期**：工作区恢复/打开另一个工程时用 `BeginTransaction()` 暂存资源；`Commit` 后一次性发布并替换当前台账；未提交即 `Dispose`（Discard）时不影响当前工程台账——与 `WorkspaceRecoveryHost.Commit/Discard` 对齐。暂存中的资源对 `All`/`TryGet` 不可见。
- **卸载**：`Unregister` 删除台账条目，由 `WorkspaceCoordinator` 清理工作区资源引用并通知所属数据来源失效；仍被引用的资源不会被静默覆盖。
- **保留原始持久化类型**：`WorkspaceResourceEntry.RawKind`/`Raw` 继续是持久化事实，`ProjectResourceRef.PersistedKind` 原样保留 `Dbc/Odx/A2l/Asc/Blf/Mf4/Tmtrace/ParameterSet/BenchCards/Unknown`；`Asc/Blf/Mf4/Tmtrace → Log` 是多对一投影，**不得**由运行时 `ResourceKind` 反向重建 JSON。未知字段继续原样写回。
- 现有 loader（`DbcService`、ODX 导入、A2L 加载、Trace/Replay 文件打开、测试套件加载）成功后通过事务 `Stage`/`UpdateState` 回报；失败报 `Missing` 并保留原有原因文案；loader 本身不改。

### 2.4 测量任务（一对多声明）

保留 `GlobalMeasurementCoordinator`、`StartReport`、`StopReport`、`IMeasurementParticipant` 语义与全部现有测试约束。改动只在"参与者从哪里来"以及声明关系是一对多：

```csharp
namespace PeakCan.Host.App.Services.Measurement;

public sealed record MeasurementTaskDescriptor(
    string ModuleId,
    string TaskId,
    Func<IServiceProvider, IMeasurementParticipant> Create);
```

- 模块元数据声明 `IReadOnlyList<MeasurementTaskDescriptor> MeasurementTasks`，一个模块可声明 0..N 个任务：UDS 声明 `uds.testerpresent`、`uds.flash`；HIL 声明 `hil.run`、`hil.trial`；Replay 声明 `replay`；Script 声明 `script`；其余模块按既有参与者归属声明。
- 新旧注册路径（模块描述符 + 现有 `MeasurementParticipantFactory`）合并后校验：
  - 全局 `TaskId` 唯一（重复抛错）；
  - `TaskId` 必须等于实际创建的 `IMeasurementParticipant.ParticipantId`（构造后校验，不匹配抛错）。
- 保留现有 11 个参与者的启停语义、`StopOrder`、`StopConfirmation`、`HasResidualAfterStop` 与 `StopReport` 四类结果：
  `send.transmit`、`bench.cyclic`、`script`、`hil.run`、`hil.trial`、`uds.testerpresent`、`uds.flash`、`replay`、`xcp.acquisition`、`acquisition.can`、`record`。
  - 仅支持停止、不参与全局 Start 的参与者（`StartAsync` 返回 `null`）不得被意外启动；`StartAsync` 返回 `null` 的语义原样保留。
- 协调器对外事件是 `StateChanged`、`ParticipantsChanged`、`BusyChanged`；`ActiveChanged` 是 `IMeasurementParticipant` 上的事件。领域 VM/壳订阅协调器的 `StateChanged`/`ParticipantsChanged`，不直接写各领域状态。
- 协调器构造参数仍只接收已构建的 `IReadOnlyList<IMeasurementParticipant>`；不依赖模块类型或 Shell。

### 2.5 数据来源（身份与版本闭合）

统一标识"这份数据从哪来"，明确区分四种身份：

| 身份 | 职责 |
|---|---|
| `ResourceId` | 工程内稳定的资源身份（对应 `IProjectResources` 台账） |
| `SourceId` | 当前运行时数据来源标识（如 `replay`、`traceviewer:<source>`、`realtime`、`uds.offline`） |
| `Revision` | 同一 `SourceId` 的文件重载、解析配置变化后的版本，严格递增 |
| `ChannelHandle` | 来源内部的通道选择；`null` 表示跨通道/未固定通道 |

```csharp
namespace PeakCan.Host.Core.DataSources;

public enum DataSourceKind { Realtime, Replay, OfflineReadOnly, Unknown }

public readonly record struct DataSourceKey(string SourceId, long Revision);

public sealed record DataSourceRef(
    DataSourceKey Key,
    DataSourceKind Kind,
    string? ResourceId,
    ushort? ChannelHandle,
    string? ParseConfigFingerprint,
    long Epoch,
    string? DisplayLabel = null);

public interface IDataSourceSession : IDisposable
{
    DataSourceKey Key { get; }
    DataSourceRef Ref { get; }
    bool IsAvailable { get; }
    event Action? Invalidated;
}

public interface IDataSourceRegistry
{
    IReadOnlyList<DataSourceRef> Active { get; }
    event Action? Changed;

    // 同一 SourceId 重新发布（文件重载/解析配置变化/连接 epoch 变化）时分配严格递增 Revision。
    DataSourceRef Publish(
        string sourceId,
        DataSourceKind kind,
        string? resourceId,
        ushort? channelHandle,
        string? parseConfigFingerprint,
        long epoch,
        string? displayLabel = null);

    IDataSourceSession Open(DataSourceKey key);
    bool IsCurrent(DataSourceKey key);
    bool TryResolve(DataSourceKey key, out DataSourceRef reference); // 仅当前键返回 true
    void Invalidate(DataSourceKey key);                             // 精确失效该键，不影响更新版本
}
```

- `TryResolve`/`IsCurrent`/`Invalidate` 必须带 `DataSourceKey`（`SourceId + Revision`），不接受裸字符串；旧 Revision 查询返回 false，调用方按"已失效/已更新"处理，不允许回退到新文件的同时间戳。
- 每次 `Publish` 同一 `SourceId` 产生新 Revision，旧 Key 的 Session 立即 `IsAvailable = false` 并触发 `Invalidated`；`Invalidate` 只影响匹配 Key。`Open` 返回持有该 Key 的会话，视图持有会话并订阅 `Invalidated`，关闭时 `Dispose`。
- `ConnectedChannelsSource.Epoch` 仍独立作为连接轮次；连接 epoch 变化时实时来源重新 `Publish`（Revision 递增、新 Epoch），旧实时会话失效。与 `LiveFrameSlot` 的 `(channel, messageId)` 键和 epoch 校验并存，不替代、不削弱 P0-1 语义。
- `ViewDataSource` 保留并映射到 `DataSourceKind`：`Realtime` → `Realtime`，`Replay` → `Replay`，`OfflineReadOnly` → `OfflineReadOnly`，未知视图 → `Unknown`（顶部显示"未选择"，不默认实时）。
- `ParseConfigFingerprint` 取当前 DBC/ODX/A2L 的指纹；解析配置变化时新 Revision、旧会话失效。
- `EvidenceRef.SourceId + SourceRevision` 对应 `DataSourceKey`；`WorkspaceContext.MarkUnresolved` 同时驱动 registry 的 `Invalidate`。
- 工作区持久化保持 `WorkspaceSessionBinding` / `resources[]` 原结构；`DataSourceRef` 是运行时投影与解析结果。`WorkspaceRecoveryHost` 中 Replay 来源不再只靠固定 `"replay"` 标识定位版本：每次加载/重载发布新 Revision，并记录 `ResourceId` 与解析指纹。

### 2.6 分析证据（摘要查询与原始数据读取分离）

`WorkspaceContext` 继续只做"当前选中证据 + 广播 + 定位失败/unresolved"，不变成存储。

```csharp
namespace PeakCan.Host.Core.Evidence;

public enum EvidenceKind
{
    Frame,
    Signal,
    UdsTransaction,
    UdsOfflineTransaction,
    Anomaly,
    TestStep
}

public sealed record EvidenceSummary(
    EvidenceKind Kind,
    DataSourceKey Source,
    ushort? ChannelHandle,
    ulong TimestampMicroseconds,
    string? Label,
    string? Detail);
```

- `EvidenceRef` 以兼容方式扩展：位置参数保持现有 10 项不变；新增 `init` 属性 `long SourceRevision { get; init; } = 0;` 与 `EvidenceKind? ExplicitKind { get; init; }`；`EvidenceKind Kind => ExplicitKind ?? EvidenceKindMap.FromOrigin(Origin)`。缺省类别按既有 `Origin` 推导，不统一当 `Frame`：
  - `Trace` → `Frame`，`Signal` → `Signal`，`Uds` → `UdsTransaction`，`UdsOffline` → `UdsOfflineTransaction`。
  - 新类别 `Anomaly`/`TestStep` 仅在生成者显式设置 `ExplicitKind` 时出现；没有生成者时查询返回空，不伪造数据。
- 新生成的证据必须填当前 `SourceRevision`（来自 `DataSourceKey.Revision`），新证据的 `HandoffCoordinator.BuildId` 纳入 `SourceRevision`（现有哈希字段 `origin|sourceId|channelHandle|选中描述` 增加 revision），同一路径重载后旧证据得到不同 ID。旧证据 `SourceRevision = 0` 若对应 `SourceId` 已登记版本化来源，按失效处理并提示，不定位到新文件；未登记来源的旧测试/无注册表场景沿用现有路径。
- `EvidenceLocator` 增加 Replay 定位分支：按 `DataSourceKey` 校验当前版本后，按 `channel + frame format + raw id + timestamp` 在 Replay 来源定位；版本不匹配或源失效时给出失效原因，不选中近似帧。`EvidenceLocator` 当前只有 `Signal/Uds/UdsOffline/Trace` 分支，本分支在 Phase 2B 一并落地。
- **摘要查询与原始读取分成两个方向**，不互相替代：
  - `IEvidenceQuery`（住在 `PeakCan.Host.Analysis/Evidence`，DTO 在 Core，MCP 独立宿主也可实现，不依赖 App）：只查证据摘要、异常事件、定位入口，供列表/搜索/摘要/AI 引用使用。

```csharp
namespace PeakCan.Host.Analysis.Evidence;

public sealed record EvidenceQuery(
    EvidenceKind Kind,
    DataSourceKey? Source = null,
    ushort? ChannelHandle = null,
    ulong? FromMicroseconds = null,
    ulong? ToMicroseconds = null,
    int Offset = 0,
    int MaxResults = 200);

public sealed record EvidenceQueryPage(
    IReadOnlyList<EvidenceSummary> Items,
    int TotalCount,
    bool HasMore);

public interface IEvidenceQuery
{
    Task<EvidenceQueryPage> QueryAsync(EvidenceQuery query, CancellationToken ct);
}
```

  - `ISessionSources` / `IChatToolContext` 保留用于原始数据读取、信号计算与统计分析（`SampleSignalsAtTool` 需要 DBC、原始帧、通道、信号身份、采样时间与歧义处理），不迁到 `IEvidenceQuery`。
- App 侧适配器把 `ITraceSessionRegistry` / `TraceSessionService` / UDS 离线分析结果 / 测试套件步骤投影为 `EvidenceSummary`；`PeakCan.Host.Analysis` 的 ChatTools 只把"摘要/搜索/引用"类工具迁到 `IEvidenceQuery`，原始数据类工具保持 `IChatToolContext`。`PeakCan.Host.Mcp` 继续只依赖 Analysis/Core，不引用 App。
- `HandoffCoordinator` 的快照在保留现有 `HandoffEvidence` 字段的前提下携带 `SourceRevision`，AI 历史能区分同一路径重新加载前后的证据。

### 2.7 壳的职责回收（保留统一协调）

- `AppShellViewModel` 保留统一协调职责（连接/设备工具栏、全局状态与状态栏、工作区文件打开/保存/新建、MRU、退出风险、全局命令路由入口），但领域 VM 不再作为构造字段或透传属性暴露给目录工厂；命令通过 `IShellCommandRouter` 解析和分派。
- `AppShell.xaml.cs` 的约 2600 行按职责拆出控制器（放在 App 的 Workspace 命名空间）：
  - `DockLayoutController`：布局恢复/保存、骨架锚点、可见性与宽度。
  - `ActivationController`：主/右/浮动视图激活、活动页上报、`FocusedViewInstanceId` 与 `FocusedViewTypeId` 维护。
  - `ClosePolicyController`：关闭目标、关闭确认、领域停止；按 `ViewClosePolicyBinding.Resolve(context)` 取策略，确认、领域停止与最终移除的顺序保持现有实现。`DomainStopForClose`、`StopUdsDomainForClose` 等领域分支迁入模块或领域服务。
  - `TabStateBinder`：Tab 选中同步、脏标记桥、显隐同步。
- 壳 code-behind 只保留窗口事件转发与控件宿主初始化；控制器由 `AppShell` 组合并订阅 `AppShellViewModel`/`WorkspaceViewController` 的事件。
- 迁移期壳的公开属性（`TraceViewModel` 等）继续存在以兼容测试与 `LegacyCatalogModule`，迁完对应视图后逐个删除；`WorkspaceViewCatalog.Build(shell)` 在 Phase 3 末删除。

## 3. 不变量与兼容约束

1. **入口基线与提取器**：`EntryBaselineReconciliationTests` 全部保持语义——
   - `Every_Source_Entry_Has_A_Mapped_Baseline_Entry`（Phase 0 先修 `cmd:ExportCurrentData` 缺失映射）；
   - `Every_Catalog_View_Appears_In_Exactly_One_Generated_Menu_Group`；
   - `Every_View_Location_In_The_Entry_Map_Exists_In_The_View_Catalog`；
   - `Command_Entries_Do_Not_Change_View_Catalog_Count`；
   - `Source_Evidence_Matches_The_Extractor`（Phase 0 刷新过期 `sourceEvidence`）。
   `ShellEntryExtractor` 升级后必须能从参数化 `RouteCommand` 与运行时生成 `InputBindings` 还原稳定入口 ID（`key:*` / `cmd:*`），不得把多个菜单折叠成同一命令或漏识别快捷键。
2. **类型 ID 与实例 ID 不混用**：模块描述符只登记 `ViewTypeId`；实例 ID 由 `WorkspaceViewController`/`ViewInstanceAllocator` 分配，不在模块层生成或改写。
3. **关闭策略**：保持 `ViewClosePolicy` 两层模型（去向 + 修饰动作），但必须经运行时 `ViewCloseContext` 解析；UDS 组（`uds.session`、`uds.did`、`uds.routine`、`uds.dtc`、`uds.flash`、`uds.logAnalysis`）中"最后一个存活实例"（Visible 与 Hidden 都算存活）与 `record` 的 Hide 语义保持与 `ResolveClosePolicyCore` 完全相同；UDS 作为复杂生命周期模块在契约验证通过后再迁移。
4. **状态编解码**：模块向现有 `WorkspaceViewStateCodecRegistry` 注册唯一 codec；同一 typeId 重复注册仍抛错。工作区 JSON 结构不变。
5. **多通道与重连**：`DataSourceKey/Revision/Epoch` 不替代也不削弱 `LiveFrameSlot` 的 `(channel, messageId)` 键与 epoch 校验；`SignalRowKey`/`WatchedSignalKey` 的通道身份逻辑不动。
6. **视图工厂惰性**：元数据阶段不得实例化 View/VM；绑定阶段只存闭包；`TraceViewer` 的按需创建与释放、多实例 `Trace` 的独立实例工厂行为保持。
7. **静态注册**：模块在编译期通过 DI 注册并显式列在 `AppHostBuilder`；不使用反射扫描、程序集加载或配置文件插件清单。
8. **异常与降级**：模块 `DescribeMetadata`/`Bind` 失败（重复 ID、缺视图工厂、任务 ID 冲突、participant ID 不匹配）在构建目录/协调器时直接抛出明确异常，不静默跳过；可选模块由现有可选服务模式表达。
9. **工程约束**：TreatWarningsAsErrors 保持；注释遵循仓内中文业务/英文协议约定；只跑定向测试过滤器。

## 4. 迁移路线

每一步都先写失败测试（RED），再实现，再跑该步定向回归；不跑全量测试。路线按评审拆细，避免 Phase 1 一次吞下注册、快捷键、三个业务模块、特殊激活与关闭策略。

### Phase 0：修复入口基线与补齐行为特征测试

目标：先让迁移前的安全网全绿。

1. 修复 `EntryBaselineReconciliationTests` 两个既有失败：补 `cmd:ExportCurrentData` 基线映射；用 `ShellEntryExtractor` 回填过期 `sourceEvidence`。不改其他基线行为。
2. 升级 `ShellEntryExtractor` 以支持参数化 `RouteCommand` 与运行时生成 `InputBindings`：提取稳定入口 ID（保留 `key:*` / `cmd:*` 约定），并在基线工具测试中覆盖"多菜单参数不同 → 不折叠"与"动态绑定可发现"。
3. 补齐迁移前特征测试（钉住当前行为）：
   - 关闭策略矩阵：`ResolveClosePolicyCore` 的 UDS 最后/非最后、flash 与非 flash、record Hide、取消保持原状；`ClosePolicyController` 迁移后必须同结果。
   - `Ctrl+S` 分派矩阵：Script / Replay / TraceViewer / 普通观察页 / 无活动页；Trace 多实例导出命中当前实例。
   - 测量参与者：11 个 `ParticipantId`、`StopOrder`、残余、仅停止任务的 `StartAsync == null`。
   - 证据：各 `Origin` 的类别推导、`HandoffCoordinator.BuildId` 当前字段与 Replay 固定 `"replay"` 行为。
   - `AppShellShortcutLayoutTests` 纳入本阶段及之后 Phase 1 的必跑范围。
4. 退出条件：当前定向测试全绿（含 `EntryBaselineReconciliationTests`、`AppShellShortcutLayoutTests` 与上述新增特征测试）。

### Phase 1A：模块元数据、目录与 DI 生命周期

目标：两阶段模块目录骨架成立，DI 无环，视图惰性保持。

1. 新建 `Workspace/Modules/` 下的 `IFeatureModule`、`FeatureModuleMetadata`、`ViewMetadata`、`FeatureModuleBinding`、`FeatureModuleBindingContext`、`ShellModuleMetadataCatalog`、`ShellModuleRuntime`、`ViewClosePolicyBinding`/`ViewCloseContext`、`IViewActivationHandler`。
2. `AppHostBuilder` 注册模块；`ShellModuleMetadataCatalog` 在协调器之前构建；`ShellModuleRuntime` 在 Shell 构造后绑定（与 `WindowAndHostedServicesFlow` 现有 codec 注册时机一致）；旧 `WorkspaceViewCatalog` 包装为 `LegacyCatalogModule`（元数据 + 延迟绑定）。
3. 校验与测试：
   - `ModuleMetadata_DuplicateModuleId_Throws`、`ModuleMetadata_DuplicateViewTypeId_Throws`、`ModuleMetadata_DuplicateTaskId_Throws`；
   - `ModuleRuntime_MissingViewFactory_Throws`、`ModuleRuntime_ExtraViewFactory_Throws`；
   - `Composition_ModuleMetadataDoesNotResolveShell_NoCircularDependency`（用一个需 Shell 才能 `Bind` 的假模块通过生产组合根解析整张图）；
   - `ModuleRuntime_Bind_DoesNotCreateViewOrTraceViewer`（只建闭包，首次 `Materialize` 才创建）；
   - 现有 `EntryBaselineReconciliationTests` 全绿。
4. 退出条件：假模块通过生产组合根接入目录（菜单分组/排序/默认布局由元数据派生）；协调器在 Shell 之前构造成功；`ShellModuleRuntime` 在 Shell 之后成功绑定。

### Phase 1B：Replay 模块与命令路由

目标：首个业务模块迁入，保存、快捷键、关闭行为与现状一致。

1. 实现 `ShellCommandContext`、`ShellCommandResolution`、`ShellCommandDescriptor`、`IShellCommandRouter` 与实现；`Resolve` 统一供菜单标题、CanExecute、快捷键和状态反馈使用；同一规范化手势只生成一个 WPF 绑定（`RouteCommand` + 参数或启动时生成 `KeyBinding`）；保留 Script 编辑器内部快捷键转发。
2. 为 `replay` 写模块元数据与绑定（视图描述、快捷键命令、状态 codec、关闭策略 `RemoveWithStopAndConfirm`），包装现有 `ReplayViewModel` 命令；`ShortcutFlow` 中回放快捷键改走 Router，`AppShell.xaml` 对应绑定走路由入口。
3. 测试：
   - 现有 `AppShellShortcutTests` 全部通过；新增 `CommandRouter_FocusedViewGate_UsesShellCommandContext`；
   - `CtrlS_DispatchesByFocusedView`（分派矩阵与 `SaveMenuHeader` 共享同一 Resolution）；
   - `ReplayClose_RemainsRemoveWithStopAndConfirm`；取消关闭保持原状；
   - `Gesture_NormalizedToSingleBinding_NoDoubleInvoke`；
   - `ScriptEditorShortcutForwarding_Preserved`。
4. 退出条件：Replay 视图、快捷键、保存标题、关闭策略全部经模块/路由；行为与迁移前一致；菜单/快捷键静态基线在升级后的提取器下通过。

### Phase 1C：Script、UDS 与特殊激活（含动态关闭）

目标：复杂生命周期模块迁移，动态关闭与多实例行为一致。

1. 动态关闭策略契约落地：`ViewClosePolicyBinding` 使用 `Resolve(ViewCloseContext)`；`ClosePolicyController` 用运行时上下文调用；UDS 组的最后存活判定用 `ViewCloseContext.HasOtherLiveInstanceOfType` 遍历全部 `uds.*` 类型；`record` 返回 `Hide()`。先在测试中验证契约能表达 UDS 矩阵，再把 UDS 模块接入。
2. 迁移 `script` 模块（保存脚本、Ctrl+S 分派、`RemoveWithStopAndConfirm`）；迁移 `record` / `ecu.editor` / `bench` 的 `OpenView` 特例为 `IViewActivationHandler` 或模块命令，删除对应 switch 分支；迁移 UDS 模块（`uds.testerpresent`、`uds.flash` 等状态与关闭联动）。
3. 测试：
   - Phase 0 的关闭策略矩阵测试在 `ClosePolicyController` 迁移后全部保持；
   - `UdsClose_OtherUdsLive_RemovesWithoutStopOrConfirm`、`UdsClose_LastUdsLive_ConfirmsAndStops`、`UdsClose_LastUdsButHiddenStillLive_StillConfirms`、`UdsClose_Cancel_KeepsViewAndTask`；
   - `RecordClose_HidesAndKeepsRecording`；
   - `TraceMultiInstance_ExportHitsFocusedInstance`；
   - `OpenView_RecordEcuBenchSpecialCases_HandledByModules`；
   - 现有 `UDS`/`TraceViewer`/`WorkspaceViewController` 相关定向测试通过。
4. 退出条件：动态关闭、多实例、特殊激活行为一致；UDS 只在关闭契约测试通过后迁移。

### Phase 2A：工程资源、数据来源、版本与事务

目标：资源台账与数据来源版本闭合，文件重载与工程回滚正确。

1. Core 新建 `Resources`（`ResourceKind`/`ResourceState`/`ProjectResourceRef`/`IProjectResources`/`IProjectResourceTransaction`）与 `DataSources`（`DataSourceKind`/`DataSourceKey`/`DataSourceRef`/`IDataSourceSession`/`IDataSourceRegistry`）；App 实现 `ProjectResources` 与 `DataSourceRegistry`。
2. 接入 loader 回调与 `WorkspaceCoordinator`：工作区恢复用事务暂存，成功 `Commit`，取消 `Discard` 不影响当前工程；`Unregister` 释放台账并失效所属来源；`PersistedKind`/`Raw` 保持原始持久化类型与未知字段。
3. Replay 与 TraceViewer 打开文件时发布 `DataSourceRef`（`ResourceId`、`ParseConfigFingerprint`、递增 `Revision`）；`ConnectedChannelsSource.Changed` 驱动实时来源新 Revision + 新 Epoch，旧 Session 失效；`EvidenceRef.SourceRevision` 写入当前 Revision。
4. 测试：
   - `ProjectResourceTransaction_CommitPublishesAll_VisibleToAll`；
   - `ProjectResourceTransaction_Discard_LeavesCurrentProjectUntouched`；
   - `ProjectResources_Unregister_ReleasesAndInvalidatesDependents`；
   - `WorkspaceResourceEntry_RoundTrip_PreservesRawKindAndUnknownFields`（Asc/Blf/Mf4/Tmtrace 不可反推）；
   - `DataSourceRegistry_SamePathReload_AdvancesRevisionAndInvalidatesOldSession`；
   - `DataSourceRegistry_ConnectionEpochAdvances_InvalidatesRealtimeSession`；
   - `DataSourceRegistry_OldKey_TryResolveReturnsFalse`；
   - 现有 `WorkspaceCoordinator`/`WorkspaceRecoveryHost`/`WorkspaceResourceDocument` 测试与 `SignalIdentityFormatTests`、`TraceViewerChannelWatchTests`、`DbcLayoutViewModelTests` 通过。
5. 退出条件：文件重载和工程回滚正确；旧 `DataSourceKey` 会话失效可被视图消费。

### Phase 2B：测量任务声明、证据查询与 Replay 完整切片

目标：四对象在 Replay 一条完整链路上打通，交付验收。

1. 测量：`MeasurementTaskDescriptor` 列表接入模块元数据；协调器合并模块声明与现有工厂产物，校验 `TaskId` 全局唯一且等于 `ParticipantId`；保留 11 个参与者语义（含仅停止任务不参与 Start）。测试：`ModuleMeasurementTasks_MultiplePerModule_AllRegistered`、`ModuleMeasurementTask_TaskIdMismatch_Throws`、`ModuleMeasurementTask_StopOnlyTask_NotStartedByGlobalStart`、现有 `GlobalMeasurementCoordinatorStopTests`/`StopReportTests` 通过。
2. 证据：扩展 `EvidenceRef`（`SourceRevision`、`ExplicitKind`、按 `Origin` 推导 `Kind`）；新增 `EvidenceSummary`/`EvidenceKind`；Analysis 新增 `IEvidenceQuery` 与分页/上限/取消/来源版本/通道过滤；App 适配器提供 Trace/信号/UDS/Replay 摘要；`EvidenceLocator` 增加 Replay 分支（校验 `DataSourceKey` 当前版本后在 Replay 来源定位 `channel + format + raw id + timestamp`）；`HandoffCoordinator.BuildId` 纳入 `SourceRevision`。
3. 保留 `ISessionSources`/`IChatToolContext` 原始数据路径；`SampleSignalsAtTool` 等保持原接口；MCP 只依赖 Analysis/Core。
4. **Replay 完整验收链路**（测试逐步覆盖）：
   - 打开 ASC 文件 → `ProjectResources` 登记资源（含指纹）；
   - 创建 Replay `DataSourceRef` 与 Revision（资源 id + 解析配置指纹）；
   - 预览回放（无总线输出，现有 Preview 路径）；
   - 选中帧 → 查看信号 → 生成 `EvidenceRef`（`Kind` 按 `Origin` 推导、带 `SourceRevision`）→ AI Handoff 引用（`BuildId` 含 Revision）；
   - 全局停止：`replay` 参与者按模块声明进入协调器，`StopReport` 正确；
   - 重新加载同一路径（内容已更新）→ Revision 递增、旧 Session 失效 → 点击旧 AI 证据提示失效，不选中新文件中的同时间戳帧；
   - 若旧证据 `SourceRevision=0` 且该来源已版本化登记，按失效处理；未登记来源的旧测试路径兼容。
5. 测试名示例：`ReplaySlice_OpenAsc_RegistersResourceAndPublishesSource`、`ReplaySlice_PreviewPlayback_NeverWritesBus`、`ReplaySlice_FrameSelectionToSignalToHandoff_CarriesRevision`、`ReplaySlice_GlobalStop_ReportsReplayStopped`、`ReplaySlice_ReloadSamePath_OldEvidenceBecomesStale`、`EvidenceLocator_ReplayBranch_MatchesChannelFormatIdAndTimestamp`、`EvidenceQuery_PagingAndMaxResults_RespectsLimit`、`EvidenceKind_DerivedFromOrigin_ForLegacyRefs`。
6. 退出条件：Replay 完整链路通过；`EvidenceLocatorTests`、Handoff 测试、`GlobalMeasurementCoordinatorStopTests`、`StopReportTests`、`SignalIdentityFormatTests` 全绿。

### Phase 3：其余模块迁移与壳瘦身

1. 把剩余视图与命令迁入模块元数据/绑定；补齐 `FeatureModuleMetadata.ResourceKinds` 与 `DefaultDataSourceKind`；删除 `WorkspaceViewCatalog.Build(shell, ...)`、`LegacyCatalogModule`、壳的领域 VM 透传属性；`AppShellViewModel` 构造依赖降到壳自身职责所需的服务。
2. 从 `AppShell.xaml.cs` 抽出 `DockLayoutController`、`ActivationController`、`ClosePolicyController`、`TabStateBinder`；`ResolveClosePolicyCore`/`DomainStopForClose` 领域分支迁到模块或领域服务，闭包规则不变；`FocusedViewInstanceId`/`FocusedViewTypeId` 统一由 `ActivationController` 维护。
3. Analysis 中"摘要/搜索/引用"类工具切到 `IEvidenceQuery`（原始数据类工具保留 `IChatToolContext`）；MCP 宿主若使用 `IEvidenceQuery`，提供 headless 实现，不引用 App。
4. 最终验收：
   - 新增一个只实现 `IFeatureModule` 的测试模块（含一个目录视图、一个命令、一个 codec、一个动态关闭策略、一个可选测量任务），在生产组合根注册后自动出现在视图目录、菜单、快捷键表、状态编解码、关闭策略与全局启停列表，无需修改 `AppShell`、`AppShellViewModel` 或 `AppShell.xaml`；
   - `AppShell.xaml.cs` 与 `AppShellViewModel` 中不再出现 `switch (viewTypeId)`、具体领域 VM 字段或透传属性；
   - 入口基线测试、快捷键与布局测试、工作区/停靠测试、协调器与证据测试全部通过。

## 5. 测试策略

- 所有新代码遵守 TDD（RED → GREEN → IMPROVE）；每个 Phase 的步骤都带新增测试名。
- 只运行定向过滤器，不跑全量；每阶段至少覆盖：
  - Phase 0：`--filter "FullyQualifiedName~EntryBaselineReconciliationTests|FullyQualifiedName~AppShellShortcutLayoutTests|FullyQualifiedName~ShellEntryExtractor"`
  - Phase 1A：`--filter "FullyQualifiedName~ModuleMetadata|FullyQualifiedName~ModuleRuntime|FullyQualifiedName~EntryBaselineReconciliationTests|FullyQualifiedName~AppShellShortcutLayoutTests"`
  - Phase 1B：`--filter "FullyQualifiedName~AppShellShortcutTests|FullyQualifiedName~CommandRouter|FullyQualifiedName~ReplayClose|FullyQualifiedName~AppShellShortcutLayoutTests|FullyQualifiedName~EntryBaselineReconciliationTests"`
  - Phase 1C：`--filter "FullyQualifiedName~UdsClose|FullyQualifiedName~RecordClose|FullyQualifiedName~WorkspaceViewControllerTests|FullyQualifiedName~AppShellShortcutLayoutTests|FullyQualifiedName~TraceMultiInstance"`
  - Phase 2A：`--filter "FullyQualifiedName~ProjectResource|FullyQualifiedName~DataSourceRegistry|FullyQualifiedName~WorkspaceResourceDocument|FullyQualifiedName~WorkspaceCoordinator|FullyQualifiedName~SignalIdentity"`
  - Phase 2B：`--filter "FullyQualifiedName~ReplaySlice|FullyQualifiedName~ModuleMeasurementTask|FullyQualifiedName~EvidenceLocator|FullyQualifiedName~EvidenceQuery|FullyQualifiedName~GlobalMeasurementCoordinator|FullyQualifiedName~StopReport"`
  - Phase 3：`--filter "FullyQualifiedName~AppShell|FullyQualifiedName~Workspace|FullyQualifiedName~ModuleRuntime|FullyQualifiedName~EntryBaselineReconciliationTests"`
- 契约测试必须能在"删掉新逻辑"时变红：例如移除模块注册路径后，`ModuleRuntime` 相关测试不能靠旧 `LegacyCatalogModule` 兜底通过；测试用假模块不依赖真实视图。
- 布局与键盘的真实 WPF 行为保留为手工验收项（窄宽、100/125/150% 缩放、焦点切换、Script 编辑器快捷键）。

## 6. 风险与取舍

1. **不建新应用层项目**：四对象分别落在 Core 值对象/接口与 App 服务中；建新项目会引入大量迁移与循环依赖风险，且 Analysis 已经只依赖 Core。代价：`PeakCan.Host.App` 文件数继续增长，用命名空间与文件夹分区控制。
2. **不做动态插件**：模块是编译期 DI 注册的静态描述符；后续若接口稳定，再评估把模块拆为独立项目。代价：第三方无法二进制扩展，当前无此需求。
3. **两阶段绑定是 DI 循环的必要约束**：静态元数据阶段不解析 Shell、不创建视图；运行时绑定在 Shell 之后进行。代价：模块描述符分两个类型，样板稍多；换来组合根可测且不会在 Resolve 时成环。若未来某模块的元数据确实需要 Shell 信息，应把该信息下沉为独立服务，而不是让元数据依赖 Shell。
4. **`AppShell.xaml.cs` 抽取放在 Phase 3**：过早拆分会在模块注册尚未稳定时反复改控制器。Phase 1/2 只删除按 viewTypeId 与领域 VM 的分支与命令；抽取控制器时以现有停靠/关闭测试和 Phase 0 特征测试为保护。
5. **数据来源与证据的兼容性**：`EvidenceRef` 只追加 init 属性，现有构造点与序列化测试不破；`ViewDataSource` 枚举保留并映射到 `DataSourceKind`。旧证据 `SourceRevision=0` 的兼容路径明确限定为"未登记版本化来源"，版本化来源一律按失效处理。
6. **双轨期重复入口**：迁移期间模块命令与旧 VM 命令并存，必须保证同一手势只绑定一处（`ShellModuleRuntime` 命令表冲突校验 + 对应 `AppShell.xaml` 移除旧 `KeyBinding`），否则会出现双重触发；每次迁一个视图就把旧绑定摘掉并跑该视图的快捷键测试。`ShellEntryExtractor` 升级先于该迁移（Phase 0）。
7. **多对一资源映射不可逆**：`Asc/Blf/Mf4/Tmtrace → Log` 仅作为运行时投影；原始 `RawKind`/`Raw` 必须保留，禁止由运行时类型重建工作区 JSON。
8. **可选模块缺失**：`ai`、`bench`、`xcp` 在旧目录里依赖可空 VM；迁入模块时保持"服务缺失则不注册/提示未配置"的现有行为，`FeatureModuleBinding.ViewFactories` 可为空，不强制每模块至少一个视图，但元数据与绑定集合必须一致。
9. **新模块的边界**：总线负载分析、报文周期分析、故障事件分析、自动化测试报告等后续功能通过模块声明接入视图、命令、测量任务和证据能力；模块目录（`ShellModuleMetadataCatalog` / `ShellModuleRuntime`）不成为业务执行、资源存储、测量控制或证据查询的上帝对象。
