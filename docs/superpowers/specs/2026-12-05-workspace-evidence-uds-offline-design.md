# 第 9 批子 spec 9d：UDS 离线文件驱动证据（发布器 + 定位器）

- 日期：2026-12-05
- 状态：**草案 R3，未批准，不得实施。**
- 上级：总 spec `2026-11-29-canoe-workspace-design.md` §7.1、§8.1、§8.3；
  9b `2026-12-03-workspace-resources-design.md` §1.2 解冻条件；
  9c `2026-12-03-workspace-viewports-startup-design.md` §1.2。
- 前置：9a/9b/9c 已合并到 main（HEAD `7d371961`）。
- 后续：9f（`sharedEvidence` / `timeCursor` / `linkGroups` / `followOptions` 持久化）
  依赖本 spec；9e（其余资源 producer，含 UDS 离线日志的 workspace 资源捕获/恢复）
  与本 spec 并行，但 **9f 的 UDS 成功重绑定验收依赖 9e**（见 §3.9）。
- 评审：R1 独立评审 5 Critical / 7 Important / 若干反向验证假绿，本 R2 逐条吸收。

## 1. 范围与非目标

### 1.1 范围

1. **UDS 离线源身份稳定化**：ASC/BLF 日志的**完整原始文件 SHA-256** 成为
   `UdsOfflineReport.SourceId`，替换当前的文件名。同一内容换路径仍是同一源；
   同一路径内容变化则是新源。
2. **文件驱动证据发布器**：UDS 离线页选中事务时，向 `WorkspaceContext` 发布
   `EvidenceOrigin.UdsOffline` 的证据，携带稳定源身份、事务序号与结论帧坐标。
3. **UDS 离线证据定位器**：`EvidenceLocator` 新增离线分支，按
   **结论帧坐标（主键）+ 事务序号（一致性校验）** 在 `UdsLogAnalysisViewModel`
   里选中事务并激活视图；失败必须有用户可见文案，**不得回退到 Trace 定位**。
4. **清空所有权契约**：发布者在本地选中变 null 时，只能清掉**自己发布且仍被
   context 持有**的证据；新增 UDS 发布者不得误清 Trace/Signal 的证据。
5. **离线失败/失效反馈**：UDS 离线 VM 与视图增加独立的 `LocateFailureText` /
   `EvidenceStaleText` 出口，定位失败与源失效不得写进无关的 Trace/Signal 页头。
6. **证据模型扩展**：`EvidenceOrigin` 增加 `UdsOffline`；`EvidenceRef` 增加
   可选的 `TransactionIndex`。既有 Trace/Signal/Uds 行为不变。

### 1.2 非目标 / 未认领

- **不把 `sharedEvidence` 写进 workspace**：序列化、保存投影、打开时重绑定归 9f。
- **不做 UDS 离线日志的 workspace 资源捕获/恢复**（视图重启后自动重新加载文件）：
  归 9e。本 spec 假定日志已由用户手动打开或由其他路径加载。
- **不支持部分报告中的事务证据**：`UdsOfflineAnalyzer.Partial` 固定返回
  `Transactions = Array.Empty<...>()`（`UdsOfflineAnalyzer.cs:150-175`），
  部分报告没有可发布/可定位的事务。9d 不为部分报告造事务；测试不得手工构造
  “带事务的 partial report”这种生产不可达状态。
- 不实现 `timeCursor`、`linkGroups`、`followOptions` 的任何语义。
- 不实现 TraceViewer 的共享证据发布/定位（TraceViewer 没有通用选中入口）。
- 不改变 `.tmtrace` bundle 格式，不把证据写入 bundle。
- 不改变 AI Handoff 的交互协议；只接受 `SourceId` 从文件名变为内容指纹、
  `ResourceFingerprint` 从 null 变为该指纹这两项身份修正（见 §3.8）。
- 不实现跨进程共享/锁文件。

## 2. 现状（回源码核实）

- `UdsLogAnalysisViewModel` 通过 `IUdsOfflineTraceLoader` 读取 ASC/BLF；
  `Report` 是唯一分析结果，`SelectedTransaction` 是当前选中事务，
  `TrySelectTransaction(int index)` 已实现「按序号选中并激活视图」，
  失败时返回 false（`UdsLogAnalysisViewModel.cs:825-835`）。
- `UdsOfflineReport.SourceId` 当前等于 `Path.GetFileName(path)`：
  VM 构造 `UdsOfflineAnalysisRequest` 时传入文件名
  （`UdsLogAnalysisViewModel.cs:895-900`）。同一文件换目录会被当成新源；
  不同目录的同名文件会被当成同一源。两者都会让证据身份错位。
- 部分报告（`IsPartial`）**没有事务**：`UdsOfflineAnalyzer.Partial` 固定
  `Transactions = Array.Empty<UdsOfflineTransaction>()`（`:150-175`），
  事务序号只在完整报告的 interpret 阶段生成（`:56-66`）。
- 事务序号 `Index` 是**本次分析按当前寻址/通道配置重新编号**的结果；
  同一文件更换通道、请求/响应/功能 ID 后会得到不同的事务集合与序号。
- `UdsOfflineSourceTracker` 用 `Report.SourceId` 维护 resolved/unresolved；
  AI Handoff 的 `HandoffCoordinator.CreateEvidence` 也用 `report.SourceId`，
  且当前 `resourceFingerprint` 传 null（`UdsLogAnalysisViewModel.cs:682-694`）。
- `EvidenceRef` 目前只有帧坐标/信号字段，没有事务序号；
  `EvidenceOrigin` 只有 `Trace` / `Signal` / `Uds` 三个值。
- `EvidenceLocator` 对 `Origin.Uds` 一律走 `LocateTrace`（定位到实时 Trace 行），
  没有离线分支（`EvidenceLocator.cs:140-155`）。
- 现有 `TraceSelectionPublisher` / `SignalSelectionPublisher` 在本地选中变 null 时
  **无条件** `ClearSelectedEvidence()`，不检查当前证据是否由自己发布
  （`TraceSelectionPublisher.cs:40-44`、`SignalSelectionPublisher.cs:36-40`）。
- UDS 离线 VM/视图没有 `LocateFailureText` / `EvidenceStaleText`；
  现有定位器把失败/失效文案写进 Trace/Signal 的页头（`EvidenceLocator.cs:194-227`）。
- `TrySelectTransaction` 先 `Presenter.TryPresent`，再 `RevealTransaction`；
  `RevealTransaction` 设置 `SelectedTransaction` 后触发 `LocateRequested`，
  视图侧直接调用 `ScrollIntoView`（`UdsLogAnalysisView.xaml.cs:46-50`），
  事件处理器抛异常时没有保护。
- AI Handoff 的锚点 `BuildUdsAnchor` 取**最终响应帧**，`ViewInstanceId = "uds.offline"`，
  `Origin = Uds`；只有 `Positive` / `Negative` 才返回锚点
  （`UdsLogAnalysisViewModel.cs:709-732`）。`EvidenceLinkResolver.ResolveUds`
  比较 `report.SourceId` 后直接调用 `TrySelectTransaction(index)`
  （`EvidenceLinkResolver.cs:100-120`）。

## 3. 设计

### 3.1 稳定源身份：完整原始文件 SHA-256

`UdsOfflineTraceLoadResult` 增加 `SourceFingerprint`：

```csharp
public sealed record UdsOfflineTraceLoadResult(
    IReadOnlyList<ReplayFrame> Frames,
    string Format,
    string SourceFingerprint);
```

规则：

- 格式固定为 `sha256:` + 64 位小写十六进制，**与 9b 的
  `WorkspaceFingerprint` / `Sha256WorkspaceContentHasher` 完全同口径**
  （`WorkspaceFingerprint.cs:18-56`）。
- 指纹覆盖**完整原始文件字节**，不是解析器实际读到的字节序列：
  BLF parser 会 seek、回退、跳对象（`BlfParser.cs:179-230`、`:293-308`），
  用“读取字节的 hashing wrapper”会漏掉被跳过的区域和尾部。
- 实现契约：在**同一个已打开的 stream** 上先流式 SHA-256，再 rewind，再 parse；
  任一步失败或取消都不返回结果，避免“指纹属于一次打开、帧属于另一次打开”。
  双遍读取 200MB 的成本可接受；不得用文件名/大小/首尾字节替代。
- 解析失败、超限、格式不支持时抛 `UdsOfflineLoadException`，
  **不返回半份结果、不回退文件名**。
- `SourcePath` 在进入加载与 request 前统一 `Path.GetFullPath` 规范化；
  加载、request、资源引用、展示使用同一规范化路径。非法路径结构化失败。
  这要求更新现有用 `"fake.asc"` 的测试（见 §5.5）。
- VM 构造 `UdsOfflineAnalysisRequest` 时把 `SourceId` 设为该指纹，
  `SourcePath` 为规范化绝对路径；界面展示用 `SourcePath`/文件名，不展示 `SourceId`
  （导出器已只读 `SourcePath`：`UdsOfflineReportWriter.cs:30,205`）。
- 同一内容换路径 → 同一 `SourceId`；同一路径内容变化 → 不同 `SourceId`。
- `UdsOfflineReport.SourceId` 随之为指纹；`UdsOfflineSourceTracker` 与 AI Handoff
  自动获得稳定身份，不新增字段。部分报告沿用同一指纹（但没有事务，见 §1.2）。
- 工作区侧（9e）把该指纹用作 `resources[].fingerprint`，并用 9e live source 的
  runtime source id 经内存 identity map 映射到 `persistedSourceId`；
  本 spec 不写盘。

### 3.2 证据模型扩展

```csharp
public enum EvidenceOrigin
{
    Trace,
    Signal,
    Uds,        // 实时 UDS 事务 → 定位到实时 Trace 行
    UdsOffline, // 离线 UDS 事务 → 定位到 UDS 离线报告事务
}

public sealed record EvidenceRef(
    string SourceId,
    ushort ChannelHandle,
    ulong TimestampMicroseconds,
    string ViewInstanceId,
    uint? FrameIdRaw = null,
    bool? FrameIsExtended = null,
    string? MessageName = null,
    string? SignalName = null,
    EvidenceOrigin Origin = EvidenceOrigin.Trace,
    int? TransactionIndex = null);
```

- `TransactionIndex` 追加在最后，既有构造点（含位置参数）源码兼容。
- `Origin == UdsOffline` 的不变量：
  - `SourceId` 必须是合法 `sha256:` 指纹（`WorkspaceFingerprint.IsValid`）；
  - `TransactionIndex` 非空且 `> 0`；
  - `ViewInstanceId == "uds.logAnalysis"`（单实例视图的固定实例 ID）；
  - 四个帧坐标（`ChannelHandle` / `TimestampMicroseconds` / `FrameIdRaw` /
    `FrameIsExtended`）必须齐全且来自同一条真实证据帧。
- **坐标规则**（发布器、定位器、AI 锚点共用同一 helper）：
  - 事务以 `Positive` / `Negative` 结束且有响应 → 取**最后一个响应的
    `FirstEvidenceIndex` 帧**（与现有 AI 锚点语义一致，是结论帧）；
  - 其余事务（`None` / `Suppressed` / 无响应）→ 取**请求的
    `FirstEvidenceIndex` 帧**（请求帧永远存在，是事务锚点）。
  - 找不到对应证据帧 → 该事务**不可发布**：发布器记 warning 并保持无选中，
    不构造缺坐标的证据。AI 锚点仍按既有语义对 `None`/`Suppressed` 返回 null
    （AI Handoff 只锚结论帧），两者用途不同，见 §3.8。
- 发布器与定位器共用 `UdsOfflineEvidence.CoordinateOf(report, tx)`；
  禁止两处各写一份坐标选择逻辑。
- 坐标是**定位主键**；`TransactionIndex` 只做一致性校验与多候选消歧。
  这样同一文件换分析配置后，序号变化不会把用户送到同序号的另一条事务。

### 3.3 发布器

新增 `UdsOfflineSelectionPublisher`（`Workspace/Context/`）：

```csharp
public sealed class UdsOfflineSelectionPublisher : IDisposable
{
    public UdsOfflineSelectionPublisher(
        WorkspaceContext context,
        UdsLogAnalysisViewModel vm,
        ILogger<UdsOfflineSelectionPublisher> logger);
}
```

行为：

| 事件 | 行为 |
|---|---|
| `SelectedTransaction` 变为非 null 且 `Report` 非 null 且事务属于当前报告且坐标合法 | 构造并发布 `EvidenceRef(Origin=UdsOffline, SourceId=report.SourceId, TransactionIndex=tx.Index, ViewInstanceId="uds.logAnalysis", 四个帧坐标)`；**即使源已 unresolved 也发布**（见下） |
| `SelectedTransaction` 变为 null | `ClearSelectedEvidenceIfOwned(_lastPublishedEvidence)` |
| `Report` 变为 null（分析开始/失败/取消） | `ClearSelectedEvidenceIfOwned(_lastPublishedEvidence)` |
| 本地出现新选中但不可发布（partial / 无报告 / 事务不在当前报告 / 坐标非法 / `Index <= 0`） | `ClearSelectedEvidenceIfOwned(_lastPublishedEvidence)` + `LogWarning`；**不得让 context 继续指向旧事务** |

- **源 unresolved 时仍发布**：现有全局契约是「源失效后用户仍可选中它的帧，
  那条选中就是当前证据，只是定位器不跟随」（`WorkspaceContext.cs:148-160`）。
  UDS 离线不得给这条契约开相反的特例；发布后由定位器显示 stale 横幅、不定位。

- **订阅 `SelectedTransaction` 与 `Report`，但发布只由 `SelectedTransaction` 驱动**：
  `Report` 变化只用于清空（`Report = null` 时清自己发布的证据），
  **永不因 `Report` 变化发布**；源生命周期由 `UdsOfflineSourceTracker` 独占，
  避免两个订阅者对 `Report` 的处理顺序产生“刚选中就 stale”的竞态。
- 记录 `_lastPublishedEvidence`（发布出去的那个 `EvidenceRef` 实例）；
  清空只清自己发布且仍被 context 持有的证据（§3.4）。
- 不自行去重：定位器写入选中时由 `WorkspaceContext.SuppressBroadcast` 丢弃发布。
- 部分报告没有事务（§1.2），因此上表“部分报告不发布”是自然结果，
  不构造测试不可达的 partial 事务。
- `Dispose` 退订；释放后再触发属性变化不得发布。
- 线程：UI 线程（`SelectedTransaction` 由 DataGrid 选中驱动）。

### 3.4 清空所有权契约（跨发布者）

`WorkspaceContext` 增加：

```csharp
/// <summary>
/// 仅当当前证据就是 ownerPublished 这个实例时清空。
/// 用引用相等，不用 SourceId：Trace 与 Signal 共用同一个实时会话 SourceId，
/// 只比 SourceId 无法区分谁发布的证据。
/// </summary>
public void ClearSelectedEvidenceIfOwned(EvidenceRef? ownerPublished)
{
    if (ownerPublished is null) return;
    if (!ReferenceEquals(SelectedEvidence, ownerPublished)) return;
    ClearSelectedEvidence();
}
```

- `TraceSelectionPublisher`、`SignalSelectionPublisher`、`UdsOfflineSelectionPublisher`
  在本地选中变 null 时改为调用 `ClearSelectedEvidenceIfOwned(_lastPublishedEvidence)`。
- 三个发布者都记录自己最后发布出去的那个 `EvidenceRef` 实例；`Publish` 保存的是
  同一引用，因此引用相等是精确的所有权判据。
- 现有“Trace 清空会连带清掉 Signal 证据”的行为被有意收紧：清空只作用于
  自己发布的证据；跨视图的“全部清空”只保留给定位器的 null 分支
  （它同时清 Trace/Signal/UDS 的选中，见 §3.5）。
- 增加联合 fixture：Trace、Signal、UDSOffline 的 VM 各自有本地选中；
  任一方清空只清自己在 context 里的证据。Trace 与 Signal 必须使用**同一个**
  实时 `SourceId` 才能证明不是按 SourceId 误清。context 同一时刻只有一份
  `SelectedEvidence`，因此“三方同时有证据”指三个 VM 的本地状态，
  不是 context 同时持有三份。

### 3.5 定位器

`EvidenceLocator` 的多实例构造器增加可选参数（追加在最后，既有调用零改动）：

```csharp
public EvidenceLocator(
    WorkspaceContext context,
    Func<string, TraceViewModel?> resolveTrace,
    Func<IReadOnlyList<string>> traceInstanceIds,
    Func<string?> activeViewInstanceId,
    SignalViewModel signal,
    Func<string, bool>? activateTraceInstance = null,
    UdsLogAnalysisViewModel? udsOffline = null)
```

`OnSelectedEvidenceChanged` 的 `switch` 增加：

```csharp
case EvidenceOrigin.UdsOffline:
    LocateUdsOffline(evidence);
    return;
```

`LocateUdsOffline` 规则（按顺序判定，先命中先返回）：

| 条件 | 结果文案 |
|---|---|
| `_udsOffline is null`（未接线） | `UDS 离线视图不可用，无法定位` |
| `_udsOffline.Report is null` | `UDS 离线报告尚未加载，无法定位` |
| 证据不满足 §3.2 不变量（指纹非法/缺坐标/`Index <= 0`） | `证据格式无效，无法定位` |
| `report.SourceId != evidence.SourceId` | `当前 UDS 离线报告与证据来源不一致（文件已更换），无法定位` |
| 按四个坐标找不到事务 | `目标事务不在当前 UDS 离线报告中（文件已变化或报告不完整）` |
| 多个坐标候选且 `TransactionIndex` 不能唯一消歧 | `证据与当前报告不一致（存在多条候选事务），无法定位` |
| 坐标候选的事务与 `TransactionIndex` 不一致 | `证据序号与当前报告不一致（分析配置已变化），无法定位` |
| `TrySelectTransaction(tx.Index)` 返回 false | `无法激活 UDS 离线视图（可能已被关闭或布局正在重建）` |
| `LocateRequested` 滚动处理器抛异常 | `无法滚动到目标事务（视图异常），无法定位` |
| 成功 | 清空失败文案 |

- 坐标匹配：遍历 `report.Transactions`，用 `UdsOfflineEvidence.CoordinateOf`
  取出每个事务的锚点帧，与证据四坐标逐一比较（Channel、Timestamp 微秒、
  FrameIdRaw、FrameIsExtended）。`TimestampMicroseconds` 用
  `(ulong)Math.Round(frame.Timestamp * 1_000_000.0)` 与发布器同一口径。
- 选中调用包在 `_context.SuppressBroadcast(() => ...)` 里，防止发布器回环。
- **不得回退到 Trace**：离线证据与实时域不互通。
- 源级 unresolved 沿用既有前置分支：只显示失效提示，不定位、不清证据。
- 清空选中（evidence == null）沿用既有逻辑，并**同时清 UDS 离线选中**
  （`_udsOffline.SelectedTransaction = null`），否则 context 已无证据、
  UDS 页还高亮一行。清空路径同样包在抑制块里。
- 失败/失效文案写到 **UDS 离线 VM 自己的字段**，不写 Trace/Signal 页头：
  `ReportFailure`/`ReportStale` 增加 `UdsOffline` 分支，`ClearFailure`/`ClearStale`
  同步清理 UDS 字段（见 §3.6）。
- **选中提交与滚动的顺序（事务性）**：`TrySelectTransaction` 必须先
  `Presenter.TryPresent` → 记住当前 `FilterText` → 必要时清筛选 →
  调用 `LocateRequested` 滚动 → **滚动成功后**才写 `SelectedTransaction`。
  滚动处理器抛异常时：捕获、恢复原 `FilterText`、不写 `SelectedTransaction`、
  不发布共享证据、返回 false。这样失败不会留下“后台选中 + 共享证据已更新”
  的假状态。该保护落在 VM 方法内，定位器与 AI 回跳共用。
- 新增 `EvidenceLocator.TryLocateUdsOffline(EvidenceRef evidence, out string? failure)`：
  与 `LocateUdsOffline` 共用坐标匹配、源校验、序号校验与 `TrySelectTransaction`；
  供 AI 证据链接回跳使用（§3.8）。**该方法本身不抑制发布**：AI 回跳成功后，
  用户已跳到该事务，共享上下文应跟随。正常联动路径的 `LocateUdsOffline`
  在 `SuppressBroadcast` 内调用它，避免回环。失败时写 UDS VM 的
  `LocateFailureText`。

### 3.6 离线失败/失效反馈

- `UdsLogAnalysisViewModel` 增加：
  - `LocateFailureText`：本次定位失败原因（帧级/行级），成功或清空选中时清空；
  - `EvidenceStaleText`：源失效提示，源恢复或选中清空时清空。
- `UdsLogAnalysisView.xaml` 增加两条横幅，绑定方式与
  `TraceView.xaml` / `SignalDataView.xaml` 相同（`NonEmptyStringToVis` +
  `WarnText`）。
- 文案来源：
  - `ReportFailure(reason, target: UdsOffline)` → 写 UDS VM 的 `LocateFailureText`；
  - `ReportStale(reason, target: UdsOffline)` → 写 UDS VM 的 `EvidenceStaleText`；
  - `ClearFailure`/`ClearStale` 同时清 UDS 字段。
- 现有 Trace/Signal 文案不变；离线失败不得污染它们。
- 测试必须断言**用户可见字段**（VM 属性），不能只断言 `LastLocateFailure` 传参。

### 3.7 组合根接线

`AppShell.InitializeDockShell`：

- 先构造 `_udsOfflineSourceTracker`（既有顺序），再构造
  `_udsOfflinePublisher`；publisher 订阅 `SelectedTransaction` 与 `Report`
  （Report 只用于清空，不发布，见 §3.3），不依赖订阅顺序。
- `EvidenceLocator` 构造时传入 `UdsLogAnalysis` 的 VM。
- `_udsOfflinePublisher` 与 `_udsOfflineSourceTracker` 一同在壳释放时 Dispose。
- 测试构造路径可以传 null（既有测试零改动）；此时离线定位明确失败，
  不静默落到 Trace。

### 3.8 AI Handoff 对齐

- `HandoffCoordinator.CreateEvidence` 的 `SourceId` 现在是指纹；
  `BuildId` 自动获得稳定身份（同一事务换路径仍是同一 ID）。
- `UdsLogAnalysisViewModel.InterpretSelected` 把 `resourceFingerprint` 从 null
  改为 `report.SourceId`（`HandoffEvidence` 的类型文档要求离线文件 SHA-256）。
- `BuildUdsAnchor` 仍只锚结论帧（`Positive`/`Negative` 的最终响应帧），但坐标
  升级为与共享证据同一套：`Origin = UdsOffline`、`ViewInstanceId = "uds.logAnalysis"`、
  `TransactionIndex = tx.Index`、四个帧坐标齐全。`None`/`Suppressed` 仍返回 null
  （AI Handoff 只锚结论帧）。
- `EvidenceLinkResolver.ResolveUds` 不再按 `TransactionIndex` 直接选中：
  - `evidence.Anchor` 非 null → `_locator.TryLocateUdsOffline(anchor, out failure)`，
    与共享证据共用坐标 + 序号校验；
  - `evidence.Anchor` 为 null → 明确失败
    `该 AI 证据没有可定位的结论帧（离线报告只锚最终响应）`；
  - **禁止 index-only 回退**：同一指纹重新分析、配置变化后，旧 index 可能指向
    另一条事务；坐标不一致必须失败，不能猜。
- AI 回跳成功会触发新发布器，把共享证据更新为同一事务的 `UdsOffline` 证据。
  这是**有意行为**：用户已经跳到该事务，共享上下文应跟随；AI 快照本身不可变。
  测试断言快照不变、context 更新、无回环。
- 现有 `EvidenceLinkResolverTests`、`UdsLogHandoffTests` 中断言文件名 `SourceId`
  或固定 `EvidenceId` 的用例必须更新为指纹（见 §5.5）；新增“同指纹不同配置
  重分析后旧 AI 链接明确失败”的用例。

### 3.9 与 9e / 9f 的接口

- **9e（资源 producer）**：UDS 离线 live source 使用
  `Domain = WorkspaceSourceDomain.UdsOffline`、`RuntimeSourceId = report.SourceId`、
  `Fingerprint = report.SourceId`、`Path = report.SourcePath`；
  资源 kind 按扩展名 `Asc` / `Blf`。9e 不得再用文件名。
- **9f（持久化）**：
  - 序列化 `EvidenceRef` 时包含 `TransactionIndex` 与 `Origin=UdsOffline`；
  - `sharedEvidence.SourceId` 落盘的是经 resolver 映射后的 `persistedSourceId`；
    运行时指纹不直接写进 `sharedEvidence`。资源/binding 的 locator 指纹仍按
    9b 规则落盘（`resources[].fingerprint`）。
  - **必须同时持久化 UDS 离线分析配置，且以报告内冻结的
    `report.Address` 为唯一权威**：`UdsOfflineAddress` 的
    `Channel` / `RequestId` / `ResponseId` / `IsExtended` / `FunctionalId`
    （`UdsOfflineAddress.cs:19-24`）。不得读 VM 当前的 `ChannelText` 等五个输入框：
    用户可以在分析后修改输入但不重新分析，此时输入框与报告配置不一致，
    保存后会恢复错误配置。
  - 打开时：资源就绪 → 用持久化配置重新分析 → 报告提交后按证据坐标重绑定；
    源未就绪时保留证据为 pending，不广播空证据、不误报定位成功；
  - **9f 的 UDS 成功重绑定验收依赖 9e**：没有 9e 的 runtime 映射，
    `persistedSourceId → fingerprint` 无法解析。9d 只验收“同进程、同报告”的
    发布与定位。
- 本 spec 不依赖 9e/9f 的代码；三者通过“指纹 = SourceId”“坐标 = 主键”
  两个契约衔接。

## 4. 数据与身份规则

| 项 | 规则 |
|---|---|
| 指纹格式 | `sha256:` + 64 位小写十六进制，与 9b 完全一致 |
| 指纹输入 | 完整原始文件字节；同一 stream 先 hash 再 rewind 再 parse |
| `SourcePath` | `Path.GetFullPath` 规范化绝对路径；非法路径结构化失败 |
| `UdsOfflineReport.SourceId` | 指纹；不是文件名、不是 GUID |
| `EvidenceRef.SourceId`（UdsOffline） | 同上 |
| 坐标 | 结论帧（最终响应）优先；否则请求帧；四个字段齐全 |
| `EvidenceRef.TransactionIndex` | 一致性校验与多候选消歧，不是唯一主键 |
| `EvidenceRef.ViewInstanceId` | 固定 `"uds.logAnalysis"` |
| 运行时 GUID | 不进入证据、不进入工作区 |
| 部分报告 | 无事务；不发布、不定位 |
| 分析配置 | 9f 持久化 `report.Address` 的五个冻结值；不得读 VM 当前输入框 |
| 坐标转换 | 秒 × 1e6 四舍五入；NaN/负数/溢出视为非法坐标，不可发布 |

## 5. 测试计划

### 5.1 加载与身份

- `Load_Returns_Full_File_Sha256_Matching_WorkspaceHasher`：与
  `Sha256WorkspaceContentHasher.ComputeAsync` 结果完全一致。
- `Load_Returns_Content_Fingerprint_Stable_Across_Paths`：同一内容两个路径，指纹相同。
- `Load_Changed_Content_Changes_Fingerprint`：追加一帧后指纹不同。
- `Load_Blf_Skipped_Or_Tail_Bytes_Change_Fingerprint`：BLF 中被 parser seek 跳过的
  区域或尾部变化必须改变指纹（防 hashing wrapper 假绿）。
- `Load_Failure_Produces_No_Report_And_No_Fingerprint`：缺失/超限/格式不支持。
- `Analyze_Report_SourceId_Is_Fingerprint_Not_FileName`。
- `Analyze_Uses_Normalized_Absolute_SourcePath`。

### 5.2 发布器

- `Publish_SelectedTransaction_Uses_Report_SourceId_Coordinates_And_Index`
- `Publish_Clears_When_Selection_Cleared_Only_If_Owned`
- `Publish_Does_Not_Fabricate_Without_Report`
- `Publish_Partial_Report_Has_No_Transactions_And_Publishes_Nothing`
- `Publish_Disposed_Does_Not_Publish`
- `Publish_Invalid_Coordinates_Logs_And_Does_Not_Publish`
- `Publish_Unpublishable_New_Selection_Clears_Own_Previous_Evidence`
- `Publish_Unresolved_Source_Publishes_But_Locator_Shows_Stale`

### 5.3 清空所有权

- `Clear_TraceSelection_Does_Not_Clear_Signal_Or_UdsOffline_Evidence`
  （Trace 与 Signal 必须使用**同一个**实时 `SourceId`，证明不是按 SourceId 误清）
- `Clear_SignalSelection_Does_Not_Clear_Trace_Or_UdsOffline_Evidence`
  （同上，同一实时 `SourceId`）
- `Clear_UdsOfflineSelection_Does_Not_Clear_Trace_Or_Signal_Evidence`
- `Locator_ClearAll_Clears_Trace_Signal_And_UdsOffline_Exactly_Once`

### 5.4 定位器

- `Locate_Offline_Evidence_Selects_Transaction_By_Coordinates`
- `Locate_Offline_Evidence_Uses_Index_To_Disambiguate_Duplicate_Coordinates`
- `Locate_Offline_Evidence_Rejects_Index_Coordinate_Mismatch`
- `Locate_Offline_Evidence_Rejects_Source_Mismatch`
- `Locate_Offline_Evidence_Rejects_Missing_Transaction`
- `Locate_Offline_Evidence_Rejects_Invalid_Evidence_Format`
- `Locate_Offline_Evidence_Never_Falls_Back_To_Trace`
- `Locate_Offline_Evidence_Presentation_Failure_Reports_And_Does_Not_Select`
- `Locate_Offline_Evidence_Scroll_Handler_Throws_Reports_And_Does_Not_Claim_Success`
- `Locate_Offline_Evidence_Scroll_Exception_Does_Not_Commit_Selection`
  （fixture 预置非空旧选中、旧 context 证据、非空筛选；
  `SelectedTransaction` 保持旧值、context 证据不变、原筛选恢复）
- `Locate_Offline_Evidence_Unresolved_Source_Writes_Stale_To_Uds_Vm`
- `Locate_Offline_Evidence_Clears_Uds_Selection_On_EvidenceClear`
- `Locate_Offline_Evidence_Does_Not_Republish`（context 仍持有原证据，
  无第二次广播；Trace/Signal 的本地选中未被清。context 只有一份证据）
- `AI_Link_Without_Anchor_Fails_Explicitly`
- `AI_Link_Rejects_Old_Index_When_Coordinates_Differ`
- `AI_Link_Updates_Shared_Evidence_Without_Republish_Loop`

### 5.5 组合根与迁移

- `Shell_OfflineSelection_Publishes_And_Locates_Through_Production_Wiring`
  （真实 `AppShell` + `UdsLogAnalysis` 的选中/定位/Dispose）。
- `Shell_Disposed_OfflinePublisher_Stops_Publishing`。
- 迁移策略：所有 fake `IUdsOfflineTraceLoader` 返回合法 `sha256:` 指纹；
  涉及 `SourceId` 的用例使用互异合法指纹，不再用 `"A.asc"` / `"B.asc"`。
  受影响文件至少包括 `UdsLogHandoffTests`、`UdsTransactionRevealTests`、
  `UdsOfflineSourceTrackerTests`、`EvidenceLinkResolverTests`、
  `UdsLogAnalysisViewModelTests`。
- `UdsOfflineSourceTracker_Same_Content_Different_Path_Stays_Resolved`。
- `UdsOfflineSourceTracker_Changed_Content_Marks_Old_Source_Unresolved`。

## 6. 反向验证（一行一个生产破坏，唯一锚点 + 精确行为断言）

| 行 | 注入（唯一生产锚点） | 测试 | 行为 RED |
|---|---|---|---|
| R1 | VM 构造请求时把 `SourceId` 改回 `Path.GetFileName(path)` | `Analyze_Report_SourceId_Is_Fingerprint_Not_FileName` | `SourceId` 不以 `sha256:` 开头 |
| R2 | 加载器用 `length + extension` 拼假指纹 | `Load_Returns_Full_File_Sha256_Matching_WorkspaceHasher` | 与生产 hasher 结果不等 |
| R3 | 加载器只 hash parser 读到的字节（hashing wrapper） | `Load_Blf_Skipped_Or_Tail_Bytes_Change_Fingerprint` | 改动尾部后指纹不变 |
| R4 | 发布器在没有 `Report` 时仍构造证据 | `Publish_Does_Not_Fabricate_Without_Report` | context 出现 `UdsOffline` 证据 |
| R5 | 发布器把 `TransactionIndex` 写成 `tx.Index + 1` | `Publish_SelectedTransaction_Uses_Report_SourceId_Coordinates_And_Index` | 证据序号与选中事务不一致 |
| R6 | 发布器对 `Positive`/`Negative` 事务改用请求帧而非最终响应帧 | 同上（fixture 必须含最终响应帧） | 坐标与最终响应帧不一致 |
| R7 | 定位器把 `UdsOffline` 分派给 `LocateTrace` | `Locate_Offline_Evidence_Never_Falls_Back_To_Trace` | UDS 事务未被选中，且 Trace 失败文案出现 |
| R8 | 定位器删除坐标匹配，直接按 `TransactionIndex` 选中 | `Locate_Offline_Evidence_Rejects_Index_Coordinate_Mismatch` | 序号一致但坐标不同的证据被错误选中 |
| R9 | 定位器删除“坐标找不到”分支并回退按 index 选中 | `Locate_Offline_Evidence_Rejects_Missing_Transaction` | 断言：无选中、未调用 presenter、文案精确等于 `目标事务不在当前 UDS 离线报告中（文件已变化或报告不完整）` |
| R10 | 定位器删除 `SuppressBroadcast` 包裹 | `Locate_Offline_Evidence_Does_Not_Republish` | 断言：广播恰好一次、context 仍是原 `UdsOffline` 证据；Trace/Signal 的**本地选中**保持（其发布者未被触发）。context 只有一份 `SelectedEvidence`，不得写成同时持有三份 |
| R11 | `TrySelectTransaction` 在 presenter 失败时仍选中 | `Locate_Offline_Evidence_Presentation_Failure_Reports_And_Does_Not_Select` | 后台选中但视图未激活 |
| R12 | `TrySelectTransaction` → `RevealTransaction` 的新顺序不捕获 `LocateRequested` 异常 | `Locate_Offline_Evidence_Scroll_Exception_Does_Not_Commit_Selection`（fixture 预置非空旧选中、旧 context 证据、非空筛选） | 异常穿透或返回 true；断言 `SelectedTransaction` 保持旧值、context 证据不变、筛选恢复 |
| R13a | `TraceSelectionPublisher` 清空改为无条件 `ClearSelectedEvidence()` | `Clear_TraceSelection_Does_Not_Clear_Signal_Or_UdsOffline_Evidence`（Trace/Signal 同一实时 SourceId） | Signal 证据被误清 |
| R13b | `SignalSelectionPublisher` 清空改为无条件 `ClearSelectedEvidence()` | `Clear_SignalSelection_Does_Not_Clear_Trace_Or_UdsOffline_Evidence`（同一实时 SourceId） | Trace 证据被误清 |
| R13c | `UdsOfflineSelectionPublisher` 清空改为无条件 `ClearSelectedEvidence()` | `Clear_UdsOfflineSelection_Does_Not_Clear_Trace_Or_Signal_Evidence` | Trace/Signal 证据被误清 |
| R14 | 定位器清空时不置 `_udsOffline.SelectedTransaction = null` | `Locate_Offline_Evidence_Clears_Uds_Selection_On_EvidenceClear` | UDS 页仍高亮 |
| R15 | 组合根删除 `_udsOfflinePublisher` 构造 | `Shell_OfflineSelection_Publishes_And_Locates_Through_Production_Wiring` | 选中后 context 无证据 |
| R16 | 组合根不 Dispose publisher | `Shell_Disposed_OfflinePublisher_Stops_Publishing` | 壳释放后仍发布 |
| R17 | 不可发布的新选中不清自有旧证据 | `Publish_Unpublishable_New_Selection_Clears_Own_Previous_Evidence` | context 仍指向旧事务 |
| R18 | 源 unresolved 时发布器拒绝发布 | `Publish_Unresolved_Source_Publishes_But_Locator_Shows_Stale` | 选中后 context 无证据（违反全局契约） |
| R19 | AI 回跳仍按 `TransactionIndex` 直接选中 | `AI_Link_Rejects_Old_Index_When_Coordinates_Differ` | 同指纹不同配置下选中错误事务 |

## 7. 验收边界

- 本 spec 通过只证明：UDS 离线证据有稳定文件身份、能发布、能在同一份报告中
  按坐标 + 序号定位、失败/失效对用户可见、清空不误伤其他视图。
- **不等于** `sharedEvidence` 已持久化，也不等于重启后自动恢复。
- 9f 通过后才可声称“工作区能记住 UDS 离线选中”；9e 通过后才可声称
  “重启后 UDS 日志自动重新加载”。**9f 的 UDS 成功重绑定验收依赖 9e。**
- 不得把本 spec 的测试当作 TraceViewer 证据、时间光标或联动组的覆盖。

## 8. 评审记录

- R1（2026-12-05）：独立评审 Needs rework，5 Critical / 7 Important /
  反向验证假绿若干；本 R2 逐条吸收：
  - partial 报告无事务 → 删除 partial 发布条款；
  - 清空所有权 → 新增 `ClearSelectedEvidenceIfOwned` 并覆盖三个发布者；
  - 失败/失效无 UI 出口 → 新增 UDS VM 字段与视图横幅；
  - 订阅顺序竞态 → 发布器只订阅 `SelectedTransaction`；
  - index 跨配置不稳定 → 坐标为主键、index 只做校验/消歧；
  - 指纹口径 → 完整原始文件、与 9b hasher 同口径、同一 stream hash→rewind→parse；
  - SourcePath → 规范化为绝对路径；
  - 9f 依赖 → 明确 9f 的 UDS 成功重绑定依赖 9e，并要求持久化分析配置；
  - AI Handoff 连带 → 明确 `ResourceFingerprint`、`EvidenceId`、测试迁移；
  - 不变量校验 → 发布器/定位器统一校验；
  - 坐标与滚动异常 → 明确结论帧/请求帧规则与异常边界；
  - 反向验证 → R7/R8/R9/R10/R13 改为精确行为断言，新增组合根与 BLF 尾部行。
- R2（2026-12-05）：scoped 复核仍 Needs rework，5 项 PARTIAL / 新 Critical 1 /
  Important 5；本 R3 吸收：
  - 清空所有权只比 SourceId（Trace/Signal 共用同一实时 SourceId）→ 改为
    `ClearSelectedEvidenceIfOwned(EvidenceRef)` 引用相等；
  - §3.3 与 §3.7 订阅规则矛盾、不可发布的新选中留下旧证据 → 统一为
    “Report 只清空不发布”，不可发布时 owned-clear；
  - “unresolved 不发布”违反全局契约 → 改为仍发布、定位器显示 stale 不定位；
  - AI 回跳 index-only 在重分析后会选错 → 改为坐标 + index 校验，无锚点明确失败；
  - 9f 读 VM 五个输入框会拿到漂移配置 → 改为持久化 `report.Address` 冻结值；
  - 滚动异常只 catch 会留下后台选中 → 改为先滚动、成功后才提交选中；
  - 反向验证 R6/R9/R10/R13 精确化，新增 R17–R19。
- R3（2026-12-05）：最后一轮 scoped 复核结论 **Ready**（本轮范围）；
  无新 Critical/Important；仅要求 R10/R12 的 fixture 措辞收紧（context 只有一份
  证据；滚动用例预置旧选中/旧证据/非空筛选），已在 R3 正文落实。
