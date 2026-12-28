# PeakCan UDS 正确性修复与可信刷写闭环设计

- 日期：2026-11-27
- 状态：已实施（Phase 1 正确性、Phase 2 刷写信任闭环、Phase 3 DTC 深读均已落地，merge `5e379c1d` 及 `4b992751` / `95a1db89` 等；计划见 `2026-11-27-peakcan-uds-phase1-correctness.md` / `phase2-flash-trust-loop.md` / `2026-11-28-peakcan-uds-phase3-dtc-deep-read.md`；2026-12-28 按 main 核对回填。原状态：待实施）
- 适用仓库：`peakcan-host`
- 关联：本文档替代口头设计；实施计划由 `writing-plans` 另出。

## 1. 背景

当前 UDS 模块已有刷写步骤编排、进度条、DTC 面板和离线分析，但静态核对发现四类会直接影响刷写或诊断正确性的缺陷，另有刷写闭环与 DTC 可读性上的明显缺口：

1. `UdsWindow` 把 `Unloaded` 绑到停止刷写，而非 `Closed`，非关窗事件可能中止在途刷写。
2. `TransferDataAsync` 丢弃 ECU 响应，不校验块序号回显。
3. 刷写步骤的 DTC 枚举把 0x19 子功能与 0x14 服务混在一起，且实际发出的清除报文多一个字节。
4. 只读 DID 仍可点击写入，后台也不校验只读、空值和长度。
5. DTC 面板读取响应解析从错误偏移开始，当前会把子功能回显和 availability mask 当成 DTC。

目标：先修正确性，再补刷写可信闭环，最后增强 DTC 可读性。不改变产品定位，不新增与 UDS 无关的功能面。

## 2. 范围

### 2.1 纳入

- 阶段 1：上述五条正确性缺陷。
- 阶段 2：启动前检查、运行中配置冻结、当前/失败步骤显示、刷写报告导出。
- 阶段 3：DTC 状态位中文解释、掩码筛选、快照/扩展数据读取、清除后重读、ECU 结果与 ODX 目录分离、主诊断 Manual key 复用。

### 2.2 不纳入

- UDS 离线分析链路、ISO-TP 传输层、非 UDS 面板。
- 方向二中的 OEM DLL 主诊断复用：因涉及副栈 DLL 生命周期，单列为阶段 3 的独立子项，本文只给约束，不给实现细节。
- 后续专项：`RoutineControl` 回显校验、`WriteDataByIdentifier` 回显校验、`Erase` 正响应语义。本文只记录，不实现。

## 3. 现状事实（用于实施定位）

| 事实 | 位置 |
|---|---|
| `Unloaded` 订阅并调用 `OnWindowUnloaded` | `src/PeakCan.Host.App/Windows/UdsWindow.xaml.cs:44-50`、`:124-140` |
| `Unloaded` 链路会 `Cancel()` 在途刷写 | `src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashPanelViewModel.cs:1056-1070` |
| `TransferDataAsync` 丢弃响应 | `src/PeakCan.Host.Core/Uds/UdsClient/TransferFlow.cs:178-185` |
| 0x36 两处调用 | `src/PeakCan.Host.Core/Uds/FlashPipeline/PipelineExecutor.cs:460`、`:518` |
| 混用 DTC 枚举 | `src/PeakCan.Host.Core/Uds/DtcControlSubFunction.cs:7-56` |
| 错误报文构造 | `src/PeakCan.Host.Core/Uds/UdsClient/TransferFlow.cs:59-67` |
| 清除报文正确实现 | `src/PeakCan.Host.Core/Uds/UdsClient/DataIOFlow.cs:62-69` |
| DID 写入按钮无禁用 | `src/PeakCan.Host.App/Windows/UdsWindow.xaml:142-146` |
| DID 写入无校验 | `src/PeakCan.Host.App/ViewModels/Uds/DidPanelViewModel.cs:144-181` |
| DTC 解析偏移错误 | `src/PeakCan.Host.App/ViewModels/Uds/DtcPanelViewModel.cs:55-68` |
| HIL DTC 解析从索引 1、只取 2 字节 | `src/PeakCan.Host.Core/Uds/UdsSessionAdapter.cs:217-229` |
| `DtcInfo.Code` 为 `ushort` | `src/PeakCan.Host.Core/HIL/Contracts/DtcInfo.cs:8` |
| profile 枚举按数字序列化 | `src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashProfile.cs:78-82` |
| `DtcControl` ordinal 为 10 | `src/PeakCan.Host.Core/Uds/FlashPipeline/FlashStepKind.cs:11-61` |
| same-addressing 仅 DLL 受限 | `src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashPanelViewModel.cs:367-403` |
| Manual 同寻址测试允许通过 | `tests/PeakCan.Host.App.Tests/ViewModels/Uds/FlashPipeline/FlashPanelViewModelTests.cs:350-358` |
| 运行中直读可变 profile | `FlashPanelViewModel.cs:488-501`、`:903-944`、`:1010-1021` |
| 快照含 `ManualKeyHex` | `FlashPanelViewModel.cs:911`、`:934-939` |
| `DtcDefinition` 无逐位状态描述 | `src/PeakCan.Host.Core/Uds/Database/DtcDatabase.cs` 及 `PeakCan.HIL.Core` 的 `DtcDefinition` |

## 阶段 1：正确性修复

### 1.1 窗口生命周期：`Unloaded` 不再停止工作

**问题**：WPF `Unloaded` 是可视树事件，重模板、主题/资源导致的可视树重建等都可能触发；它不是关窗语义。当前把它接到 `StopForWindowClose`，会取消在途刷写并让用户看到 `Cancelled`。

**设计**：

- `UdsWindow` 构造函数把 `Unloaded += ...` 改为 `Closed += OnWindowClosed`。
- `OnWindowUnloaded` 仅保留 `DetachLog()`，不调用 `Session/Flash/LogAnalysis.StopForWindowClose`，不调用 `Params.StopPolling`。
- 新增 `OnWindowClosed()`，承载原 `OnWindowUnloaded` 中的四类停止逻辑。
- `OnClosing` 的确认逻辑保持不变；它负责"关窗前告知并允许取消"。
- 重开窗口后仍可复用单例 VM。

**测试**：

- 用现有 STA/WPF 宿主（`tests/PeakCan.Host.App.Tests/Windows/UdsWindowTests.cs:42-43`）真实调用 `Close()`，断言四类工作被停止。
- 触发一次 `Unloaded`（或用可驱动的子元素卸载）后，断言在途 run 未被取消。
- 关闭再打开窗口，断言 VM 可再次启动。

### 1.2 `TransferData` 块序号校验

**问题**：`TransferDataAsync` 丢弃 `SendRequestAsync` 返回的 `[BSC, ...]`，ECU 回显错误或迟到同 SID 响应都会被当作成功。`SendRequestAsync` 只校验正响应 SID，不校验 BSC。

**设计**：

- `TransferDataAsync` 保持返回 `Task`（不改签名，避免破坏测试 override），内部校验：
  - 响应为空 → 抛新增的 `UdsTransferDataSequenceException : UdsException`，字段含 `Expected`、`Actual`、`Raw`。
  - `response[0] != blockSequenceCounter` → 同上。
  - 允许响应带后续附加字节，不要求长度恰好为 1。
- 执行器两处分别包装异常：
  - 主固件（`:460`）：补 `memoryAddress + offset`、块序号、原始响应。
  - FlashDriver 分段（`:518`）：补 `ramAddress + 段内 offset`、段索引、全局 `totalDone`、块序号、原始响应。
- 不改变 `PipelineExecutor` 的累计进度语义。

**测试**：

- 在 `SendRequestAsync`/`OnMessageReceived` 层驱动真实响应，覆盖：正确 BSC、错误 BSC、空响应、带附加字节的正确响应。
- 执行器 fake 只验证"补上下文"行为，不作为协议校验证据。

### 1.3 DTC 服务拆分

**问题**：`DtcControlSubFunction` 把 0x19 子功能与 0x14 服务混在一个枚举；`DtcControlAsync` 统一发 `[0x14, subFunc, group...]`，默认清除实际发出 `14 14 FF FF FF`，比正确报文多一个字节；读取型子功能则完全发错服务。

**设计**：

- 删除 `DtcControlSubFunction` 枚举。
- 删除 `UdsClient.DtcControlAsync`。
- 刷写步骤只保留"清除"语义：
  - `FlashStepKind.DtcControl` 保留名称与 ordinal 10，文档注释改为"清除 DTC（0x14）"。
  - `DtcControlParams` 只保留 `uint DtcGroup = 0xFFFFFF`，删除 `SubFunction`。
  - `DtcControlSnapshot` 只保留 `DtcGroup`，删除 `SubFunction`。
  - `PipelineExecutor` 改调 `ClearDiagnosticInformationAsync(dtcGroup)`（`DataIOFlow.cs:62-69` 已是正确报文）。
- 删除 UI 子功能下拉及相关文案/转换分支：
  - `FlashPanelViewModel.DtcControlSubFunctions`
  - `UdsDisplayText.DtcSubFunction(...)`
  - `UdsEnumDisplayConverter` 中 `DtcControlSubFunction` 分支
  - `UdsWindow.xaml` 中子功能行与网格行
- 读取 DTC 统一走 `ReadDtcInformationAsync`；刷写管线不新增"读取 DTC"步骤。

**旧 profile 兼容**：

- JSON 中 `Kind` 与 `SubFunction` 当前都是数字；保留 `DtcControl` 名称与 ordinal 10 即可继续反序列化 `Kind: 10`。
- 参数对象键 `"DtcControl"` 保留，`DtcGroup` 不丢。
- `DtcControlParams` 删除 `SubFunction` 后，未知属性会被忽略；为给出迁移提示：
  - `FlashProfile.FromJson` 增加重载 `FromJson(string json, out IReadOnlyList<string> migrationWarnings)`；现有单参重载保留并委托给它。
  - 用 `JsonDocument` 预扫描 `Steps[].DtcControl.SubFunction`；存在且不等于 `0x14` 时，输出"旧 profile 的读取型 DTC 步骤已改为清除，原 SubFunction=X 已忽略"。
  - 不改写用户文件；下次保存自然不再输出 `SubFunction`。
- 新写格式不变，仍为数字枚举；本次不引入 `JsonStringEnumConverter`。

**测试**：

- 清除报文逐字节断言：默认 `14 FF FF FF`；自定义 group 为 `14 xx xx xx`。
- 旧 JSON：`Kind: 10`、非默认 `DtcGroup`、旧 `SubFunction` 非 0x14 → 加载成功、group 保留、出现迁移提示；再次序列化不含 `SubFunction`。
- pipeline 执行 `DtcControl` 步骤时实际发出的帧。
- 删除枚举后全仓引用同步：`FlashStep.cs:243-247`、`:324-325`、`:416-418`；`FlashPanelViewModel.cs:318-324`、`:339`、`:930`；`FlashStepSnapshot.cs:45-47`、`:88`；`UdsDisplayText.cs:65-83`；`UdsEnumDisplayConverter.cs:29`；以及对应测试。

**兼容性声明**：删除 `DtcControlSubFunction` 与 `DtcControlAsync` 属于 public Core API 的 breaking change。仓内引用可全部同步；若存在外部二进制消费者，需要其自行适配。

### 1.4 DID 写入拦截

**问题**：XAML 只禁用输入框，写入按钮始终可点；`WriteDidAsync` 不检查 `Writable`、空值和长度，空字符串会变成零字节请求。

**设计**：

- `DidRow` 增加 `[ObservableProperty] bool IsWriting`，与 `IsReading` 对称。
- `WriteDidCommand` 使用 `[RelayCommand(CanExecute = nameof(CanWriteDid))]`：
  - `SelectedDid is { Writable: true, IsWriting: false }`
  - `!string.IsNullOrWhiteSpace(WriteValue)`
- `WriteDidAsync` 发送前做第二道校验，任一不满足记 Warn 并 `return`：
  - 行不存在或 `Writable == false`。
  - `WriteValue` 空/全空白。
  - 解析后长度为 0。
  - `LengthBytes > 0` 且解析长度不等于 `LengthBytes`；`LengthBytes == 0` 视为未知，不校验。
- `IsWriting` 在发送前置位、`finally` 复位，并刷新 `CanWriteDid`。
- `SelectedDid`、`WriteValue`、`IsWriting` 任一变化都通知 `WriteDidCommand.NotifyCanExecuteChanged()`。
- 奇数长度 hex 维持现有行为：补前导 0（`"F"` → `0F`），在 UI 提示中说明。
- XAML 写入按钮随 Command 的 CanExecute 自动禁用；输入框现有 `Writable` 绑定保留。

**测试**：

- 只读、空、全空白、零字节、长度不符五类输入均不调用 `WriteDataByIdentifierAsync`。
- 合法输入调用一次，日志有成功记录。
- 只读选中时按钮 CanExecute 为 false；输入变化后刷新。

### 1.5 DTC 读取响应解析修正

**问题**：`ReadDtcInformationAsync(0x02, 0xFF)` 返回剥掉 SID 后的 `[0x02, availabilityMask, DTC(3B), status, ...]`；面板从索引 0 每 4 字节解析，把子功能回显和 availability mask 当成 DTC。

**设计**：

- 在 Core 新增 `DtcResponseParser`：
  - `ParseReportDtcByStatusMask(byte[] response)`。
  - 校验 `response.Length >= 2`，否则抛协议异常。
  - 校验 `response[0] == 0x02`（子功能回显），否则抛协议异常。
  - `response[1]` 为 `AvailabilityMask`，单独保存。
  - 从索引 2 起，每 4 字节解析 3 字节 DTC + 1 字节 status，返回 `uint Code`。
  - 尾部剩余 1-3 字节视为不完整响应，抛 `UdsProtocolException : UdsException`，不静默丢弃。
- `DtcPanelViewModel.ReadDtcsAsync` 改用该解析器；空响应、短响应、错误回显都显示协议错误，不作为"零 DTC"。
- `UdsSessionAdapter.ParseDtcInfos` **不共用**该解析器：
  - 为保留 HIL 的 `DtcInfo(ushort Code, byte Status)` 契约与 `0xFFFF` 上限，独立修正为从索引 2 起、跳过 availability mask、只取低 2 字节。
  - 方法注释明确"HIL presence 只比较低 16 位；完整 3 字节表达另立任务"。
  - 同步修正长度门槛与残缺尾部行为。

**测试**：

- 面板 fixture 改为带 `[0x02, availabilityMask]` 头的真实形状；断言 DTC 数量、code、status、availability mask。
- 空响应、长度 < 2、回显非 0x02、尾部残缺各一个异常用例。
- `UdsSessionAdapter` 独立 fixture：正确偏移、低 16 位截断、残缺尾部。

## 阶段 2：刷写可信闭环

### 2.1 启动前完整检查

**问题**：固件缺失、DLL 路径缺失、无启用步骤等问题在副栈建立后才暴露。

**设计**：

- 新增 `FlashPreflightChecker`，在 `StartAsync` **建栈之前**运行。
- 输入：当前 profile、启用步骤、诊断寻址 provider。
- 检查项（阻断）：
  - 至少一个启用步骤。
  - 存在 `SecurityAccess` 步骤（当前无副栈则无法执行）。
  - SecurityAccess 来源有效：DLL 模式有 `DllPath` 且文件存在；Manual 模式有可用 key 配置。
  - 每个 `DownloadTransfer`/`FlashDriverDownload` 能解析到固件或 driver。
  - `SegmentIndex` 在扁平段列表范围内。
  - 编程 CAN ID 已配置。
  - 与原逻辑一致的 same-addressing 阻断：**仅当 SecurityAccess 为 DLL 模式且编程 `ResponseId` 等于诊断 `ResponseId`**。
- 检查项（警告，不阻断）：
  - Manual 模式编程 `ResponseId` 等于诊断 `ResponseId`：提示接收过滤只比较 `ResponseId` 数值、不比较帧格式，可能互相消费响应。
- **单次解析产物**：预检负责一次性解析固件与 FlashDriver、构建扁平段列表并完成 same-addressing 判定，解析结果直接作为 2.2 `FlashRunContext` 的输入。`StartAsync` 建栈后**不得再次解析**固件，也不得重新判断 same-addressing。
  - 现有解析位置迁移进预检：`FlashPanelViewModel.cs:401`、`:476-492`、`:563-600`。
  - `FlashPanelViewModel.cs:382-394` 的内联 same-addressing 判断抽成共享判定函数，预检与执行共用同一实现，禁止各写一份。
- **Manual key 判据**：复用 `PipelineExecutor.DecodeManualKeyHex` 的规则——去空白后非空、全部为 hex 字符、长度为偶数。预检与执行调用同一校验函数，不另写判据。
- **无 FlashDriver 保持合法**：现有执行路径在未配置 driver 时跳过 FlashDriver 步骤（`PipelineExecutor.cs:310-318`），预检维持该语义，不把"无 driver"列为阻断项。
- **比较范围**：`RequestId`、`FunctionalId`、帧格式不参与阻断，避免改变现有允许域。
- 返回 `PreflightIssue { Severity, StepIndex, StepName, Message }`；有阻断项时不建栈，`Status = Failed`，消息列出具体步骤。
- 保留现有"任何失败都走统一 finally teardown"的不变式：预检失败发生在建栈前，因此不需要 teardown；建栈后失败仍走现有 finally。

**测试**：

- 缺固件、缺 DLL、无启用步骤、非法 SegmentIndex、无 SecurityAccess 各一个阻断用例。
- DLL 同 `ResponseId` 阻断；Manual 同 `ResponseId` 只警告且能继续。
- 预检失败不调用 stack factory。

### 2.2 不可变执行上下文

**问题**：运行中仍直接读 `CurrentProfile.FirmwareFiles`、`FlashDriver`、`AutoResetOnFailure`；仅禁用 UI 不足以防止代码路径读取可变对象。

**设计**：

- 新增 `FlashRunContext`（record，字段全部做值拷贝或不可变包装），在预检通过后、建栈前一次性生成：
  - 编程寻址值快照（`RequestId`、`ResponseId`、`FunctionalId`、帧格式）。
  - 诊断寻址守卫输入值。
  - 启用步骤快照，索引在预检、resolver、进度、报告中保持一致。
  - 固件：路径、SHA-256、解析后镜像副本、扁平段列表（起始地址 + `ImmutableArray<byte>` 数据）。
  - FlashDriver 路径与解析后段（同样为 `ImmutableArray<byte>`）。
  - `AutoResetOnFailure`。
  - 每步固件/段解析结果映射。
  - 本次运行 ID（`Guid`，`StartAsync` 预检之前生成，写入 `FlashRunContext.RunId`，日志与报告共用）。
  - 启用步骤的完整参数快照（执行器不得回读 `CurrentProfile`）：
    - 逐步通用：`Kind`、`SegmentIndex`、`AddressingMode`。
    - `SecurityAccess`：level、来源、`ManualKeyHex` 或 DLL 路径、`SeedLength`。
    - `Erase` / `PreCheck` / `DependencyCheck`：`RoutineId`；`Erase` 另含地址、大小、`SegmentIndex`。
    - `Verify`：地址范围、`CrcParameters`、`CrcOffsetFromEnd`。
    - `DownloadTransfer` / `FlashDriverDownload`：`SegmentIndex`、块长度、地址。
    - `EcuReset`、`CommunicationControl`、`DtcControl.DtcGroup`。
- 上下文里的 key 只在内存中传递，不得写入日志或报告。
- 建栈、`LoadAllFirmwareAsync`、`ToSnapshot`、`SegmentAtIndex`、`PipelineExecutor.ExecuteAsync` 全部改读 `FlashRunContext`，不再读 `CurrentProfile`。
- **副栈 factory 改接入参**：当前 factory 接收的是 `FlashProfile`（`FlashPanelViewModel.cs:401`），改为接上下文中的编程寻址快照与 SecurityAccess 快照；建栈回调内不得回读可变 profile。
- **不可变类型写死**：record 只做浅拷贝，现有 `FirmwareFile` / `Segment` / `FlashDriver` 的 `byte[]`（`FirmwareFile.cs:25-34`、`:64-74`）不能直接放进上下文。新增不可变 DTO（如 `FirmwareImageFile` / `FirmwareSegment`，数据为 `ImmutableArray<byte>`），在构建上下文时深复制转换；执行器只依赖新 DTO，禁止持有 profile 中的数组引用。
- 新增 `IsConfigEditable => !IsFlashing`，绑定刷写页全部配置控件：CAN ID 输入、AutoReset、固件/driver 增删、步骤增删/移动、属性面板、保存/加载。
- **覆盖建栈窗口与重入**：`StartAsync` 采用"同步 guard → 置位 → try/finally 复位"的顺序（先同步检查并置位，再进入 await），覆盖预检、建栈、执行、取消全过程；预检失败同样走 `finally` 复位（预检失败在建栈前，不需要 teardown，但必须恢复 `IsFlashing`）。现状是建栈后才置位、且先读后置，存在重入窗口（`FlashPanelViewModel.cs:401-418`）。
- `NotifyCommandCanExecute` 扩展，确保 `IsConfigEditable` 与依赖它的控件/命令同步刷新。

**测试**：

- 启动后修改 `CurrentProfile` 的固件、driver、AutoReset，断言执行使用的是 `FlashRunContext` 中的旧值。
- 运行中 `IsConfigEditable == false`；结束后恢复。
- 预检失败后 `IsFlashing` 复位、`IsConfigEditable` 恢复，且未调用 stack factory。
- 连续两次调用 `StartAsync` 只建栈一次（同步 guard 生效）。
- 步骤索引在预检、执行、进度、报告间一致。

### 2.3 当前步骤与失败位置

**问题**：只有 `ProgressPercent` 和 `StatusMessage`，失败时无法定位到步骤与块。

**设计**：

- 复用现有 `CurrentStepIndex`（`FlashPanelViewModel.cs:98`、`FlashProgress.cs:41-48`），新增：
  - `CurrentStepName`
  - `FailedStepIndex`
  - `FailedStepName`
- 新增 Core 结构化模型，作为 2.3 与 2.4 的唯一数据来源：
  - `FlashStepResult { StepIndex, StepName, StartedAt, EndedAt, Outcome, Service, Address, BlockIndex, Failure }`——成功步骤同样记录最后一次服务/地址/块号，供"当前步骤"与报告使用。
  - `FlashFailureInfo { StepIndex, StepName, Service, Address, BlockIndex, Nrc, RawResponse, ExceptionMessage }`。
  - `FlashAutoResetResult { Attempted, Succeeded, Error }`、`FlashTeardownResult { Succeeded, Error }`。
  - `FlashRunResult { RunId, Outcome, StepResults, AutoReset, Teardown }`：主结果、自动复位、teardown 三项平级，任何一项都不得覆盖其它项。
  - `FlashRunOutcome { Success, Failed, Cancelled, Timeout }`。分类规则：取消 → `Cancelled`；传输层超时 → `Timeout`；其余异常 → `Failed`。为让分类基于类型而非消息文本，传输层超时改抛新增的 `UdsTimeoutException : UdsException`（现为 `TransportFlow.cs:314-317` 的 `UdsException("UDS response timeout")`）。"无响应"在现有传输层表现为 P2 超时，UI 文案写作"超时/无响应"，不单列枚举值。
- 采集规则：
  - NRC 直接取自 `UdsNegativeResponseException.ServiceId` / `ResponseCode`（已结构化，`UdsException.cs:15-28`）；非负响应异常不猜 NRC，`Nrc = null`。
  - 0x36 地址与块号必须写入结构化字段，而不是只拼进消息文本（现状见 `PipelineExecutor.cs:464-468`、`:532-536`，改为两者同时产出）。
  - 步骤计时由执行器逐步记录；自动复位结果单独记录，不得吞掉（`PipelineExecutor.cs:133-149`）。
  - teardown 结果单独记录，**不得覆盖主运行结果**；主结果先定稿，teardown 结果作为附加字段（现状 `FlashPanelViewModel.cs:522-540` 存在覆盖风险）。
- 组装责任：`PipelineExecutor` 产出 `FlashStepResult` 列表；`FlashPanelViewModel` 在 `finally` 中补齐 `AutoReset`、`Teardown` 与 `Outcome`，得到 `FlashRunResult`。
- 进度回调同时更新当前步骤名；异常进入结构化字段，UI 不解析 Message。
- UI 增加"当前步骤 x/y：名称"和失败详情区。

**测试**：

- 第 N 步抛异常时 `FailedStepIndex/Name` 正确。
- 1.2 的块序号异常能带出地址与块号（取自结构化字段，而非消息文本）。
- 负响应时 `FlashFailureInfo.Nrc` 等于 ECU 返回的 NRC；非负响应异常时 `Nrc == null`。
- teardown 抛异常时主运行结果不被覆盖，teardown 结果单独可见。
- 自动复位失败时 `FlashRunResult.AutoReset.Succeeded == false`，主 `Outcome` 不受影响。
- 传输层超时归 `Timeout`、取消归 `Cancelled`，均不靠消息文本判定。

### 2.4 刷写报告导出

**问题**：失败后没有可保存、可转发的完整过程记录。

**设计**：

- 新增独立 `FlashReport` DTO，不复用 `FlashStepSnapshot` 或 `FlashProfile`，避免把 `ManualKeyHex` 等敏感字段序列化出去。
- 报告只从白名单字段生成；**禁止**把 `FlashProfile`、`FlashStepSnapshot` 或步骤参数对象整体序列化。
- 字段白名单：
  - 固件文件：路径、大小、SHA-256。
  - 刷写配置：CAN ID、启用步骤及参数（逐字段挑选，排除密钥）、`AutoResetOnFailure`。
  - 每步结果：开始/结束时间、状态、耗时、错误摘要（来自 `FlashStepResult`）。
  - ECU 拒绝原因：结构化 NRC 码与中文说明。
  - 失败位置：步骤、地址、块序号、原始响应（来自 `FlashFailureInfo`）。
  - 运行结果：来自 `FlashRunResult` 的 `Outcome`（成功/失败/取消/超时）、自动复位结果、teardown 结果。
  - 本次运行 ID（`FlashRunContext.RunId`，`StartAsync` 预检前生成的 `Guid`，日志与报告共用）。
- 显式排除：`ManualKeyHex`、seed、key。`DllPath` 可记录。
- **脱敏**：错误摘要与异常消息同样不得包含 key/seed 原文。key 解码错误文案已由 `ManualKeyHex.TryDecode` 固定、不含原文（阶段 2 已交付）；报告侧只需回归测试，不重复实现。
- 不写 trace 路径：现有 trace 是 ASC 会话服务（`TraceSessionService.cs:24-32`），不代表刷写事务；本阶段只写运行 ID。
- 新增 `FlashReportWriter`：JSON + Markdown。Markdown 复用 `UdsOfflineReportWriter` 的排版风格与脱敏测试思路，不复用其模型。
- 导出入口：刷写结束后按钮可用；使用保存对话框，默认文件名含时间戳。
- 报告依赖 2.2 的冻结配置、2.3 的结构化模型和 1.2 的上下文异常；不提前实现。

**测试**：

- writer 单测：字段齐全、SHA-256 正确、失败上下文存在。
- 负向测试：报告文本中不出现 `ManualKeyHex` 的值、seed、key；错误摘要来自非法 key 异常时同样不出现 key 原文。
- 取消、超时（含"无响应"文案）、自动复位成功/失败各一条。
- JSON 与 Markdown 均只含白名单字段，不出现步骤参数对象的整段序列化。
- 报告中的运行 ID 与本次运行日志一致。

## 阶段 3：DTC 深读

### 3.1 状态位中文解释

**设计**：

- 新增 `DtcStatusDecoder`（Core），位序与 ISO 14229-1 一致，中文名固定如下：

  | 位 | 掩码 | ISO 名称 | 中文名 |
  |---|---|---|---|
  | 0 | 0x01 | testFailed | 当前测试失败 |
  | 1 | 0x02 | testFailedThisOperationCycle | 本操作循环失败 |
  | 2 | 0x04 | pendingDTC | 待定故障 |
  | 3 | 0x08 | confirmedDTC | 已确认故障 |
  | 4 | 0x10 | testNotCompletedSinceLastClear | 自清除后未完成测试 |
  | 5 | 0x20 | testFailedSinceLastClear | 自清除后曾失败 |
  | 6 | 0x40 | testNotCompletedThisOperationCycle | 本循环未完成测试 |
  | 7 | 0x80 | warningIndicatorRequested | 请求点亮故障灯 |

- `StatusText` 规则：置位位的中文名按位序用"、"连接；无置位时为"无置位"。`StatusBits` 输出 0-7 逐位的名称、掩码与是否置位。
- `DtcRow` 增加 `StatusText` 与 `StatusBits`；DataGrid 显示中文 + hex，tooltip 显示逐位。
- 状态位展示与 ODX **相互独立**：无 ODX 描述时 `StatusText` 照常显示中文；描述列保留现有 ISO 分类回退（动力总成/底盘/车身/网络/未知），本轮不改成原始 DTC 码。
- ODX 只覆盖 DTC 描述（`DtcDefinition.Description`），**不承诺逐位状态覆盖**；`DtcDefinition` 现有字段不足以描述逐位语义。

**测试**：

- 每个位单独置位、组合位、0x00、0xFF；`StatusText` 拼接顺序固定。
- `DtcRow` 投影：有/无 ODX 描述时 `StatusText` 相同；无描述时描述列沿用现有 ISO 分类回退（与 `DtcPanelViewModel.LookupDescription` 一致）。

### 3.2 状态掩码筛选

**设计**：

- DTC 面板增加掩码输入，hex，默认 `FF`。
- 解析规则（VM 层）：去空白、允许可选 `0x` 前缀、最多 2 位 hex；空、非 hex、超过 2 位或值 > 0xFF 一律拦截并提示"掩码必须是最多 2 位十六进制（00-FF）"，不发报文。Core 保持 `byte mask` 契约（`DataIOFlow.cs:51-54`），不在 Core 解析字符串。
- 读取时透传 `ReadDtcInformationAsync(0x02, mask)`；进行中的读取使用**发起时**的掩码快照，读取中编辑掩码只影响下一次读取（3.7）。
- 保留当前 `0xFF` 作为默认，不改变首次使用行为。
- 请求 mask 与 ECU 返回的 availability mask 分别展示（如"请求掩码 / ECU 支持"）。**不得**用 availability 本地二次过滤——返回哪条 DTC 由 ECU 决定。

**测试**：

- mask 透传到 `UdsClient`；空、非 hex、超 2 位、> 0xFF 各一条拦截用例且不发送报文；默认值。
- ECU availability mask 不含请求位时不本地二次过滤（返回条数由 fixture 决定）。
- 空列表响应（仅 `0x02` 回显 + availability）成功：列表为空、availability 正常写入、无错误日志。
- 读取中修改掩码不影响本次请求，下一次读取使用新值。

### 3.3 快照与扩展数据读取

**设计**：

- 新增类型化 Core 方法，两个服务**分别**定义布局；两者都只接受显式单条记录：
  - `ReadDtcSnapshotAsync(uint dtc, byte recordNumber)`：请求 `19 04 DTC_HI DTC_MID DTC_LOW REC`。
    - 正响应布局（SID 已剥离）：`0x04` 回显、DTC(3)、status(1)、recordNumber(1)、numberOfIdentifiers(1)，随后为不透明数据段。头部恒为 7 字节。
    - 数据段长度规则：`numberOfIdentifiers == 0` 时响应必须恰为 7 字节；`numberOfIdentifiers > 0` 时响应必须大于 7 字节。**不校验**数据段与 `numberOfIdentifiers` 的对应关系——组内结构由 OEM 定义，通用解析器无法确定组边界（见第 10 节风险）。
    - 数据段整体保存，不在本阶段拆组，不引入 `DtcSnapshotGroup`。
  - `ReadDtcExtendedDataAsync(uint dtc, byte recordNumber)`：请求 `19 06 DTC_HI DTC_MID DTC_LOW REC`。
    - 正响应布局（SID 已剥离）：`0x06` 回显、DTC(3)、status(1)、recordNumber(1)、数据记录（**不含** `numberOfIdentifiers`）。固定头 6 字节，最小长度 6：数据记录可为空（`Data` 为空数组），长度小于 6 才抛 `UdsProtocolException`。这是本阶段的宽松策略，不宣称零长度记录在所有 ECU 上都合法（见第 10 节风险）；数据记录整体保留，不在本阶段拆解。
- 返回类型（Core）：
  - `DtcSnapshotResult { uint Dtc, byte Status, byte RecordNumber, byte NumberOfIdentifiers, byte[] Data, byte[] Raw }`；`Data` 为 7 字节头部之后的原始数据段。
  - `DtcExtendedDataResult { uint Dtc, byte Status, byte RecordNumber, byte[] Data, byte[] Raw }`。
  - `Raw` 始终保留剥掉 SID 后的完整响应字节，供 UI 复现与后续报告使用；本阶段不定义 DTC 报告格式。
- **入口校验（不发报文）**：
  - `dtc <= 0xFFFFFF`，超范围抛 `ArgumentException`（`uint` 参数会诱导调用方传入 32 位值，静默截断会请求错误 DTC）。
  - `recordNumber` 只允许 `0x01..0xFE`。`0x00` 与 `0xFF` 本轮均不支持，抛 `ArgumentException`；两者在各服务上的语义与多记录处理留待后续专项分别定义（见第 11 节）。
  - 正响应首字节（子功能回显）必须分别等于 `0x04` / `0x06`，否则抛 `UdsProtocolException`（与现有 0x02 解析器同口径）。
- **响应校验**：响应中的 DTC 与 recordNumber 都必须与请求一致；不一致抛 `UdsProtocolException`。本阶段只支持"一次响应 = 一条记录"，不扫描、不猜测后续记录——OEM 数据段里任意字节都可能长得像 DTC 头（见第 11 节）。
- 错误语义：
  - 负响应 → NRC 中文说明由 App 层 `UdsDisplayText.NegativeResponseCodeText` 从 `UdsNegativeResponseException.ResponseCode` 生成，Core 不产出中文。
  - `UdsTimeoutException` → "无响应/超时"，与协议格式错误分开。
  - 取消 → 抛 `OperationCanceledException`，不记录错误、不弹窗（见 3.7）。
  - 快照/扩展数据读取失败时保留选中项、清空旧结果；列表读取失败按 3.5 清空 `SelectedEcuDtc` 与结果。
- UI 在选中 **ECU 本次读取的 DTC** 后提供"读快照 / 读扩展数据"入口；结果显示原始记录与头部可解析字段。
  - 记录号输入：hex，默认 `01`，允许 `01..FE`；空、非 hex、超 2 位、`00`、`FF` 一律拦截并提示，不发报文（与 Core 入口校验同口径，UI 先拦是为了给出即时反馈）。
  - 两个命令的 CanExecute = 选中 `SelectedEcuDtc` 非空 且 记录号有效 且 不在忙碌中。
- `DtcDefinition` 不足以描述 OEM 记录布局，本阶段只做类型化原始记录，不引入 ODX DOP 解码模型。

**测试**：

- 请求报文逐字节断言（0x04、0x06 各一条）。
- 0x04：正常记录、零标识符（长度恰 7、`Data` 为空）、非零标识符但响应恰 7 字节（拒绝）、非零标识符带数据（`Data` 与响应尾部一致）、DTC 回显与请求不一致、recordNumber 回显与请求不一致各一条。
- 0x06：正常记录、长度恰为 6（空数据记录，`Data` 为空）、长度 5（残缺）抛 `UdsProtocolException`、DTC 回显与请求不一致、recordNumber 回显不一致各一条。
- 0x04 / 0x06 各一条子功能回显错误（例如把 0x02 的响应喂给快照解析器）→ 抛 `UdsProtocolException`。
- 记录号输入：默认 `01`；`00`、`FF`、空、非 hex、超 2 位各一条拦截且不发报文；CanExecute 随记录号有效性变化。
- `Raw` 与收到的完整响应字节一致；`Data` 为头部之后的字节。
- `dtc > 0xFFFFFF`、`recordNumber == 0x00`、`recordNumber == 0xFF` 各抛 `ArgumentException` 且不发送报文。
- 负响应显示 NRC；超时提示与协议格式错误分开；取消不记录错误。
- UI 选中 ODX 目录项时"读快照/扩展数据"CanExecute 为 false（与 3.5 联动）。

### 3.4 清除后自动重读

**设计**：

- `ClearDtcsAsync` 成功（0x14 正响应）后，自动用**清除发起时**的掩码快照重读（3.7），不使用期间被编辑的新值。重读在清除命令的同一 busy 作用域内直接调用内部读取逻辑，不复用受 busy 门禁的 public 命令（否则自锁）。
- 区分"清除成功、刷新失败"：清除成功状态保留，刷新失败只提示刷新失败，不改报清除失败。
- 清除成功后立即清空旧 DTC 列表，并把状态置为"已清除，重读中"；刷新失败时只提示刷新失败，列表保持空态，避免仍显示已清除的故障。
- 清除成功后同时清空 `SelectedEcuDtc` 与快照/扩展结果，并把 `AvailabilityMask` 置为 `null`（见 3.5 失效矩阵）；重读成功再写入新的 availability mask，重读失败保持 `null`，避免展示清除前 ECU 的旧值。

**测试**：

- 清除成功 + 重读成功；清除成功 + 重读失败；清除失败不触发重读。
- 清除成功后 `AvailabilityMask`、选中项与快照/扩展结果先被清空；重读失败后仍为空。
- 清除执行中修改掩码不影响本次重读。

### 3.5 ECU 结果与 ODX 目录分离

**问题**：`RefreshFromDatabase` 与 `ReadDtcsAsync` 都写同一个 `Dtcs`，ODX 支持项与 ECU 实际故障混在一张表。

**设计**：

- `Dtcs` 只放 ECU 本次读取结果。
- 新增 `SupportedDtcs` 放 ODX 导入的目录。
- `RefreshFromDatabase` 只写 `SupportedDtcs`，不再覆盖 `Dtcs`。
- UI 分两个区域/视图："ECU 本次读取"与"ODX 支持目录"；行选择模型按区域区分：
  - 新增 `SelectedEcuDtc` / `SelectedSupportedDtc`（现有 DataGrid 只有 `ItemsSource`、无选中项绑定，见 `UdsWindow.xaml:184-190`）。
  - "读快照 / 读扩展数据"命令的 CanExecute = `SelectedEcuDtc` 非空 且 记录号有效 且 不在忙碌中（唯一判据以 3.3 为准）；ODX 区域选中项不启用这两个命令。
- **失效矩阵（唯一依据，3.3/3.4/3.7 的清理行为都按此执行）**：
  - 开始读取 ECU DTC：清空 `SelectedEcuDtc` 与快照/扩展结果；成功后替换 `Dtcs` 并写入 availability；非取消失败（NRC/超时/协议）时清空 `Dtcs`、`SelectedEcuDtc`、快照/扩展结果，`AvailabilityMask = null`。
  - 开始清除：保留旧列表、选中项、结果与 availability，仅进入 busy（发起即清空会与"清除失败保持不变"矛盾）。
  - 清除成功：清空 `Dtcs`、`SelectedEcuDtc`、快照/扩展结果，`AvailabilityMask = null`，随后自动重读。
  - 清除失败：列表、选中项、结果、availability 均保持不变，只提示失败。
  - ODX 目录刷新：只清空 `SelectedSupportedDtc`，不动 ECU 区域与 availability。
  - 切换 `SelectedEcuDtc`：清空上一项的快照/扩展结果。
  - 断连（含重连/寻址配置变化）/ 刷写开始：清空 `Dtcs`、`SelectedEcuDtc`、快照/扩展结果，`AvailabilityMask = null`（上下文失效，不是把取消当错误）。
  - 切换 session 成功：递增代际、取消在途 DTC 操作；已显示的 `Dtcs`、选中项与 availability 保留（DTC 数据不随会话失效）。
  - 关窗：保留现有列表、选中项与结果，仅废弃在途响应（见 3.7）。
- 此拆分先于 3.3 的行选择实现，避免"选中 ECU DTC"和"选中 ODX 项"混用。

**测试**：

- 导入 ODX 不污染 ECU 结果；读取 ECU 不覆盖目录。
- 选中态在两个区域间互不影响；列表刷新清空对应选中项。
- 失效矩阵逐行一条（含读取开始/成功/非取消失败、清除成功/失败、ODX 刷新、切换选中项、断连/刷写开始、切换 session、关窗），各断言列表、选中项、快照/扩展结果与 availability 的最终状态。

### 3.6 主诊断安全访问复用

**设计（Manual key，直接实现）**：

- 交付实现为 App 层 `SecurityAccessKeyResolver`（`src/PeakCan.Host.App/Services/SecurityAccessKeyResolver.cs`）：从当前刷写 profile 匹配 Manual key。本轮只支持 Manual key，OEM DLL 复用不在本轮范围（见下方 DLL 子项）。原设计中的 Core 层 `SecurityAccessKeySource` 未交付，以本节为准；profile 的选择与应用生命周期留在 App 层。
- **来源**：主诊断读取 `FlashPanelViewModel.CurrentProfile`——界面上正在编辑的那份（含未保存修改），不读磁盘、不读执行快照。命令开始时一次性匹配并冻结；执行期间的编辑不影响本次解锁。
- **匹配规则**：
  - 目标 level = 主诊断当前的 `SecurityLevel`（未填写时沿用现有默认 `0x01`）。
  - 合法 level = `0x01..0x7D` 的奇数。理由：SendKey 子功能为 `level + 1`，必须仍是 `0x02..0x7E` 内的普通子功能——`0x7F + 1 = 0x80` 会带上 suppressPosRspMsg 位、`0xFF + 1` 回绕成 `0x00`。偶数、`0x00`、`0x7F`、`>=0x80` 在发报文前抛 `ArgumentException`。Manual 匹配与 Core 握手入口使用同一校验函数。
  - 候选 = `Kind == SecurityAccess`、`IsEnabled`、且有效 `Level` 等于目标 level 的步骤；其他 level 的步骤不参与匹配与冲突判定。参数取值与执行器同口径（`SecurityAccess` 分组优先、扁平字段兜底）。
  - 无候选 → 错误"未找到匹配的 SecurityAccess 配置"，不发报文。
  - 候选 mode 全部为 Manual 且解码后 key 字节相同 → 等价，任取一条；不做静默择一不同 key。
  - 候选 mode 全部为 Manual 但 key 不同 → 错误并列出冲突步骤的序号与标题。
  - 候选包含多种 mode（Manual+Dll、Manual+Auto、Dll+Auto 等）或全部为 Dll/Auto → 错误"同一 level 配置来源冲突 / 主诊断暂不支持"，列出相关步骤；**不回落占位算法、不发报文**（DLL 复用见下方子项）。
  - 判定顺序固定：按 level 过滤 → 校验 mode 组合 → 逐个解码并校验全部候选 key → 比较解码后的 key → 发送。任何候选 key 为空/非法都报该步骤的错误（沿用 `ManualKeyHex.TryDecode` 的固定文案），不进入比较、不发报文；冲突消息只列步骤序号与标题，不列 key。
- **解锁流程（Manual 与刷写共用一个 Core 方法）**：
  - 新增 Core `UnlockWithManualKeyAsync(byte level, byte[] key, CancellationToken)`：整段持有一次 `_transactionLock`，内部依次发 RequestSeed（`27 <level>`）与 SendKey（`27 <level+1> <key>`），两帧都调 `SendRequestInTransactionAsync`（见下方锁层次），**不**回调 public `SecurityAccessAsync`。
  - RequestSeed 正响应必须至少含 1 字节 level 回显且等于请求 level，否则抛 `UdsProtocolException`（当前实现直接 `response[1..]`，空响应会抛 `ArgumentOutOfRangeException`，必须改为协议错误）。
  - 剥 SID 后响应为空 `[]`（连 level 回显都没有）或只有 `[level]`（零长度 seed）→ `UdsProtocolException`，Core/UI 都不置授权。
  - 调用顺序固定：合法非空 seed 先 `SetSeed(level, seed)`；seed 全 0 时不发 SendKey，随后 `SetAuthenticated(level)` + `ResetLockout(level)`。`UdsSecurity` 的这两个 API 对从未观测过的 level 是静默无操作，所以必须先有 `SetSeed` 建立 level 条目——不得省略。
  - seed 长度 ≥1 且全 0：按 ISO 14229-1 视为 ECU 已解锁，**不发 SendKey**，按成功结束，并同步 Core 授权状态（`SetAuthenticated(level)` + `ResetLockout(level)`），UI 与 Core 不得分叉；seed 非全 0 才发送 SendKey。
  - SendKey 正响应必须恰为 `[level + 1]`（子功能回显、无额外字节）；空响应、回显不符、多余字节都抛 `UdsProtocolException`。
  - 上述 seed/回显校验对两条路径一致：`UnlockWithManualKeyAsync` 与算法（DLL）二参数握手都在 Core 内执行同一校验；刷写 DLL 路径同样遵守。二参数握手改造后同样整段持锁、两帧走 `SendRequestInTransactionAsync`（各自取请求锁），public 签名不变。
  - 诊断事务互斥（Core，仅覆盖**同一个 client 实例**）：
    - 保留现有单请求锁 `_requestLock`；新增外层 `_transactionLock`，并加入 `Dispose` 释放（现有 `Dispose` 只释放 `_requestLock`）。
    - 锁层次按**实际交付**固定为三层（`src/PeakCan.Host.Core/Uds/UdsClient/TransportFlow.cs`），职责不得混用：
      1. public `SendRequestAsync`（virtual）= **所有服务的统一入口**；先取 `_transactionLock`，再调用 `SendRequestInTransactionAsync`，由后者取 `_requestLock`。
      2. `SendRequestInTransactionAsync`（internal virtual）= 供**已持有** `_transactionLock` 的调用方使用；只取 `_requestLock`；**不得**再取事务锁。
      3. `SendRequestInternalAsync`（private）= 真实发送。
    - 为什么不能写反（public 只做兼容包装、由 in-transaction 入口取事务锁）：`SemaphoreSlim` **不可重入**。已持有事务锁的路径（`RunInTransactionAsync` 的 body、或未来的事务内调用）若经 public 入口再次 `WaitAsync(_transactionLock)` 会永久自死锁；反过来让 public 入口统一取锁、事务内入口只取请求锁，才能同时满足「外部调用排他」与「事务内可继续发下一帧」。
    - 0x27 握手整段由 `RunInTransactionAsync` 取一次 `_transactionLock`，两帧调 `SendRequestInTransactionAsync`；**不得**在持有事务锁时再调 public `SendRequestAsync` 或 public `SecurityAccessAsync`（会重复取事务锁而自死锁）。
    - 0x10 会话切换、DTC 请求、同一 client 上的 HIL 适配器调用都通过 public `SendRequestAsync` 进入、由它取得事务锁，不留旁路。只有 0x27 握手使用 `RunInTransactionAsync` + `SendRequestInTransactionAsync`。
    - `ResetDiagnosticState`、CAN ID 重配与握手的竞态：重配必须先取消在途事务并等待其释放，不得在事务持有期间改动寻址配置。
    - TesterPresent 在事务期间「跳过本 tick」是**非原子的 check-then-send**（`TransferFlow.cs` 的 `TrySendTesterPresentAsync`：先读 `IsTransactionHeld`，再调 public `TesterPresentAsync`）。它不排队等待；判定后事务可能立即开始，此时该 tick 会正常排队，但**不会插进已开始的事务中间**——因为 public 发送入口本身要取事务锁。主诊断循环（`SessionPanelViewModel`）与刷写副栈循环（`PipelineExecutor`）都走 Core 提供的同一 keepalive 发送语义，不在 App 层各自判断。
    - 事务锁不跨 client/host：HIL 每次运行会新建自己的 `UdsClient`，主诊断事务锁覆盖不到它；跨 host 的互斥由 App 层门禁负责（见 3.7）。
  - `UdsSecurityLockedException`（RequestSeed 前本地拒绝）：**不发任何报文**；UI 显示等级与剩余秒数，不归入"其他异常"。
  - 主诊断 `SessionPanelViewModel.SecurityAccessAsync` 与刷写 `PipelineExecutor.ExecuteSecurityAccessAsync` 的 Manual 分支都改用该方法。主诊断的 `CancellationToken` 由 Session 面板自己的 CTS 提供（当前写死 `CancellationToken.None`），并复用 3.7 的生命周期入口（关窗、断连、切换 session、刷写开始）取消在途握手；只有当前代际的成功结果才能写 `GrantedSecurityLevel`，晚到的旧成功不得把已失效会话标成"已解锁"。
  - 主诊断命令增加 SecurityAccess busy：握手期间按钮禁用，结束（含取消/失败）后复位。
  - 切换 session 成功时：递增安全访问代际、取消在途握手。
  - 切回默认会话（0x01）：`UdsSecurity.Reset()` 清认证（保留锁止），`GrantedSecurityLevel = null`。
  - 非默认会话之间切换：ECU 可能保留也可能清除安全等级（仓内虚拟 ECU 只在回默认会话时重新锁定），本地不宣称任何一种——Core 保留最后一次观测到的认证结果，UI 置为"未验证"（`GrantedSecurityLevel = null` 并提示需重新确认）；下一次写操作前由操作员重新解锁（seed 全 0 按已解锁成功）。
  - 刷写开始是一次统一编排，四项缺一不可（现有唯一订阅只做了第 3 项）：
    1. `DtcPanel.InvalidateForFlash()`：按 3.5 失效矩阵清 DTC 列表、选中项、快照/扩展结果与 availability；
    2. `Session.InvalidateSecurityAccess()`：取消在途 0x27 握手；
    3. `Session.SuspendForFlash()`：停 TesterPresent、清 UI 授权；
    4. `UdsSecurity.Reset()`：清 Core 认证（保留锁止）。
    刷写结束/失败/取消后保持未授权，需显式重新解锁（副栈刷写改变了同一 ECU 的会话/安全状态）。
  - `SeedLength` 本轮不参与 Manual 校验（只校验 level 回显 + 非空 seed），仅作后续真机/布局专项输入。
  - 这是对既有刷写 Manual 流程的**行为修正**：现在只发 SendKey、不发 RequestSeed，真机上通常会被拒绝（NRC 0x24 requestSequenceError）。两条路径必须保持同一顺序，测试按线上字节断言 `27 <level>` 后才是 `27 <level+1> <key>`。阶段 2 的 Manual 用例（断言只有一次三参数调用）随之改为两条线上请求；预检/执行冻结配置的前提不变，只有主诊断按新规则读取编辑态。刷写失败可能发生在 RequestSeed 阶段，报告显示实际 NRC，不假设 Manual 失败必为 SendKey 的 0x35。
- 不再要求用户为 Manual key 改代码替换算法。
- **脱敏**：key/seed 不得出现在日志、异常消息、报告，也不得在诊断日志/结果区回显。操作员专用的 key 编辑控件（现有 `ManualKeyHex` 输入框）不在此限；若后续支持掩码显示，另立 UI 项。`ManualKeyHex.TryDecode` 的错误文案已固定、不含 key 原文（阶段 2 已交付）；本轮只保留回归测试，不重复实现。

**设计（OEM DLL，独立子项）**：

- 现状：主诊断固定注入 `PlaceholderKeyAlgorithm`（`AppHostBuilder` 主客户端注册处）；刷写 DLL 在副栈中加载并在结束时释放。
- 复用 DLL 需要设计主栈算法替换或独立 DLL 生命周期，至少覆盖：重复导入、卸载、文件锁定、异常清理、多步骤 level/mode 冲突时采用哪一项配置。
- 本文只给约束，不在本轮实现；作为后续专项（第 11 节）。主诊断仅有 DLL 配置时的行为由上面的阻塞规则定义，不在本轮模拟 DLL。

**测试**：

- Manual key：主诊断使用配置值而不是占位算法；线上顺序为先 `27 <level>` 后 `27 <level+1> <key>`（消息字节级断言）。
- 无匹配、同 level key 冲突、混合 mode（Manual+Dll、Manual+Auto 各一条）、仅 DLL、key 为空，均不发报文；同 level 同 key 正常解锁。
- key 校验顺序：两个空 key、非法 key + 合法 key、其他 level 的非法 key 被忽略，各一条；冲突消息不含 key。
- 匹配只看目标 level：其他 level 的步骤（含不同 key/不同 mode）不参与匹配与冲突判定。
- RequestSeed 返回空响应、仅 `[level]`（零长度 seed）、level 回显错误（含"错误 level + 非空数据"）时只发第一个请求、不发 SendKey，并抛 `UdsProtocolException`，Core/UI 都不置授权。
- seed 长度 ≥1 且全 0：按已解锁成功结束、不发 SendKey，且 `Security.IsAuthenticated(level)` 为真、`GrantedSecurityLevel` 同步（Core/UI 不分叉）。该用例必须覆盖"此前从未观测过该 level"的情形，验证 `SetSeed` 先行、`SetAuthenticated` 不是静默无操作。
- SendKey 正响应为空、回显不等于 `level+1`、附带回显之外字节，各一条抛 `UdsProtocolException`。
- 锁止：`UdsSecurityLockedException` 时 RequestSeed/SendKey 均不发送，提示含 level 与剩余秒数。
- 并发：双击只产生一次握手；两次并发调用在 Core 层串行、不交叉 seed/key；取消后 busy 复位。
- 取消：断连/关窗/切换 session 时在途解锁被取消；晚到的成功响应不写 `GrantedSecurityLevel`。
- 会话：切回默认会话 → Core 认证被清、UI 未授权；extended→programming 后 UI 为"未验证"、Core 保留最后观测值；随后 RequestSeed 返回全 0 → 成功标记已解锁。
- 刷写开始/结束：Core 与 UI 均为未授权，需显式重新解锁。
- level 边界：`0x7D` 正常解锁；偶数、`0x00`、`0x7F`、`0x80`、`0xFF` 在发报文前抛 `ArgumentException`。
- 事务互斥：在 RequestSeed 与 SendKey 之间注入 0x10 / DTC 请求，线上顺序不交叉（排队到握手结束）；0x3E 本 tick 跳过、不与握手交叉（跳过 ≠ 排队）。
- 事务锁接线：外层握手调用 `SendRequestInternalAsync` 不重复取锁（无死锁）；等待事务锁期间可取消；public `SendRequestAsync` 与 `SecurityAccessAsync` 签名/行为不变（现有 override 测试继续有效）。
- 测试缝迁移：列出现有 override `SendRequestAsync` / `SecurityAccessAsync` 的测试文件并逐一确认仍拦截真实路径；至少一组用真实 `IsoTpLayer` + 收帧断言两帧顺序与锁边界，不只靠新 override 自证。
- `Dispose` 释放 `_transactionLock`；CAN ID 重配在事务持有期间被拒绝或等待。
- 刷写 DLL 路径：全 0 seed 不发 SendKey；SendKey 回显不符被拒。
- 来源：使用当前编辑态（含未保存修改），匹配后冻结，执行中编辑 profile 不影响本次 key。
- 负向：key 原文不出现在异常消息、日志与报告。

### 3.7 并发、取消与陈旧结果

**设计**：

- DTC 面板单一 `IsBusy`：读取、清除、快照、扩展数据四个命令共用；忙碌期间 CanExecute 均为 false，且**直接重入调用也直接返回**（不只靠按钮禁用），不清除、不取消在途操作。
- 开始顺序固定：同步 `TryEnterBusy` → 创建 CTS → 代际 +1 → 快照参数 → 发报文；未获得 busy 占位的调用不递增代际、不取消在途操作。
- 代际号与操作参数快照：只有代际号仍是当前值的响应才能写 UI，晚到的旧响应一律丢弃。
- 刷写与 HIL 并发不支持，由 App 层单例 `DiagnosticOperationGate`（`src/PeakCan.Host.App/Services/DiagnosticOperationGate.cs`，具体类，无接口）统一裁决（HIL 每次运行会新建自己的 `UdsClient`，Core 事务锁跨不过去）：
  - 方法：`bool TryAcquire(DiagnosticOperationOwner owner, out IDisposable lease)`；同一时刻只允许一个 owner（Flash / HilRun / HilTrial）。
  - Flash、HilViewModel 由构造器注入**同一个实例**。
  - 三个入口（`FlashPanelViewModel.StartAsync`、`HilViewModel.RunAsync`、`HilViewModel.TrialRunEnvironmentAsync`）在任何 `await`、文件读取、通道枚举之前 `TryAcquire`；获取失败立即返回并提示对方在运行。
  - 所有早退路径（null service、零通道、预检失败、异常）由 `finally` 释放 lease，不得永久锁死。
  - HIL Run 与 Trial 共用同一 owner 域，互斥。
  - `FlashPreflightChecker` 保持纯配置检查，不接收生命周期状态；门禁在 `StartAsync` 里、预检之前获取。
  - CanExecute 只用于提示，命令方法内必须再检查门禁。
  - 跨 host 的互斥只靠这层门禁，不依赖 Core 事务锁。
- 生命周期失效入口：关窗、断连（含重连与寻址配置变化）、切换 session 成功、刷写开始。
- 取消分两类，行为不同：
  - 关窗：保留现有列表、选中项与结果（供重开查看），只废弃在途响应。
  - 断连 / 刷写开始：按 3.5 失效矩阵清空；切换 session：按矩阵取消在途操作但保留已显示的 DTC 列表——这是上下文失效，不是把取消当错误。
  - 两类都抛 `OperationCanceledException`，不作为错误记录、不弹窗。
  - 每次生命周期失效本身必须递增代际并取消在途 CTS；代际检查覆盖解析前后与每个 UI 写入提交点——"响应已到、continuation 尚未运行"时也必须拒绝写入。
  - busy 与 operation token 绑定：只有当前 operation id 的 `finally` 才能释放 busy/CTS；生命周期失效采用"代际递增 + 取消 + 替换当前 operation 引用"，旧操作的 `finally` 不得清掉新操作的 busy。
  - 接线点：`UdsWindow` 关窗、`AppShellViewModel.DisconnectAsync`、`SessionPanelViewModel` 会话切换成功处、`UdsViewModel` 刷写开始处；不能只在 `DtcPanelViewModel` 内部做 busy。
  - **断连顺序（现有代码是反的，必须调整）**：`DisconnectAsync` 在确认后、调用 `_coordinator.DisconnectAllAsync` **之前**，先执行统一 `InvalidateForConnectionChange()`（同步递增 Session 与 DTC 代际、取消各自 CTS），再拆连，最后 `ResetDiagnosticState` 与 UI 基线复位。拆连窗口内在途操作必须已属于失效代际。
  - 复位引发的 `UdsTimeoutException` 在已失效代际下不作为错误上报（否则静默取消会变成超时错误日志）。
- 异常分类顺序固定：取消 → 超时 → NRC → 协议 → 其他；每类一条日志，不吞异常类型差异。`DtcPanelViewModel` 现有 `catch (Exception)` 兜底覆盖取消的行为必须移除。

**测试**：

- 忙碌期间四个命令 CanExecute 均为 false；直接调用内部命令也直接返回（不递增代际、不影响在途操作）；操作结束后恢复。
- 门禁：HIL Run/Trial 运行中启动刷写被阻断；刷写中 HIL Run/Trial 被阻断；HIL Run 与 Trial 互斥；早退（零通道/预检失败/异常）后门禁立即释放，下一次能正常启动。
- 竞态：用屏障让 Flash 与 HIL 在同一时刻竞争同一 lease，只有一个成功（顺序 await 两次命令不算竞态测试）。
- 旧代际响应场景：响应已交付但 continuation 尚未运行时关窗/断连，晚到结果不得写 UI（用可控 sync context 制造该时序，不只测延迟返回）。
- 关窗：列表、选中项与结果保留，仅丢弃在途响应；取消只记 Info/Cancelled，不记 Error/Warn、不弹窗。
- 断连 / 刷写开始：无论读取刚开始还是已进入清理之后，最终都为空态；重连后旧 ECU 结果不可见。
- 断连时序：在 `DisconnectAllAsync` 尚未完成时断言代际已变、旧 continuation 不写 UI（不能只测拆连后的最终状态）。
- 切换 session：在途操作取消、代际递增；列表与 availability 保留，晚到结果不写 UI。
- 真实断连（走 `ResetDiagnosticState`）引发的内部超时不作为错误上报（穿过真实复位路径，不用手工 `Cancel()` 的 fake）。
- 失败（NRC/超时）后重试成功：列表、选中项、availability、busy 恢复一致；清除成功后重读失败则列表、选中、availability 保持空（不是恢复清除前数据）。
- 旧操作的 `finally` 晚于新操作开始时，不得释放新操作的 busy/CTS。
- 异常分类：超时、NRC、协议、未知异常各一条，未知异常不伪装成协议错误；清除成功后的重读超时仍保持"清除成功"状态。
- 读取中编辑掩码不影响本次请求；下一次读取使用新值。

## 7. 兼容性与迁移

- profile JSON：保持数字枚举；保留 `FlashStepKind.DtcControl` 的 ordinal 10 与参数键 `"DtcControl"`。
- 旧 `SubFunction` 仅用于迁移提示，不写回。
- 删除 public Core API（`DtcControlSubFunction`、`DtcControlAsync`）是 breaking change；仓内同步，外部消费者自适配。
- 不引入 `JsonStringEnumConverter`；如未来要改字符串枚举，另立迁移版本。
- 安全约束：key、seed 不得出现在日志、异常消息、报告与诊断结果区（操作员专用 key 编辑控件除外）；错误摘要统一脱敏，此约束适用于阶段 2 与阶段 3 的全部新增输出。

## 8. 测试策略

- 遵循 TDD：先写失败测试，再改实现。
- 只跑定向测试，不跑全量（遵守仓库既有约束）。
- 必须覆盖的建议：
  - 协议字节级断言：0x14 清除报文、0x36 BSC、0x19 0x02 解析、0x19 0x04/0x06。
  - 真实接线：`UdsWindow.Close()`、`SendRequestAsync/OnMessageReceived`；不能只测 fake。
  - 迁移：旧 profile 数字枚举与旧 `SubFunction`。
  - 安全：报告不含密钥/seed。
  - 快照：运行中修改 profile 不影响执行。
- 需要更新的现有 fixture：
  - `DtcPanelViewModelTests.cs`：加 `[0x02, availabilityMask]` 头；空响应改为合法空目录 + 单独异常用例。
  - `UdsSessionAdapterTests.cs`：增加成功解析 fixture。
  - `FlashPanelViewModelTests.cs`、`PipelineExecutorTests.cs`：同步 DTC 参数/枚举删除与快照改动。

## 9. 验收标准

### 阶段 1

- 非关窗的 `Unloaded` 不停止在途刷写；真实 `Close()` 停止四类工作；重开可用。
- ECU 回显错误 BSC 时刷写失败，错误含地址、块序号、原始响应。
- DTC 清除报文为 `14 <group>`，无多余子功能字节；读取走 0x19；旧 profile 可加载并提示。
- 只读/空/零字节/长度不符的 DID 写入在发送前被拦截；按钮禁用。

### 阶段 2

- 固件缺失等问题在副栈建立前暴露，消息指出具体步骤。
- 预检与执行使用**同一次**固件/driver 解析结果；执行期间不再解析或重新判断 same-addressing。
- 进入 `StartAsync` 即进入不可编辑状态（含建栈窗口），结束后恢复；执行只读 `FlashRunContext`。
- 失败时显示步骤、地址、块号、NRC，且来自结构化字段而非消息文本。
- teardown 失败不覆盖主运行结果。
- 报告可导出 JSON/Markdown，字段完整、不含密钥，且不是步骤参数的整对象序列化。

### 阶段 3

- 状态位以中文展示：8 个位的中文名、`StatusText` 拼接顺序、逐位列表可验证；有/无 ODX 描述不影响状态位展示。
- 掩码可筛选；空、非 hex、超 2 位、> 0xFF 被拦截且不发报文；ECU availability mask 不用于本地二次过滤。
- 0x04/0x06 分别按各自布局解析；0x04 零标识符（恰 7 字节）合法、非零标识符但无数据被拒绝；0x06 长度 6（空数据记录）合法、长度 5 被拒绝；子功能回显错误、DTC 回显不一致、recordNumber 回显不一致被拒绝；raw 与数据段保留。
- 记录号输入默认 `01`、范围 `01..FE`；`00`、`FF`、非 hex、超 2 位被拦截且不发报文。
- DTC 超过 `0xFFFFFF`、记录号 `0x00`/`0xFF` 时不发送报文。
- 清除成功后自动重读，重读使用发起时的掩码快照；`AvailabilityMask` 不残留清除前的旧值；清除成功但刷新失败有独立提示。
- ECU 结果与 ODX 目录分区展示，选择互不影响；导入 ODX 不污染 ECU 结果；读取/清除按失效矩阵清理选中项与快照/扩展结果。
- 忙碌期间四个 DTC 命令不可并发触发；直接重入被拒绝且不影响在途操作；旧响应不覆盖新状态；关窗取消保留旧数据；断连/刷写开始清空为失效矩阵空态；切换 session 取消在途操作但保留已显示的 DTC 列表；断连引起的内部超时不算错误；HIL 运行/试运行中启动刷写被阻断，刷写中 HIL Run/Trial 被阻断（双向门禁）。
- Manual key 主诊断可复用刷写配置（当前编辑态，只匹配目标 level 的启用步骤）；解锁顺序为 RequestSeed → SendKey；全 0 seed（长度 ≥1）按已解锁处理、不再发 SendKey，空/零长度 seed 被拒，且 Core 与 UI 授权状态一致；SendKey 回显必须恰为 `[level+1]`，否则拒绝；锁止时两帧都不发；无匹配、key 冲突（含混合 mode）、仅 DLL、空/非法 key 有明确报错且不发报文；合法 level 仅 `0x01..0x7D` 奇数；同一 client 内 0x27 握手与 0x10/0x3E/DTC 互斥、线上不交叉；切回默认会话清认证，非默认会话间切换后 UI 显示"未验证"；刷写开始后 Core/UI 均为未授权；晚到的解锁成功不更新已失效会话的授权状态。
- key、seed 不进入日志、异常消息、报告与诊断结果区；操作员专用 key 编辑控件除外。

### 真机验收（静态测试不可替代）

- 目标 ECU 接受 `14 FF FF FF`，不因多余字节返回 NRC。
- ECU 的 0x36 正响应 BSC 回显行为与预期一致。
- 0x19 0x04/0x06 的支持范围与记录布局。
- Manual 解锁：目标 ECU 接受 RequestSeed → SendKey 顺序；记录 seed 长度与 0x04/0x06 记录的原始布局，作为后续布局解码专项输入。
- 非默认会话之间切换后 ECU 的安全等级行为（如 extended→programming 后 RequestSeed 是否返回全 0 seed）。
- Manual 同寻址在目标 ECU/路由器上的实际行为（接收过滤只比 `ResponseId`，存在互相消费风险）。

## 10. 风险与未决

| 风险 | 说明 | 缓解 |
|---|---|---|
| 真机行为未知 | 清除报文、BSC、0x04/0x06 依赖 ECU 实现 | 真机验收清单；先在小范围 profile 验证 |
| 0x04 数据段无法通用拆组 | 组内结构由 OEM 定义，组边界不可推导，记录数一致性无法校验 | 本轮只保留原始数据段；布局解码另立专项（第 11 节） |
| Manual 解锁流程变更 | 刷写 Manual 由"直接 SendKey"改为 RequestSeed → SendKey，属既有行为修正 | 线上字节级测试 + 真机验收；两条路径共用同一 Core 方法 |
| 0x06 空数据记录 | ISO/ECU 是否允许零长度扩展记录存在解释差异 | 按长度 ≥6 接受空 `Data`；真机验收确认 |
| 0x67 严格回显 | 少数非标 ECU 可能只回 `0x67` 或附带回显外字节 | 真机验收；不通过时记录并放宽，同时更新验收 |
| 会话切换后的一致性 | UI 清授权但 Core 仍认为已解锁；旧会话的在途结果回写 | 默认会话清认证；非默认会话间 UI 显示"未验证"；代际失效 + 定向测试 |
| 非默认会话间安全状态 | ECU 可能保留或清除解锁状态，ISO 未强制统一 | 本地不宣称，UI 显示"未验证"，写前重新解锁；真机确认 |
| HIL 与刷写并发 | HIL 每次运行新建独立 `UdsClient`，Core 事务锁跨不过去 | App 层双向启动门禁（刷写 ⇄ HIL Run/Trial）；事务锁只保证同一 client 内不交叉 |
| public API 删除 | 外部二进制消费者可能编译失败 | spec 标注 breaking change；仓内全同步 |
| HIL 只支持 2 字节 DTC | 不共用 parser，保留 `ushort` | 文档注明低 16 位；完整表达另立任务 |
| Manual 同寻址风险 | 接收过滤只比 `ResponseId` 数值 | preflight 警告，不阻断现有能力 |
| 报告泄密 | profile/snapshot 含密钥 | 独立 DTO 白名单 + 负向测试 |
| 阶段依赖 | 报告依赖冻结上下文与上下文异常 | 按 2.2 → 2.3 → 2.4 顺序实施 |

## 11. 后续专项（本轮不做）

- `RoutineControl` 回显校验（`TransferFlow` 的 0x31 处理）。
- `WriteDataByIdentifier` 回显校验（`DataIOFlow` 的 0x2E 处理）。
- `Erase` 正响应语义：不能只凭任意 0x71 正响应断言擦除成功。
- OEM DLL 主诊断复用生命周期设计。
- ODX 逐位状态描述扩展（需先扩展 `DtcDefinition` 与导入映射）。
- OEM 快照/扩展记录布局解码（DOP/长度规则），恢复真正的分组与记录数一致性校验。
- 0x04/0x06 的 `recordNumber` `0x00`/`0xFF` 语义与多记录响应（两个服务分别定义，本轮不指定含义）。
- DTC 报告导出契约（本轮只做 UI 展示与 `Raw` 保留，不定义报告格式）。
- 诊断总线独占与 HIL/刷写生命周期统一（Run/Trial/Flash 双向竞态、跨 host/client 边界）。
- UDS 虚拟测试缝治理（public virtual wrapper / 锁内 internal leg / 真实 wire 测试三层职责）。
- 诊断操作租约的统一生命周期建模（owner + lease + generation，覆盖 Run/Trial/Flash、关窗、断连、退出）。
- 安全状态按 session/connection epoch 建模（避免跨会话复用"最后观测值"）。
- SecurityAccess 状态权威性梳理（区分"当前会话已确认授权"与"最后观测值"）。
