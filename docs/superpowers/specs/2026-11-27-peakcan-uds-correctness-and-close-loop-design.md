# PeakCan UDS 正确性修复与可信刷写闭环设计

- 日期：2026-11-27
- 状态：待实施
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
- **脱敏**：错误摘要与异常消息同样不得包含 key/seed 原文；`DecodeManualKeyHex` 的异常消息不再拼接 key 原文（见 3.6）。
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

- 新增 `DtcStatusDecoder`（Core）：
  - 按 ISO 14229-1 解释 8 个状态位：testFailed、testFailedThisOperationCycle、pendingDTC、confirmedDTC、testNotCompletedSinceLastClear、testFailedSinceLastClear、testNotCompletedThisOperationCycle、warningIndicatorRequested。
  - 输出中文短文本与逐位列表。
- `DtcRow` 增加 `StatusText` 与 `StatusBits`；DataGrid 显示中文 + hex，tooltip 显示逐位。
- ODX 只覆盖 DTC 描述（`DtcDefinition.Description`），**不承诺逐位状态覆盖**；`DtcDefinition` 现有字段不足以描述逐位语义。

**测试**：

- 每个位单独置位、组合位、0x00、0xFF。
- 有/无 ODX 描述时的回退。

### 3.2 状态掩码筛选

**设计**：

- DTC 面板增加掩码输入，hex，默认 `FF`。
- 解析规则（VM 层）：去空白、允许可选 `0x` 前缀、最多 2 位 hex；空、非 hex、超过 2 位或值 > 0xFF 一律拦截并提示，不发报文。Core 保持 `byte mask` 契约（`DataIOFlow.cs:51-54`），不在 Core 解析字符串。
- 读取时透传 `ReadDtcInformationAsync(0x02, mask)`。
- 保留当前 `0xFF` 作为默认，不改变首次使用行为。
- 请求 mask 与 ECU 返回的 availability mask 分别展示（如"请求掩码 / ECU 支持"）。**不得**用 availability 本地二次过滤——返回哪条 DTC 由 ECU 决定。

**测试**：

- mask 透传到 `UdsClient`；空、非 hex、超 2 位、> 0xFF 各一条拦截用例且不发送报文；默认值。
- ECU availability mask 不含请求位时不本地二次过滤（返回条数由 fixture 决定）。

### 3.3 快照与扩展数据读取

**设计**：

- 新增类型化 Core 方法，两个服务**分别**定义布局：
  - `ReadDtcSnapshotAsync(uint dtc, byte recordNumber)`：请求 `19 04 DTC_HI DTC_MID DTC_LOW REC`。
    - 正响应布局：`0x04` 回显、DTC(3)、status(1)、recordNumber(1)、numberOfIdentifiers(1)，随后 `numberOfIdentifiers` 组标识符/数据（每组内部结构由 OEM 定义）。头部恒为 7 字节；`numberOfIdentifiers == 0` 时响应恰为 7 字节且合法（`Groups` 为空），大于 0 时才要求后续记录。
    - `numberOfIdentifiers` 与实际字节数不一致、或尾部残缺 → 抛 `UdsProtocolException`；标识符内部无法拆解时保留该组原始字节并标注"未解析"。
  - `ReadDtcExtendedDataAsync(uint dtc, byte recordNumber)`：请求 `19 06 DTC_HI DTC_MID DTC_LOW REC`。
    - 正响应布局：`0x06` 回显、DTC(3)、status(1)、recordNumber(1)、数据记录（**不含** `numberOfIdentifiers`）。最小长度 7（裸头 6 字节 + 至少 1 字节数据）；恰好 6 字节视为残缺响应，抛 `UdsProtocolException`。数据记录整体保留，不在本阶段拆解。
- 返回类型（Core）：
  - `DtcSnapshotResult { uint Dtc, byte Status, byte RecordNumber, byte NumberOfIdentifiers, IReadOnlyList<DtcSnapshotGroup> Groups, byte[] Raw }`；`DtcSnapshotGroup { byte[] Raw }`（本阶段不解析组内结构）。
  - `DtcExtendedDataResult { uint Dtc, byte Status, byte RecordNumber, byte[] Data, byte[] Raw }`。
  - `Raw` 始终保留剥掉 SID 后的完整响应字节，供 UI 与报告复现。
- **DTC 24 位校验**：两个方法入口都校验 `dtc <= 0xFFFFFF`，超范围抛 `ArgumentException` 且**不发送报文**（`uint` 参数会诱导调用方传入 32 位值，静默截断会请求错误 DTC）。
- 响应中的 DTC 必须与请求一致；不一致，或一个响应包含多条 DTC 记录时，抛 `UdsProtocolException`，避免静默取错。
- 错误语义：负响应显示 NRC 中文说明（取自 `UdsNegativeResponseException.ResponseCode`）；超时单独提示"无响应/超时"，不归为协议格式错误；取消不弹错误。快照/扩展数据读取失败时保留选中项、清空旧结果；列表读取失败仍按 3.5 清空 `SelectedEcuDtc`，两条规则互不冲突。
- UI 在选中 **ECU 本次读取的 DTC** 后提供"读快照 / 读扩展数据"入口；结果显示原始记录与可解析字段。
- `DtcDefinition` 不足以描述 OEM 记录布局，本阶段只做类型化原始记录，不引入 ODX DOP 解码模型。

**测试**：

- 请求报文逐字节断言（0x04、0x06 各一条）。
- 0x04：正常单记录、零标识符（长度恰 7、`Groups` 为空）、`numberOfIdentifiers` 与实际长度不符、尾部残缺各一条。
- 0x06：正常记录、长度恰为 6（残缺）抛 `UdsProtocolException`、DTC 回显与请求不一致各一条。
- 两个方法返回的 `Raw` 与收到的完整响应字节一致；0x04 的 `Groups.Count` 等于 `NumberOfIdentifiers`。
- `dtc > 0xFFFFFF` 抛 `ArgumentException` 且不发送报文。
- 负响应显示 NRC；超时提示与协议格式错误分开。
- UI 选中 ODX 目录项时"读快照/扩展数据"CanExecute 为 false（与 3.5 联动）。

### 3.4 清除后自动重读

**设计**：

- `ClearDtcsAsync` 成功（0x14 正响应）后，自动用当前掩码重读。
- 区分"清除成功、刷新失败"：清除成功状态保留，刷新失败只提示刷新失败，不改报清除失败。
- 清除成功后立即清空旧 DTC 列表，并把状态置为"已清除，重读中"；刷新失败时只提示刷新失败，列表保持空态，避免仍显示已清除的故障。
- 清除成功后同时把 `AvailabilityMask` 置为 `null`；重读成功再写入新的 availability mask，重读失败保持 `null`，避免展示清除前 ECU 的旧值。

**测试**：

- 清除成功 + 重读成功；清除成功 + 重读失败；清除失败不触发重读。
- 清除成功后 `AvailabilityMask` 先被置 `null`；重读失败后仍为 `null`。

### 3.5 ECU 结果与 ODX 目录分离

**问题**：`RefreshFromDatabase` 与 `ReadDtcsAsync` 都写同一个 `Dtcs`，ODX 支持项与 ECU 实际故障混在一张表。

**设计**：

- `Dtcs` 只放 ECU 本次读取结果。
- 新增 `SupportedDtcs` 放 ODX 导入的目录。
- `RefreshFromDatabase` 只写 `SupportedDtcs`，不再覆盖 `Dtcs`。
- UI 分两个区域/视图："ECU 本次读取"与"ODX 支持目录"；行选择模型按区域区分：
  - 新增 `SelectedEcuDtc` / `SelectedSupportedDtc`（现有 DataGrid 只有 `ItemsSource`、无选中项绑定，见 `UdsWindow.xaml:184-190`）。
  - "读快照 / 读扩展数据"命令的 CanExecute 只看 `SelectedEcuDtc` 非空且不在读取中；ODX 区域选中项不启用这两个命令。
  - 任一列表刷新时清空对应选中项；ECU 读取失败时清空 `SelectedEcuDtc`。
- 此拆分先于 3.3 的行选择实现，避免"选中 ECU DTC"和"选中 ODX 项"混用。

**测试**：

- 导入 ODX 不污染 ECU 结果；读取 ECU 不覆盖目录。
- 选中态在两个区域间互不影响；列表刷新清空对应选中项。

### 3.6 主诊断安全访问复用

**设计（Manual key，直接实现）**：

- 抽出一个共享 `SecurityAccessKeySource` 描述（Manual key / OEM DLL），放在 Core；profile 的选择与应用生命周期留在 App 层。
- 主诊断 `SecurityAccessCommand`（`SessionPanelViewModel.cs:126-140`）读取同一份 Manual key 配置，调用带 key 的三参数重载（`SecurityFlow.cs:19`）。
- **配置匹配规则（必答，不得留"若本轮实现"）**：
  - 按键按步骤存储的现状（`FlashStep.cs:19-24`、`PipelineExecutor.cs:336-350`），以主诊断当前的 `SecurityAccess` level 匹配刷写 profile 中 level 相同的步骤。
  - 无匹配 → 明确报错"未找到匹配的 SecurityAccess 配置"。
  - 同一 level 存在多条且 key 不同 → 报错并指出冲突步骤；**不做静默择一**。多条但 key 相同视为等价。
  - profile 中只有 OEM DLL 来源、无 Manual key → 主诊断保持现有占位算法并给出提示（DLL 复用不在本轮）。
- 不再要求用户为 Manual key 改代码替换算法。
- **脱敏**：key/seed 不得出现在日志、异常消息、UI、报告。`PipelineExecutor.cs:386-388` 当前把 key 原文写进 `ArgumentException` 消息，必须同步改为不含原文的提示。

**设计（OEM DLL，独立子项）**：

- 现状：主诊断固定注入 `PlaceholderKeyAlgorithm`（`src/PeakCan.Host.App/Composition/AppHostBuilder.cs:295-329`）；刷写 DLL 在副栈中加载并在结束时释放。
- 复用 DLL 需要设计主栈算法替换或独立 DLL 生命周期，至少覆盖：重复导入、卸载、文件锁定、异常清理、多步骤 level/mode 冲突时采用哪一项配置。
- 本文只给约束，不在本轮实现；可作为阶段 3 的后续专项。

**测试**：

- Manual key：主诊断使用配置值而不是占位算法。
- level 无匹配、同 level key 冲突、同 level key 相同三种情形各一条。
- 负向：key 原文不出现在异常消息、日志与报告。

## 7. 兼容性与迁移

- profile JSON：保持数字枚举；保留 `FlashStepKind.DtcControl` 的 ordinal 10 与参数键 `"DtcControl"`。
- 旧 `SubFunction` 仅用于迁移提示，不写回。
- 删除 public Core API（`DtcControlSubFunction`、`DtcControlAsync`）是 breaking change；仓内同步，外部消费者自适配。
- 不引入 `JsonStringEnumConverter`；如未来要改字符串枚举，另立迁移版本。
- 安全约束：key、seed 不得出现在日志、异常消息、UI、报告；错误摘要统一脱敏，此约束适用于阶段 2 与阶段 3 的全部新增输出。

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

- 状态位以中文展示；掩码可筛选，非法输入被拦截且不发报文。
- 0x04/0x06 分别按各自布局解析；响应越界、记录数不符、DTC 回显不一致被拒绝；raw 记录保留。
- DTC 超过 `0xFFFFFF` 时不发送报文。
- 清除成功后自动重读，`AvailabilityMask` 不残留清除前的旧值，并区分刷新失败。
- ECU 结果与 ODX 目录分区展示，选择互不影响。
- Manual key 主诊断可复用刷写配置；无匹配或同 level 冲突有明确报错。
- key、seed 不进入日志、异常消息、UI 与报告。

### 真机验收（静态测试不可替代）

- 目标 ECU 接受 `14 FF FF FF`，不因多余字节返回 NRC。
- ECU 的 0x36 正响应 BSC 回显行为与预期一致。
- 0x19 0x04/0x06 的支持范围与记录布局。
- Manual 同寻址在目标 ECU/路由器上的实际行为（接收过滤只比 `ResponseId`，存在互相消费风险）。

## 10. 风险与未决

| 风险 | 说明 | 缓解 |
|---|---|---|
| 真机行为未知 | 清除报文、BSC、0x04/0x06 依赖 ECU 实现 | 真机验收清单；先在小范围 profile 验证 |
| public API 删除 | 外部二进制消费者可能编译失败 | spec 标注 breaking change；仓内全同步 |
| HIL 只支持 2 字节 DTC | 不共用 parser，保留 `ushort` | 文档注明低 16 位；完整表达另立任务 |
| Manual 同寻址风险 | 接收过滤只比 `ResponseId` 数值 | preflight 警告，不阻断现有能力 |
| 报告泄密 | profile/snapshot 含密钥 | 独立 DTO 白名单 + 负向测试 |
| 阶段依赖 | 报告依赖冻结上下文与上下文异常 | 按 2.2 → 2.3 → 2.4 顺序实施 |

## 11. 后续专项（本轮不做）

- `RoutineControl` 回显校验（`TransferFlow.cs:86-92`）。
- `WriteDataByIdentifier` 回显校验（`DataIOFlow.cs:34-42`）。
- `Erase` 正响应语义：不能只凭任意 0x71 正响应断言擦除成功。
- OEM DLL 主诊断复用生命周期设计。
- ODX 逐位状态描述扩展（需先扩展 `DtcDefinition` 与导入映射）。
