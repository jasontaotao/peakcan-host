# PeakCan Host 12 月 18–19 日开发追溯与实现评审

**结论**　[产品复审 §03](../specs/2026-12-18-peakcan-host-product-review.html#risks) 的 3 个 P0 和 5 个 P1 均能对应到实现和回归用例。复核发现，重连后的目标选择、旧证据版本、小页内存、HIL 对齐和 XCP 关窗仍有缺口。下表及修复记录按本次工作区修正后的状态描述。硬件、实机负载与人工交互仍需另行验收。

- 北京时间 2026-12-18 00:00 至 12-19 19:51 首次取样。用 `git log --reverse --oneline 09990eb3..341bfbb1` 定位 23 个非合并提交和 1 个合并提交，提交间差异涉及 318 个文件。部分提交包含多项修复，表格按行为拆行。
- [设计与分阶段验收口径](../specs/2026-12-19-host-workbench-hil-design.md) 根据原始设计、开发对话和被采纳的要求补录，保留会话时间与定位信息。后续路线图中尚未采纳的建议不计入本轮缺陷。
- 取样时工作区另有在研的 CI 诊断与桌面复查，单独列在表尾，未纳入本次修复提交。对照时使用 [CI 使用说明](../../hil-regression-ci.md)，历史用法可由 `git show 341bfbb1:docs/hil-regression-ci.md` 复原。

## 归档清单

| 原位置 | 原件和用途 | 移动前后核对的 SHA-256 |
|---|---|---|
| `docs/peakcan-multichannel-mapping.html` | [多通道映射关系图](../specs/2026-12-18-peakcan-multichannel-mapping.html)，保留原路径跳转 | `B66B63C27E06A41D987945390AF829B1AC8F44511C5201E84882E8278BACD0D8` |
| `~/.claude/plans/tender-coalescing-shore.md` | [证据查询实施计划](2026-12-18-evidence-query-chat-tool.md)，承接 [12 月 17 日架构计划](2026-12-17-shell-module-architecture.md) Phase 3.3 | `7B5AD6862B19FE8E2C3C64DFC606E71603405F9A38791585624154E5B31E571D` |
| `artifacts/product-review/peakcan-host-review-2026-12-18.html` | [产品复审与建议](../specs/2026-12-18-peakcan-host-product-review.html)，含截图、复现场景及风险编号，本机原路径保留跳转 | `FD6BEBCAC4F1FDA5F6A268398F2ACF6C1AF03F821F5832069B7748702DBA0EA9` |

产品复审 HTML 原件包含一处 CRLF。按仓库的 `.gitattributes` 统一为 LF 后，SHA-256 为 `5F35C473EE04909E855563E53BCA7F06942CE6B78E4D6C5D1688AB068CB35CD0`。上表保留移动时的原始值。

## 从修复结果回查设计

| 风险与复现 | 源码核对和本轮处理 | 验证依据 |
|---|---|---|
| 设备重连后，单路 UDS 自动改绑。HIL 已选端口丢失时可能改选首个端口，即使同号也可能已换设备 | 首次单路连接仍可用默认值。UDS 连接代际失效后要求确认。HIL 按实际通道对象核对，撤销失效选择，阻止旧目标直接运行 | [路由](../../../tests/PeakCan.Host.App.Tests/Composition/AppHostBuilderTests.cs) · [HIL 端口替换](../../../tests/PeakCan.Host.App.Tests/ViewModels/HilViewModelTrialTests.cs) |
| UDS 地址变更后待写值仍为 `AA BB`。筛选为空时重建目录可能选中隐藏的 DID | 切换通道和寻址统一清除旧 ECU 的读写值、例程、DTC、会话。目录更新后重用当前筛选，空结果清除选择 | [寻址失效](../../../tests/PeakCan.Host.App.Tests/ViewModels/Uds/TransportAddressingInvalidationTests.cs) · [WPF 筛选](../../../tests/PeakCan.Host.App.Tests/Views/Uds/UdsViewStructuralTests.cs) |
| 未登记来源返回的版本 0 无法回查，或将请求中的任意版本当作真实版本 | 按来源解析版本。未登记帧源只接受自身的版本 0。注册新版本后，旧键返回空页并提示失效 | [证据版本与工具返回值](../../../tests/PeakCan.Host.App.Tests/Workspace/EvidenceQueryTests.cs) |
| 查 1 条时仍复制整表或构造所有帧摘要 | 桌面固定当前帧表只读引用，只有快照的提供者仍可回退。MCP 跳过通道统计。共享一次扫描，保留精确总数，仅为命中页建摘要。时间仍随帧数线性增长 | [桌面端](../../../tests/PeakCan.Host.App.Tests/Workspace/EvidenceQueryTests.cs) 1 千、10 万、100 万帧和 [MCP](../../../tests/PeakCan.Host.Mcp.Tests/Context/HeadlessEvidenceQueryTests.cs) 日志样本预热后，单页查询线程分配均小于 128 KiB。此门槛不含文件加载和整进程内存 |
| 同 ID 的经典 CAN 混入 FD 波形，最大差值从预期 12 变为 235。同一微秒多个接收帧被用于步骤对齐 | 比较与定位共用端口、ID、标准／扩展、经典／FD 及方向筛选，排除远程帧和错误帧。步骤边界不唯一时放弃该边界，保留其他可用对齐方式 | [混合帧、双侧回跳、重复边界](../../../tests/PeakCan.Host.App.Tests/ViewModels/HilWaveComparisonTests.cs) |
| 同一套件的相对路径与完整路径生成不同基线键，影响桌面与 CLI 互认 | 新锁和分组按完整路径与模式生成键。保留原相对路径锁读取和解除功能，不改写历史文件。自定义 suite key 仍独立 | [新旧基线兼容](../../../tests/PeakCan.Host.App.Tests/ViewModels/HilRegressionTests.cs) |
| XCP 写盘阻塞时，宽限期结束或窗外样本入队会丢掉待写样本。释放异常使录制无法结束。延迟样本会写出负时间，触发晚到时可能错过终点 | 在锁内关闭入队，排空后结束。环快照和后续流均取左闭右开区间，已有终点的环快照直接收尾。释放失败保留首个错误，完成本轮等待，允许下次触发 | [可控时钟、阻塞写入及异常重试](../../../tests/PeakCan.Host.Core.Tests/Xcp/Record/XcpTriggerRecordEngineTests.cs) |

## 提交、实现与回归测试

链接指向当前树。需对照历史版本时，用相应提交号执行 `git show <提交号> -- <路径>`。下表的 P0、P1 编号沿用产品复审原件。

| 北京时间 | 提交 | 设计对应点与复核范围 | 实现入口 | 测试入口 |
|---|---|---|---|---|
| 12-18 10:18 | `1fda0727` | 映射图 R9。各通道分别统计，断开后清理对应曲线 | [BusStatisticsCollector](../../../src/PeakCan.Host.Infrastructure/Statistics/BusStatisticsCollector.cs) · [StatsViewModel](../../../src/PeakCan.Host.App/ViewModels/StatsViewModel.cs) | [BusStatisticsCollector](../../../tests/PeakCan.Host.Infrastructure.Tests/BusStatisticsCollectorTests.cs) · [ChannelConnectionCoordinatorStats](../../../tests/PeakCan.Host.App.Tests/Services/ChannelConnectionCoordinatorStatsTests.cs) |
| 17:15、17:18 | `69f1018e` `c4f2a643` | 架构 §2.6、Phase 3.3。双端共用摘要工具，后一个提交为合并。版本与小页分配见上方修复记录 | [QueryEvidenceTool](../../../src/PeakCan.Host.Analysis/ChatTools/QueryEvidenceTool.cs) · [AppEvidenceQuery](../../../src/PeakCan.Host.App/Workspace/Context/AppEvidenceQuery.cs) · [HeadlessEvidenceQuery](../../../src/PeakCan.Host.Mcp/Context/HeadlessEvidenceQuery.cs) | [QueryEvidenceTool](../../../tests/PeakCan.Host.App.Tests/Services/ChatTools/QueryEvidenceToolTests.cs) · [EvidenceQuery](../../../tests/PeakCan.Host.App.Tests/Workspace/EvidenceQueryTests.cs) · [HeadlessEvidenceQuery](../../../tests/PeakCan.Host.Mcp.Tests/Context/HeadlessEvidenceQueryTests.cs) |
| 19:37 | `3de5fd94` | 工作台。窄窗下保留追踪和发送操作，调整主题与空态 | [TraceView](../../../src/PeakCan.Host.App/Views/TraceView.xaml) · [TransmitView](../../../src/PeakCan.Host.App/Views/TransmitView.xaml) | [TraceViewLayout](../../../tests/PeakCan.Host.App.Tests/Views/TraceViewLayoutTests.cs) · [TransmitViewBinding](../../../tests/PeakCan.Host.App.Tests/Views/TransmitViewBindingTests.cs) |
| 21:35 | `63878669` | UDS。可见行与在途读写绑定，切换 ECU 后清理上下文 | [DidPanelViewModel](../../../src/PeakCan.Host.App/ViewModels/Uds/DidPanelViewModel.cs) · [UdsDidView](../../../src/PeakCan.Host.App/Views/Uds/UdsDidView.xaml.cs) | [DidPanelViewModel](../../../tests/PeakCan.Host.App.Tests/ViewModels/Uds/DidPanelViewModelTests.cs) · [UdsViewStructural](../../../tests/PeakCan.Host.App.Tests/Views/Uds/UdsViewStructuralTests.cs) · [TransportAddressingInvalidation](../../../tests/PeakCan.Host.App.Tests/ViewModels/Uds/TransportAddressingInvalidationTests.cs) |
| 21:40 | `4393c50a` | 绘图。离线叠加与在线实心圆点，批内保留极值 | [TraceOverlay](../../../src/PeakCan.Host.App/Views/TraceOverlay.cs) · [SampleBuffer](../../../src/PeakCan.Host.App/ViewModels/SignalChartViewModel/SampleBuffer.cs) | [TraceOverlay](../../../tests/PeakCan.Host.App.Tests/Views/TraceOverlayTests.cs) · [SignalChartRender](../../../tests/PeakCan.Host.App.Tests/Views/SignalChartRenderTests.cs) · [SignalChartSampleBuffer](../../../tests/PeakCan.Host.App.Tests/ViewModels/SignalChartSampleBufferTests.cs) |
| 12-19 07:05 | `b41ecb96` | P0-01、P1-02。按来源采样，分通道和格式统计周期 | [ChartSeriesFlow](../../../src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/ChartSeriesFlow.cs) · [RawFrameFlow](../../../src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/RawFrameFlow.cs) | [TraceViewerViewModelChartWiring](../../../tests/PeakCan.Host.App.Tests/ViewModels/TraceViewerViewModelChartWiringTests.cs) · [TraceViewerRawFrame](../../../tests/PeakCan.Host.App.Tests/ViewModels/TraceViewerRawFrameTests.cs) |
| 07:05 | `b41ecb96` | P0-02。撤销输出后阻止队列继续写，正常播完仍排空 | [ReplayOutputSession](../../../src/PeakCan.Host.App/Services/ReplayOutputSession.cs) | [ReplayOutputSession](../../../tests/PeakCan.Host.App.Tests/Services/ReplayOutputSessionTests.cs) · [ReplayViewModelOutput](../../../tests/PeakCan.Host.App.Tests/ViewModels/ReplayViewModelOutputTests.cs) |
| 07:05、07:40 | `b41ecb96` `090c97e7` | P0-03。请求、响应和流控绑定同一路，测试主机补路由。重连后重新确认 | [DiagnosticChannelRoute](../../../src/PeakCan.Host.App/Services/Uds/DiagnosticChannelRoute.cs) · [DiagnosticChannelSelector](../../../src/PeakCan.Host.App/ViewModels/Uds/DiagnosticChannelSelector.cs) | [AppHostBuilder](../../../tests/PeakCan.Host.App.Tests/Composition/AppHostBuilderTests.cs) · [IsoTpSinkAdapter](../../../tests/PeakCan.Host.App.Tests/Composition/IsoTpSinkAdapterTests.cs) · [SecondaryFlashStack](../../../tests/PeakCan.Host.App.Tests/Composition/SecondaryFlashStackTests.cs) |
| 07:05 | `b41ecb96` | P1-03、P1-05。证据来源版本与按页查询，本轮补齐旧来源和固定页内存检查 | [EvidenceQueryPaging](../../../src/PeakCan.Host.Analysis/Evidence/EvidenceQueryPaging.cs) · [AppEvidenceQuery](../../../src/PeakCan.Host.App/Workspace/Context/AppEvidenceQuery.cs) | [EvidenceQuery](../../../tests/PeakCan.Host.App.Tests/Workspace/EvidenceQueryTests.cs) · [HeadlessEvidenceQuery](../../../tests/PeakCan.Host.Mcp.Tests/Context/HeadlessEvidenceQueryTests.cs) |
| 07:44 | `f997392d` | P1-01。同 ID 可使用不同 DBC，恢复时核对哈希，失败保留原始帧 | [TraceChannelDbcs](../../../src/PeakCan.Host.App/Services/Trace/TraceChannelDbcs.cs) · [TraceSessionService](../../../src/PeakCan.Host.App/Services/Trace/TraceSessionService.cs) | [TraceSessionService](../../../tests/PeakCan.Host.App.Tests/Services/Trace/TraceSessionServiceTests.cs) · [DbcDecodeBackgroundService](../../../tests/PeakCan.Host.App.Tests/Services/DbcDecodeBackgroundServiceTests.cs) · [J1939ReassemblyService](../../../tests/PeakCan.Host.App.Tests/Services/J1939/J1939ReassemblyServiceTests.cs) |
| 08:00 | `273ca4e5` | P1-04。试运行、执行、报告共用已确认的实际端口。丢失端口后重新选择 | [ChannelBindingFlow](../../../src/PeakCan.Host.App/ViewModels/HilViewModel/ChannelBindingFlow.cs) | [HilViewModelTrial](../../../tests/PeakCan.Host.App.Tests/ViewModels/HilViewModelTrialTests.cs) · [HilViewModel](../../../tests/PeakCan.Host.App.Tests/ViewModels/HilViewModelTests.cs) |
| 08:12 | `b52f5215` | 工作区。隔离 AvalonDock 适配，扩大预设菜单点击区 | [DockLayoutController](../../../src/PeakCan.Host.App/Workspace/Wpf/DockLayoutController.cs) · [AppShell](../../../src/PeakCan.Host.App/AppShell.xaml) | [AppShellDockShell](../../../tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs) |
| 08:14 | `dd2781b8` | UDS 测试。慢任务进入加载器后再启动下一轮，避免竞态 | [UdsLogAnalysisViewModel](../../../src/PeakCan.Host.App/ViewModels/Uds/UdsLogAnalysisViewModel.cs) | [UdsLogAnalysisViewModel](../../../tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsLogAnalysisViewModelTests.cs) |
| 10:07 | `113defa4` | 离线 UDS。校验日志指纹、通道与事务，复核前后各两秒 | [UdsEvidenceFile](../../../src/PeakCan.Host.App/Services/Uds/UdsEvidenceFile.cs) · [UdsEvidenceWindow](../../../src/PeakCan.Host.App/Services/Uds/UdsEvidenceWindow.cs) | [UdsEvidenceReview](../../../tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsEvidenceReviewTests.cs) · [UdsEvidenceReviewView](../../../tests/PeakCan.Host.App.Tests/Views/UdsEvidenceReviewViewTests.cs) |
| 10:41 | `ff4f2295` | HIL 失败步骤。保留同通道最近 50 帧，并核对上次完整通过记录 | [HilFailureReviewViewModel](../../../src/PeakCan.Host.App/ViewModels/HilFailureReviewViewModel.cs) · [HilRunDetail](../../../src/PeakCan.Host.App/Services/HIL/HilRunDetail.cs) | [HilFailureReview](../../../tests/PeakCan.Host.App.Tests/ViewModels/HilFailureReviewTests.cs) · [FramesAroundFailure](../../../tests/PeakCan.Host.Core.Tests/HIL/FramesAroundFailureTests.cs) |
| 11:25 | `7e6d8bcb` | HIL 故障定位。验证用例 ASC、DBC 和实际通道，拒绝歧义帧 | [HilTraceTarget](../../../src/PeakCan.Host.App/Services/HIL/HilTraceTarget.cs) · [HilTraceNavigator](../../../src/PeakCan.Host.App/ViewModels/HilTraceNavigator.cs) | [HilTraceNavigation](../../../tests/PeakCan.Host.App.Tests/ViewModels/HilTraceNavigationTests.cs) |
| 12:00 | `5927b7a8` | HIL 波形。比较有效重叠区，标记超过容差的区间 | [HilWaveReader](../../../src/PeakCan.Host.App/Services/HIL/HilWaveReader.cs) · [HilWaveAnalysis](../../../src/PeakCan.Host.App/Services/HIL/HilWaveAnalysis.cs) | [HilWaveComparison](../../../tests/PeakCan.Host.App.Tests/ViewModels/HilWaveComparisonTests.cs) · [HilWaveAnalysis](../../../tests/PeakCan.Host.App.Tests/ViewModels/HilWaveAnalysisTests.cs) |
| 12:38 | `4fa506e8` | HIL 对齐。核验步骤接收边界，从差异定位两侧贡献帧 | [HilStepTimeline](../../../src/PeakCan.Host.Core/HIL/HilStepTimeline.cs) · [HilWaveComparisonViewModel](../../../src/PeakCan.Host.App/ViewModels/HilWaveComparisonViewModel.cs) | [HilStepTimeline](../../../tests/PeakCan.Host.Core.Tests/HIL/HilStepTimelineTests.cs) · [HilWaveComparison](../../../tests/PeakCan.Host.App.Tests/ViewModels/HilWaveComparisonTests.cs) |
| 13:25 | `72118efc` | 故障证据。导出 ZIP 和 HTML，校验内容后只读恢复 | [HilEvidenceFile](../../../src/PeakCan.Host.App/Services/HIL/HilEvidenceFile.cs) · [HilEvidenceSession](../../../src/PeakCan.Host.App/Services/HIL/HilEvidenceSession.cs) | [HilEvidencePackage](../../../tests/PeakCan.Host.App.Tests/ViewModels/HilEvidencePackageTests.cs) |
| 15:12 | `02a9af41` | 趋势和跨版本对比。分组与锁定基线，区分待复测和不可比项 | [HilTrendAnalysis](../../../src/PeakCan.Host.App/Services/HIL/HilTrendAnalysis.cs) · [HilRunHistoryStore.Baselines](../../../src/PeakCan.Host.App/Services/HIL/HilRunHistoryStore.Baselines.cs) | [HilFailureTrends](../../../tests/PeakCan.Host.App.Tests/ViewModels/HilFailureTrendsTests.cs) · [HilRegression](../../../tests/PeakCan.Host.App.Tests/ViewModels/HilRegressionTests.cs) |
| 15:42 | `6f66b2fb` | 回归准入。桌面与 CLI 复用快照和判定，区分放行、拦截、无法判定 | [HilRegressionCommand](../../../src/PeakCan.Host.Cli/HilRegressionCommand.cs) · [HilRegressionPolicy](../../../src/PeakCan.Host.Core/HIL/Regression/HilRegressionPolicy.cs) | [HilRegressionCommand](../../../tests/PeakCan.Host.Cli.Tests/HilRegressionCommandTests.cs) · [HilRegression](../../../tests/PeakCan.Host.App.Tests/ViewModels/HilRegressionTests.cs) |
| 18:11 | `a909a5fb` | 多轮稳定性。按实际执行次数统计，逐轮复盘耗时及信号 | [HilStability](../../../src/PeakCan.Host.Core/HIL/Regression/HilStability.cs) · [HilTimingAnalysis](../../../src/PeakCan.Host.App/Services/HIL/HilTimingAnalysis.cs) | [HilStability](../../../tests/PeakCan.Host.Core.Tests/HIL/HilStabilityTests.cs) · [HilTimingReview](../../../tests/PeakCan.Host.App.Tests/ViewModels/HilTimingReviewTests.cs) · [HilStabilityCommand](../../../tests/PeakCan.Host.Cli.Tests/HilStabilityCommandTests.cs) |
| 18:11 | `fd48b1f6` | 测试隔离。虚拟 ECU 计数按实例区分，等待脚本编辑器初始化 | 仅测试 | [EcuSimulatorHost](../../../tests/PeakCan.Host.Infrastructure.Tests/HIL/EcuSimulatorHostTests.cs) · [StatefulVirtualEcu](../../../tests/PeakCan.Host.Infrastructure.Tests/HIL/StatefulVirtualEcuTests.cs) · [AppShellDockShell](../../../tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs) |
| 19:22 | `d0d16dfa` | 耗时证据与批量诊断。核验输入，单列覆盖不足，分项报告可离线复核 | [HilTimingEvidence](../../../src/PeakCan.Host.App/Services/HIL/HilTimingEvidence.cs) · [HilBatchDiagnosis](../../../src/PeakCan.Host.App/Services/HIL/HilBatchDiagnosis.cs) | [HilTimingEvidence](../../../tests/PeakCan.Host.App.Tests/ViewModels/HilTimingEvidenceTests.cs) · [HilBatchDiagnosis](../../../tests/PeakCan.Host.App.Tests/ViewModels/HilBatchDiagnosisTests.cs) |
| 19:22 | `341bfbb1` | XCP §D6。停采排空，补齐窗口边界和异常关闭 | [XcpTriggerRecordEngine](../../../src/PeakCan.Host.Core/Xcp/Record/XcpTriggerRecordEngine.cs) | [XcpTriggerRecordEngine](../../../tests/PeakCan.Host.Core.Tests/Xcp/Record/XcpTriggerRecordEngineTests.cs) |
| 在研 | `工作区` | CI 诊断 JSON、HTML、历史趋势和桌面复查。仅对测试时快照有效 | `HilCiDiagnosis` · `HilCiViewModel` · `HilCiDiagnosisReport` | `HilCiReviewTests` · `HilCiDiagnosisTests` |

## 回归结果与验收边界

在隔离的 `341bfbb1` 源码副本上合入当时工作区的代码、测试和本轮修复，使用 .NET 10 运行。按 TRX 的 `testId` 去重，9 组共 2,437 次，35 次重复。**2,393 项通过，0 项失败，9 项按原测试标注跳过**。统计包含在研的 CLI 诊断和桌面复核用例，单独检出本次提交时用例数会有差异。本次为变更相关回归，未跑全解决方案。

| 项目 | 去重后通过 | 跳过及原因 |
|---|---:|---|
| App | 1,636 | 3 项依赖 PCAN-USB FD 设备。沙箱内 WebView2 初始化超时的脚本面板用例已在本机环境随整组 576 项复跑通过 |
| Core | 526 | 4 项 WaitForSignal 异步测试、1 项 SendSequence 旧用例、1 项手动重建基准数据 |
| Infrastructure | 94 | 0 |
| CLI | 120 | 0 |
| MCP | 15 | 0 |
| Analysis | 2 | 0 |

**尚未验证**　未在真实 PEAK／ZLG 双通道和 ECU 上发帧、断电重连或刷写。回放的阻塞写、跨路响应、通道替换使用模拟对象。窄窗与快捷键依据布局、交互测试和源码复核，未完成全分辨率人工走查、长时在线绘图或实车总线负载测量。在研 CI 结果仅适用于测试时快照。

本机测试记录位于 `artifacts/feature-review-20261219/`，包括九份 `final*.trx`、按用例 ID 去重的 `tests.csv` 和相对 `341bfbb1` 覆盖的 59 个工作区文件哈希 `workspace.sha256`。该目录由 Git 忽略。下列命令可以在其他检出目录复跑相同范围。

<details>
<summary>在 peakcan-host 根目录复跑相同范围的 PowerShell 命令</summary>

```powershell
$groups = @(
    @('App', 'ChannelConnectionCoordinatorStatsTests|StatisticsServiceTests|StatsViewModelTests|QueryEvidenceToolTests|ChatToolsRegressionTests|ToolCatalogReconciliationTests|AppHostBuilderTests|EvidenceQueryTests|DeferredEvidenceQueryTests|ChatToolBaseErrorContractTests|TransportAddressingInvalidation|OdxPanelRefresh|TransportParamsEditing'),
    @('App', 'SignalChart|SignalGraphicsViewLayout|TraceOverlay|TraceViewLayout|TraceViewer|TransmitViewBinding|UdsViewStructural|DidPanelViewModel|AppShellDockShell|AppShellShortcut|DbcLayout'),
    @('App', 'ReplayOutputSession|ReplayViewModelOutput|IsoTpSinkAdapter|FlashTransactionTracking|SecondaryFlashStack|SinkWiringService|DbcDecodeBackground|J1939Reassembly|TraceSession|UdsOffline|UdsEvidence|UdsLogAnalysis|UdsViewModelOrchestrator|DbcViewModel|SignalViewModel|AppShellViewModel|TraceViewModelDbc|WorkspaceStaging'),
    @('App', 'Hil'),
    @('Core', 'Hil|AscFormat|TransactionLock|XcpTriggerRecord|FramesAroundFailure|StepTimeline|TestSuiteEngine|AssertResponseTime|UdsOffline|IsoTp'),
    @('Infrastructure', 'BusStatisticsCollector|AscFrameSink|EcuSimulatorHost|DualChannelLoopback|MultiChannelAssertionContext|HilReportService|StatefulVirtualEcu|HilRunnerService'),
    @('Mcp', 'HeadlessEvidenceQuery|ToolCatalogTests|SurfaceSnapshotTests|McpLayeringTests|StdioEndToEnd|DistributionSmoke')
)
foreach ($group in $groups) {
    $project = $group[0]
    $filter = ($group[1].Split('|') | ForEach-Object { "FullyQualifiedName~$_" }) -join '|'
    dotnet test "tests/PeakCan.Host.$project.Tests" --filter $filter
    if ($LASTEXITCODE) { throw "$project 测试失败" }
}
foreach ($project in 'Cli', 'Analysis') {
    dotnet test "tests/PeakCan.Host.$project.Tests"
    if ($LASTEXITCODE) { throw "$project 测试失败" }
}
```

</details>
