# 4e-4 子 spec：AI Handoff 遗留欠账收口

- 上级：`2026-12-02-workspace-ai-handoff-design.md` §10 的 4e 批次
- 前序：4e-1 / 4e-2 / 4e-3
- 状态：已实施（`eccfc5b4 fix(workspace): close the AI handoff debts`，2026-12-02 提交；2026-12-28 按 main 核对回填。原状态：设计待审，尚未实施）
- R1 审核：`4e-4-spec-review-fable-r1.md`（REQUEST_CHANGES，3 阻断 + 4 重要），已逐条修订
- R2 审核：`4e-4-spec-review-fable-r2.md`（REQUEST_CHANGES，0 阻断 + 1 重要 + 3 次要），已逐条修订

本批不新增产品机制（共享光标、源指纹、文件监听）。只做：UDS 离线报告的源生命周期
适配、两项测试补齐、一层死代码清理。

---

## 1. 欠账清单与裁决

| # | 欠账 | 来源 | 本批裁决 |
|---|---|---|---|
| A | 离线源删除 → unresolved | 4e-3 §11 | **做（仅 UDS 离线报告）** |
| A' | TraceViewer registry 源卸载 → unresolved | 4e-3 §11 同类 | **不做**（无 Trace-origin 链接消费，见 §3.2） |
| B | 共享光标（`TimeCursorChanged`）的 unresolved | 4e-3 §11 / 2b 欠账 | **不做**（共享光标本身未实现，见 §3.3） |
| C | `Dispose` 取消在途聊天的测试 | 4e-1 台账「未修」 | **做**（只改测试，见 §3.4） |
| D | 迁移守卫只扫 5 类属性 | 4e-1 台账「未修」 | **做**（重写扫描器，见 §3.5） |
| E | `IChatToolContext` 转发层死代码 | 4e-1 台账「未修」 | **做**（迁移 16 处调用后删除，见 §3.6） |

---

## 2. 事实核对（回源码）

| 事实 | 位置 |
|---|---|
| `MarkUnresolved` 唯一生产调用点是实时会话结束 | `AppShell.xaml.cs:834-836` |
| `Report` 是 `[ObservableProperty]`；每次分析**先置 null**，成功后提交新报告 | `UdsLogAnalysisViewModel.cs:165, 847, 912` |
| loader 失败/取消在读取阶段 → `Report` 保持 null；分析器阶段取消 → 提交 `IsPartial=true` 的部分报告 | `UdsLogAnalysisViewModel.cs:924-943`；`UdsOfflineAnalyzer.cs:28-39` |
| `StopForWindowClose` 把 `Report` 置 null；只在最后一个 UDS 视图移除时被调 | `UdsLogAnalysisViewModel.cs:981-998`；`AppShell.xaml.cs:1731-1758` |
| `AppShell.Dispose` 只释放上下文，不调 `StopForWindowClose` | `AppShell.xaml.cs:265-288` |
| `WorkspaceContext` 没有任何时间光标成员 | `WorkspaceContext.cs:3-8` 注释明确「时间光标…属后续批次」 |
| `TraceSessionRegistry.UnloadAsync` 是离线 trace 源的真实卸载点 | `TraceSessionRegistry.cs:121-136` |
| 工作台 Trace 证据用实时会话 GUID，不用 registry GUID | `TraceSelectionPublisher` 注入 `_sourceIdProvider`；`AppShell.xaml.cs:775-776` |
| **NM 证据确实使用 registry GUID** | `NmAnalysisService.cs:99-115, 187-205` |
| resolver 在 Anchor 判空/`IsUnresolved` **之前**分流 NM | `EvidenceLinkResolver.cs:68-72` |
| UDS 无响应帧时 `Anchor` 为 null | `UdsLogAnalysisViewModel.cs:709-731` |
| `TraceViewerViewModel` 仍实现 `IChatToolContext`，20 个成员全部转发 | `TraceViewerViewModel.cs:37`；`ChatToolContextFlow.cs:22-71` |
| 生产侧 3 处 `((IChatToolContext)this).GetNmSnapshotAsync` | `NmPanelFlow.cs:1024, 1946, 1982` |
| 测试侧共 **13 处 / 6 个测试类**把 VM 当 `IChatToolContext` | 见 §3.6 表 |
| VM ctor 保证 `_chatToolContext` 非空并 Attach 自身 | `TraceViewerViewModel.cs:284-286` |
| `TraceChatToolContext.GetFrames` 合并宿主的 J1939 虚拟帧 | `TraceChatToolContext.cs:218-224` |

---

## 3. 逐项设计

### 3.1 A：UDS 离线报告的源生命周期

**关键时序**（R1 B1）：`AnalyzeAsync` 每次进入都先 `Report = null`，成功后才提交新报告。
所以「重新分析同名文件」是 **A → null → A**，不是 A → A；`null` 既可能是分析开始，
也可能是失败/取消/关窗。**不能把 `Report=null` 当作源卸载信号。**

**设计**：新增 `Workspace/Context/UdsOfflineSourceTracker.cs`（internal）：
订阅 `UdsLogAnalysisViewModel.PropertyChanged`，**只在 `Report` 变为非 null 时提交**；
null 一律忽略。真正的关闭由 AppShell 在最后一个 UDS 视图移除时显式通知。

```csharp
internal sealed class UdsOfflineSourceTracker : IDisposable
{
    private readonly WorkspaceContext _context;
    private readonly UdsLogAnalysisViewModel _vm;
    private string? _committedSourceId;

    public UdsOfflineSourceTracker(WorkspaceContext context, UdsLogAnalysisViewModel vm)
    {
        _context = ...; _vm = ...;
        _committedSourceId = vm.Report?.SourceId;   // 初始已有报告：只记录，不标失效
        vm.PropertyChanged += OnReportChanged;
    }

    private void OnReportChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Report=null 是分析起点/失败/取消，不是卸载；只有提交新报告才算换源。
        if (e.PropertyName != nameof(UdsLogAnalysisViewModel.Report)) return;
        // 部分报告是取消产物：成为当前报告，但不算「旧源被替换」。
        if (_vm.Report is { } report)
            Commit(report.SourceId, invalidatePrevious: !report.IsPartial);
    }

    internal void Commit(string newSourceId, bool invalidatePrevious = true)
    {
        if (string.Equals(_committedSourceId, newSourceId, StringComparison.Ordinal)) return;
        if (invalidatePrevious && _committedSourceId is { } oldId)
            _context.MarkUnresolved(oldId);
        _context.MarkResolved(newSourceId);
        _committedSourceId = newSourceId;
    }

    /// <summary>真正的关闭/丢弃（最后一个 UDS 视图移除）。分析起点不算。</summary>
    public void OnSourceClosed()
    {
        if (_committedSourceId is { } id) _context.MarkUnresolved(id);
        _committedSourceId = null;
    }

    public void Dispose() => _vm.PropertyChanged -= OnReportChanged;
}
```

语义表（以真实 `AnalyzeAsync` 时序为准）：

| 场景 | 提交序列 | `_committed` | unresolved 动作 |
|---|---|---|---|
| 首次分析 A 成功 | null → A | A | 无 |
| 同名重载 A（成功） | A → null（忽略）→ A | A | 无（不制造假失效） |
| 换文件 B 成功 | A → null（忽略）→ B | B | `MarkUnresolved(A)`，`MarkResolved(B)` |
| 换文件 loader 失败/无报告 | A → null（忽略） | A | 无（源文件仍可用；报告只是没加载） |
| 换文件取消但产生部分报告 | A → null（忽略）→ B(partial) | B | 无（不标 A）；`MarkResolved(B)` |
| 最后一个 UDS 视图移除 | `OnSourceClosed()` | null | `MarkUnresolved(A)` |
| 关闭后再分析同/新文件 | null → X | X | `MarkResolved(X)` |
| 初始已有报告 | — | 初始 A | 无 |

**部分报告**：分析器在取消时返回 `IsPartial=true` 的报告（不抛异常），
`AnalyzeAsync` 会照常提交它。tracker 把这类提交当作「当前报告切换」而不是
「旧源替换」：`MarkResolved(new)` + 更新 `_committed`，但**不** `MarkUnresolved(old)`。
否则用户取消一次「换文件分析」就会把旧链接误报成「来源已卸载」。

**接线**：

- `AppShell.InitializeDockShell` 在 `_workspaceContext` 创建之后、**AI 可选分支之外**：
  ```csharp
  if (UdsLogAnalysis is { } uds)
      _udsOfflineSourceTracker = new UdsOfflineSourceTracker(_workspaceContext, uds);
  ```
- `DomainStopForClose`（只在最后一个 UDS 视图移除时执行）在
  `StopUdsDomainForClose(shell.Uds)` 之后调用 `_udsOfflineSourceTracker?.OnSourceClosed()`。
- `DisposeWorkspaceContext` 在 `_workspaceContext = null` 之前
  `_udsOfflineSourceTracker?.Dispose(); _udsOfflineSourceTracker = null;`。

**不承诺应用退出**（R1 B3）：`AppShell.Dispose` 不调 `StopForWindowClose`，进程退出时
内存状态也不可观察。本批不新增退出路径调用，验收只认「最后一个 UDS 视图移除」。

**文件名身份的边界**（R1 B1）：`SourceId` 是 `Path.GetFileName`，没有内容指纹。
同名重载按「同一逻辑源」处理（不标失效）；但**不承诺旧快照跨内容仍能定位到原事务**——
`TrySelectTransaction` 只校验报告 `SourceId` 与序号，同名不同内容的报告可能命中
同序号的不同事务。这是 4e-3 已接受的 SourceId 域边界，本批不扩大。

**为什么不做文件监听/指纹**：同名不同文件无法区分；监听文件删除会把「另一个目录的
同名文件」误报成同一份报告。源身份与指纹是工作区文件批次的范围。

**I1：Anchor=null 的 UDS 证据也要能进 `StaleSource`**（R1 重要）：
`EvidenceLinkResolver` 当前先判 `Anchor` 为空再查 unresolved，导致无响应帧的旧 UDS
链接永远显示「没有可定位的帧坐标」。按 2b 的「源级 > 帧级」优先级，调整为：

```csharp
if (evidence.Origin == HandoffOrigin.Nm) return ResolveNm(evidence);

// 源级失效优先于帧坐标缺失：UDS 没有响应帧时 Anchor 为 null，
// 但旧报告的 SourceId 仍应报「来源已卸载」而不是「没有坐标」。
if (_context.IsUnresolved(evidence.SourceId))
    return new LinkResult(LinkOutcome.StaleSource, ...);

if (evidence.Anchor is not { } anchor)
    return new LinkResult(LinkOutcome.TargetGone, "这条证据没有可定位的帧坐标…");
```

`WorkspaceContext` 增加 `public bool IsUnresolved(string sourceId)`；现有
`IsUnresolved(EvidenceRef)` 转调它。NM 仍先分流，不受影响。

### 3.2 A'：TraceViewer registry 源卸载（不做）

`UnloadAsync` 是真实卸载点，但按现有链接路径没有消费者：

- 工作台 Trace 证据用实时会话 GUID；
- UDS 证据用报告文件名；
- **NM 证据确实用 registry GUID**（`NmAnalysisService` 的 `MasterSourceId`），
  但 resolver 在 `IsUnresolved` 之前分流 NM，NM 链接只查当前 NM 事件列表。
  所以 `MarkUnresolved(registryGuid)` 不会改变任何现有链接的结果。

等未来 NM 改为按离线源生命周期定位、或 TraceViewer 产生 Handoff 证据时再接。
本批不做，避免往没有消费者的集合里写数据。

### 3.3 B：共享光标 unresolved（不做）

`WorkspaceContext` 没有任何 Workspace 级时间光标实现（`WorkspaceContext.cs:3-8`
明确写「时间光标…属后续批次」）；2b 子 spec 的 §6.1 发布表与 §6.4 设计图里有
`TimeCursorChanged`，但 2b 实现只交付了选中证据/unresolved/定位失败三类状态。
Mobile 项目里的 `Chart.Cursor` 是局部图表游标，不是 Workspace 共享光标。

现在做「共享光标的 unresolved」等于先设计并实现共享光标：光标值对象、发布者
（Trace 滑块 / Signal 采样点）、订阅者（跨视图跟随）与失效样式。只做无效分支
会成为零触发主体的死代码（3a-2 的同类裁决）。

**记录**：总 spec §13.2#14 的「共享光标进入 unresolved」仍未满足；本批不把它
与 AI 链接部分一起宣称完成。解冻条件：任一工作区视图开始发布/消费
`TimeCursorChanged`。

### 3.4 C：Dispose 取消在途聊天的测试

现有 `Disposing_The_Conversation_Cancels_InFlight_Chat` 只断言重复 `Dispose` 不抛，
**没有在途请求**。改为：

1. 构造带 `BlockingChatProvider` 的 VM；发起发送，`await provider.Started.WaitAsync(5s)`；
2. `Dispose()`；
3. `await provider.Cancelled.WaitAsync(5s)`：provider 在
   `catch (OperationCanceledException) when (ct.IsCancellationRequested)` 置位，
   明确观察取消，不用「发送完成」代替；
4. `await send.WaitAsync(5s)`；断言 `IsChatBusy == false`；
5. 断言没有回答内容（`ChatMessages` 里 assistant 气泡的 `Content` 不含
   `PartialDelta` 文本）。**注意**：`RunChatLoopAsync` 在开始就创建一个空的
   streaming assistant 气泡，取消后不会删；测试只断言「无回答内容」，不承诺
   空气泡被清理。该清理不在本批范围。
6. 再 `Dispose()` 一次，断言幂等。

所有等待各自有 5 秒上限；「不取消」表现为 `TimeoutException` 红，不是挂死。

### 3.5 D：迁移守卫重写

现状 `ChatSettingsMigrationTests.ReadBindingPaths`：只读 5 个属性、每个属性只取
第一个 `{Binding}`、跳过所有含 `.` 的路径、用四种 VM 的并集判断——绑错层级也假绿。

重写为「绑定基线 + 层级解析」：

1. **遍历两类载体**：每个元素的全部 XML 属性（`DataTrigger` 的 `Binding` 也是
   普通属性，不能按 `Setter`/`Style` 子树排除），以及元素形式的 `<Binding>` /
   `<MultiBinding>` 子节点。
   一个属性里的多个绑定按**嵌套 `{}` 配对**逐个解析（`FindMatchingBrace` 计数，
   不能用 `IndexOf('}')`——`RelativeSource={RelativeSource AncestorType=UserControl}`
   会在内层 `}` 被截断）。
2. **解析 `Path=` 与位置参数**；`{Binding}` 空路径记录为「当前项」，不查属性。
3. **按上下文类型校验**：
   - 从元素向上找最近 `DataTemplate`；按拥有它的最近 `ItemsControl` 的
     `ItemsSource` 映射：`ChatSavedKeys` → `SavedKeyInfo`，`ChatMessages` →
     `ChatMessageViewModel`，`Tools` → `ToolCallEntry`（嵌套模板必须先命中
     `Tools`，不能落到外层 `ChatMessages`）；
   - 不在模板内 → `AiConversationViewModel`；
   - `RelativeSource AncestorType=UserControl`：只有 `DataContext`（面板 VM 对象）
     与 `DataContext.X`（面板 VM 属性）合法；
   - **没有 RelativeSource 的裸 `DataContext` 不静默丢弃**：记为「未支持绑定」
     并让测试红（当前 XAML 没有这种写法；EvidenceProvider 带 RelativeSource，
     合法）；
   - **只跳过 `Setter.Value` 上的绑定**（目标可能是 ContentPresenter）；不得按
     祖先 `Style` 整棵排除——`DataTrigger.Binding` 必须在面板 VM 上校验。
4. 点分路径只校验第一段（`Tools.Count` 校验 `Tools` 属于 `ChatMessageViewModel`）。
5. **硬编码完整绑定基线（不去重）**：基线项为
   `(文档序号, 元素类型, 属性名, 路径, 上下文类型)` 的有序列表，
   与当前 XAML 完全一致；三个 `SendSuggestionCommand` 按钮、两处
   `IsCustomChatProvider`、空 `CommandParameter` 等重复项全部保留。
   新增/删除绑定必须同步更新基线——防止「每种上下文至少一条」的弱断言掩盖漏扫。
   基线一次由扫描器输出后，**人工逐条对照 XAML 核实**，不把扫描器自己的漏扫
   当权威来源。
6. 反向用例：消息模板里的错误 `Content`、Tools 模板里的错误 `Name`、
   `DataTrigger` 错误路径、`DataContext.X` 错误命令、无 RelativeSource 的
   裸 `DataContext` 路径、嵌套 RelativeSource 内写错属性——各自应红。

当前 XAML 的完整绑定清单以 R1 报告 §「实际 XAML 绑定清单」为准（约 50 条），
实施时按上述基线格式落成测试常量。

### 3.6 E：删除 `IChatToolContext` 转发层

**完整调用点清单**（R1 B2；生产 3 + 测试 13）：

| 文件 | 位置 | 迁移 |
|---|---|---|
| `NmPanelFlow.cs` | 1024, 1946, 1982 | `_chatToolContext!.GetNmSnapshotAsync(...)` |
| `NmPanelFlowTests.cs` | 243, 284, 311 | `vm.ChatToolContext.GetNmSnapshotAsync(...)` |
| `NmProfileOptOutTests.cs` | 100 | `vm.ChatToolContext.GetNmSnapshotAsync(...)` |
| `NmDbcSignalCacheTests.cs` | 77, 79, 92, 98 | 同上 |
| `GetNmToolWindowCacheTests.cs` | 30, 53 | `var ctx = vm.ChatToolContext;` |
| `TraceViewerJ1939FlowTests.cs` | 131-132 | `vm.ChatToolContext.GetFrames(...)` |
| `TraceViewerGbt27930ClosedLoopTests.cs` | 68, 97 | `var ctx = vm.ChatToolContext;` |

**测试接缝**：在 `TraceViewHostFlow.cs` 增加

```csharp
/// <summary>测试接缝：窗口侧工具上下文（ctor 已把本 VM 注册为宿主）。</summary>
internal TraceChatToolContext ChatToolContext => _chatToolContext!;
```

测试改用同一实例，不另建未 Attach 的上下文——否则 J1939 虚拟帧闭环会静默丢帧。

**删除**：`ChatToolContextFlow.cs` 整个文件（20 个成员）、
`TraceViewerViewModel.cs:37` 的 `, IChatToolContext`、相关 using 与过时注释。
VM ctor 的 `AttachTraceViewHost(this)` 与 Dispose 的 Detach 保持不变。

---

## 4. 测试与反向验证

| 测试 | 覆盖 | 反向验证 |
|---|---|---|
| `UdsOfflineSourceTrackerTests`：真实 `AnalyzeAsync` 驱动 A→B | 换文件标记旧源 | 删 `MarkUnresolved(old)` → 红 |
| `...A→null→A` 同名重载 | 不产生假失效 | 把 null 当卸载 → 红 |
| `...A→失败` | 不产生假失效 | 同上 |
| `...A→取消产生 partial` | 部分报告不标旧源 | 把 partial 当完整提交 → 红 |
| `...OnSourceClosed`（纯单测） | 方法语义 | 删 `MarkUnresolved` → 红 |
| `...初始已有报告` | 初始不标失效 | 无条件 MarkUnresolved → 红 |
| `AppShellDockShellTests.Replacing_The_Offline_Report...` | 生产订阅真的接上（注入 UDS VM → 提交 A → 提交 B） | 删 AppShell 订阅 → 红 |
| `AppShellDockShellTests.Dispose_Stops_Tracking_Offline_Source` | Dispose 后旧 context 不再变化 | 删 tracker 退订 → 红（断言旧 context 集合/事件，不看「不抛」） |
| `AppShellDockShellTests.Closing_A_Non_Last_Uds_View_Does_Not_Mark...` | 真实 `TryClose`：非最后不标 | 把 OnSourceClosed 移到无条件路径 → 红 |
| `AppShellDockShellTests.Closing_The_Last_Uds_View_Marks...` | 真实 `TryClose`：最后才标 | 删 DomainStopForClose 里的 OnSourceClosed → 红 |
| `EvidenceLinkResolverTests`：UDS Anchor=null + unresolved | StaleSource 优先 | 把判空移回前面 → 红 |
| `AiChatLifecycleTests` 改写 | 取消真实在途请求 + 重复 Dispose 幂等 | 删 `Cancel()` → 超时红 |
| `ChatSettingsMigrationTests` 重写 | 全属性 + 层级 + 完整基线 | XAML 注入错误绑定 → 红 |
| 6 个 NM/Gbt 测试类迁移后原样 | 转发层删除不破 J1939/NM | — |

定向回归：`Workspace|UdsOfflineSource|AppShellDockShell|EvidenceLinkResolver|
AiChatLifecycle|ChatSettingsMigration|NmPanel|NmProfile|NmDbcSignal|GetNmTool|
TraceViewerJ1939|TraceViewerGbt27930|TraceChatToolContext|ChatTools`。

---

## 5. 验收

| 步骤 | 预期 |
|---|---|
| 打开离线报告 A → Handoff → 换报告 B（分析成功）→ 点旧链接 | 提示「来源已卸载」 |
| 换报告 B 的分析失败/取消 → 点 A 链接 | 不提示「来源已卸载」；按当前报告状态提示「已不在当前分析页中」 |
| 同名重载 A → 点旧链接 | 不提示失效；事务序号仍存在则回跳成功，否则明确失败 |
| 最后一个 UDS 视图移除 → 重新打开并分析新报告 | 旧源失效；新报告提交后新源可点 |
| 应用退出 | **不验收**：进程退出无可观察状态，本批不接退出路径 |
| 应用退出时正在生成回答 | 请求被取消，进程不挂起；关 TraceViewer 窗口不取消 |
| 新增 XAML 绑定写错属性名/层级 | `ChatSettingsMigrationTests` 红 |
| 删除转发层后跑 GB/T 27930 闭环 | 多帧信号仍从重组虚拟帧取到 5 帧 |

---

## 6. 明确不做

- 不做共享光标本身及其 unresolved（2b 缺口；总 spec §13.2#14 该部分仍未满足）。
- 不做 TraceViewer registry 源的 unresolved（无 Trace-origin 链接消费；NM 先分流）。
- 不做 UDS 离线报告的文件监听/内容指纹（源身份是工作区文件批次的范围）。
- 不做应用退出时的 unresolved（无可观察状态；不靠「进程没了」冒充完成）。
- 不做取消后空 streaming 气泡的清理（只改测试，另列债务）。
- 不做 UDS 离线帧定位、TraceViewer 帧表、XCP 入口（沿用 4e-3 §11）。
