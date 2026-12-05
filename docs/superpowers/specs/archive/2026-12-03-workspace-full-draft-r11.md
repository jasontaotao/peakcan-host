> **已归档（2026-12-04）**：本文是拆分前的完整 §8 草案（R11），仅作 9b 收敛的源材料，不是有效 spec。有效 9a 见 `../2026-12-03-workspace-file-design.md`，9b 草案见 `../2026-12-03-workspace-resources-design.md`。

# 第 9 批子 spec：工作区文件（总 spec §8）

- 日期：2026-12-03
- 状态：R11 草案（R1–R10 三路 fable 均 REQUEST_CHANGES，已吸收；待 R11 评审）。
  R11 重点：locator 候选集（ID 命中集合/指纹兼容集合/多候选 choice）；
  staging 独立 registry/service + 抑制 live 事件 + UI 线程 commit；
  缺指纹 `Unresolved`（枚举补齐）且删除 Corrupt 测试；overlay item key/合并优先级/
  成功保存后替换；Closing 重入；`DockAllFloatingWindows` 单关闭/批量 teardown 算法；
  mid-load 拆 staging/post-commit；Viewports 仅 TraceViewer + cold/hidden 延迟应用；
  最终写入 best-effort；TraceLive `resourceId=null`；跨域同字符串独立。
- 上级：`2026-11-29-canoe-workspace-design.md` §5.3、§8、§8.3a、§8.4、§13.2#7/#11/#12
- 前置：第 8 批（8a，TraceViewer 接入工作台）已完成，最终 HEAD `98baafa0`；
  `WorkspaceFileStore` 已由骨架 spike 落地（结构化 Save/Load、原子替换、tmp 清理、8MB 上限）。
- 分批：本 spec 覆盖完整 §8，实现拆为 **9a（工作区文件与布局/浮动/导入）** 与
  **9b（资源恢复与共享证据）**。9a 完成时不得声称 §8 完整验收通过。

## 1. 现状（回源码核实）

### 1.1 现有布局持久化

- `LayoutStateStore`（`Services/Ui/LayoutStateStore.cs`）：
  - schema `layout/v1`，单文件 `%APPDATA%/PeakCan.Host/layout.json`；
  - `LayoutStateDto` 字段：`rightPanelWidth`、`selectedMainTab`、`selectedRightTab`、
    `compactTables`、`visibleMainTabs`、`dockLayout`（字符串）、`instanceTypes`；
  - `Set()` 无返回值，`Persist()` 捕获 `IOException/UnauthorizedAccessException/SecurityException`
    后只写日志并删 tmp；**调用方无法得知保存失败**；
  - `MaxLoadFileBytes = 1MB`，损坏/超限当空状态处理；
  - **没有总宽度字段**，旧右栏像素宽度无法单独换算为比例。
- `LegacyLayoutMigration`（`Workspace/Wpf/LegacyLayoutMigration.cs`）：
  - `RightPanelWidthToRatio(rightWidth, totalWidth)` 是像素→比例的正确入口；
  - `ApplyRightPanelRatio(model, registry, ratio)` 把比例写进“主区域 | 右栏”分屏；
  - `TryGetRightPanelRatio(root, registry, out ratio)` **递归**寻找任意后代
    “主区|右栏”分屏，不能证明它是整窗根分屏。
- `AppShell.SaveLayout`（`AppShell.xaml.cs:822-845`）：
  - 保存前用 `AvalonDockLayoutSnapshot.Capture` 回写 `_dockModel`；
  - 写入 `dockLayout` 字符串与 `instanceTypes`；右栏宽度从分隔比例换算，读不出时保留旧值，不写 0。
- `AppShell.RestoreLayout`（`AppShell.xaml.cs:415-449`）：
  - 先 `TryRestoreDockLayout` 替换默认骨架，再恢复可见子集/密度/选中索引；
  - 选中索引只写 VM 状态，真正激活由 `EnsureMainViewActivated` 候选循环完成。
- `ViewLayoutFlow`（`ViewModels/AppShellViewModel/ViewLayoutFlow.partial.cs`）：
  - `PersistedVisibleMainTabs()` 返回**可见主标签子集**（null = 全部可见）；
  - `RestoreVisibleMainTabs(subset)` 把不在子集内的视图置为隐藏；空/未知 key 按现有语义回退。
- `WindowStateStore`（`Services/Ui/WindowStateStore.cs`）：
  - schema `window-state/v1`，保存 `AppShell` / `MultiFrame` / `BenchPanel` 的
    `left/top/width/height/state`；
  - `Persist()` 每次重写整个字典；即使只 `Set(AppShell)`，旧的 MultiFrame/BenchPanel 键仍会被写回；
  - `WindowKey.TraceViewer` 已在 8a 退役，旧键读入后无人查询。

### 1.2 停靠树与浮动

- `DockModel`（`Workspace/Docking/DockModel.cs`）：
  - 纯内存树，`DockLeaf` / `DockTabs` / `DockSplit`；
  - `Serialize()` 保留顶层 envelope 与节点级 `RawJson` 的未知字段；
  - `Deserialize()` 解析 `root` 与 `floating`，校验停靠树 + 浮动列表的实例 id 唯一；
  - `FloatingState(ViewInstanceId, Left, Top, Width, Height)` 是**逐视图**的，不能表达
    “多个 Tab 共用一个浮动窗口”。
- `AvalonDockLayoutSnapshot.Capture`（`Workspace/Wpf/AvalonDockLayoutSnapshot.cs:41-55`）：
  - **只遍历 `LayoutRoot.RootPanel`**，浮动视图完全不在快照里，`FloatingWindows` 始终为空；
  - 单子容器折叠，未知元素显式抛 `NotSupportedException`（`LayoutDocumentPane` 等）。
- `AvalonDockWorkspaceHost.ApplyModel`（`Workspace/Wpf/AvalonDockWorkspaceHost.cs:108-123`）：
  - 只根据 `model.Root` 建停靠骨架，**完全忽略 `model.FloatingWindows`**；
  - `BuildNode` 遇到未知节点会直接抛错（`AvalonDockWorkspaceHost.cs:631-638`）。
- `WorkspaceViewController.Materialize`（`WorkspaceViewController.cs:292-305`）：
  - 首次物化时若 `DefaultPlacement.Floating`，会主动调用 `_host.Detach`；
  - **现有 `IsViewPlaced` 守卫已防止对已放置实例重复 Detach**；
  - `HasAnchorFor` 走 `Layout.Descendents()`，已能看到浮动锚点，不需要改谓词本身；
  - 真正缺口是 `ApplyModel` 不写 `Layout.FloatingWindows`，导致浮动骨架不存在；
    本 spec 保留现有守卫并补“saved floating skeleton → Detach 次数 0”测试。
- `DockModel` 的未知字段只在**一个保存周期内**保留：`AppShell.SaveLayout` 每次用
  `Capture` 的新模型替换 `_dockModel`，跨保存周期会丢未知字段（源码注释已声明）。

### 1.3 工作区文件基础

- `WorkspaceFileStore`（`Workspace/Layout/WorkspaceFileStore.cs`）已存在：
  - `Save(path, json) → SaveResult(bool Ok, string? Error)`：固定 `{path}.tmp` +
    `File.Move(overwrite)`，失败删 tmp，返回**字符串**错误；
  - `Load(path) → LoadResult(string? Json, string? Error)`：区分缺失/目录/非法路径/超限/
    损坏 JSON；
  - `MaxLoadFileBytes = 8MB`；先查 `FileInfo.Length` 再读取，检查后文件被替换的竞态未覆盖。
- **尚未存在**：工作区文档模型、schema 校验、资源引用、指纹、恢复计划、旧布局导入、
  dirty 状态、UI 命令、未知视图占位。

### 1.4 共享上下文、会话源身份与启动恢复

- `WorkspaceContext`（`Workspace/Context/WorkspaceContext.cs`）只有：
  - `SelectedEvidence`（`EvidenceRef`）与 `SelectedEvidenceChanged`；
  - `Unresolved` 源集合与 `UnresolvedChanged`；
  - `LastLocateFailure` 与 `LocateFailureChanged`。
- `EvidenceRef`（`Workspace/Context/EvidenceRef.cs`）字段：
  `SourceId`、`ChannelHandle`、`TimestampMicroseconds`、`ViewInstanceId`、`FrameIdRaw`、
  `FrameIsExtended`、`MessageName`、`SignalName`、`Origin`。
- 会话源 ID **不是稳定身份**：
  - `TraceSessionRegistry` 每次加载生成新 GUID（`Services/Trace/TraceSessionRegistry.cs:52-59`）；
  - `BundleSourceDto` 有 `SourceId`（录制时 id）与 `DisplayName`；`TraceSessionService`
    恢复时按 `DisplayName` 反查新主源（`TraceSessionService.cs:162-180, 222-227`）；
  - `DisplayName` 可改、可重复，**不能作为持久化身份**。
- `TraceSessionService.OpenSessionAsync` 会先卸载全部源、自动重定位、逐个加载并吞掉部分失败；
  没有“只读检查/计划/按决策执行”的两阶段 API。
- `EvidenceRef.SourceId` 不总是 Trace GUID：UDS offline 当前使用 `report.SourceId`
  （`UdsOfflineSourceTracker`），Signal 侧当前用会话 GUID；身份映射必须按域处理。
  本 spec §6.1 用 workspace 稳定 `src:<uuid>` 作为身份，内容哈希/文件指纹只作 locator，
  **这是新规则，不是现状描述**。
- **没有**时间光标、联动组、follow options；这些在总 spec §4.3/§8.1 有要求，但当前运行时未实现。

### 1.5 资源归属

| 资源 | 当前所有者 | 进 workspace 文件的方式 |
|---|---|---|
| `.tmtrace` 会话 | `TraceSessionLibrary` / `TraceSessionService` | 只存 bundle 引用与 SHA-256，不复制内容；内部源指纹/重定位仍归 bundle 服务 |
| DBC | `DbcService` / `DbcViewModel.LoadingFlow` | 引用 + 指纹 |
| ODX | UDS/ODX 服务 | 引用 + 指纹 |
| A2L | XCP/A2L 服务 | 引用 + 指纹 |
| ASC/BLF/MF4 | Trace 离线加载器（`UdsOfflineTraceLoader` 等） | 引用 + 指纹 |
| 标定参数集 | XCP 参数集服务 | 引用 + 指纹，不复制参数值 |
| Bench 卡片布局 | `BenchPanelStore` | 引用，不复制卡片内容 |

### 1.6 入口、启动自动恢复与退出

- `AppShell.xaml` 文件菜单当前没有工作区新建/打开/保存/另存为。
- 入口基线当前 88 条，pending 归零；`EntryBaselineReconciliationTests` 固定总数 88，
  并校验 `verification` 指向的实际测试正文与 `sourceEvidence`。
- 启动时 `App.xaml.cs:134-162` 在 `shell.Show()` 后异步执行
  `TraceSessionAutoSaver.ApplyAutoSnapshotAsync` 与 `ReplaySessionAutoSaver.ApplyAutoSnapshotAsync`；
  两条都可能实际应用 bundle 并弹提示。
- 退出守卫 `AppShell.ExitRisks` 当前覆盖刷写/脚本未保存/脚本运行/HIL 运行/试运行/
  ECU 编辑器未保存；没有 workspace dirty。
- `IMessageBoxPrompt.Confirm` 只有二选一（是/否），没有 Save/Discard/Cancel 三向接口；
  `OnClosing` 当前无条件调用 `SaveLayout()`。

### 1.7 本批必须补的缺口

1. 工作区文件没有 schema、文档模型与版本校验；旧布局没有一次性导入。
2. 保存失败仍可能被静默；新 Store 必须结构化返回，不能沿用旧 Store 的吞异常路径。
3. 浮动视图不捕获、不恢复几何；`ApplyModel` 忽略浮动；逐视图浮动状态表达不了浮动 Tab 组。
4. 资源没有引用/指纹；恢复时无法列出缺失/替换，无法建立资源—视图—证据依赖图。
5. 未知视图类型会被 `Prune` 当未知删掉；跨版本打开/保存会丢字段。
6. 共享证据没有持久化与恢复重绑定；会话源 ID 每次加载变化；时间光标/联动组运行时未实现。
7. 没有工作区新建/打开/保存/另存为/最近工作区命令，也没有 dirty 退出确认。
8. 打开指定工作区时，旧的 Trace/Replay AutoSaver 会与工作区恢复竞争。
9. 工作区切换/保存/退出之间没有单操作状态机，存在并发切换与半成品覆盖风险。

## 2. 目标、非目标与分批

### 2.1 目标

- 新增版本化 `.pcworkspace.json` 工作区文件，schema v1，包含：
  布局名称、视图类型/实例/lifecycle、停靠树、浮动窗口组、资源引用与指纹、
  会话源绑定、共享证据、时间光标/联动组的保留字段、未知字段原文。
- 新 `WorkspaceStore`：结构化加载/保存结果、原子替换、失败保留原文件、tmp 清理、
  dirty 只在成功替换后清除。
- 浮动几何按 **DIP（逻辑坐标）** 保存；恢复时按各显示器 `WorkArea` 夹取到可视区域。
- 旧 `layout.json` / `window-state.json` 一次性导入；按 §8.4 的固定顺序与中断语义执行；
  旧文件转只读保留，不删除、不改字节（导入操作期间）。
- 资源引用/指纹/恢复计划/依赖图；缺失/替换时用户明确选择，不静默替换、不自动换主源。
- 未知视图类型在原位置显示灰化占位，保留原始 JSON 子树；同 schemaVersion 内可无损读回。
- 工作区 UI：新建、打开、保存、另存为、最近工作区、重置当前布局、恢复出厂布局。
- 退出守卫覆盖 workspace dirty：保存 / 放弃 / 取消（三向）。
- 工作区切换/保存/退出由单一状态机串行化，避免并发切换与半成品覆盖。

### 2.2 非目标

- 不复制 `.tmtrace` 会话内容、参数集值、Bench 卡片内容、日志内容到 workspace 文件。
- 不保存凭据、API Key、密码。
- 不在本批实现“自动换主源”；资源缺失时只标记影响面并让用户选择。
- 不在 9a 实现联动组/follow options 的运行时行为；9b 再做（见 §11）。
- 不改变 `.tmtrace`、DBC/ODX/A2L/ASC/BLF/MF4 的既有格式与加载语义。
- 不实现跨进程工作区共享/锁文件/协作编辑。
- 不保证多浮动窗 z-order 与停靠组结构逐字节一致；只保证窗口组、实例与几何恢复。

### 2.3 分批

- **9a**：文档模型/schema v1、`WorkspaceStore`、布局与浮动窗口组、旧布局导入、
  dirty/退出、工作区 UI 命令、未知视图占位、资源引用/指纹/恢复计划的数据模型与核心校验。
- **9b**：资源恢复的完整 UX（重新定位/使用新文件/跳过）、依赖图影响面展示、
  共享证据与时间光标持久化/重绑定、联动组/follow options。
  AI 会话/Handoff 证据不在 workspace 中，AI 证据链接的持久化**未认领**（见 §11.2）。
- 9a 必须把 schema v1 的字段与不变量定稳，避免 9b 做破坏性修订；9a 完成时只能声称
  “工作区文件与布局/浮动/导入可用”，不得声称 §8 完整验收通过。

## 3. 工作区文档模型（schema v1）

### 3.1 文件形状

```json
{
  "format": "peakcan-workspace",
  "schemaVersion": 1,
  "name": "诊断复核",
  "createdWith": "PeakCan.Host/3.x",
  "views": [
    { "type": "trace", "instance": "trace#2", "lifecycle": "visible", "state": { } },
    { "type": "uds.logAnalysis", "instance": "uds.logAnalysis", "lifecycle": "hidden", "state": { } },
    { "type": "vendor.futureView", "instance": "vendor.futureView", "lifecycle": "visible", "state": { }, "raw": { } }
  ],
  "dockTree": {
    "root": { "kind": "leaf", "viewInstanceId": "trace#2" },
    "activeViewInstanceId": "trace#2",
    "floatingWindows": [
      {
        "left": 137.5, "top": 83.25, "width": 913.5, "height": 557.25,
        "layout": {
          "kind": "tabs",
          "viewInstanceIds": ["traceviewer", "vendor.futureView"],
          "activeIndex": 0
        }
      }
    ]
  },
  "resources": [
    { "id": "dbc-1", "kind": "dbc", "path": "dbc/vehicle.dbc", "pathKind": "relative",
      "fingerprint": "sha256:...", "role": "primary", "ownerViews": ["trace#2"] }
  ],
  "sessionBindings": [
    { "resourceId": "session-1", "viewInstance": "trace#2", "sourceDomain": "TraceViewer",
      "persistedSourceId": "src:9f3c1d2e-4a5b-6c7d-8e9f-0a1b2c3d4e5f", "bundleSourceId": "bundle-source-1",
      "sourceFingerprint": null, "sourceIndexHint": 0, "signalKey": null,
      "displayName": "main", "role": "primary" }
  ],
  "sharedEvidence": {
    "sourceDomain": "TraceViewer",
    "persistedSourceId": "src:9f3c1d2e-4a5b-6c7d-8e9f-0a1b2c3d4e5f",
    "bindingId": "trace#2:src:9f3c1d2e-4a5b-6c7d-8e9f-0a1b2c3d4e5f",
    "evidence": { }
  },
  "timeCursor": null,
  "linkGroups": [],
  "followOptions": {},
  "raw": { }
}
```

### 3.2 字段规则

- `format` 必须等于 `"peakcan-workspace"`；`schemaVersion` 为整数。
- `views[]`：
  - `type` 是目录 `ViewTypeId`（如 `trace`、`traceviewer`、`uds.logAnalysis`）；
  - `instance` 是 `viewInstanceId`；**单实例视图必须等于 `type`**（不使用 `"default"`）；
    多实例视图使用不透明唯一 id（如 `trace#2`）；
  - `lifecycle` 为 `visible|hidden`；
    - `visible` 必须**恰好出现一次**在 `dockTree.root` 或某个 `floatingWindows[].layout` 中；
    - `hidden` **不得**出现在停靠树/浮动窗口中；冷恢复映射为 `NotCreated`
      （不是 `Hidden`，避免对不存在的 attachment 调用 `SetVisible`）；
    - 首次唤回执行 `Materialize → Attach → Activate`，按**默认 placement** 放置；
      hidden 不保存原位置（schema 没有 hidden placement 字段；若将来要恢复原位置，
      另立显式字段，不复用被禁止的停靠树条目）；
    - 这是持久化投影：父 spec §5.1 的“Hidden 持有 View/VM”只适用于已物化的运行时
      Hidden，不适用于冷启动未物化状态；**本子 spec 对父 §5.1 的冷恢复语义显式覆盖**，
      父 spec 应在下一次修订同步此条；
  - `state` 是该视图的恢复状态，由 `IWorkspaceViewStateCodec` 读写；没有状态时写 `{}`；
  - 未知类型必须保留**整个原始条目**在 `raw`；已知类型也保留未知字段（`raw` 为原条目副本）。
- `dockTree`：
  - `root` 可为 `null`（空工作区、全浮动或全部隐藏）；
  - `activeViewInstanceId` 记录全局最后激活的可见实例（主区/右区/浮动统一），
    恢复时在布局建好后激活；缺省/null 时回退到活动 anchor/SelectedMainTabIndex；
  - `floatingWindows[]` 是**窗口组**，每组有 DIP 几何与内部 `layout`（可为 leaf/tabs/split）；
  - 每个 `floatingWindows[]` / `root` 节点保留未知字段（`raw`）；
  - 停靠树 + 浮动窗口内每个实例 id 必须唯一，且必须恰好对应一个 `views[]` 条目；
  - 未知 **dock 节点类型**：拒绝整个工作区（`UnsupportedNode`），保留原文件；
    “保留原文”只表示不修改原文件，**不表示该文档可恢复或可无损保存**。
- `resources[]`：
  - `id` 文件内唯一；
  - `kind` 默认枚举为 `dbc|odx|a2l|asc|blf|mf4|tmtrace|parameterSet|benchCards`；
    未知 `kind` 允许加载，状态 `Unsupported`，整条 `raw` 保留；
  - `path` 默认相对 workspace 文件目录；`pathKind` 为 `relative|absolute`；
  - `fingerprint` 为 `sha256:<64 hex>`，对实际打开内容计算；读取失败不写空指纹；
  - `role` 为 `primary|secondary`，但**主源关系以 `sessionBindings` 为准**；
  - `ownerViews` 是使用该资源的实例 id；
  - 未知字段保留在条目 `raw`。
- `sessionBindings[]`：
  - 每个**源**一行：`resourceId`、`viewInstance`、`sourceDomain`、`persistedSourceId`、
    `bundleSourceId`、`sourceFingerprint`、`sourceIndexHint`、`signalKey`、`displayName`、`role`；
  - `resourceId` 对 TraceLive/实时 Signal 允许为 `null`（没有可重放资源）；
    其他域必须非空；
  - `persistedSourceId` 是**workspace 分配的稳定 UUID**（`src:<uuid>`），所有域一致；
    它不代表 bundle 内部 id，跨会话/换 bundle 保持不变；
  - locator 用于恢复时找到当前源：
    - `bundleSourceId`：当前 bundle 的 SourceId（Trace/Replay，可为 null）；
    - `sourceFingerprint`：输入内容哈希（文件驱动源/UDS/Signal）；
    - `sourceIndexHint`：保存时 index，仅提示；
  - 不得使用可改、可重复的 `DisplayName` 作为身份；
  - 同一 view 可有多个 source binding（多源会话）；
  - 恢复时建立 `persistedSourceId → runtimeSourceId` 映射，供证据/光标重绑定。
- `sharedEvidence`：envelope，包含 `sourceDomain`、`persistedSourceId`、可选 `bindingId`、
  以及完整 `EvidenceRef`（`evidence` 子对象，含 `SourceId`、通道、时间戳、视图实例、
  帧/信号字段）；`EvidenceRef.Origin` 只是证据方向，**不能代替 `sourceDomain`**；
  9b 启用；9a 新建文档写 `null`，但**加载后的非空值必须原样透传**。
- `timeCursor`：`{ sourceDomain, persistedSourceId, seconds }`；9b 启用；
  9a 新建写 `null`，加载后透传。
- `linkGroups` / `followOptions`：9b 启用；9a 新建写空数组/空对象，加载后透传。
- 顶层 `raw`：保存整个 envelope 的未知字段（`JsonObject`），用于同 schemaVersion 向前兼容。

### 3.3 C# 模型

```csharp
public sealed record WorkspaceDocument(
    int SchemaVersion,
    string Name,
    IReadOnlyList<WorkspaceViewEntry> Views,
    WorkspaceDockTree DockTree,
    IReadOnlyList<WorkspaceResourceRef> Resources,
    IReadOnlyList<WorkspaceSessionBinding> SessionBindings,
    JsonNode? SharedEvidence,
    JsonNode? TimeCursor,
    JsonArray LinkGroups,
    JsonObject FollowOptions,
    JsonObject? RawEnvelope,
    string? OriginPath);          // 不序列化；Save As 需要旧路径

public sealed record WorkspaceViewEntry(
    string TypeId, string InstanceId, string Lifecycle,
    JsonNode State, JsonNode? Raw);

public sealed record WorkspaceDockTree(
    JsonObject? Root,
    string? ActiveViewInstanceId,
    IReadOnlyList<WorkspaceFloatingWindow> FloatingWindows,
    JsonNode? Raw);

public sealed record WorkspaceFloatingWindow(
    double Left, double Top, double Width, double Height,
    JsonObject Layout, JsonNode? Raw);

public sealed record WorkspaceResourceRef(
    string Id, string Kind, string Path, string PathKind,
    string? Fingerprint, string Role,
    IReadOnlyList<string> OwnerViews, JsonNode? Raw);

public enum WorkspaceSourceDomain
{ TraceLive, TraceViewer, Replay, UdsOffline, Signal, Unknown }

public sealed record WorkspaceSessionBinding(
    string ResourceId, string ViewInstance, WorkspaceSourceDomain SourceDomain,
    string PersistedSourceId, string? BundleSourceId, string? SourceFingerprint,
    int? SourceIndexHint, string? SignalKey, string DisplayName, string Role,
    JsonNode? Raw);
```

- 文档序列化使用 `JsonNode` 手写（与 `DockModel` 一致），不依赖 `JsonSerializer` 多态；
  未知字段原样写回。
- `WorkspaceDockTree` 与 `DockModel` 的转换：
  - 导入旧 `layout.json` 时，把 `DockModel.root` + 旧 `floating[]`（逐视图）转成窗口组；
  - 运行时 `ApplyModel` 使用窗口组；`DockModel` 需要扩展 `FloatingWindowState`
    （或新增并行模型），旧 `floating[]` 只作为 legacy 输入。

### 3.4 版本策略与不变量

- 当前只接受 `schemaVersion == 1`；`> 1` 返回 `NewerVersion`，不降级读取、不覆盖文件。
- **无损保证只限同一 `schemaVersion` 内的未知字段/未知视图**；跨 schemaVersion 不做无损承诺。
- 加载后校验：
  - `views[].instance` 全局唯一；单实例 `instance == type`；
  - 每个 `visible` 视图在 `root`/`floatingWindows` 中恰好出现一次；
  - 每个 `hidden` 视图不出现在 `root`/`floatingWindows`；
  - `root`/`floatingWindows` 中的每个 id 都有且仅有一个 `views[]` 条目；
  - `ownerViews`、`sessionBindings.viewInstance` 必须指向存在的视图；
  - `resources[].id` 唯一；`sessionBindings.resourceId` 必须存在；
  - 已知 `kind` 的资源指纹缺失/畸形 → 进入恢复计划并标 `Unresolved`
    （需要用户重新定位/重算），**不拒绝整个工作区**；
    指纹不匹配 → `Changed`；
    保存时哈希失败 → `CaptureFailed`，不得写空指纹；
    未知 `kind` 允许无指纹并标 `Unsupported`；
  - `lifecycle` 只允许 `visible|hidden`；未知值拒绝加载（`Corrupt`）。
- 新建文档才写默认 `null`/空数组/空对象；加载后的非空值必须透传，不得清空。
- 空工作区：`views=[]`、`dockTree.root=null`、`floatingWindows=[]` 是合法文档。

## 4. Store、保存事务、dirty 与退出

### 4.1 `WorkspaceStore`

新建 `Workspace/Layout/WorkspaceStore.cs`，在 `WorkspaceFileStore` 之上做文档序列化/校验：

```csharp
public enum WorkspaceLoadError
{ Missing, Corrupt, TooLarge, NewerVersion, UnsupportedNode, InvalidPath, IoError, Permission }

public enum WorkspaceSaveError
{ IoError, Permission, InvalidPath, Serialization, CaptureFailed }

public sealed record WorkspaceLoadResult(
    WorkspaceDocument? Document, WorkspaceLoadError? Error, string? Message);

public sealed record WorkspaceSaveResult(
    bool Ok, WorkspaceSaveError? Error, string? Message,
    IReadOnlyList<string> Warnings);
```

- **错误类型化**：`WorkspaceFileStore` 当前只返回字符串错误，无法可靠映射到枚举。
  实现时扩展 `WorkspaceFileStore` 的 `SaveResult`/`LoadResult` 携带
  `WorkspaceFileError`（在 catch 处保留异常类型），**不得靠解析错误字符串分类**。
  目录路径、空路径、非法字符必须映射 `InvalidPath`，不能落 `Corrupt`。
  错误映射固定：
  - JSON 解析失败 / schema 校验失败 / 未知 lifecycle / 未知 dock 节点 → `Corrupt`
    （未知 dock 节点单独用 `UnsupportedNode`）；
  - 文件不存在 → `Missing`；超过 8MB/有界读取超限 → `TooLarge`；
  - `schemaVersion > 1` → `NewerVersion`；
  - IO/权限异常 → `IoError`/`Permission`。
- `Save` 必须：
  1. 先序列化为 JSON（失败返回 `Serialization`，不写盘）；
  2. 用 `WorkspaceFileStore.Save` 写 tmp + 原子替换；
  3. 只有替换成功才返回 `Ok`；失败保留原文件、删除 tmp、返回结构化错误；
  4. **不得**在 `catch` 中只记日志。
- tmp：
  - 唯一后缀（如 `{path}.{guid}.tmp`），且必须与目标文件**同目录/同卷**；
  - 同一目标路径的保存串行化（`SemaphoreSlim` 或等价），避免并发保存互相覆盖；
  - tmp 清理只在**替换失败**路径：Move 失败 → 删除 tmp；删除失败 →
    `Ok=false` 的 `IoError`，原文件不变；
  - Move 成功已消费 tmp，不存在“替换成功后清理 tmp”这一步；
  - 保存前 best-effort 清理**陈旧 tmp**；只匹配同目录
    `{targetFileName}.*.tmp`，且仅删除未被其他进程锁定的文件；禁止宽泛通配；
    清理失败只进 `Warnings`，不阻塞替换；不得把陈旧 tmp 清理失败报成 `Ok=false`；
  - 测试 `Stale_Tmp_Cleanup_Does_Not_Delete_Active_Tmp`。
- 加载：
  - 先检查大小，再**有上限地读取**（最多 `MaxLoadFileBytes + 1`），避免检查后文件增长；
  - 接受 UTF-8 BOM；保存写无 BOM UTF-8；
  - 为 TOCTOU 测试提供 `IFileSystem` 或 `BeforeReadForTest` seam。
- `SaveAs(document, oldPath, newPath)`：
  - 从捕获时刻的绝对资源路径生成**独立副本**的新文档；
  - 优先写相对路径；跨盘/UNC/无法相对表示时写 `pathKind: "absolute"` 并在 `Warnings` 返回；
  - 保存成功后才提交当前路径/文档 `OriginPath`/MRU；失败时原文件、内存文档、当前身份均不变。

### 4.2 dirty 与 revision

- 新增 `WorkspaceSession`（或 `WorkspaceFlow` 字段）：
  - `Revision` 单调递增；`MarkDirty()` 只在**真实变化**时递增：
    布局/浮动拖动、实例新增/移除/可见性变化、资源引用变化、视图状态 codec 变化；
  - **`SaveLayout` 不是 dirty 来源**；它是保存动作，不能反过来置 dirty；
  - 恢复流程期间禁止 `MarkDirty`（否则打开工作区立即变脏）。
- 保存：
  - 捕获时记录 `captureRevision = Revision`；
  - 保存成功后只有 `Revision == captureRevision` 才 `IsDirty = false`；
  - 保存期间用户再编辑 → `Revision` 增长 → dirty 保持 true。
- 捕获/序列化失败：
  - `Capture` 可能抛 `NotSupportedException`（`AvalonDockLayoutSnapshot.cs:68-72`）；
  - 视图状态 codec 也可能失败；
  - 这些必须转成 `WorkspaceSaveError.CaptureFailed`，保持窗口/内存布局/dirty，
    向用户显示原因；原文件不变。
- 退出保存：
  - **选择同步保存**：`OnClosing` 在 UI 线程完成捕获、序列化、写盘；
  - 失败 → 取消退出、显示结构化错误、dirty 保持、窗口不关闭；
  - 不在退出路径 fire-and-forget；不先关窗再后台保存；
  - 磁盘满/权限拒绝时保留原文件、保持 dirty。

### 4.3 三向退出提示与顺序

- 新增 `IWorkspaceClosePrompt`：

```csharp
public enum WorkspaceCloseChoice { Save, Discard, Cancel }

public interface IWorkspaceClosePrompt
{
    WorkspaceCloseChoice Ask(string title, string message, Window? owner);
}
```

- `OnClosing` 完整顺序（必须按此顺序实现，不能把 workspace 保存插到中间）：
  1. **先检查协调器 `State == Idle`**；非 Idle → 取消关闭并提示“工作区操作进行中”，
     不弹任何其他确认；通过后**立即原子设置 `State = Closing`**，再进入后续确认；
     任一风险/草稿/三向提示取消、保存失败都必须回到 `Idle`；
     测试 `Closing_Acquired_Before_Prompts_And_Released_On_Cancel`；
  2. 现有 `ExitRisks`（刷写/脚本/HIL/编辑器）二选一确认；取消 → 不退出；
     **`WorkspaceDirty` 不放进这个二选一 `ExitRisks`**，避免先 Yes/No 再三向提示；
  3. 现有 `FlushScriptDraft` 及其失败二次确认；取消 → 不退出；
  4. 若 `WorkspaceSession.IsDirty` → 三向提示：
     - `Save` → 调用协调器内部 `SaveCore()`（可在 `Closing` 状态执行，绕过公共
       Idle 门）；失败 → 取消退出；
     - `Discard` → **不写 workspace**，也不执行旧 `SaveLayout()`；
     - `Cancel` → 取消退出；
     若 **not dirty** → 直接进入第 5 步，不弹三向提示；
  5. **clean 状态，或 dirty 且 Save 成功/Discard 后**，执行不可取消的收尾写入：
     HIL 状态、窗口几何（best-effort/log-only，失败不取消退出）；
     `App.OnExit` 的 Trace/Replay `TrySaveAutoSnapshotAsync`
     是 `OnClosing` 返回、窗口关闭后由 WPF `OnExit` 驱动的后续阶段，不在
     `OnClosing` 内同步执行（这些是既有会话文件副作用，不属于 workspace；
     Discard 只放弃 workspace 布局，不抑制会话 auto-save）；
  6. workspace Save 之后不得再有可取消分支（否则“Discard 不写 workspace”会被破坏）。
- **Closing 重入**：同一窗口在 `State == Closing` 时再次触发 `OnClosing`：
  - 若是当前 Save 成功后的继续关闭 → 允许继续；
  - 用户发起的嵌套 workspace 命令 → 拒绝；
  - 测试 `Nested_Dispatcher_Close_After_Save_Still_Exits`。
- 测试：`Exit_After_Workspace_Save_Has_No_Cancel_Branch`；
  `Closing_NonIdle_Is_Rejected_Before_Other_Prompts`；
  `Clean_Exit_Still_Runs_Final_Writes`（无 dirty 时不弹三向，仍执行 HIL/几何收尾，
  并确认 `App.OnExit` 的 AutoSaver 阶段发生）。
- 切换工作区/保存进行中（`WorkspaceCoordinator` 非 Idle）时，`OnClosing` 直接取消并提示；
  不允许在切换中保存或退出。
- 放弃/取消/失败路径均不得写 workspace 文件。

## 5. 工作区切换、布局、浮动与旧布局导入

### 5.1 单操作状态机与唯一恢复协调器

新增 `WorkspaceCoordinator`，状态：

```csharp
public enum WorkspaceOperation
{ Idle, Preparing, AwaitingResourceChoices, TearingDown, Restoring, Saving, Closing }
```

- 所有 New/Open/Save/SaveAs/Closing 入口先检查 `State == Idle`；非 Idle 时拒绝并提示
  “工作区操作进行中”。
- `Save`/`SaveAs` 进入 `Saving`，完成后（成功或失败）回 `Idle`；
  `Closing` 进入 `Closing`，取消/失败回 `Idle`，成功退出进程。
- 组合操作必须走内部方法，不走公共入口：
  - `SaveCore()`：允许在 `Idle`/`Closing` 调用；
  - `SaveAsCore()`：允许在 `Idle`/`Saving` 调用（无路径 Save 转 SaveAs）；
  - 公共 `SaveCommand`/`SaveAsCommand` 仍只在 `Idle` 可用；
  - 状态迁移：
    - `Idle → Saving → Idle`；
    - `Closing → Saving`：保存成功 → 回 `Closing` 并继续退出；保存失败/用户取消退出
      → 回 `Idle`（窗口保留，dirty 保持）；
    - `Saving → SaveAsCore → Saving`。
  - 测试：Closing→Save 成功/失败；无路径 Save→SaveAs 成功/失败。
- 每次 Open/New 递增 `Generation`，并为每次操作创建独立 `OperationToken`（CTS）；
  成功/取消/失败终态统一取消 token；continuation 必须检查 token，不能只看 generation。
- 启动 AutoSaver 门闩也使用同一 generation（见 §5.3）。
- 测试：Prepare/Restore/Saving 期间再次 Open/Save/SaveAs/Closing 被拒绝；
  晚到结果在操作已回 Idle 后、或下一代操作期间到达均不生效。

### 5.2 切换事务阶段

New/Open 必须按以下阶段执行；任一步取消/失败都不得把当前工作区身份指向新文件：

1. **Prepare**：读取并校验文档，构造完整恢复计划（资源状态、依赖图、视图状态）；
   不修改当前工作区、不卸载现有源。
2. **Risk confirm**：汇总当前 dirty、运行中的任务（刷写/脚本/HIL/Bench 等）与各视图关闭风险；
   任一用户取消 → 不做任何拆除、不切换身份。
3. **Resource choices**：用户完成缺失/替换资源选择（9b 完整 UX；9a 至少阻塞项确认）。
4. **Teardown**：
   - 先按阶段 2 的确认执行停止（Script/HIL/Bench/UDS/刷写等既有 stop 路径）；
     停止失败 → 中止切换，旧工作区保持，不进入拆除；
   - **从第一次破坏性拆除开始**立即进入部分切换态：
     `CurrentPath = null`、`IsDirty = true`、`Revision++`；旧文件保持不变；
   - 再用 `Remove` 策略关闭视图，不再逐视图弹确认（风险已在阶段 2 一次性确认）；
   - 任何拆除失败 → 保持 untitled/dirty，显示错误；**不得**保留旧 `CurrentPath`。
5. **Build skeleton**：`ApplyModel` 一次性构建停靠树 + 浮动窗口组空骨架。
6. **Restore**：恢复 bundle/资源/视图状态；任何失败进入“部分恢复”状态：
   `CurrentPath = null`（未命名工作区）、dirty 置 true、不切换 MRU、不把身份指向新文件；
   显示结构化错误并保留旧文件原样。
   **骨架不变量**：骨架构建/恢复失败后，要么完整恢复一个可继续操作的骨架，
   要么原子替换为明确的空/默认骨架；禁止留下不可保存的半棵树。
   **fallback 保存投影**：未恢复/跳过项使用**原始文档的 dockTree/views**，
   已恢复或用户后续编辑的项使用 live capture；保证 visible 恰好一次、hidden 不在树；
   测试 `Skeleton_Failure_Then_Save_Reloads_With_Original_Recoverable_Refs` 与
   `Skeleton_Failure_Edit_Then_Save_Uses_Live_Layout`。
7. **Activate & commit**：激活活动视图；**最后**提交 `CurrentPath`、dirty 基线、MRU。
   提交后旧工作区不再可回退。

- `ApplyModel` 现有约束“已有附件时拒绝重建”（`AvalonDockWorkspaceHost.cs:108-123`）
  由阶段 4 保证：拆完再建。
- 状态迁移（必须实现为显式表，不能靠隐式 return）：
  | 事件 | 结果状态 | 内存身份 |
  |---|---|---|
  | Prepare 取消 / 风险确认取消 | `Idle` | 旧 `CurrentPath`/dirty/布局不变 |
  | 停止失败 | `Idle` | 旧 `CurrentPath`/dirty/布局不变 |
  | 首次拆除后任意失败 | `Idle` | `CurrentPath=null`、dirty=true、旧文件不变 |
  | 部分恢复失败 | `Idle` | `CurrentPath=null`、dirty=true、旧文件不变 |
  | 成功 commit | `Idle` | 新 `CurrentPath`、dirty=false、MRU 已提交 |
  | Save/SaveAs 完成（成功或失败） | `Idle` | 失败保持原身份/dirty |
  | Closing 取消/失败 | `Idle` | 不退出、不写 workspace |
- 测试：
  - 取消不改变运行任务；
  - 拆除第 2/N 个视图失败：旧工作区 clean 与 dirty 两种起点都进入 untitled/dirty，
    旧文件字节不变；
  - 中途失败不切换身份；成功后才进 MRU；
  - **成功 Open 后紧接着 Save/Closing 不被拒绝**（证明状态回到 Idle）。

### 5.3 启动模式与 AutoSaver 门闩

- 启动模式显式化：
  - `NormalStartup`：保留现有 Trace/Replay AutoSaver 提示与应用（`App.xaml.cs:134-162`）；
  - `OpenWorkspace(path)`：**抑制**两条旧 AutoSaver 的提示与应用，由工作区协调器
    先恢复 bundle，再重绑定证据；
  - `OpenWorkspace` 期间晚到的 AutoSaver 结果必须丢弃（generation/latch），不得覆盖
    刚恢复的会话；
  - 工作区恢复失败/取消后，也不得让旧 AutoSaver 补跑。
- 测试：打开指定工作区时两条 AutoSaver 均不应用、不弹提示；晚到结果被丢弃；
  普通启动仍保留旧提示作为对照。

### 5.4 浮动捕获与恢复

- 捕获：
  - `AvalonDockLayoutSnapshot.Capture` 遍历 `manager.Layout.FloatingWindows`，
    按**窗口组**写入 `WorkspaceFloatingWindow`：窗口 DIP 几何 + 内部 `layout`（leaf/tabs/split）；
  - 浮动视图从停靠树中排除，保证实例 id 唯一；
  - 多个视图共享一个浮动窗口时，只生成一个窗口组，不拆成多个窗口。
- 恢复：
  - `ApplyModel` 扩展后仍**只允许在无附件时调用**（阶段 4 拆完后），一次性构建
    `root` 与 `floatingWindows` 的空骨架；浮动窗口内的 `LayoutAnchorable` 已处于浮动状态；
  - `Attach` 只就地填充空骨架，不新建第二个停靠锚点；
  - `DefaultPlacement.Floating` 在“已是 saved floating skeleton”时**不得再次 Detach**；
    `WorkspaceViewController` 必须通过 `_host.IsViewPlaced(id)`（或等价）判断，
    **不得只查停靠树**；
  - 扩展 `ApplyModel` 把浮动窗口组写进 `_manager.Layout.FloatingWindows`；
    现有 `HasAnchorFor` 走 `Layout.Descendents()`，已能看到浮动锚点，
    **不要为此改谓词本身**；`IsViewPlaced` 需确认覆盖浮动并加测试；
  - 恢复顺序：骨架 → Attach → 视图状态 → 激活；不在 Attach 后再搬动窗口。
- 几何与 DPI：
  - 文件存 DIP；恢复时按各显示器 `WorkArea` 做可见面积校验，而不是只看
    `SystemParameters.VirtualScreen*`；
  - 完全不可见（显示器断开）时回落到主显示器可视区域并记录 warning；
  - DPI 换算/夹取抽成可注入的纯逻辑（`IWorkspaceScreenGeometry`），STA 测试只验接线；
    真实 DPI 改变/显示器断开列入 UIA 或人工验收，不列为 offscreen 自动通过。
- AvalonDock 5.1.0 的全局 `DockAllFloatingWindows` 副作用：
  - **单视图关闭**：capture 所有浮动窗 → `DockAllFloatingWindows` → 关闭目标 →
    重新 float 未受影响窗口（保留原 group 归属、几何、active tab）；
  - **批量 teardown**：关闭所有浮动视图，不重新 float；禁止在 teardown 循环里
    反复 re-float 造成窗口重建；
  - 多浮动窗 z-order/停靠组结构不保证逐字节一致，但实例与几何必须恢复；
  - 该限制写入实施台账。

### 5.5 旧布局导入（§8.4）

- 默认工作区路径：`%APPDATA%/PeakCan.Host/default.pcworkspace.json`。
- 最近工作区：最多 **10** 条，保存在 `%APPDATA%/PeakCan.Host/workspace-recent.json`。
- 发现顺序：
  1. 命令行/最近工作区显式路径；
  2. 默认工作区路径（存在且通过校验 → 直接使用，不导入）；
  3. 无有效工作区 → 尝试旧文件导入。
- 固定顺序：
  1. 读取 `layout.json` / `window-state.json` 并校验（缺失/损坏/超限分别处理，不抛到用户面前）。
     **格式校验**：`layout.json` 必须为 `layout/v1`，`window-state.json` 必须为
     `window-state/v1`；版本不匹配 → 导入失败（结构化），不修改旧文件，
     不得把未知版本当有效数据。
  2. 生成新工作区内容：
     - `layout.json.dockLayout` → `dockTree.root`（`DockModel.Deserialize`）；
     - `layout.json.instanceTypes` → `views[].instance` 映射；
     - `selectedMainTab`/`selectedRightTab` 下标 → 按当前目录/骨架解析成视图 id 的激活项；
     - `visibleMainTabs` → **仅把目录中存在、但不在可见子集内的主视图置为 `hidden`**；
       `null`/空串 = 全部可见；未知 key 忽略并 warning；不得把可见项隐藏；
     - `rightPanelWidth` → 用 `LegacyLayoutMigration.RightPanelWidthToRatio(width, totalWidth)`
       换算；`totalWidth` 取当前停靠区宽度/窗口宽度；
       **若 `dockLayout` 的根节点恰好是“主区域|右栏”分屏，以根分屏比例为准，
       不再用旧像素宽度覆盖**（新增 `LegacyLayoutMigration.TryGetRootRightPanelRatio`，
       只匹配根分屏；不使用递归 `TryGetRightPanelRatio`）；
     - `compactTables` → `views[]` 中的布局偏好状态（或文档级 `layoutPreferences`；
       实现计划定死，不得静默丢失）；
     - `window-state.json` 的 `MultiFrame`/`BenchPanel` 几何 → 对应视图的**单视图浮动窗口组**
       （`multiframe`/`bench`）；`AppShell` 几何继续留在 `window-state.json`；
       已退役 `TraceViewer` 键忽略。
  3. 原子写入默认工作区文件（tmp + 替换）；写已有目标前必须先完整校验。
  4. **重新读取**新文件并校验结构完整；只有这一步成功才算“新文件有效”。
  5. 写入导入完成标记（`%APPDATA%/PeakCan.Host/workspace-import.json`，含
     `schemaVersion`、`importedAt`、`sourcePaths`、`workspacePath`、`skipped`）。
     **marker 是辅助审计信息**：步骤 5 失败不把已有效的工作区回滚为失败；
     保留工作区、返回 warning，下次启动以有效工作区为准。
  6. 停写范围：
     - `LayoutStateStore` 整体停写；
     - `WindowStateStore` 停止 `MultiFrame`/`BenchPanel` 旧键写入，**继续读写 `AppShell`**；
       保存时过滤已迁移键，避免把它们重写回文件；
     - “旧文件字节不变”只保证**导入操作前后**；之后 AppShell 正常保存会合法改变
       `window-state.json`。
- 仲裁：
  - 已有有效工作区 → 以工作区为准，即使标记丢失也不重导；
  - 标记损坏/路径失效 → 视为缺失，但若已有有效工作区仍不重导；
  - 用户选择“跳过导入” → 标记写 `skipped: true`，后续启动不再提示；
  - 导入失败 → 保留旧文件原样、不写标记、不覆盖已有工作区；提示失败原因与“重试/跳过”；
    不得每次启动静默重试并刷屏（每次启动最多一次提示）。
- 旧文件保护：导入操作前后对 `layout.json`/`window-state.json` 做 SHA-256/字节比较，
  不得在导入过程中改写、删除或改字节。

### 5.6 重置布局

- “重置当前布局”：恢复当前预设初始组合，需确认；不删除日志/会话/参数集/Bench 卡片。
- “恢复出厂布局”：恢复应用默认组合，需确认；同样不删除资源。
- 重置只改布局/浮动，不清 workspace 的资源引用、会话绑定与视图状态。

## 6. 资源引用、会话绑定、指纹与恢复计划

### 6.1 资源与会话源身份

- 资源级 `role` 只表达“该文件在文件内的大致用途”；**主源关系以 `sessionBindings` 为准**。
- `sessionBindings` 建立（每个源一行）：
  - `resourceId` → bundle/文件；
  - `viewInstance` → 使用它的视图；
  - `persistedSourceId` 是**workspace 分配的稳定 UUID**（`src:<uuid>`），所有域一致；
    它不代表 bundle 内部 id，跨会话/换 bundle 保持不变；**不写回 bundle**；
  - locator（只用于找当前源，**不是身份**）：
    - `bundleSourceId`：当前 bundle 的 SourceId（Trace/Replay，可为 null）；
    - `sourceFingerprint`：输入内容哈希（文件驱动源/UDS/Signal）；
    - `sourceIndexHint`：保存时 index，仅提示；
    - `signalKey`：Signal 侧 key（文件驱动/实时）；
  - 恢复匹配顺序（所有域一致；候选集显式定义）：
    1. `bundleSourceId` 非空：
       - `S` = 匹配该 ID 的候选集合；`C` = `S` 中 `sourceFingerprint`
         为空或一致的候选集合；
       - `|C| == 1` → 选它；
       - `|C| > 1` → 用户选择；
       - `|C| == 0` 且 `|S| > 0` → 用户选择/unresolved（**ID 冲突，不 fallback**）；
    2. `bundleSourceId` 未命中/为空：`F` = 匹配非空 `sourceFingerprint` 的候选集合；
       - `|F| == 1` → 选它；`|F| > 1` → 用户选择；
    3. 无 ID/fingerprint 命中：`sourceIndexHint` 有效且该 index 的
       `sourceFingerprint` 匹配 → 选它；
    4. 否则 unresolved / 用户选择；
    **不得仅按 index 或 DisplayName 自动接线**；
  - 域差异只在 locator 的可用性：
    - Trace/Replay：bundleSourceId + fingerprint + indexHint；
    - TraceLive：没有可重放输入，重启后无法映射 → unresolved，不得假装恢复历史行；
    - UDS offline：fingerprint 是**原始 ASC/BLF 字节哈希**（不是含随机 ReportId 的序列化报告）；
    - Signal（文件驱动）：输入文件指纹 + signalKey；
    - Signal（实时流）：没有可重放输入，只保存稳定 id/display name；重启后无法映射 →
      unresolved，不得假装恢复历史行；
    - 未知域：保留原文，标 unresolved；
  - `(sourceDomain, persistedSourceId)` 在 `sessionBindings` 内必须唯一；
    **同域同 ID 重复 → `Corrupt`**；**不同域相同字符串 → 合法且独立**，
    各自维护 unresolved 状态，不得互相影响；
  - `persistedSourceId` 必须匹配 `src:<uuid-D-lowercase>`：
    `Guid.TryParseExact(value[4..], "D", out var g)` 且 `g.ToString("D") == value[4..]`
    （小写规范）；否则 `Corrupt`；
  - 恢复时由 `TraceSessionService` 等恢复 bundle 后，返回
    `(sourceDomain, persistedSourceId) → runtimeSourceId` 映射；
    **不得依赖 DisplayName 消歧**。
- `UseNew`/`Relocate`：
  - 稳定 `persistedSourceId` **不变**，只更新 locator（path/fingerprint）；证据/光标无需迁移；
  - 若用户选择“作为新源”，创建新 binding，并走
    `WorkspaceReferenceMigrationPlan`（all-or-nothing）：列出所有受影响的
    `sessionBindings`/`sharedEvidence`/`timeCursor`；任一更新失败/取消 →
    所有引用、`Revision`、`IsDirty` 均不变，不允许半迁移；
  - 提交成功后 `Revision++`、`IsDirty=true`；
  - 只有用户确认并保存后才写回文档；`Skip`/未匹配保留原引用并 unresolved；
  - **普通 workspace Save/SaveAs 不得修改任何被引用的资源文件**（`.tmtrace` 等只读）。
- Trace bundle 内部引用迁移（`ApplyDecisions` 内）：
  - 用 `bundleSourceId → runtimeSourceId` 映射更新 `MasterSourceId`、
    `WatchedSignals[].SourceId`、`SignalGroups[].SignalKeys`，以及图表/viewport
    `effectiveKey` 中嵌入的运行时 source id；
  - **all-or-nothing**：
    1. 加载前预检：持久化复合键唯一性（同域同 ID 重复 → `Corrupt`）、
       已选映射的引用完整性、复合 key 可解析性（含 group key 的
       `CAN_ID.SignalName[.SourceId]`、viewport key）；
       运行时 locator 多候选走 choice，**不视为预检失败**；
    2. 在 **独立 staging registry/service**（非 singleton）中加载 bundle：
       detached watch/group/master 集合、抑制 `SourcesChanged` 等 live 事件、
       确定性 Dispose；当前会话不卸载；
    3. 解析完整 `bundleSourceId → runtimeSourceId` 映射，在侧边构造新的
       master/watch/group/viewport 集合；在 UI 线程一次性 swap/commit；
       引用重写失败 → 全部不提交（all-or-nothing）；
       测试断言 staging 期间 live `SourcesChanged`/collection/master/DBC/evidence 不变；
    4. staging 加载失败 → 丢弃 staging，当前会话保持不变（真回滚）；
       测试 `StagingLoadFailure_LeavesCurrentSessionUnchanged`；
       若提交后源加载失败 → 进入 untitled/dirty 部分恢复，原引用/overlay 保留、
       骨架保持可用；测试 `PostCommitLoadFailure_Enters_PartialRestore_UntitledDirty`；
  - 重复/缺失显式失败，**不按 DisplayName 回退**；
  - 这是 workspace 恢复的 runtime-only 迁移，不改变普通 `OpenSessionAsync` 的既有语义；
  - 测试：多源、同名源、非主源 watch row、group signal key、viewport key、
    staging 加载失败当前会话不变、提交后加载失败进入 partial-recovery。
- Viewports：**只归 TraceViewer 的 ChartViewModel**；
  - Trace（实时表）与 Replay 没有 chart subplots，空 `Viewports` 是正确行为，
    **不要求补**；
  - TraceViewer 必须在快照中 `CaptureViewports()`，恢复时在 series/Plot 建立后
    `ApplyViewports()`；
  - 未物化/hidden TraceViewer：保存保留原始 viewport，首次物化后延迟应用；
  - 测试：cold/hidden 保存→加载→首次物化往返，前置 `Viewports.Count > 0`、
    非空 Plot、有限轴，覆盖 source+message 前缀与无 message-name 两种键，
    断言 XMin/XMax/focus/collapse。
- AI Handoff 持久化**不在本批**：workspace 不保存 AI messages/pending evidence；
  `HandoffEvidence.SourceId`/`Anchor.SourceId` 的持久化迁移未认领（见 §11.2），
  不进入迁移计划。
- 共享证据/时间光标保存 `(sourceDomain, persistedSourceId)`，恢复后通过映射重绑定；
  映射缺失时保留原文，标记 unresolved，不得把 `SourceId` 置 null 或改写。
- `Relocate`/`UseNew` 后源身份可能变化：必须要求显式源匹配（用户确认或稳定 id 相同），
  禁止按 DisplayName、数组位置或同名文件自动接线；无法匹配则 unresolved。
- `.tmtrace`：
  - workspace 资源引用哈希 **bundle 文件本身**（SHA-256）；
  - bundle 内部源（ASC/BLF 等）的指纹/自动重定位仍由 `TraceSessionLibrary` 管理；
  - **打开指定工作区时，禁止未经用户确认的 bundle 内部自动换源**；
    自动重定位结果必须进入恢复计划并让用户确认；
  - 普通启动的 AutoSaver 行为不受影响（见 §5.3）。
- 两阶段恢复 API（新增，不能复用会先卸载的 `OpenSessionAsync`）：
  1. `InspectBundle(path)`：只读检查 bundle 元数据、内部源、路径/指纹，**不卸载当前源**；
  2. `PlanRestore(inspection)`：**不接收用户决策**，返回资源状态/影响面/可选项；
  3. 用户决策；
  4. `ApplyDecisions(plan, decisions)`：按决策卸载/加载/重定位，返回源映射；
  - 顺序固定为 `Inspect → PlanRestore → 用户决策 → ApplyDecisions`；
    前两步只读，决策前不得卸载、重定位或应用任何 bundle。
- `ReplaySessionAutoSaver` 的 bundle 恢复路径同样使用等价的 `Inspect/Plan/Apply` 门闩，
  不能只处理 Trace。

### 6.2 资源引用与指纹

- 每个资源由 `IWorkspaceResourceProvider` 处理（按 `kind` 注册）：
  - `string NormalizePath(string path, string workspaceDir)`；
  - `string? ComputeFingerprint(string path)`：对**实际打开内容**流式计算 SHA-256；
  - `WorkspaceResourceStatus Inspect(WorkspaceResourceRef reference, string workspaceDir)`；
  - `bool TryOpen(...)` / `bool CanRestore(...)`。
- 路径规则：
  - 相对路径一律相对 workspace 文件目录，**不按进程 CWD**；
  - Windows 比较大小写不敏感；统一分隔符；拒绝盘符相对路径（`C:foo`）；
    `..` 规范化后允许指向工作区目录之外；
  - 跨盘/UNC 无法相对表示时写 `pathKind: "absolute"`；
  - Save As 时按新目录重写相对路径；无法相对表示的保持 absolute 并 warning。
- 指纹：
  - `sha256:<lowercase hex>`；大文件流式计算，不整文件读入内存；
  - 读取失败 → `Missing`，**不登记空指纹**；
  - 同一路径内容变化 → `Changed`，不得自动接受新文件。
- 未知 `kind`：`Unsupported`，保留整条 raw，不阻塞其他资源。

### 6.3 恢复计划、决策与依赖图

```csharp
public enum WorkspaceResourceState
{ Ok, Missing, Changed, Unresolved, Unsupported }

public enum WorkspaceResourceDecision
{ Pending, Relocate, UseNew, Skip }

public sealed record WorkspaceResourcePlan(
    WorkspaceResourceRef Reference,
    WorkspaceResourceState State,
    WorkspaceResourceDecision Decision,
    string? ResolvedPath,
    string? ResolvedFingerprint,
    IReadOnlyList<string> AffectedViews,
    IReadOnlyList<string> AffectedEvidence);

public sealed record WorkspaceRecoveryPlan(
    IReadOnlyList<WorkspaceResourcePlan> Resources,
    bool HasBlockingIssues,
    IReadOnlyList<string> Warnings);
```

- 恢复前先构造完整计划，再修改当前工作区。
- 依赖图：资源 → `ownerViews` → `sessionBindings` → 共享证据/时间光标。
- 缺失/替换时列出：
  - 受影响的视图实例；
  - 主源（`sessionBindings.role == primary`）与共享证据；
  - 跳过该资源会导致哪些视图进入空态/不可恢复。
- 用户决策：
  - `Relocate`：选择新路径并重算指纹；
  - `UseNew`：接受指纹变化，记录 `Changed`；
  - `Skip`：视图保留占位/空态，原引用保留在文档中。
- **不得自动换主源**；主源缺失时视图进入 unresolved/空态，用户明确选择后才恢复。
- 文档更新规则：
  - 默认保留原始引用；只有用户显式 `UseNew`/`Relocate` 并保存后，才更新 `path`/`fingerprint`；
  - `Skip` 不删除原引用，下次打开仍可重新定位。
- **部分恢复失败的保存投影**：
  - 内存维护 `WorkspaceRecoveryOverlay`：原始文档 + 已成功恢复项 + 未恢复/跳过项；
  - item key 固定为 `view:<instance>`、`resource:<id>`、
    `binding:<sourceDomain>:<src>`、`dock:<path>`；
  - 每个 item 记录 `Origin = Original | Live`；
  - **未恢复/跳过** → 保存原始引用/`state`/`lifecycle`；
  - **已恢复或用户后续编辑** → 保存 live capture，不得再回写原始 state；
  - dock 树 splice：已放置/已恢复的子树用 live capture；未恢复视图保留原始子树；
  - 保存成功后 overlay 被成功保存的文档替换，下一次保存以新文档为底座；
  - 不得把占位符或空状态写成“已恢复”；
  - 测试：资源失败 → 保存 → 重载仍保留原引用且可再次恢复；
    `PartialRestore_Edit_Then_Save_Uses_Live_State`；
    以及 `PartialRestore_Repeated_Save_Does_Not_Resurrect_Original`。
- 线程：
  - 文件读取/哈希/恢复计划可在后台线程；
  - `ApplyModel`、`Attach`、teardown、视图状态应用必须在 WPF UI 线程；
  - 不得把“计划后台执行”扩成“布局操作后台执行”。

### 6.4 资源缺失/替换 UX

- 打开工作区时，若 `HasBlockingIssues`：
  - 弹出资源恢复对话框，逐项列出状态、路径、受影响视图/证据；
  - 用户可批量“全部跳过”或逐项选择；
  - 选择结果写入恢复计划，再执行布局/视图恢复。
- 未知视图/未知资源不阻塞其他项；在占位/状态栏明确标注。
- 不把“缺失资源”静默替换成新文件，也不把空白视图报告为恢复成功。

## 7. 共享证据、时间光标与联动组（9b）

### 7.1 共享证据

- `sharedEvidence` 保存完整 `EvidenceRef`，其中 `SourceId` 是 `persistedSourceId`。
- 映射键是 `(sourceDomain, persistedSourceId)`，其中 `persistedSourceId` **一律是
  `src:<uuid>`**；locator（bundleSourceId/fingerprint/indexHint/signalKey）只用于找到
  当前源，**不进入映射键**：
  - `EvidenceOrigin` 是证据方向（Trace/Signal/Uds），**不是源域**；
  - `sourceDomain` 来自 `sessionBindings`，区分 TraceLive/TraceViewer/Replay/UdsOffline/Signal；
  - 所有域统一：`(sourceDomain, src:<uuid>) → runtimeSourceId`；
  - 未知域：保留原文并 unresolved。
- 重复 `(sourceDomain, persistedSourceId)` 的 binding 在加载时直接 `Corrupt`，
  **不存在 choice 分支**；
- 在 §6.1 的优先级判定之后，单个 binding 的 locator 仍命中**多个候选运行时源**时：
  - 不得取第一条；必须要求用户选择或保持 unresolved；
  - 选择结果写入恢复计划，不自动改写文档；
  - 命名测试 `Multiple_Candidates_Matching_Locator_Requires_Choice`。
- 复合键类型与 API：

```csharp
public readonly record struct WorkspaceSourceKey(
    WorkspaceSourceDomain SourceDomain, string PersistedSourceId);

// WorkspaceContext 新增重载；现有 string API 保留
void MarkUnresolved(WorkspaceSourceKey key);
void MarkResolved(WorkspaceSourceKey key);
bool IsUnresolved(WorkspaceSourceKey key);
event Action<WorkspaceSourceKey>? WorkspaceUnresolvedChanged;
```

  - 现有 `MarkUnresolved(string)`/`UnresolvedChanged` 继续服务运行时 source id；
  - workspace 恢复路径用复合键，避免不同域同字符串互相误判；
  - 持久化 `EvidenceRef.SourceId` 是 `src:<uuid>`；重绑定后运行时 `EvidenceRef.SourceId`
    替换为 `runtimeSourceId`，并保留 `WorkspaceSourceKey` 映射；
  - **桥接**：映射建立后，协调器必须同时更新复合键与 string 运行时集合
    （`MarkResolved/MarkUnresolved(runtimeSourceId)`）；未映射的 persisted-only
    证据只进复合集合；`EvidenceLocator` 等现有消费者继续使用 string runtime id；
  - 测试：未解析复合键在重绑定后使 `IsUnresolved(runtimeEvidence)` 为 true；
    不同域同字符串互不影响。
- 恢复顺序：先恢复资源/会话 bundle，建立源映射，再重绑定证据；
  映射缺失时 `MarkUnresolved(new WorkspaceSourceKey(sourceDomain, persistedSourceId))`，
  **保留原文**。
- 重绑定使用 `WorkspaceContext.SetCurrentEvidenceWithoutBroadcast` 或受控发布，
  不得在恢复过程中触发定位回环。
- AI 证据链接：本批**不持久化 AI 会话/Handoff 证据**，因此不做 AI 链接恢复；
  `EvidenceLinkResolver` 只在当前会话内工作，不读取 workspace。该能力未认领（§11.2）。

### 7.2 时间光标

- `timeCursor` 保存 `{ sourceDomain, persistedSourceId, seconds }`；
- 恢复时按 `(sourceDomain, persistedSourceId)` 映射到运行时源；映射缺失时：
  - 文件中的原引用**保留**；
  - 运行时 `WorkspaceContext.TimeCursor` 置 null 并标记 unresolved；
  - 不得把文件中的原引用改写为 null。
- 本批只做最小持久化，不新增跨视图光标联动行为（联动组在 7.3）。

### 7.3 联动组与 follow options

- 9b 定义 `linkGroups[]` 与 `followOptions{}` 的运行时模型：
  - 每个组包含视图实例 id 列表与同步维度（时间光标/选中证据/可视范围）；
  - follow options 记录各视图是否跟随组；
- 9a 只保留空数组/空对象字段，不实现运行时联动；加载后的非空值必须透传。
- 若 9b 不做，则 §8.1 的联动组一行在验收表中明确标记“未认领”，不得声称完整。

## 8. 未知视图、未知节点与向前兼容

### 8.1 未知视图占位

- 加载时 `views[]` 的 `type` 不在目录：
  - 创建灰化占位视图（`WorkspaceUnknownView`），标题包含原始 `typeId`；
  - 按 `lifecycle`：`visible` 在原位置/原尺寸放入停靠树或浮动窗口；`hidden` 登记但不物化；
  - 保留该 `views[]` 条目的完整 JSON（含 `state`、未知字段）；
  - 保存时原样写回，不丢字段、不改 `type`/`instance`。
- 控制器必须有一条明确的 workspace-only 路径：
  - `WorkspaceViewController` 增加 `RegisterWorkspaceOnlyInstance(viewInstanceId, typeId, view, vm, placement)`；
  - `ResolveTypeId` 对 workspace-only 实例返回其 type；
  - `Prune` 保留 `views[]` 中存在的 id；
  - `Materialize` 对 workspace-only 实例只物化占位，不调用目录工厂；
  - `ResolveDataSource` 返回 `ViewDataSource.Unknown`（新增枚举值），写守卫按只读处理；
  - `IsRightPanelView` 返回 false；标题用 typeId；
  - `Close` 只移除占位，不执行领域策略/确认/DomainStop。
- 未知 **dock 节点类型**（不是视图类型）：
  - `ApplyModel`/`BuildNode` 无法渲染时，**拒绝整个工作区**并返回 `UnsupportedNode`，
    保留原文件；不得静默丢弃节点，也不得同时声称可恢复又抛错；
  - 测试断言返回 `WorkspaceLoadError.UnsupportedNode`、原文件字节不变。
- 未知视图不阻塞其他视图恢复；状态栏/占位提示“未知视图类型”。

### 8.2 未知字段与跨保存周期

- 顶层 `raw`、`dockTree` 的未知节点/字段、`floatingWindows` 的未知字段、
  `views[]` 的未知字段、`resources[]` 的未知字段均原样保留；
- 保存时先 `DeepClone` 原始文档/原始 envelope，再覆盖已知字段；
- **跨保存周期**：`AppShell.SaveLayout` 不能直接用 `Capture` 的全新模型替换文档底座；
  保存流程必须把捕获结果合并进原始文档（原始未知字段为底，已知字段覆盖），
  否则第二次保存会丢未知字段；
- 测试必须执行 `load → capture/save → load → capture/save` 两次完整保存，逐路径断言
  顶层、view、dock node、floating window、resource、`sessionBindings`、
  `sharedEvidence`、`timeCursor`、`linkGroups`、`followOptions` 的未知字段与嵌套结构。
- 无损保证只限同一 `schemaVersion`；`>1` 拒绝加载。

## 9. UI 命令、入口基线与退出

### 9.1 文件菜单命令

新增（快捷键在实现计划中定死，避开现有 Ctrl+N/Ctrl+S/Ctrl+Shift+S）：

- `新建工作区`：清空布局/视图状态（需确认 dirty），不删除资源文件；
- `打开工作区...`：`IFileDialogService` 选 `.pcworkspace.json`，加载并执行恢复计划；
- `保存工作区`：有路径直接保存，无路径转另存为；
- `工作区另存为...`：选择新路径，重写相对资源路径；
- `最近工作区`：MRU 列表（最多 10 条），清空最近；
- `重置当前布局` / `恢复出厂布局`：确认后重置布局，不动资源。

### 9.2 入口基线

- 新菜单命令必须进入入口基线，否则 `Every_Source_Entry_Has_A_Mapped_Baseline_Entry` 会红。
- 基线新增 `entryKind: "menu"`、`newLocation: "command:*"`、`migrationStatus: "new"`；
  `EntryBaselineReconciliationTests` 的合法状态集合增加 `new`，并保留 pending/migrated/wontfix。
- 必须同步更新：
  - 基线总数（当前固定 88）；`Every_Entry_Has_A_Migration_Status_And_Current_Location`
    里的硬编码 88 与合法状态集合一起更新；
  - 每个新命令的方法级 `verification`（指向真正执行命令的测试正文）；
  - `sourceEvidence`（按实际 XAML 行号回填）；
  - 新命令的执行测试（不能只靠 `Every_Source_Entry...` 登记）。
- 每个新命令必须有命名执行测试与可观察结果：
  - `Open`：对话框返回路径后调用协调器，传入该路径；
  - `Save`：有路径直接调用 store；无路径转 `SaveAs`；
  - `SaveAs`：成功更新 `CurrentPath`/MRU；失败保持两者不变；
  - `New`/`ClearRecent`/`ResetLayout`：调用对应协调器/store 操作并确认；
  - 协调器非 Idle 时命令被拒绝。
- 新命令不改变 22 个视图 id 的统计。
- `new` 状态定义：
  - `currentLocation == newLocation == "command:*"`，不是 pending；
  - 只有当命令变成工作区视图时，才改成 `migrated` + `view:*`；
  - 加防滞留守卫 `New_Entries_Have_Command_Location_And_Are_Not_Pending`；
    若 `new` 条目长期存在但已出现同名 `view:*`，测试必须报错。

### 9.3 退出守卫

- `WorkspaceDirty` **不加入**二选一 `ExitRisks`；工作区未保存由 §4.3 的三向提示单独处理，
  顺序在现有 `ExitRisks` 之后，避免双重询问。
- 三向提示见 §4.3；Save/Discard/Cancel 的顺序与失败路径按 §4.3 执行。
- 退出路径不引入 fire-and-forget 保存；后台保存与退出竞态不在本设计内。
- 切换工作区/保存进行中时，`OnClosing` 取消并提示；`Closing` 内的保存走 `SaveCore()`。

## 10. 测试与反向验证

### 10.1 单元/集成测试

- `WorkspaceStoreTests`：
  - 命名测试：`Save_Partial_Write_Failure_Preserves_Original`、
    `Load_NewerVersion_Rejected`、`SaveAs_Failure_Leaves_Identity_Unchanged`、
    `Load_Bounded_Read_After_Growth_Is_TooLarge`、`Save_Stale_Tmp_Cleanup_Warning`、
    `Save_Capture_Failure_Zero_Writes`、`Save_Codec_Failure_Zero_Writes`、
    `Load_KnownKind_MissingFingerprint_Is_Unresolved`、
    `Duplicate_PersistedSourceKey_Is_Corrupt`；
  - schema v1 往返；**两次完整保存**后未知字段保留；
  - `NewerVersion` 拒绝；损坏/超限/缺失/`InvalidPath` 结构化错误；BOM 接受；
  - 保存失败（目标锁、**部分写入后故障注入**）保留原文件逐字节、tmp 清理、结构化错误；
  - tmp 清理：
    - Move 失败 + tmp 清理失败 → `Ok=false`、原文件不变；
    - 保存前陈旧 tmp 清理失败 → `Ok=true` + warning、dirty 正常清除；
  - Save As 相对路径重写、跨盘 absolute、失败时原文件/内存文档/当前身份不变；
  - 非法路径、**TOCTOU**（检查后文件增长/替换，通过 `IFileSystem` 或
    `BeforeReadForTest` seam）→ `TooLarge`，不返回部分数据；
  - **Capture 抛 `NotSupportedException`**（如放入 `LayoutDocumentPane`）→
    `CaptureFailed`；用写盘 spy 断言**零写盘**，并断言内存文档/原文件字节不变；
    `Revision`/`CurrentPath` 不变由 `WorkspaceCoordinatorTests` 断言（Store 看不到 session）；
  - 视图状态 codec 抛错 → 同样 `CaptureFailed`（与 AvalonDock Capture 失败分开命名测试）。
- `WorkspaceDocumentTests`：
  - 视图/实例/lifecycle/state 序列化；单实例 id == type；多实例唯一；
  - 空工作区 `root=null`；停靠树 + 浮动窗口组往返；每个 id 恰好一个 `views[]` 条目；
  - `PersistedHidden_Recall_WithoutDuplicateAnchor`：冷恢复 `lifecycle=hidden` 为
    `NotCreated`；首次唤回 `Materialize→Attach→Activate`，不重复锚点/不重复 Detach；
  - `visible` 恰好出现一次；`hidden` 不出现在树/浮动；未知视图 `raw` 整条目保留；
    未知资源字段保留；未知 dock 节点 → `UnsupportedNode` 且原文件不变；
  - `ActiveViewInstance_RoundTrips`：`activeViewInstanceId` 保存/恢复；缺省回退规则正确；
  - `Skeleton_Failure_Then_Save_Reloads_With_Original_Recoverable_Refs`；
  - `Skeleton_Failure_Edit_Then_Save_Uses_Live_Layout`；
  - `PartialRestore_Edit_Then_Save_Uses_Live_State`。
- `WorkspaceCoordinatorTests`（新建，`tests/PeakCan.Host.App.Tests/Workspace/`）：
  - 每个非 Idle 状态（Preparing/AwaitingResourceChoices/TearingDown/Restoring/Saving/Closing）
    拒绝 New/Open/Save/SaveAs/Closing；
  - Open/New 递增 generation，晚到的 Prepare/资源选择/Restore 结果被丢弃；
  - 风险确认取消：运行任务、身份、布局、dirty 均不变；
  - 停止失败：不进入破坏性拆除；
  - 拆除第 2/N 个视图失败：clean 与 dirty 两种起点都进入 `CurrentPath=null` + dirty +
    revision 增长，旧文件字节不变；
  - 成功 Open 后 State 回到 Idle，紧接着 Save/Closing 不被拒绝；
  - `CurrentPath`/MRU/dirty 基线只在成功激活后提交；失败不提交；
  - 骨架构建失败、恢复失败分别落到 untitled/dirty 且 State=Idle；
  - `SaveCore_During_Closing_Succeeds_And_Continues_Exit`；
  - `SaveCore_During_Closing_Failure_Returns_Idle`；
  - `Closing_Acquired_Before_Prompts_And_Released_On_Cancel`；
  - `Save_Then_Close_Allowed`、`Closing_Cancel_Returns_Idle`；
  - `Exit_After_Workspace_Save_Has_No_Cancel_Branch`；
  - `Closing_NonIdle_Is_Rejected_Before_Other_Prompts`；
  - `Clean_Exit_Still_Runs_Final_Writes`；
  - `SaveCore_CaptureFailure_KeepsDirtyAndPath`；
  - `SaveCore_CodecFailure_KeepsDirtyAndPath`。
- `WorkspaceImportTests`：
  - 旧 `layout.json` 字段映射：右栏宽度用 `RightPanelWidthToRatio(width, totalWidth)`；
    **根分屏比例优先**（新增根匹配 API，不用递归）；选中索引按视图 id；
    `visibleMainTabs` 仅隐藏不在子集内的目录视图；null/空串 = 全可见；未知 key warning；
  - 反例：存在一个**非根**“主区|右栏”后代分屏 + 旧像素宽度，必须用根分屏/旧宽度换算，
    不得递归选中后代；命名测试 `Import_NonRootSplit_Not_Used`；
  - 根分屏比例与旧像素宽度冲突时，根比例胜出；宽度为 0/NaN/总宽度不可读时按
    `RightPanelWidthToRatio` 的 fallback，不写 0；
  - `compactTables` 必须映射到视图状态/布局偏好，不得静默丢失；
  - `window-state.json` 的 MultiFrame/BenchPanel → 单视图浮动窗口组；AppShell 键继续可写；
    已退役 `TraceViewer` 键忽略；
  - 导入后 `WindowStateStore` 只写 AppShell 并过滤已迁移键；MultiFrame/BenchPanel 不被重写；
  - 步骤 1–4 中断不写标记；步骤 4 成功但步骤 5 失败 → 工作区有效 + warning + 下次不重导；
  - 步骤 5 后不重导；已有有效工作区优先；标记损坏/路径失效；用户 Skip → 标记 skipped；
  - 导入失败不覆盖、不刷屏；**导入操作前后**旧文件 SHA-256/字节不变；
  - 第二次启动幂等，不重复导入/覆盖用户工作区；
  - 重置当前/出厂布局只改布局，不删除资源引用、会话绑定、视图状态；
  - 批量恢复/关闭浮动窗口时，`DockAllFloatingWindows` 的全局副作用必须恢复其余窗口
    （断言其余浮动实例仍在浮动，不被误停回）。
- `WorkspaceFloatingGeometryTests`（**纯逻辑，非 STA**）：
  - 按各显示器 `WorkArea` 夹取；完全不可见 → 主屏；DPI 换算纯逻辑测试；
  - 真实 DPI 改变/显示器断开 → UIA 或人工验收，不列自动通过。
  - STA 的捕获/恢复往返、精确几何、多窗口组、`Detach` 计数放
    `WorkspaceFileOffscreenTests`（见下）。
- `WorkspaceResourcePlanTests`：
  - 缺失/替换/未知 kind 状态；同路径内容变化 → `Changed`；
  - 依赖图影响面；不自动换主源；跳过影响；`Relocate`/`UseNew`/`Skip` 决策；
  - 读取失败 → `Missing` 且无空指纹；成功时 SHA-256 准确；
  - bundle `InspectBundle` 不卸载现有源；`ApplyDecisions` 前不重定位；
  - `PartialRestore_Save_Keeps_OriginalRefs`：部分恢复失败后保存，未恢复资源/视图仍写
    原始引用与原始 state，重载后可再次恢复。
- `WorkspaceSessionBindingTests`：
  - workspace 稳定 `src:<uuid>` → runtime source id 映射（不一定是 GUID）；
  - `Consecutive_Saves_Keep_Trace_Stable_Id` / `Consecutive_Saves_Keep_Replay_Stable_Id`
    / `Consecutive_Saves_Keep_Uds_Stable_Id` / `Consecutive_Saves_Keep_Signal_Stable_Id`：
    连续两次保存后 persisted id 不变；
  - `Replay_BundleSourceId_Invalid_Unique_Fingerprint_Matches`；
  - `Replay_Fingerprint_Invalid_IndexHint_With_Matching_Fingerprint_Matches`；
  - `Replay_Duplicate_BundleSourceId_Requires_Choice`；
  - `Replay_Duplicate_Fingerprint_Requires_Choice`；
  - `Replay_Stale_IndexHint_Different_Fingerprint_Does_Not_Match`；
  - `Replay_Conflict_BundleSourceId_And_Fingerprint_Requires_Choice`；
  - `Replay_Missing_Locator_Is_Unresolved`；
  - Replay locator 输入/候选/结果矩阵（测试必须按此表驱动）：
    | 保存 locator | 检查到的候选 | 期望 |
    |---|---|---|
    | bundleSourceId=A, fp=null | A 唯一 | A |
    | bundleSourceId=X, fp=FP1 | FP1 唯一 | FP1 对应源 |
    | bundleSourceId=X, fp=FP1 | X 存在但 fp=FP2 | choice/unresolved |
    | bundleSourceId=A, fp=FP1 | A/B 都是 FP1 | A（step 1 唯一 ID 胜出） |
    | bundleSourceId=null, fp=FP1 | A/B 都是 FP1 | choice |
    | indexHint=1, fp=FP1 | index1 的 fp=FP1 | index1 |
    | indexHint=1, fp=FP1 | index1 的 fp=FP2 | 不匹配 |
  - `Trace_SourceId_Map_Roundtrips`：`bundleSourceId → runtimeSourceId` 映射往返；
  - `Trace_Bundle_Watch_And_Group_Refs_Migrated`：走真实 `TraceSessionService` + VM + bundle，
    断言 master、**非主源 watch row**、group key、viewport key、未涉及源；
    每个被断言集合必须非空（fixture 基数断言），重复/缺失失败，不回退 DisplayName；
  - 键格式按真实代码固定：
    - `WatchedSignalRow.SignalKey = {idHex}.{signalName}[.{sourceId}]`；
    - viewport key = `[SourceId.][MessageName|]SignalKey`（`TraceChartSeries.BuildEffectiveKey`）；
    - 覆盖无 message-name 前缀的兼容形式；
  - 快照必须实际填充 `Viewports`（当前两处 `BuildSnapshot` 写空；本批要求补上），
    否则 viewport 迁移测试是空转；
  - `SameName_Uds_Files_Get_Distinct_Ids`：不同文件各自分配不同 `src:<uuid>`；
    fingerprint 仅作 locator；
  - `Live_Signal_Evidence_Unresolved_After_Restart`：实时 Signal 无输入文件，重启后 unresolved；
  - `SameDbc_DifferentInput_DoesNotMatch`：同一 DBC、不同输入源不得命中旧证据；
  - `Multiple_Candidates_Matching_Locator_Requires_Choice`：单个 binding 的 locator
    命中多个候选源时不取第一条，要求选择或 unresolved；重复 binding 是 `Corrupt`；
  - `UseNew_Updates_Locator_Only`：稳定 id 不变，只更新 path/fingerprint；
  - `AtomicMigration_Failure_Leaves_All_References_Unchanged`：新建源迁移计划提交失败/取消时，
    所有引用、`Revision`、`IsDirty` 均不变；
  - `Composite_Unresolved_Bridges_To_Runtime_Source_After_Rebind`：
    persisted key、runtime id、异域同字符串对照；重绑定后 `IsUnresolved(runtimeEvidence)` 为 true；
  - `StagingLoadFailure_LeavesCurrentSessionUnchanged`：staging 失败当前会话不变；
  - `PostCommitLoadFailure_Enters_PartialRestore_UntitledDirty`：提交后加载失败
    进入 untitled/dirty，原引用/overlay 保留，骨架可继续操作；
  - `Ordinary_Save_Does_Not_Modify_Resource_Files`：普通 Save/SaveAs 不改 bundle/资源字节；
  - 证据/光标重绑定；映射缺失保留原文并 unresolved；
  - `.tmtrace` bundle 内部自动换源需用户确认；Replay bundle 同样走门闩。
- `WorkspaceUnknownViewTests`：
  - 未知类型占位：断言**精确树路径/父 split/子索引/Tab 组位置**与源文档一致；
  - 标题 typeId、Close 仅移除、保存原样回写；
  - 未知 dock 节点 → `UnsupportedNode`、原文件字节不变。
- `WorkspaceDirtyExitTests`（纯逻辑/非 STA）：
  - 生产布局变化源必须集中到宿主/会话适配器（布局元素集合/顺序/分隔尺寸/浮动几何/
    tab 选择），不能只测一个直接调 `MarkDirty` 的测试钩子；
  - 恢复流程期间的变化不置 dirty；tab 选择、浮动几何、各声明 codec 状态变化分别断言；
  - 保存成功清 dirty；保存失败保持；保存期间再编辑 → dirty 保持；
  - 三向提示 Save/Discard/Cancel；Discard 不写 workspace、不执行旧 `SaveLayout()`；
    Cancel 不退出；
  - 保存失败时状态栏显示**具体错误码 + store 诊断**（命名测试
    `Exit_Save_Failure_Shows_Structured_Error_In_StatusBar`），断言 Closing 被取消；
  - Capture/codec 失败与 IO 失败分别命名测试，均保持窗口打开。
  - **STA 拖拽接线用例不放本类**，统一放 `WorkspaceFileOffscreenTests`
    （`Drag_RealDockModel_MarksDirty`）。
- `WorkspaceAutoSaverGateTests`：
  - 新增可注入的 restore adapter/task gate（在读取偏好/文件、弹提示、应用三步之间可暂停），
    否则无法可靠制造“晚到”；
  - 命名测试分开：
    - `OpenWorkspace_Startup_Does_Not_Invoke_Trace_AutoSaver`
    - `OpenWorkspace_Startup_Does_Not_Invoke_Replay_AutoSaver`
    - `Late_Trace_AutoSaver_After_Open_Does_Not_Prompt_Or_Apply`
    - `Late_Replay_AutoSaver_After_Open_Does_Not_Prompt_Or_Apply`
    - `Open_Failure_Or_Cancel_Leaves_AutoSaver_Latch_Closed`
    - `Normal_Startup_Still_Allows_Both_Prompts`
  - `Late_*` 用例必须**在 Open 之前启动 AutoSaver 任务**，让它停在 prompt 前的 gate，
    再执行 Open，然后放行并断言不 prompt、不 apply；不能只测“Open 后不再启动新任务”。
  - 断言目标会话状态与 prompt 次数，不只断言 generation 返回值。
- `WorkspaceCommandTests`（命名执行测试，不能只做基线登记）：
  - `OpenWorkspaceCommand_Uses_Selected_Path`；
  - `SaveWorkspaceCommand_Without_Path_Delegates_To_SaveAs`；
  - `SaveWorkspaceAs_Success_Updates_CurrentPath_And_Mru`；
  - `SaveWorkspaceAs_Failure_Leaves_CurrentPath_And_Mru_Unchanged`；
  - `NewWorkspaceCommand_Confirms_Dirty_And_Does_Not_Delete_Resources`；
  - `ClearRecentWorkspacesCommand_Clears_Mru_Only`；
  - `ResetLayoutCommand_Preserves_Resources_And_ViewState`；
  - 协调器非 Idle 时上述命令均被拒绝。
- 真实壳 offscreen：
  - 统一放 `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceFileOffscreenTests.cs`，
    使用 `[Collection(WpfAppTestCollection.Name)]` + `LeakedApplicationReset.RunWithTokenResources`；
    抽共享 STA/token helper，不直接复用 private `RunSta`；
  - **不要复用会改写浮动窗几何的 `ShowShell`**：主窗可用负坐标，但被测浮动窗
    必须用 `ShowActivated=false` + 负坐标 owner，且测试 Pump 不得改写其
    `Left/Top/Width/Height`；从 `LayoutFloatingWindowControl` 的公开 DIP 属性读取；
  - `App.OnExit` 必须通过可注入 host/shutdown seam 真实触发；事件日志断言
    `OnClosing final writes → Trace AutoSaver → Replay AutoSaver → host stop`；
    夹具清理不得提前 Shutdown App；
  - 打开/保存/另存为往返（从磁盘重新解析，比较名称、实例、split ratio、
    tab 顺序/active index、浮动几何、资源路径）；
  - `Capture_Restore_Exact_Asymmetric_Geometry`：精确非对称 DIP（137.5/83.25/913.5/557.25），
    从已显示浮动承载控件的**公开 DIP 属性**逐项读取断言；
    禁止 `PointToScreen`/真实显示器 API；
  - `TwoFloatingWindows_MultiViewTabGroup_Preserved`：至少两个浮动窗口，其中一个
    包含多视图 Tab 组；断言组归属、顺序、active index、几何；
  - `SavedFloatingSkeleton_DetachCount_Zero`：已存在浮动骨架的 `DefaultPlacement.Floating`
    视图，恢复过程中 `Detach` 调用次数为 0；
  - 浮动视图恢复；未知视图占位；资源缺失对话框；退出 dirty；
  - `Restore_Activates_ActiveViewInstance`：布局建好后激活保存的全局活动视图；
  - 状态栏保存失败提示；
  - `Drag_RealDockModel_MarksDirty`：真实修改 AvalonDock 模型，断言 `Revision` 递增；
    无变化事件不递增；
  - `Real_OnClosing_CleanExit_Runs_FinalWrites_And_AppExitAutoSaver`：
    真实 `AppShell.OnClosing` 顺序；`App.OnExit` 的 AutoSaver 阶段用 spy 验证；
  - `Real_OnClosing_NonIdle_Rejects_Before_Prompts`。

### 10.2 反向验证（至少）

1. 删除 `schemaVersion` 校验 → `NewerVersion` 测试红。
2. 保存直接写目标文件 → 部分写入后故障注入测试红（不能只用独占锁场景）。
3. 保存失败仍清 dirty → dirty/退出测试红。
4. `Capture` 不写浮动 → 精确几何捕获测试红。
5. `ApplyModel` 忽略浮动 → 恢复后真实几何测试红。
6. 浮动几何写物理像素/不夹取 → 纯逻辑 DPI/WorkArea 测试红。
7. 导入先写完成标记后校验 → 步骤 4 失败后标记不存在测试红。
8. 导入失败覆盖已有工作区 → 原文件字节不变测试红。
9. 未知字段不保留（单轮或跨保存周期）→ 两次保存往返测试红。
10. 未知视图被 prune / 位置丢失 → 占位精确树路径+原文测试红。
11. 资源缺失时自动换主源 → 主源引用保留、目标 unresolved 测试红。
12. 指纹读取失败写空指纹/忽略指纹变化 → `Missing`/`Changed` 测试红。
13. 保存失败只记日志 → 命名状态栏测试红。
14. 新菜单命令不进基线 → `Every_Source_Entry_Has_A_Mapped_Baseline_Entry` 红。
15. 新命令 `verification` 不执行 → `Verification_Is_A_Known_Test_Class_Or_Section_13_2_Item` 红。
16. 保存期间再编辑被无条件清 dirty → revision 测试红。
17. Save As 先原地改文档再保存 → 失败原子性测试红。
18. 打开指定工作区不抑制 AutoSaver → 双提示/覆盖测试红。
19. 删除 AutoSaver generation/latch → 晚到结果覆盖测试红。
20. 右栏宽度丢弃或写 0 → 映射比例非零测试红。
21. 导入改写旧 `layout.json`/`window-state.json` → 字节不变测试红。
22. 第二次启动重复导入/覆盖用户工作区 → 幂等测试红。
23. 删除 `CaptureFailed` 转换 → Capture 抛异常测试红。
24. 删除未知 dock 节点拒绝 → `UnsupportedNode` 测试红。
25. 删除协调器 Idle 门 → 非 Idle 拒绝测试红。
26. 删除 generation 校验 → 晚到 Prepare/Restore 覆盖测试红。
27. 拆除失败仍保留旧 `CurrentPath` → clean/dirty 拆除失败测试红。
28. 停止失败仍进入拆除 → 停止失败测试红。
29. 只保留测试 `MarkDirty` 钩子、不接生产布局事件 → STA 拖拽接线测试红。
30. 删除 AutoSaver restore adapter/gate → 晚到应用测试红。
31. 命令执行测试只提命令名、不执行 → 命名命令测试红。
32. 已知 kind 缺指纹仍接受为 `Ok` → `Load_KnownKind_MissingFingerprint_Is_Unresolved` 红。
51. 重复 `(sourceDomain, persistedSourceId)` 不报错 → `Duplicate_PersistedSourceKey_Is_Corrupt` 红。
52a. staging 加载失败后当前会话被改动 → `StagingLoadFailure_LeavesCurrentSessionUnchanged` 红。
52b. 提交后加载失败不进入 untitled/dirty → `PostCommitLoadFailure_Enters_PartialRestore_UntitledDirty` 红。
53. 复合 unresolved 不桥接 string runtime 集合 → `Composite_Unresolved_Bridges_To_Runtime_Source_After_Rebind` 红。
54. fallback 保存写空/默认骨架 → `Skeleton_Failure_Then_Save_Reloads_With_Original_Recoverable_Refs` 红。
55. partial restore 后编辑仍写原始 state → `PartialRestore_Edit_Then_Save_Uses_Live_State` 红。
56. 删除 TraceViewer `CaptureViewports`/`ApplyViewports` → `TraceViewer_Viewport_RoundTrips` 红。
57. skeleton fallback 编辑后仍写原始树 → `Skeleton_Failure_Edit_Then_Save_Uses_Live_Layout` 红。
33. 状态机成功后不回 Idle → 成功 Open 后 Save/Closing 被拒测试红。
34. 保存前陈旧 tmp 清理失败仍报 `Ok=false` → `Save_Stale_Tmp_Cleanup_Warning` 红。
35. 删除有界读取（回到 `ReadAllText`）→ `Load_Bounded_Read_After_Growth_Is_TooLarge` 红。
36. 删除 codec 的 `CaptureFailed` 分支 → `Save_Codec_Failure_Zero_Writes` 红。
37. 骨架构建失败不回 Idle/不置 untitled → `Skeleton_Build_Failure_Enters_Untitled_Dirty_Idle` 红。
38. Saving/Closing 完成不回 Idle → `Save_Then_Close_Allowed` / `Closing_Cancel_Returns_Idle` 红。
39. 晚到资源选择结果不被丢弃 → `Late_ResourceChoice_Result_Discarded` 红。
40. 普通 Save 修改被引用资源文件 → `Ordinary_Save_Does_Not_Modify_Resource_Files` 红。
41. `UseNew`/`Relocate` 不更新 locator 或误改稳定 id → `UseNew_Updates_Locator_Only` 红。
42. 部分恢复保存写占位/空状态 → `PartialRestore_Save_Keeps_OriginalRefs` 红。
43. 删除 Trace `BundleSourceDto.SourceId → runtimeSourceId` 映射 →
    `Trace_SourceId_Map_Roundtrips` 红。
44. 迁移计划半提交 → `AtomicMigration_Failure_Leaves_All_References_Unchanged` 红。
45. workspace 保存后仍有可取消分支 → `Exit_After_Workspace_Save_Has_No_Cancel_Branch` 红。
46. 冷恢复 hidden 置 `Hidden` → `PersistedHidden_Recall_WithoutDuplicateAnchor` 红。
47. `activeViewInstanceId` 不保存/不激活 → `ActiveViewInstance_RoundTrips` /
    `Restore_Activates_ActiveViewInstance` 红。
48. Trace 稳定 id 每次保存新生成 → `Consecutive_Saves_Keep_Trace_Stable_Id` 红。
49. 实时 Signal 假装恢复 → `Live_Signal_Evidence_Unresolved_After_Restart` 红。
50. Trace bundle 内部引用不迁移 → `Trace_Bundle_Watch_And_Group_Refs_Migrated` 红。

每条：唯一锚点改坏 → 目标测试红 → `git checkout -- <production file>` 还原 → 同一测试绿；
证据写入实施台账。

### 10.3 反向验证可追溯表（spec 内必须存在）

| # | 生产锚点 | 测试类.方法 | 注入故障 | 精确断言（正常预期；注入故障应使其失败） |
|---|---|---|---|---|
| 1 | `WorkspaceStore.Load` 版本检查 | `WorkspaceStoreTests.Load_NewerVersion_Rejected` | 删版本比较 | `Error==NewerVersion`，不读文档 |
| 2 | `WorkspaceFileStore.Save` | `WorkspaceStoreTests.Save_Partial_Write_Failure_Preserves_Original` | 写一半后抛 | 原文件字节不变、`Ok=false` |
| 3 | `WorkspaceSession.Save` | `WorkspaceDirtyExitTests.Save_Failure_Keeps_Dirty` | 失败仍清 dirty | `IsDirty==true`、`Revision` 不变 |
| 4 | `AvalonDockLayoutSnapshot.Capture` | `WorkspaceFileOffscreenTests.Capture_Restore_Exact_Asymmetric_Geometry` | 不写 floating | 精确 DIP 值相等 |
| 5 | `AvalonDockWorkspaceHost.ApplyModel` | `WorkspaceFileOffscreenTests.Capture_Restore_Exact_Asymmetric_Geometry` | 忽略 floating | 恢复窗口几何相等 |
| 6 | `WorkspaceScreenGeometry.ClampToWorkArea` | `WorkspaceFloatingGeometryTests.WorkArea_Clamp_And_MainFallback` | 写物理像素/不夹取/错误缩放因子 | 注入 1.0/1.25/1.5 缩放后，恢复 DIP 逐项相等且矩形在 WorkArea 内 |
| 7 | `WorkspaceImport` 步骤顺序 | `WorkspaceImportTests.Import_Step4_Failure_No_Marker` | 先写 marker | marker 不存在 |
| 8 | `WorkspaceImport` 目标写入 | `WorkspaceImportTests.Import_ExistingValidWorkspace_Wins` | 覆盖已有工作区 | 原文件字节不变 |
| 9 | `WorkspaceDocument` raw 合并 | `WorkspaceDocumentTests.RoundTrip_Two_Saves_Preserves_Unknown_Fields` | 第二次保存丢 raw | 未知字段值仍在 |
| 10 | `AppShell.PruneRestoredViewsOutsideCatalog`（或新增 workspace-only prune API） | `WorkspaceUnknownViewTests.Unknown_View_Exact_TreePath_And_TabIndex` | prune 未知 id | 占位在精确路径 |
| 11 | `WorkspaceRecoveryPlanBuilder.BuildPrimaryDecision` | `WorkspaceResourcePlanTests.Missing_Resource_No_AutoPrimarySwitch` | 自动换主源 | 原 primary 引用保留 |
| 12 | `IWorkspaceResourceProvider.ComputeFingerprint` | `WorkspaceResourcePlanTests.Changed_Content_Is_Changed` | 忽略指纹 | `State==Changed` |
| 13 | `WorkspaceStore.Save` 错误传播 | `WorkspaceDirtyExitTests.Exit_Save_Failure_Shows_Structured_Error_In_StatusBar` | 只记日志 | 状态栏含错误码 |
| 14 | `EntryBaselineReconciliationTests` 登记 | `EntryBaselineReconciliationTests.Every_Source_Entry_Has_A_Mapped_Baseline_Entry` | 菜单命令不进基线 | 提取项有基线条目 |
| 15 | 基线 verification（方法级） | `EntryBaselineReconciliationTests.Verification_Is_A_Known_Test_Class_Or_Section_13_2_Item` | verification 只写类名/命令出现在同类其他方法 | 被指向方法正文含命令 id，类级字符串不通过 |
| 16 | `WorkspaceSession.MarkDirty` | `WorkspaceDirtyExitTests.SaveDuringEdit_KeepsDirty` | 保存后无条件清 | `IsDirty==true` |
| 17 | `WorkspaceStore.SaveAs` | `WorkspaceStoreTests.SaveAs_Failure_Leaves_Identity_Unchanged` | 先改内存文档 | `CurrentPath`/文档不变 |
| 18 | `WorkspaceAutoSaverGate` | `WorkspaceAutoSaverGateTests.OpenWorkspace_Startup_Does_Not_Invoke_Trace_AutoSaver` | 不抑制启动恢复 | 无 prompt/apply |
| 19 | `WorkspaceAutoSaverGate` generation | `WorkspaceAutoSaverGateTests.Late_Trace_AutoSaver_After_Open_Does_Not_Prompt_Or_Apply` | 删 generation/latch | 晚到 apply 被丢弃 |
| 20 | `LegacyLayoutMigration.TryGetRootRightPanelRatio` | `WorkspaceImportTests.Import_RootRatio_Wins_Over_LegacyWidth` + `Import_NonRootSplit_Not_Used` | 丢弃宽度/写 0/递归误选后代 | 根比例胜出；非根分屏不参与；legacy 宽度 fallback 非零 |
| 21 | `WorkspaceImport` 旧文件保护 | `WorkspaceImportTests.Import_OldFiles_Bytes_Unchanged` | 导入时重写旧文件 | 字节/哈希不变 |
| 22 | `WorkspaceImport` 幂等 | `WorkspaceImportTests.Import_SecondStart_Idempotent` | 每次启动重导 | 第二次不导入 |
| 23 | `WorkspaceStore` Capture 转换 | `WorkspaceStoreTests.Save_Capture_Failure_Zero_Writes` | 删除 CaptureFailed | `CaptureFailed`、零写盘、原文件不变；dirty/path 由 `WorkspaceCoordinatorTests.SaveCore_CaptureFailure_KeepsDirtyAndPath` 断言 |
| 24 | `AvalonDockWorkspaceHost.BuildNode` | `WorkspaceDocumentTests.Load_Unknown_Dock_Node_Is_Unsupported` | 静默丢未知节点 | 返回 `UnsupportedNode`、原文件不变 |
| 25 | `WorkspaceCoordinator` Idle 门 | `WorkspaceCoordinatorTests.NonIdle_Rejects_New_Open_Save_SaveAs_Closing` | 删 Idle 检查 | 非 Idle 操作被拒 |
| 26 | `WorkspaceCoordinator` generation/token | `WorkspaceCoordinatorTests.Late_Prepare_Result_Discarded` | 删 generation/token | 晚到 Prepare 被丢弃 |
| 27 | `WorkspaceCoordinator` teardown | `WorkspaceCoordinatorTests.Teardown_SecondView_Failure_Enters_Untitled_Dirty_Clean` | 失败保留旧 CurrentPath | `CurrentPath==null`、dirty=true |
| 28 | `WorkspaceCoordinator` stop | `WorkspaceCoordinatorTests.StopFailure_Does_Not_Teardown` | 停止失败仍拆除 | 视图未被移除 |
| 29 | 宿主/会话布局事件 | `WorkspaceFileOffscreenTests.Drag_RealDockModel_MarksDirty` | 只留测试 MarkDirty 钩子 | 真实拖动后 Revision 递增 |
| 30 | `WorkspaceAutoSaverGate` adapter | `WorkspaceAutoSaverGateTests.Late_Replay_AutoSaver_After_Open_Does_Not_Prompt_Or_Apply` | 删 adapter/gate | 晚到 Replay 不应用 |
| 31 | `OpenWorkspaceCommand.Execute` | `WorkspaceCommandTests.OpenWorkspaceCommand_Uses_Selected_Path` | 清空 Execute 体 | 协调器收到路径 |
| 32 | `WorkspaceStore` 指纹校验 | `WorkspaceStoreTests.Load_KnownKind_MissingFingerprint_Is_Unresolved` | 接受缺指纹为 Ok | `Unresolved`/`Changed` 恢复计划，不拒绝整文件 |
| 33 | `WorkspaceCoordinator` 终态 | `WorkspaceCoordinatorTests.Successful_Open_Then_Save_And_Close_Allowed` | 不回 Idle | Save/Closing 被允许 |
| 34 | `WorkspaceStore.Save`（编排）/`WorkspaceFileStore.Save`（替换失败清理） | `WorkspaceStoreTests.Save_Stale_Tmp_Cleanup_Warning` | 清理失败报整体失败 | `Ok=true` 且 `Warnings` 含清理异常 |
| 35 | `WorkspaceFileStore.Load` 有界读 | `WorkspaceStoreTests.Load_Bounded_Read_After_Growth_Is_TooLarge` | 回到 `ReadAllText` | `TooLarge`，不返回部分数据 |
| 36 | 视图状态 codec | `WorkspaceStoreTests.Save_Codec_Failure_Zero_Writes` | 删 codec 失败分支 | `CaptureFailed`、零写盘、原文件不变；dirty/path 由 `WorkspaceCoordinatorTests.SaveCore_CodecFailure_KeepsDirtyAndPath` 断言 |
| 37 | `WorkspaceCoordinator` 骨架失败 | `WorkspaceCoordinatorTests.Skeleton_Build_Failure_Enters_Untitled_Dirty_Idle` | 不回 Idle/不置 untitled | `CurrentPath==null`、dirty=true、State=Idle |
| 38a | `WorkspaceCoordinator.SaveCore` 终态 | `WorkspaceCoordinatorTests.Save_Then_Close_Allowed` | Saving 完成不回 Idle | 后续 Close 被允许 |
| 38b | `WorkspaceCoordinator.OnClosingCancel` | `WorkspaceCoordinatorTests.Closing_Cancel_Returns_Idle` | Closing 取消不回 Idle | 后续 Save 被允许 |
| 39 | `WorkspaceCoordinator` 资源选择 token | `WorkspaceCoordinatorTests.Late_ResourceChoice_Result_Discarded` | 不检查 token | 晚到选择被丢弃 |
| 40 | `WorkspaceStore.Save` 资源只读 | `WorkspaceSessionBindingTests.Ordinary_Save_Does_Not_Modify_Resource_Files` | Save 写 bundle | bundle 字节/哈希不变 |
| 41 | `WorkspaceSessionBinding` locator 更新 | `WorkspaceSessionBindingTests.UseNew_Updates_Locator_Only` | 不更新 locator | 稳定 id 不变、locator 更新 |
| 42 | `WorkspaceRecoveryOverlay` 保存投影 | `WorkspaceResourcePlanTests.PartialRestore_Save_Keeps_OriginalRefs` | 写占位/空状态 | 原引用/state 保留，可再次恢复 |
| 43 | Trace `bundleSourceId → runtimeSourceId` 映射 | `WorkspaceSessionBindingTests.Trace_SourceId_Map_Roundtrips` | 删除映射 | 重绑定后 `EvidenceRef.SourceId == runtimeSourceId`，无旧 bundle id 残留 |
| 44 | `WorkspaceReferenceMigrationPlan.Commit` | `WorkspaceSessionBindingTests.AtomicMigration_Failure_Leaves_All_References_Unchanged` | 半提交/取消 | 引用、`Revision`、`IsDirty` 不变 |
| 45 | `AppShell.OnClosing` 顺序 | `WorkspaceCoordinatorTests.Exit_After_Workspace_Save_Has_No_Cancel_Branch` | 保存后仍可取消 | 有序事件日志：Save 完成 → 收尾写入 → Close；其后零 prompt/零取消 |
| 46 | `WorkspaceViewController` hidden 冷恢复 | `WorkspaceDocumentTests.PersistedHidden_Recall_WithoutDuplicateAnchor` | 冷恢复置 Hidden | `NotCreated`，首次唤回无重复锚点 |
| 47 | `WorkspaceDocument.DockTree.ActiveViewInstanceId` | `WorkspaceDocumentTests.ActiveViewInstance_RoundTrips` / `WorkspaceFileOffscreenTests.Restore_Activates_ActiveViewInstance` | 不保存/不激活 | 活动视图往返一致 |
| 48 | `WorkspaceSessionBinding` 稳定 id | `WorkspaceSessionBindingTests.Consecutive_Saves_Keep_Trace_Stable_Id` | 每次保存新 id | 连续保存 id 不变 |
| 49 | Signal 实时源映射 | `WorkspaceSessionBindingTests.Live_Signal_Evidence_Unresolved_After_Restart` | 假装恢复 | unresolved |
| 50 | Trace bundle 内部引用 | `WorkspaceSessionBindingTests.Trace_Bundle_Watch_And_Group_Refs_Migrated` | 保留旧 id | master/watch/group/viewport key 全部指向新 runtime id，无旧 id 残留 |
| 51 | `WorkspaceDocumentValidator` 唯一性 | `WorkspaceStoreTests.Duplicate_PersistedSourceKey_Is_Corrupt` | 重复键不报错 | `Corrupt`（同域/异域同字符串对照） |
| 52a | `WorkspaceRestoreStaging` 失败 | `WorkspaceSessionBindingTests.StagingLoadFailure_LeavesCurrentSessionUnchanged` | staging 失败改当前会话 | 当前会话不变 |
| 52b | `WorkspaceCoordinator` 提交后加载失败 | `WorkspaceSessionBindingTests.PostCommitLoadFailure_Enters_PartialRestore_UntitledDirty` | 不进入 partial-restore | untitled/dirty、原引用/overlay 保留 |
| 53 | `WorkspaceContext` 复合/string 桥接 | `WorkspaceSessionBindingTests.Composite_Unresolved_Bridges_To_Runtime_Source_After_Rebind` | 不桥接 string 集合 | 重绑定后 `IsUnresolved(runtimeEvidence)==true` |
| 54 | `WorkspaceRecoveryOverlay` fallback 保存 | `WorkspaceDocumentTests.Skeleton_Failure_Then_Save_Reloads_With_Original_Recoverable_Refs` | 写空/默认骨架 | 原始可恢复引用保留，重载可再次恢复 |
| 55 | `WorkspaceRecoveryOverlay` 编辑后保存 | `WorkspaceDocumentTests.PartialRestore_Edit_Then_Save_Uses_Live_State` | 仍写原始 state | 保存 live capture |
| 56 | `TraceViewerViewModel.ChartViewModel.CaptureViewports/ApplyViewports` | `WorkspaceFileOffscreenTests.TraceViewer_Viewport_RoundTrips` | 删除 Capture 或 Apply | viewport XMin/XMax/focus/collapse 往返不等 |
| 57 | `WorkspaceRecoveryOverlay` skeleton 编辑 | `WorkspaceDocumentTests.Skeleton_Failure_Edit_Then_Save_Uses_Live_Layout` | 编辑后仍写原始树 | live layout 保存 |

> 新代码的“生产锚点”写到 `文件.方法` 即可；已有代码写 `file:line`。
> 实施计划必须把此表落成实际测试方法，不能只保留本 spec 的命名。
> 计数口径：50 个编号（1–50）中 38 拆成 38a/38b，共 51 个条目；
> 另有 51–57 七条补充行，合计 **58 个条目**。

## 11. 验收、缺口与实施顺序

### 11.1 本 spec 认领的 §13.2 项

- #7：保存并重启恢复布局（实例存在与布局位置；缺失资源恢复选择在 9b）；
- #11 前半句：浮动窗口被拖出屏幕/次屏断开后可唤回可视区域（浮动几何持久化；
  真实 DPI/断屏按 UIA 或人工验收）；
- #12 前半句：磁盘满时保存保留原文件与 dirty（9a 的保存失败路径）。

### 11.2 已知缺口（必须在实施台账可见）

- 9a 不实现联动组/follow options 运行时；只保留字段并透传非空值。
- 9a 不实现共享证据/时间光标的完整重绑定；9b 做。
- AI 会话/Handoff 证据不持久化到 workspace；AI 证据链接恢复未认领。
- 实时 Trace/Signal 没有可重放输入：重启后相关证据/光标进入 unresolved，不假装恢复历史行。
- AvalonDock 5.1.0 的多浮动窗 z-order/停靠组结构不保证逐字节一致；
  只保证窗口组、实例与几何恢复。
- 应用主窗口几何继续由 `window-state.json` 拥有，不并入工作区文件；
  `LayoutStateStore` 导入后整体停写；`WindowStateStore` 仅继续写入 AppShell，
  并过滤 MultiFrame/BenchPanel 已迁移键；两个旧文件均不删除。
- 导入操作前后旧文件字节不变；“只读”指导入后不再写 MultiFrame/BenchPanel 布局键，
  不表示 `window-state.json` 永久不可写（AppShell 几何仍会合法更新）。
- 跨 schemaVersion 不做无损承诺；同 schemaVersion 内未知字段/未知视图保留。
- 真实 DPI 改变、显示器断开、鼠标拖放列入 UIA 或人工验收，不冒充自动通过。

### 11.3 实施顺序（供 plan 使用）

1. `WorkspaceDocument` + schema 校验 + `WorkspaceStore`（扩展 `WorkspaceFileStore` 的类型化错误）。
2. 浮动窗口组捕获/恢复 + DIP/WorkArea 夹取 + `ApplyModel` 骨架一次性构建。
3. 旧布局导入 + 默认路径/仲裁/标记/旧文件保护 + 右栏宽度映射。
4. revision dirty/保存失败/三向退出。
5. 工作区切换协调器（单操作状态机 + generation）+ AutoSaver 门闩。
6. 工作区 UI 命令 + 入口基线（总数/verification/sourceEvidence）。
7. 未知视图占位 + workspace-only 控制器路径 + 未知字段跨周期保留。
8. 资源引用/会话绑定/指纹/恢复计划/依赖图（9a 核心）。
9. 9b：资源恢复 UX、共享证据/时间光标、联动组；AI 证据链接持久化未认领。

每步单独可测试；9a 完成时不得把 9b 的项目计入“已通过”。
