# 第 9 批子 spec 9e：UDS 离线日志的工作区资源捕获与恢复

> **状态：已实施（2026-12-06 提交群 `c3339d60`～`033a8676` 完成离线资源指纹恢复与门禁）；原批准记录：已批准（2026-12-06，用户确认）。2026-12-28 按 main 核对回填。**
> 上游交接见 9d spec §3.9；9e 通过后才可声称「重启后 UDS 离线日志自动重新加载」。

## 1. 范围与非目标

### 1.1 范围

- **捕获**：保存工作区时，把 UDS 离线分析页正在使用的日志文件登记为 `resources[]` 条目与 `sessionBindings[]` 绑定（域 `UdsOffline`）。
- **视图状态**：为 `uds.logAnalysis` 新增视图状态编解码器，保存文件路径与五个分析输入（通道、请求 ID、响应 ID、扩展帧、功能寻址 ID）。
- **恢复**：打开工作区时按指纹定位文件、恢复视图状态、**在工作区恢复提交之后自动重新分析一次**，让报告与事务表回来。
- **失败可见**：文件缺失、内容变化、分析失败都必须有结构化出口，不得静默降级。

### 1.2 非目标 / 未认领

- **不持久化共享选中证据**（`sharedEvidence`、`TransactionIndex` 重绑定）：归 9f。
- **不把日志内容复制进 workspace 文件**：只存引用 + 指纹（沿用 9b 契约）。
- **不改变 `.tmtrace` bundle 格式**。
- **不为 partial 报告造资源/事务**：`IsPartial` 或无报告时不写资源与绑定。
- **不实现多实例 `uds.logAnalysis` 的独立恢复**：该视图与其它 UDS 视图共享同一个 `UdsLogAnalysisViewModel` 单例；多个实例的 state 按「后应用者生效」处理，本 spec 不承诺各自恢复。这是已知边界，不是缺陷。
- **不新增文件监听/自动重载**：文件在打开后变化不触发重新分析。

## 2. 现状（回源码核实）

- 9b 已有资源模型与恢复框架：`WorkspaceSourceDomain.UdsOffline` 已在枚举中（`src/PeakCan.Host.App/Workspace/Recovery/WorkspaceResourceDocument.cs:11`），文档校验要求该域资源存在（同文件 `:171-174`），但**没有生产 producer**。
- `WorkspaceRecoveryHost.CaptureLiveSourcesAsync` 目前只采集 TraceViewer 与 Replay（`WorkspaceRecoveryHost.cs:478-507`）。
- `InspectAsync` 只为 `TraceViewer` / `Replay` 的 Asc/Blf 绑定生成候选（`WorkspaceRecoveryHost.cs:124-147`）；`UdsOffline` 绑定因此永远 `Unresolved`。
- 视图状态编解码器目前只注册 `traceviewer`（`Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs:117`）；`IWorkspaceViewStateCodec` 定义见 `Workspace/Layout/WorkspaceViewStateCodec.cs:27-38`。
- `uds.logAnalysis` 的视图 typeId 见 `Workspace/Registry/WorkspaceViewCatalog.cs:228`；视图绑定 `shell.Uds.LogAnalysis` 单例。
- 分析页输入字段：`FilePath` / `RequestIdText` / `ResponseIdText` / `FunctionalIdText` / `ChannelText` / `IsExtended`（`ViewModels/Uds/UdsLogAnalysisViewModel.cs:141-162`）；报告冻结的地址为 `UdsOfflineReport.Address`（`PeakCan.Host.Core/Analysis/Uds/UdsOfflineAddress.cs:19-24`）。
- 视图状态 `Apply` 有两个生产调用点，且都在恢复提交之后：
  - 启动续体 S5 对 visible 视图重放状态（`Workspace/Layout/WorkspaceCoordinator.cs:2404-2427`）；
  - 视图物化时应用状态（`WorkspaceCoordinator.cs:2909-2914`）。
- 启动续体入口在 `AppShell.Workspace.cs:98-115`。
- 绑定身份分配：`WorkspaceBindingAssigner` 按域 + 指纹复用既有 persisted id，否则分配新 id，并把 live 源的 `Fingerprint` 写进 `sourceFingerprint`（`WorkspaceBindingAssigner.cs:98-129`）。

## 3. 设计

### 3.1 捕获：UDS 离线成为 live 源

新增一个窄接口，避免恢复宿主直接依赖整个 VM：

```csharp
/// <summary>把一个已完成的离线分析投影成工作区 live 源；没有可捕获报告时返回 null。</summary>
public interface IUdsOfflineLiveSourceProvider
{
    WorkspaceLiveSource? CreateLiveSource();
}
```

由 `UdsLogAnalysisViewModel`（或紧邻它的适配器）实现，条件与取值：

| 字段 | 值 |
|---|---|
| 条件 | `Report is { } r` 且 `r.SourcePath` 非空；否则返回 null |
| `Domain` | `WorkspaceSourceDomain.UdsOffline` |
| `ViewInstance` | `UdsOfflineEvidence.ViewInstanceId`（`"uds.logAnalysis"`） |
| `RuntimeSourceId` | `r.SourceId`（即指纹） |
| `BundleSourceId` | null |
| `Fingerprint` | `r.SourceId` |
| `Index` | 0（该域同时最多一个 live 源） |
| `DisplayName` | `Path.GetFileName(r.SourcePath)` |
| `SignalKey` | null |
| `Path` | `r.SourcePath`（绝对路径） |
| `ResourceId` | null（走路径派生资源，与 raw TraceViewer/Replay 一致） |

`WorkspaceRecoveryHost` 构造新增可选 provider 参数（null 时行为与今天一致，便于既有测试）；`CaptureLiveSourcesAsync` 在 Replay 之后追加该源。

**身份规则：** 资源身份与绑定身份一律用指纹，不用文件名、不用 `RuntimeSourceId` 之外的任何派生值。同一内容换路径仍是同一源；同一路径内容变化产生不同指纹（资源进入 `Changed`）。

### 3.2 视图状态：配置的唯一权威是 `report.Address`

新增 `UdsLogAnalysisWorkspaceCodec : IWorkspaceViewStateCodec`，在组合根以 `"uds.logAnalysis"` 注册（与 `traceviewer` 并列）。

`state` 形状（以 `originalState` 深拷贝为底，未知字段原样保留）：

```json
{
  "udsOffline": {
    "filePath": "C:\\logs\\150635_log.asc",
    "sourceFingerprint": "sha256:<64 hex>",
    "channel": 1,
    "requestId": 2016,
    "responseId": 2024,
    "isExtended": false,
    "functionalId": 2015
  }
}
```

- `Capture`：**只读 `Report.Address`、`Report.SourcePath` 与 `Report.SourceId`**，不读 `ChannelText` 等输入框。用户分析完修改输入框但没有重新分析时，输入框与报告配置不一致；以输入框落盘会在下次打开时恢复错误配置，并让指纹与报告对不上。`sourceFingerprint` 供恢复时判断「同一份文件已经分析过」，不能省略。`Report` 为 null 时移除 `udsOffline` 字段（不写半份配置），其余未知字段保留。
- `Apply`：解析 `udsOffline`；`filePath` 为空或数值越界时**不应用并抛给调用方**（协调器已有把 codec 异常记为失败视图的机制，禁止静默忽略）。应用时写入 `FilePath` 与显示文本：
  - `ChannelText` = `channel` 的十进制字符串；
  - `RequestIdText` / `ResponseIdText` / `FunctionalIdText` = 十六进制大写、至少 3 位（`X3`），`functionalId` 为 null 时置空；
  - `IsExtended` = 布尔值。
  然后调用 `vm.RestoreFromWorkspace(filePath, address, sourceFingerprint)`（见 3.4；同步发起、不等待分析完成）。
- `RemapPersistedSourceIds`：本 state 不含 persisted id，原样返回。

### 3.3 恢复：候选、定位与运行时身份

1. **候选**：`InspectAsync` 的 Asc/Blf 分支把 `UdsOffline` 加入域名过滤。候选的 `RuntimeSourceId` = **资源指纹**（不是资源 id）：
   ```csharp
   new WorkspaceLocatorCandidate(resource.Fingerprint!, null, resource.Fingerprint, i)
   ```
   资源指纹为空时不生成候选（保持 `Unresolved`，不得凭空发明身份）。
2. **定位**：沿用 `WorkspaceSourceLocator.Locate`，按 `sourceFingerprint` 唯一命中。指纹冲突或多候选时进入既有「需要用户选择」流程。
3. **staging**：`StageAsync` 新增 `UdsOffline` 分支（不加载文件、不复制内容）：
   - 资源未被用户 `Skip`，且资源状态为 `Ok` 或用户已对 `Changed` 资源做出决策 → `bindingRuntime[binding.Key] = 实际指纹`，并记入 `restoredResourceIds` / `restoredBindingKeys`；
   - 其余情况加入 `unresolved`，由启动完成状态暴露为「部分恢复」。
4. **内容变化**：资源 `Changed` 时**不得静默按新内容分析**。用户通过既有资源决策选择新文件后，重新计算该文件指纹，运行时 id 用新指纹；未决策前绑定保持 `Unresolved`。
5. **文件缺失**：绑定 `Unresolved`，视图打开时保留 `FilePath` 并显示缺失状态，不发起分析。

**运行时身份**：恢复成功后 `bindingRuntime` 的值必须等于该文件的 SHA-256 指纹，且等于重新分析后报告的 `SourceId`。这样 9f 的 `persistedSourceId → fingerprint` 映射与 9d 的 `SourceId = 指纹` 契约天然对齐。

### 3.4 自动重新分析：提交之后、一次且可观测

- 触发点只有两个，且都在恢复提交之后：启动 S5 的 visible 视图状态重放、后续视图物化时的状态应用（见 §2）。
- `UdsLogAnalysisViewModel` 新增同步方法 `Task? RestoreFromWorkspace(string filePath, UdsOfflineAddress address, string sourceFingerprint)`：
  1. 写入 `FilePath` 与输入文本（由 codec 完成）后调用本方法；
  2. 若当前 `Report?.SourceId` 已等于目标指纹（即同一份文件已分析过），**不再分析**，返回 null；
  3. 若 `IsBusy` 为真，不启动第二次分析，返回 null；当前分析继续（不排队、不取消）；
  4. 否则调用既有 `AnalyzeAsync()`，返回该 Task 供测试等待；codec 丢弃返回值。
- 失败出口：`AnalyzeAsync` 已把 `UdsOfflineLoadException` / 格式错误 / 取消写成 `Status`；本方法对外层未预期异常（分析器抛错等）**必须捕获并写入用户可见的 `Status`**（如「恢复分析失败：…」），同时不得重新抛出。这样 codec 的同步 `Apply` 即使丢弃 Task，也不会产生未观察异常或静默失败。协调器/壳不把单次分析失败升级为启动失败。
- 幂等：同一视图状态重复 `Apply` 且报告指纹已匹配时不重复分析。

### 3.5 与 9f 的接口

- `sessionBindings[]` 条目：`sourceDomain = "UdsOffline"`、`viewInstance = "uds.logAnalysis"`、`sourceFingerprint` = 指纹、`persistedSourceId` 由 9b 分配、`resourceId` 指向日志资源。
- 9f 的 `sharedEvidence.SourceId` 落盘用经 resolver 映射的 `persistedSourceId`；运行时证据的 `SourceId` 是指纹。9e 提供的 runtime 映射就是 `persistedSourceId → 指纹`。
- 9f 需要的分析配置**必须复用本 spec 的视图状态**（或读取同一 `report.Address`），不得另存第二份；否则两处漂移后重启重绑会用错配置。
- `TransactionIndex` 的序列化与坐标重绑定均归 9f；9e 只保证报告与分析页恢复。

## 4. 数据与身份规则

- 资源 `kind`：按扩展名 `asc` / `blf`（沿用 `WorkspaceLiveProjection.KindFromExtension`）。
- 路径：绝对路径；保存时按 9b 的 `WorkspaceResourcePaths.Normalize` 转相对/绝对并写 `pathKind`。
- 指纹格式：`sha256:<64 位小写十六进制>`，与 `WorkspaceFingerprint` / loader 完全同口径。
- 稳定身份：**指纹**。`persistedSourceId` 不是身份，只是 9b 分配的工作区句柄。
- 同一工作区同时最多一个 `UdsOffline` live 源；多个分析页实例共享同一 VM，状态后应用者生效（已知边界）。

## 5. 测试计划

### 5.1 捕获与身份

- `Save_Writes_UdsOffline_Resource_And_Binding`：有报告 → 资源 kind/path/fingerprint 正确，绑定域/视图/persisted id 正确。
- `Save_Without_Report_Writes_No_UdsOffline_Resource`。
- `Capture_Uses_Fingerprint_As_SourceId_Not_FileName`（R1）。
- `Capture_Uses_Report_SourcePath_Not_Input_Boxes`（R3，与 5.2 共用场景）。

### 5.2 视图状态

- `ViewState_Captures_Report_Address_Not_Input_Boxes`：分析后改输入框 → 保存 → state 仍是 `report.Address` 的值。
- `ViewState_Apply_Restores_File_And_Address`：Apply 后 `FilePath`、五个输入文本与 `IsExtended` 正确。
- `ViewState_Capture_Removes_Config_When_Report_Is_Null`。
- `ViewState_Apply_Rejects_Invalid_Config`：缺 `filePath` / 越界数值 → 异常上抛，由协调器记为失败视图。

### 5.3 恢复定位与 staging

- `Inspect_Creates_UdsOffline_Candidates_By_Fingerprint`：同类资源只按指纹命中；指纹缺失不生成候选。
- `Stage_Restores_UdsOffline_Binding_With_Fingerprint_RuntimeId`。
- `Missing_File_Leaves_UdsOffline_Binding_Unresolved`。
- `Changed_Resource_Requires_Decision_And_Does_Not_Auto_Analyze`。
- `UdsOffline_Restore_Does_Not_Touch_Trace_Or_Replay_Staging`（回归）。

### 5.4 自动分析

- `Restore_Analyzes_Once_When_Report_Missing`。
- `Restore_Does_Not_Reanalyze_When_Report_SourceId_Matches`。
- `Restore_Does_Not_Start_Second_Analysis_While_Busy`。
- `Restore_Load_Failure_Is_Written_To_Status`（加载失败 → 可见状态，不抛出）。
- `Restore_Unexpected_Exception_Is_Written_To_Status`（分析器抛错 → 可见状态，不产生未观察异常）。
- `Invisible_View_Analyzes_On_Materialization`。

### 5.5 回归

- TraceViewer / Replay 的保存投影与恢复用例全部保持绿（捕获追加不得改变它们）。

## 6. 反向验证（一行一个生产破坏，唯一锚点 + 精确行为断言）

| # | 注入的破坏 | 变红的测试 | 可观察差异 |
|---|---|---|---|
| R1 | 捕获把 `RuntimeSourceId` / `Fingerprint` 改成 `Path.GetFileName(path)` | `Capture_Uses_Fingerprint_As_SourceId_Not_FileName` | SourceId 不是 `sha256:` 指纹 |
| R2 | 捕获条件从不写 UdsOffline 源 | `Save_Writes_UdsOffline_Resource_And_Binding` | 资源/绑定缺失 |
| R3 | `Capture` 改读 `ChannelText` 等输入框 | `ViewState_Captures_Report_Address_Not_Input_Boxes` | state 与报告配置不一致 |
| R4 | `InspectAsync` 的 Asc/Blf 域名过滤不加 `UdsOffline` | `Inspect_Creates_UdsOffline_Candidates_By_Fingerprint` | 绑定 Unresolved |
| R5 | 候选的 `RuntimeSourceId` 用 `resource.Id` | `Stage_Restores_UdsOffline_Binding_With_Fingerprint_RuntimeId` | runtime id 不是指纹 |
| R6 | `Apply` 不写 `FilePath` / 输入 | `ViewState_Apply_Restores_File_And_Address` | 视图状态未恢复 |
| R7 | `RestoreFromWorkspaceAsync` 无条件重新分析 | `Restore_Does_Not_Reanalyze_When_Report_SourceId_Matches` | 分析次数 > 1 |
| R8 | `RestoreFromWorkspace` 吞掉分析异常 | `Restore_Load_Failure_Is_Written_To_Status` / `Restore_Unexpected_Exception_Is_Written_To_Status` | Status 无失败原因 |
| R9 | 文件缺失时仍发起分析 | `Missing_File_Leaves_UdsOffline_Binding_Unresolved` | 绑定 resolved / 分析被调用 |
| R10 | `Changed` 资源不决策、直接按新内容恢复 | `Changed_Resource_Requires_Decision_And_Does_Not_Auto_Analyze` | 无决策即分析 |

## 7. 验收边界

- 本 spec 通过只证明：UDS 离线日志能被工作区捕获、重启后按指纹定位、配置正确恢复、自动重新分析出报告、失败可见。
- **不等于**共享选中证据已持久化或重启后自动重绑定；那要 9f 通过。
- **不等于** `.tmtrace` bundle、TraceViewer 证据、时间光标或联动组获得覆盖。
- **不等于**多实例 `uds.logAnalysis` 各自恢复（共享 VM，已知边界）。
