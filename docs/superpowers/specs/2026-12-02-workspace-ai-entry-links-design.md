# 4e-3 子 spec：三入口接线与证据链接反查

- 日期：2026-12-02
- 状态：已实施（`7aa50fb0 feat(workspace): implement the AI handoff and evidence links`，2026-12-02 提交，同批包含 entry-links 设计文件入库；2026-12-28 按 main 核对回填。原状态：设计已定稿，尚未实施）
- 上级：`2026-12-02-workspace-ai-handoff-design.md` §10 的 4e-3 批次
- 目标项目：`peakcan-host`
- 覆盖：Trace/NM/UDS 三入口构造真实快照、`EvidenceLinkResolver` 路由、`[[evidence:...]]` 渲染与点击回跳、两项 4e-1 欠账（双宿主焦点、J1939 无宿主答复）
- **不覆盖**：4e-1 的模型/单例对话 VM/宿主抽象；4e-2 的布局恢复；共享光标 unresolved；XCP 入口

---

## 1. 本批认领的验收项

| 验收项 | 原文 | 本批覆盖 |
|---|---|---|
| §13.2#6 | AI 从 UDS/NM/Trace 接收正确证据，切换选中后旧讨论上下文不被改写 | 三入口构造真实字段的快照；两段式发送已由 4e-1 落地 |
| §13.2#6（链接） | 点击回答中的证据链接能反向定位正确源视图、帧或事务 | Trace → 工作台 Trace 行；NM → NM 事件；**UDS → 离线分析页的事务**（不做实时帧定位，见 §11） |
| §13.2#14（AI 部分） | 源卸载后 AI 证据链接进入 unresolved；重新定位后可恢复 | §7（复用 4d 的 `WorkspaceContext.Unresolved`） |

---

## 2. 事实修正（写本批前回源码核实，推翻上级 spec 两处设计）

### 2.1 三个 sourceId 域不互通（阻断级）

| 证据来源 | `SourceId` 实际值 | 生成点 |
|---|---|---|
| 工作台实时 Trace | 会话 GUID（连接建立时生成） | `EvidenceSourceIdProvider.BeginSession()`（`Workspace/Context/EvidenceSourceIdProvider.cs:22`） |
| TraceViewer 离线源 | 每次加载新 GUID | `TraceSessionRegistry.LoadAsync`（`TraceSessionRegistry.cs:52-59`） |
| UDS 离线报告 | **文件名**（`Path.GetFileName(path)`） | `UdsLogAnalysisViewModel.AnalyzeAsync`（`:769-776`） |

上级 spec §6.2 的 Trace 路由依赖 4e-1 的 `ITraceFrameNavigator.TryNavigate`，
它用 `ITraceSessionRegistry.GetService(anchor.SourceId)` 查帧。**工作台实时 Trace 的
证据 SourceId 是会话 GUID，而 registry 里只有离线源 GUID——永远查不到。**
每次点击都会得到「源不在当前 Trace 窗口中」，功能等于没做。

### 2.2 Trace 链接的落点是工作台 Trace 视图，不是 TraceViewer 窗口

- Trace 入口在**工作台 Trace 视图**（`TraceView.xaml` 工具栏），证据来自实时帧。
- `EvidenceLocator.LocateTrace`（`Workspace/Context/EvidenceLocator.cs:277-361`）
  已经实现了 AI 链接所需的**全部**行为：按「ID + 扩展位 + 通道 + 微秒」四项匹配
  `TraceViewModel.Entries`，设 `SelectedEntry`，并区分「被过滤隐藏」「已被淘汰」
  「尚未收到」「在另一个实例中」四类失败文案。
- 4e-1 的 `TraceViewerViewModel.TryNavigate` 与之重复，且因为 §2.1 的域问题**没有
  真实生产者**——TraceViewer 窗口没有帧表（4e-1 已核实），AI 页收到的证据又全部
  来自工作台。它是死代码。

**裁决**：删除 `ITraceFrameNavigator`（接口、`TraceViewerViewModel` 的实现、4e-1 的
`TraceFrameNavigatorTests`）；给 `EvidenceLocator` 加公开的
`bool TryLocateFrame(EvidenceRef, out string? failure)`，复用 `LocateTrace` 的匹配与
文案。resolver 的 Trace 分支调用它。

**定位必须包含「让用户看见」**（fable R1 阻断 B4）：`LocateTrace` 只写
`SelectedEntry`，不激活视图/实例。AI 视图点击链接时，目标帧可能落在后台标签或
非活动实例里——用户看到「什么都没发生」，而结果却报 `Located`。`TryLocateFrame`
必须在成功前**激活目标 Trace 实例**（`WorkspaceViewController.Activate(id)`），
由 `AppShell` 以委托形式注入 `EvidenceLocator`。

**多实例按 `anchor.ViewInstanceId` 路由**（fable R1 重要 I6）：AI 链接的语义是
「回到产生这份证据的那个视图」，不是「随便找个能装下这帧的视图」。`Trace` 分支
优先用 `anchor.ViewInstanceId` 解析实例；该实例已关闭时明确失败（「所属追踪视图
已关闭」），**不跳到别的实例**。`Uds` 分支没有原实例（`ViewInstanceId = "uds.offline"`）
且不做帧定位（见 §2.3）。

### 2.3 UDS 离线链接不能回跳在线 `uds.session`

上级 spec §6.2 的 Uds 分支写「激活 `uds.session` 并选中该事务」。但：

- `uds.session` 是**在线** `UdsViewModel`（`AppShell.xaml.cs:772-777` 的 `UdsSelectionPublisher`）；
- 离线报告的事务只在 `UdsLogAnalysisViewModel`（singleton）里存在；
- `EvidenceRef` 只带帧坐标，没有「报告 ID」；`UdsSelected` 的事务序号只在它所属报告内有效。

**裁决**：Uds 分支 = **回跳离线分析页的事务**
（`UdsLogAnalysisViewModel` 的报告 `SourceId` 与证据 `SourceId` 相同且序号存在时
选中，并激活 `uds.logAnalysis` 视图）。

**不做帧定位**（R2 阻断 B4）：离线 `SourceId` 是文件名，工作台 Trace 的源是实时
会话 GUID，两者没有可验证的映射；`LocateTrace` 只比四位坐标，实时缓冲里恰好有
同 ID/格式/通道/微秒的帧时会**选中一条与报告无关的数据**。这比「定位失败」更糟。
`Anchor` 仍构造并保留（记录报告里那一帧的事实），未来做离线源映射时复用。

**不调用 `PublishUdsEvidence`**：AI 链接是回跳，不是伪造一次 UDS 选中广播。
`LinkOutcome.Published` 随之删除——`Located` / `TargetGone` 已能表达精确结果。

### 2.4 NM 总结入口没有「选中对象」

上级 spec §7.2 要求 `InterpretNmEventInAi` 与 `SummarizeNmInAi` 都构造 `NmSelected`。
但「总结整份报告」没有单条事件可填，硬造一条事件会让系统提示把**不存在的选中**列成
证据（4e-1 的 `AppendEvidenceSection` 会逐条列出快照）。

**裁决**：

| 入口 | 行为 |
|---|---|
| `InterpretNmEventInAi`（选中事件） | 构造 `NmSelected` 快照 → `AcceptChatHandoff` |
| `SummarizeNmInAi`（整份报告） | **不构造快照**，保留纯文本预填（`ReplaceDraft`）。报告的汇总数据已由 prompt 文本携带，AI 工具也能重查。 |

这是对上级 spec §7.2 的收窄，理由如上；不构造比构造假证据诚实。

---

## 3. 改动总览

| # | 文件 | 改动 |
|---|---|---|
| 1 | `Workspace/Context/EvidenceLocator.cs` | 加 `TryLocateFrame` 公开方法（复用 `LocateTrace`） |
| 2 | `Services/ChatTools/ITraceFrameNavigator.cs` | **删除** |
| 3 | `ViewModels/TraceViewerViewModel/TraceViewHostFlow.cs` | 删除 `TryNavigate` 实现 |
| 4 | `ViewModels/TraceViewModel/HandoffFlow.cs`（新） | 「在 AI 中分析」命令 + 快照构造 |
| 5 | `ViewModels/TraceViewModel.cs` | 新增 `HandoffFlow.cs` partial；`ConfigureHandoff` 一次性安装依赖（**不改 ctor**，见 §4.1） |
| 6 | `Views/TraceView.xaml` | 工具栏按钮 |
| 7 | `ViewModels/TraceViewerViewModel/NmPanelFlow.cs` | 解读事件构造快照；总结保留纯文本 |
| 8 | `ViewModels/Uds/UdsLogAnalysisViewModel.cs` | 直投 `AiConversationViewModel`；真实 `UdsSelected` + Anchor |
| 9 | `Services/Uds/ITraceViewerChatHandoffService.cs` / `TraceViewerChatHandoffService.cs` | **删除**（唯一调用方切换后无使用者） |
| 10 | `ViewModels/TraceViewerViewModel/ChatFlow.cs` | 删除 `AcceptChatHandoff(UdsChatHandoffPayload)` 适配层 |
| 11 | `Services/Uds/UdsChatHandoffPayload.cs` | **删除**（改为直接构造 `HandoffEvidence`） |
| 12 | `ViewModels/Ai/EvidenceLinkResolver.cs`（新） | 按 Origin 路由 + unresolved |
| 13 | `Services/ChatTools/INmPanelNavigator.cs`（新） | NM 面板回跳能力 |
| 14 | `ViewModels/TraceViewerViewModel/NmPanelFlow.cs` | 实现 `INmPanelNavigator` |
| 15 | `Views/Controls/EvidenceTextBlock.cs`（新） | `[[evidence:...]]` 渲染为可点击 Hyperlink |
| 16 | `Views/TraceViewerViewChatPanel.xaml` | assistant 气泡改用 `EvidenceTextBlock` |
| 17 | `Views/TraceViewerViewChatPanel.xaml.cs` | 焦点门控（非活动窗口不抢焦点） |
| 18 | `Services/ChatTools/*Tool.cs`（4 个） | 无 J1939 重组数据时的明确答复 |
| 19 | `Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs` | AppShell 工厂注入 `UdsLogAnalysis` 属性 |
| 20 | `AppShell.xaml.cs` | `InitializeDockShell` 内构造 resolver 并挂到 `aiVm`；给 Trace 实例装 Handoff 委托；实现 `IViewPresenter` |
| 20b | `AppShellViewModel/ViewLayoutFlow.partial.cs` | 加 `public void ActivateView(string viewTypeId)`（事件只能在声明类内触发） |
| 21 | `Services/Ui/IViewPresenter.cs`（新） | 把目标视图带到用户面前：`TryPresent("ai")` / `TryPresent("uds.logAnalysis")`，返回成败（阻断 B3 / R3 I3） |
| 22 | `Workspace/Docking/WorkspaceViewController.cs` | 无需改；`Activate(id)` 已存在（`:258`），作为委托注入 locator |
| 23 | `Services/ChatTools/IChatToolContext.cs` | 加 `bool HasJ1939Reassembly { get; }` |
| 24 | `ViewModels/TraceViewerViewModel/ChatToolContextFlow.cs` | `TraceViewerViewModel` 的显式转发实现补 `HasJ1939Reassembly` |
| 25 | `tests/.../FakeChatToolContext.cs` | 补 `HasJ1939Reassembly`（默认 false） |

---

## 4. 三入口

### 4.1 Trace 入口（工作台 Trace 视图）

**命令**：`TraceViewModel.AnalyzeSelectedFrameInAiCommand`，
`CanExecute = SelectedEntry is not null`。

**快照构造**（`ViewModels/TraceViewModel/HandoffFlow.cs`，新 partial）：

```csharp
private void AnalyzeSelectedFrameInAi()
{
    if (SelectedEntry is not { } entry || _ai is null) return;

    // 未连接/会话已结束：空 sourceId 会让不同会话的同坐标帧共用证据域，
    // 且空 ID 永远进不了 Unresolved。明确提示，不构造假快照。
    var sourceId = _currentSourceId?.Invoke() ?? "";
    if (string.IsNullOrEmpty(sourceId))
    {
        _ai.ChatPrefillHint = "当前没有活动的实时会话，无法创建证据快照；连接通道后再试";
        _presenter?.TryPresent("ai");
        return;
    }

    // 没有 DBC 或 ID 不在 DBC 中时 MessageName 为 null——不阻止 Handoff，
    // 快照里如实留空，AI 仍能看到帧坐标与原始字节。
    string? messageName = null;
    if (TryResolveMessage(entry.Id.Raw,
            entry.Id.Format == FrameFormat.Extended, out var message, out _))
        messageName = message.Name;

    var selected = new TraceSelected(
        entry.Id.Raw,
        entry.Id.Format == FrameFormat.Extended,
        entry.Timestamp.TotalMicroseconds,
        messageName,
        SignalName: null);

    var evidence = HandoffCoordinator.CreateEvidence(
        HandoffOrigin.Trace,
        sourceId,
        resourceFingerprint: null,
        channelHandle: entry.Channel.Handle,
        range: new TimeRange(entry.Timestamp.TotalMicroseconds, entry.Timestamp.TotalMicroseconds),
        selected,
        resources: _dbcService?.Current is { } dbc
            ? new[] { new ResourceRef("dbc", dbc.SourcePath, null) }
            : Array.Empty<ResourceRef>(),
        anchor: new EvidenceRef(
            sourceId, entry.Channel.Handle, entry.Timestamp.TotalMicroseconds,
            ViewInstanceId: _viewInstanceId,
            FrameIdRaw: entry.Id.Raw,
            FrameIsExtended: entry.Id.Format == FrameFormat.Extended));

    _presenter?.TryPresent("ai");
    _ai.AcceptChatHandoff(evidence,
        $"请分析这一帧：0x{entry.Id.Raw:X} @ {entry.Timestamp.TotalMicroseconds / 1_000_000.0:F6}s" +
        (messageName is null ? "" : $"，消息 {messageName}"),
        "已填入帧分析问题，按发送开始分析");
}
```

**`_currentSourceId` 的安装**：`TraceViewModel` 不持有 `WorkspaceContext`，也不知道会话。
由 `AppShell.InitializeDockShell` 安装委托：

```csharp
// TraceViewModel 上新增（internal，测试可直接调）——**唯一的依赖安装入口**。
// 不改既有 ctor：TraceInstanceFactory 直接 new VM，ctor 注入会让多实例
// 在创建时拿不到壳级依赖。
internal void ConfigureHandoff(
    AiConversationViewModel ai,
    Func<string> currentSourceId,
    string viewInstanceId,
    IViewPresenter presenter)
{
    _ai = ai;
    _currentSourceId = currentSourceId;
    _viewInstanceId = viewInstanceId;
    _presenter = presenter;
    // 命令在视图物化时已生成；安装完成后必须刷新可用性，
    // 否则按钮保持「无 AI 依赖」时的禁用态（R2 重要 I6）。
    AnalyzeSelectedFrameInAiCommand.NotifyCanExecuteChanged();
}

shell.TraceViewModel.ConfigureHandoff(
    _aiVm, () => _sourceIdProvider.Current, "trace", this);
```

多实例（`TraceInstanceFactory` 创建的）在 `AppShell.EnsureInstanceWiring(
viewInstanceId)` 里同样安装（该方法已有实例字典与 publisher 逻辑，`:902-916`）。
**不新增全局注册表**——复用 AppShell 已持有的 `_sourceIdProvider` 与 `IViewPresenter`。

`HandoffFlow.cs` 里对应字段：

```csharp
private AiConversationViewModel? _ai;
private Func<string>? _currentSourceId;
private string _viewInstanceId = "trace";
private IViewPresenter? _presenter;
```

`_viewInstanceId`：主实例为 `"trace"`；多实例用各自的实例 ID。由同一安装方法传入。

**空 `SourceId` 必须明确失败**（fable R1 次要 M1）：未连接/会话已结束时
`_sourceIdProvider.Current` 是空串。此时构造快照会让不同会话的同坐标帧共用空域，
且空 ID 永远进不了 `Unresolved`（`WorkspaceContext.MarkUnresolved` 对空串直接 return）。
**修法**：`sourceId` 为空时**不构造快照**，设 `_ai.ChatPrefillHint =
"当前没有活动的实时会话，无法创建证据快照；连接通道后再试"` 并返回。不能静默用空串。

**按钮**：`TraceView.xaml` 工具栏「在 AI 中分析」，
`Command="{Binding AnalyzeSelectedFrameInAiCommand}"`。

> **为什么 MessageName 失败不阻止 Handoff**：快照的价值是帧坐标与原始字节；
> DBC 缺失只是少一个名字。阻止 Handoff 会让「没加载 DBC」变成「不能用 AI」，
> 而 AI 恰恰最擅长在缺 DBC 时帮助定位。

> **`MessageName` 不能参与 `EvidenceId` 哈希（本批必须修 4e-1）**：
> `HandoffCoordinator.Describe` 的 `TraceSelected` 分支目前包含 `MessageName`。
> 同一帧在「DBC 已加载」与「DBC 未加载」两种状态下 Handoff，会得到两个不同的
> `EvidenceId`——违反 §4 的幂等要求，同一帧的两条链接只有一条能找到快照。
> （这不是碰撞问题：ID 仍然唯一，只是同一证据被拆成两份。）
> **修法**：哈希只含 `FrameIdRaw / IsExtended / TimestampMicroseconds / SignalName`；
> `MessageName` 是描述性补充，不参与身份。必须补反向测试：
> 同一帧带/不带 MessageName → 同一 ID。

> **命令可用性**：`CanExecute = _ai is not null && _presenter is not null
> && SelectedEntry is not null`。无 AI 依赖（测试或未接线）时按钮禁用，不静默失败。

### 4.1.1 可见落点：`IViewPresenter`

**所有入口必须先让用户看见目标视图**（fable R1 阻断 B3 / R2 重要 I3）。
`ai` 视图默认 `DefaultPlacement.Hidden`；只调单例 VM 的 `AcceptChatHandoff` 时，
用户看不到预填内容，会以为按钮坏了。UDS 的「回到事务」同样要激活
`uds.logAnalysis` 视图才可见。

```csharp
// Services/Ui/IViewPresenter.cs
/// <summary>
/// 把工作台视图带到用户面前：激活主窗口 + 物化/激活指定视图。
/// 只负责「呈现」，不负责业务状态。
/// </summary>
public interface IViewPresenter
{
    /// <summary>
    /// 激活指定视图（类型 ID 或实例 ID）。视图未物化时先物化。
    /// <para>
    /// <b>必须返回成败</b>：布局重建中、视图工厂失败、目标 ID 不可解析时
    /// 激活不会发生（`ActivateMainView` 会 catch 并只写状态栏）。调用方
    /// （尤其 UDS 事务回跳）据此决定是否把结果报成 `Located`。
    /// </para>
    /// </summary>
    bool TryPresent(string viewTypeId);
}
```

生产实现由 `AppShell` 提供——复用既有的 `ViewActivated` 链路
（`AppShell.xaml.cs:1362-1381` → `WorkspaceViewController.Activate`，
已确认会 `Materialize` 再激活）：

```csharp
// AppShellViewModel：事件只能在声明类内 invoke，壳不能直接调 ViewActivated。
// TryActivateView 需要拿到「激活是否真的发生」——ViewActivated 是广播，
// 订阅方（AppShell）的失败不外传。所以 VM 不参与成败判定，由 AppShell 判。
public void ActivateView(string viewTypeId) => ViewActivated?.Invoke(viewTypeId);

// AppShell.xaml.cs
bool IViewPresenter.TryPresent(string viewTypeId)
{
    // TryActivateMainView 由现有 ActivateMainView 抽出：
    // 控制器/目录/宿主未初始化、目标 ID 不可解析、catch 到异常 → false；
    // 成功激活 → true。原 ActivateMainView 保留报告行为（写状态栏）。
    if (!TryActivateMainView(viewTypeId)) return false;
    if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
    Activate();
    return true;
}
```

> `ViewActivated` 是 `AppShellViewModel` 的 `internal event`
> （`ViewLayoutFlow.partial.cs:123`）——C# 事件只能在声明类型内触发，
> 壳必须经 VM 的公开方法转发。`AppShell` 已订阅该事件并调 `ActivateMainView`。
>
> **`TryActivateMainView` 的抽法**：`ActivateMainView`（`AppShell.xaml.cs:1365-1394`）
> 当前在「控制器/目录/宿主为 null」「`ResolveInstanceForActivation` 返回 null」
> 时静默 return，catch 后 `ReportActivationFailure` 再 return。抽成 bool 版本：
> 上述分支返回 false，成功返回 true；原方法调用它并在 false 时保持既有上报。
> **不改变任何既有行为**，只多一条返回值。

- Trace 入口：`_presenter?.TryPresent("ai")` → `_ai.AcceptChatHandoff(...)`。
  返回值忽略：证据已构造，激活失败由壳写状态栏；用户仍可在手动打开 `ai` 后看到预填。
- UDS 入口：`Presenter?.TryPresent("ai")` → Handoff；事务回跳时
  `Presenter.TryPresent("uds.logAnalysis")` 的**结果参与成功判定**（见 §5.3）。
- NM 入口：不调用 presenter，`RightPanelSelectedIndex = ChatPanelTabIndex` 已足够
  （它在 TraceViewer 窗口内）。
- 测试用 `FakePresenter`（记录 `TryPresent` 的 viewTypeId 与返回值）；
  `AppHostBuilderTests` 加一条「生产 AppShell 实现了 `IViewPresenter`」的守卫。

### 4.2 NM 入口（TraceViewer 的 NM 面板）

`InterpretNmEventInAi`：

```csharp
[RelayCommand(CanExecute = nameof(CanInterpretNmEvent))]
private void InterpretNmEventInAi()
{
    if (NmSelectedEvent is not { } row) return;
    if (_ai is null || _lastNmSnapshot is null) return;

    var evidence = HandoffCoordinator.CreateEvidence(
        HandoffOrigin.Nm,
        _lastNmSnapshot.SourceId,
        resourceFingerprint: _lastNmSnapshot.DbcHash,
        channelHandle: _lastNmSnapshot.Channel,
        range: new TimeRange(
            (ulong)Math.Round(row.T * 1_000_000.0),
            (ulong)Math.Round(row.T * 1_000_000.0)),
        new NmSelected(row.T, row.Type, row.Subject, row.EpisodeIndex),
        resources: _lastNmSnapshot.DbcPath is { } p
            ? new[] { new ResourceRef("dbc", p, _lastNmSnapshot.DbcHash) }
            : Array.Empty<ResourceRef>(),
        anchor: null);   // NM 没有帧坐标（§6.4）

    _ai.AcceptChatHandoff(evidence,
        BuildNmEventAiPrompt(row, NmIsPartial),
        "已填入事件解读问题，按发送开始解读");
    RightPanelSelectedIndex = ChatPanelTabIndex;
}
```

`SummarizeNmInAi` 保持现状（`SendNmPromptToChat` → `ReplaceDraft`），**不暂存证据**。

> **`SendNmPromptToChat` 的走向**：仍用 `ReplaceDraft`，它会清掉上一次 Handoff 的暂存
> 证据——这是正确的：用户点「总结」就是另起一个问题，不该挂上一条无关快照。
> 4e-1 已有测试 `Nm_Prefill_After_Handoff_Drops_The_Pending_Evidence` 守护这一点。

### 4.3 UDS 入口（离线日志分析页）

**依赖变更**：`UdsLogAnalysisViewModel` 的 ctor 把
`ITraceViewerChatHandoffService handoff` 换成 `AiConversationViewModel aiConversation`。
`IViewPresenter` **不能进 ctor**：它的生产实现是 `AppShell`，而 `AppShell` 工厂
要解析 `UdsLogAnalysisViewModel`——ctor 注入会形成
`AppShell → AppShellViewModel → UdsViewModel → UdsLogAnalysisViewModel → AppShell`
构造循环（R2 阻断 B1）。改用属性注入（与 `AppShell` 的其它可选依赖同款）：

```csharp
// UdsLogAnalysisViewModel
internal IViewPresenter? Presenter { get; set; }
```

组合根在构造完 AppShell 后设置：

```csharp
var shell = new AppShell { /* ... */ UdsLogAnalysis = sp.GetRequiredService<UdsLogAnalysisViewModel>() };
shell.UdsLogAnalysis!.Presenter = shell;   // AppShell 实现 IViewPresenter
return shell;
```

`InterpretSelected` 里用 `Presenter?.TryPresent("ai")`；null 时仍 Handoff，但
**不静默**——生产由 `AppHostBuilderTests` 守卫「DI 构造的 UdsLogAnalysis 与
shell.UdsLogAnalysis 是同一实例且 Presenter 已装」。测试路径可以不设，
需要验证 presenter 调用时直接赋 `FakePresenter`。

**快照构造**：

```csharp
[RelayCommand]
private void InterpretSelected()
{
    if (Report is not { } report) return;

    Presenter?.TryPresent("ai");

    // 既有行为：没有选中事务时解读**整份报告**（UdsOfflineAiPromptBuilder.Build(report, null)）。
    // 这条路径没有选中对象，不构造快照——与 NM 总结同款处理。
    // 不能因为改成 Handoff 就砍掉它。
    if (SelectedTransaction is not { } tx)
    {
        _aiConversation.ReplaceDraft(
            UdsOfflineAiPromptBuilder.BuildPrompt(report, transaction: null),
            "已填入整份 UDS 报告解读问题，按发送开始分析");
        return;
    }

    // SID 是请求 payload 的首字节；空 payload 的 PDU 理论上不存在，
    // 但仍要防御（Core 的 UdsOfflinePdu 允许空 Payload）。
    var requestSid = tx.Request.Payload.Length > 0 ? tx.Request.Payload[0] : (byte)0;
    var requestName = tx.Interpretation?.ServiceDisplay ?? "未知服务";

    var selected = new UdsSelected(
        tx.Index, requestSid, requestName, tx.FinalKindDisplay, tx.FinalNrc);

    var evidence = HandoffCoordinator.CreateEvidence(
        HandoffOrigin.Uds,
        report.SourceId,
        resourceFingerprint: null,
        channelHandle: null,
        range: new TimeRange(
            (ulong)Math.Round(tx.FirstTimestamp * 1_000_000.0),
            (ulong)Math.Round(tx.LastTimestamp * 1_000_000.0)),
        selected,
        // 报告快照里没有 ODX 路径/指纹（UdsOfflineDiagnostics 只有 OdxLoaded 与
        // SnapshotId），伪造 ResourceRef 会让 AI 引用一个不存在的事实。
        resources: Array.Empty<ResourceRef>(),
        anchor: BuildUdsAnchor(report, tx));    // 见下

    _aiConversation.AcceptChatHandoff(evidence,
        UdsOfflineAiPromptBuilder.BuildPrompt(report, tx),
        "已填入 UDS 事务解读问题，按发送开始分析");
}
```

**Anchor 构造（四字段必须齐全）**：

```csharp
private static EvidenceRef? BuildUdsAnchor(UdsOfflineReport report, UdsOfflineTransaction tx)
{
    // 只有「以正/负响应结束」的事务才有最终响应帧可指。
    // None / Suppressed 时 Responses 里可能只有 pending（0x78）——那不是结论帧，
    // 指过去会让用户以为定位到了最终结果。
    if (tx.FinalKind is not (UdsFinalKind.Positive or UdsFinalKind.Negative))
        return null;

    // 取最后一个响应的起始证据帧（与在线 UdsSelectionPublisher 的
    // 「最终响应帧」语义一致）。pending 之后必有最终响应，所以 LastOrDefault
    // 在 FinalKind 为 Positive/Negative 时就是结论帧。
    var response = tx.Responses.LastOrDefault();
    if (response is null) return null;

    var frame = report.Evidence.FirstOrDefault(e => e.Index == response.FirstEvidenceIndex);
    if (frame is null) return null;

    // 四字段：通道、帧 ID、扩展位、微秒时间戳。缺一不可（4d 规则）。
    return new EvidenceRef(
        report.SourceId,
        frame.Channel,
        (ulong)Math.Round(frame.Timestamp * 1_000_000.0),
        ViewInstanceId: "uds.offline",
        FrameIdRaw: frame.Id,
        FrameIsExtended: frame.IsExtended,
        Origin: EvidenceOrigin.Uds);
}
```

- `report.SourceId` 是文件名（§2.1）。**不伪装成实时会话 ID**。
- `.tmtrace` 的 SHA-256 指纹本批不补（`ResourceFingerprint` 留 null）——UDS 离线输入
  是 ASC/BLF，不是 `TraceSession`。补指纹需要改 `UdsOfflineAiPromptBuilder` 的调用链，
  属后续。

**`UdsOfflineAiPromptBuilder`**：签名从
`Build(report, tx) → UdsChatHandoffPayload` 改为
`BuildPrompt(report, UdsOfflineTransaction? tx) → string`（payload 类型删除）。
**`tx` 必须保持可空**：既有「整份报告解读」路径传 null（R2 阻断 B2）。
四个迁移测试类中，前三个含 null 事务用例，全部保留：
`UdsOfflineAiPromptBuilderTests` / `UdsPartialReportWordingTests` /
`UdsNoiseTruncationTests`（含 null）；`UdsEchoCheckReportingTests`（非空事务）。
只把 `.Build(...).Prompt` 改成 `.BuildPrompt(...)`。其余文本逻辑不变。

**旧链路删除**：

- `ITraceViewerChatHandoffService` / `TraceViewerChatHandoffService`：唯一调用方是
  `UdsLogAnalysisViewModel`，切换后无使用者 → 删除。
- `TraceViewerViewModel.AcceptChatHandoff(UdsChatHandoffPayload)` 适配层 → 删除。
- `UdsChatHandoffPayload` → 删除。
- 4e-1 的 `TraceViewerUdsHandoffTests` 中依赖 payload 的用例 → 改写为直接构造
  `HandoffEvidence` 的测试，或随适配层删除。

> **为什么删而不是留**：保留一个「委托给 HandoffCoordinator」的转发层，只会让
> 下一个人以为窗口内还有独立入口。窗口内的 AI 页接收 Handoff 的唯一正确路径是
> `AiConversationViewModel.AcceptChatHandoff`，不需要中间人。

---

## 5. `EvidenceLinkResolver`

### 5.1 位置与依赖

`ViewModels/Ai/EvidenceLinkResolver.cs`（新），**壳内构造**（不是 DI 单例，
原因见 §6.3）。

```csharp
public enum LinkOutcome
{
    Located,          // Trace 帧命中 / UDS 事务回跳 / NM 事件命中
    StaleSource,      // 源已卸载
    TargetGone,       // 目标帧/事件/事务不在目标视图里
    UnknownEvidence,  // ID 不在当前对话里（由 AiConversationViewModel 表达）
    NoHost,           // NM：没有可用的 NM 面板（TraceViewer 窗口没开）
}

public sealed record LinkResult(LinkOutcome Outcome, string? Message);

public sealed class EvidenceLinkResolver(
    WorkspaceContext context,
    EvidenceLocator locator,
    ITraceViewHostAccessor hostAccessor,
    UdsLogAnalysisViewModel udsOffline)
{
    public LinkResult Resolve(HandoffEvidence evidence);
}
```

> **API 是 `Resolve(HandoffEvidence)`，不是 `Resolve(string id)`**：ID → 快照的查找
> 由 `AiConversationViewModel.OpenEvidence` 完成（它是 `ChatMessages` 的唯一所有者）。
> 若 resolver 反过来依赖对话 VM，会形成 `AiConversationViewModel → resolver →
> AiConversationViewModel` 的构造循环。`UnknownEvidence` 由调用方在查不到快照时
> 直接给出（枚举值仍保留）。

### 5.2 路由

```csharp
public LinkResult Resolve(HandoffEvidence evidence)
{
    ArgumentNullException.ThrowIfNull(evidence);

    // 1. NM 没有帧坐标，**必须在 Anchor 判空之前分流**——否则 NM 证据会被
    //    「没有可定位的帧坐标」误杀（上级 spec §6.3 的「Nm 本来就不依赖 Anchor」）。
    //    NM 也不做 unresolved 检查：它的 SourceId 是离线源 GUID，不在实时
    //    unresolved 集合里。
    if (evidence.Origin == HandoffOrigin.Nm)
        return ResolveNm(evidence);

    // 2. Anchor 判空：UDS 无响应帧时 Anchor 为 null。
    if (evidence.Anchor is not { } anchor)
        return new LinkResult(LinkOutcome.TargetGone,
            "这条证据没有可定位的帧坐标（例如事务没有收到响应帧）");

    // 3. 源级失效。只对实时源有意义（离线文件名不会进 Unresolved，见 §7）。
    if (context.IsUnresolved(anchor))
        return new LinkResult(LinkOutcome.StaleSource,
            $"这条证据的来源已卸载（{evidence.SourceId}），无法定位；重新加载源后可再次点击");

    // 4. 按 Origin 路由。
    return evidence.Origin switch
    {
        HandoffOrigin.Trace => ResolveTrace(evidence, anchor),
        HandoffOrigin.Uds => ResolveUds(evidence, anchor),
        _ => new LinkResult(LinkOutcome.TargetGone, "未知的证据来源"),
    };
}
```

**Trace 分支**：

```csharp
private LinkResult ResolveTrace(HandoffEvidence evidence, EvidenceRef anchor)
    => locator.TryLocateFrame(anchor, out var failure)
        ? new LinkResult(LinkOutcome.Located, null)
        : new LinkResult(LinkOutcome.TargetGone, failure);
```

**Uds 分支**：

```csharp
private LinkResult ResolveUds(HandoffEvidence evidence, EvidenceRef anchor)
{
    // **离线 UDS 坐标不能拿去定位实时 Trace**（R2 阻断 B4）：
    // anchor.SourceId 是文件名，工作台 Trace 的源是实时会话 GUID，两者没有
    // 可验证的映射。LocateTrace 只比帧四项，不校验 SourceId——实时缓冲里
    // 恰有同 ID/格式/通道/微秒的帧时，会选中一条与报告无关的数据。
    // 本批没有「离线源 ↔ 工作台 Trace 实例」的加载关系，因此不做帧定位。
    //
    // 可验证的落点是**离线分析页的事务**：报告仍是同一份、序号仍存在时选中它，
    // 并激活 uds.logAnalysis 视图（I3）。
    if (evidence.Selected is UdsSelected u
        && udsOffline.Report is { } report
        && string.Equals(report.SourceId, evidence.SourceId, StringComparison.Ordinal)
        && udsOffline.TrySelectTransaction(u.TransactionIndex))
    {
        return new LinkResult(LinkOutcome.Located,
            "该证据来自离线报告，已回到分析页的对应事务（离线报告不参与实时帧定位）");
    }

    return new LinkResult(LinkOutcome.TargetGone,
        "无法回到该离线报告的事务（报告已重新分析，或分析页视图不可用）；请重新加载报告后再试");
}
```

> **为什么不在 UDS 分支调用 `PublishUdsEvidence` / `TryLocateFrame`**：
> 4d 的发布链路是「在线 UDS 事务 → Trace 行」的联动，其 `SourceId` 与工作台
> Trace 同域。离线报告的证据没有这个关系，发布或直接帧定位都只能靠坐标巧合，
> 那是错误定位（B4）。`Anchor` 仍构造并保留在快照里——它是「报告里那一帧」的
> 事实记录，未来若做离线源映射可直接复用；但 resolver 本批不使用它定位。
>
> **`Located` 带 `Message`**：成功但有副作用（回跳事务）时也要让用户知道落点。
> `OpenEvidence` 对 `Message` 非空的结果一律写 `StatusMessage`，不论 outcome
> （I4 的 NM 清筛选提示同款）。

`UdsLogAnalysisViewModel` 新增：

```csharp
/// <summary>
/// AI 证据链接的「回到某个事务」。只有报告仍是同一份、序号仍存在时才选中；
/// 否则返回 false。
/// 复用既有的 <see cref="LocateTransaction"/> 查找与滚动意图（LocateRequested）。
/// <para>
/// 「回到事务」必须**激活 uds.logAnalysis 视图**才可见（R2 重要 I3）：
/// 该视图是主窗口里的停靠视图，不是独立窗口；只改单例 VM 的
/// <c>SelectedTransaction</c>，用户停在别的标签时什么也看不到。
/// </para>
/// </summary>
internal bool TrySelectTransaction(int index)
{
    var target = Report?.Transactions.FirstOrDefault(t => t.Index == index);
    if (target is null) return false;

    // 可见落点是成功的一部分（R3 重要 I3）：
    // presenter 缺失（测试/未接线）或激活失败（布局重建、视图工厂失败）时，
    // 选中后台单例 VM 用户也看不到——不能报成 Located。
    if (Presenter is null || !Presenter.TryPresent("uds.logAnalysis"))
        return false;

    RevealTransaction(target);
    return true;
}
```

> **回跳离线事务是精确结果**：`TrySelectTransaction` 返回 bool——报告不匹配或
> 序号不存在就是 `TargetGone`，选中的是 `Located`。**不是**「尽力后假装成功」。

**Nm 分支**：

```csharp
private LinkResult ResolveNm(HandoffEvidence evidence)
{
    if (evidence.Selected is not NmSelected nm)
        return new LinkResult(LinkOutcome.TargetGone, "NM 证据缺少事件描述");

    // 只有 TraceViewer 窗口开着时才有 NM 面板。窗口没开 → NoHost，不是 TargetGone：
    // 前者用户开窗就能定位，后者是「开了但事件不在」。
    if (hostAccessor.CurrentTraceViewHost is not INmPanelNavigator navigator)
        return new LinkResult(LinkOutcome.NoHost,
            "NM 面板不在当前窗口中；请打开追踪窗口并完成 NM 分析后再点击");

    // 成功时 message 可带副作用提示（清筛选）；失败时是原因。
    return navigator.TrySelectEvent(nm, out var message)
        ? new LinkResult(LinkOutcome.Located, message)
        : new LinkResult(LinkOutcome.TargetGone, message);
}
```

### 5.3 `INmPanelNavigator`

```csharp
// Services/ChatTools/INmPanelNavigator.cs
/// <summary>
/// NM 面板的「回到某条事件」能力。由 TraceViewerViewModel 实现，
/// 与 ITraceViewHost 同一宿主实例，但语义独立（Host 是 AI 工具副作用，
/// Navigator 是证据链接跳转）。
/// </summary>
public interface INmPanelNavigator
{
    /// <summary>
    /// 按 (T, Type, Subject, EpisodeIndex) 在**当前报告**的事件表中查找并选中。
    /// 找不到返回 false，<paramref name="message"/> 说明原因（报告未生成/事件已不在）；
    /// 成功时 <paramref name="message"/> 可为非 null 的**副作用提示**（如「已清除
    /// 事件筛选」）。不跳到近似行。
    /// </summary>
    bool TrySelectEvent(NmSelected selected, out string? message);
}
```

实现（`NmPanelFlow.cs`）：

```csharp
bool INmPanelNavigator.TrySelectEvent(NmSelected selected, out string? failure)
{
    ArgumentNullException.ThrowIfNull(selected);
    failure = null;

    if (!NmHasReport || _allNmEventRows.Count == 0)
    {
        failure = "当前窗口没有 NM 分析结果，请先分析 NM";
        return false;
    }

    // 时间用微秒级容差比较：T 是 double 秒，序列化/重算后可能有舍入。
    const double tolerance = 1e-6;
    var row = _allNmEventRows.FirstOrDefault(r =>
        Math.Abs(r.T - selected.T) <= tolerance
        && string.Equals(r.Type, selected.Type, StringComparison.Ordinal)
        && string.Equals(r.Subject, selected.Subject, StringComparison.Ordinal)
        && r.EpisodeIndex == selected.EpisodeIndex);

    if (row is null)
    {
        failure = "该事件已不在当前 NM 分析结果中（源或配置已变化）";
        return false;
    }

    // 命中全量行还不够：表格绑的是**筛选后且封顶 500 条**的 NmEventRows
    // （NmPanelFlow.cs:1710-1721）。目标被筛选隐藏或排在 500 条之外时，
    // 设 NmSelectedEvent 用户也看不见——「选中了但什么都没发生」（R1 重要 I1）。
    // 复用 UDS 侧 RevealTransaction 的策略：先清事件筛选，再选中。
    var clearedFilter = false;
    if (!NmEventRows.Contains(row))
    {
        // 先确认「清掉筛选后目标确实能显示」再动用户状态（实施后审查 MEDIUM）：
        // 目标排在 500 条上限之外时，清筛选只是白丢用户的筛选上下文，随后仍会失败。
        var visibleAfterClearing = NmEventFilters
            .Filter(_allNmEventRows, NmEventFilters.All, keyword: "")
            .Take(500)
            .Contains(row);
        if (!visibleAfterClearing)
        {
            failure = "该事件排在事件表 500 条上限之外，当前筛选未被清除；请缩小分析范围后重试";
            return false;
        }

        NmSelectedEventTypeFilter = NmEventTypeFilters[0];  // 「全部」
        NmEventKeyword = "";
        RefreshNmEventRows();
        clearedFilter = true;
    }

    RightPanelSelectedIndex = NmPanelTabIndex;
    NmSelectedEvent = row;
    // 清筛选是显式副作用：告知用户，不能静默丢掉他的筛选上下文（R2 重要 I4）。
    failure = clearedFilter ? "为定位该事件，已清除事件筛选" : null;
    return true;
}
```

> `NmPanelTabIndex` 是右侧 Tab 的 NM 页索引（当前为 3，`TraceViewerView.xaml:394-414`
> 的 0 监视 / 1 采样 / 2 AI / 3 NM）。若 Tab 顺序变化必须同步——与既有的
> `ChatPanelTabIndex` 同款常量。
>
> **清筛选是显式副作用**：用户点链接就是要看那条事件，筛选挡住它不是用户此刻的
> 意图。与 UDS 的 `RevealTransaction` 保持同一策略；失败时明确说明「超 500 条上限」
> 而不是静默选中一个看不见的行。

### 5.4 `EvidenceLocator.TryLocateFrame`

把既有 `LocateTrace` 的逻辑暴露为布尔结果。**不改变任何既有失败文案与匹配规则**：

```csharp
/// <summary>
/// AI 证据链接的「回到某一帧」入口。与 <see cref="LocateTrace"/> 共用匹配与文案，
/// 但返回布尔结果供调用方决策；成功时不写 Signal 侧选中（方向与 2b 联动相反）。
/// </summary>
public bool TryLocateFrame(EvidenceRef evidence, out string? failure)
{
    ArgumentNullException.ThrowIfNull(evidence);

    // Trace 证据必须回到**产生它的那个实例**（fable R1 重要 I6）。
    // 用户从 trace#2 选的帧，链接就该回 trace#2——而不是当前活动的 trace#1。
    // 原实例已关闭时明确失败，不跳到别的实例：帧可能还在（扇出），但用户
    // 看到的不是原来的视图，且 4d 的「在另一个实例中」文案会被误读成成功。
    string? preferred = null;
    if (evidence.Origin == EvidenceOrigin.Trace
        && !string.IsNullOrWhiteSpace(evidence.ViewInstanceId))
    {
        if (_resolveTrace(evidence.ViewInstanceId) is null)
        {
            failure = "该证据所属的追踪视图已关闭，无法定位";
            return false;
        }
        preferred = evidence.ViewInstanceId;
    }

    // UDS 离线证据的 ViewInstanceId 是 "uds.offline"，没有原实例；
    // 但 UDS 离线证据**不应**走帧定位（R2 阻断 B4，见 §5.2），
    // 这个分支只服务 Origin == Trace。
    var targetId = preferred ?? ResolveTargetTraceInstanceId();
    if (targetId is null)
    {
        failure = "没有打开的追踪视图，无法定位";
        return false;
    }

    // 让用户看见（R1 阻断 B4）：AI 视图在前台，只写 SelectedEntry 用户看不到。
    // **激活失败必须返回 false**（R2 重要 I1）：委托是 Func<string, bool>，
    // 不是 Action——壳会 catch 激活异常并只写状态栏，返回 void 无法区分。
    if (_activateTraceInstance is { } activate && !activate(targetId))
    {
        failure = "无法激活目标追踪视图（可能已被关闭或布局正在重建）";
        return false;
    }

    var ok = LocateTrace(evidence, targetId);
    if (!ok)
    {
        failure = _context.LastLocateFailure;
        return false;
    }

    // 回跳成功后同步当前证据，但不触发重定位广播（R2 重要 I2）：
    // 否则 context 仍指着旧证据，断连时的 unresolved 提示会按旧证据走。
    _context.SetCurrentEvidenceWithoutBroadcast(
        evidence with { ViewInstanceId = targetId });
    failure = null;
    return true;
}
```

`WorkspaceContext` 新增：

```csharp
/// <summary>
/// AI 链接回跳成功后同步「当前证据」，但**不触发** <see cref="SelectedEvidenceChanged"/>。
/// <para>
/// 触发广播会再次进入 <see cref="EvidenceLocator"/>，与本次定位形成回环；
/// 而链接的语义是视图导航，不是一次新的选中发布。2b 的联动保持不触发。
/// </para>
/// </summary>
public void SetCurrentEvidenceWithoutBroadcast(EvidenceRef evidence)
{
    ArgumentNullException.ThrowIfNull(evidence);
    SelectedEvidence = evidence;
}
```

**改法**：

1. 把既有 `private void LocateTrace` 改为 `private bool LocateTrace(
   EvidenceRef evidence, string? preferredInstanceId = null)`——所有失败分支
   `return false`，成功分支 `return true`；开头改为
   `var instanceId = preferredInstanceId ?? ResolveTargetTraceInstanceId();`。
   既有调用方（`OnSelectedEvidenceChanged` 的 `Signal` / `Uds` 分支）忽略返回值，
   行为与文案**完全不变**。
2. `EvidenceLocator` 构造加可选参数
   `Func<string, bool>? activateTraceInstance = null`，存字段
   `_activateTraceInstance`。`AppShell` 传一个**带成败**的委托
   （`ActivateMainView` 目前 catch 后只写状态栏，需抽成
   `bool TryActivateMainView(string id)` 返回是否成功；
   `WorkspaceViewController.Activate` 已存在，`:258`）。
   既有测试构造点用默认 null，不受影响。

---

## 6. 链接渲染

### 6.1 `EvidenceTextBlock`

`Views/Controls/EvidenceTextBlock.cs`（新），继承 `TextBlock`：

```csharp
public sealed partial class EvidenceTextBlock : TextBlock
{
    /// <summary>原始消息文本（绑定 ChatMessageViewModel.Content）。</summary>
    public static readonly DependencyProperty ContentProperty = ...;

    /// <summary>快照查找与摘要（绑定 AiConversationViewModel）。</summary>
    public static readonly DependencyProperty EvidenceProviderProperty = ...;

    /// <summary>点击链接的命令（绑定 AiConversationViewModel.OpenEvidenceCommand）。</summary>
    public static readonly DependencyProperty OpenCommandProperty = ...;

    /// <summary>是否正在流式生成。流式期间不解析，结束后一次性重建。</summary>
    public static readonly DependencyProperty IsStreamingProperty = ...;
}
```

行为：

1. `Content` / `EvidenceProvider` / `IsStreaming` 任一变化 → `Rebuild()`。
2. `IsStreaming == true` 时只放一个 `Run(Content)`，**不解析**——避免每个 token 都
   重建 Inlines（O(n²) 且会造成布局抖动）。
3. 否则用正则 `\[\[evidence:(ev_[0-9a-f]{12})\]\]` 切分：
   - 普通段 → `new Run(text)`；
   - 标记段 → `new Hyperlink(new Run(Describe))`，`Click` → `OpenCommand?.Execute(id)`。
4. `Describe`：
   - 找到快照 → `evidence.Selected` 的摘要（复用 `AiConversationViewModel.Describe` 的
     公开版本 `DescribeEvidence(string id)`）；
   - 找不到 → `"未知证据 " + id`（点击后 resolver 返回 `UnknownEvidence`）。

**命令绑定**（`TraceViewerViewChatPanel.xaml`）：

```xml
<controls:EvidenceTextBlock
    Content="{Binding Content}"
    IsStreaming="{Binding IsStreaming}"
    EvidenceProvider="{Binding DataContext, RelativeSource={RelativeSource AncestorType=UserControl}}"
    OpenCommand="{Binding DataContext.OpenEvidenceCommand, RelativeSource={RelativeSource AncestorType=UserControl}}" />
```

> **为什么不用 `TextBlock.Text`**：`TextBlock.Text` 已被基类占用；用独立 DP `Content`
> 与消息 VM 的属性同名，XAML 可读性最好。

### 6.2 `AiConversationViewModel` 的公开面

```csharp
/// <summary>测试：暴露当前可查的快照（只读）。</summary>
internal IReadOnlyList<HandoffEvidence> EvidenceSnapshotsForTest =>
    ChatMessages.SelectMany(m => m.Evidence).ToList();

/// <summary>渲染链接文本用：取某快照的简短摘要。</summary>
public string DescribeEvidence(string evidenceId)
    => FindEvidence(evidenceId) is { } e ? Describe(e) : $"未知证据 {evidenceId}";

internal HandoffEvidence? FindEvidence(string evidenceId)
    => ChatMessages.SelectMany(m => m.Evidence).LastOrDefault(e => e.EvidenceId == evidenceId);

[RelayCommand]
private void OpenEvidence(string? evidenceId)
{
    if (string.IsNullOrWhiteSpace(evidenceId)) return;
    if (FindEvidence(evidenceId) is not { } evidence)
    {
        // UnknownEvidence：ID 不在当前对话里（对话已清空/链接来自旧导出）。
        StatusMessage = "这条证据不在当前对话中（对话可能已被清空）";
        return;
    }
    if (_linkResolver is null)
    {
        StatusMessage = "证据链接服务不可用";
        return;
    }
    var result = _linkResolver.Resolve(evidence);
    if (result.Outcome is LinkOutcome.Located)
    {
        // 成功但可能带副作用提示（NM 清筛选、UDS 回跳事务）；没有提示就不打扰。
        if (result.Message is { Length: > 0 })
            StatusMessage = result.Message;
        return;
    }

    // 失败提示走 StatusMessage（输入区已有绑定）。
    StatusMessage = result.Message ?? "无法定位该证据";
}
```

> **成功不写空串**：`StatusMessage = ""` 会清掉上一条错误/状态，等于「顺手抹掉
> 用户还没看到的信息」。只有确实有新提示时才覆盖（fable R1 阻断 B2 的教训）。

> **为什么不在 resolver 里查对话**：`AiConversationViewModel` 持有 `ChatMessages` 与
> `OpenEvidenceCommand`，天然是「ID → 快照」的唯一所有者。若 resolver 反过来依赖
> 它，会形成 `AiConversationViewModel → resolver → AiConversationViewModel` 的构造
> 循环。resolver 只做「快照 → 定位」，无 UI 状态依赖，可直接单测。
>
> **`UnknownEvidence` 归调用方**：resolver 不返回它（它的输入已是一份快照）；
> 枚举值保留，由 `OpenEvidence` 在查不到快照时表达。

### 6.3 依赖注入生命周期

- `EvidenceLinkResolver` 是**壳内构造**（不是 DI 单例）：`EvidenceLocator` 依赖
  `AppShell` 的实例字典与活动视图，只存在于 `InitializeDockShell`（`AppShell.xaml.cs:781`）。
- 构造顺序（都在 `InitializeDockShell` 内）：

```csharp
_evidenceLocator = new EvidenceLocator(...);   // 既有
if (AiConversationViewModel is { } aiVm)
{
    if (ChatToolContext is null || UdsLogAnalysis is null)
    {
        // 生产组合根用 GetRequiredService 保证两者非空（见下）；
        // 4e-2 的既有测试构造的是部分壳，不能为此抛异常。
        // 链接点击时明确提示「证据链接服务不可用」——不是静默无反应。
        Log.Warning("Evidence links unavailable: ChatToolContext or UdsLogAnalysis not injected");
    }
    else
    {
        aiVm.LinkResolver = new EvidenceLinkResolver(
            _workspaceContext, _evidenceLocator, ChatToolContext, UdsLogAnalysis);
    }
}
```

> **实施修正（fail-fast 的落点）**：生产 fail-fast 由**组合根**承担——AppShell 工厂里
> `UdsLogAnalysis = sp.GetRequiredService<...>()`，`ChatToolContext` 同样；漏注册会在
> 启动时抛。`InitializeDockShell` 里不再对部分构造的测试壳抛异常（4e-2 的
> `AppShellDockShellTests` 只注入 AI 而不注入这两个依赖，那是布局测试的合法形状）。
> `AppHostBuilderTests` 守卫「DI 构造的 shell 与 `UdsLogAnalysis` 是同一实例、
> `Presenter` 已回设」。

- `AppShell` 加属性注入（与 `AiConversationViewModel` / `ChatToolContext` 同款）：
  - `public ViewModels.Uds.UdsLogAnalysisViewModel? UdsLogAnalysis { get; set; }`
  - 组合根工厂里 `UdsLogAnalysis = sp.GetRequiredService<UdsLogAnalysisViewModel>()`，
    并在构造后回设 `UdsLogAnalysis.Presenter = shell`（见 §4.3 的构造循环说明）。
- `AiConversationViewModel` 加 `internal EvidenceLinkResolver? LinkResolver { get; set; }`；
  `OpenEvidence` 在 null 时 `StatusMessage = "证据链接服务不可用"`（测试/无组合根路径）。

> **为什么不做 DI 单例**：`EvidenceLocator` 是壳内状态（实例字典 + 活动视图），
> 容器里没有。强行注册会把壳的内部状态拖进容器。属性注入（组合根在壳初始化后设置）
> 是既有模式（`AiConversationViewModel` / `ChatToolContext` 同款，见
> `WindowAndHostedServicesFlow.cs` 的 AppShell 工厂）。
>
> **fail-fast 而不是静默**：三条 `GetRequiredService` 对应的依赖漏注入时，
> 证据链接会**全部失效且没有任何报错**（用户点链接无反应）。与 4e-1 的 B1
> 同一个坑，必须显式抛。

---

## 7. unresolved（§13.2#14 AI 部分）

- 复用 4d 的 `WorkspaceContext.Unresolved` 与 `MarkUnresolved`（唯一生产调用点：
  `AppShell.xaml.cs:801`，连接断开/重连时）。
- resolver 在 Anchor 判空之后检查 `context.IsUnresolved(anchor)`，命中 → `StaleSource`，
  **不定位、不换主源**。
- 恢复：`MarkResolved` 目前没有生产调用点（4d 注释已说明：重连产生新 sourceId，旧 id
  永不清理）。本批**不新增**「离线源恢复」机制——与上级 spec §6.3 一致。
- **边界**：离线 UDS 的 `SourceId` 是文件名，永远不会进 `Unresolved` 集合；
  `StaleSource` 分支实际只对实时 Trace 证据生效。这不是缺陷，是本批的事实边界。

---

## 8. 两项 4e-1 欠账

### 8.1 双宿主抢焦点

**现状**：`TraceViewerViewChatPanel.xaml.cs` 的 `TryFocusPending` 只看 `IsVisible`。
两个宿主同时可见时，任一 `ChatInputFocusTicket++` 会让**两处**都执行
`ChatInputBox.Focus()`；后执行的那个抢走焦点。

**修法**：把票据状态机抽成 `Views/ChatFocusGate.cs`（实施后审查 MEDIUM：
两条竞态路径必须可被无头测试钉住），控件只做 WPF 接线：

```csharp
private ChatFocusGate? _focusGate;
private ChatFocusGate FocusGate => _focusGate ??= new ChatFocusGate(
    () => IsVisible,
    ShouldFocusNow,
    action => Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(action)),
    () => { ChatInputBox.Focus(); ChatInputBox.CaretIndex = ChatInputBox.Text.Length; });

// VM 票据变化 → FocusGate.Request()；IsVisibleChanged → FocusGate.TryFocus()

internal sealed class ChatFocusGate
{
    public void Request() { _pending = true; TryFocus(); }

    public void TryFocus()
    {
        if (!_pending || !_isVisible()) return;

        // 双宿主（TraceViewer 窗口 + ai 停靠视图）共享同一 ChatInputFocusTicket。
        // 只有**活动窗口**的宿主可以抢焦点；非活动时**丢弃**票据——保留到之后
        // 激活再聚焦会让旧 Handoff 在用户切回窗口时突然抢焦点（R1 重要 I5）。
        if (!_shouldFocusNow()) { _pending = false; return; }

        _pending = false;
        _schedule(() =>
        {
            // 调度与执行之间活动窗口可能已改变（I5）：回调里再校验一次。
            if (!_shouldFocusNow()) return;
            _focus();
        });
    }
}

/// <summary>测试接缝：窗口为 null（设计器/DirectContent）时允许聚焦。</summary>
internal bool ShouldFocusNow() => ShouldFocusNow(Window.GetWindow(this), IsVisible);
internal static bool ShouldFocusNow(Window? window, bool isVisible)
    => window is not { IsActive: false } && isVisible;
```

**测试**（`ChatFocusGateTests`）：`ShouldFocusNow` 判据（null 窗口 / 非活动 /
不可见）；`ChatFocusGate` 状态机——非活动时票据被丢弃（之后激活不补聚焦）、
调度后执行前失活不聚焦、可见前持票、可见后消费。

- 不新增 `IsActiveHost` 依赖属性，也不需要容器设置——`Window.IsActive` 是 WPF 的
  权威判据。
- 两个宿主必然位于不同窗口（TraceViewer 独立窗口 vs 主窗口的停靠视图），判据成立。
- 真实双窗口的焦点转移留人工验收（§9.3）；无头 CI 覆盖的是判据与票据状态机。

### 8.2 J1939 无宿主的明确答复

**现状**：`TraceChatToolContext.GetFrames` 在无宿主时只返回 registry 帧（无虚拟帧），
四个工具（`GetSignalOverview` / `SearchSignalTrace` / `AnomalyScan` /
`AnalyzeTimingSequence`）零命中，AI 会把「没有数据」说成「总线上没有」。

**修法**（fable R1 重要 I2/I3 修正后）：

1. `IChatToolContext` 加 `bool HasJ1939Reassembly { get; }`。
   - 生产 `TraceChatToolContext` 已有该属性（`:66-67`），加接口声明即可。
   - `IChatToolContext` 的**所有实现**都要同步：`tests/.../FakeChatToolContext.cs`
     是另一实现，必须补上（默认 false）。
2. 新增 `J1939GapNotice` 帮助方法（`Services/ChatTools/`）：

```csharp
internal static string? BuildMissingReassemblyNotice(
    IChatToolContext context,
    bool hasNoEffectiveResult,              // 本次查询**没有任何成功命中**（见下表）
    IReadOnlyList<ReplayFrame> frames)      // 本次实际查询的帧
{
    // 两个条件缺一不可：
    // - 无有效结果：有正常结果时附加“多帧报文查不到”是误导（R1 I2）。
    // - 帧里确实有 TP.CM/TP.DT：没有 TP 帧的空结果与 J1939 无关（噪音）。
    if (!hasNoEffectiveResult || context.HasJ1939Reassembly) return null;

    // 用权威解析而非手写掩码：TP.CM = PGN 0x00EC00、TP.DT = PGN 0x00EB00
    // （`TpCmMessage.cs:14` / `TpDtMessage.cs:4` 的注释）。J1939 的 PGN 位布局
    // 还涉及 EDP/DP/PDU1（`J1939Id.cs`），手抄掩码漏一位就漏报。
    var hasTp = frames.Any(f =>
        f.IsExtended
        && new J1939Id(f.Id & J1939Id.Raw29Mask).Pgn is 0x00EC00u or 0x00EB00u);
    if (!hasTp) return null;

    return "当前没有 J1939 重组数据（未打开 TraceViewer 窗口，多帧报文不会生成虚拟帧）。" +
           "多帧报文信号查不到不代表总线上没有；打开 TraceViewer 窗口后可重新查询。";
}
```

3. 四个工具在构造 root **之后**按「有效命中」判定（R2 阻断 B3）：

| 工具 | 「无有效命中」的判据 | root 类型 |
|---|---|---|
| `GetSignalOverviewTool` | `signals` 中**不含 `error` 的成功项数量 == 0** | `JsonObject` |
| `SearchSignalTraceTool` | `signals` 中**不含 `error` 的成功项数量 == 0** | `JsonObject` |
| `AnomalyScanTool` | `top_changes` 数组为空 | `JsonObject` |
| `AnalyzeTimingSequenceTool` | `events` 数组为空 | `JsonObject` |

   > **不能用数组 `Count == 0` 判定 overview/trace**：这两个工具对每个无帧信号
   > 追加一个带 `error` 的 JsonObject（`GetSignalOverviewTool.cs:59-80`、
   > `SearchSignalTraceTool.cs:74-109`）。只请求多帧报文信号时数组非空但全是
   > error——正是本项欠账要保持提示的场景。错误项不算有效命中。

   `notice` 非 null 才写 `root["note"] = notice`。
   **不改** `GetFrames` 的签名——工具层是唯一知道「结果为空意味着什么」的地方。
   帮助方法不需要 `sourceIds` 参数：四个工具已各自聚合了本次查询的帧。

> **为什么用 `J1939Id.Pgn` 而不是字符串/裸掩码**：J1939 扩展帧的 PGN 位布局涉及
> EDP/DP/PDU1（`J1939Id.cs:34-35`）；直接匹配 `f.Id` 的完整值会把优先级/源地址位
> 也算进去，手写掩码则容易漏 EDP/PDU1 分支。用权威解析，判据只有一处。

---

## 9. 测试

### 9.1 新测试

| 测试类 | 用例 | 反向验证锚点 |
|---|---|---|
| `EvidenceLocatorFrameTests` | `TryLocateFrame` 命中 → 返回 true 且 `SelectedEntry` 被设 + **激活委托被调用** + **`context.SelectedEvidence` 被同步**；空缓冲 → false + 「尚未收到」；同 ID 不同通道 → 不命中；标准/扩展同值 → 不命中；被过滤 → false + 「过滤」；已淘汰 → false + 「淘汰」；**Trace 证据按 `ViewInstanceId` 回到原实例**（即使另一个实例是活动的）；**原实例已关闭 → false + 「所属追踪视图已关闭」**；**激活委托返回 false → false + 明确文案，且不写 `SelectedEntry`** | 删通道比较 → 红；删扩展位比较 → 红；删 ViewInstanceId 路由 → 原实例用例红；删激活调用 → 激活断言红；删激活失败判定 → 失败用例红 |
| `HandoffCoordinatorTests`（扩） | `FromTrace`：`TraceSelected` 全字段 + Anchor 四项 + SourceId；`FromNm`：`NmSelected`；`FromUds`：Index/SID/Name/State/Nrc 来自真实事务；响应帧缺失 → Anchor null；**同一帧带/不带 `MessageName` → 同一 EvidenceId** | 改回 `UdsSelected(0,0,...)` → 红；删 Anchor 判空 → 红；把 `MessageName` 加回哈希 → 幂等测试红 |
| `TraceHandoffTests` | 命令 CanExecute（无选中/无 aiVm → false）；点按钮 → **presenter 被调用** + 暂存证据 + 预填 + 不发送；无 DBC → MessageName null 但仍能 Handoff；**空 SourceId → 不构造快照 + 明确提示**；多实例的 SourceId 委托各取各的 | 去掉 SourceId 委托 → SourceId 为空断言红；删 DBC 容错 → 无 DBC 用例红；删空 SourceId 守卫 → 空会话用例红；删 presenter 调用 → 可见落点断言红 |
| `NmHandoffTests` | 解读事件 → `NmSelected` 暂存；总结 → **无暂存**且清掉旧暂存；解读不调用 presenter（窗口内切 Tab） | 总结改成 Handoff → 串味断言红；解读误调 presenter → 断言红 |
| `UdsLogHandoffTests` | 不打开 TraceViewer 窗口；直投 aiVm；**presenter 被调用**；`UdsSelected` 真实字段；四字段缺 → Anchor null；`FinalKind` 非 Positive/Negative → Anchor null；**无选中事务 → 整份报告纯文本预填、无快照**（既有行为保留）；已删的 payload 类型不再出现；**`resources` 为空（不伪造 ODX）** | 改回 payload 适配层 → 编译红/断言红；删 FinalKind 判据 → pending 用例红；删 presenter 调用 → 可见落点断言红；删整份报告分支 → 既有功能回归红 |
| `EvidenceLinkResolverTests` | Trace 命中 → Located；帧不在 → TargetGone；Anchor null → TargetGone 不 NRE；unresolved → StaleSource 且**不写 SelectedEntry**；**Uds → 只做事务回跳（报告匹配且序号存在 → Located + 提示）；报告不匹配 → TargetGone；绝不调用 `TryLocateFrame`**；NM 无宿主 → NoHost；NM 有宿主命中/不命中；NM 证据在 Anchor 判空之前分流；`UnknownEvidence` 由 `OpenEvidence` 给出 | 删 Anchor 判空 → NRE 红；删 unresolved 检查 → 红；把 NM 放到判空之后 → NM 用例红；Uds 调回 `TryLocateFrame` → 反向断言红；删「不写 SelectedEntry」断言 → unresolved 用例红 |
| `EvidenceTextBlockTests` | 标记渲染为 Hyperlink、普通文本保留；未知 ID 显示「未知证据」；点击触发命令；`IsStreaming` 时不解解析；**`true→false` 且 Content 不再变化时重建**；XAML 资源运行时解析 | 删解析 → Hyperlink 断言红；流式期解析 → 性能守卫（计数）红；不监听 IsStreaming 变化 → 转换用例红 |
| `ChatFocusGateTests` | `ShouldFocusNow`：null 窗口 → true；非活动 → false；不可见 → false；**非活动时票据被丢弃**（之后 IsVisibleChanged 不再聚焦）；**回调执行前二次校验**（模拟调度期间失活 → 不聚焦） | 去掉 IsActive 判定 → 双聚焦断言红；保留票据 → 丢弃断言红；删回调二次校验 → 竞态用例红 |
| `J1939GapNoticeTests` | **四个工具端到端**（R2 阻断 B3）：只请求多帧报文信号（帧含 TP）→ 结果含 `note`；混合正常/失败信号 → **无 note**；无 TP 帧 → 无 note；有重组数据 → 无 note | 把 overview/trace 的判据改回 `Count == 0` → TP-only 用例红；去掉 TP 判据 → 无 TP 用例红；去掉「有效命中」判据 → 混合用例红 |
| `ViewPresenterTests` | 生产 `AppShell` 实现 `IViewPresenter`；`TryPresent("ai")` 让 Hidden 的 `ai` 视图变为可见/活动（真实 STA 壳）；`TryPresent("uds.logAnalysis")` 激活对应停靠视图；**未知 viewTypeId → false**；**目标视图工厂失败 → false** | 删实现 → 类型断言红；viewTypeId 改错 → 激活断言红；改回 void → 失败用例编译红 |
| `UdsTransactionRevealTests` | `TrySelectTransaction`：报告匹配 + 序号存在 + presenter 成功 → true；**presenter 为 null → false**；**`TryPresent` 返回 false → false 且不选中**；序号不存在 → false | 去掉 presenter 判定 → null/false 用例红；先选中后激活 → 不可见断言红 |
| `WorkspaceContextTests`（扩） | `SetCurrentEvidenceWithoutBroadcast` 更新 `SelectedEvidence` 且**不触发** `SelectedEvidenceChanged`；抑制期间也不受影响 | 改成调用 `Publish` → 广播计数断言红 |

### 9.2 编译影响清单（删除/改签名的完整范围）

| 文件 | 影响 | 处置 |
|---|---|---|
| `AppHostBuilder.cs:438-446` | `UdsLogAnalysisViewModel` 构造签名变（handoff → aiConversation；**presenter 不进 ctor**） | 改注册；AppShell 工厂回设 `Presenter` |
| `AppHostBuilderTests.cs:879` | 构造点 | 构造只传 aiConversation；需要 presenter 的用例设 `FakePresenter` |
| `AppShellViewModelTests.cs:323-325` | 构造点 | 同上 |
| `UdsLogAnalysisFunctionalAddressTests.cs:32-34` | 构造点 | 同上 |
| `UdsLogAnalysisConclusionSummaryTests.cs:30-32` | 构造点 | 同上 |
| `UdsLogAnalysisViewModelTests.cs:32,838-841` | 构造点 + 旧的 handoff 断言 | 改构造；handoff 断言改为 aiVm 断言 |
| `ViewModels/TraceViewerViewModel/ChatToolContextFlow.cs:20-69` | `TraceViewerViewModel` 仍实现 `IChatToolContext` 并显式转发 | 补 `HasJ1939Reassembly => _chatToolContext.HasJ1939Reassembly` |
| `UdsOfflineAiPromptBuilderTests` | 调 `.Build(...).Prompt` | 改 `.BuildPrompt(...)`，纯文本断言不变 |
| `UdsPartialReportWordingTests` / `UdsNoiseTruncationTests` / `UdsEchoCheckReportingTests` | 同上 | 同上；**报告语义用例不得随 payload 删除** |
| `TraceFrameNavigatorTests.cs` | 专测待删接口 | 整体删除；匹配规则由 `EvidenceLocatorFrameTests` 覆盖 |
| `ITraceViewerChatHandoffService` 的 `NoopHandoff` / `FakeHandoff` / `TraceViewerChatHandoffService` | 接口删除 | 实现一并删除 |
| `TraceViewerUdsHandoffTests.cs` | 依赖 payload 的 3 条窗口侧用例 | 改为直接 `AcceptChatHandoff(HandoffEvidence, prompt, hint)` |
| `FakeChatToolContext.cs` | 需补 `HasJ1939Reassembly` | 默认 false |

### 9.3 WPF 焦点测试的现实约束

WPF 的 `Window.IsActive` 需要窗口真正激活，CI/无头环境可能拿不到焦点。测试策略：

- 不在无头环境断言真实焦点转移；改为断言 **`ShouldFocusNow` 的守卫逻辑**
  （null 窗口 = 测试/DirectContent 场景 → 允许；非活动 / 不可见 → 拒绝）与
  **回调前的二次校验**（用可控的 `Dispatcher` 时序模拟调度期间失活）。
- 真实双窗口行为留人工验收（§10）。

> 这条必须写明：否则会写出「在 CI 里永远绿」的伪焦点测试（4e-1 的教训）。

---

## 10. 验收

| 步骤 | 预期 |
|---|---|
| 工作台 Trace 选帧 → 「在 AI 中分析」 | **主窗口的 `ai` 视图被物化并激活**；输入框预填问题，不自动发送 |
| 上述 Handoff → 发送 → 点回答里的链接 | 快照含真实 FrameIdRaw/扩展位/微秒/通道；工作台 Trace **激活原实例**、选中该行并滚动到可见 |
| 在 trace#2 选帧 Handoff，把 trace#1 切为活动后点链接 | 回到 **trace#2**（不是当前活动的 trace#1）；trace#2 已关闭时提示「所属追踪视图已关闭」 |
| 选中帧被 MaxRows 淘汰后点链接 | 明确提示「原帧已被 MaxRows 淘汰」，不跳到别的行 |
| 选中帧被过滤隐藏后点链接 | 提示「被过滤条件隐藏，清除过滤后可见」 |
| 打开 DBC 前 Handoff | 快照 `MessageName` 为空但仍有帧坐标；链接仍可定位 |
| 未连接通道时选残留帧点「在 AI 中分析」 | 提示「当前没有活动的实时会话」，不构造空 SourceId 快照 |
| NM 选事件 → 「在 AI 中解读」→ 发送 | 快照含 `(T, Type, Subject, EpisodeIndex)`；链接点击后 TraceViewer 切到 NM 页并选中该行 |
| NM 事件被当前筛选隐藏后点链接 | 清空事件筛选 → 选中该行，并提示「为定位该事件，已清除事件筛选」；超过 500 条上限时明确提示，不静默选中不可见行 |
| NM 报告被重新分析后点旧链接 | 提示「事件已不在当前 NM 分析结果中」，不选近似行 |
| NM 「总结」→ 发送 | 输入框预填总结问题；**不携带任何快照**；系统提示不列证据 |
| UDS 离线页选事务 → 「在 AI 中解读」 | **不打开 TraceViewer 窗口**；**主窗口的 `ai` 视图被激活**并预填；发送后快照含真实事务序号/SID/名称/状态/NRC |
| UDS 事务无响应帧 → Handoff → 点链接 | AI 视图内提示「没有可定位的帧坐标」，不 NRE |
| UDS 有响应帧 → 点链接 | **激活 `uds.logAnalysis` 视图并选中对应事务**；提示「已回到分析页的事务（离线报告不参与实时帧定位）」；报告已换 → 明确提示「已不在当前分析页中」 |
| 关闭 trace 源（断连）→ 点旧链接 | 「来源已卸载」，不跳别的源 |
| 重新连接后点旧链接 | 旧源 id 已失效（新会话新 id），仍提示失效；重新加载后新 Handoff 正常 |
| 双宿主同时可见：在 ai 视图打字，TraceViewer 收到 Handoff | 焦点留在 ai 视图的输入框，不被抢走 |
| ai 视图独立打开（无 TraceViewer）→ 让 AI 查 J1939 多帧信号 | 答复明确说明「没有 J1939 重组数据」，不是静默零命中 |

---

## 11. 边界（明确不做）

- **不做**：TraceViewer 窗口的帧表（`TryNavigate` 的 Seek 落点随接口一起删除）。
- **不做**：离线 UDS 证据的 `.tmtrace` 内容指纹（`ResourceFingerprint` 留 null）。
- **不做**：UDS 离线证据的**帧定位**。离线 `SourceId`（文件名）与工作台 Trace 的
  实时会话 GUID 没有可验证映射，`LocateTrace` 只比四项坐标，会误撞无关帧（R2 B4）。
  回跳只到离线分析页的事务；未来做「离线源 ↔ Trace 实例」映射时再补。
- **不做**：离线源删除后进入 unresolved（4d 的 `MarkUnresolved` 只有实时断连调用点）。
- **不做**：共享光标（`TimeCursorChanged`）的 unresolved（2b 欠账）。
- **不做**：XCP 入口。

---

## 12. 与上级 spec 的偏差（必须回写）

| 上级 spec 位置 | 原文 | 本批裁决 | 理由 |
|---|---|---|---|
| §6.2 Trace 路由 | `ITraceFrameNavigator.TryNavigate`（TraceViewer Seek） | `EvidenceLocator.TryLocateFrame`（工作台 Trace 行） | sourceId 域不互通（§2.1）；窗口无帧表；接口无真实生产者 |
| §6.2 Uds 路由 | 「激活 `uds.session` 并选中该事务」 | **只回跳离线分析页的事务**（`TrySelectTransaction` + 激活 `uds.logAnalysis`）；不做帧定位；删除 `Published` | 离线事务不在在线 `uds.session` 里（§2.3）；离线 SourceId 与实时域不同，帧定位只能靠坐标巧合（R2 B4） |
| §6.2 Uds 链接落点 | 「→ 4d 定位 Trace 行 → Published」 | 离线 UDS 证据不定位实时帧；只回跳事务 | 同上（R2 B4） |
| §6.2 链接可见性 | 未规定 | 新增 `IViewPresenter.TryPresent`：Trace/UDS 入口先激活 `ai` 视图再 Handoff；UDS 回跳激活 `uds.logAnalysis` 且**成败参与结果** | `ai` 默认 Hidden，只预填看不到（B3/R3 I3） |
| §6.2 多实例 | 未规定 | Trace 证据按 `anchor.ViewInstanceId` 回到原实例并激活；原实例关闭则失败 | 「正确源视图」不是「任意能装下这帧的视图」（B4/I6） |
| §7.1 Trace 入口 | 未规定可见反馈 | 同 `IViewPresenter` | 同上 |
| §7.2 | 两个 NM 入口都构造快照 | 只有解读事件构造；总结保留纯文本 | 总结没有选中对象（§2.4） |
| §6.2 `NoHost` | 「没有可用的 Trace 宿主」 | 收窄为「没有 NM 面板」（Trace 分支不再有 NoHost） | 工作台 Trace 实例总存在 |
| §6.2 resolver API | `Resolve(HandoffEvidence)` + `Resolve(id)` 并存 | 统一 `Resolve(HandoffEvidence)`；ID→快照查找在 `AiConversationViewModel` | 解开 VM↔resolver 构造循环（§6.2） |
