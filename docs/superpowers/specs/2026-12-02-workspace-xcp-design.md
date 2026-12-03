# 第 5 批子 spec：XCP 工作区迁移

- 上级：`2026-11-29-canoe-workspace-design.md` §12.2 第 5 项、§9.2「标定」预设行
- 领域 spec：S2 `2026-09-23-peakcan-xcp-acquisition-kernel-s2.md`、S3
  `2026-09-24-peakcan-xcp-host-wiring-s3.md`、S4 `2026-09-25-peakcan-xcp-mdf-recording-s4.md`、
  S5 `2026-09-26-peakcan-xcp-calibration-writeback-s5.md`、S6
  `2026-09-26-peakcan-xcp-visualization-replay-s6.md`
- 状态：**已实施；实现后审查 APPROVE（2026-12-03），待提交**

本批只做「把既有 XCP 领域能力放进工作台并验收」：视图映射、能力矩阵、移动状态、
关闭策略、回放态写回守卫。**不重写**采集内核、MDF 记录、写回链路、回放/MAP/diff
算法，也不扩展 XCP 协议。

---

## 1. 现状（回源码核实）

| 事实 | 位置 |
|---|---|
| `xcp.realtime` 在批次 1 已注册为停靠视图，单实例、Docked、MenuOrder 45，能力 `Online\|Write` | `WorkspaceViewCatalog.cs:99-108` |
| 视图是 singleton `XcpViewModel`，生产 DI 一定注入 | `AppHostBuilder.cs:587-597, 726` |
| `XcpView` 主区是 4 个内部 Tab：实时采集 / 回放 / MAP 可视化 / 参数集 diff | `XcpView.xaml:247-372` |
| S6 D7 明确「主区改 TabControl」，顶部连接/记录/写回带不动 | S6 spec 69-72 |
| 入口基线把 `ShowXcpCommand` 映射到 `view:xcp.realtime`；静态基线 + 真实命令执行各有测试 | `EntryBaselineReconciliationTests.cs:335-463`、`AppShellViewLayoutTests.cs:337-382` |
| 全局 Start/Stop 已覆盖 XCP 采集（Stop 内部先停记录） | `MeasurementParticipantFactory.cs:143-162`、`XcpViewModel.cs:85-86` |
| 采集未运行（无 ActiveMaster）时写回在构造 writer 前拒绝；能力对账无 DOWNLOAD 时零流量拒绝 | `XcpWritebackViewModel.cs:89-110, 163-190, 217-221, 362-365` |
| 两阶段下发：首击只 `Reconcile` 出差异清单存 `PendingReport`，再击才 `Apply` | `XcpWritebackViewModel.cs:229-247` |
| MAP 只读红线：零 DOWNLOAD 帧 | S6 spec §4.8 / `XcpMapReaderTests` |
| diff 页没有应用/写回入口（只做 diff 与定位），写回统一走顶部 S5 链路 | `XcpDiffView.xaml:11-47`、`XcpDiffPanelViewModel.cs`（无 Apply/Write） |
| `ResolveClosePolicyCore` 未单独登记 XCP → 默认 `Hide` | `AppShell.xaml.cs:1689-1709` |
| `DomainStopForClose` 只处理 `uds.*`，XCP 没有领域停止分支；关闭 XCP 不会调用 `Acquisition.StopAsync` | `AppShell.xaml.cs:1740-1751` |
| `XcpView` 的 TabControl 没有绑定 `SelectedIndex`，code-behind 也没有 Tab 逻辑 | `XcpView.xaml:247`、`XcpView.xaml.cs` |
| 顶部「下发参数集」在 TabControl 之外（Grid.Row=2），切到回放 Tab 仍可见可点 | `XcpView.xaml:223-243` |
| 卡片写值区在实时 Tab 内（Row=3 的 TabItem 内容），`CanWrite` 驱动的是整块 `Visibility` 而非按钮禁用 | `XcpView.xaml:299-308, 363`、`XcpCardPanelViewModel.cs:116-118` |
| 没有「回放态禁止写回」的守卫；没有 XCP 移动状态测试 | 本批要补 |

**关键缺口**：

1. 回放 Tab 活动时，顶部「标定写回」带仍可点「下发参数集」；只要采集在跑
   （ActiveMaster 非空），就会真的写 ECU。与总 spec §9.2「回放态禁止写回」冲突。
2. 两阶段确认的 `PendingReport` 跨 Tab 保留：实时页首击对账 → 回放页 → 切回实时页
   第二击，会在没有任何新校验的情况下写入旧差异清单。
3. Tab 选择没有 VM 状态，移动/隐藏再唤回无法断言「状态不重置」。
4. 关闭策略与移动状态没有 XCP 专项验收；现有 `UdsViewMoveTests` 用内存宿主，
   不能替代真实 WPF 的控件级断言。

---

## 2. 视图映射、能力矩阵与边界

### 2.1 视图映射裁决

**保持单视图 + 内部 Tab（S6 D7）**，不把回放/MAP/diff 拆成独立工作区视图。

理由：

- S6 已按「XCP 上下文不可分割」拍板 TabControl；拆开会重新引入
  `XcpReplayView` 与 DBC `ReplayView` 的命名/上下文撞车。
- 总 spec §5 的「XCP Realtime、Graphics、MDF/Writeback、XCP Replay/MAP/diff」
  是领域能力分组，不是视图 ID 清单。
- 总 spec §9.3 把「内部子 Tab 是否提升为独立视图」交给领域子 spec。
- 拆视图会把同一 `XcpViewModel` 的四个面变成四个可独立关闭的实例，
  共享 A2L/采集/记录状态的生命周期反而更复杂。

**「回放态」定义（本批唯一口径）**：用户或绑定使
`XcpViewModel.SelectedMainTabIndex == ReplayTabIndex`（即回放 Tab 处于活动状态）。
它不是「文件已加载」、不是「MF4 正在播放」、也不是全局离线只读。MAP/diff Tab
**不算回放态**：MAP 是在线/离线只读可视化，diff 是文件对比，二者都没有协议写入口；
顶部写回带在这两页保持既有 S5 门禁。

**偏差回写**：总 spec §9.2「回放态禁止写回」在本批落实为「回放 Tab 活动时，
顶部下发与行内写值在 VM 层拒绝」。若产品原意是「只有实时采集 Tab 可写」，
需要单独裁决；本批不扩大到 MAP/diff。

### 2.2 能力矩阵（总 spec §10.4）

| 能力 | 实时采集 Tab | 回放 Tab | MAP 可视化 Tab | 参数集 diff Tab |
|---|---|---|---|---|
| 数据来源 | 在线 DAQ/STIM 采集（ActiveMaster） | 本地 MDF4 文件 | A2L 结构 + 在线 UPLOAD（有连接时）/离线仅结构 | 本地参数集 JSON |
| 协议写（DOWNLOAD） | 行内写值 + 顶部下发，受 S5 全部门禁 | **禁止**（本批守卫） | 不提供（研究性 UPLOAD，零 DOWNLOAD） | 不提供（只读 + 定位） |
| 本地文件操作 | 导出参数集、delta 提取/加载 | 同左（本地文件，不碰总线） | 同左 | 加载 diff 文件 |
| 采集/记录任务 | 全局 Start/Stop 管理；切 Tab 不停止 | 同左 | 同左 | 同左 |
| 空态 | A2L 未加载/未连接时面板给出状态行 | 未加载文件时空态 | 无 MAP 时空态 | 未加载文件时空态 |

**本批守卫只针对协议写回**（`ApplyParameterSetAsync` / `WriteSingleAsync`）。
导出参数集、delta 提取/加载是本地文件操作，不属于写回，回放 Tab 下保持可用。

### 2.3 共享上下文与持久化边界（总 spec §10.5/§10.6）

- **本批**不新增 XCP 的 `WorkspaceContext` / AI handoff / 证据类型（现有证据
  来源只有 Trace/UDS/NM）；现有 XCP handoff 缺口不在本批认领。总 spec §7.7
  把 XCP 列为 AI 分析来源的目标仍然有效，属后续批次。
- 卡片关注集经 `.tmtrace` bundle 的 `xcpWatch` 区块随会话保存/恢复（既有，S3-T1）；
  这不是工作区共享上下文。
- 视图可见性与布局位置由工作区布局状态保存（既有）；**内部 Tab 选择只保存在
  进程内**，本批不写入布局文件。应用重启后回到实时采集 Tab。
- 采集、记录是全局测量任务，不随视图隐藏/移动停止；停止入口是全局 Stop。

### 2.4 错误、空态与危险确认（总 spec §10.7）

- 回放态写回拒绝必须落到 `StatusText`（用户可见），不是静默失败；
  行内写值返回 `CalibrationWriteOutcome.Rejected` 并在卡片状态行显示。
- 「下发参数集」保持既有两阶段确认：首击对账、再击写入；本批不新增弹窗。
- 进入回放 Tab 时若存在待确认的 `PendingReport`，显式取消该确认并在状态行说明，
  下次下发必须重新对账（见 §3.2）。
- 记录故障、能力对账拒绝等既有错误路径不变。

---

## 3. 设计

### 3.1 Tab 选择状态

`XcpViewModel` 增加：

```csharp
public const int ReplayTabIndex = 1;   // 0 实时采集 / 1 回放 / 2 MAP / 3 diff

private int _selectedMainTabIndex;

public int SelectedMainTabIndex
{
    get => _selectedMainTabIndex;
    set
    {
        // WPF 在视觉树卸载/重挂时可能把 TabControl 的瞬态 -1 回写；
        // 那不是用户切换。忽略负值，避免回放守卫被短暂解除。
        if (value < 0) return;
        if (!SetProperty(ref _selectedMainTabIndex, value)) return;
        OnPropertyChanged(nameof(IsReplayTabActive));
        Writeback?.SetReplayActive(value == ReplayTabIndex);
    }
}

public bool IsReplayTabActive => SelectedMainTabIndex == ReplayTabIndex;
```

`XcpView.xaml` 的 `TabControl` 增加 `x:Name="MainTabControl"`，绑定
`SelectedIndex="{Binding SelectedMainTabIndex, Mode=TwoWay}"`。

选择状态归 VM：视图被隐藏/移动/重建后仍保留；这也是移动状态测试的探针。
`XcpViewModel` 构造末尾调用一次 `Writeback?.SetReplayActive(false)`（初始即实时页），
与 Tab 变化的推送共用同一入口。

**视觉树瞬态**：TwoWay 绑定在 Detach/Hide 期间可能把控件瞬时的 `-1`（未选中）
推回源。setter 忽略负值；真实 WPF 用例必须断言移动/隐藏后 VM 仍为 1。
如果实测发现控件自身在重挂后停在 `-1`（不是绑定问题），应在 `Loaded` 时
把 `SelectedIndex` 重新对齐 VM，而不是放宽「状态不重置」的断言。

XAML 布局测试钉住：`MainTabControl` 存在、`SelectedIndex` 是 TwoWay 绑定、
4 个 `TabItem` 的顺序为 实时采集 / 回放 / MAP 可视化 / 参数集 diff。
`ReplayTabIndex = 1` 与顺序由该测试守护。

### 3.2 回放态写回守卫（本批唯一行为改动）

#### 3.2.1 行为契约

- 进入回放 Tab（`SetReplayActive(true)`）后：
  - **新调用**一律拒绝，零 DOWNLOAD：
    - `WriteSingleAsync` 第一个分支返回
      `CalibrationWriteOutcome.Rejected("回放页禁止写回：切回实时采集页后再写值")`；
    - `ApplyParameterSetAsync` 第一个分支写入
      `StatusText = "回放页禁止写回：切回实时采集页后再下发。"` 后返回，不读文件、
      不取 master、不对账；
  - 若存在待确认的 `PendingReport`：清空，并写状态行
    「已切换到回放页，待确认的下发已取消；切回实时采集页后重新对账。」
- 切回实时采集页：恢复既有全部门禁（ActiveMaster、能力对账、指纹、两阶段确认）；
  **不停止采集**（S5 D1：写回与采集并发，不得因切 Tab 掐测量）。
- **已开始的写入不取消**：守卫只看调用入口；在途 `writer` / `Apply` 按既有 S5
  流程完成或失败并显示结果，不因切 Tab 中止、不回滚。若产品要求切回放立即中止
  在途写，必须另立范围并设计安全停止，不在本批顺带实现。
- 记录（MDF）属于实时采集上下文，不受该守卫影响；回放/MAP/diff Tab 自身没有
  协议写路径（MAP 零 DOWNLOAD、diff 只读）。

#### 3.2.2 两阶段确认跨 Tab 语义（R1 阻断 B1）

`PendingReport` 不跨「回放态」保留：

1. 实时页首击 → 对账出差异，`PendingReport != null`；
2. 切到回放页 → `SetReplayActive(true)` 清空 `PendingReport`，状态行说明已取消；
3. 切回实时页 → 再点「下发参数集」是**新的一次首击**，重新对账（零 DOWNLOAD），
   第二次点击才写入。

并发边界：如果对账 `await` 期间用户切到回放页，对账返回后必须丢弃结果、
不保存 `PendingReport`，写状态行说明。判定不能用「返回时 `IsReplayActive`
是否为真」——用户可能已经切回复实时页（快速往返），此时仍不应把跨越回放态的
对账结果变成待确认清单。实现用**回放纪元**：`SetReplayActive(true)` 仅在
`false → true` 跃迁时递增 `_replayEpoch`；`ApplyParameterSetAsync` 在入口
记录当前值，`ReconcileAsync` 返回后**先于任何 diffs 统计、状态文案和
`PendingReport` 赋值**比较纪元，不同即丢弃。这样不会出现「对账跨越回放页、
回来后直接凭旧清单写入」的窗口。

> 为什么清空而不保留：两阶段确认是「此刻差异清单」的确认。跨过一个禁止写回的
> 状态再回来，原清单既不是用户当前看到的，也可能已被采集更新；重新对账是最小
> 且可验证的安全语义。

#### 3.2.3 UI 镜像的范围（R1 重要 I1/I2）

- **顶部「下发参数集」**：在 TabControl 之外，回放 Tab 仍可见。保持命令
  `CanExecute` 不变（与「采集未运行」等既有失败一致），点击后由 VM 守卫写入
  明确的 `StatusText`。不做禁用：禁用会让用户只看到一个灰按钮、拿不到原因，
  而导出按钮与它同带且必须保持可用。
- **卡片行内写值**：写控件在实时 Tab 内部，回放 Tab 下不可见；本批**不新增**
  卡片级 `IsWriteAllowed`/`SetWriteAllowed`，也不改 `CanWrite` 的
  `Visibility` 语义。权威边界在 `WriteSingleAsync`——程序化调用同样被拒。
  如果未来卡片提升为跨 Tab 常驻，再补 UI 禁用态并单列验收。

#### 3.2.4 接线（R1 重要 I3）

- `XcpWritebackViewModel` 增加：
  - `public bool IsReplayActive { get; private set; }`
  - `private int _replayEpoch;`
  - `public void SetReplayActive(bool active)`：**仅在 `false → true` 跃迁时**
    递增 `_replayEpoch`；重复 `true` / 重复 `false` 无副作用（不递增、不清
    `PendingReport`、不改状态行）。跃迁到 `true` 时若存在 `PendingReport`，
    清空并写状态行。
- `XcpViewModel` 持有 `Writeback`，在构造末尾与
  `OnSelectedMainTabIndexChanged` 里推送 `SetReplayActive`。
- **不改 `AppHostBuilder` 的构造顺序**：writeback 在 `XcpViewModel` 之前创建，
  `XcpViewModel` 构造参数已持有它；由 `XcpViewModel` 主动推送，不产生解析环，
  也不需要懒解析 `Func<bool>`。
- 生产形状测试：`AppHostBuilderXcpTests` 解析 `XcpViewModel` 与其 `Writeback`，
  断言同一实例；设置 `SelectedMainTabIndex = 1` 后 `Writeback.IsReplayActive`
  为真，恢复 0 后为假。

### 3.3 关闭策略

`xcp.realtime` 保持 **`Hide`**（默认去向），不加 `DomainStop`/`Confirm`：

- 采集与记录是全局测量任务，隐藏视图不等于停止测量；停止的唯一入口是
  全局 Stop（3b 已接 `xcp.acquisition`，内部先停记录再停采集）。
- 与 Trace 的 Hide 语义一致：视图状态、A2L、卡片、记录继续保留。
- 关闭最后一个视图仍只显示空工作区，不退出应用、不断开硬件（总 spec §5.4）。
- Hide 路径不调用 DomainStop（`WorkspaceViewController.cs:311-316`）；
  `DomainStopForClose` 当前只登记 `uds.*`。这两点只是现状事实，不构成
  「改成 Remove 也安全」的保证——XCP 关闭策略必须保持 Hide，由专项测试钉住。

测试钉住：

1. `AppShell.ResolveClosePolicyForTest("xcp.realtime", false)` →
   `Destination == Hide`，且无 `DomainStop`/`Confirm` 修饰；
2. 真实壳 `ViewController.TryClose("xcp.realtime", _ => true)` → 控制器状态
   `Hidden`、锚点仍挂载、View/VM 同一实例；
3. 关闭前把 `Acquisition.IsAcquiring` 置真、替换 `BeforeStopAsync` 为计数探针；
   关闭后计数为 0；对照直接调用 `Acquisition.StopAsync()` 计数为 1，证明探针有效。

### 3.4 移动状态（真实 WPF）

`IWorkspaceDockHost.Detach` / `Reattach` 的契约是「只换承载位置，不重建
View/VM」。实现用 `DockingManager.CreateFloatingWindow` 建立浮动模型
（返回即 `IsFloating == true`，不启动用户拖拽）；宿主窗口尚未 Loaded 时，
浮动窗的 `Show()` 延迟到 Loaded。`Reattach` 仍会检测「已请求 Detach 但未浮动」
并抛 `InvalidOperationException`。真实 WPF 验收覆盖两条路径：

**A. 已 Loaded 宿主（正常移动）**

1. 真实壳注入 `XcpViewModel`，执行 `ShowXcpCommand`（当前顺序解析稳定 ID），Pump；
2. 取 `MainTabControl`（`x:Name`），把控件 `SelectedIndex` 设为 1（模拟用户切 Tab），
   Pump，断言 VM `SelectedMainTabIndex == 1` 且控件 `SelectedIndex == 1`；
3. 向卡片关注集加一个卡片，记录采集状态探针（`Acquisition.IsAcquiring`）；
4. 取 `LayoutAnchorable`，调用 `DockHost.Detach("xcp.realtime")`；
   **有界 Pump 直到 `anchorable.IsFloating == true`**（超时即失败，不直接 Reattach）；
5. `DockHost.Reattach("xcp.realtime")`，Pump；
6. 断言：`GetView` / `GetViewModel` 是同一实例；`MainTabControl` 仍是同一控件、
   `SelectedIndex == 1`；VM index == 1；卡片集合引用/顺序不变；
   采集状态探针不变。

**B. 未 Loaded 宿主（启动恢复路径）**

在壳的 `SourceInitialized`（DockHost/ViewController 已就位、窗口未 Loaded）里：
`Activate` → `Detach` → `Reattach`（`DockAll` 会关闭尚未显示的浮窗）→ 再 `Show`。
宿主 Loaded 回调**不得**对已关闭的浮窗调用 `Show()`；实现必须在
`floating.Closed` 时退订 `host.Loaded`，否则 UI 线程未处理异常崩溃。
回归用例：`Xcp_Detach_During_SourceInitialized_Then_Reattach_Does_Not_Show_A_Closed_Floating_Window`。

隐藏/唤回同样做控件级断言：`TryClose` → `Hidden`（锚点保留）→ `SetVisible(true)`
→ Pump → 同一控件 `SelectedIndex == 1`。

---

## 4. 测试与反向验证

### 4.1 自动测试

| 测试 | 覆盖 | 反向验证（先改坏 → 红 → 还原） |
|---|---|---|
| `XcpReplayWriteGuardTests.Apply_In_Replay_Is_Rejected_With_Zero_Download` | 回放态下发零流量 | 去掉 `ApplyParameterSetAsync` 守卫 → 第二击真实写帧（`slave.DownloadCount > 0`）→ 红 |
| `...WriteSingle_In_Replay_Is_Rejected_With_Zero_Traffic` | 行内写值 | 去掉 `WriteSingleAsync` 守卫 → `spy.WriteCount > 0` |
| `...Entering_Replay_Discards_A_Pending_Confirmation` | §3.2.2 跨 Tab | 进入回放时不清 `PendingReport` → 切回后首击直接写 → 红 |
| `...Switching_Back_To_Live_Restores_Writing` | 切回解禁 | 让 `IsReplayActive` 恒真 → 红 |
| `...Reconcile_Completing_Across_A_Replay_Excursion_Does_Not_Store_Pending` | §3.2.2 并发边界（含快速往返） | 去掉纪元检查（只看返回时 `IsReplayActive`）→ 快速往返用例红 |
| `XcpViewModel_Pushes_Replay_State_To_Writeback` | §3.2.4 推送 | 删 setter 里的 `SetReplayActive` 推送 → 红 |
| `XcpViewModel_Ignores_Transient_Negative_Tab_Index` | 视觉树卸载瞬态 | 去掉 `value < 0` 守卫 → 设为 -1 后回放态丢失、红 |
| `...Repeated_Replay_State_Pushes_Are_No_Ops` | 仅跃迁递增 | 每次 true 都递增/清 pending → 红 |
| `AppHostBuilderXcpTests.Production_DI_Wires_The_Replay_Guard` | 生产形状接线 | 去掉 ctor 初始同步/推送 → 红 |
| `AppShellDockShellTests.Xcp_Replay_Rejection_Is_Visible_In_The_Writeback_Band` | 拒绝原因在写回带内可见 | 只写 VM 字符串、不更新绑定 → 红 |
| `AppShellDockShellTests.Xcp_Detach_Reattach_Keeps_Vm_And_Tab_State` | §3.4 A 真实 WPF | 移动时重建 VM（工厂再调一次）→ 红；不等浮动直接 Reattach → 测试因异常失败 |
| `AppShellDockShellTests.Xcp_Detach_During_SourceInitialized_Then_Reattach_Does_Not_Show_A_Closed_Floating_Window` | §3.4 B 延迟 Show | 去掉 `floating.Closed` 退订 → 宿主 Loaded 对已关闭窗口 `Show()`，测试宿主未处理异常崩溃 |
| `AppShellDockShellTests.Xcp_Hide_Show_Keeps_Tab_State` | 隐藏/唤回控件级 | 隐藏时重建/重绑 TabControl 丢状态 → 红 |
| `AppShellDockShellTests.Xcp_Close_Policy_Is_Hide_And_Does_Not_Stop_Acquisition` | §3.3 | 策略改成 Remove 或调用 StopAsync → 红 |
| `XcpViewLayoutTests.The_main_area_is_four_tabs_in_order` | Tab 顺序/绑定 | 改 Tab 顺序或去掉 TwoWay → 红 |
| 既有 S5/S6 写回、MAP 零 DOWNLOAD、diff 测试 | 回归 | — |

**测试夹具要求（R1 阻断 B2）**：

- 写守卫测试必须使用真实 `XcpMaster + MemorySlaveTransport + XcpTransportSpy`、
  有效参数集文件、匹配指纹与 DOWNLOAD 能力——保证「去掉守卫就一定到达 writer」。
  现有 `XcpWritebackViewModelTests.Make` 是 `private static`，实施时把它提为
  internal 共享夹具（或改为接受 transport factory），新测试类不复制一份会漂移的
  fixture。
- 零写断言用协议层计数（`spy.WriteCount` / `slave.DownloadCount`），
  不是「master provider 未被调用」；provider 调用计数只作为附加断言。
- 对照组：同一夹具在守卫解除后两击下发，必须观察到 DOWNLOAD（>0），
  证明夹具本身能产生写流量。
- 对账跨回放态用例需要一个 test-local 的 `BlockingUploadTransport`
  （实现 `IXcpTransport`，在首个 UPLOAD `WriteAsync` 处用 `TaskCompletionSource`
  挂起）。请求链必须完整：
  `XcpMaster → XcpTransportSpy → BlockingUploadTransport → MemorySlaveTransport`；
  `FrameReceived` 从 `MemorySlaveTransport` 经 `BlockingUploadTransport`、
  `XcpTransportSpy` 逐层反向转发，保证 spy 保留请求统计、master 能收到响应。
  暴露「已阻塞」与「放行」两个信号；阻塞、放行、await 全部加有界超时。
  流程：启动首击 → 等阻塞信号 → `SetReplayActive(true)` → `SetReplayActive(false)`
  （模拟快速往返）→ 放行 → `await` 命令 → 断言 `PendingReport == null` 且状态行说明。
  不为该用例改生产构造（写回面板仍直接 new `CalibrationReconciler`）。
- 重复推送用例：`SetReplayActive(true)` 连续调用两次，再 `SetReplayActive(false)`
  两次；断言 epoch 只在第一次 true 递增、后续调用不清 `PendingReport`/不改状态行。
  这条防止「幂等」被实现成「每次 true 都取消有效对账」。

定向回归过滤：

`Xcp|AppShellDockShell|AppShellViewLayout|EntryBaseline|Measurement|
WorkspaceHostReferenceIdentity|XcpViewLayout`

（真实移动用例在 `AppShellDockShellTests` 内，过滤式覆盖该文件；
`WorkspaceHostReferenceIdentity` 只测内存宿主，不能替代真实 WPF 断言。）

---

## 5. 验收

| 步骤 | 预期 |
|---|---|
| 采集运行中 → 切到回放 Tab → 点「下发参数集」 | 写回带内的状态行（WPF 控件级，不只是 VM 字符串）显示「回放页禁止写回：切回实时采集页后再下发。」，零 DOWNLOAD；不进入对账 |
| 实时页首击对账 → 切回放页 → 切回实时页 | 待确认清单已取消；再次点击是重新对账（零 DOWNLOAD），第二击才写入 |
| 回放 Tab 下程序化调用 `WriteSingleAsync` | `Rejected`，零写帧；卡片 UI 在回放页不可见，无新增禁用态 |
| 回放 Tab 下导出参数集 / 加载 delta | 正常（本地文件操作，不碰总线） |
| 采集运行中 → 隐藏 XCP 视图 → 唤回 | 采集/记录继续；控件级 `SelectedIndex` 与卡片状态保留 |
| 移动 XCP 视图到浮动再停回（等待 `IsFloating`） | View/VM 同一实例；回放 Tab、卡片、采集状态不重置 |
| 关闭 XCP 视图 | `Hide`：锚点保留、View/VM 存活、`Acquisition.StopAsync` 未被调用 |
| 关闭最后一个视图 | 空工作区 + 窗口入口；不退出、不断开硬件 |
| 全局 Stop | XCP 采集停止（先停记录），状态行如实显示 |

本批只认领总 spec §12.2#5（XCP 移动状态 + 写回守卫）与 §9.2「标定」行的
XCP 回放守卫；**不认领 §13.2#5/#13**——离线只读工作区视图的前提（3a-2）
仍不成立，本批没有新增全局离线机制。

---

## 6. 明确不做

- 不拆回放/MAP/diff 为独立工作区视图（S6 D7）。
- 不重写 XCP 采集/记录/写回/回放/MAP/diff 算法；不改协议。
- 不改 S5 D1「写回与采集并发」的语义；回放态守卫只阻止新写，不停止采集、
  不中止在途写入。
- 不做全局离线只读机制（3a-2 仍搁置）；本批是 XCP 视图内回放 Tab 的写回守卫，
  不是跨视图离线开关。
- 不做内部 Tab 选择的工作区持久化；不做卡片关注集以外的状态新增。
- 不给卡片/顶部按钮新增禁用态与 CanExecute 变化（理由见 §3.2.3）。
- 不改扫描/记录配置、A2L 选择或能力对账门禁。
- 不为 diff「定位对象卡片」新增自动切回实时 Tab 的行为（保持只读定位语义）。

---

## 7. R1 评审处置对照

| 编号 | 结论 | 处置 |
|---|---|---|
| B1 | `PendingReport` 跨 Tab 语义未定义 | §3.2.2：进入回放清空待确认；对账入口/完成时比较 epoch（不是完成时 `IsReplayActive` 布尔）；用例覆盖 |
| B2 | 仅凭 master provider 未调用不能证明零 DOWNLOAD | §4.1：真实 master/spy 夹具 + 协议计数 + 对照组必须写出 DOWNLOAD |
| B3 | 真实 WPF 移动验收不可执行 | §3.4：控件级 Tab 断言、有界等待 `IsFloating`、Hide/Show 控件级断言 |
| I1 | 卡片 `CanWrite` 是可见性，不是禁用 | §3.2.3：不改卡片 UI；权威边界在 `WriteSingleAsync` |
| I2 | 参数集命令通知与新增卡片状态 | §3.2.3：顶部按钮不禁用，点击由 VM 拒绝并显示原因 |
| I3 | DI 接线含糊 | §3.2.4：`XcpViewModel` 主动推送，不改组合根顺序，无解析环 |
| I4 | 缺 §10 强制盘点 | §2.2-§2.4：能力矩阵、共享上下文、持久化边界、错误/危险确认 |
| I5 | 在途写与可见性措辞 | §3.2.1：只拒新调用，在途按 S5 完成；Hide 是整体不可见，不是停止 |
| 次要 1 | 入口证据表述过强 | §1：补 `AppShellViewLayoutTests` 命令执行测试 |
| 次要 2 | 无 master 描述过窄 | §1：补能力对账/零帧行 |
| 次要 3 | 过滤式缺真实宿主类 | §4.1：加入 `AppShellDockShell`/`XcpViewLayout` |
| 次要 4 | 验收「点按钮」与实现不等价 | §5：状态行原因 + 零 DOWNLOAD + 程序化调用断言 |
| 产品歧义 | 仅回放 Tab 还是所有非实时 Tab | §2.1：本批只认回放 Tab；MAP/diff 保持既有门禁 |

**R2 结论：APPROVE（0 阻断）**。6 条非阻断建议已吸收：

1. `SetReplayActive` 的幂等明确为「仅 `false → true` 跃迁递增」，并补重复推送用例；
2. 写守卫夹具提为 internal 共享（或 transport factory），`BlockingUploadTransport`
   完整逐层转发 `FrameReceived`，阻塞/放行/await 均有界超时；
3. 删除「误改 Remove 也安全」的暗示，改为现状事实 + 必须 Hide；
4. AI handoff 排除限定「本批」，不写成领域永久不参与；
5. 真实 WPF 验收增加「拒绝原因在写回带 `StatusText` 内可见」的控件级断言；
6. §7 的 B1 处置改为入口/完成时 epoch 比较，避免实施者退化成完成时布尔检查。

**实现后审查（code-reviewer，2026-12-03）**：APPROVE（0 CRITICAL / 0 HIGH）；
1 MEDIUM（§3.4 B 延迟 Show 对已关闭浮窗崩溃）+ 2 LOW 已修，复审 APPROVE。
实现与初稿的偏差：`Detach` 不再走 `LayoutContent.Float()` 的用户拖拽入口，
改用 `DockingManager.CreateFloatingWindow` + 宿主 Loaded 后 `Show()`；
§3.4/§4 已同步，并补未 Loaded 宿主的回归用例。
