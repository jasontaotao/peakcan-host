# 第 9 批子 spec 9c：Viewports 与启动恢复（总 spec §8）

- 日期：2026-12-05（D3；D2 为 2026-12-04）
- 状态：**D3 定稿；已吸收 2026-12-05 四轮 Fable 评审，并经用户于 2026-12-05 批准实施**
  （r1 3 Critical / 4 Important / 2 Minor；r2 1 Critical / 3 Important / 1 Minor；
  r3 2 项残留；r4 收口确认，0 新矛盾）。
- 上级：`2026-11-29-canoe-workspace-design.md` §7.6、§8.1、§8.3
- 前置：9b（`2026-12-03-workspace-resources-design.md`）完成。
- 评审记录：
  - 首轮：`.superpowers/sdd/2026-12-05-workspace-viewports/9c-design-review.md`
  - 复核：`.superpowers/sdd/2026-12-05-workspace-viewports/9c-design-review-r2.md`
  - 三番：`.superpowers/sdd/2026-12-05-workspace-viewports/9c-design-review-r3.md`
  - 收口：`.superpowers/sdd/2026-12-05-workspace-viewports/9c-design-review-r4.md`
- 共同延后：`sharedEvidence`、`timeCursor`、`linkGroups`、`followOptions` 在 9c 中仍不透明透传。
  解冻条件见 9b §1.2：先有文件驱动证据的发布器 + 定位器，再另立 spec。
- 验收关系：9b+9c 通过也不等于 §8 完整；上述四项另立 spec。

## 0. 本版相对 D2 的修正（评审可追溯）

| 评审项 | 修正落点 |
|---|---|
| C1 启动 Apply 暂存/重放未闭合 | §3 启动状态机、§3.4 共享终态契约、§3.5 保存/关闭规则 |
| C2 identity resolver 覆盖不足 | §2.2 resolver API、§2.3/§2.4 映射来源、§4.2 raw/bundle 重建 |
| C3 AutoSaver 门闩时序与偏好副作用 | §5 门闩关闭点、串行化与 Suppressed 语义 |
| I1 Open/startup 记账边界 | §3.4 `FinalizeRestoredDocument` |
| I2 raw 依赖 watch row | §4.2 不依赖 watch row 的重建 |
| I3 SourcesChanged/重挂载覆盖轴 | §4.6 每 series 状态与同步抑制 |
| I4 Capture 合并算法/codec 生命周期 | §4.7 三路合并、§4.8 pending 归属与重建 |
| M1 D2 示例与字段角色冲突 | §4.1 重写形状与兼容策略 |
| M2 反向验证不足 | §7 新增启动/身份/竞态破坏映射 |
| 复核 C1 启动关闭协议 | §3.3 关闭协议与终态表 |
| 复核 I1 Built 误判删除 | §4.7 只按 Applied + 用户移除信号删除 |
| 复核 I2 决策 dirty 被抹 | §3.1 S6-C、§3.4 item 6 |
| 复核 I3 pending 无终态 | §4.3 `DeferredOriginal`、§4.8 转态 |
| 复核 M1 反向验证不可执行 | §7 四列可执行表（R1a–R29c，一行一个破坏） |

## 1. 范围与非目标

### 1.1 范围

1. **启动恢复接线**：启动打开工作区与用户 Open 共用 9b 的 Inspect/Plan/Stage/Commit；
   布局/视图骨架仍同步恢复，资源恢复在 `Show()` 后异步完成，最终终态复用 Open 的记账。
2. **TraceViewer Viewports**：持久化被绘制 series 的稳定身份与各 series 的
   XMin/XMax/focus/collapse；打开时按生产路径重建 series，再应用保存的 viewport；
   补齐 `Plot` 登记、`ApplyViewports` 生产调用点、hidden 延迟应用；为 `traceviewer`
   注册生产 `IWorkspaceViewStateCodec`。
3. **启动 AutoSaver 门闩**：打开工作区（启动或用户 Open）时抑制 Trace/Replay 的旧会话
   提示与应用；Open 期间晚到的 AutoSaver 结果丢弃；失败/取消不补跑；退出保存不被误伤。

### 1.2 非目标 / 未认领

- `sharedEvidence`、`timeCursor`、`linkGroups`、`followOptions`：不解释、不生成、不校验。
- TraceViewer 的共享证据发布/定位（当前没有生产者，也没有定位目标）。
- AI 会话/Handoff 证据不持久化到 workspace。
- 不改变 `.tmtrace` 的 bundle 格式；不把 viewports 写回 bundle
  （`TraceSessionBundleDto.Viewports` 生产路径恒为空）。
- Trace（实时）与 Replay 没有 chart subplots，空 `Viewports` 是正确行为。
- 同一 TraceViewer 的 bundle+raw 混合、多个 bundle：沿用 9b 的 warning 跳过，
  9c 不定义其合并顺序；原 state 保留。
- UDS/Signal/DBC/ODX/A2L/参数集/Bench 的生产 producer：归后续 spec。

## 2. 与 9a/9b 的接口

- 同一 `schemaVersion = 1`；`traceviewer` 的 view state 增加 `plottedSeries` 与
  `viewports` 两个已知字段，不改变文档顶层形状。
- **Viewports 存 workspace，不存 bundle**：`TraceSessionBundleDto.Viewports` 在
  `TraceSessionService`/`SessionFlow` 被显式清空，属于窗口级状态；9c 不得把它改为
  非空，也不得复用 bundle 的恢复路径。

### 2.1 codec 签名

现有 `IWorkspaceViewStateCodec.Capture(string instanceId)` 拿不到原始 state，无法保留
未知字段，也无法逐项合并。9c 扩展为：

```csharp
public sealed record WorkspaceViewStateContext(
    IWorkspaceSourceIdentityResolver Sources,
    IReadOnlyDictionary<string, string> PersistedSourceIdRemap,
    IReadOnlySet<string> UnresolvedPersistedSourceIds);

public interface IWorkspaceViewStateCodec
{
    JsonNode Capture(string instanceId, JsonNode originalState, WorkspaceViewStateContext context);

    void Apply(string instanceId, JsonNode state, WorkspaceViewStateContext context);

    /// <summary>UseAsNew 迁移后，把 state 内的旧 persisted id 改写成新 id；View 特定实现。</summary>
    JsonNode RemapPersistedSourceIds(
        JsonNode state, IReadOnlyDictionary<string, string> persistedSourceIdRemap);
}
```

- `originalState` 恒非 null；新视图传 `new JsonObject()`，原始 state 缺失时同样归一化
  为空对象；codec 以原始节点深拷贝为底覆盖已知字段。
- 协调器只在非 failed 的 live 视图调用 Capture；pin/失败视图继续走原始 state 分支。
- 所有测试 fake（含 `HugeStateCodec`、`MarkDirtyOnCaptureCodec`）必须同步新签名；
  只修编译不算完成，必须保留原有“未知字段/原始 state 不丢”的断言。
- `RemapPersistedSourceIds` 用于 UseAsNew：协调器在决策生效时对所有同类型视图的
  state（含 hidden/pinned）调用一次，并把结果写回工作文档；不得用通用字符串替换。

### 2.2 identity resolver

```csharp
public interface IWorkspaceSourceIdentityResolver
{
    /// <summary>打开/重放：稳定身份 → 当前 live 运行时源；未恢复返回 null。</summary>
    string? ToRuntimeSourceId(
        WorkspaceSourceDomain domain, string viewInstance, string persistedSourceId);

    /// <summary>保存：当前 live 运行时源 → 稳定身份；无法定位返回 null。</summary>
    string? ToPersistedSourceId(
        WorkspaceSourceDomain domain, string viewInstance, string runtimeSourceId);
}
```

- 键必须带 `domain + viewInstance + persistedSourceId`，不允许裸双向字典；
  `TraceViewer` 是 single，`viewInstance` 恒为 `traceviewer`，但接口保留域/视图维度。
- 映射必须唯一；同一 runtime id 对应多个 persisted id 或反之视为编程错误，
  捕获时抛结构化异常（由协调器转为 CaptureFailed），不在中间层静默挑一个。

### 2.3 保存侧映射来源

- `WorkspaceLiveProjection.Project` 已经得到 `WorkspaceBindingAssigner.Assignment.RuntimeSourceIds`
  （binding.Key → runtime id）。9c 扩展 `WorkspaceLiveProjectionResult`，带出
  `WorkspaceSourceIdentityMap`：`RuntimeToPersisted` 与反向表。
- 映射以**最终投影**为准：`CaptureLiveProjectionAsync` 在任何 codec Capture 之前完成
  （现有保存顺序已如此），新源在这一步已经拿到 persisted id。
- `Relocate`/`UseNew` 只改路径与指纹，不改 persisted id；`UseAsNew` 改 id，必须走
  §2.1 的 remap。

### 2.4 打开侧映射来源

- `WorkspaceStagedSession` 增加 `BindingRuntimeSourceIds`（binding.Key → runtime id）
  与 `UnresolvedBindingKeys`，只由**最终 staging**填写：
  - bundle：`TraceSessionStaging.BundleToRuntimeSourceIds[binding.BundleSourceId]`；
    用户候选选择已写入 `Bindings` 的 `BundleSourceId`。
  - raw：`TraceSessionStaging` 新增 `RawSourceResults`，与 `StageSourcesAsync` 的输入
    路径一一对应（Index、Path、RuntimeSourceId?、Error?）。宿主按最终有效路径
    （Relocate/UseNew 之后）与输入索引把 `resourceId → runtime id` 精确配对；同路径
    多实例按输入顺序（occurrence）分配；缺失项不映射。
  - 不得用文件名、DisplayName、模糊路径或 `First()` 做 fallback。
- resolver 只在 Commit 成功后安装；Commit 失败/回滚不得暴露 staging runtime id。
- 协调器把 `UnresolvedBindingKeys`（binding.Key）转换为 `persistedSourceId` 集合，
  填入 `WorkspaceViewStateContext.UnresolvedPersistedSourceIds`。
- 打开后的隐藏视图延迟物化、移除后重建都复用同一 resolver 与未解决集合，直到下一次
  teardown/Open；保存成功不清空该集合，仍 Pending 的项转 `DeferredOriginal`
  （§4.8），未解决项继续按 original 保留。

### 2.5 生命周期与 SaveAs

- resolver 随工作区会话存活；Open/启动 commit 后安装，teardown/关闭/下一次 Open 时清除。
- 保存成功后 resolver 用本次投影刷新（新源加入）；SaveAs 只改资源路径，
  不改变 persisted/runtime 映射。
- `CurrentPath`、`_currentDocument`、overlay 的更新仍由协调器统一收尾（§3.4）。

## 3. 启动恢复（本版新增）

### 3.1 启动时序与状态值

启动路径必须按下表执行；任何实现分支的合法值不得越出此表。表中“Restore 抑制”
指协调器建立恢复作用域，使 `SourcesChanged`、布局事件与 codec 重放不增加
`Revision`、不置 dirty；该作用域必须覆盖 Commit 与重放，不能只覆盖
`RestoreDocument`。

| 步骤 | 触发/动作 | latch | Coordinator.State | CurrentPath | dirty/Revision | 视图：pending/pin | resolver |
|---|---|---|---|---|---|---|---|
| S0 | 无文档/解析失败 | open | Idle | null | clean | 默认骨架；无 pending | empty |
| S1 | 解析出文档；同步关门 | **closed** | Idle→Restoring | null | Restore 抑制 | — | empty |
| S2 | `SourceInitialized` 骨架/暂存 | closed | Restoring | null | Restore 抑制；SourcesChanged 不置脏 | visible codec.Apply → 每项 `Pending`，保留 original；**不 fail/pin** | empty |
| S3 | `Show()` 后 Inspect/Plan/决策 | closed | Restoring / AwaitingResourceChoices | null | 同上 | Pending | empty |
| S4 | 最终 Stage/Commit | closed | Restoring | null | 同上；commit 成功的源 swap 不置脏 | Pending | commit 成功后安装 |
| S5 | 源就绪重放 | closed | Restoring | null（Finalize 才定） | 同上 | visible：Pending→Built→PlotReady→Applied；hidden 保持 Pending | installed |
| S6-C | Finalize 完整成功 | closed | Restoring→Idle | path | **无决策写回才 clean；Relocate/UseNew/UseAsNew/候选选择任一发生 → dirty** | Applied（hidden 仍 Pending） | installed |
| S6-P | Finalize 部分恢复 | closed | Restoring→Idle | **null（untitled）** | **dirty** | 未恢复项 Pending + original overlay | installed（仅成功项） |

> 关门发生在 S1 的 `WorkspaceResourceDocument.Parse` 成功之后：解析失败时 latch
> 必须保持 open（见失败终态表第一行），不得先关门再发现文档无效。

**取消/失败终态**（每行都必须有测试）：

| 失败点 | latch | 终态 | CurrentPath | dirty | 视图 | resolver |
|---|---|---|---|---|---|---|
| S1 结构解析/校验失败 | **open** | NormalStartup | null | clean | 默认骨架（不应用坏文档） | empty |
| S3/S4 用户取消资源选择 | closed | Partial | null | dirty | 被取消项 original 保留 | 仅已成功项 |
| S3/S4 Inspect/Plan/Stage 结构化失败 | closed | Partial | null | dirty | 全部 original 保留 | empty |
| S4 Commit 失败/回滚 | closed | Partial | null | dirty | 全部 original 保留；不得暴露回滚掉的 runtime id | empty |
| S5 重放部分失败 | closed | Partial（视图级） | 按 S6-C/P | 按 S6 | 失败项 original；成功项 Applied | installed（成功项） |

- **S1 解析**：`resolve` 得到文档后，在任何对话框/await 之前同步关闭门闩；
  文档结构含资源时先做 `WorkspaceResourceDocument.Parse`，失败按 NormalStartup
  处理（不应用坏文档、门闩不关、两路 AutoSaver 保持）。
- **S2 骨架**：沿用现有 `ApplyStartup` 的布局/实例恢复；codec.Apply 收到的 context
  是 empty resolver。TraceViewer codec 只解析并登记 `Pending`，不得因为“找不到源”
  抛错、不得把视图标成 failed/pin、不得写空 `plottedSeries`。
- **S3/S4**：复用 9b 的 Inspect/Plan/Stage；资源决策的 owner 必须是 shell；
  首次 Stage 后按决策重新 Stage（与 `OpenAsync` 相同）；启动不做风险确认，
  不拆除（启动没有 live 会话）。
- **S5 重放**：Commit 成功后安装 resolver，对所有已物化且声明 codec 的视图重放
  `Apply(instanceId, originalState, context)`；hidden 视图在首次物化时由
  `MaterializeOne` 用当前文档 state + resolver 完成一次。
- **S6 Finalize**：与 Open 共用 §3.4 契约；完整成功才绑定 path，部分恢复进入
  untitled/dirty + original overlay。

### 3.2 启动完成判据

- 无 resources/bindings 的 9a 文档：S2 后直接进入 S6-C，视为完整成功。
- 有资源：
  - 所有资源/binding 恢复成功 → S6-C（Complete）；
  - 任一资源缺失、被 Skip、候选选择取消、staging 部分失败、commit 失败、
    重放部分失败 → S6-P（Partial）；
  - S1 的结构解析/校验失败 → Failed/NormalStartup：不应用文档、门闩不关；
  - S2 之后的结构化失败不得回退成 NormalStartup——骨架已经应用，只能进入
    Partial（untitled/dirty、original overlay、warning 可见）。
- Partial 与 Complete 都算“已应用工作区”：门闩保持关闭，不得让旧 AutoSaver 补跑。
- Failed 不是“已应用”：不抑制 AutoSaver（与 9b Open 的失败路径一致）。

### 3.3 启动期间保存/关闭

**菜单操作**：S1–S6 期间 `Coordinator.State != Idle`，菜单 Save/SaveAs、第二次 Open
一律 Busy；禁止并发切换。

**关闭协议**（必须穿过现有 `HandleClosing` 的非 Idle 门禁，且 Cancel 后状态必须
回到原启动状态，不得沿用无条件回 Idle 的通用路径）：

1. `HandleClosing` 识别 `State == Restoring`（或 `AwaitingResourceChoices`）且存在
   活动启动 attempt 时，走**启动关闭分支**。该分支在决定“保存/放弃”之前
   **不改变 State**（仍是 Restoring），只设置 `_startupClosePending` 与一个
   关闭决策 TCS；启动续体在每个 await 后检查 pending，必须暂停在下一个状态
   变更之前并等待 TCS（不得在用户回答关闭提示期间 Commit/重放/Finalize）。
2. 先执行既有的退出风险确认与脚本草稿刷写（失败 → 关闭取消，清 pending，
   State 仍 Restoring，启动 token 不取消，续体恢复）。
3. 三向提示与路径选择：
   - **Cancel** → 关闭取消：清 pending、`Stay`、State 仍 `Restoring`、启动 token
     **不取消**、TCS 放行，启动继续；**禁止调用 `EndClosingAttempt` 把 State
     置 Idle**；
   - **Save** → 若 `CurrentPath == null`（Partial/untitled），经新增的
     `WorkspaceClosingHooks.ChooseSavePath(owner)` 选目标；选择器取消 → 同 Cancel
     （清 pending、State 仍 Restoring、token 不取消、启动继续）；
   - **Discard** → 进入第 4 步（丢弃）。
4. 只有“确定 Save（且已取得路径）/ Discard”之后，才：
   - 置 `State = Closing`（记录进入关闭前的启动状态
     `previousStartupState = Restoring | AwaitingResourceChoices`，仅供诊断）；
   - **同步取消启动 token** 并放行等待中的续体（续体观察到取消后必须只做清理）；
   - Save：`SaveAsCore(path, closingToken)`/`SaveCore` 同步执行，走 §4.7 合并；
     写入期间不泵 dispatcher；Discard：不写盘。
5. `CompleteStartupRestoreAsync` 在每个 `await` 之后、Commit/安装 resolver/重放/
   Finalize 之前同时检查 `_startupClosePending` 与启动 token/代数：
   - pending → 等待关闭决策 TCS；决策 Cancel → 继续；决策 Save/Discard →
     token 已取消，进入清理分支；
   - token 已取消：尚未 Commit 则丢弃 staging、不 touch live、不重放/不写身份；
   - Commit 与 Finalize 是一个**无 await 的同步区**；关闭请求不可能插进中间；
     若该区已执行完，State 已回 Idle，走普通关闭语义。
6. 保存失败 → `EndClosingAttempt` 回 `Stay`；此时启动 token 已取消，
   **启动不恢复**，保持 Partial/untitled 与 original overlay，用户可重试
   保存/关闭；必须记录结构化错误。该终态与 Cancel/选择器取消不同。
7. `AwaitingResourceChoices`：资源选择对话框是模态的，壳窗口不可关闭；若收到
   程序化关闭请求，延迟到 prompt 返回后按上述协议处理；prompt 返回 Cancel →
   Partial 后再关闭。
8. S6 完成后恢复正常保存语义。

启动关闭的终态必须按下表实现（测试逐行覆盖）：

| 关闭选择/结果 | State 回流 | 启动 token | 写盘 | 终态 |
|---|---|---|---|---|
| Cancel | **保持 Restoring** | 不取消 | 不写 | 关闭取消；启动继续 |
| Save，选择器取消 | **保持 Restoring** | 不取消 | 不写 | 关闭取消；启动继续 |
| 风险确认/草稿刷写取消 | **保持 Restoring** | 不取消 | 不写 | 关闭取消；启动继续 |
| Save，成功 | Restoring→Closing→退出 | 取消 | SaveAs/Save | 正常退出；文档含 pending original |
| Save，失败 | Closing→**Idle** | 取消 | 失败 | Stay；Partial/untitled；启动不恢复；可重试 |
| Discard | Restoring→Closing→退出 | 取消 | 不写 | 正常退出；未保存的启动恢复丢弃 |

### 3.4 `FinalizeRestoredDocument`（Open 与启动共用）

从 `OpenAsync` 抽出单一契约，禁止启动另抄几行：

- 输入：最终 `workingDocument`、`staged`（可空）、`bindingKeyRemap`、
  `decisionWarnings`、commit 结果、是否 startup。
- 必须逐项覆盖：
  1. `restoredResourceIds` / `restoredBindingKeys` 的接收与 UseAsNew 重映射；
  2. overlay `CaptureOriginal` 的 restore-aware 语义（只为未恢复项保留 Original）；
  3. failed/pin 集合、`_pinnedViewStates`（启动 S2 的 pending 不进入 failed）；
  4. `_currentDocument`、`_partialRestore`、`_session`（SetWorkspace vs
     BeginPartialSwitch）；
  5. `CurrentPath`：完整成功才设置；部分/失败保持 null（untitled/dirty）；
  6. dirty/Revision：恢复作用域必须覆盖 Commit 与重放，期间的 `SourcesChanged`
     不得把工作区误标 dirty；Partial 终态显式置 dirty；**Complete 也必须接收
     “决策是否写回文档”标志**：Relocate/UseNew/UseAsNew/候选选择任一发生即
     dirty（与 Open 的 `MarkDirty` 一致），只有无决策写回才 clean；
  7. warnings、recent、VM 通知的顺序与去重；
  8. 壳身份（`SetWorkspacePath`、`WorkspaceStartupOutcome`）只在此处更新，
     禁止 `OnSourceInitialized` 无条件 `SetWorkspacePath(path)`；
  9. UseAsNew 的 `PersistedSourceIdRemap`：对所有同类型视图的 state（含 hidden/
     pinned）调用 `codec.RemapPersistedSourceIds` 并写回工作文档，再进入重放。
- 启动的 S2 不提交 path/identity；一切身份落定只在 S6。

### 3.5 启动防御

- S3 开始前若 live Trace/Replay 已有源（不应发生），按 Partial 上报并保留原状，
  不静默覆盖；测试覆盖该分支。
- 启动资源选择 prompt 的 owner 是 shell；prompt 的嵌套 dispatcher 期间所有
  AutoSaver 必须已被门闩拒绝（§5）。
- S6 后 resolver 保留，供 hidden 首次物化与移除后重建使用。

## 4. TraceViewer Viewports

### 4.1 持久化形状

`views[]` 中 `traceviewer` 条目的 `state`（未知字段原样保留）：

```json
{
  "plottedSeries": [
    {
      "persistedSourceId": "src:3f0c...",
      "messageName": "EngineData",
      "canIdHex": "0x100",
      "signalName": "EngineRPM"
    }
  ],
  "viewports": [
    {
      "persistedSourceId": "src:3f0c...",
      "messageName": "EngineData",
      "canIdHex": "0x100",
      "signalName": "EngineRPM",
      "xMin": 1.25,
      "xMax": 7.5,
      "isFocused": true,
      "isCollapsed": false
    }
  ]
}
```

- **逐项稳定身份**：`(persistedSourceId, messageName, canIdHex, signalName)`；
  `signalKey` 由 `canIdHex.signalName` 派生，不单独持久化；`effectiveKey`、运行时
  source id 不得作为持久身份。同一源同信号不同 message 必须可区分（canIdHex 大小写
  统一按现有 `FormatCanIdHex` 口径）。
- 运行时 id 只做 live locator；`persistedSourceId` 是 9b 的稳定身份。
- 旧文档/未知形状：没有生产 viewport producer 早于 9c，旧 state 里若出现
  `effectiveKey`/`sourceId`（运行时 GUID）形式，一律进入“未识别”：
  skip + warning，保留原文供下次保存；不得把它当已恢复，也不得猜测迁移。
- `viewports` 与 `plottedSeries` 逐项对齐；找不到对应 series 的 viewport 项保留原文。
- 同一稳定身份在数组中重复出现：按顺序只恢复首项，其余项保留原文 + warning，
  不得静默丢弃或合并轴值。

### 4.2 series 重建（不依赖 watch row）

- 对每个 `plottedSeries` 项：
  1. `context.Sources.ToRuntimeSourceId(TraceViewer, "traceviewer", persistedSourceId)`
     得到当前 runtime source；失败 → 跳过该项 + warning，保留 original。
  2. 按 `messageName` + `canIdHex` 从 DBC 解析 `Signal`（`canIdHex` 按
     `FormatCanIdHex` 口径解析出裸 id 与 extended 位，标准/扩展同数值不得混淆）；
     失败 → 跳过 + warning。
  3. 用单源生产 builder（与 `PlotSignalFromTableRow` 相同路径）重建 series；
     **不得**读取 WatchedSignalRow 作为前置，**不得**调用跨源“绘制所有 source”。
     raw ASC/BLF 会话没有 watch row，也必须能恢复。
  4. 由重建后的 series 计算新 `effectiveKey`，建立 `savedPersistedKey → newEffectiveKey`
     映射，并据此改写对应 viewport 的键。
- 单源 builder 在 source 没有匹配帧时返回 null：保留原项 + warning，不写空列表。
- 混合 bundle+raw、多 bundle：沿用 9b 的 warning 跳过；相关 series 保留 original。
- 测试不得预置 `ChartViewModel.Series` 冒充恢复；必须走真实 Open/启动。

### 4.3 每 series 恢复状态

恢复状态按 series 项记录，禁止用一个全局布尔：

- `Pending`（= `AwaitingRestore`）：已解析，等待源/Plot；当前恢复事务内；
- `Built`：series 已加入 `ChartViewModel.Series`；
- `PlotReady`：View 已创建 Plot、`PopulatePlot` 完成；
- `Applied`：保存的 viewport 已应用到该 series 的 Plot；
- `DeferredOriginal`：本次会话已成功保存（原文已安全落盘）但源仍未恢复；
  见 §4.8。

规则：

- 每个项最多重建一次；重复 `Apply`、重复 `SourcesChanged`、重复 `Loaded` 不得重复
  添加 series 或重复触发填充。
- `PlotReady` 的新 Plot（AvalonDock 重挂载/浮动）必须重新得到同一已保存轴；
  只应用轴与标志，不重建 series。
- `Applied` 后晚到的 fill completion 只能改 Y，不得再改 X。
- 协调器/VM 必须在 Remove→Create 后重新提供 original state（§4.8）。

### 4.4 Plot 接线与延迟 Apply

- 现状缺口：`TraceChartSeries.Plot` 生产路径恒为 null（`ChartSeriesFlow` 构造时为 null）；
  View 创建 `WpfPlot` 后只 `RegisterPlot`；`CaptureViewports` 因 `s.Plot is null`
  跳过；`ApplyViewports` 生产零调用点。
- 统一走 `ChartViewModel.PlotResolver`（由 `TraceViewerViewModel._activePlots` 提供，
  按完整 `effectiveKey` 登记）；不得另建第二套 key 路由，不得改用含混的 `signalKey`。
- 在 View 的 `OnChartPlotLoaded`（`RegisterPlot` + `PopulatePlot` 之后）触发一次
  延迟 `ApplyViewports`；该调用是生产路径，测试不得只在 codec 里直接调用。
- 重复 `Loaded`：`RegisterPlot` 更新映射；对该 series 幂等重放保存轴；不重复
  `PopulatePlot` 的 scatter，不重复挂 completion。

### 4.5 自动适配与轴同步

- 进入恢复的 series 在 `Applied` 之前处于 `restorePending`：
  - `PopulatePlot` 的初次 `Axes.AutoScale()` 不得改 X；
  - 异步填充完成后的 `ApplyCompletionFit` 在 `Applied` 前不得改 X；`Applied` 后
    永远不得覆盖 X（只允许 Y）；
  - Apply 前保存必须保留原始 viewports，不得写入自动适配后的中间值。
- 重建期间抑制 `ChartViewModel.SyncXAxis`；各 series 在 `PlotReady` 时逐项应用
  保存轴（效果等价于“全部建完后统一 Apply”，但不依赖 Plot 同步加载顺序），
  全部项 `Applied` 或转 `DeferredOriginal`（不再有 `Pending`）后才恢复用户交互
  触发的同步。测试用两个 XMin/XMax 不同的 series，断言两条最终值都保持。
- 保存逐项合并：成功项写新轴值，失败/未恢复项保留原文，用户新增项追加；
  禁止整视图 pin。

### 4.6 `SourcesChanged` 与重挂载

- `OnRegistrySourcesChanged` 现有逻辑会移除 orphan series 并 `SyncXAxis`；
  恢复期间（存在 Pending/Built/PlotReady 未 Applied 的项）必须：
  - 不把 Pending 项当 orphan（它们还不在 Series 里）；
  - 跳过 `SyncXAxis`/`SyncYAxes` 对 X 的覆盖；
  - 不把已 `Applied` 的轴重置成默认范围。
- 重挂载（浮动/停靠/重复 Loaded）后，新 Plot 必须幂等重放同一保存轴；
  `Applied` 状态按 series 项保留，不因 Plot 重建而丢失。
- 恢复完成、所有项 `Applied` 或无 pending 后，恢复正常同步行为。

### 4.7 Capture 逐项合并

codec 以 `originalState` 深拷贝为底，按稳定身份做三路合并：

- live 项命中 original 项：更新已知字段（轴/focus/collapse），保留该 original 项
  的未知字段；写入新的 `persistedSourceId`（经 resolver 的 runtime→persisted）。
- live 项无对应 original：追加为新项。
- original 项无 live 项：
  - **只有该项达到 `Applied`（完整恢复成功）且随后收到真实用户 Unplot/Remove
    动作（codec 记录的 `UserRemovedItemKeys`）**，才删除该项；
  - `Built`/`PlotReady` 是中途态，`.Apply` 失败后即使曾经 Built/Applied 也一律
    保留整项；不得用“现在不在 live”推断用户删除；
  - 源未解析、DBC/信号缺失、零帧、重放失败、`context.UnresolvedPersistedSourceIds`
    包含该项 → 保留整项；
  - 没有可靠用户移除信号时默认保留，绝不删除（宁可下次重试，不可丢原文）；
  - 视图 failed/pin：不调用 Capture，由协调器保留原始 state。
- live 项无法解析 persisted id：保留对应 original 项（若存在）+ warning；
  禁止把 runtime GUID 写成持久身份；无 original 的新项 skip + warning。
- 禁止空数组覆盖 original；`plottedSeries`/`viewports` 缺失或未知字段不得被清理。

### 4.8 hidden、延迟物化与 Remove→Create

- hidden/未物化：S2/S5 不强制物化；原 state 保留；首次物化时由 `MaterializeOne`
  用当前文档 state + resolver 执行一次 Apply（Pending→…→Applied）。
- **成功保存后的转态**：本次仍 `Pending` 的项在保存成功后转为 `DeferredOriginal`
  （原文已安全写入），不删除原文、仍留在 unresolved 集合；转态后：
  - 不再阻塞全局轴同步/捕获（§4.5/§4.6 的抑制只针对 `Pending`）；
  - Capture 对 Deferred 项逐项保留原文；用户之后新增的 live 曲线正常捕获；
  - Remove→Create 仍携带同一原文与 unresolved 身份；下一次 Open 重新进入 Pending；
  - 源在本次会话被用户手动恢复时，项可从 Deferred 重新进入重建流程。
- 协调器按 `instanceId` 持有 pending/original，不得只放在 VM 内：
  - 视图被 Remove 时，壳必须在 Dispose 之前调用协调器的生命周期钩子
    （`OnViewRemoving(instanceId)` 一类），由协调器调用 codec.Capture 保存最后
    一次状态（或保留 pin/original），供同一实例再次创建时 Apply；
  - 钩子必须位于生产 Remove 路径（`AppShell` 的视图移除/Close），不得只由测试
    直接调用；测试用真实 Remove→Create 证明；
  - VM Dispose 后重建，`MaterializeOne` 必须重新提供该 state；
  - 下一次成功保存后，被用户移除且未重建的条目按 9a 语义删除，内存缓存清除。
- `CaptureViewports()` 在 Plot 尚未建立时返回空是现状；codec 不得把空当“用户删除”，
  必须与 `Pending`/`Unresolved` 联合判断。

### 4.9 codec 职责（`traceviewer`）

- 注册生产 codec（组合根），只解析当前 single 实例。
- Capture：读 live `ChartViewModel.Series` 与 `CaptureViewports()`，按 §4.7 合并进
  原始 state 深拷贝。
- Apply：解析并保存待应用状态；源就绪后重建 series/Plot；应用一次 viewport；
  `RemapPersistedSourceIds` 处理 UseAsNew。
- S2 的空 resolver Apply 是合法暂存（进入 Pending），不是失败，不得 pin；
  只有 state 解析失败或重放执行异常才走既有 pin/部分恢复，原始 state 不丢。
- 禁止吞异常；结构化失败由协调器转 CaptureFailed/ViewRestoreFailed。

## 5. 启动 AutoSaver 门闩

### 5.1 单一门闩与串行化

- 进程内单一 `WorkspaceRestoreGate`（DI 单例，含 generation）：
  - 两个 `SessionAutoSaver`（Trace/Replay）与 workspace UI 共享同一实例；
  - 关门是原子的、单向的，本进程内不复位；
  - 最小 API：`Close()`、`bool IsClosed`、`Task<IDisposable> EnterRestoreAsync(ct)`
    （AutoSaver 取得排他权）、`Task WaitForRestoresToFinishAsync(ct)`（Open 等待）。
- AutoSaver 的 restore（prompt+apply）与 workspace Open/启动恢复共用同一排他
  通道：
  - AutoSaver 进入 restore 时先 `EnterRestoreAsync`，覆盖整个 prefs→prompt→apply；
    取得排他权后立即复查 `IsClosed`，已关则释放并返回 `Suppressed`；
  - workspace Open 关闭门闩后先 `WaitForRestoresToFinishAsync`，再做 staging/
    teardown；禁止与旧快照 apply 并发；
  - 已在执行的 apply 不依赖取消，由等待保证 Open 不会与其重叠；
  - 不做“检查发现覆盖已经发生”的事后补救。

### 5.2 关闭点

- 用户 Open：
  - `OpenWorkspace` 命令在**弹出文件对话框之前**同步关门（`WorkspaceFlow`）；
  - `OpenRecentWorkspace` 在发请求前同步关门；壳层工作区命令分发在收到
    Open/OpenRecent 意图、执行任何 await 之前再次关门；直接调用
    `WorkspaceCoordinator.OpenAsync` 作为最后一道纵深防御；
  - 失败/取消/Busy 都不复位。
- 启动：
  - `import.Resolve` 返回文档时，在 `SourceInitialized` 内、任何资源选择 prompt/
    AutoSaver 之前同步关门；
  - 部分恢复同样保持关闭；
  - 解析失败/无文档不关门（NormalStartup）。
- 启动路径不再依赖“Commit 后才关门”；门闩在 S1 就关闭。

### 5.3 `ApplyAutoSnapshotAsync` 语义

- 检查点：入口、prefs 加载后、snapshot 加载后、prompt 前、prompt 后、
  prefs.Save 前、apply 前——每个 await 后立即复查。
- 关门时返回结构化 `Suppressed` outcome：
  - 不提示、不应用、不写 `NeverRestore`、不改 preferences 字节；
  - 不得报告 No/Yes/ApplyFailed。
- 已进入不可取消的 `OpenSessionAsync`/`ApplySnapshotToVmAsync` 区间：由 §5.1 的
  串行化保证 Open 不会与其并发；设计层面不依赖取消正在执行的加载。
- OnExit 的 `TrySaveAutoSnapshotAsync` 不受门闩影响：Trace/Replay 各恰好一次，
  不重复、不被抑制。

### 5.4 App 启动接线

- `AppShell` 暴露只读启动结果 `WorkspaceStartupOutcome`
  （`None` / `Failed` / `Applied`），由 S1 解析与 S6 Finalize 维护：
  - `Applied`：启动文档存在（Partial 也算）；App 跳过两条 `ApplyAutoSnapshotAsync`；
  - `Failed`：S1 解析/校验失败；`None`：没有启动文档；两者都不抑制 AutoSaver，
    App 仍按 NormalStartup 走两条独立提示。
  - Outcome 在 `Show()` 返回时必须有确定值；`Applied` 在 S6 前即可预置
    （文档有效即算已应用），S6 只决定 Complete/Partial 的终态字段。
- `App.OnStartup` 的 dispatcher 块：`shell.Show()` 之后读取该属性；
  文档存在时先 await `shell.CompleteStartupRestoreAsync()`，再决定是否跳过。
- 门闩是第二道防线；即使调用被漏掉，`ApplyAutoSnapshotAsync` 也必须自行拒绝。
- `shell.Show()` 是否同步触发 `SourceInitialized` 由启动时序测试钉住；
  不得假设异步完成；`WorkspaceStartupOutcome` 在 `Show()` 返回时必须有确定值
  （S1 已执行）。

## 6. 测试

### 6.1 启动恢复

- `Startup_RawWorkspace_RestoresSources_AndViewports`：真实 Trace 会话 + raw ASC，
  保存后模拟重启（新宿主/新会话），断言源恢复、viewports 等于保存值、
  `persistedSourceId` 不变、无 AutoSaver prompt/apply。
- `Startup_BundleWorkspace_RestoresMultiSource_Mapping`：多源 bundle，master/watch/group
  迁移后 series 重建正确。
- `Startup_PartialRestore_IsUntitledDirty_KeepsOriginal`：部分失败/跳过 →
  `CurrentPath == null`、dirty、未恢复项原文深度相等；已恢复项随后被移除，
  保存后不得复活。
- `Startup_SaveDuringStage_PinsPendingOriginal`：S3 期间关闭保存，pending 项原文保留。
- `Startup_Failure_DoesNotCloseLatch`：解析失败 → NormalStartup，AutoSaver 可提示。
- `Startup_LiveSourceConflict_IsPartialGuard`：启动前已有 live 源 → Partial + 告警。
- `Startup_HiddenViewer_AppliesOnFirstMaterialize`。
- `Startup_Complete_BindsPath_OnlyAfterFinalize`：S2 不提交 path，S6 完整成功才提交。
- `Show_RaisesSourceInitializedSynchronously_OutcomeDetermined`：钉住 WPF 时序，
  防止 App 在 SourceInitialized 之前读 Outcome。
- `Startup_AndOpen_SameFinalizeBookkeeping`：同一文档分别走启动与用户 Open，
  断言 restored 集合、overlay、partial/CurrentPath、dirty/Revision 终态一致。
- `Startup_CompleteWithDecision_IsDirty`（Relocate/UseNew/UseAsNew/候选选择各一条）。
- `Startup_CompleteWithoutDecision_IsClean`。
- `Startup_CloseDuringStage_CancelsContinuation_SavesPendingOriginal`。
- `Startup_CloseDuringPrompt_DeferredUntilPromptReturns`。
- `Startup_CloseCancel_KeepsRestoring_TokenNotCancelled`：Cancel 后 State 仍非
  Idle、token 未取消，随后能完成一次 Commit/Finalize。
- `Startup_ClosePathChooserCancel_KeepsRestoring`。
- `Startup_CloseRiskCancel_KeepsRestoring`。
- `Startup_CloseSaveFailure_StaysPartial_NoResume`。
- `Startup_CloseDiscard_CancelsStartup_NoWrite`。
- `Startup_SaveAfterRestore_DoesNotResurrectOriginal`：启动完整恢复后移除该源，
  Save→真实 Load，该资源/binding 不得复活；fixture 至少含一个成功恢复项。

### 6.2 身份映射

- `Raw_MultiSource_MapsByInputOccurrence`：多个 raw、重名/大小写/相对路径、缺失项。
- `SameFile_MultipleBindings_MapsByPersistedId`：同文件多 binding，不靠路径 First。
- `Bundle_MultiSource_BindingToRuntime`；`CandidateChoice_RemapsToChosenSource`。
- `Relocate_UseNew_DoNotChangePersistedId`；`UseAsNew_RemapsViewportState`。
- `UseAsNew_RemapsHiddenPinnedViewState`：未物化/失败 pin 的 state 也要改写。
- `SaveAs_KeepsIdentity_ChangesOnlyPaths`。
- `Capture_UnresolvedSource_KeepsOriginal_WritesNoRuntimeGuid`。
- `Apply_UnresolvedSource_SkipsAndKeepsOriginal`。

### 6.3 Viewports

- `TraceViewer_Viewport_RoundTrips`（真实 Open/启动，真实 View，不手工注入 Series）：
  series 非空、viewports 数等于 series 数、XMin/XMax 非默认且互不对称、
  focus/collapse 各一个不同值；Apply 前改成另一组已知值；打开后断言重建、Plot
  登记、最终轴值与标志精确等于保存值；延迟 Apply 恰好一次；覆盖带/不带
  message-name 前缀两种 key。
- `ZeroFrameSeries_Is_Not_Recovered_Preserves_Original`。
- `TwoSeries_DifferentAxes_BothSurvive_Rebuild`。
- `FillCompletion_Before_And_After_Apply_Keeps_SavedAxes`（两种顺序）。
- `RepeatedLoaded_ReappliesAxes_WithoutRebuild`。
- `SourcesChanged_DuringRestore_DoesNotSyncAxes`。
- `Remove_Recreate_TraceViewer_ReappliesViewportState`。
- `PartialSeriesRestore_Save_KeepsFailedItems_AndLiveAxes`（逐项合并，整视图 pin 不能过）。
- `BuiltThenApplyFailed_KeepsOriginal`：Built 后 Apply 抛错，保存不得删除原项。
- `AppliedThenUserRemoved_DropsItem`：只有真实 Unplot/Remove 信号才允许删除。
- `DeferredOriginal_NotDeletedWithoutUserRemove`。
- `Save_PendingBecomesDeferred_AllowsNewLiveCapture`：成功保存后 pending 转
  Deferred，新增 live 曲线可正常捕获。
- `DeferredOriginal_NoGlobalSyncSuppression`：Deferred 不再阻塞 `SyncXAxis`。
- `Codec_Capture_Preserves_Unknown_State_Fields`。
- `Codec_Apply_Failure_Keeps_Original_State_On_Save`。
- `RemapPersistedSourceIds_UseAsNew`。

### 6.4 AutoSaver

- `OpenWorkspace_Startup_Does_Not_Invoke_Trace_AutoSaver`
- `OpenWorkspace_Startup_Does_Not_Invoke_Replay_AutoSaver`
  - 准备存在的非空快照、`NeverRestore=false`，内容与 workspace 明确不同；
    以独立 NormalStartup fixture 作正对照。
- `Late_Trace_AutoSaver_After_Open_Does_Not_Prompt_Or_Apply`（gate 已进入后 Open）。
- `Late_Replay_AutoSaver_After_Open_Does_Not_Prompt_Or_Apply`。
- `Open_Failure_Leaves_Latch_Closed`（独立 fixture 模拟新 NormalStartup）。
- `Open_Cancel_Leaves_Latch_Closed`（独立 fixture 模拟新 NormalStartup）。
- `OpenDialog_NotReturned_LatchClosed_NoPromptApply`：文件对话框尚未返回时关门。
- `PromptYes_ClosedBeforeApply_NoApply`：prompt 已回 Yes、apply 未开始。
- `PromptNo_ClosedBeforePrefsSave_NeverRestoreBytesUnchanged`。
- `Normal_Startup_Still_Allows_Both_Prompts`（Yes/Yes、Yes/No、No/Yes、No/No）。
- `PartialRestore_Startup_Skips_AutoSavers`。
- `OnExit_Saves_Each_Service_Exactly_Once`。
- `Suppressed_Outcome_IsNot_NoYesOrApplyFailed`。

## 7. 反向验证映射（实施计划必须落表）

每行四列缺一不可：唯一生产锚点、注入步骤、完整测试名、精确红断言/fixture 要求。
实施计划必须把本表原样落进 ledger，并在完成后记录每条的实际 RED/GREEN 输出。

> 编号只用于定位；实施计划可重排，但**一行只允许一个生产破坏**，不得把两个锚点
> 或析取断言合进一行。

| # | 破坏点（唯一生产锚点） | 注入步骤 | 测试（完整名） | 精确红断言 / fixture |
|---|---|---|---|---|
| R1a | `WorkspaceCoordinator.ApplyStartup` 的启动 codec context | S2 把 empty resolver 当失败（抛错/pin），而不是暂存 Pending | `Startup_RawWorkspace_RestoresSources_AndViewports` | 启动后视图进入 failed/pin，viewports/axes ≠ 保存值；fixture raw ASC + 非默认轴 |
| R1b | traceviewer codec Apply 的 Pending 登记分支 | 源未就绪时不登记 Pending（直接返回） | `Startup_RawWorkspace_RestoresSources_AndViewports` | 源就绪后无 series 可重建；轴为默认值 |
| R2 | `CompleteStartupRestoreAsync` 的 visible 源就绪重放循环 | 删除 replay | `Startup_RawWorkspace_RestoresSources_AndViewports` | 源已恢复但 series 未重建、轴为默认值 |
| R3 | `MaterializeOne` 的 hidden codec.Apply 分支 | 删除该 Apply | `Startup_HiddenViewer_AppliesOnFirstMaterialize` | 首次物化后轴 = 默认值；Pending 计数 > 0（未转 Applied） |
| R4 | `FinalizeRestoredDocument` 的 restored 集合赋值 | 跳过赋值（保持清空） | `Startup_SaveAfterRestore_DoesNotResurrectOriginal` | 用户移除**已恢复**源后 Save→真实 Load，该资源/binding **仍出现/重新出现**（断言其 id/persistedSourceId 仍在保存文档中）；正常实现下必须不出现；fixture 至少一个成功恢复项 |
| R5 | `FinalizeRestoredDocument` 的 `CaptureOriginal` restore-aware 分类 | 对所有项回填 Original | `Startup_PartialRestore_IsUntitledDirty_KeepsOriginal` | 用户移除的已恢复项被 Original 复活；fixture 同时含“已恢复后移除项”与“未恢复项”，后者原文深度相等 |
| R6a | 决策应用的 `RemapPersistedSourceIds`（visible） | 跳过 remap | `UseAsNew_RemapsViewportState` | 保存文档仍含旧 persisted id；二次 Open 该项 Unresolved |
| R6b | 决策应用的 `RemapPersistedSourceIds`（hidden/pinned） | 跳过 remap | `UseAsNew_RemapsHiddenPinnedViewState` | hidden/pinned state 原文仍含旧 persisted id；二次 Open Unresolved |
| R7 | `WorkspaceRecoveryHost.StageAsync` 的 raw→runtime 记账 | 改回按路径 `First()`/DisplayName 匹配 | `Raw_MultiSource_MapsByInputOccurrence`、`SameFile_MultipleBindings_MapsByPersistedId` | series 接到错误 runtime source；保存的 viewport source 与期望资源不一致 |
| R8 | traceviewer codec Capture 的缺映射分支 | 回退写 `runtimeSourceId` | `Capture_UnresolvedSource_KeepsOriginal_WritesNoRuntimeGuid` | 保存 JSON 出现 GUID；二次 Open 无法恢复 |
| R9 | `SessionAutoSaver.ApplyAutoSnapshotAsync` prompt 后的复查 | 删除 post-prompt check | `PromptYes_ClosedBeforeApply_NoApply` | applyCount == 1（期望 0） |
| R10 | `SessionAutoSaver.ApplyAutoSnapshotAsync` `prefs.Save` 前的复查 | 删除 pre-save check | `PromptNo_ClosedBeforePrefsSave_NeverRestoreBytesUnchanged` | prefs 字节或 `NeverRestore` 改变 |
| R11a | `WorkspaceRestoreGate.EnterRestoreAsync` 排他 | 删除排他（不阻塞 Open） | `Late_Trace_AutoSaver_After_Open_Does_Not_Prompt_Or_Apply` | Open 后 prompt/apply > 0，或源被旧快照覆盖 |
| R11b | `WorkspaceRestoreGate.WaitForRestoresToFinishAsync` | 删除等待 | `Late_Trace_AutoSaver_After_Open_Does_Not_Prompt_Or_Apply` | Open 与已开始 apply 并发，恢复后的 master/watch 与 workspace 不符 |
| R12 | `SessionAutoSaver.TrySaveAutoSnapshotAsync` 的“不受门闩”契约 | 在保存入口加 latch 检查（错误实现） | `OnExit_Saves_Each_Service_Exactly_Once` | 每服务保存次数 ≠ 1（期望 Trace/Replay 各 1）；无 restore prompt/apply |
| R13 | traceviewer codec Apply 的 series 重建 | 删除重建（只解析） | `TraceViewer_Viewport_RoundTrips` | Series 为空或轴 ≠ 保存值 |
| R14 | 重建作用域的 `SyncXAxis` 抑制 | 删除抑制 | `TwoSeries_DifferentAxes_BothSurvive_Rebuild` | 两条最终轴其中一条被同步覆盖 |
| R15 | `PopulatePlot`/`ApplyCompletionFit` 的 restorePending 守卫 | 删除守卫 | `FillCompletion_Before_And_After_Apply_Keeps_SavedAxes` | X ≠ 保存值（completion 先于/晚于 Apply 任一顺序） |
| R16a | `TraceChartViewModel.CaptureViewports` 经 `PlotResolver` | 改回 `s.Plot` 直读 | `TraceViewer_Viewport_RoundTrips` | 保存文档的 viewports 为空/缺项 |
| R16b | `TraceChartViewModel.ApplyViewports` 经 `PlotResolver` | 改回 `s.Plot` 直读 | `TraceViewer_Viewport_RoundTrips` | 打开后轴 = 默认值（Apply 未生效） |
| R17 | `TraceViewerView.OnChartPlotLoaded` 的延迟 Apply | 删除该调用 | `TraceViewer_Viewport_RoundTrips` | 轴为默认值；Apply 次数 0 |
| R18 | codec Capture 的 originalState 深拷贝合并 | 改为新建空对象 | `Codec_Capture_Preserves_Unknown_State_Fields` | 未知字段丢失 |
| R19 | codec 三路逐项合并 | 改为整视图覆盖/pin | `PartialSeriesRestore_Save_KeepsFailedItems_AndLiveAxes` | 失败项被删或成功项轴丢失 |
| R20 | `OnRegistrySourcesChanged` 的恢复期抑制 | 删除 guard | `SourcesChanged_DuringRestore_DoesNotSyncAxes` | 已保存轴被重置 |
| R21a | 壳 Remove 路径的 `OnViewRemoving` 钩子 | 删除钩子调用 | `Remove_Recreate_TraceViewer_ReappliesViewportState` | 重建后无状态（轴默认）；协调器捕获记录为空 |
| R21b | `MaterializeOne` 的 Remove→Create 重放 | 跳过 Apply | `Remove_Recreate_TraceViewer_ReappliesViewportState` | 重建后有状态但轴为默认（未重放） |
| R22 | `App.OnStartup` 的 Outcome 跳过 | 无条件调用两条 AutoSaver | `OpenWorkspace_Startup_Does_Not_Invoke_Trace_AutoSaver`、`OpenWorkspace_Startup_Does_Not_Invoke_Replay_AutoSaver` | prompt/apply > 0；快照内容与 workspace 不同 |
| R23 | `FinalizeRestoredDocument` 的 decision-dirty 输入 | 无条件 clean | `Startup_CompleteWithDecision_IsDirty` | Relocate/UseNew/UseAsNew/候选后 dirty == false |
| R24a | 保存成功后的 Pending→Deferred 转态 | 保持 Pending | `Save_PendingBecomesDeferred_AllowsNewLiveCapture` | 新 live 曲线未被捕获/保存文档缺项 |
| R24b | Deferred 解除全局同步抑制 | 仍按 Pending 抑制 | `DeferredOriginal_NoGlobalSyncSuppression` | 保存后 SyncXAxis 仍被跳过（用户同步不生效） |
| R25a | `HandleClosing` 的启动关闭分支 | 删除分支（回 Stay） | `Startup_CloseDuringStage_CancelsContinuation_SavesPendingOriginal` | 关闭被拒（Stay），保存未发生 |
| R25b | 关闭确认后取消启动 token | 不取消 token | `Startup_CloseDuringStage_CancelsContinuation_SavesPendingOriginal` | 保存后启动续体继续 Commit/重放（断言 Commit 次数不增） |
| R26 | S1 的 parse-before-close 顺序 | 先关门再 parse | `Startup_Failure_DoesNotCloseLatch` | 坏文档下 AutoSaver prompt/apply == 0（期望可提示） |
| R27a | `Built/Applied` 删除判据 | 把删除条件放宽到 Built | `BuiltThenApplyFailed_KeepsOriginal` | Apply 失败后原项被删除 |
| R27b | Deferred 项的删除判据 | 允许 Deferred 无用户信号删除 | `DeferredOriginal_NotDeletedWithoutUserRemove` | 保存文档丢失 Deferred 原项 |
| R28 | 用户 Unplot/Remove 信号 | 删除 `UserRemovedItemKeys` | `AppliedThenUserRemoved_DropsItem` | 用户删除的曲线仍出现在保存文档 |
| R29a | 启动关闭 Cancel 的状态回流 | 走 `EndClosingAttempt` 把 State 置 Idle | `Startup_CloseCancel_KeepsRestoring_TokenNotCancelled` | State == Idle，或随后 Commit/Finalize 未完成 |
| R29b | 路径选择器取消的状态回流 | `ChooseSavePath` 返回空时仍调用 `EndClosingAttempt` 把 State 置 Idle | `Startup_ClosePathChooserCancel_KeepsRestoring` | State == Idle，或启动未继续 |
| R29c | 风险/草稿确认取消的状态回流 | 风险或草稿取消时调用 `EndClosingAttempt` 把 State 置 Idle | `Startup_CloseRiskCancel_KeepsRestoring` | State == Idle，或启动未继续 |

## 8. 实施顺序（9c 通过评审后）

1. **启动恢复**：状态机 + `FinalizeRestoredDocument` + 启动 E2E（S1–S6、保存/关闭、
   失败/部分恢复）。
2. **身份映射**：resolver API + 保存/打开侧映射 + raw occurrence + Relocate/UseNew/
   UseAsNew + SaveAs 测试。
3. **Viewports**：state 形状 + series 重建 + Plot 登记映射 + 延迟 Apply + 每 series
   状态 + codec + 往返/重挂载/隐藏测试。
4. **AutoSaver**：门闩 + 串行化 + §6.4 全部测试。
5. **收尾**：9b+9c 验收边界核对；四项延后写入实施台账，不得声称 §8 完整。

每步单独可测试；9c 完成前不得把 §8 完整、联动组、时间光标或共享证据列为已通过。
