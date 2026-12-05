# 第 9 批子 spec 9a：工作区文件、布局与浮动（总 spec §8）

- 日期：2026-12-03（2026-12-04 拆分修订）
- 状态：**已实施（2026-12-04，最终 HEAD `a6445a12`）**。规格冻结于 R13；
  实施台账见 `.superpowers/sdd/2026-12-04-workspace-file-persistence/progress.md`。
  下文保留冻结时的草案正文，后续拆分见 9b/9c。
- 上级：`2026-11-29-canoe-workspace-design.md` §5.3、§8、§8.3a、§8.4、§13.2#7/#11/#12
- 前置：第 8 批（8a，TraceViewer 接入工作台）已完成，最终 HEAD `98baafa0`；
  `WorkspaceFileStore` 已由骨架 spike 落地（结构化 Save/Load、原子替换、tmp 清理、8MB 上限）。
- 配套：9b 草案 `2026-12-03-workspace-resources-design.md`（资源恢复；未批准）、
  9c 草案 `2026-12-03-workspace-viewports-startup-design.md`（Viewports/启动门闩；
  未批准）；拆分前的完整 R11 草案归档于
  `archive/2026-12-03-workspace-full-draft-r11.md`。
- 分批：**9a（本文）** = 工作区文档/Store、布局与浮动、旧布局导入、dirty/退出、
  UI 命令、未知视图与未知字段。**9b** = 资源引用/指纹、会话绑定与源身份、
  staging 恢复、恢复计划/依赖图/overlay、SaveAs 路径重写、恢复 UX。
  **9c** = TraceViewer Viewports、启动 AutoSaver 门闩。
  `sharedEvidence`/`timeCursor`/`linkGroups`/`followOptions` 因无运行时成功主体延后。
  9a 完成时只能声称“工作区文件与布局/浮动/导入可用”，
  **不得声称 §8、9b 或 9c 验收通过**。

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
  - 真正缺口是 `ApplyModel` 不写 `Layout.FloatingWindows`，导致浮动骨架不存在。
- 未知字段只在**一个保存周期内**保留：`AppShell.SaveLayout` 每次用 `Capture` 的新模型替换
  `_dockModel`，跨保存周期会丢未知字段（源码注释已声明）。

### 1.3 工作区文件基础

- `WorkspaceFileStore`（`Workspace/Layout/WorkspaceFileStore.cs`）已存在：
  - `Save(path, json) → SaveResult(bool Ok, string? Error)`：固定 `{path}.tmp` +
    `File.Move(overwrite)`，失败删 tmp，返回**字符串**错误；
  - `Load(path) → LoadResult(string? Json, string? Error)`：区分缺失/目录/非法路径/超限/损坏 JSON；
  - `MaxWorkspaceFileBytes = 8 MiB`，**加载与保存共用同一上限**；先查 `FileInfo.Length` 再读取，检查后文件被替换的竞态未覆盖。
- **尚未存在**：工作区文档模型、schema 校验、旧布局导入、dirty 状态、UI 命令、未知视图占位。

### 1.4 入口、启动自动恢复与退出

- `AppShell.xaml` 文件菜单当前没有工作区新建/打开/保存/另存为。
- 入口基线当前 88 条，pending 归零；`EntryBaselineReconciliationTests` 固定总数 88，
  并校验 `verification` 指向的实际测试正文与 `sourceEvidence`。
- 启动时 `App.xaml.cs:134-162` 在 `shell.Show()` 后异步执行
  `TraceSessionAutoSaver.ApplyAutoSnapshotAsync` 与 `ReplaySessionAutoSaver.ApplyAutoSnapshotAsync`；
  两条都可能实际应用 bundle 并弹提示。**9a 不改变这两条启动路径**；
  打开指定工作区时的 AutoSaver 门闩属于 9c（工作区尚未在 9a 恢复会话）。
- 退出守卫 `AppShell.ExitRisks` 当前覆盖刷写/脚本未保存/脚本运行/HIL 运行/试运行/
  ECU 编辑器未保存；没有 workspace dirty。
- `IMessageBoxPrompt.Confirm` 只有二选一（是/否），没有 Save/Discard/Cancel 三向接口；
  `OnClosing` 当前无条件调用 `SaveLayout()`。

### 1.5 9a 必须补的缺口

1. 工作区文件没有 schema、文档模型与版本校验；旧布局没有一次性导入。
2. 保存失败仍可能被静默；新 Store 必须结构化返回，不能沿用旧 Store 的吞异常路径。
3. 浮动视图不捕获、不恢复几何；`ApplyModel` 忽略浮动；逐视图浮动状态表达不了浮动 Tab 组。
4. 未知视图类型会被 `Prune` 当未知删掉；跨版本打开/保存会丢字段。
5. 没有工作区新建/打开/保存/另存为/最近工作区命令，也没有 dirty 退出确认。
6. 工作区切换/保存/退出之间没有单操作状态机，存在并发切换与半成品覆盖风险。

## 2. 目标、非目标与 9b 边界

### 2.1 目标

- 新增版本化 `.pcworkspace.json` 工作区文件，schema v1，包含：
  布局名称、视图类型/实例/lifecycle、停靠树、浮动窗口组、布局偏好、未知字段原文。
- 新 `WorkspaceStore`：结构化加载/保存结果、原子替换、失败保留原文件、tmp 清理、
  dirty 只在成功替换后清除。
- 浮动几何按 **DIP（逻辑坐标）** 保存；恢复时按各显示器 `WorkArea` 夹取到可视区域。
- 旧 `layout.json` / `window-state.json` 一次性导入；固定顺序与中断语义；
  旧文件在导入操作前后字节不变，不删除。
- 未知视图类型在原位置显示灰化占位，保留原始 JSON 子树；同 schemaVersion 内可无损读回。
- 工作区 UI：新建、打开、保存、另存为、最近工作区、重置当前布局、恢复出厂布局。
- 退出守卫覆盖 workspace dirty：保存 / 放弃 / 取消（三向）。
- 工作区切换/保存/退出由单一状态机串行化，避免并发切换与半成品覆盖。

### 2.2 非目标

- 不复制 `.tmtrace` 会话内容、参数集值、Bench 卡片内容、日志内容到 workspace 文件。
- 不保存凭据、API Key、密码。
- 不在 9a 恢复资源、会话源、证据或时间光标；资源/绑定语义归 9b；
  证据/时间光标/联动组/follow options 无运行时成功主体，另立 spec，9b/9c 只透传。
- 不在 9a 实现联动组/follow options（另立 spec）或 Viewports（归 9c）。
- 不改变 `.tmtrace`、DBC/ODX/A2L/ASC/BLF/MF4 的既有格式与加载语义。
- 不实现跨进程工作区共享/锁文件/协作编辑。
- 不保证多浮动窗 z-order 与停靠组结构逐字节一致；只保证窗口组、实例与几何恢复。

### 2.3 与 9b/9c 的边界（硬约束）

schema v1 中以下字段是 **9b/9c 保留区**：`resources[]`、`sessionBindings[]`、
`sharedEvidence`、`timeCursor`、`linkGroups[]`、`followOptions`（9b：前两项；
其余四项无运行时成功主体，9b/9c 均延后，另立 spec）。

- 9a 把它们当作**不透明 JSON**：加载时只校验顶层 JSON 类型（数组/对象/null），
  不解释字段、不做资源存在性、指纹、`(sourceDomain, persistedSourceId)` 唯一性
  或任何域语义校验；
- 9a **不生成**保留区内容：新建文档写 `[]`/`null`/`{}`；加载后的非空内容在
  Save/SaveAs 时**原样透传**（深拷贝后写回，不得清空或重排）；
- 9a 的保存成功/失败、dirty、退出与切换流程不得因保留区内容非空而改变语义
  （唯一的例外是 §4.1 的 `SaveAs` 路径未重写 warning）；
- 9b/9c 在**同一 schemaVersion = 1** 内为保留区赋予语义并补校验；只有形状变化才升
  `schemaVersion`。9b/9c 必须继续满足“未知字段/未知视图同版本无损”的保证；
- `resources[].path` 的相对路径语义由 9b 定义。9a 的 `SaveAs` **不重写**这些路径；
  若 `resources` 非空，SaveAs 返回 warning `ReservedResourcesNotRebased`，
  并保持原文件/内存文档可写。9b 实现路径重写并移除该 warning。

## 3. 工作区文档模型（schema v1）

### 3.1 文件形状

```json
{
  "format": "peakcan-workspace",
  "schemaVersion": 1,
  "name": "诊断复核",
  "createdWith": "PeakCan.Host/3.x",
  "views": [
    { "type": "trace", "instance": "trace#2", "lifecycle": "visible", "state": {} },
    { "type": "uds.logAnalysis", "instance": "uds.logAnalysis", "lifecycle": "hidden", "state": {} },
    { "type": "vendor.futureView", "instance": "vendor.futureView", "lifecycle": "visible", "state": {} }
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
  "layoutPreferences": { "compactTables": false },
  "resources": [],
  "sessionBindings": [],
  "sharedEvidence": null,
  "timeCursor": null,
  "linkGroups": [],
  "followOptions": {}
}
```

### 3.2 字段规则

- `format` 必须存在且等于 `"peakcan-workspace"`；缺失/类型错误 → `Corrupt`。
- `schemaVersion` 必须存在且为整数：`> 1` → `NewerVersion`；
  `1` → 接受；`< 1`、缺失、非整数 → `Corrupt`。
- `name` 可选字符串：缺失 → 空字符串；非字符串 → `Corrupt`。
- `createdWith` 可选字符串：缺失 → null；非字符串 → `Corrupt`。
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
    未知类型不解释 `state`；
  - `WorkspaceViewEntry.Raw` 是**内存态的原始条目**（合并底座），不是文件里的 `raw` 字段；
    序列化时已知字段覆盖，未知字段原样写回条目顶层。未知类型保留整个原始条目；
    已知类型同样以原始条目为底，避免跨保存周期丢未知字段。
- `dockTree`：
  - `root` 可为 `null`（空工作区、全浮动或全部隐藏）；
  - `activeViewInstanceId` 记录全局最后激活的可见实例（主区/右区/浮动统一），
    恢复时在布局建好后激活；缺省/null 时回退到活动 anchor/SelectedMainTabIndex；
    **非 null 但指向不存在或 hidden 的实例 → warning 并当作 null**，不拒绝整个文档；
  - `floatingWindows[]` 是**窗口组**，每组有 DIP 几何与内部 `layout`（可为 leaf/tabs/split）；
  - 每个 `floatingWindows[]` / `root` 节点以原始节点为合并底座（内存态 `Raw`），
    未知字段写回节点顶层；
  - 停靠树 + 浮动窗口内每个实例 id 必须唯一，且必须恰好对应一个 `views[]` 条目；
  - 未知 **dock 节点类型**（`kind` 不是 `leaf|tabs|split`）：
    拒绝整个工作区（`UnsupportedNode`），保留原文件。“保留原文”只表示不修改原文件，
    **不表示该文档可恢复或可无损保存**；
  - 节点结构损坏（缺字段、字段类型错误、id 缺失/重复、`tabs` 的 `activeIndex` 越界）
    → `Corrupt`，不进入 `UnsupportedNode`。
- `layoutPreferences`（可选对象）：
  - 当前字段 `compactTables`（bool）；未知字段以原始对象为底座写回；
  - 缺失时使用运行时默认值；类型不是对象 → `Corrupt`。
- 9b 保留区（9a 不透明）：
  - `resources`、`sessionBindings`、`linkGroups` 必须是数组；
  - `sharedEvidence`、`timeCursor` 必须是对象或 null；
  - `followOptions` 必须是对象；
  - 类型不符 → `Corrupt`；内容不校验；非空内容必须透传；
  - 缺失时按默认空值处理（`[]`/`null`/`{}`）；保存时统一写出这些键，
    不保留“键缺失”状态（空值与缺失在语义上等价）。
- 顶层未知字段：`RawEnvelope` 是**内存态原始 envelope**（合并底座），
  未知字段原样写回顶层，不额外生成 `raw` 属性；用于同 schemaVersion 向前兼容。

### 3.3 C# 模型

```csharp
public sealed record WorkspaceDocument(
    int SchemaVersion,
    string Name,
    string? CreatedWith,          // 可选；缺失为 null，类型错误在加载时已判 Corrupt
    IReadOnlyList<WorkspaceViewEntry> Views,
    WorkspaceDockTree DockTree,
    WorkspaceLayoutPreferences? LayoutPreferences,
    JsonArray Resources,          // 9b 保留区；缺失时归一到空数组
    JsonArray SessionBindings,    // 同上
    JsonNode? SharedEvidence,     // 对象或 null；只透传
    JsonNode? TimeCursor,         // 对象或 null；只透传
    JsonArray LinkGroups,         // 只透传
    JsonObject FollowOptions,     // 只透传
    JsonObject? RawEnvelope,      // 内存态合并底座，不序列化
    string? OriginPath);          // 不序列化；Save As 需要旧路径

public sealed record WorkspaceViewEntry(
    string TypeId, string InstanceId, string Lifecycle,
    JsonNode State, JsonNode? Raw);   // Raw = 原始条目，内存态，不序列化

public sealed record WorkspaceDockTree(
    JsonObject? Root,
    string? ActiveViewInstanceId,
    IReadOnlyList<WorkspaceFloatingWindow> FloatingWindows,
    JsonNode? Raw);                    // 原始 dockTree，内存态，不序列化

public sealed record WorkspaceFloatingWindow(
    double Left, double Top, double Width, double Height,
    JsonObject Layout, JsonNode? Raw); // 原始窗口组，内存态，不序列化

public sealed record WorkspaceLayoutPreferences(
    bool? CompactTables, JsonNode? Raw); // 原始对象，内存态，不序列化
```

- 文档序列化使用 `JsonNode` 手写（与 `DockModel` 一致），不依赖 `JsonSerializer` 多态；
  未知字段原样写回。
- `WorkspaceDockTree` 与 `DockModel` 的转换：
  - 导入旧 `layout.json` 时，把 `DockModel.root` + 旧 `floating[]`（逐视图）转成窗口组；
  - 运行时 `ApplyModel` 使用窗口组；`DockModel` 需要扩展 `FloatingWindowState`
    （或新增并行模型），旧 `floating[]` 只作为 legacy 输入。

### 3.4 校验、版本与错误分类

- 当前只接受 `schemaVersion == 1`；`> 1` 返回 `NewerVersion`，不降级读取、不覆盖文件。
- **无损保证只限同一 `schemaVersion`，且只对未发生结构编辑的元素完整**（见 §6.3）；
  结构编辑允许丢弃被编辑容器节点的未知字段并必须 warning；
  view 条目、保留区、顶层未知字段在任何编辑下都保留；跨 schemaVersion 不做无损承诺。
- 加载后校验：
  - `views[].instance` 全局唯一；单实例 `instance == type`；
  - 每个 `visible` 视图在 `root`/`floatingWindows` 中恰好出现一次；
  - 每个 `hidden` 视图不出现在 `root`/`floatingWindows`；
  - `root`/`floatingWindows` 中的每个 id 都有且仅有一个 `views[]` 条目；
  - `lifecycle` 只允许 `visible|hidden`；未知值 → `Corrupt`；
  - 保留区只校验顶层 JSON 类型（见 §3.2）。
- 错误分类固定，不重叠：
  - 未知 dock 节点 `kind` → `UnsupportedNode`；
  - 停靠树/浮动窗口结构损坏、未知 lifecycle、保留区顶层类型错误、schema 结构错误 → `Corrupt`；
  - 文件不存在 → `Missing`；加载与保存共用 8 MiB 上限：读取超限，或保存序列化后的
    UTF-8 字节数超限 → `TooLarge`；保存超限必须**不创建 tmp、不声称成功**，
    原文件/内存文档/dirty/身份均保持原样；
  - 目录/空/非法字符路径 → `InvalidPath`；
  - IO/权限异常 → `IoError`/`Permission`。
- 新建文档才写默认 `null`/空数组/空对象；加载后的非空值必须透传，不得清空。
- 空工作区：`views=[]`、`dockTree.root=null`、`floatingWindows=[]` 是合法文档。

## 4. Store、dirty 与退出

### 4.1 `WorkspaceStore`

新建 `Workspace/Layout/WorkspaceStore.cs`，在 `WorkspaceFileStore` 之上做文档序列化/校验：

```csharp
public enum WorkspaceLoadError
{ Missing, Corrupt, TooLarge, NewerVersion, UnsupportedNode, InvalidPath, IoError, Permission }

public enum WorkspaceSaveError
{ IoError, Permission, InvalidPath, Serialization, CaptureFailed }
// CaptureFailed 由协调器在调用 Store 之前产生；Store 自身只返回
// Serialization/IoError/Permission/InvalidPath，不接收 capture/codec 回调。

public sealed record WorkspaceLoadResult(
    WorkspaceDocument? Document, WorkspaceLoadError? Error, string? Message,
    IReadOnlyList<string> Warnings);

public sealed record WorkspaceSaveResult(
    bool Ok, WorkspaceSaveError? Error, string? Message,
    IReadOnlyList<string> Warnings);
```

- **错误类型化**：`WorkspaceFileStore` 当前只返回字符串错误，无法可靠映射到枚举。
  实现时扩展其 `SaveResult`/`LoadResult` 携带 `WorkspaceFileError`（在 catch 处保留异常类型），
  **不得靠解析错误字符串分类**。目录路径、空路径、非法字符必须映射 `InvalidPath`，不能落 `Corrupt`。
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
  - **活动 tmp 保护**：清理必须与保存串行化共用同一把锁，且只删除早于本次保存开始、
    命名不匹配当前活动 tmp 的文件；测试 `Stale_Tmp_Cleanup_Does_Not_Delete_Active_Tmp`
    断言活动 tmp 字节不变且保存成功。
- 加载：
  - 先检查大小，再**有上限地读取**（最多 `MaxWorkspaceFileBytes + 1`），避免检查后文件增长；
  - 接受 UTF-8 BOM；保存写无 BOM UTF-8；
  - 为 TOCTOU 测试提供 `IFileSystem` 或 `BeforeReadForTest` seam。
- `SaveAs(document, oldPath, newPath)`：
  - 产出**独立副本**的新文档；保留区原样复制；
  - 保存成功后才提交当前路径/文档 `OriginPath`/MRU；失败时原文件、内存文档均不变；
    `CurrentPath`/MRU 的“不变”由协调器测试断言（Store 看不到 session 身份）；
  - 9a 不重写 `resources[].path`；`resources` 非空时返回 warning
    `ReservedResourcesNotRebased`。路径重写归 9b。

### 4.2 dirty 与 revision

- 新增 `WorkspaceSession`（或 `WorkspaceFlow` 字段）：
  - `Revision` 单调递增；`MarkDirty()` 只在**真实变化**时递增：
    布局/浮动拖动、实例新增/移除/可见性变化、视图状态 codec 变化、`layoutPreferences` 变化；
  - **`SaveLayout` 不是 dirty 来源**；它是保存动作，不能反过来置 dirty；
  - 恢复流程期间禁止 `MarkDirty`（否则打开工作区立即变脏）。
- 保存：
  - 捕获时记录 `captureRevision = Revision`；
  - 保存成功后只有 `Revision == captureRevision` 才 `IsDirty = false`；
  - 保存期间用户再编辑 → `Revision` 增长 → dirty 保持 true。
- 捕获/序列化失败：
  - `Capture` 可能抛 `NotSupportedException`（`AvalonDockLayoutSnapshot.cs:68-72`）；
  - 视图状态 codec 也可能失败；
  - 这些必须由**协调器 `SaveCore`** 转成 `WorkspaceSaveError.CaptureFailed`，
    保持窗口/内存布局/dirty，向用户显示原因；原文件不变、零写盘。
    Store 只接收已捕获的 `WorkspaceDocument`，不负责调用 Capture/codec；
    因此零写盘与身份不变必须由协调器测试驱动真实保存流程断言。
- 退出保存：
  - **选择同步保存**：`OnClosing` 在 UI 线程完成捕获、序列化、写盘；
  - 失败 → 取消退出、显示结构化错误、dirty 保持、窗口不关闭；
  - 不在退出路径 fire-and-forget；不先关窗再后台保存；
  - 磁盘满/权限拒绝时保留原文件、保持 dirty。

### 4.3 三向退出与 Closing 恰好一次

- 新增 `IWorkspaceClosePrompt`：

```csharp
public enum WorkspaceCloseChoice { Save, Discard, Cancel }

public interface IWorkspaceClosePrompt
{
    WorkspaceCloseChoice Ask(string title, string message, Window? owner);
}
```

- `OnClosing` 完整顺序（必须按此顺序实现，不能把 workspace 保存插到中间）：
  1. （入口先按下方“Closing 重入”分流，只有既未提交也未在进行中的调用才进入本步）
     **检查协调器 `State == Idle`**；非 Idle → 取消关闭并提示“工作区操作进行中”，
     不弹任何其他确认；通过后**立即原子设置 `State = Closing`**，创建本次关闭的
     `ClosingAttempt`（含唯一 token），再进入后续确认；
     任一风险/草稿/三向提示取消、保存失败都必须取消 token、回到 `Idle`、清空 attempt；
     测试 `Closing_Acquired_Before_Prompts_And_Released_On_Cancel`；
  2. 现有 `ExitRisks`（刷写/脚本/HIL/编辑器）二选一确认；取消 → 不退出；
     **`WorkspaceDirty` 不放进这个二选一 `ExitRisks`**，避免先 Yes/No 再三向提示；
  3. 现有 `FlushScriptDraft` 及其失败二次确认；取消 → 不退出；
  4. 若 `WorkspaceSession.IsDirty` → 三向提示：
     - `Save` → 调用协调器内部 `SaveCore(attemptToken)`（可在 `Closing` 状态执行，绕过公共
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
- **Closing 重入（恰好一次语义）**：
  - 用显式 `ClosingAttempt`（含唯一 token 与 `Committed` 标志）代表一次关闭；
    **不要用 `State == Closing` 判断重入**，因为 Closing 内保存期间
    `Closing → Saving`，State 会暂时不是 Closing。
  - `OnClosing` 入口按固定顺序分流：
    1. `_exitCommitted == true` → 本次是保存成功后的继续关闭，
       `e.Cancel = false` 直接返回，**不重跑任何确认/保存/收尾写入**；
    2. `_closingAttempt != null && !_closingAttempt.Committed` → 嵌套 `Close()`
       在提交前到达（覆盖 `Closing`、`Closing→Saving`、收尾写入三个阶段），
       `e.Cancel = true` 直接返回，**不弹任何提示**；
    3. 否则检查 `State == Idle`；通过后创建 `ClosingAttempt`，进入确认流程；
  - 统一终态方法 `EndClosingAttempt()`：取消 token、清空 attempt、`State = Idle`。
    **所有可取消失败分支必须只经它**（风险取消、草稿取消、三向 Cancel、保存失败），
    不得各分支自行改 State；
  - **收尾写入异常例外**：HIL/窗口几何等 best-effort 写入的异常必须捕获并记录，
    然后**继续提交退出**，不得调用 `EndClosingAttempt()`、不得取消退出、
    不得重复执行收尾；测试 `FinalWrite_Failure_Still_Exits_Without_Repeating_FinalWrites`。
  - 成功路径：收尾写入完成 → `_exitCommitted = true`、attempt.Committed = true，
    保持 `State = Closing`，允许窗口关闭。
  - **本类必须是最后一个取消决策点**：现有代码只有 `AppShell.OnClosing` 一个决策点；
    将来新增 Closing 订阅者必须并入本顺序，不得在本类提交之后再取消。
    该约束写入实施台账。
  - 测试：`Nested_Close_Before_Commit_Is_Rejected_Without_Prompts`、
    `Nested_Close_During_ClosingSave_Is_Rejected_Without_Prompts`
    （保存子阶段重入零提示；保存结束后仍能正常退出）、
    `Nested_Dispatcher_Close_After_Save_Still_Exits`、
    `Cancel_After_Nested_Close_Leaves_No_Dangling_Attempt`
    （取消后再次关闭能重新走确认，不被旧 attempt 卡住）。
- 测试分层（不得混用）：
  - `WorkspaceCoordinatorTests.Clean_Exit_Still_Runs_Final_Writes`：只断言状态机终态、
    无三向提示、HIL/几何收尾 spy 被调用；**不**断言 `App.OnExit` 或 AutoSaver；
  - `WorkspaceFileOffscreenTests.Real_OnClosing_CleanExit_Runs_FinalWrites_And_AppExitAutoSaver`：
    独占真实 `App.OnExit`、AutoSaver 顺序与 host stop 断言；
  - `Exit_After_Workspace_Save_Has_No_Cancel_Branch`；
  - `Closing_NonIdle_Is_Rejected_Before_Other_Prompts`；
  - `Prompts_Order_Is_ExitRisks_Then_ScriptDraft_Then_WorkspaceSave`：
    用事件日志断言三类提示的相对顺序，workspace 三向不得提前。
- 切换工作区/保存进行中（协调器非 Idle）时，`OnClosing` 直接取消并提示；
  不允许在切换中保存或退出。
- 放弃/取消/失败路径均不得写 workspace 文件。

## 5. 工作区切换、布局、浮动与旧布局导入

### 5.1 单操作状态机与唯一协调器

新增 `WorkspaceCoordinator`，状态：

```csharp
public enum WorkspaceOperation
{ Idle, Preparing, TearingDown, Restoring, Saving, Closing }
```

> 9b 会在本枚举中增加 `AwaitingResourceChoices`；9a 不实现资源选择阶段。

- 所有 New/Open/Save/SaveAs/Closing 入口先检查 `State == Idle`；非 Idle 时拒绝并提示
  “工作区操作进行中”。
- `Save`/`SaveAs` 进入 `Saving`，完成后（成功或失败）回 `Idle`；
  `Closing` 进入 `Closing`，取消/失败回 `Idle`，成功退出进程。
- 组合操作必须走内部方法，不走公共入口：
  - `SaveCore(OperationToken?)`：允许在 `Idle`/`Closing` 调用；传入 Closing attempt token 时
    每次 I/O、continuation 前都检查 token 未取消；
  - `SaveAsCore()`：允许在 `Idle`/`Saving` 调用（无路径 Save 转 SaveAs）；
  - 公共 `SaveCommand`/`SaveAsCommand` 仍只在 `Idle` 可用；
  - 状态迁移：
    - `Idle → Saving → Idle`；
    - `Closing → Saving`：保存成功 → 回 `Closing` 并继续退出；保存失败/用户取消退出
      → 经 `EndClosingAttempt()` 回 `Idle`（窗口保留，dirty 保持）；
      **Saving 子阶段仍保留 ClosingAttempt**，`OnClosing` 重入按 §4.3 静默拒绝，
      不得落普通非 Idle 提示分支；
    - `Saving → SaveAsCore → Saving`。
  - 测试：Closing→Save 成功/失败；无路径 Save→SaveAs 成功/失败。
- 每次 Open/New 递增 `Generation`，并为每次操作创建独立 `OperationToken`（CTS）；
  成功/取消/失败终态统一取消 token；continuation 必须检查 token，不能只看 generation。
- 测试：Preparing/TearingDown/Restoring/Saving/Closing 期间再次 Open/Save/SaveAs/Closing 被拒绝；
  晚到结果在操作已回 Idle 后、或下一代操作期间到达均不生效。

### 5.2 切换事务阶段

New/Open 必须按以下阶段执行；任一步取消/失败都不得把当前工作区身份指向新文件：

1. **Prepare**：读取并校验文档，构造**布局恢复计划**（视图物化顺序、未知视图占位、
   视图状态 codec、浮动窗口组、活动视图候选）；不修改当前工作区、不卸载现有源。
2. **Risk confirm**：汇总当前 dirty、运行中的任务（刷写/脚本/HIL/Bench 等）与各视图关闭风险；
   任一用户取消 → 不做任何拆除、不切换身份。
3. **Teardown**：
   - 先按阶段 2 的确认执行停止（Script/HIL/Bench/UDS/刷写等既有 stop 路径）；
     停止失败 → 中止切换，旧工作区保持，不进入拆除；
   - **从第一次破坏性拆除开始**立即进入部分切换态：
     `CurrentPath = null`、`IsDirty = true`、`Revision++`；旧文件保持不变；
   - 再用 `Remove` 策略关闭视图，不再逐视图弹确认（风险已在阶段 2 一次性确认）；
   - 任何拆除失败 → 保持 untitled/dirty，显示错误；**不得**保留旧 `CurrentPath`。
4. **Build skeleton**：`ApplyModel` 一次性构建停靠树 + 浮动窗口组空骨架。
5. **Restore**：按计划物化视图、应用视图状态、建立未知视图占位、解析活动视图候选；
   任何失败（工厂抛错、状态 codec 抛错、浮动窗口无法建立）进入“部分恢复”状态：
   `CurrentPath = null`（未命名工作区）、dirty 置 true、不切换 MRU、不把身份指向新文件；
   显示结构化错误并保留旧文件原样。失败视图在 live 骨架的计划位置降级为占位并记录
   warning；若骨架整体构建失败，原子替换为目录默认骨架，并为**每个可见 `views[]` 条目**
   建立占位（hidden 不物化），保证布局仍可操作、可保存。
   **骨架不变量**：骨架构建/恢复失败后，要么完整恢复一个可继续操作的骨架，
   要么原子替换为明确的空/默认骨架；禁止留下不可保存的半棵树。
   **保存投影（唯一规则）**：部分恢复后保存**只使用完整 live dockTree/floatingWindows**
   （含占位与默认回退位置），不使用原始停靠树；失败/占位视图保留原始
   `views[].type/instance/state/未知字段`，不保留其原始浮动位置。
   这样失败窗口不会在下次保存复活，也不需要停靠子树混合算法；保留区仍按 9a 规则透传。
   保存成功后，用**实际写出的文档**替换内存 `Raw`/`RawEnvelope`/恢复底座，
   后续保存以新文档为底（`PartialRestore_Repeated_Save_Does_Not_Resurrect_Original`）。
   测试 `Skeleton_Failure_Then_Save_Keeps_Original_View_State_And_Refs` 与
   `Skeleton_Failure_Edit_Then_Save_Uses_Live_Layout`、`PartialRestore_Edit_Then_Save_Uses_Live_State`。
6. **Activate & commit**：按候选循环激活活动视图；激活失败只记 warning 并回退到
   下一候选，全部失败时布局仍有效、允许无活动视图，**不进入部分恢复、不阻塞 commit**。
   **最后**提交 `CurrentPath`、dirty 基线、MRU。提交后旧工作区不再可回退。

- `ApplyModel` 现有约束“已有附件时拒绝重建”（`AvalonDockWorkspaceHost.cs:108-123`）
  由阶段 3 保证：拆完再建。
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
  - 恢复阶段工厂抛错：失败视图落占位、其余视图可用、untitled/dirty；
  - 中途失败不切换身份；成功后才进 MRU；
  - **成功 Open 后紧接着 Save/Closing 不被拒绝**（证明状态回到 Idle）。

### 5.3 浮动捕获与恢复

- 捕获：
  - `AvalonDockLayoutSnapshot.Capture` 遍历 `manager.Layout.FloatingWindows`，
    按**窗口组**写入 `WorkspaceFloatingWindow`：窗口 DIP 几何 + 内部 `layout`（leaf/tabs/split）；
  - 浮动视图从停靠树中排除，保证实例 id 唯一；
  - 多个视图共享一个浮动窗口时，只生成一个窗口组，不拆成多个窗口。
- 恢复：
  - `ApplyModel` 扩展后仍**只允许在无附件时调用**（阶段 3 拆完后），一次性构建
    `root` 与 `floatingWindows` 的空骨架；浮动窗口内的 `LayoutAnchorable` 已处于浮动状态；
  - `Attach` 只就地填充空骨架，不新建第二个停靠锚点；
  - `DefaultPlacement.Floating` 在“已是 saved floating skeleton”时**不得再次 Detach**；
    `WorkspaceViewController` 必须通过 `_host.IsViewPlaced(id)`（或等价）判断，
    **不得只查停靠树**；
  - 扩展 `ApplyModel` 把浮动窗口组写进 `_manager.Layout.FloatingWindows`；
    现有 `HasAnchorFor` 走 `Layout.Descendents()`，已能看到浮动锚点，
    **不要为此改谓词本身**；`IsViewPlaced` 需确认覆盖浮动并加测试；
  - 恢复顺序：骨架 → Attach → 视图状态 → 激活；不在 Attach 后再搬动窗口。
- **单个浮动窗口恢复失败**（几何 NaN/非正尺寸、`layout` 结构非法、宿主拒绝创建）：
  - 跳过该窗口（不进入骨架），其内部视图按目录 `DefaultPlacement` 回退放置；
    若目录要求 Floating，则用默认浮动几何；若目录要求 Docked，则停回主区域；
  - 记录 warning `FloatingWindowRestoreFailed`；
  - 按 §5.2 阶段 5 的“部分恢复”处理：`CurrentPath=null`、dirty=true、旧文件不变，
    避免把降级后的布局静默覆盖原文件；文档仍保持可保存/可再次打开；
  - 不得因此把整份工作区判 `Corrupt`（几何是 UI 提示，不是文件完整性）；
  - 测试 `Floating_Restore_Failure_Falls_Back_To_Default_Placement_And_Warns`
    同时断言 untitled/dirty。
- 几何与 DPI：
  - 文件存 DIP；恢复时按各显示器 `WorkArea` 做可见面积校验，而不是只看
    `SystemParameters.VirtualScreen*`；
  - 完全不可见（显示器断开）时回落到主显示器可视区域并记录 warning；
  - DPI 换算/夹取抽成可注入的纯逻辑（`IWorkspaceScreenGeometry`），STA 测试只验接线；
    真实 DPI 改变/显示器断开列入 UIA 或人工验收，不列为 offscreen 自动通过。
- AvalonDock 5.1.0 的全局 `DockAllFloatingWindows` 副作用：
  - **单视图关闭**：capture 所有浮动窗 → `DockAllFloatingWindows` → 关闭目标 →
    重新 float 未受影响窗口（保留原 group 归属、几何、active tab）；
    测试 `WorkspaceFileOffscreenTests.Single_View_Close_Refloats_Unaffected_Floating_Windows`；
  - **批量 teardown**：关闭所有浮动视图，不重新 float；禁止在 teardown 循环里
    反复 re-float 造成窗口重建；
    测试 `WorkspaceFileOffscreenTests.Bulk_Teardown_Does_Not_Refloat_Or_Recreate_Floating_Windows`
    （统计 re-float/浮动窗口创建次数）；
  - 两条都是 STA/真实宿主行为，**不得**放进 `WorkspaceImportTests` 用 DTO 模拟；
  - 多浮动窗 z-order/停靠组结构不保证逐字节一致，但实例与几何必须恢复；
  - 该限制写入实施台账。

### 5.4 旧布局导入（§8.4）

- 默认工作区路径：`%APPDATA%/PeakCan.Host/default.pcworkspace.json`。
- 最近工作区：最多 **10** 条，保存在 `%APPDATA%/PeakCan.Host/workspace-recent.json`。
- 发现顺序：
  1. 命令行/最近工作区显式路径；
  2. 默认工作区路径（存在且通过校验 → 直接使用，不导入）；
  3. 无有效工作区 → 尝试旧文件导入。
- 启动分支固定为下表，不得把不同失败混成一个“空工作区”：

  | 场景 | 行为 |
  |---|---|
  | 显式路径有效 | 使用该工作区；不导入 |
  | 显式路径缺失/损坏/超限/版本不支持/权限 | 提示一次具体错误；启动**未命名空工作区**；不回退默认路径、不导入旧文件 |
  | 默认工作区存在且有效 | 使用；不导入 |
  | 默认工作区存在但无效 | **保留原字节，不覆盖、不导入**；启动未命名空工作区；状态栏 warning，每次启动最多一次 |
  | 默认缺失 + 旧文件均缺失 | 静默启动未命名空工作区 |
  | 默认缺失 + 旧文件可读 | 执行导入，且只写默认路径（目标不存在） |
  | 旧文件损坏/版本不符/超限/权限 | 保留旧文件原字节；不写 marker、不写工作区；启动未命名空工作区；提示一次“重试/跳过” |
  | 导入原子写失败/重读失败 | 删除本次新建的目标文件（仅当本次创建）；不写 marker；旧文件不变；提示失败 |
  | 导入写入前目标被他人创建 | 放弃导入、不覆盖；按“默认工作区存在”分支处理 |

- “未命名空工作区”不写文件、不提示导入；用户首次保存时才落盘
  （有路径直接保存，无路径转另存为）。
- 固定顺序：
  1. 读取 `layout.json` / `window-state.json` 并校验（缺失/损坏/超限分别处理，不抛到用户面前）。
     **格式校验**：`layout.json` 必须为 `layout/v1`，`window-state.json` 必须为
     `window-state/v1`；版本不匹配 → 导入失败（结构化），不修改旧文件，
     不得把未知版本当有效数据。
  2. 生成新工作区内容：
     - `layout.json.dockLayout` → `dockTree.root`（`DockModel.Deserialize`）；
     - **视图集合** = 停靠树/浮动树中的实例 id ∪ `instanceTypes` 的 key：
       - 树中 id 有 `instanceTypes` 映射 → `views[] = { type: 映射值, instance: id }`，
       lifecycle 由树位置决定（树内 = visible）；
       - 树中 id 缺映射 → 从树中移除该 id（递归折叠空容器）并 warning，
         不得用 instance id 猜 type；
       - `instanceTypes` 中不在树内的 key → `views[]` 条目，lifecycle=hidden；
     - `selectedMainTab`/`selectedRightTab` 下标 → 按当前目录/骨架解析成视图 id 的激活项；
       两者都有效时**以 `selectedMainTab` 为准**，仅当它无法解析到可见视图时才用
       `selectedRightTab`；两者都无效 → 活动项为 null，走启动候选循环；
     - `visibleMainTabs` 只作用于**主区域视图**：
       - `null`/空串 = 全部可见；
       - 有效 key 不在子集内 → 该视图置 `hidden` 并从主区域树移除（折叠空容器）；
       - 未知 key → warning 并继续应用其余有效 key（**不整体回退**）；
       - 子集内的视图不得被隐藏；浮动/右栏视图不受此字段影响；
     - `rightPanelWidth` → 用 `LegacyLayoutMigration.RightPanelWidthToRatio(width, totalWidth)`
       换算；`totalWidth` 取当前停靠区宽度/窗口宽度；
       **若 `dockLayout` 的根节点恰好是“主区域|右栏”分屏，以根分屏比例为准，
       不再用旧像素宽度覆盖**（新增 `LegacyLayoutMigration.TryGetRootRightPanelRatio`，
       只匹配根分屏；不使用递归 `TryGetRightPanelRatio`）；
     - `compactTables` → 文档级 `layoutPreferences.compactTables`（显式字段，不依赖实现计划）；
     - `window-state.json` 的 `MultiFrame`/`BenchPanel` 几何 → 对应视图的**单视图浮动窗口组**
       （`multiframe`/`bench`）；`AppShell` 几何继续留在 `window-state.json`；
       已退役 `TraceViewer` 键忽略；
     - 9b 保留区写空（`resources: []`、`sessionBindings: []`、`sharedEvidence: null` 等）。
  3. 原子写入默认工作区文件（tmp + 替换）；**目标必须不存在**；
     若目标已存在（含并发创建），一律不覆盖，按 §5.4 决策表处理。
  4. **重新读取**新文件并校验结构完整；只有这一步成功才算“新文件有效”。
  5. 写入导入完成标记（`%APPDATA%/PeakCan.Host/workspace-import.json`，含
     `schemaVersion`、`importedAt`、`sourcePaths`、`workspacePath`、`skipped`）。
     **marker 是辅助审计信息**：步骤 5 失败不把已有效的工作区回滚为失败；
     保留工作区、返回 warning，下次启动以有效工作区为准。
  6. 停写范围（**工作区特性启用后立即生效，不依赖导入是否成功**）：
     - `LayoutStateStore` 的恢复与写入都不再参与启动/保存；旧文件只作为导入源，不删除；
     - `WindowStateStore` 停止 `MultiFrame`/`BenchPanel` 旧键写入，**继续读写 `AppShell`**；
       保存时过滤已迁移键，避免把它们重写回文件；
     - 因此“未命名空工作区”不会被旧 `layout.json` 重新填充；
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

### 5.5 重置布局

两个命令契约必须可区分，不能实现成同一操作。

- **共同约束**：只重排停靠/浮动布局，**不 teardown、不关闭/Dispose 视图 VM、
  不执行 DomainStop**；现有 attachment 以 detach/reattach 方式复用，视图状态
  （`views[].state`、`layoutPreferences`）、9b 保留区、`CurrentPath`/身份均不变；
  不删除日志/会话/参数集/Bench 卡片。只确认“放弃当前布局编辑”，不弹运行任务风险确认
  （因为不停止任何领域）。
- **重置当前布局**：
  - 输入：**当前工作区文档中保存的 `dockTree`/`floatingWindows`/`views[].lifecycle`**
    （不是应用默认组合，不重新读文件）；
  - 先 capture 当前布局与文档布局比较：相等 → no-op、不置 dirty；不等 → 布局-only 重建；
    成功后 `Revision++`、`IsDirty=true`。
- **恢复出厂布局**：
  - 输入：**视图目录的 `DefaultPlacement` 组合**（应用默认布局），不读当前文档布局；
  - 已知视图按目录默认 placement 重建；未知视图不丢条目，置为 hidden 并保留原始
    state/未知字段；当前布局已等于目录默认组合 → no-op；否则重建并置 dirty。
- **状态机**：重置走 `Preparing → Restoring → Idle`，**不进入 `TearingDown`**
  （不关闭视图）；Idle 门仍适用，操作期间其他工作区命令被拒绝。
- **失败回退**：重建任一步失败 → 用操作前 capture 的布局回滚；回滚也失败时，
  才按 §5.2 部分恢复进入 untitled/dirty 并报错。**不允许**留下不可保存的半棵树。
- 测试：
  `ResetCurrentLayout_Applies_Saved_Document_Layout`、
  `ResetCurrentLayout_NoOp_When_Already_Equal`、
  `RestoreFactoryLayout_Uses_Catalog_Defaults_And_Keeps_Reserved`、
  `Reset_Failure_Rolls_Back_Previous_Layout_And_Keeps_Identity`、
  `Reset_Rollback_Failure_Enters_Untitled_Dirty`。

## 6. 未知视图、未知节点与向前兼容

### 6.1 未知视图占位

- 加载时 `views[]` 的 `type` 不在目录：
  - 创建灰化占位视图（`WorkspaceUnknownView`），标题包含原始 `typeId`；
  - 按 `lifecycle`：`visible` 在原位置/原尺寸放入停靠树或浮动窗口；`hidden` 登记但不物化；
  - 保留该 `views[]` 条目的完整 JSON（含 `state`、未知字段）；
  - 保存时原样写回，不丢字段、不改 `type`/`instance`。
- 控制器必须有一条明确的 workspace-only 路径（与现有实现对齐，不能只登记）：
  - `WorkspaceViewController` 增加 workspace-only 注册表
    `RegisterWorkspaceOnlyInstance(viewInstanceId, typeId, view, vm, placement)`；
  - `ResolveTypeId` **先查 workspace-only 注册表，再查目录**；
    现有实现（`WorkspaceViewController.cs:125-134`）只回查目录，未知类型会返回 null，
    必须在此处改顺序；
  - 注册时初始状态必须是 `NotCreated`，不能预标 `Visible`：
    现有 `Materialize` 的 `Visible` 快路径（`:240-251`）会直接返回，
    占位就永远不会被创建；
  - `Materialize` 对 workspace-only 实例先创建占位、再置 `Visible`；
    hidden 占位保持在 `NotCreated`，首次唤回才走同一路径；
  - `Prune` 保留 `views[]` 中存在的 id；
  - `ResolveDataSource` 返回 `ViewDataSource.Unknown`（新增枚举值），写守卫按只读处理；
  - `IsRightPanelView` 返回 false；标题用 typeId；
  - `TryClose` 必须在关闭策略（`:386-440`）**之前**增加 workspace-only 提前分支：
    只 `Remove` 占位并移除注册项，不执行确认/DomainStop/领域策略；
  - 测试（三条都要执行，不只测注册与原文保存）：
    `WorkspaceOnly_Visible_Placeholder_Materializes`、
    `WorkspaceOnly_Hidden_First_Recall_Creates_Placeholder`、
    `WorkspaceOnly_Close_Skips_DomainPolicy_And_Removes_Entry`。
- 未知视图不阻塞其他视图恢复；状态栏/占位提示“未知视图类型”。

### 6.2 未知 dock 节点

- 分类点在**加载校验**（`WorkspaceDocumentValidator`，由 `WorkspaceStore.Load` 调用），
  不是 `AvalonDockWorkspaceHost.BuildNode`：校验通过后才允许进入 `ApplyModel`。
- 未知 `kind` → `WorkspaceLoadError.UnsupportedNode`，拒绝整个工作区，原文件字节不变；
  不得静默丢弃节点，也不得同时声称可恢复又抛错。
- 结构损坏（缺字段、类型错误、id 重复/缺失、`activeIndex` 越界）→ `Corrupt`。
- `BuildNode` 对未知节点的抛错是**防御性不变量**（已校验文档不应到达）；
  若另测该防御行为，必须直接调用 host，不得复用 Store 测试充当覆盖。
- 测试断言返回的错误枚举、原文件字节不变；两者不得混用。

### 6.3 未知字段与跨保存周期

- `Raw`/`RawEnvelope` 是内存态合并底座，**不序列化为嵌套 `raw` 属性**；
  序列化时递归遍历：以原始节点为底深拷贝，已知字段覆盖，未知字段原样写回各自层级。
- **live 节点与原节点的关联规则**（必须实现，不能只写“合并”）：
  - `views[]`：按 `instance` 关联，任何结构编辑都保留原始条目；
  - `floatingWindows[]`：按“组内实例 id 排序集合 + 同集合出现序号”关联；
    集合变化则视为新组，原组的未知字段可丢弃并 warning；
  - dock 容器节点（`root`/`split`/`tabs`）：按结构路径（如 `root/0/1`）关联；
    仅当该路径的 `kind` 与有序后代实例 id 集合均未变时复用原始未知字段；
    节点被移动/增删子项/改变 kind → 视为新节点，原节点未知字段可丢弃；
    若被丢弃的节点确有未知字段，必须写 warning `UnknownDockFieldsDropped`；
  - `layoutPreferences`：整体关联，未知字段保留；
  - 9b 保留区：整段原文透传，不参与结构合并。
- **跨保存周期**：`AppShell.SaveLayout` 不能直接用 `Capture` 的全新模型替换文档底座；
  保存流程必须按上述规则把捕获结果合并进原始文档，否则第二次保存会丢未知字段；
- **保存成功后**：用实际写出的文档替换内存 `Raw`/`RawEnvelope`/恢复底座，
  下一次保存以新文档为底（防止“原始投影”在重复保存中复活）。
- 测试必须执行 `load → capture/save → load → capture/save` 两次完整保存，逐路径断言
  顶层、view、dock node、floating window、`layoutPreferences` 以及全部 9b 保留区的
  未知字段与嵌套结构；保留区断言 **JSON 深度结构相等且数组顺序不变**
  （经 `JsonNode` 解析/重序列化后比较，不用原始字节比较）；
  另测 `Edited_Dock_Node_Drops_Unknown_Fields_With_Warning`。
- 无损保证只限同一 `schemaVersion`，且只对**未发生结构编辑的元素**承诺完整；
  结构编辑允许丢弃被编辑容器节点的未知字段，但必须 warning。
  view 条目、保留区、顶层未知字段在任何编辑下都保留。`>1` 拒绝加载。

## 7. UI 命令与入口基线

### 7.1 文件菜单命令

新增（快捷键在实现计划中定死，避开现有 Ctrl+N/Ctrl+S/Ctrl+Shift+S）：

- `新建工作区`：清空布局/视图状态（需确认 dirty），不删除资源文件；
- `打开工作区...`：`IFileDialogService` 选 `.pcworkspace.json`，加载并应用布局；
- `保存工作区`：有路径直接保存，无路径转另存为；
- `工作区另存为...`：选择新路径；9a 不重写保留区路径，非空 `resources` 时提示 warning；
- `最近工作区`：MRU 列表（最多 10 条），清空最近；
- `重置当前布局` / `恢复出厂布局`：确认后重置布局，不动保留区。

### 7.2 入口基线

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
  - 必须 `entryKind == "menu"`、`currentLocation == newLocation == "command:*"`、
    不是 pending，且对应源码入口仍存在（`sourceRetired != true`）；
  - 现有 stale 守卫必须把“源码仍存在的 `new` 条目”视为活跃，不得判 stale；
    只有源码入口消失/退役后才允许转 stale/wontfix；
  - **禁止**为了绕过 stale/位置检查把 `new` 条目标成 `sourceRetired=true`；
  - 只有当命令变成工作区视图时，才改成 `migrated` + `view:*`；
  - 加防滞留守卫 `New_Entries_Have_Command_Location_And_Are_Not_Pending`；
    若 `new` 条目已出现同名 `view:*`，测试必须报错。

## 8. 测试与反向验证

### 8.1 单元/集成测试

- `WorkspaceStoreTests`：
  - `Save_Partial_Write_Failure_Preserves_Original`；
  - `Load_NewerVersion_Rejected`；
  - `Load_Bounded_Read_After_Growth_Is_TooLarge`（`IFileSystem`/`BeforeReadForTest` seam）；
  - `Save_Stale_Tmp_Cleanup_Warning`（清理失败 → `Ok=true` + warning）；
  - `Stale_Tmp_Cleanup_Does_Not_Delete_Active_Tmp`（活动 tmp 字节不变、保存成功）；
  - `Save_Serialization_Failure_Zero_Writes`（只覆盖 Store 自身的序列化失败：
    零写盘、原文件字节不变；**Capture/codec 失败归协调器**，不在此类伪造）；
  - `SaveAs_Failure_Preserves_Original_File`（Store 侧只断言原文件与内存文档；
    `CurrentPath`/MRU 归协调器）；
  - `SaveAs_NonEmpty_ReservedResources_Returns_Warning`（保留区原样、warning、非错误）；
  - `Load_ReservedSection_WrongShape_Is_Corrupt`；
  - `Load_Unknown_Dock_Node_Is_Unsupported`（原文件字节不变）；
  - `Load_Malformed_Dock_Node_Is_Corrupt`；
  - `Load_Unknown_Lifecycle_Is_Corrupt`；
  - `Load_InvalidPath_Is_InvalidPath`（目录/空/非法字符，不落 `Corrupt`）；
  - `Load_Bom_Accepted_And_Save_Writes_No_Bom`；
  - `RoundTrip_Two_Saves_Preserves_Unknown_And_Reserved_Content`（两次完整保存，
    含 `resources`/`sessionBindings`/`sharedEvidence`/`timeCursor`/`linkGroups`/`followOptions`；
    保留区按 **JSON 深度结构相等且数组顺序不变**比较）。
- `WorkspaceDocumentTests`：
  - `SchemaV1_RoundTrip`；`SingleInstanceId_Equals_Type`；多实例唯一；`Empty_Workspace_Is_Valid`；
  - `Visible_Appears_Exactly_Once`；`Hidden_Not_In_Tree`；`Duplicate_ViewInstance_Is_Corrupt`；
  - `FloatingWindowGroups_RoundTrip`（窗口组、内部 Tab 顺序、active index）；
  - `ActiveViewInstance_RoundTrips`；
  - `Invalid_ActiveViewInstance_Falls_Back_With_Warning`（指向 hidden/不存在 → null + warning）；
  - `Unknown_View_Raw_Preserved`；
  - `Edited_Dock_Node_Drops_Unknown_Fields_With_Warning`
    （结构编辑的容器节点未知字段允许丢弃，但必须 warning；未编辑节点仍保留）；
  - 以下三条是**保存投影集成测试**，必须走真实协调器流程
    （Open → 注入 skeleton/factory/codec 失败 → 占位/部分恢复 → 编辑 → 真实 Save → 重新 Load），
    归 `WorkspaceCoordinatorTests`，不得留在纯 DTO 的 Document 测试：
    `Skeleton_Failure_Then_Save_Keeps_Original_View_State_And_Refs`、
    `Skeleton_Failure_Edit_Then_Save_Uses_Live_Layout`、
    `PartialRestore_Edit_Then_Save_Uses_Live_State`、
    `PartialRestore_Repeated_Save_Does_Not_Resurrect_Original`。
- `WorkspaceViewControllerTests`：
  - `PersistedHidden_Recall_WithoutDuplicateAnchor`：冷恢复 `lifecycle=hidden` 为
    `NotCreated`；首次唤回 `Materialize→Attach→Activate`，不重复锚点/不重复 Detach；
  - `WorkspaceOnly_Visible_Placeholder_Materializes`；
  - `WorkspaceOnly_Hidden_First_Recall_Creates_Placeholder`（`NotCreated` 起步，
    首次唤回才物化）；
  - `WorkspaceOnly_Close_Skips_DomainPolicy_And_Removes_Entry`。
- `WorkspaceCoordinatorTests`（新建，`tests/PeakCan.Host.App.Tests/Workspace/`）：
  - `NonIdle_Rejects_New_Open_Save_SaveAs_Closing`（覆盖 Preparing/TearingDown/Restoring/
    Saving/Closing 每个状态）；
  - `Late_Prepare_Result_Discarded`（generation + operation token）；
  - `Risk_Cancel_Leaves_Identity_Layout_Dirty_Unchanged`；
  - `StopFailure_Does_Not_Teardown`；
  - `Teardown_SecondView_Failure_Enters_Untitled_Dirty_Clean`；
  - `Teardown_SecondView_Failure_Enters_Untitled_Dirty_DirtyStart`；
  - `Restore_Factory_Failure_Falls_Back_To_Placeholder_And_Untitled_Dirty`；
  - `Skeleton_Build_Failure_Enters_Untitled_Dirty_Idle`；
  - `Successful_Open_Then_Save_And_Close_Allowed`；
  - `Activate_Failure_Falls_Back_Without_Blocking_Commit`
    （激活失败只 warning/候选回退，不进入部分恢复、不阻止身份提交）；
  - `SaveCore_During_Closing_Succeeds_And_Continues_Exit`；
  - `SaveCore_During_Closing_Failure_Returns_Idle`；
  - `Closing_Acquired_Before_Prompts_And_Released_On_Cancel`；
  - `Nested_Close_Before_Commit_Is_Rejected_Without_Prompts`；
  - `Nested_Close_During_ClosingSave_Is_Rejected_Without_Prompts`；
  - `Nested_Dispatcher_Close_After_Save_Still_Exits`；
  - `Cancel_After_Nested_Close_Leaves_No_Dangling_Attempt`；
  - `Exit_After_Workspace_Save_Has_No_Cancel_Branch`；
  - `Clean_Exit_Still_Runs_Final_Writes`；
  - `FinalWrite_Failure_Still_Exits_Without_Repeating_FinalWrites`
    （收尾异常被捕获记录，不取消退出、不重跑收尾）；
  - `SaveCore_CaptureFailure_Zero_Writes_KeepsDirtyRevisionAndPath`（真实 `SaveCore` +
    Capture seam + 写盘 spy：零写盘、原文件字节不变、dirty/`Revision`/`CurrentPath` 不变）；
  - `SaveCore_CodecFailure_Zero_Writes_KeepsDirtyRevisionAndPath`（与 Capture 分开命名）；
  - `SaveAs_Failure_Leaves_CurrentPath_And_Mru_Unchanged`；
  - `SaveWithoutPath_Delegates_To_SaveAs_And_Returns_Idle`（`Saving→SaveAsCore→Saving` 成功）；
  - `SaveWithoutPath_SaveAsFailure_Returns_Idle_And_KeepsIdentity`；
  - `Save_Then_Close_Allowed`、`Closing_Cancel_Returns_Idle`；
  - `Closing_NonIdle_Is_Rejected_Before_Other_Prompts`；
  - `Prompts_Order_Is_ExitRisks_Then_ScriptDraft_Then_WorkspaceSave`；
  - `Skeleton_Failure_Then_Save_Keeps_Original_View_State_And_Refs`；
  - `Skeleton_Failure_Edit_Then_Save_Uses_Live_Layout`；
  - `PartialRestore_Edit_Then_Save_Uses_Live_State`；
  - `PartialRestore_Repeated_Save_Does_Not_Resurrect_Original`
    （连续两次保存后，失败的浮动窗口/原始停靠树不复活）；
  - `Reset_Preserves_Reserved_Sections_And_ViewState`（重置布局只改布局）；
  - `ResetCurrentLayout_Applies_Saved_Document_Layout`；
  - `ResetCurrentLayout_NoOp_When_Already_Equal`；
  - `RestoreFactoryLayout_Uses_Catalog_Defaults_And_Keeps_Reserved`；
  - `Reset_Failure_Rolls_Back_Previous_Layout_And_Keeps_Identity`；
  - `Reset_Rollback_Failure_Enters_Untitled_Dirty`。
- `WorkspaceImportTests`：
  - 右栏宽度用 `RightPanelWidthToRatio(width, totalWidth)`；**根分屏比例优先**
    （新增根匹配 API，不用递归）；选中索引按视图 id；
    `visibleMainTabs` 仅隐藏不在子集内的目录视图；null/空串 = 全可见；未知 key warning；
  - `Import_RootRatio_Wins_Over_LegacyWidth`：根比例、后代比例、legacy 像素宽度使用
    **三个互不相同的数值**，断言采用根比例；`Import_NonRootSplit_Not_Used` 断言递归
    后代分屏不参与；legacy 宽度 fallback 断言具体非零数值，不只断言“非零”；
  - 宽度为 0/NaN/总宽度不可读时按 `RightPanelWidthToRatio` 的 fallback，不写 0；
  - `Import_CompactTables_Maps_To_LayoutPreferences`；
  - `window-state.json` 的 MultiFrame/BenchPanel → 单视图浮动窗口组；AppShell 键继续可写；
    已退役 `TraceViewer` 键忽略；
  - 导入后 `WindowStateStore` 只写 AppShell 并过滤已迁移键；MultiFrame/BenchPanel 不被重写；
  - `Import_Step4_Failure_No_Marker`；步骤 4 成功但步骤 5 失败 → 工作区有效 + warning + 下次不重导；
  - `Import_ExistingValidWorkspace_Wins`；标记损坏/路径失效；用户 Skip → 标记 skipped；
  - 导入失败不覆盖、不刷屏；`Import_OldFiles_Bytes_Unchanged`（导入操作前后 SHA-256/字节不变）；
  - `Import_SecondStart_Idempotent`；
  - `DefaultWorkspace_Invalid_Is_Not_Overwritten_And_No_Import`；
  - `Explicit_Path_Failure_Does_Not_Fall_Back_To_Default_Or_Import`；
  - `Legacy_Missing_Both_Starts_Silent_Untitled`；
  - `WorkspaceStartup_Does_Not_Restore_Legacy_Layout_When_No_Import`
    （工作区特性启用后旧 `layout.json` 不参与启动，未命名空工作区不被旧布局填充）；
  - `Legacy_Unreadable_Prompts_Once_And_Keeps_Files`；
  - `Import_Write_Failure_Removes_New_Target_And_No_Marker`；
  - `Import_InstanceTypes_Missing_Mapping_Drops_Node_With_Warning`；
  - `Import_Extra_InstanceTypes_Become_Hidden`；
  - `Import_VisibleMainTabs_Mixed_Valid_Unknown_Applies_Valid`。
- `WorkspaceFloatingGeometryTests`（**纯逻辑，非 STA**）：
  - `WorkArea_Clamp_And_MainFallback`：按各显示器 `WorkArea` 夹取；
    完全不可见 → 主屏；DPI 换算纯逻辑测试（1.0/1.25/1.5）；
  - 真实 DPI 改变/显示器断开 → UIA 或人工验收，不列自动通过；
  - STA 的捕获/恢复往返、精确几何、多窗口组、`Detach` 计数放
    `WorkspaceFileOffscreenTests`。
- `WorkspaceUnknownViewTests`（端到端占位行为；控制器 API 归 `WorkspaceViewControllerTests`）：
  - `Unknown_View_Exact_TreePath_And_TabIndex`：断言**精确树路径/父 split/子索引/
    Tab 组位置**与源文档一致；
  - 标题 typeId、Close 仅移除、保存原样回写；
  - 未知 dock 节点 → `UnsupportedNode`、原文件字节不变（校验层已覆盖，端到端再验一次）。
- `WorkspaceDirtyExitTests`（纯逻辑/非 STA）：
  - 生产布局变化源必须集中到宿主/会话适配器（布局元素集合/顺序/分隔尺寸/浮动几何/
    tab 选择），不能只测一个直接调 `MarkDirty` 的测试钩子；
  - 恢复流程期间的变化不置 dirty；tab 选择、浮动几何、`layoutPreferences`、
    各声明 codec 状态变化分别断言；
  - 保存成功清 dirty；`Save_Failure_Keeps_Dirty`（保存失败保持）；
    `SaveDuringEdit_KeepsDirty`（保存期间再编辑 → dirty 保持）；
  - 三向提示 Save/Discard/Cancel；Discard 不写 workspace、不执行旧 `SaveLayout()`；Cancel 不退出；
  - 保存失败时状态栏显示**具体错误码 + store 诊断**
    （`Exit_Save_Failure_Shows_Structured_Error_In_StatusBar`），断言 Closing 被取消；
  - IO 失败在本类命名测试并断言窗口保持打开；Capture/codec 的零写盘、dirty/身份保持
    由 `WorkspaceCoordinatorTests` 的 `SaveCore_*Failure_Zero_Writes_*` 覆盖（不在本类伪造）；
  - STA 拖拽接线用例统一放 `WorkspaceFileOffscreenTests`（`Drag_RealDockModel_MarksDirty`）。
- `WorkspaceCommandTests`（命名执行测试，不能只做基线登记）：
  - `OpenWorkspaceCommand_Uses_Selected_Path`；
  - `SaveWorkspaceCommand_WithPath_Saves_Directly_Without_Dialog`；
  - `SaveWorkspaceCommand_Without_Path_Delegates_To_SaveAs`；
  - `SaveWorkspaceAs_Success_Updates_CurrentPath_And_Mru`；
  - `SaveWorkspaceAs_Failure_Leaves_CurrentPath_And_Mru_Unchanged`；
  - `NewWorkspaceCommand_Confirms_Dirty_And_Does_Not_Delete_Resources`；
  - `ClearRecentWorkspacesCommand_Clears_Mru_Only`；
  - `ResetLayoutCommand_Preserves_Reserved_Sections_And_ViewState`；
  - `RestoreFactoryLayoutCommand_Resets_To_Catalog_Defaults`；
  - 协调器非 Idle 时上述命令均被拒绝。
- `WorkspaceRecentTests`：
  - `RecentWorkspaces_Caps_At_Ten_Deduplicates_And_Preserves_Order`
    （第 11 条淘汰最旧、重复项提前、顺序稳定）。
- `EntryBaselineReconciliationTests`：
  - 既有 `Verification_Is_A_Known_Test_Class_Or_Section_13_2_Item` 必须覆盖新命令的
    方法级 verification（不能只指到类名）；
  - 新增 `New_Entries_Have_Command_Location_And_Are_Not_Pending`
    （含“已有同名 `view:*` 时必须报错”的防滞留分支）；
  - 新增 `New_Entries_Are_Not_Stale_While_Source_Exists`
    （源码入口仍在时不得判 stale；退役后才允许转 stale/wontfix）；
  - 新增 `Command_Entries_Do_Not_Change_View_Catalog_Count`（22 个视图 id 统计不变）。
- 真实壳 offscreen：统一放
  `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceFileOffscreenTests.cs`，
  使用 `[Collection(WpfAppTestCollection.Name)]`。
  - **两类 helper 分开**：
    - 通用 `LeakedApplicationReset.RunWithTokenResources`：为不需要真实 `App` 生命周期的
      用例创建替身 `Application`，finally 清理；
    - `AppShutdownHarness`（新增）：为真实 `App.OnExit` 用例复用同一个真实 App 实例，
      通过可注入 host/shutdown seam 显式触发 `OnExit`，**不得在用例 finally 提前
      `Shutdown()` 掉 App**；事件日志断言
      `OnClosing final writes → Trace AutoSaver → Replay AutoSaver → host stop`；
  - **不要复用会改写浮动窗几何的 `ShowShell`**：主窗可用负坐标，但被测浮动窗
    必须用 `ShowActivated=false` + 负坐标 owner，且测试 Pump 不得改写其
    `Left/Top/Width/Height`；从 `LayoutFloatingWindowControl` 的公开 DIP 属性读取；
  - 打开/保存/另存为往返（从磁盘重新解析，比较名称、实例、split ratio、
    tab 顺序/active index、浮动几何）；
  - `Capture_Restore_Exact_Asymmetric_Geometry`：精确非对称 DIP（137.5/83.25/913.5/557.25），
    从已显示浮动承载控件的**公开 DIP 属性**逐项读取断言；禁止 `PointToScreen`/真实显示器 API；
  - `TwoFloatingWindows_MultiViewTabGroup_Preserved`：至少两个浮动窗口，其中一个
    包含多视图 Tab 组；断言组归属、顺序、active index、几何；
  - `SavedFloatingSkeleton_DetachCount_Zero`；
  - `Floating_Restore_Failure_Falls_Back_To_Default_Placement_And_Warns`
    （同时断言 `CurrentPath==null`、dirty=true、原文件字节不变）；
  - `Single_View_Close_Refloats_Unaffected_Floating_Windows`；
  - `Bulk_Teardown_Does_Not_Refloat_Or_Recreate_Floating_Windows`；
  - `Restore_Activates_ActiveViewInstance`（断言真实激活实例，区分主区/右区/浮动）；
  - `Drag_RealDockModel_MarksDirty`（真实修改 AvalonDock 模型，`Revision` 递增；
    无变化事件不递增）；
  - `Real_OnClosing_CleanExit_Runs_FinalWrites_And_AppExitAutoSaver`（真实 `AppShell.OnClosing`
    顺序 + `AppShutdownHarness` 触发 `App.OnExit` 的 AutoSaver 阶段；与协调器逻辑测试
    `Clean_Exit_Still_Runs_Final_Writes` 分开：前者断言真实壳事件顺序，后者断言状态机终态）；
  - `Real_OnClosing_NonIdle_Rejects_Before_Prompts`；
  - 未知视图占位、退出 dirty、状态栏保存失败提示各一条端到端用例。

### 8.2 反向验证方法

- 每条可追溯行至少做一次“先改坏 → 红 → 还原 → 绿”：
  - 只改一个生产文件，使用唯一锚点；同一表达式多处重复时，记录整体改写的理由；
  - 跑指定过滤确认红，保存失败输出；
  - `git checkout -- <production file>` 还原后确认 `git diff --stat` 只剩测试文件；
  - 同一过滤复跑为绿。
- 测试必须在**没有该修复**时变红；桩替换掉真实差异、fixture 恰好命中兜底分支
  都不算有效反向验证。
- 反向验证结果写入实施台账，不写进 spec 正文。

### 8.3 反向验证可追溯表

| # | 生产锚点 | 测试类.方法 | 注入故障 | 精确断言（正常预期；注入故障应使其失败） |
|---|---|---|---|---|
| 1 | `WorkspaceStore.Load` 版本检查 | `WorkspaceStoreTests.Load_NewerVersion_Rejected` | 删版本比较 | `Error==NewerVersion`，不读文档 |
| 2 | `WorkspaceFileStore.Save` 原子替换 | `WorkspaceStoreTests.Save_Partial_Write_Failure_Preserves_Original` | 写一半后抛 | 原文件字节不变、`Ok=false` |
| 3 | `WorkspaceSession.Save` 清 dirty | `WorkspaceDirtyExitTests.Save_Failure_Keeps_Dirty` | 失败仍清 dirty | `IsDirty==true`、`Revision` 不变 |
| 4 | `AvalonDockLayoutSnapshot.Capture` 浮动 | `WorkspaceFileOffscreenTests.Capture_Restore_Exact_Asymmetric_Geometry` | 不写 floating | 精确 DIP 值相等 |
| 5 | `AvalonDockWorkspaceHost.ApplyModel` 浮动 | 同上 | 忽略 floating | 恢复窗口几何相等 |
| 6 | `IWorkspaceScreenGeometry.ClampToWorkArea` | `WorkspaceFloatingGeometryTests.WorkArea_Clamp_And_MainFallback` | 不夹取/错误缩放因子 | 注入 1.0/1.25/1.5 后 DIP 逐项相等且在 WorkArea 内 |
| 7 | 导入步骤顺序 | `WorkspaceImportTests.Import_Step4_Failure_No_Marker` | 先写 marker | marker 不存在 |
| 8 | 导入目标写入 | `WorkspaceImportTests.Import_ExistingValidWorkspace_Wins` | 覆盖已有工作区 | 原文件字节不变 |
| 9 | 文档 raw/保留区合并 | `WorkspaceStoreTests.RoundTrip_Two_Saves_Preserves_Unknown_And_Reserved_Content` | 第二次保存丢 raw/保留区 | 未知字段仍在；保留区 JSON 深度结构相等且数组顺序不变 |
| 10 | workspace-only prune | `WorkspaceUnknownViewTests.Unknown_View_Exact_TreePath_And_TabIndex` | prune 未知 id | 占位在精确路径 |
| 11 | 入口基线登记 | `EntryBaselineReconciliationTests.Every_Source_Entry_Has_A_Mapped_Baseline_Entry` | 菜单命令不进基线 | 提取项有基线条目 |
| 12 | 基线 verification | `EntryBaselineReconciliationTests.Verification_Is_A_Known_Test_Class_Or_Section_13_2_Item` | 只写类名 | 被指向方法正文含命令 id |
| 13 | `WorkspaceSession.MarkDirty` | `WorkspaceDirtyExitTests.SaveDuringEdit_KeepsDirty` | 保存后无条件清 | `IsDirty==true` |
| 14 | 协调器 SaveAs 身份 | `WorkspaceCoordinatorTests.SaveAs_Failure_Leaves_CurrentPath_And_Mru_Unchanged` | 先提交身份 | `CurrentPath`/MRU 不变 |
| 15 | `LegacyLayoutMigration.TryGetRootRightPanelRatio` | `WorkspaceImportTests.Import_RootRatio_Wins_Over_LegacyWidth` + `Import_NonRootSplit_Not_Used` | 丢弃宽度/递归误选后代 | 根比例胜出；非根不参与；fallback 为具体值 |
| 16 | 导入旧文件保护 | `WorkspaceImportTests.Import_OldFiles_Bytes_Unchanged` | 导入时重写旧文件 | 字节/哈希不变 |
| 17 | 导入幂等 | `WorkspaceImportTests.Import_SecondStart_Idempotent` | 每次启动重导 | 第二次不导入 |
| 18 | 协调器 `SaveCore` Capture 转换 | `WorkspaceCoordinatorTests.SaveCore_CaptureFailure_Zero_Writes_KeepsDirtyRevisionAndPath` | 删除 `CaptureFailed` 转换 | `CaptureFailed`、零写盘、原文件字节不变、dirty/`Revision`/`CurrentPath` 不变 |
| 19 | `WorkspaceDocumentValidator` / `WorkspaceStore.Load` 未知节点分类 | `WorkspaceStoreTests.Load_Unknown_Dock_Node_Is_Unsupported` | 静默丢未知节点或归为其他错误 | `UnsupportedNode`、原文件字节不变（`BuildNode` 防御另测，不复用本行） |
| 20 | 协调器 Idle 门 | `WorkspaceCoordinatorTests.NonIdle_Rejects_New_Open_Save_SaveAs_Closing` | 删 Idle 检查 | 非 Idle 操作被拒 |
| 21 | 协调器 generation/token | `WorkspaceCoordinatorTests.Late_Prepare_Result_Discarded` | 删 generation/token | 晚到 Prepare 被丢弃 |
| 22 | 协调器 teardown | `WorkspaceCoordinatorTests.Teardown_SecondView_Failure_Enters_Untitled_Dirty_Clean` | 失败保留旧 `CurrentPath` | `CurrentPath==null`、dirty=true |
| 23 | 协调器 stop | `WorkspaceCoordinatorTests.StopFailure_Does_Not_Teardown` | 停止失败仍拆除 | 视图未被移除 |
| 24 | 布局事件 → dirty | `WorkspaceFileOffscreenTests.Drag_RealDockModel_MarksDirty` | 只留测试钩子 | 真实拖动后 `Revision` 递增 |
| 25 | `OpenWorkspaceCommand.Execute` | `WorkspaceCommandTests.OpenWorkspaceCommand_Uses_Selected_Path` | 清空 Execute 体 | 协调器收到路径 |
| 26 | 协调器终态回 Idle | `WorkspaceCoordinatorTests.Successful_Open_Then_Save_And_Close_Allowed` | 不回 Idle | Save/Closing 被允许 |
| 27 | 陈旧 tmp 清理 | `WorkspaceStoreTests.Save_Stale_Tmp_Cleanup_Warning` | 清理失败报整体失败 | `Ok=true` 且 `Warnings` 含清理异常 |
| 28 | 有界读取 | `WorkspaceStoreTests.Load_Bounded_Read_After_Growth_Is_TooLarge` | 回到 `ReadAllText` | `TooLarge`，不返回部分数据 |
| 29 | 协调器 `SaveCore` codec 转换 | `WorkspaceCoordinatorTests.SaveCore_CodecFailure_Zero_Writes_KeepsDirtyRevisionAndPath` | 删 codec 失败分支 | `CaptureFailed`、零写盘、原文件字节不变、dirty/`Revision`/`CurrentPath` 不变 |
| 30 | 协调器骨架失败 | `WorkspaceCoordinatorTests.Skeleton_Build_Failure_Enters_Untitled_Dirty_Idle` | 不回 Idle/不置 untitled | `CurrentPath==null`、dirty=true、State=Idle |
| 31 | `SaveCore` 终态 | `WorkspaceCoordinatorTests.Save_Then_Close_Allowed` | Saving 完成不回 Idle | 后续 Close 被允许 |
| 32 | `OnClosingCancel` | `WorkspaceCoordinatorTests.Closing_Cancel_Returns_Idle` | 取消不回 Idle | 后续 Save 被允许 |
| 33 | 活动 tmp 保护 | `WorkspaceStoreTests.Stale_Tmp_Cleanup_Does_Not_Delete_Active_Tmp` | 删除活动 tmp | 活动 tmp 字节不变、保存成功 |
| 34 | Closing 恰好一次 | `WorkspaceCoordinatorTests.Nested_Close_Before_Commit_Is_Rejected_Without_Prompts` + `Nested_Close_During_ClosingSave_Is_Rejected_Without_Prompts` + `Nested_Dispatcher_Close_After_Save_Still_Exits` | 提交前放行/保存子阶段走普通非 Idle 提示/提交后拦截 | 提交前与 Saving 子阶段均零提示且取消；提交后不重跑保存且退出 |
| 35 | 退出收尾顺序（分层） | `WorkspaceCoordinatorTests.Clean_Exit_Still_Runs_Final_Writes`（逻辑层）+ `WorkspaceFileOffscreenTests.Real_OnClosing_CleanExit_Runs_FinalWrites_And_AppExitAutoSaver`（真实壳） | 逻辑层跳过收尾/真实壳跳过 `App.OnExit` | 逻辑层：无三向、HIL/几何 spy；真实壳：`OnClosing final writes → Trace AutoSaver → Replay AutoSaver → host stop` 事件日志完整 |
| 36 | 浮动窗口失败回退 | `WorkspaceFileOffscreenTests.Floating_Restore_Failure_Falls_Back_To_Default_Placement_And_Warns` | 失败仍写骨架或保留旧身份 | `CurrentPath==null`、`IsDirty==true`、原文件字节不变、`Error!=Corrupt`、warning 为 `FloatingWindowRestoreFailed`、回退文档可保存且重载有效 |
| 37 | 保留区 SaveAs | `WorkspaceStoreTests.SaveAs_NonEmpty_ReservedResources_Returns_Warning` | 重写/清空保留区 | 保留区子树不变、warning、`Ok=true` |
| 38 | `ActiveViewInstanceId` | `WorkspaceDocumentTests.ActiveViewInstance_RoundTrips` + `Invalid_ActiveViewInstance_Falls_Back_With_Warning` + `WorkspaceFileOffscreenTests.Restore_Activates_ActiveViewInstance` | 不保存/不激活/非法值保留 | 往返一致；非法值 → null + warning；恢复后**真实激活的视图实例**等于保存值（区分主区/右区/浮动） |
| 39 | 冷恢复 hidden | `WorkspaceViewControllerTests.PersistedHidden_Recall_WithoutDuplicateAnchor` | 冷恢复置 Hidden | `NotCreated`，首次唤回无重复锚点 |
| 40 | `compactTables` 导入 | `WorkspaceImportTests.Import_CompactTables_Maps_To_LayoutPreferences` | 丢弃该字段 | `layoutPreferences.compactTables` 等于旧值 |
| 41 | 重置保留区 | `WorkspaceCoordinatorTests.Reset_Preserves_Reserved_Sections_And_ViewState` | 重置清空保留区 | 保留区子树与视图状态不变 |
| 42 | SaveAs 原文件保护 | `WorkspaceStoreTests.SaveAs_Failure_Preserves_Original_File` | 失败仍改原文件 | 原文件字节不变、内存文档不变 |
| 43 | fallback 视图 state/refs | `WorkspaceCoordinatorTests.Skeleton_Failure_Then_Save_Keeps_Original_View_State_And_Refs` | 失败后写占位/空 state | 失败/占位视图的 type/instance/state/未知字段等于原始；布局为 live 默认回退位置；重载可再次恢复 |
| 44 | fallback 编辑后 live layout | `WorkspaceCoordinatorTests.Skeleton_Failure_Edit_Then_Save_Uses_Live_Layout` | 编辑后仍写原始树 | 编辑项写 live layout，未编辑项仍原始 |
| 45 | fallback 编辑后 live state | `WorkspaceCoordinatorTests.PartialRestore_Edit_Then_Save_Uses_Live_State` | 仍写原始 state | 编辑项写 live state |
| 46 | 退出后无取消分支 | `WorkspaceCoordinatorTests.Exit_After_Workspace_Save_Has_No_Cancel_Branch` | 保存完成后仍留 cancel | 保存后零 prompt/零 cancel，事件日志直接进入收尾 |
| 47 | Closing attempt 获取/释放 | `WorkspaceCoordinatorTests.Closing_Acquired_Before_Prompts_And_Released_On_Cancel` + `Cancel_After_Nested_Close_Leaves_No_Dangling_Attempt` | 不获取 attempt / 取消不释放 / 嵌套取消后悬挂 | 非 Idle 时不弹其他提示；取消后 `State==Idle` 且可再次 Save/Close |
| 48 | 提示顺序 | `WorkspaceCoordinatorTests.Prompts_Order_Is_ExitRisks_Then_ScriptDraft_Then_WorkspaceSave` | workspace 三向提前 | 事件日志顺序为 ExitRisks → ScriptDraft → workspace |
| 49 | 单视图关闭 refloat | `WorkspaceFileOffscreenTests.Single_View_Close_Refloats_Unaffected_Floating_Windows` | 不 refloat 其余窗口 | 其余浮动实例仍在浮动；组归属/几何/active tab 保留 |
| 50 | 批量 teardown 不重建 | `WorkspaceFileOffscreenTests.Bulk_Teardown_Does_Not_Refloat_Or_Recreate_Floating_Windows` | teardown 循环内 refloat | refloat/浮动窗口创建次数为 0 |
| 51 | 无路径 Save→SaveAs | `WorkspaceCoordinatorTests.SaveWithoutPath_Delegates_To_SaveAs_And_Returns_Idle` + `SaveWithoutPath_SaveAsFailure_Returns_Idle_And_KeepsIdentity` | 不转 SaveAs / 失败不回 Idle | 成功进入 SaveAs 并回 Idle；失败保持身份并回 Idle |
| 52 | MRU 上限与顺序 | `WorkspaceRecentTests.RecentWorkspaces_Caps_At_Ten_Deduplicates_And_Preserves_Order` | 不截断/不去重 | 第 11 条淘汰最旧、重复项提前、顺序稳定 |
| 53 | 视图目录计数 | `EntryBaselineReconciliationTests.Command_Entries_Do_Not_Change_View_Catalog_Count` | 新命令改变视图 id 统计 | 仍为 22 个视图 id |
| 54 | `new` 状态防滞留 | `EntryBaselineReconciliationTests.New_Entries_Have_Command_Location_And_Are_Not_Pending` | 已有同名 `view:*` 仍标 `new` | 测试报错 |
| 55 | 部分恢复重复保存 | `WorkspaceCoordinatorTests.PartialRestore_Repeated_Save_Does_Not_Resurrect_Original` | 每次保存仍用原始 dockTree 底座 | 第二次保存后失败浮动窗口/原始停靠树不再出现 |
| 56 | 重置两命令区分/回滚 | `WorkspaceCoordinatorTests.ResetCurrentLayout_Applies_Saved_Document_Layout` + `RestoreFactoryLayout_Uses_Catalog_Defaults_And_Keeps_Reserved` + `Reset_Failure_Rolls_Back_Previous_Layout_And_Keeps_Identity` + `Reset_Rollback_Failure_Enters_Untitled_Dirty` | 两命令共用一套默认组合 / 失败不回滚 / 回滚失败仍保留身份 | current 用文档 dockTree，factory 用目录 `DefaultPlacement`；不 teardown/Dispose VM；失败回滚且身份不变；**回滚也失败才** untitled/dirty |
| 57 | 默认工作区损坏不覆盖 | `WorkspaceImportTests.DefaultWorkspace_Invalid_Is_Not_Overwritten_And_No_Import` | 损坏仍导入/覆盖 | 原字节不变、无导入、未命名空工作区 + 一次 warning |
| 58 | 导入 instanceTypes/visibleMainTabs 合并 | `Import_InstanceTypes_Missing_Mapping_Drops_Node_With_Warning` + `Import_Extra_InstanceTypes_Become_Hidden` + `Import_VisibleMainTabs_Mixed_Valid_Unknown_Applies_Valid` | 缺映射猜 type / 未知 key 整体回退 | 缺映射移除节点 + warning；多余映射 hidden；有效可见项仍应用 |
| 59 | `new` 不被误判 stale | `EntryBaselineReconciliationTests.New_Entries_Are_Not_Stale_While_Source_Exists` | 源码入口仍在仍判 stale | 不判 stale；退役后才可转 stale/wontfix |
| 60 | 激活失败不阻塞提交 | `WorkspaceCoordinatorTests.Activate_Failure_Falls_Back_Without_Blocking_Commit` | 激活失败进入部分恢复 | 只 warning/候选回退；`CurrentPath` 正常提交 |
| 61 | 旧布局恢复禁用 | `WorkspaceImportTests.WorkspaceStartup_Does_Not_Restore_Legacy_Layout_When_No_Import` | 仍执行 `LayoutStateStore.RestoreLayout` | 未命名空工作区不被旧布局填充；旧文件字节不变 |
| 62 | 收尾异常仍退出 | `WorkspaceCoordinatorTests.FinalWrite_Failure_Still_Exits_Without_Repeating_FinalWrites` | 收尾异常取消退出 / 重跑收尾 | 捕获记录后继续退出；收尾 spy 只调用一次 |
| 63 | 编辑容器未知字段 | `WorkspaceDocumentTests.Edited_Dock_Node_Drops_Unknown_Fields_With_Warning` | 丢弃不告警 / 未编辑节点也丢 | 编辑节点 warning；未编辑节点未知字段保留 |

> 计数口径：本表共 **63** 个条目。完整 §8 草案中的资源/绑定/证据/Viewport/AutoSaver
> 行已移入 9b，不在此表重复计数。
> 新代码的“生产锚点”写到 `文件.方法` 即可；已有代码写 `file:line`。
> 实施计划必须把此表落成实际测试方法，不能只保留本 spec 的命名。

## 9. 验收、缺口与实施顺序

### 9.1 本 spec 认领的 §13.2 项

- #7：保存并重启恢复布局（实例存在与布局位置；缺失资源恢复选择在 9b）；
- #11 前半句：浮动窗口被拖出屏幕/次屏断开后可唤回可视区域（浮动几何持久化；
  真实 DPI/断屏按 UIA 或人工验收）；
- #12 前半句：磁盘满时保存保留原文件与 dirty（9a 的保存失败路径）。

### 9.2 已知缺口（必须在实施台账可见）

- 9a **不恢复资源、会话绑定、证据、时间光标、联动组、Viewports**；保留区只透传。
  资源/绑定语义与 UX 归 9b，Viewports 归 9c，其余四项另立 spec。
  打开一个带非空保留区的文档时，9a 只恢复布局。
- 9a 不实现启动 AutoSaver 门闩（归 9c）；打开工作区时旧的 Trace/Replay 启动恢复
  仍按现状运行。
- 9a 的 `SaveAs` 不重写 `resources[].path`；非空时只 warning。路径重写归 9b。
- AI 会话/Handoff 证据不持久化到 workspace；AI 证据链接恢复未认领。
- 实时 Trace/Signal 没有可重放输入；证据/时间光标/联动组的持久化语义延后
  （另立 spec），本批不承诺 unresolved 或重绑定。
- AvalonDock 5.1.0 的多浮动窗 z-order/停靠组结构不保证逐字节一致；
  只保证窗口组、实例与几何恢复。
- 应用主窗口几何继续由 `window-state.json` 拥有，不并入工作区文件；
  `LayoutStateStore` 在工作区特性启用后整体停用（不依赖是否发生导入）；
  `WindowStateStore` 仅继续写入 AppShell，
  并过滤 MultiFrame/BenchPanel 已迁移键；两个旧文件均不删除。
- 导入操作前后旧文件字节不变；“只读”指导入后不再写 MultiFrame/BenchPanel 布局键，
  不表示 `window-state.json` 永久不可写（AppShell 几何仍会合法更新）。
- 跨 schemaVersion 不做无损承诺；同 schemaVersion 内未知字段/未知视图/保留区保留。
- 真实 DPI 改变、显示器断开、鼠标拖放列入 UIA 或人工验收，不冒充自动通过。
- `AppShell.OnClosing` 必须是最后一个取消决策点；新增 Closing 订阅者若不遵守，
  会出现提交后取消的悬挂状态，列入实施台账检查项。

### 9.3 实施顺序（供 plan 使用）

1. `WorkspaceDocument` + schema 校验 + `WorkspaceStore`（扩展 `WorkspaceFileStore` 的类型化错误）。
2. 浮动窗口组捕获/恢复 + DIP/WorkArea 夹取 + `ApplyModel` 骨架一次性构建。
3. 旧布局导入 + 默认路径/仲裁/标记/旧文件保护 + 右栏宽度映射 + `layoutPreferences`。
4. revision dirty/保存失败/三向退出/Closing 恰好一次。
5. 工作区切换协调器（单操作状态机 + generation/token）。
6. 工作区 UI 命令 + 入口基线（总数/verification/sourceEvidence）。
7. 未知视图占位 + workspace-only 控制器路径 + 未知字段/保留区跨周期保留。

每步单独可测试；9a 完成时不得把 9b 的项目计入“已通过”。
