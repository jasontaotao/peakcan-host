# 2026-12-23 HIL 运行链路与页面重构验收清单

- 设计：`docs/superpowers/specs/2026-12-23-hil-redesign-design.md`（§9 验收标准）
- 计划：`docs/superpowers/plans/2026-12-23-hil-redesign.md`（Task 11）
- 验证日期：2026-12-27
- 验证基线：分支 `codex/flash-p0-ux` 工作树（HEAD `78b85964` + 未提交改动；Task 1–10 实现）
- 测试产物目录：`D:\claude_proj2\peakcan-host\.tmp\artifacts-verify`

## 定向测试记录

以下命令均在仓库根目录执行（`--artifacts-path` 统一为 `D:\claude_proj2\peakcan-host\.tmp\artifacts-verify`）：

```powershell
dotnet test tests/PeakCan.Host.Core.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~HIL"
dotnet test tests/PeakCan.Host.Infrastructure.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~HIL"
dotnet test tests/PeakCan.Host.App.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~Hil"
dotnet test tests/PeakCan.Host.Cli.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~Hil"
dotnet test tests/PeakCan.Host.Infrastructure.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~HilRedesignIntegrationTests|FullyQualifiedName~FaultInjectionCaseIsolationE2ETests"
```

| 范围 | 结果 | 备注 |
|---|---|---|
| Core HIL | 469 通过 / 1 失败 / 6 跳过 | 失败：`TestSuiteEngineInterpreterTests.NonControlFlowSuite_MatchesGoldenBaseline`（`Golden baseline missing; run RegenerateGoldenBaseline once`）。`--artifacts-path` 使 `FindProjectRoot()` 在输出目录找不到 `.csproj`，Golden 路径落到输出目录；非本次改动引入，未顺手修改。 |
| Infrastructure HIL | 392 通过 / 2 失败 | 2 个 ODX fixture 缺失（`OdxToEcuScriptAdapterStateChartTests`，期望路径为输出目录下的 `Fixtures/Odx`，同 `--artifacts-path` 路径解析原因）。首次运行时另有 1 个 `EnvironmentRuntimeTests.UpdateFrameData_FixedHexSource_Applies` 时序失败（并行负载下 100 ms 等待不足），单独重跑通过、重跑整套未复现，与本次改动无关。 |
| App HIL | 440 通过 / 0 失败 | |
| CLI HIL | 49 通过 / 0 失败 | |
| 跨层集成测试 | 2 通过 / 0 失败 | Task 11 Step 1 新增/增强的跨层集成测试 |

## §9.1 引擎与证据

- [x] 用例 A 注入后不清除，用例 B 不受其影响；失败、跳过、取消路径同样验证。
  - 证据：`TestSuiteEngineFaultIsolationTests.Two_Cases_Clear_Faults_At_Start_And_End_Of_Each_Case`、`Skipped_Steps_Still_Clean_Faults_At_Case_End`（失败步骤触发 `StopCaseOnFailure` 跳过后续兄弟，用例结束仍清理）、`Cancellation_During_Case_Still_Cleans_Faults`；`FaultInjectionCaseIsolationE2ETests.Fault_From_Case_A_Does_Not_Leak_Into_Case_B`（A 注入后断言失败，B 收帧正常；失败步骤为断言 `WaitForFrame`，注入步骤已执行）。
- [x] 不带 `FaultId` 的规则可以被全部清除；清理失败会终止后续用例并产生可见错误。
  - 证据：`FaultInjectorTests.ClearAll_Removes_Rules_That_Were_Never_Tagged`、`ReceivePathFaultInjectorTests.ClearAll_Invalidates_Pending_DelayedFrame`、`ClearFaultStepExecutorTests.ClearFault_clears_all_when_FaultId_null`、`TestSuiteEngineFaultIsolationTests.End_Of_Case_Cleanup_Throws_Fails_Case_And_Aborts_Run` / `Start_Of_Case_Cleanup_Throws_Fails_Case_And_Aborts_Run`。
- [x] bus-a 注入不影响 bus-b；空目标只走默认通道；非法目标在运行前被拦截。
  - 证据：`MultiChannelAssertionContextTests.AddFault_on_bus_a_does_not_affect_bus_b` / `ClearFaults_by_id_clears_handles_on_all_routed_channels` / `ResolveChannelId_WithNull_ReturnsDefaultChannelId` / `SendFrameAsync_NullChannelName_RoutesToDefault`；`TargetChannelValidatorTests.*`；`InjectFaultStepExecutorTests.InjectFault_passes_TargetChannel_to_context`。
- [x] 原始帧用例无 DBC 可运行并保留 hex/ASC 证据；信号用例缺 DBC 不能运行。
  - 证据：`NoDbcRunTests.Raw_Frame_Trace_Run_Succeeds_Without_Dbc`；`HilRedesignIntegrationTests.Raw_Frame_NoDbc_Run_Keeps_Asc_And_Hex_Report_Readable`（按实际响应帧字节断言 ASC 数据行与报告中的原始 hex 数据）；`SuitePreflightServiceTests.Raw_Frame_Case_Without_Dbc_Is_Runnable` / `Nested_Signal_Case_Without_Dbc_Identifies_Case_Channel_And_Path`。
- [x] 嵌套步骤、多通道、环境信号和动态表达式分别覆盖；DBC 覆盖在预检、运行、报告中完全一致（界面覆盖限定为 Hardware 多通道模式）。
  - 证据：`CaseRequirementScannerTests.*`（嵌套/循环/环境信号/动态表达式）、`DbcBindingResolverTests.*`（Override > Suite > Global）、`HilRunnerChannelDbcTests.ApplyDbcBindings_Uses_Override_Then_Suite_Then_Global_Per_Channel`、`SuitePreflightServiceTests.Channel_Override_Binding_Is_Used_For_Signal_Case` / `Environment_DbcSignalsSource_Requires_Dbc_Even_When_Raw_Case_Selected`；报告按通道路由 `HtmlReportGeneratorMultiChannelTests.RenderCase_WithDbcsByChannel_DecodesUsingChannelSpecificDbc`、`HilViewModelTests.RunAsync_WithPerChannelDbcs_ReportUsesMultiChannelOverload`；VM 级端到端覆盖 `HilRedesignViewModelTests.Channel_Dbc_Override_Survives_Confirmation_And_Run_Request`（设覆盖 → 确认 → 运行请求 `HardwareChannels[1].DbcPath` 为覆盖值）、`Trial_Uses_Channel_Dbc_Override`（试运行通道 DBC 为覆盖值）、`Preflight_Uses_Channel_Dbc_Override_After_Confirmation`（覆盖前报 `DBC_REQUIRED`，覆盖后消失；切到 TraceReplay 后 `IsOverrideActive` 为 false 且预检重新报 `DBC_REQUIRED`）。
- [x] 硬件报告不会把“主机路径规则已安装”写成“ECU 物理故障已发生”。
  - 证据：`HilEvidenceReportTests.Report_Lists_Injection_Cases_By_Step_Without_Global_Switch` / `Report_With_No_Injection_Cases_Shows_Zero_And_Boundary`；`HilStatusText.Step` 对 `InjectFault` / `ClearFault` 输出“已执行 / 执行失败 / 未执行”，不输出“通过”；`HilViewRedesignTests.Results_Panel_Provides_Case_Linkage_Artifacts_And_Log_Actions` 断言结果页固定显示能力边界说明（硬件模式下故障注入仅改变主机发送/接收路径，不等同于篡改 ECU 的物理故障）。

## §9.2 UI/UX

- [ ] 用户不阅读 JSON 也能回答：选了哪些用例、哪个包含注入、是否需要 DBC、每条通道用哪份 DBC、日志在哪里。
  - 部分验证：`HilRedesignViewModelTests.Selected_Case_Count_And_Tags_Are_Computed` / `Changing_Channel_Dbc_Invalidates_Confirmation_And_Shows_Source` / `Log_Directory_Display_Uses_Shared_Resolver`；`HilViewRedesignTests.Cases_Panel_Exposes_Selection_Count_Target_And_Preflight` / `Results_Panel_Provides_Case_Linkage_Artifacts_And_Log_Actions`。未覆盖：单通道套件的通道 DBC 行未实现（设计 §5.3 要求单通道保留简洁一行），界面看不到单通道套件 DBC 的来源/覆盖；`DbcSummary` 对“纯原始帧用例 + 已配置 DBC”仍显示“DBC 已按通道配置”。
- [ ] 修改任何相关输入后，旧预检与通道确认立即失效；运行中使用的是点击运行时的快照。
  - 部分验证：`HilRedesignViewModelTests.Changing_Channel_Dbc_Invalidates_Confirmation_And_Shows_Source`（改通道 DBC 使通道映射确认失效）、`Editing_Directory_After_Run_Start_Does_Not_Change_Frozen_Request`（运行快照冻结）、`Preflight_Completion_Exposes_Visible_Issues_And_Blocks_Run`（预检完成与阻断）。修改输入后旧预检被丢弃（`_preflightGeneration` + 500 ms 防抖）无自动测试，留待补充。
- [x] 无 DBC 的纯原始帧用例不会被灰色运行按钮拦住；缺 DBC 的信号用例会指出具体用例和通道。
  - 证据：`HilRedesignViewModelTests.Raw_Frame_Case_Can_Run_Without_Dbc`；`SuitePreflightServiceTests.Nested_Signal_Case_Without_Dbc_Identifies_Case_Channel_And_Path`。
- [x] 预检提醒与阻断问题均可见；试运行早退有状态；禁用按钮有文字原因。
  - 证据：`HilViewRedesignTests.Cases_Panel_Exposes_Selection_Count_Target_And_Preflight` / `Results_Panel_Provides_Case_Linkage_Artifacts_And_Log_Actions` / `Mode_And_Environment_Labels_Are_Chinese_And_Editor_Is_Mode_Gated`（XAML 断言 `PreflightIssues`、`RunDisabledReason` 绑定、`ToolTipService.ShowOnDisabled`、`TrialRunStatus`）；`HilRedesignViewModelTests.Preflight_Completion_Exposes_Visible_Issues_And_Blocks_Run`、`Result_Selection_And_Tab_State_Are_Visible`（`RunDisabledReason` 文本值）；`SuitePreflightServiceTests.Dynamic_Signal_Name_Is_Warning_Not_Critical` / `InjectFault_Without_Verification_Is_Warning`（Warning 级预检）；`HilFlashGateTests.Hil_Trial_Is_Refused_When_Flash_Holds_The_Gate`、`HilViewModelTrialTests`（试运行早退状态）。
- [x] 结果页用例与步骤联动，单轮结束自动到结果；日志入口对应当次运行而非当前文本框。
  - 证据：`HilRedesignViewModelTests.Result_Selection_And_Tab_State_Are_Visible` / `Selecting_Result_Case_Shows_Only_That_Case_And_Run_Switches_Tab` / `Editing_Directory_After_Run_Start_Does_Not_Change_Frozen_Request`。
- [ ] 1280×720 和 1920×1080 下，核心路径不出现横向滚动；字段标签、长路径、错误列表和按钮均不被裁切。
  - 未执行：需要真实 WPF 窗口人工走查（见下节）。
- [ ] 键盘可完成套件/DBC 选择、用例勾选、查看预检和运行；复选框仅点击框或明确标签切换，点击无关空白不误切换。
  - 未执行：需要真实 WPF 窗口人工走查（见下节）。
- [ ] 使用现有主题资源，不新增硬编码颜色；状态有文字和 AutomationProperties，不只靠颜色/图标。
  - 部分：XAML 结构测试已断言文字标签与禁用原因显示；主题资源与 AutomationProperties 需真实界面走查确认，未执行。

## §9.3 验证方式

- [x] Core：递归需求分析、目标通道、用例生命周期、清理失败 — 见 §9.1 证据与定向测试记录。
- [x] Infrastructure：所有模式注入能力、无 DBC 运行、实际通道绑定、日志产物 — `HilChannelComposerTests.*`、`NoDbcRunTests`、`HilRunnerChannelDbcTests.*`、`HilRunnerArtifactTests`、`HilRedesignIntegrationTests`。
- [x] App：快照冻结、预检完成与阻断、按钮原因、用例/结果联动、日志入口、视图结构与可访问性 — `HilRedesignViewModelTests`、`HilViewRedesignTests`（预检代际丢弃无自动测试，见 §9.2；可访问性仅结构层，见 §9.2 未执行项）。
- [x] CLI：删除开关后的参数行为、指纹和报告一致性 — `HilRunSnapshotTests.Legacy_Enable_Faults_Option_Is_Unknown`、`HilInputFingerprintTests.Snapshot_Without_Fault_Switch_Has_Stable_Identity`、CLI HIL 定向测试 49 通过。
- [x] 使用独立 `--artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify` — 见定向测试记录。
- [ ] 最后执行 WPF 实际界面走查；不能把 XAML 结构测试当成 UI 验收的全部。
  - 未执行，原因见下节。

## Task 11 Step 3 真实窗口走查（未执行）

以下 8 项需要启动独立构建输出并人工操作真实 WPF 窗口（1280×720 / 1920×1080）。本次仅完成自动化测试与文档，未执行 GUI 走查，全部保留未勾选：

- [ ] 1. 纯原始帧套件不选 DBC，预检可运行，运行完成自动进入结果。
- [ ] 2. 信号套件缺 DBC，运行前显示具体用例/通道；补 DBC 后消失。
- [ ] 3. 多通道修改覆盖 DBC，确认前不能运行，确认后预检和结果显示同一来源。
- [ ] 4. 勾选用例变化后旧预检不能覆盖新结果；运行中设置只读但用例可看。
- [ ] 5. 无连接端口时有明确空态和连接入口。
- [ ] 6. 日志默认目录可见，关闭记录无打开按钮，运行后打开的是本次目录。
- [ ] 7. 仅用键盘走完选择、检查、运行、查看结果；点击复选框文字不误触无关区域。
- [ ] 8. 硬件模式含注入的用例和报告明确显示“仅主机路径规则，不等同于 ECU 物理故障”的边界说明。

截图路径：未产生（未执行）。

## 实现修复记录（Task 11 审查发现）

- `src/PeakCan.Host.App/ViewModels/HilViewModel/ChannelBindingFlow.cs`：`RefreshChannelBindings` 重建通道行时保留本会话的 `DbcPathOverride`（仅同一套件内，切换套件不沿用旧覆盖）；`BuildTrialChannelsAsync` 改为读取行覆盖（在主线程取快照）。此前确认通道映射或刷新连接后覆盖 DBC 会丢失，导致覆盖值到不了试运行/正式运行。`BuildHardwareChannels` 既有逻辑按行 `EffectiveDbcPath` 取 DBC，行保留后正式运行生效。
- `src/PeakCan.Host.App/Services/HIL/SuitePreflightService.cs`：`CheckFiles` 不再要求 Hardware 模式提供输入文件（此前 Hardware 模式预检报 `MODE_PATH_MISSING` 阻断）。
- `src/PeakCan.Host.App/ViewModels/HilViewModel.cs`、`ChannelBindingFlow.cs`：
  - `DbcSummary` 的“已配置 DBC”判定纳入 `row.IsOverrideActive` 与 `_declarations.Any(d.DbcPath)`（单通道/多通道套件在 `channels[].dbcPath` 声明 DBC 时不再误报“这些用例不需要 DBC”）。
  - 通道 DBC 界面覆盖只在 Hardware 多通道模式生效（`IsOverrideActive`）：预检 `BuildChannelOverrides`、冻结快照 `BuildFrozenRun`、正式运行 `BuildHardwareChannels`、试运行 `BuildTrialChannelsAsync` 统一按 `IsOverrideActive` 取值（行 `EffectiveDbcPath` 亦统一按 `IsOverrideActive` 计算）；切到非 Hardware 模式时整块通道映射面板隐藏，覆盖不参与预检与运行（VM 内部 `DbcSourceLabel` 标为“非硬件模式忽略”，不在 UI 展示）。
  - `RunPreflightAsync` 先填充 `PreflightIssues` 再设置 `WorkflowState`，避免异步测试在问题列表填充前读到终态。
  - 测试收紧：`WaitForPreflight` 超时直接失败；覆盖后预检断言 `WorkflowState == Ready` 且无 Critical 问题，并补切到 TraceReplay 后覆盖被忽略的断言；新增 `Single_Channel_Suite_Dbc_Is_Reflected_In_DbcSummary`。
- 回归测试：`HilRedesignViewModelTests.Channel_Dbc_Override_Survives_Confirmation_And_Run_Request`（设覆盖 → 确认 → 运行请求 `HardwareChannels[1].DbcPath` 为覆盖值）、`Channel_Dbc_Override_Does_Not_Leak_To_Another_Suite`、`Trial_Uses_Channel_Dbc_Override`、`Preflight_Uses_Channel_Dbc_Override_After_Confirmation`。反向验证：临时去掉覆盖保留逻辑后 `Channel_Dbc_Override_Survives...` 失败（`DbcPathOverride` 为 null）；临时还原试运行行覆盖读取后 `Trial_Uses_Channel_Dbc_Override` 失败（收到套件 DBC）；恢复后通过。

## 文档更新

- `README.md`：补充“运行设置与预检”“故障注入由用例步骤触发”说明，并与实现对齐（多通道套件在 Hardware 模式下显示通道 DBC 行、覆盖仅 Hardware 多通道模式生效、单通道套件无通道 DBC 行、`DbcSummary` 按 DBC 配置存在性粗判、预检与通道确认的失效条件区分、套件环境 `DbcSignalsSource` 仍需 DBC）；证据包配置说明移除“故障注入开关”。
- `docs/secoc-m2-demo-walkthrough.md`、`docs/secoc-fault-layout-recipe.md`：随 Task 3 删除 `--enable-faults`。
- `docs/user-manual-hil.html`：已说明故障注入不再使用运行级总开关。

## 未完成项汇总

- 真实 WPF 窗口走查：§9.2 的 3 项 + Task 11 Step 3 的 8 项（需人工执行并补截图路径）。
- §9.2 “旧预检与通道确认立即失效”中的预检代际丢弃无自动测试。
- 设计 §5.3 的单通道套件通道 DBC 行未实现（当前仅多通道套件显示通道与 DBC 行）。
- `DbcSummary` 对“纯原始帧用例 + 已配置 DBC”仍显示“DBC 已按通道配置”，未按用例实际 DBC 需求精确判断（预检无问题时靠 DBC 配置存在性判断）。
- 界面 DBC 覆盖仅在 Hardware 多通道模式生效（非 Hardware 模式不实现每通道覆盖，预检与运行均忽略并标注）。
- 工作树未提交；当前分支基于旧历史（`78b85964`），与 `main`（`4fc3d493`，v3.74.0）分叉，提交前需按文件挑选，不混入连接/发送/图标等既有未提交改动。
