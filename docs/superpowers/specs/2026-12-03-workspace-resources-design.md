# 第 9 批子 spec 9b：资源恢复、源身份与恢复事务（总 spec §8）

- 日期：2026-12-03（2026-12-04 拆分修订；2026-12-05 实施）
- 状态：**已实施（2026-12-05，最终 HEAD `482cd867`）**。由 9b D1 收敛并吸收
  2026-12-04 两路独立评审；实施经逐任务评审、整分支终审与两轮纠正修复。
  验收缺口与延后项见 `.superpowers/sdd/2026-12-04-workspace-resources/acceptance.md`：
  UDS/Signal/DBC 的生产 producer 归后续 spec；`sharedEvidence`/`timeCursor`/
  `linkGroups`/`followOptions` 按 §1.2 延后。
- 上级：`2026-11-29-canoe-workspace-design.md` §8.1–§8.3、§8.3a、§13.2#7
- 前置：9a（`2026-12-03-workspace-file-design.md`）已完成，最终 HEAD `a6445a12`；
  9a 已冻结工作区文档、Store、布局/浮动、旧布局导入、dirty/退出、UI、未知视图。
- 拆分：**9b（本文）** = 资源引用/指纹、稳定源身份与会话绑定、locator、
  staging/恢复计划/overlay、恢复 UX、SaveAs 路径重写、Trace bundle 内部引用迁移。
  **9c** = TraceViewer Viewports、启动 AutoSaver 门闩
  （`2026-12-03-workspace-viewports-startup-design.md`）。
- 共同延后：`sharedEvidence`、`timeCursor`、`linkGroups[]`、`followOptions`
  在 9b/9c 中均保持 9a 的不透明透传。原因见 §1.2：现有共享证据生产者全是实时源，
  重启后必然 unresolved；没有文件驱动证据发布器与定位器，现在实现只会得到
  没有成功主体的机制。
- 验收边界：9b 通过只覆盖资源/绑定/恢复事务；9b+9c 也不等于 §8 完整。
  `sharedEvidence`/`timeCursor`/`linkGroups`/`followOptions` 的语义另立 spec，
  解冻条件见 §1.2。

## 1. 范围与非目标

### 1.1 范围

- 资源引用与内容指纹（DBC/ODX/A2L/ASC/BLF/MF4/`.tmtrace`/参数集/Bench 卡片）。
- workspace 稳定源身份 `persistedSourceId`、会话绑定、恢复时 locator 匹配。
- 两阶段恢复（`Inspect → PlanRestore → 用户决策 → ApplyDecisions`）与 staging 加载。
- 资源状态（`Ok/Missing/Changed/Unresolved/Unsupported`）、恢复计划、依赖图影响面。
- 恢复 overlay（部分恢复的保存投影）与用户决策 UX（重新定位/使用新文件/跳过/作为新源）。
- `SaveAs` 的资源相对路径重写。
- Trace bundle 内部引用（master/watch/group）按 `bundleSourceId → runtimeSourceId`
  映射迁移。

**实现边界（2026-12-05，HEAD `482cd867`）**：上述资源类型全部进入文档模型、校验与
保存投影；但生产捕获与恢复闭环只覆盖 **TraceViewer/Replay**（`.tmtrace` bundle 与
raw `.asc/.blf`）。UDS 离线、Signal、DBC/ODX/A2L/参数集/Bench 卡片没有生产 producer，
重启后按 `Unresolved` 处理，归后续 spec；不得把 9b 的合成 host 测试当作这些类型的
生产覆盖。

### 1.2 非目标 / 未认领

- **`sharedEvidence`、`timeCursor`、`linkGroups`、`followOptions` 全部延后。**
  9b 只按 9a 规则透传；9c 也不实现。理由（已回源码核实）：
  - 现有共享证据生产者 `TraceSelectionPublisher`、`SignalSelectionPublisher`、
    `UdsSelectionPublisher` 都绑定实时会话 id（`EvidenceSourceIdProvider` 每次
    生成新 GUID）；重启后没有可重放输入，必然 unresolved。
  - `UdsLogAnalysisViewModel` 只构造 AI Handoff 锚点，不调用
    `WorkspaceContext.Publish*Evidence`；`TraceViewerViewModel` 没有共享证据发布器。
  - 也没有文件驱动证据的定位器：`EvidenceLocator` 的 Uds 分支定位到实时 Trace，
    TraceViewer 不是定位目标。
  - 因此现在实现 `sharedEvidence` 持久化只有 unresolved 一条路径，没有成功主体。
    解冻条件：先有文件驱动证据的发布器 + 定位器（UDS 离线或 TraceViewer 二选一），
    再另立 spec 定义序列化与重绑定。
- AI 会话/Handoff 证据不持久化到 workspace；`HandoffEvidence.SourceId`/
  `Anchor.SourceId` 的迁移未认领。
- 不实现跨进程工作区共享/锁文件。
- 不改变 `.tmtrace`、DBC/ODX/A2L/ASC/BLF/MF4 的既有格式与加载语义。
- 不复制资源内容到 workspace 文件；只存引用 + 指纹。
- 不在本 spec 重复定义 9a 的布局、浮动、导入、dirty、退出、UI 规则。

## 2. 与 9a 的接口（按已实现代码核对）

- **同一 schemaVersion = 1**：9b 为保留区赋予语义、补校验，不改变已知字段形状；
  若必须改变保留区形状，升 `schemaVersion` 并另立迁移。
- 保留区现状（`WorkspaceDocument.cs:26-31`）：`Resources`/`SessionBindings` 是
  `JsonArray`，`SharedEvidence`/`TimeCursor` 是 `JsonNode?`，`LinkGroups` 是
  `JsonArray`，`FollowOptions` 是 `JsonObject`。写回与合并均 `DeepClone`
  （`WorkspaceDocumentJson.cs:101-108`、`WorkspaceDocumentMerger.cs:121-126`）。
  9a 的解析会把缺失键归一化为空数组/空对象，且保存恒写六个键；9b 保留该行为，
  “透传”只针对已有内容。
- 9b 必须在 9a 的文档模型上增加**类型化视图**，但底层仍保留原始 `JsonNode`：
  - 未知资源字段、未知 `kind`、未来字段原文继续透传；
  - 保存时以原始节点的深拷贝为底，覆盖已知字段（与 9a §6.3 同规则）。
- 9a 的 `WorkspaceStore.SaveAs` 不重写 `resources[].path`；当 `Resources.Count > 0`
  时返回 warning `ReservedResourcesNotRebased`（`WorkspaceStore.cs:124-137`，
  `oldPath` 参数当前未使用）。9b 必须实现路径重写（相对优先，跨盘/UNC →
  `pathKind: "absolute"`），并移除该 warning；9a 中断言该 warning 的测试必须同步改为
  断言重写结果。
- 9a 的协调器状态枚举是 `WorkspaceOperation { Idle, Preparing, TearingDown, Restoring,
  Saving, Closing }`（`WorkspaceCoordinator.cs:13-14`）。9b 增加
  `AwaitingResourceChoices`，插入点在风险评估（`TryConfirmSwitch`）之后、
  `TearingDown` 之前；9a 的 Idle 门、generation/token、Closing 恰好一次语义不变。
- **`MarkLayoutDirty` 必须忽略 `AwaitingResourceChoices`**：现状只忽略
  `Preparing/TearingDown/Restoring`（`WorkspaceCoordinator.cs:1425-1434`）；
  等待用户选择资源期间布局事件不得推进 `Revision` 或置 dirty。
  既有非 Idle 忙测（`WorkspaceCoordinatorTests.cs:1415-1435`）必须把新状态纳入
  New/Open/Save/SaveAs/Closing 五组参数。
- 9a 的 Preparing 只做“读文档 + 校验”（`OpenAsync` `:565-599`），布局构建在
  Restoring（`:626+`）。9b 的 staging 扩展 Preparing，**不得**把布局构建提前。
- 9a 的部分恢复保存投影已存在：`_partialRestore`、`_currentDocument`、失败视图 pin
  （`PinUnprocessedViews` `:1221-1237`、`BuildViewEntries` `:1527-1569`）。9b 的
  overlay 是这套机制的**细化**，不得再引入一套平行投影：
  - 9a 的原始底座 = `_currentDocument`；
  - 9b 增加 overlay 项 `resource:<id>`、`binding:<domain>:<src>`；
  - 视图 state/未知字段继续走 9a 的 pin 机制，不重复造 `view:<instance>` 项。
- 9c 只使用 9b 的绑定映射做 Viewports 的 source-id 重写；不消费
  `sharedEvidence` 等四项，详见 9c spec。

## 3. 文档扩展语义（保留区）

### 3.1 `resources[]`

- `id`：文件内唯一；缺失/重复 → `Corrupt`。
- `kind`：默认枚举 `dbc|odx|a2l|asc|blf|mf4|tmtrace|parameterSet|benchCards`；
  未知 `kind` 允许加载，状态 `Unsupported`，整条 `raw` 保留，不参与自动匹配。
- `path`：默认相对 workspace 文件目录；`pathKind` 为 `relative|absolute`；
  `absolute` 必须通过 `Path.IsPathFullyQualified`。
- `fingerprint`：`sha256:<64 hex>`；对实际打开内容计算；读取失败不写空指纹。
  - **缺失/为 null**：已知 `kind` 若要求指纹 → 状态 `Unresolved`，不拒绝整文件；
  - **非 null 但格式非法**：`Corrupt`（结构错误）。
  - 保存时哈希失败 → 保存失败（`WorkspaceSaveError.CaptureFailed`），不得写空指纹。
- `role`：`primary|secondary`，只表达文件用途；**主源关系以 `sessionBindings` 为准**。
- `ownerViews`：使用该资源的实例 id，必须指向存在的 `views[]` 条目。
- 未知字段保留在条目 `raw`。

### 3.2 `sessionBindings[]`

- 每个**源**一行：
  `resourceId`、`viewInstance`、`sourceDomain`、`persistedSourceId`、`bundleSourceId`、
  `sourceFingerprint`、`sourceIndexHint`、`signalKey`、`displayName`、`role`。
- `resourceId`：`TraceLive` / `Signal` / `Unknown` 允许 `null`
  （实时源没有可重放资源；Signal 是否文件驱动由 fingerprint 决定；Unknown 为向前兼容）；
  `TraceViewer` / `Replay` / `UdsOffline` 必须非空且指向存在的 `resources[]`，否则 `Corrupt`。
  校验器必须按域分支，不能把“可空”当全局规则。
- `persistedSourceId`：workspace 分配的稳定 UUID，格式 `src:<uuid-D-lowercase>`：
  `Guid.TryParseExact(value[4..], "D", out var g)` 且 `g.ToString("D") == value[4..]`；
  否则 `Corrupt`。
- `sourceFingerprint`：null 或 `sha256:<64 hex>`；**非 null 但格式非法 → `Corrupt`**；
  已知域要求指纹而缺失 → `Unresolved`。
- `sourceIndexHint`：非负整数或 null，仅提示，不单独决定匹配。
- `displayName`：可改、可重复，**不得作为身份或唯一消歧依据**。
- `(sourceDomain, persistedSourceId)` 在 `sessionBindings` 内必须唯一：
  同域同 ID 重复 → `Corrupt`；**不同域相同字符串合法且独立**，各自维护 unresolved，
  不得互相影响。测试必须显式断言异域对照能成功加载且相互隔离。
- `sourceDomain` 枚举：`TraceLive | TraceViewer | Replay | UdsOffline | Signal | Unknown`；
  未知域保留原文，标 unresolved；不得因未知域拒绝整份文档。

### 3.3 其余保留区（共同延后）

`sharedEvidence`、`timeCursor`、`linkGroups`、`followOptions` 在 9b 与 9c 中均保持
9a 的不透明透传：不解释、不生成、不校验域语义。`UseAsNew` 若检测到
`sharedEvidence` 非空，保留原文并写 warning `SharedEvidenceNotMigrated`（见 §5.2）。

## 4. 源身份与 locator

### 4.1 稳定身份的所有权

- `persistedSourceId` 由 **`WorkspaceSession` 分配并拥有**，不是 bundle/运行时源 id：
  - 首次把某个源绑定到 workspace 时生成（`src:<uuid>`），之后**永不重新生成**；
  - 连续 Save/SaveAs/会话重载后保持不变；
  - 运行时源 id、bundle 内部 id、DisplayName、内容指纹都只是 locator，不得写回身份；
  - 同一文档内按 `(domain, persistedSourceId)` 唯一；跨文档不要求一致。
- `TraceSessionService`、`ReplayViewModel`、UDS、Signal 侧**不得**各自生成持久化 id；
  它们只返回运行时 id，由 `WorkspaceSession` 建立映射。
- 现状核实：代码中不存在 `persistedSourceId`/`src:<uuid>` 实现；
  `TraceSessionRegistry` 与 `EvidenceSourceIdProvider` 只生成运行时不持久化 id。
  9b 是唯一引入点。

### 4.2 locator 匹配顺序（所有域一致）

1. `bundleSourceId` 非空：
   - `S` = 匹配该 ID 的候选集合；`C` = `S` 中 `sourceFingerprint` 为空或一致的候选；
   - `|C| == 1` → 选它；
   - `|C| > 1` → 用户选择；
   - `|C| == 0` 且 `|S| > 0` → 用户选择/unresolved（**ID 冲突，不 fallback**）；
2. `bundleSourceId` 未命中/为空：`F` = 匹配非空 `sourceFingerprint` 的候选集合；
   - `|F| == 1` → 选它；`|F| > 1` → 用户选择；
3. 无 ID/fingerprint 命中：`sourceIndexHint` 有效且该 index 的 `sourceFingerprint`
   匹配 → 选它；
4. 否则 unresolved / 用户选择。

不得仅按 index 或 DisplayName 自动接线。

### 4.3 域差异

- Trace/Replay：`bundleSourceId` + fingerprint + indexHint。
- TraceLive：没有可重放输入 → 重启后 unresolved，不得假装恢复历史行。
- UDS offline：fingerprint 是**原始 ASC/BLF 字节哈希**（不是含随机 `ReportId` 的序列化报告）；
  `UdsLogAnalysisViewModel` 当前用 `Path.GetFileName(path)` 作为 SourceId
  （`UdsLogAnalysisViewModel.cs:895-898`），不得把文件名当稳定身份。
- Signal（文件驱动）：输入文件指纹 + `signalKey`；实时流 → unresolved。
- 未知域：保留原文，标 unresolved。
- **生产覆盖（9b 实现边界）**：只有 TraceViewer/Replay 有生产捕获与 staged 恢复
  入口；UDS offline/Signal 目前只有定位与文档规则，没有 producer，重启后 unresolved。
- **raw 源**：TraceViewer/Replay 的资源 `kind` 为 `asc`/`blf` 时直接加载原始文件
  （Trace 支持多源，Replay 取第一源）；`tmtrace` 走 bundle 路径。两条路径都必须
  保留 `persistedSourceId`，不得因资源 kind 改变身份。

### 4.4 Replay locator 矩阵（测试必须表驱动）

| 保存 locator | 检查到的候选 | 期望 |
|---|---|---|
| bundleSourceId=A, fp=null | A 唯一 | A |
| bundleSourceId=X, fp=FP1 | FP1 唯一 | FP1 对应源 |
| bundleSourceId=X, fp=FP1 | X 存在但 fp=FP2 | choice/unresolved（ID 冲突，不 fallback） |
| bundleSourceId=A, fp=FP1 | A/B 都是 FP1 | A（step 1 唯一 ID 胜出） |
| bundleSourceId=A, fp=FP1 | A 存在但 fp=FP2；B 是 FP1 | choice/unresolved（**不得选 B**） |
| bundleSourceId=null, fp=FP1 | A/B 都是 FP1 | choice |
| indexHint=1, fp=FP1 | index1 的 fp=FP1 | index1 |
| indexHint=1, fp=FP1 | index1 的 fp=FP2 | 不匹配 |

## 5. 恢复计划、决策与依赖图

### 5.1 资源状态

```csharp
public enum WorkspaceResourceState { Ok, Missing, Changed, Unresolved, Unsupported }
```

- `Missing`：路径不可读/文件不存在；无空指纹。
- `Changed`：可读但内容哈希与保存值不同。
- `Unresolved`：指纹**缺失**（已知 kind 要求指纹时）、locator 无候选、实时源无输入；
  **不拒绝整个工作区**。
- `Unsupported`：未知 `kind`；保留原文，不参与自动匹配。
- 指纹非 null 但格式非法 → `Corrupt`，不归入 `Unresolved`（与 §3 一致）。
- 缺失/替换时只能标记影响面并让用户选择；**不静默替换、不自动换主源**。

### 5.2 两阶段 API 与决策

1. `InspectBundle(path)`：只读检查元数据、内部源、路径/指纹，**不卸载当前源**；
2. `PlanRestore(inspection)`：不接收用户决策，返回资源状态/影响面/可选项；
3. 用户决策：`Relocate` / `UseNew` / `Skip` / `UseAsNew`；
4. `ApplyDecisions(plan, decisions)`：按决策加载/重定位，返回源映射。

顺序固定；前两步只读，决策前不得卸载、重定位或应用任何 bundle。
Replay 的 bundle 恢复同样走这条 staged 恢复路径，不能只处理 Trace；
启动期旧会话 AutoSaver 的抑制门闩归 9c，不在本阶段。

- `UseNew`/`Relocate`：稳定 `persistedSourceId` 不变，只更新 locator（path/fingerprint）。
  实现补充：在 teardown 前把新路径/指纹写回工作文档的对应资源与 binding locator；
  binding 身份字段与未知字段不变，失败不得留下半更新。
- `UseAsNew`：创建新 binding（新 `persistedSourceId`），走
  `WorkspaceReferenceMigrationPlan`（all-or-nothing）：
  - 列出所有受影响的 `sessionBindings`；任一更新失败/取消 → 所有 binding 引用、
    `Revision`、`IsDirty` 不变，不允许半迁移；
  - 成功时：binding 全部切换后 `Revision++`、`IsDirty = true`，恰好一次；
  - 实现补充：迁移后的 binding 清空 `bundleSourceId`/`sourceFingerprint`
    （保留 resource/view/role/未知字段），使保存投影按“同域同视图唯一源”复用新身份，
    避免产生第二条陈旧 binding；
  - `sharedEvidence` 非空时保留原文并写 warning `SharedEvidenceNotMigrated`；
    这是显式已知缺口，不得声称证据已迁移。
- `Skip`/未匹配：保留原引用并 unresolved。
- 普通 workspace Save/SaveAs 不得修改任何被引用的资源文件。

### 5.3 依赖图

- 资源 → 绑定 → 视图的依赖图必须在 `PlanRestore` 中构造；
  影响面按“哪些视图会失效”展示。
- `sharedEvidence`/`timeCursor`/`linkGroups` 的依赖边共同延后，9b 不预造空节点。
- 依赖图只用于展示与决策，不作为自动修复依据。

### 5.4 staging 与提交原子性

**提交阶段不得再做任何加载。** 完整流程必须按 9a §5.2 的阶段顺序插入：

1. **Prepare / staging**（9a 阶段 1；当前会话仍存活）：
   - 在**独立 staging registry/service**（非 singleton）中加载所需 bundle/资源；
   - detached watch/group/master 集合；抑制 `SourcesChanged` 等 live 事件；
   - 解析完整 `bundleSourceId → runtimeSourceId` 映射，在侧边构造新的
     master/watch/group 集合；
   - 当前会话不卸载、live 集合/master/DBC/evidence 不变；
   - locator 多候选不视为 staging 失败，进入 `AwaitingResourceChoices`。
2. **Risk confirm**（9a 阶段 2）：取消 → 丢弃 staging，当前会话/布局不变，不 teardown。
3. **AwaitingResourceChoices**（9b 新增）：缺失/替换/跳过；任何取消 → 丢弃 staging，
   当前会话不变，不 teardown。该状态不得置 dirty（见 §2）。
4. **Teardown**（9a 阶段 3）：停止任务、关闭视图；一旦开始即为 untitled/dirty。
5. **Build skeleton**（9a 阶段 4）：一次性构建空骨架。
6. **Commit sources（UI 线程、纯赋值）**：
   - 一次性 swap/commit 已构造好的集合与映射；**不得调用会加载/卸载源的 API**；
   - 提交失败（不变量校验/引用重写异常）→ 丢弃 staging、dispose 新对象，
     进入 untitled/dirty 部分恢复；不得留下半提交集合；
   - 提交成功后旧源统一 Dispose，顺序确定、可重入安全。
7. **Restore / post-commit（仅 UI 状态，9a 阶段 5）**：
   - 应用视图状态、overlay 合并；
   - 这里的失败只进入部分恢复（overlay 保留），不再触发源加载。
8. **Activate & commit identity**（9a 阶段 6）。

- **禁止 post-commit 源加载**：若实现仍触发源加载，判定为缺陷而不是可接受路径。
- 测试 `Commit_Stage_Performs_Zero_Load_Calls` 必须：
  - staging 的 sources/master/watch/group/DBC 非空，且与 live 可区分；
  - spy 覆盖**所有生产加载入口**：`TraceSessionService.OpenSessionAsync`、
    `TraceSessionRegistry.LoadAsync/UnloadAsync`、Replay `OpenSessionAsync`、
    UDS/Signal 文件加载；staging 阶段先记录到非零加载，证明 spy 有效；
  - commit 前清零计数，commit 与 post-commit 后计数仍为零；
  - 断言新集合与映射已完整生效，排除“什么都没提交”的空转。
- `TraceSessionService` 必须新增 staging API；**不得复用**会先卸载全部源的
  `OpenSessionAsync`（现状 `TraceSessionService.cs:147-180` 先卸载再逐个加载）。
- 测试：
  - `StagingLoadFailure_LeavesCurrentSessionUnchanged`：在**至少一个 staging 源已成功
    加载后**注入失败；逐项比较当前会话的源引用/顺序、master、watch/group、DBC、
    evidence、`CurrentPath`、当前文档、`Revision`、dirty、布局；断言 staging 新对象
    已释放；
  - `Staging_Preserves_Live_Sources_Collections_Master_Dbc_Evidence`：staging 与 live
    使用可区分的非空值；成功 staging 期间逐项断言 live 不变（引用与顺序，不只看 Count）；
  - `Commit_Stage_Performs_Zero_Load_Calls`；
  - `Commit_Swap_Failure_Leaves_No_Half_State`：故障必须在**部分集合/映射已 swap 后**
    注入；以 teardown 后、commit 前快照为基准，断言确定的 untitled/dirty 终态、
    `Revision` 无额外推进、无新旧集合/映射混合、staging 新对象均 Dispose、
    旧源未提前执行“提交成功后”的统一 Dispose、原 workspace 文件字节不变；
  - `Commit_Post_Swap_State_Failure_Enters_PartialRestore`：断言新源及新集合完整保留、
    旧源恰好释放一次、untitled/dirty、overlay 保留原始未恢复项、post-commit
    无新增 load/unload、原文件不变；
  - `Staging_Registry_Is_Not_Singleton`：两个并发 staging 持有不同非空集合/映射，
    互不收事件、互不清空。

## 6. 恢复 overlay 与部分恢复

- overlay 项 key 固定：
  - `resource:<id>`
  - `binding:<domain>:<src>`
- **停靠布局不参与 overlay**：按 9a §5.2，部分恢复后的 `dockTree`/`floatingWindows`
  永远使用完整 live capture；失败视图在 live 布局中的默认回退位置就是保存位置。
- **视图 state/未知字段不新增 overlay 项**：沿用 9a 的 `_currentDocument` 底座 +
  失败视图 pin（`PinUnprocessedViews`）。9b 只在同一底座上覆盖资源/绑定两项。
- 每项记录 `Origin = Original | Live`：
  - `Original`：未恢复/跳过项，保存时写原始资源引用/绑定；
  - `Live`：已恢复或用户编辑项，保存时写 live 引用；
  - **live 只对本次操作中实际恢复/编辑过的项生效**，不得把未恢复项的默认值写成 live。
- **restore-aware 语义（实现补充）**：overlay 只为“未恢复/失败/跳过”的项回填
  Original；已恢复项由 live 投影表示。用户恢复后删除的源不会在下一次保存复活；
  部分恢复的失败项仍保留 Original，可再次尝试恢复。
- **SaveAs 路径重写对 Original 与 Live 一视同仁**：重写只改变相对基准，必须保持
  同一规范化目标文件；绝对路径不变。未知 `kind` 仅在有可信 `path/pathKind` 时重写，
  否则原文保留并写 warning `UnknownResourcePathNotRebased`。
- 成功保存后，保存的文档替换 overlay 底座；`Live` 项转为 `Original`，
  下一轮恢复以新文档为准。
- 测试（必须真实 Save 后经生产 `WorkspaceStore.Load` 二次加载，不能只查内存）：
  - `PartialRestore_Save_Keeps_OriginalRefs`：未恢复资源/绑定的原始引用深度相等；
  - `PartialRestore_Edit_Then_Save_Uses_Live_State`：编辑项等于新 live 值；
    与 9a 同名视图-state 测试区分归属，必须新增 resource/binding 断言；
  - `PartialRestore_Reopen_Can_Retry`：原始项再次恢复仍能成功；
  - `SaveAs_Rewrites_Original_And_Live_To_Same_Target`：原文件保存前字节不变；
  - 所有用例使用非默认、互异的 original/live 值。

## 7. Trace bundle 内部引用迁移

- 用 `bundleSourceId → runtimeSourceId` 映射更新 `MasterSourceId`、
  `WatchedSignals[].SourceId`、`SignalGroups[].SignalKeys`，以及图表 series
  `EffectiveKey` 中嵌入的运行时 source id。
- 键格式按真实代码固定：
  - `WatchedSignalRow.SignalKey = {idHex}.{signalName}[.{sourceId}]`；
  - series key = `[SourceId.][MessageName|]SignalKey`（`TraceChartSeries.BuildEffectiveKey`）；
  - 覆盖无 message-name 前缀的兼容形式。
- `.tmtrace` 的 workspace 指纹哈希 **bundle 文件本身**（SHA-256）；
  bundle 内部源的指纹/重定位仍由 `TraceSessionLibrary` 管理；
  打开指定工作区时禁止未经用户确认的 bundle 内部自动换源。
- `Trace_Bundle_Watch_And_Group_Refs_Migrated` 必须列入正式测试清单（§8.2），
  走真实 `TraceSessionService` + VM + bundle，断言 master、**非主源 watch row**、
  group key、series key、未涉及源；每个被断言集合必须非空（fixture 基数断言），
  重复/缺失失败，不回退 DisplayName。

## 8. 测试要求（9b）

> **实现状态（2026-12-05，HEAD `482cd867`）**：§8 的测试清单已按实施结果重新映射，
> 以 `.superpowers/sdd/2026-12-04-workspace-resources/acceptance.md` 为准。
> 标注“合成 host”的用例只验证文档/协调器语义，不代表生产 producer 已存在；
> 标注“延后”的项归后续 spec。**9b 通过不等于 §8 完整。**

### 8.1 资源计划

- `WorkspaceResourcePlanTests`：
  - 缺失/替换/未知 kind 状态；同路径内容变化 → `Changed`；
  - 指纹缺失 → `Unresolved`；指纹非 null 但畸形 → `Corrupt`（逐类覆盖）；
  - 依赖图影响面（资源→绑定→视图）；不自动换主源；跳过影响；
  - `Relocate`/`UseNew`/`Skip` 决策；
  - 读取失败 → `Missing` 且无空指纹；成功时 SHA-256 准确；
  - `InspectBundle 不卸载现有源`、`ApplyDecisions 前不重定位`：预置非空 live 会话，
    在真实 registry/service 的 load/unload/relocate 入口设 spy；决策前逐项为零，
    原资源路径、指纹、binding 不变；
  - `Missing_Resource_No_AutoPrimarySwitch`：断言完整主源 binding，而非只返回状态枚举；
  - `AtomicMigration_Failure_Leaves_All_References_Unchanged`：在至少一个 binding
    已更新后，再在后续 binding 更新阶段注入异常/取消；事先深拷贝所有 binding、
    `Revision`、dirty、原文件字节，失败后逐项相等；成功面断言新 binding 同时指向新源、
    未涉及项不变、`Revision++`/dirty 恰好一次。

### 8.2 会话绑定、staging 与 bundle 引用

- `WorkspaceSessionBindingTests`：
  - 稳定 `src:<uuid>` → runtime source id 映射（不一定是 GUID）；
  - `Consecutive_Saves_Keep_Trace_Stable_Id` / `_Replay_` / `_Uds_` / `_Signal_`：
    每个域先断言 binding 非空，记录原始 persisted id，Save、SaveAs、真实重载后
    仍等于原值；runtime id 与 persisted id 不混用。
    **实现映射**：Trace/Replay 走生产投影；UDS/Signal 使用合成 host，生产 producer
    延后（见 §1.1 实现边界），不得把该用例声称为 UDS/Signal 的生产覆盖；
  - Replay locator 矩阵（§4.4 全部行，含 ID/fingerprint 冲突行）；
  - `Trace_SourceId_Map_Roundtrips`：precondition binding 非空；
  - `Trace_Bundle_Watch_And_Group_Refs_Migrated`（见 §7，正式列入）。
    **实现映射**：由 `WorkspaceStagingTests` 的真实 `TraceSessionService` + 真实
    bundle 覆盖 master、非主源 watch row、group key、未涉及源与 source-id 映射往返；
  - `SameName_Uds_Files_Get_Distinct_Ids`：不同文件各自分配不同 `src:<uuid>`；
  - `SameDbc_DifferentInput_DoesNotMatch`；
  - `Multiple_Candidates_Matching_Locator_Requires_Choice`；
  - `UseNew_Updates_Locator_Only`：persisted id、binding 身份及未涉及字段不变，
    仅 path/fingerprint 等于新值，并经真实重载确认。**实现映射**：协调器在 teardown
    前写回资源/binding locator，失败路径 all-or-nothing；
  - `StagingLoadFailure_LeavesCurrentSessionUnchanged`（§5.4 条件）；
  - `Staging_Preserves_Live_Sources_Collections_Master_Dbc_Evidence`；
  - `Commit_Stage_Performs_Zero_Load_Calls`；
  - `Commit_Swap_Failure_Leaves_No_Half_State`；
  - `Commit_Post_Swap_State_Failure_Enters_PartialRestore`；
  - `Staging_Registry_Is_Not_Singleton`；
  - `Duplicate_PersistedSourceKey_Is_Corrupt`（同域重复 + **异域同字符串成功加载且隔离**
    必须显式断言）；
  - `Ordinary_Save_Does_Not_Modify_Resource_Files`：至少包含多类非空资源，
    保存成功后逐文件比较保存前后字节/SHA-256。
    **实现映射**：当前用例覆盖 DBC 资源；多 kind 扩展随 UDS/Signal/DBC producer
    一起归后续 spec，不得把单 kind 用例声称为多 kind 覆盖。

### 8.3 SaveAs 与 overlay

- `SaveAs_Rewrites_Relative_Resource_Paths`：相对基准切到新目录后，路径仍指向同一文件；
- `SaveAs_CrossDrive_Resource_Becomes_Absolute`：跨盘/UNC 写 `pathKind: absolute`；
- `SaveAs_No_Longer_Emits_ReservedResourcesNotRebased`：9a 的 warning 断言同步改为
  重写结果；
- `SaveAs_Rewrites_Original_And_Live_To_Same_Target`（§6 条件）。
  **实现映射**：投影与 Store 共用 `OriginPath ?? CurrentPath ?? newPath` 基准，
  Store 只做一次 rebase；用例同时含未恢复 Original 与 live 源，经真实 SaveAs+Load；
- `SaveAs_UnknownKind_WithValidPath_RewritesToSameTarget`：未知 `kind` 条目带合法
  `path/pathKind` 时，SaveAs 后仍指向同一规范化目标；
- `SaveAs_UnknownKind_WithoutValidPath_KeepsRawAndWarns`：路径缺失/非法时整条原文
  深度相等，warning 精确等于 `UnknownResourcePathNotRebased`；
- overlay 三条：真实二次 Load，Original/Live 值互异，未恢复项深度相等、编辑项
  等于 live、可再次恢复、保存前原文件字节不变。

### 8.4 测试归属

- 9b 不再沿用旧“58 条”计数；本 spec 的测试清单独立计数，实施计划另建反向验证表。
- 协调器集成测试（`WorkspaceCoordinatorTests`）必须承载：
  `Commit_Post_Swap_State_Failure_Enters_PartialRestore`、overlay 的二次 Load 用例、
  `AwaitingResourceChoices` 的 busy/dirty 用例；staging/service 测试只负责纯赋值与零加载。
- Trace bundle 测试归 session/VM 集成测试，不放在 DTO 单测。
- 9a 的测试不得把 9b 项算作覆盖；9b 的测试不得依赖 9a 未提供的路径。

### 8.5 反向验证映射（实施计划必须落表）

每行必须有唯一生产锚点、故障注入方式和精确失败断言：

| 删除/破坏 | 期望变红的测试 |
|---|---|
| locator ID 冲突不 fallback 分支 | Replay 矩阵冲突行 |
| staging 提交前的零加载守卫（在 commit 中插入一次真实 load） | `Commit_Stage_Performs_Zero_Load_Calls` |
| commit 原子 swap / 回滚 | `Commit_Swap_Failure_Leaves_No_Half_State` |
| overlay 的 Original/Live 分支（强制写一种） | 对应二次 Load 的 overlay 测试 |
| SaveAs 路径重写（保留原路径/未知 kind 走原文） | 五个 SaveAs 用例（含未知 kind） |
| `AwaitingResourceChoices` 的 dirty 抑制 | busy/dirty 参数化用例 |
| 稳定 id 复用（每次保存重新生成） | 四个 `Consecutive_Saves_Keep_*` |

> 实施记录（2026-12-05）：本表已执行并记入
> `.superpowers/sdd/2026-12-04-workspace-resources/reverse-verification.md`。
> rollback 行的实际目标测试是 `Commit_Swap_Failure_Leaves_No_Half_State`，破坏锚点为
> `TraceSessionService.cs` 的 rollback `ReplaceAll(oldEntries)`；终审修复波的
> raw-source/overlay 行为另见同文件的追加行。

## 9. R11 未闭合发现与当前处置

| # | 来源 | 发现 | 处置 |
|---|---|---|---|
| 1 | 架构 Critical | 提交不是真正原子；staging 后仍允许 post-commit 源加载失败 | §5.4：提交阶段零加载；失败只走 UI 状态部分恢复 |
| 2 | 架构 Important | Closing continuation 恰好一次 | 已在 9a §4.3 关闭 |
| 3 | 架构 Important | live binding 可空与强制资源校验冲突 | §3.2：按域分支，只有 TraceLive/Signal/Unknown 允许 `resourceId=null` |
| 4 | 架构 Important | 浮动恢复失败未定义 | 已在 9a §5.3 关闭 |
| 5 | 架构 Important | partial dock overlay 合并优先级 | §6：停靠布局不参与 overlay；视图 state 走 9a pin，9b 只覆盖资源/绑定 |
| 6 | 架构 Important | 稳定 `persistedSourceId` 所有权 | §4.1：`WorkspaceSession` 唯一分配，永不重生成 |
| 7 | 持久化 Important | `UnsupportedNode` 与 `Corrupt` 分类矛盾 | 已在 9a §3.4/§6.2 关闭 |
| 8 | 持久化 Important | Viewport 应用点不可实现 | **转 9c §3.3**：补 series 重建与 Plot 接线；否则删除能力声明 |
| 9 | 持久化 Important | live nullable binding 矛盾 | 同 #3 |
| 10 | 持久化 Important | Replay locator 矩阵缺 ID/fingerprint 冲突行 | §4.4 新增行；不得 fallback 到 B |
| 11 | 持久化 Minor | 绑定指纹非 null 但格式非法 | §3.2：`Corrupt`；缺失才是 `Unresolved`；§5.1 已统一 |
| 12 | 持久化 Minor | Closing 分支互斥性 | 已在 9a §4.3 关闭 |
| 13 | 测试 Critical | row 56 往返断言空转 | **转 9c §3.5**：断言重载值等于保存值，逐字段比较 |
| 14 | 测试 Important | staging live 不变量未绑定 | §8.2 新增 `Staging_Preserves_Live_*` |
| 15 | 测试 Important | row 51 异域对照未显式断言隔离 | §8.2 `Duplicate_PersistedSourceKey_Is_Corrupt` 增加异域断言 |
| 16 | 测试 Minor | 测试放置跨层 | §8.4 明确协调器与 staging 的归属 |

## 10. 实施顺序（2026-12-05 已按此顺序实施完成；最终 HEAD `482cd867`）

1. 保留区类型化模型 + 校验（resources/sessionBindings 域分支、稳定 id 格式、重复键、
   指纹格式）。
2. locator 匹配 + Replay 矩阵 + 稳定 id 映射。
3. `Inspect → PlanRestore → 决策 → ApplyDecisions` + staging registry/service。
4. 依赖图/资源状态/overlay 与部分恢复保存投影。
5. Trace bundle 内部引用迁移（master/watch/group/series key）。
6. `SaveAs` 资源路径重写，移除 9a warning 并更新对应测试。
7. 资源恢复 UX（重新定位/使用新文件/跳过/作为新源；`UseAsNew` 带
   `SharedEvidenceNotMigrated` warning）。

每步单独可测试。9b 已完成；`sharedEvidence`/`timeCursor`/`linkGroups`/
`followOptions` 与 UDS/Signal/DBC producer 仍未完成，**9b 通过不等于 §8 完整**。9c 见
`2026-12-03-workspace-viewports-startup-design.md`。
