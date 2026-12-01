# 工作台 §12.2 第 2b 批：共享上下文与 Trace↔Signal 双向定位 实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 建立最小可用的 `WorkspaceContext`，让 Trace 选中帧与 Signal 选中行经它双向定位，且反向定位不产生回环广播。

**Architecture:** 适配器模式。`TraceViewModel` / `SignalViewModel` 都不认识 `WorkspaceContext`；两个 `*SelectionPublisher` 在组合根订阅 VM 的选中属性并转发给 `WorkspaceContext`，`EvidenceLocator` 反向订阅 context 并写对方 VM 的选中属性。选中态用**键**而非对象引用（Signal 行每 33 ms 被替换）。`WorkspaceContext` 不拥有数据来源，只广播「谁选中了什么」。

**Tech Stack:** .NET 10 / WPF / C# 13 / xUnit + FluentAssertions / CommunityToolkit.Mvvm

**Spec:** `docs/superpowers/specs/2026-11-29-workspace-trace-replay-signal-design.md` §1.1（2b 范围）、§6.4（实现形态与六个数据缺口）、§9.1#7–16、§9.2#3–4 + 总 spec `2026-11-29-canoe-workspace-design.md` §4.3（Context 职责）、§7.1（证据引用）、§13.2#3 的 Trace↔Data 子项、#14 的共享光标部分

## Global Constraints

- **提交纪律**：每个任务的「Commit」步骤**仅在用户明确授权提交时执行**。未授权时把改动留在工作区，并在 SDD 台账记录 `未提交`。不得自行 commit/push。
- **只跑定向测试**：禁止全量 `dotnet test`。每个任务只跑本任务列出的 `--filter`。用户曾因跑全量测试发火。
- **TDD**：每个任务先写失败测试（RED），跑出预期失败，再写最小实现（GREEN）。测试必须「去掉修复就变红」，不得写空转断言。
- **注释语言**：面向用户/业务逻辑用中文；技术 API、外部接口、协议字段用英文。
- **不许静默降级**：异常要么处理，要么显式上报，禁止 `catch { }` 吞掉。
- **VM 不得引用 `WorkspaceContext`**：`TraceViewModel` / `SignalViewModel` 不得出现该类型（§6.4 硬约束）。发布/定位逻辑一律放 `Workspace/Context/`，由组合根接线。
- **Signal 侧选中存键不存引用**：`SignalEntry` 每 33 ms 被 `Upsert` 整个替换，任何持有引用的选中态都会在下一 drain 悬空（§6.4 ★ 行）。
- **本批不做 Graphics 反向定位**：`SignalGraphicsView` 无行选中入口，曲线点击定位属后续待办（§1.1、§9.2#3 注）。
- **本批不认领多实例**：2b 期间 `trace` 仍是 `Single`。§9.1#12 只验「两个视图订阅同一 `sourceId`，`viewInstanceId` 不同」，真正的多实例属 2c。
- **本批不做每实例状态持久化**：`views[].state` 无载体，属工作区文件批次（§7.1）。

## Review Focus

1. **搜索过滤下表格每 33 ms 全量重建** —— `ApplyFilter` 的节流条件第三条是 `FilteredSignals.Count == Latest.Count`（`FilterFlow.cs:44`）。搜索过滤掉任何一行时该条件永远为假，节流失效，`Clear()` + 全量重加每 drain 执行一次。**这是 2b 的头号阻塞**：不修行选中在搜索下根本稳不住。对应 Task 1。
2. **Signal 选中存了对象引用** —— 若 `SelectedSignalEntry` 是 `SignalEntry` 类型，33 ms 后指向已脱离 `Latest` 的孤儿对象，`DataGrid.SelectedItem` 显示为空。对应 Task 4 的 `Selected_Key_Survives_Drain`。
3. **回环广播** —— `EvidenceLocator` 写对方 VM 的选中属性会再次触发 Publisher 广播，形成 A→B→A 无限循环。抑制点必须在 `WorkspaceContext.Publish` 的出口。对应 Task 6 的 `Reverse_Locate_Does_Not_Rebroadcast`。
4. **帧级失败被写成源级 unresolved** —— `MarkUnresolved(sourceId)` 会让同源**全部**证据失效。DBC 未加载、ID 不在 DBC、行被过滤都是帧级/行级，只能走 `ReportLocateFailure`。对应 Task 9 的四条 `Locate_*` 测试。
5. **`SelectedEntry` 变 null 时静默 return** —— `Clear()` 和右键空白区（`TraceView.xaml.cs:88`）都会置 null。发布者若不广播「无选中」，context 留着旧证据，两边脱节。对应 Task 9 的 `Clearing_Trace_Selection_Clears_Context_Evidence`。
6. **发布者订阅挂在 Loaded/Unloaded** —— AvalonDock 浮动/停回触发多次 `Unloaded → Loaded`，挂在那里会让一次选中广播多次。必须挂实例生命周期。对应 Task 6 的 `Publisher_Stops_Broadcasting_After_Dispose`。
7. **`sourceId` 用 channelId 冒充** —— 一个会话可跨多通道，用通道 ID 会让同一会话的不同通道被当成不同源，多通道联动直接失效。对应 Task 3 的 `Source_Id_Is_Session_Scoped_Not_Channel_Scoped`。

---

## 文件结构

**新建**

| 文件 | 职责 |
|---|---|
| `src/PeakCan.Host.App/Workspace/Context/EvidenceRef.cs` | 证据引用值对象（不可变） |
| `src/PeakCan.Host.App/Workspace/Context/WorkspaceContext.cs` | 纯广播：选中证据 + 联动组订阅表 + unresolved 集合 + 实例移除事件转发 |
| `src/PeakCan.Host.App/Workspace/Context/TraceSelectionPublisher.cs` | 订阅 `TraceViewModel.SelectedEntry` → context |
| `src/PeakCan.Host.App/Workspace/Context/SignalSelectionPublisher.cs` | 订阅 `SignalViewModel.SelectedSignalKey` → context |
| `src/PeakCan.Host.App/Workspace/Context/EvidenceLocator.cs` | 反向：context → 对方 VM 定位，带回环抑制 |
| `src/PeakCan.Host.App/Workspace/Context/EvidenceSourceIdProvider.cs` | 实时会话标识（连接建立时生成） |
| `tests/PeakCan.Host.App.Tests/Workspace/Context/WorkspaceContextTests.cs` | context 广播与订阅表 |
| `tests/PeakCan.Host.App.Tests/Workspace/Context/EvidenceLocatorTests.cs` | 双向定位 + 回环抑制 + 错误态 |
| `tests/PeakCan.Host.App.Tests/Workspace/Context/SelectionPublisherTests.cs` | 发布者生命周期与幂等 |

**修改**

| 文件 | 改动 |
|---|---|
| `src/PeakCan.Host.App/ViewModels/SignalViewModel/FilterFlow.cs` | `ApplyFilter` 改为按键原地更新，不发 Reset（Task 1） |
| `src/PeakCan.Host.App/ViewModels/SignalEntry.cs` | 补 `ChannelHandle` / `TimestampMicroseconds` / `FrameIdRaw` / `FrameIsExtended`（Task 4） |
| `src/PeakCan.Host.App/ViewModels/SignalViewModel/FrameIngestFlow.cs` | `ApplyFrame` 把帧身份写进 entry（Task 4） |
| `src/PeakCan.Host.App/ViewModels/SignalViewModel/SelectionFlow.cs` | 新增 `SelectedSignalKey` 属性（Task 4） |
| `src/PeakCan.Host.App/ViewModels/TraceViewModel/FilterStateFlow.cs` | 新增 `SelectedEntry` 属性（Task 5） |
| `src/PeakCan.Host.App/ViewModels/TraceViewModel/DbcBindingFlow.cs` | 新增 `TryResolveMessage(uint, bool, out Message, out string?)` 只读查询（Task 7） |
| `src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs` | 新增 `ViewInstanceRemoved` 事件（Task 2） |
| `src/PeakCan.Host.App/Views/TraceView.xaml` + `.xaml.cs` | DataGrid 选中同步到 VM（Task 5） |
| `src/PeakCan.Host.App/Views/SignalDataView.xaml` + `.xaml.cs` | DataGrid 选中同步到 VM（Task 4） |
| `src/PeakCan.Host.App/AppShell.xaml.cs` | 组合根接线：建 context / publishers / locator（Task 8） |

---

### Task 1: 修掉搜索过滤下的表格全量重建

> **2026-12-01 实施修正（R-1，已实证）：** 本任务原先的修法是「把 `ApplyFilter` 的
> 全量重建改成只对变化的行发 `Replace`」，理由是 Reset 会清空 DataGrid 选中。
> **实测证伪**：`DataGrid` 在**被选中的那一行**发生 Replace 时同样清空 `SelectedItem`。
> 真正可行的修法是**行对象跨 drain 稳定**——`Upsert` 原地改值不换对象。
> 探针证据（已固化为 `tests/PeakCan.Host.App.Tests/Views/DataGridRowStabilityTests.cs`）：
>
> | 操作 | 选中 |
> |---|---|
> | `Clear()` + 重加（Reset） | 丢 |
> | 替换**被选中**的行对象（Replace） | **丢** |
> | 替换**未选中**的行对象 | 保留 |
> | 行对象不变、只改值 + `PropertyChanged` | **保留（10 次刷新）** |
>
> 下面 Step 3 的代码已按此修正更新。

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/SignalEntry.cs`（值字段改为可变 + `UpdateFrom`）
- Modify: `src/PeakCan.Host.App/ViewModels/SignalViewModel/FilterFlow.cs:31-67`
- Modify: `src/PeakCan.Host.App/ViewModels/SignalViewModel/FrameIngestFlow.cs`（`Upsert`）
- Modify: `src/PeakCan.Host.App/ViewModels/SignalViewModel.cs`（删两个字段）
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/SignalViewModelTests.cs`（追加）
- Test: `tests/PeakCan.Host.App.Tests/Views/DataGridRowStabilityTests.cs`（新建，前提探针）

**Interfaces:**
- Consumes: 无
- Produces:
  - `SignalEntry` 的行身份（`Message`/`Signal`）不变，显示字段可变并发通知
  - `SignalEntry.UpdateFrom(SignalEntry)`（`internal`）——原地搬运显示字段
  - `ApplyFilter` 的行为契约：可见键序未变时**不发任何集合事件**；纯追加时只 `Add`；只有删行或顺序变化才发 `Reset`

**为什么这是第一个任务：** 不修它，后面所有「选中一行」的测试在搜索场景下都会假绿或假红。它是 2b 的地基。

- [ ] **Step 1: 写失败测试**

在 `SignalViewModelTests.cs` 末尾追加：

```csharp
    /// <summary>
    /// 2b Task 1：搜索过滤生效时，连续 drain 不得全量重建 FilteredSignals。
    /// 旧实现的节流第三条件是 `FilteredSignals.Count == Latest.Count`，
    /// 搜索过滤掉任何一行就永远为假 → 每 33 ms Clear + 全量重加 → 行选中每 33 ms 丢失。
    /// </summary>
    [Fact]
    public void FilteredSignals_Does_Not_Reset_When_Filter_Is_Active_Across_Drains()
    {
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"), Sig("Temp"));
        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg); DrainPending_ForTest(vm);

        vm.SearchText = "Sp";          // 只留 Speed，Rpm/Temp 被过滤
        ApplyFilter_ForTest(vm);

        var resets = 0;
        vm.FilteredSignals.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
                resets++;
        };

        // 再推 3 帧（值变了，行集合没变）
        for (var i = 0; i < 3; i++)
        {
            vm.ApplyFrame(MakeFrame(0x100, (byte)(i + 2)), msg);
            DrainPending_ForTest(vm);
        }

        resets.Should().Be(0,
            "搜索过滤生效时表格不得每 drain 全量重建，否则 DataGrid 的 SelectedItem 每 33 ms 被清空");
        vm.FilteredSignals.Should().ContainSingle(e => e.Signal == "Speed");
    }
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SignalViewModelTests.FilteredSignals_Does_Not_Reset_When_Filter_Is_Active_Across_Drains"`
Expected: FAIL，`resets` 为 3（每次 drain 一次 Reset）。

- [ ] **Step 3: 改 `ApplyFilter` 为按键原地更新**

**先改 `SignalEntry`**：把 `Raw` / `Physical` / `Unit` / `ValueTableName` 从 `init`
改成可变属性（保留 `Message` / `Signal` 为 `init` 行身份），加 `UpdateFrom`：

```csharp
    /// <summary>
    /// 把 <paramref name="source"/> 的显示字段原地搬进本行，逐字段发变更通知。
    /// <b>不复制 <see cref="IsSelected"/>：</b>勾选态属于本行，来源对象每帧新建、
    /// <c>IsSelected</c> 恒为 false；行对象不变后勾选自然保留。
    /// </summary>
    internal void UpdateFrom(SignalEntry source)
    {
        Raw = source.Raw;
        Physical = source.Physical;
        Unit = source.Unit;
        ValueTableName = source.ValueTableName;
    }
```

**再改 `Upsert`**（`FrameIngestFlow.cs`）：命中已有行时 `Latest[i].UpdateFrom(entry)`，
不再 `Latest[i] = entry`。删掉手工回填 `entry.IsSelected = Latest[i].IsSelected` 那一行
（不再需要）。

替换 `FilterFlow.cs:31-67` 整个方法：

```csharp
    private void ApplyFilter()
    {
        var pattern = SearchText.AsSpan().Trim();
        var trimmed = pattern.IsEmpty ? "" : pattern.ToString();

        // 2b：判据从「计数相等 + 时间窗」改为「可见键序列未变」。
        // 旧判据的第三条是 FilteredSignals.Count == Latest.Count，只要搜索
        // 过滤掉任何一行就永远为假，整个 AND 短路——节流彻底失效。
        // 新判据只看「哪些行可见、顺序如何」是否变了。
        var visible = new List<SignalEntry>(Latest.Count);
        foreach (var e in Latest)
        {
            if (pattern.Length == 0
                || e.Message.AsSpan().Contains(pattern, StringComparison.OrdinalIgnoreCase)
                || e.Signal.AsSpan().Contains(pattern, StringComparison.OrdinalIgnoreCase))
            {
                visible.Add(e);
            }
        }

        var patternUnchanged = trimmed == _lastFilterPattern;

        if (patternUnchanged && SameKeysInOrder(visible, FilteredSignals))
        {
            // 键序未变：什么都不做。值更新由 Upsert 原地改行对象 + 属性通知
            // 完成，表格不需要任何集合级事件，选中与滚动位置原样保留。
            return;
        }

        _lastFilterPattern = trimmed;

        // 只有「在末尾追加」是安全的增量：既有的行对象一个都不动，选中不会丢。
        if (patternUnchanged
            && visible.Count > FilteredSignals.Count
            && SameKeysInOrder(visible.GetRange(0, FilteredSignals.Count), FilteredSignals))
        {
            for (var i = FilteredSignals.Count; i < visible.Count; i++)
                FilteredSignals.Add(visible[i]);

            NotifyEmptyStateChanged();
            return;
        }

        FilterRebuildCount++;

        // 键序变了（搜索词变化 / 行被删 / 顺序变化）：全量重建。这是唯一发 Reset 的路径。
        FilteredSignals.Clear();
        foreach (var e in visible) FilteredSignals.Add(e);

        NotifyEmptyStateChanged();
    }

    /// <summary>
    /// 两个序列的 (Message, Signal) 键是否逐个相同。只比键不比引用：行对象现在
    /// 跨 drain 稳定，但搜索词变化时两个集合仍可能持有不同实例的等价行。
    /// </summary>
    private static bool SameKeysInOrder(
        IReadOnlyList<SignalEntry> a, IReadOnlyList<SignalEntry> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i].Message != b[i].Message || a[i].Signal != b[i].Signal) return false;
        }
        return true;
    }
```

**同时删掉两个已无用的字段，避免 CS0414（只写不读）警告破坏「0 warnings」：**

- `_lastFilterRebuildUtc`：新逻辑不再用它做跳过判断。
- `FilterRebuildInterval`：它唯一的用途就是那个被删掉的窗口比较。

两个都在 `SignalViewModel.cs`（不是 `FilterFlow.cs`）。删之前先确认没有别处引用：

```bash
grep -rn "_lastFilterRebuildUtc\|FilterRebuildInterval" src/ tests/
```

2026-12-01 实测的实际引用点（共 5 处，全删）：

| 位置 | 内容 |
|---|---|
| `SignalViewModel.cs:116` | `private static readonly TimeSpan FilterRebuildInterval = ...` |
| `SignalViewModel.cs:118` | `private DateTime _lastFilterRebuildUtc = DateTime.MinValue;` |
| `SignalViewModel.cs:125` | 注释里的 `<see cref="FilterRebuildInterval"/>`，改成文字描述 |
| `FilterFlow.cs:43` | 节流条件里的比较（整条条件一起删） |
| `FilterFlow.cs:50` | `_lastFilterRebuildUtc = now;` 赋值 |

`FilterFlow.cs:13-14` 的文件头注释提到这两个字段，一并更新。

`FilterRebuildCount` **保留**——既有测试 `FilteredSignalsRebuildCount` 靠它断言重建次数，新实现仍在「键序变化」分支里 `++`。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SignalViewModelTests"`
Expected: 全部 PASS。

2026-12-01 实测：41 条中 40 条直接通过，1 条 `ApplyFilter_SearchText_Changed_Triggers_Rebuild` 变红。
**该红是预期的语义变更**——它断言「首次 ApplyFilter 的 `FilterRebuildCount` 为 1」，
钉的是实现细节：新实现首帧走纯追加路径（`Add`，不发 Reset），计数为 0，但用户可见行为
（首帧后三行全部可见）不变。按 §6.4 ★★ 行裁决，改写为行为级断言（首帧 3 行 → 搜索后 1 行）。
台账记 `Ruling:`。

- [ ] **Step 5: 反向验证**

把 `Latest[i].UpdateFrom(entry)` 改回 `Latest[i] = entry`，跑 Step 2 的命令，确认
`Row_Object_Survives_Drain_When_Only_Value_Changes` 变红。改回来，确认绿。

2026-12-01 实测：改回后该测试红（40/41），恢复后 41/41 绿。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/ViewModels/SignalEntry.cs src/PeakCan.Host.App/ViewModels/SignalViewModel/FilterFlow.cs src/PeakCan.Host.App/ViewModels/SignalViewModel/FrameIngestFlow.cs src/PeakCan.Host.App/ViewModels/SignalViewModel.cs tests/PeakCan.Host.App.Tests/ViewModels/SignalViewModelTests.cs tests/PeakCan.Host.App.Tests/Views/DataGridRowStabilityTests.cs
git commit -m "fix(signal): keep row objects stable across drains

搜索过滤生效时，ApplyFilter 的节流判据 FilteredSignals.Count == Latest.Count
永远为假，每 33 ms 全量 Clear + 重加，DataGrid 的 SelectedItem 因此每 33 ms
被清空。2b 引入行选中后这直接让「选中一行」稳不住。

实测还发现：把全量重建改成 Replace 不够——DataGrid 在被选中的那一行对象被
替换时同样清空选中。真正可行的是行对象跨 drain 稳定：Upsert 原地改值并逐字段
发 PropertyChanged，ApplyFilter 键序未变时不发任何集合事件，纯追加时只 Add。"
```

---

### Task 2: 控制器暴露实例移除事件

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceViewControllerTests.cs`（追加）

**Interfaces:**
- Consumes: 无
- Produces: `public event Action<string>? ViewInstanceRemoved;` —— 实例从 `Visible`/`Hidden` 转入 `Removed` 后触发，参数为 `viewInstanceId`。Task 6 的 `Dispose` 挂这里。

- [ ] **Step 1: 写失败测试**

在 `WorkspaceViewControllerTests.cs` 追加：

```csharp
    /// <summary>
    /// 2b Task 2：实例真正被移除时控制器要发事件，发布者的 Dispose 才有挂载点。
    /// Hide 不触发——实例还在，可唤回。
    /// </summary>
    [Fact]
    public void ViewInstanceRemoved_Fires_On_Remove_But_Not_On_Hide()
    {
        // 复用本文件既有的 Harness（内嵌类，ctor 接受 viewTypeIds）。
        var h = new Harness("trace", "replay");
        var controller = h.CreateController();

        var removed = new List<string>();
        controller.ViewInstanceRemoved += id => removed.Add(id);

        h.ClosePolicy = ViewClosePolicy.Hide();
        controller.Materialize("trace");
        controller.TryClose("trace", _ => true);

        removed.Should().BeEmpty("Hide 只是折叠，实例还在");

        h.ClosePolicy = ViewClosePolicy.Remove();
        controller.Materialize("replay");
        controller.TryClose("replay", _ => true);

        removed.Should().ContainSingle().Which.Should().Be("replay");
    }
```

`Harness` 是本文件既有的内嵌类（`WorkspaceViewControllerTests.cs:13`），`CreateController()` 与 `ClosePolicy` 都是它的成员——照用，不要新建 helper。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceViewControllerTests.ViewInstanceRemoved_Fires_On_Remove_But_Not_On_Hide"`
Expected: 编译失败——`ViewInstanceRemoved` 不存在。

- [ ] **Step 3: 加事件并在两处 Removed 转换点触发**

在 `WorkspaceViewController` 字段区加：

```csharp
    /// <summary>
    /// 实例已从工作区移除（转入 <see cref="ViewInstanceState.Removed"/>）。
    /// <para>
    /// Hide 不触发——隐藏的实例还能唤回，它的订阅必须保留。
    /// 发布者/定位器据此 <c>Dispose</c>（子 spec §6.4 生命周期契约）。
    /// </para>
    /// </summary>
    public event Action<string>? ViewInstanceRemoved;
```

在 `TryClose` 的两个 Removed 写入点之后触发。第一处在 `catch` 分支：

```csharp
            if (!_host.IsAttached(viewInstanceId))
            {
                _states[viewInstanceId] = ViewInstanceState.Removed;
                _failures.Remove(viewInstanceId);
                ViewInstanceRemoved?.Invoke(viewInstanceId);
            }
```

第二处在正常路径末尾：

```csharp
        _states[viewInstanceId] = ViewInstanceState.Removed;
        _failures.Remove(viewInstanceId);
        ViewInstanceRemoved?.Invoke(viewInstanceId);
        return true;
```

`Materialize` 的 `Failed` 分支**不触发**——失败不是移除，实例仍在目录里可重试。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceViewControllerTests"`
Expected: 全部 PASS。

- [ ] **Step 5: 反向验证**

删掉正常路径那行 `ViewInstanceRemoved?.Invoke(...)`，跑 Step 2，确认红。改回来。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs tests/PeakCan.Host.App.Tests/Workspace/WorkspaceViewControllerTests.cs
git commit -m "feat(workspace): expose instance removal event on the controller

发布者的 Dispose 需要触发点。控制器此前只有 Removed 状态、没有事件，
「Remove 后证据进 unresolved」没有挂载点。Hide 不触发——实例还在。"
```

---

### Task 3: 会话标识与 `EvidenceRef`

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Context/EvidenceSourceIdProvider.cs`
- Create: `src/PeakCan.Host.App/Workspace/Context/EvidenceRef.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/Context/WorkspaceContextTests.cs`（新建，本任务只放 sourceId 部分）

**Interfaces:**
- Consumes: 无
- Produces:
  - `public sealed record EvidenceRef(string SourceId, ushort ChannelHandle, ulong TimestampMicroseconds, string ViewInstanceId, uint? FrameIdRaw = null, bool? FrameIsExtended = null, string? MessageName = null, string? SignalName = null)`
  - `public sealed class EvidenceSourceIdProvider { public string Current { get; } public void BeginSession(); public void EndSession(); }`

- [ ] **Step 1: 写失败测试**

新建 `tests/PeakCan.Host.App.Tests/Workspace/Context/WorkspaceContextTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.Workspace.Context;

namespace PeakCan.Host.App.Tests.Workspace.Context;

public class EvidenceSourceIdProviderTests
{
    /// <summary>
    /// 2b Task 3：sourceId 是「会话」标识，不是通道标识。
    /// 一个会话可跨多通道；用通道 ID 会让同一会话的不同通道被当成不同源，
    /// 多通道联动直接失效（子 spec §6.4 sourceId 小节）。
    /// </summary>
    [Fact]
    public void Source_Id_Is_Session_Scoped_Not_Channel_Scoped()
    {
        var provider = new EvidenceSourceIdProvider();
        provider.BeginSession();
        var first = provider.Current;

        // 同一会话内反复取，值不变——它不随通道或时间变化
        provider.Current.Should().Be(first);
        provider.Current.Should().Be(first);

        provider.EndSession();
        provider.BeginSession();
        provider.Current.Should().NotBe(first, "重连是新会话，旧证据因此进 unresolved");
    }

    [Fact]
    public void Current_Is_Empty_Before_Session_Begins()
    {
        new EvidenceSourceIdProvider().Current.Should().BeEmpty();
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EvidenceSourceIdProviderTests"`
Expected: 编译失败——类型不存在。

- [ ] **Step 3: 实现**

`EvidenceSourceIdProvider.cs`：

```csharp
namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 实时会话标识（子 spec §6.4「sourceId 与 viewInstanceId 的区别」）。
/// <para>
/// 一次连接 = 一个会话 = 一个 sourceId，跨该会话的全部通道。断连重连产生新
/// sourceId，旧证据因此进 unresolved（§7.1 的「源卸载」语义）。
/// </para>
/// <para>
/// <b>不得用 channelId 冒充。</b>一个会话可跨多通道，用通道 ID 会把同一会话的
/// 不同通道当成不同源，多通道联动直接失效。
/// </para>
/// </summary>
public sealed class EvidenceSourceIdProvider
{
    private string _current = "";

    /// <summary>当前会话标识；未开始会话时为空串。</summary>
    public string Current => _current;

    /// <summary>开始一次新会话，生成新的标识。</summary>
    public void BeginSession() => _current = Guid.NewGuid().ToString("N");

    /// <summary>结束当前会话。之后的证据引用因 sourceId 不再匹配而进 unresolved。</summary>
    public void EndSession() => _current = "";
}
```

`EvidenceRef.cs`：

```csharp
namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 证据引用值对象（总 spec §7.1）。不可变——证据一旦发布就不该被后续选中改写。
/// </summary>
/// <param name="SourceId">来源标识：实时会话 ID 或文件指纹。</param>
/// <param name="ChannelHandle">实际通道。</param>
/// <param name="TimestampMicroseconds">源时间轴上的位置。</param>
/// <param name="ViewInstanceId">发布者实例标识（哪个视图发的），与 SourceId 不同域。</param>
/// <param name="FrameIdRaw">Trace 侧帧标识；Signal 侧证据没有帧引用时为 null。</param>
/// <param name="FrameIsExtended">帧是标准还是扩展格式，配合 FrameIdRaw 定位。</param>
/// <param name="MessageName">Signal 侧证据的 DBC 消息名。</param>
/// <param name="SignalName">Signal 侧证据的信号名。</param>
public sealed record EvidenceRef(
    string SourceId,
    ushort ChannelHandle,
    ulong TimestampMicroseconds,
    string ViewInstanceId,
    uint? FrameIdRaw = null,
    bool? FrameIsExtended = null,
    string? MessageName = null,
    string? SignalName = null);
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EvidenceSourceIdProviderTests"`
Expected: PASS。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Context/ tests/PeakCan.Host.App.Tests/Workspace/Context/
git commit -m "feat(workspace): add session-scoped evidence source id and evidence ref"
```

---

### Task 4: Signal 侧选中键 + 帧身份补齐

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/SignalEntry.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/SignalViewModel/FrameIngestFlow.cs:81-180`
- Modify: `src/PeakCan.Host.App/ViewModels/SignalViewModel/SelectionFlow.cs`
- Modify: `src/PeakCan.Host.App/Views/SignalDataView.xaml` + `.xaml.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/SignalViewModelTests.cs`（追加）

**Interfaces:**
- Consumes: Task 1 的「不重建」契约
- Produces:
  - `SignalEntry.ChannelHandle` (`ushort`)、`TimestampMicroseconds` (`ulong`)、`FrameIdRaw` (`uint`)、`FrameIsExtended` (`bool`)
  - `SignalViewModel.SelectedSignalKey` (`(string Message, string Signal)?`)，带变化通知
  - `SignalViewModel.SelectSignalByKey(string message, string signal)` → `bool` —— 供 `EvidenceLocator` 反向写；false 表示行级失败，调用方必须上报
  - `SignalViewModel.ExistsInLatest(string message, string signal)` → `bool` —— 区分「被过滤」与「已不存在」
  - `SignalViewModel.Reset()` 清空 `SelectedSignalKey`（与 `Clear` 同档）

- [ ] **Step 1: 写失败测试**

追加到 `SignalViewModelTests.cs`：

```csharp
    /// <summary>
    /// 2b Task 4：选中态存键不存引用。Upsert 每 drain 把 Latest[i] 换成新对象，
    /// 持有 SignalEntry 引用会在下一 drain 指向孤儿对象。
    /// </summary>
    [Fact]
    public void Selected_Key_Survives_Drain()
    {
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"));
        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg); DrainPending_ForTest(vm);

        vm.SelectedSignalKey = ("M1", "Speed");

        for (var i = 0; i < 10; i++)
        {
            vm.ApplyFrame(MakeFrame(0x100, (byte)(i + 2)), msg);
            DrainPending_ForTest(vm);
        }

        vm.SelectedSignalKey.Should().Be(("M1", "Speed"),
            "选中是逻辑行，不随行对象替换而丢失");
        vm.Latest.Should().ContainSingle(e => e.Message == "M1" && e.Signal == "Speed");
    }

    /// <summary>
    /// 2b Task 4：Reset（换 DBC）必须清掉选中键（§6.4 证据清除语义：Reset 与 Clear 同档）。
    /// 不清的话，选中键指向上一份 DBC 才有的信号，发布者会一直报「已不存在」。
    /// </summary>
    [Fact]
    public void Reset_Clears_Selected_Signal_Key()
    {
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(MakeFrame(0x100, 0x01), msg); DrainPending_ForTest(vm);
        vm.SelectedSignalKey = ("M1", "Speed");

        vm.Reset();

        vm.SelectedSignalKey.Should().BeNull("换 DBC 后旧选中键指向的文档已经没了");
    }

    /// <summary>
    /// 2b Task 4：ApplyFrame 必须把帧身份写进 entry，否则 Signal→Trace 定位没有坐标。
    /// </summary>
    [Fact]
    public void ApplyFrame_Carries_Frame_Identity_Into_Entry()
    {
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"));
        var frame = new CanFrame(new CanId(0x100, FrameFormat.Standard),
                                 new byte[] { 0x2A }, FrameFlags.None,
                                 new ChannelId(0x51),
                                 Timestamp.FromMicroseconds(7_000_000UL));

        vm.ApplyFrame(frame, msg); DrainPending_ForTest(vm);

        var e = vm.Latest.Single();
        e.ChannelHandle.Should().Be(0x51);
        e.TimestampMicroseconds.Should().Be(7_000_000UL);
        e.FrameIdRaw.Should().Be(0x100);
        e.FrameIsExtended.Should().BeFalse();
    }
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SignalViewModelTests.Selected_Key_Survives_Drain|FullyQualifiedName~SignalViewModelTests.ApplyFrame_Carries_Frame_Identity_Into_Entry"`
Expected: 编译失败——`SelectedSignalKey`、`ChannelHandle` 等不存在。

- [ ] **Step 3: 补 `SignalEntry` 字段**

在 `SignalEntry.cs` 的 `ValueTableName` 之后加：

```csharp
    /// <summary>来源帧的通道句柄（2b 证据定位用）。</summary>
    public ushort ChannelHandle { get; init; }

    /// <summary>来源帧的时间戳（微秒，源时间轴；2b 证据定位用）。</summary>
    public ulong TimestampMicroseconds { get; init; }

    /// <summary>来源帧的原始 CAN ID 位（2b 证据定位用）。</summary>
    public uint FrameIdRaw { get; init; }

    /// <summary>来源帧是标准还是扩展格式（2b 证据定位用）。</summary>
    public bool FrameIsExtended { get; init; }
```

- [ ] **Step 4: `ApplyFrame` 写入帧身份**

`FrameIngestFlow.cs` 里**两处** `new SignalEntry { ... }`（multiplexor 一处 `:104`、普通信号一处 `:134`）都要补。把构造改为先取局部变量：

```csharp
        var channelHandle = frame.Channel.Handle;
        var timestampMicros = frame.Timestamp.TotalMicroseconds;
        var frameIdRaw = frame.Id.Raw;
        var frameIsExtended = frame.Id.Format == FrameFormat.Extended;
```

然后每处 `new SignalEntry { ... }` 里加：

```csharp
                ChannelHandle = channelHandle,
                TimestampMicroseconds = timestampMicros,
                FrameIdRaw = frameIdRaw,
                FrameIsExtended = frameIsExtended,
```

- [ ] **Step 5: 加 `SelectedSignalKey` 与 `SelectSignalByKey`**

`SelectionFlow.cs` 追加：

```csharp
    /// <summary>
    /// 当前选中的信号行，以 <c>(Message, Signal)</c> 键表示（2b）。
    /// <para>
    /// <b>必须是键，不能是 <see cref="SignalEntry"/> 引用。</b><see cref="FrameIngestFlow.Upsert"/>
    /// 每次 drain（33 ms）用 <c>Latest[i] = newEntry</c> 整个替换行对象，持有引用会在下一
    /// drain 后指向已脱离集合的孤儿——DataGrid 的 SelectedItem 会显示为空。
    /// </para>
    /// </summary>
    [ObservableProperty]
    private (string Message, string Signal)? _selectedSignalKey;

    /// <summary>
    /// 2b：<see cref="Reset"/>（换 DBC）必须同时清掉选中键。
    /// <para>
    /// 不清的话，选中键会指向上一份 DBC 里才有的信号——新 DBC 的表格里
    /// 找不到它，发布者会报「已不存在」，但用户看到的是「我明明清空了表格，
    /// 为什么还提示上一个信号的问题」。子 spec §6.4 证据清除语义表：
    /// `Reset` 与 `Clear` 同档。
    /// </para>
    /// </summary>
    private void ClearSelectionOnReset() => SelectedSignalKey = null;

    /// <summary>
    /// 按选中键查找当前行。找不到返回 null（行可能被搜索过滤移出，或被 Reset 清掉）。
    /// 视图用它把 <see cref="SelectedSignalKey"/> 同步回 <c>DataGrid.SelectedItem</c>。
    /// </summary>
    public SignalEntry? FindByKey((string Message, string Signal)? key)
    {
        if (key is not { } k) return null;
        foreach (var e in FilteredSignals)
            if (e.Message == k.Message && e.Signal == k.Signal) return e;
        return null;
    }

    /// <summary>
    /// 反向定位入口（2b）：按证据的 <c>(Message, Signal)</c> 选中该行。
    /// <para>
    /// 调用方（<see cref="Workspace.Context.EvidenceLocator"/>）负责抑制回环广播；
    /// 本方法只改状态，不知道广播的存在。
    /// </para>
    /// </summary>
    public bool SelectSignalByKey(string message, string signal)
    {
        foreach (var e in FilteredSignals)
        {
            if (e.Message != message || e.Signal != signal) continue;
            SelectedSignalKey = (message, signal);
            return true;
        }
        return false;
    }

    /// <summary>
    /// 该键对应的信号是否还在 <see cref="Latest"/> 里（但可能被搜索过滤掉）。
    /// 定位失败时用它区分「被过滤」与「已不存在」——两种给用户的文案不同。
    /// </summary>
    public bool ExistsInLatest(string message, string signal)
    {
        foreach (var e in Latest)
            if (e.Message == message && e.Signal == signal) return true;
        return false;
    }
```

`SelectSignalByKey` 返回 false 表示**行级失败**，调用方必须上报原因、不得静默丢弃返回值（子 spec §8）。

**`Reset()` 里要调 `ClearSelectionOnReset()`。** 在 `SelectionFlow.cs` 的 `Reset()` 方法末尾（`NotifyEmptyStateChanged()` 之后）加一行：

```csharp
        // 2b：换 DBC 后旧的选中键指向上一份文档才有的信号，必须一并清掉。
        ClearSelectionOnReset();
```

- [ ] **Step 6: 视图把 DataGrid 选中同步到 VM**

`SignalDataView.xaml` 的 `DataGrid` 加 `SelectionChanged="OnSignalSelectionChanged"`。

`SignalDataView.xaml.cs` 追加：

```csharp
    /// <summary>
    /// 2b：把 DataGrid 的行选中同步到 VM 的选中键。
    /// 只写键不写引用——行对象每 drain 被替换，引用会悬空。
    /// </summary>
    private void OnSignalSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not SignalViewModel vm) return;
        vm.SelectedSignalKey = (sender as DataGrid)?.SelectedItem is SignalEntry entry
            ? (entry.Message, entry.Signal)
            : null;
    }
```

- [ ] **Step 7: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SignalViewModelTests|FullyQualifiedName~SignalDataViewLayoutTests"`
Expected: 全部 PASS。

- [ ] **Step 8: 反向验证**

把 `SelectedSignalKey` 的类型临时改成 `SignalEntry?` 并让 `Selected_Key_Survives_Drain` 断言引用——确认红（这正是 spec 禁止的写法）。改回来。

- [ ] **Step 9: Commit**

```bash
git add src/PeakCan.Host.App/ViewModels/SignalEntry.cs src/PeakCan.Host.App/ViewModels/SignalViewModel/ src/PeakCan.Host.App/Views/SignalDataView.xaml src/PeakCan.Host.App/Views/SignalDataView.xaml.cs tests/PeakCan.Host.App.Tests/ViewModels/SignalViewModelTests.cs
git commit -m "feat(signal): track row selection by key and carry frame identity

选中态存 (Message, Signal) 键而非 SignalEntry 引用——Upsert 每 33 ms
把 Latest[i] 换成新对象，引用在下一 drain 即悬空。

ApplyFrame 把通道、时间戳、帧 ID 写进 entry，Signal→Trace 定位才有坐标。"
```

---

### Task 5: Trace 侧选中进 VM

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewModel/FilterStateFlow.cs`
- Modify: `src/PeakCan.Host.App/Views/TraceView.xaml` + `.xaml.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/TraceViewModelTests.cs`（追加）

**Interfaces:**
- Consumes: 无
- Produces: `TraceViewModel.SelectedEntry` (`TraceEntry?`)，带变化通知。**这一侧可以是引用**——`Entries` 是 FIFO，行对象入列后不变；淘汰由 `TraceEntry.IsEvicted` 判定。

- [ ] **Step 1: 写失败测试**

追加到 `TraceViewModelTests.cs`：

```csharp
    /// <summary>
    /// 2b Task 5：Trace 选中进 VM。此前 TraceView.xaml.cs 直接读写
    /// TraceGrid.SelectedItem，VM 完全不知道选了什么，共享上下文无从订阅。
    /// </summary>
    [Fact]
    public void SelectedEntry_Is_Observable_On_The_Vm()
    {
        var vm = new TraceViewModel();
        var entry = new TraceEntry
        {
            Timestamp = Timestamp.FromMicroseconds(1_000_000UL),
            Channel = new ChannelId(0x51),
            Id = new CanId(0x100, FrameFormat.Standard),
            Dlc = 1,
            DataHex = "01",
            Data = new byte[] { 0x01 },
        };

        var changes = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TraceViewModel.SelectedEntry)) changes++;
        };

        vm.SelectedEntry = entry;
        vm.SelectedEntry.Should().BeSameAs(entry);
        changes.Should().Be(1);

        vm.SelectedEntry = null;
        vm.SelectedEntry.Should().BeNull();
        changes.Should().Be(2);
    }
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceViewModelTests.SelectedEntry_Is_Observable_On_The_Vm"`
Expected: 编译失败——`SelectedEntry` 不存在。

- [ ] **Step 3: 加属性**

`FilterStateFlow.cs` 追加：

```csharp
    /// <summary>
    /// 当前选中的 Trace 行（2b）。共享上下文的发布者订阅它。
    /// <para>
    /// 与 Signal 侧不同，这里可以是引用：<see cref="Entries"/> 是 FIFO 集合，
    /// 行对象入列后不再改变；被淘汰时由 <see cref="TraceEntry.IsEvicted"/> 判定，
    /// 不需要靠引用失效来发现问题。
    /// </para>
    /// </summary>
    [ObservableProperty]
    private TraceEntry? _selectedEntry;
```

- [ ] **Step 4: 视图同步选中**

`TraceView.xaml` 的 `TraceGrid` 加 `SelectionChanged="OnTraceSelectionChanged"`。

`TraceView.xaml.cs` 追加：

```csharp
    /// <summary>
    /// 2b：把 DataGrid 的行选中同步到 VM。右键菜单的 OnGridPreviewMouseRightButtonDown
    /// 也写 SelectedItem，会一并走这里——那正是我们要的（右键选中的行也是当前证据）。
    /// </summary>
    private void OnTraceSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is TraceViewModel vm)
            vm.SelectedEntry = TraceGrid.SelectedItem as TraceEntry;
    }
```

- [ ] **Step 5: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceViewModelTests"`
Expected: 全部 PASS。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/ViewModels/TraceViewModel/FilterStateFlow.cs src/PeakCan.Host.App/Views/TraceView.xaml src/PeakCan.Host.App/Views/TraceView.xaml.cs tests/PeakCan.Host.App.Tests/ViewModels/TraceViewModelTests.cs
git commit -m "feat(trace): expose row selection on the view model"
```

---

### Task 6: WorkspaceContext 与双向定位

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Context/WorkspaceContext.cs`
- Create: `src/PeakCan.Host.App/Workspace/Context/TraceSelectionPublisher.cs`
- Create: `src/PeakCan.Host.App/Workspace/Context/SignalSelectionPublisher.cs`
- Create: `src/PeakCan.Host.App/Workspace/Context/EvidenceLocator.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/Context/EvidenceLocatorTests.cs`（新建）
- Test: `tests/PeakCan.Host.App.Tests/Workspace/Context/SelectionPublisherTests.cs`（新建）

**Interfaces:**
- Consumes: Task 3 的 `EvidenceRef` / `EvidenceSourceIdProvider`；Task 4 的 `SelectedSignalKey` / `SelectSignalByKey`；Task 5 的 `SelectedEntry`
- Produces:
  - `WorkspaceContext.SelectedEvidence` (`EvidenceRef?`)、`event Action<EvidenceRef?>? SelectedEvidenceChanged`、`IReadOnlySet<string> Unresolved`
  - `TraceSelectionPublisher(WorkspaceContext, TraceViewModel, EvidenceSourceIdProvider, string viewInstanceId) : IDisposable`
  - `SignalSelectionPublisher(WorkspaceContext, SignalViewModel, EvidenceSourceIdProvider, string viewInstanceId) : IDisposable`
  - `EvidenceLocator(WorkspaceContext, TraceViewModel, SignalViewModel) : IDisposable`

- [ ] **Step 1: 写失败测试**

新建 `EvidenceLocatorTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.Tests.Workspace.Context;

public class EvidenceLocatorTests
{
    // 最小 DBC 文档：MessagesById 的键是合并了 IDE 位的 32 位 ID。
    private static DbcDocument Doc(params Message[] messages)
        => new("test", Array.Empty<Node>(), messages,
               messages.ToDictionary(m => m.Id),
               new Dictionary<string, ValueTable>());

    private static Signal Sig(string name)
        => new(name, StartBit: 0, Length: 8, Order: ByteOrder.LittleEndian,
               ValueType: PeakCan.HIL.Core.Dbc.ValueType.Unsigned, Factor: 1.0, Offset: 0.0,
               Min: 0, Max: 0, Unit: "", Receivers: Array.Empty<string>(),
               IsMultiplexor: false, IsMultiplexed: false, MultiplexValue: null);

    private static Message Msg(uint id, string name, params Signal[] signals)
        => new(id, name, Dlc: 8, Sender: "ECU1", Signals: signals,
               IsMultiplexed: false, MultiplexorSignalIndex: null);

    private static CanFrame Frame(uint id, byte value)
        => new(new CanId(id, FrameFormat.Standard), new[] { value }, FrameFlags.None,
               new ChannelId(0x51), Timestamp.FromMicroseconds(1_000_000UL));

    private static TraceEntry Entry(uint id, ushort channel, ulong micros)
        => new()
        {
            Timestamp = Timestamp.FromMicroseconds(micros),
            Channel = new ChannelId(channel),
            Id = new CanId(id, FrameFormat.Standard),
            Dlc = 1,
            DataHex = "01",
            Data = new byte[] { 0x01 },
        };

    /// <summary>测试装置：context + 两个 VM + 会话 + 两个发布者 + 定位器。</summary>
    private sealed record Rig(
        WorkspaceContext Context,
        TraceViewModel Trace,
        SignalViewModel Signal,
        EvidenceSourceIdProvider SourceId,
        TraceSelectionPublisher TracePublisher,
        SignalSelectionPublisher SignalPublisher,
        EvidenceLocator Locator) : IDisposable
    {
        public void Dispose()
        {
            Locator.Dispose();
            TracePublisher.Dispose();
            SignalPublisher.Dispose();
        }
    }

    private static Rig NewRig(DbcDocument? dbc = null)
    {
        var context = new WorkspaceContext();
        var sourceId = new EvidenceSourceIdProvider();
        sourceId.BeginSession();

        TraceViewModel trace;
        if (dbc is null)
        {
            trace = new TraceViewModel();
        }
        else
        {
            var service = new PeakCan.Host.App.Services.DbcService();
            service.SetCurrentForTests(dbc);
            trace = new TraceViewModel(service);
        }

        var signal = new SignalViewModel();
        return new Rig(
            context, trace, signal, sourceId,
            new TraceSelectionPublisher(context, trace, sourceId, "trace"),
            new SignalSelectionPublisher(context, signal, sourceId, "signal.data"),
            new EvidenceLocator(context, trace, signal));
    }

    /// <summary>
    /// 2b §9.1#7：Trace 选中帧 → context 广播 → Signal 定位到对应行。
    /// 定位按 (MessageName, SignalName) 键，不按对象引用。
    /// </summary>
    [Fact]
    public void Trace_Selection_Locates_Signal_Row()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"))));

        rig.Signal.ApplyFrame(Frame(0x100, 1), Msg(0x100, "M1", Sig("Speed"), Sig("Rpm")));
        rig.Signal.DrainPendingForTest();   // internal，测试项目有 InternalsVisibleTo

        // 走真实发布链路：Trace 选中 → TraceSelectionPublisher → context → locator
        rig.Trace.SelectedEntry = Entry(0x100, 0x51, 1_000_000UL);

        rig.Signal.SelectedSignalKey.Should().Be(("M1", "Speed"),
            "定位器应查 DBC 把 CanId 补成消息名再选行");
    }

    /// <summary>
    /// 2b §9.1#9：反向定位写对方 VM 时不得再次广播，否则 A→B→A 无限循环。
    /// 这条必须走真实发布链路——没有发布者的装置会让它假绿。
    /// </summary>
    [Fact]
    public void Reverse_Locate_Does_Not_Rebroadcast()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        // Trace 里放一帧，让 Signal→Trace 的反向定位有落点
        rig.Trace.AppendBatchCore(new[]
        {
            new CanFrame(new CanId(0x100, FrameFormat.Standard), new byte[] { 0x01 },
                         FrameFlags.None, new ChannelId(0x51),
                         Timestamp.FromMicroseconds(1_000_000UL)),
        });

        rig.Signal.ApplyFrame(Frame(0x100, 1), Msg(0x100, "M1", Sig("Speed")));
        rig.Signal.DrainPendingForTest();

        var broadcasts = 0;
        rig.Context.SelectedEvidenceChanged += _ => broadcasts++;

        // Signal 选中 → SignalSelectionPublisher → context → locator → Trace.SelectedEntry
        // → TraceSelectionPublisher 若未被抑制就会再发一次，形成回环。
        rig.Signal.SelectedSignalKey = ("M1", "Speed");

        broadcasts.Should().Be(1,
            "Signal 侧选中只该广播一次；定位器写入 Trace 时不得触发第二轮");
    }
}
```

`TraceViewModel.AppendBatchCore` 是 `internal`（`ReceptionFlow.cs`），测试项目有 `InternalsVisibleTo` 可直接调。它比 `AppendBatchAsync` 更适合测试——后者在无 `Application` 时直接返回，什么都不做。

`SelectionPublisherTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Context;

namespace PeakCan.Host.App.Tests.Workspace.Context;

public class SelectionPublisherTests
{
    /// <summary>
    /// 2b Task 6：Dispose 后不再广播。订阅必须挂在实例生命周期上，
    /// 不能挂 Loaded/Unloaded——浮动/停回会触发多次，一次选中广播多次。
    /// </summary>
    [Fact]
    public void Publisher_Stops_Broadcasting_After_Dispose()
    {
        var ctx = new WorkspaceContext();
        var vm = new TraceViewModel();
        var sourceId = new EvidenceSourceIdProvider();
        sourceId.BeginSession();

        var broadcasts = 0;
        ctx.SelectedEvidenceChanged += _ => broadcasts++;

        var publisher = new TraceSelectionPublisher(ctx, vm, sourceId, "trace");
        vm.SelectedEntry = Entry(0x100);
        var afterFirst = broadcasts;
        afterFirst.Should().Be(1);

        publisher.Dispose();
        vm.SelectedEntry = Entry(0x101);
        broadcasts.Should().Be(afterFirst, "Dispose 之后不得再广播");
    }
}
```

`EvidenceLocatorTests` 的 helper（`Doc` / `Sig` / `Msg` / `Frame` / `Entry` / `Rig` / `NewRig`）全部写在上面的代码块里，直接用，不要另建。

`SelectionPublisherTests` 需要 `Entry(uint id)` 这个轻量重载，加到它自己的文件里：

```csharp
    private static TraceEntry Entry(uint id)
        => new()
        {
            Timestamp = Timestamp.FromMicroseconds(1_000_000UL),
            Channel = new ChannelId(0x51),
            Id = new CanId(id, FrameFormat.Standard),
            Dlc = 1,
            DataHex = "01",
            Data = new byte[] { 0x01 },
        };
```

`SelectionPublisherTests` 的 using 块要含 `PeakCan.HIL.Core`（`CanId` / `ChannelId` / `Timestamp` / `FrameFormat`）。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EvidenceLocatorTests|FullyQualifiedName~SelectionPublisherTests"`
Expected: 编译失败——类型不存在。

- [ ] **Step 3: 实现 `WorkspaceContext`**

```csharp
namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 共享上下文（总 spec §4.3）。只广播「谁选中了什么」，不拥有数据来源。
/// <para>
/// 刻意保持极小：本批（2b）只需要选中证据的单条广播与 unresolved 集合。
/// 时间光标、可视范围、联动组的完整订阅表属后续批次，不在 2b 范围。
/// </para>
/// </summary>
public sealed class WorkspaceContext
{
    private readonly HashSet<string> _unresolved = new(StringComparer.Ordinal);
    private int _broadcastSuppressed;

    /// <summary>当前选中证据；null 表示无选中。</summary>
    public EvidenceRef? SelectedEvidence { get; private set; }

    /// <summary>选中证据变化。参数为新的证据引用；清空选中时为 null。</summary>
    public event Action<EvidenceRef?>? SelectedEvidenceChanged;

    /// <summary>unresolved 集合变化（源卸载/恢复）。与选中广播分开，互不冒充。</summary>
    public event Action<string>? UnresolvedChanged;

    /// <summary>已进入 unresolved 的 sourceId 集合（源卸载/删除）。</summary>
    public IReadOnlyCollection<string> Unresolved => _unresolved;

    /// <summary>
    /// 最近一次定位失败的原因；null 表示上次定位成功或还没定位过。
    /// <para>
    /// <b>与 <see cref="Unresolved"/> 是两个层级。</b><see cref="Unresolved"/> 是源级
    /// （会话断开、文件删除，影响该源全部证据）；本属性是帧级/行级（DBC 未加载、
    /// ID 不在 DBC、行被过滤掉），只影响这一次定位。把帧级失败写进 unresolved
    /// 会让同源其它合法证据一起失效（子 spec §6.4「定位失败的两个层级」）。
    /// </para>
    /// </summary>
    public string? LastLocateFailure { get; private set; }

    /// <summary>定位失败原因变化。参数为新的原因；定位成功时传 null。</summary>
    public event Action<string?>? LocateFailureChanged;

    /// <summary>发布 Trace 侧选中。发布者调用。</summary>
    public void PublishTraceEvidence(EvidenceRef evidence) => Publish(evidence);

    /// <summary>发布 Signal 侧选中。发布者调用。</summary>
    public void PublishSignalEvidence(EvidenceRef evidence) => Publish(evidence);

    /// <summary>
    /// 广播「无选中」。视图侧清空选中（`Clear`、右键空白区）时必须调用，
    /// 不能靠发布者静默跳过——那会让 context 留着旧证据，两边脱节。
    /// <para>
    /// <b>不受 <see cref="SuppressBroadcast"/> 抑制。</b>抑制是为了打断
    /// 「定位器写选中 → 发布者再发 → 定位器再写」的循环；而「无选中」这条
    /// 不可能成环——定位器收到 null 直接 return（见 <c>OnSelectedEvidenceChanged</c>
    /// 的首行）。把它也抑制掉，等于在定位过程中让清空信号丢失，留下
    /// 「对方还亮着」的残留状态。
    /// </para>
    /// </summary>
    public void ClearSelectedEvidence()
    {
        SelectedEvidence = null;
        // 选中都没了，上一次定位失败的文案也不该继续挂着——它描述的是
        // 「为什么这条选中没定位成功」，选中没了就失去所指。
        ClearLocateFailure();
        SelectedEvidenceChanged?.Invoke(null);
    }

    /// <summary>上报一次帧级/行级定位失败。不写 unresolved。</summary>
    public void ReportLocateFailure(string reason)
    {
        LastLocateFailure = reason;
        LocateFailureChanged?.Invoke(reason);
    }

    /// <summary>定位成功，清掉上次的失败原因。</summary>
    public void ClearLocateFailure()
    {
        if (LastLocateFailure is null) return;
        LastLocateFailure = null;
        LocateFailureChanged?.Invoke(null);
    }

    /// <summary>
    /// 在抑制广播的范围内执行 <paramref name="action"/>。
    /// <para>
    /// 反向定位（<see cref="EvidenceLocator"/>）写对方 VM 的选中时用它：写入会触发
    /// 对方的发布者回调 <see cref="Publish"/>，不抑制就是 A→B→A 无限循环。
    /// 用计数器而非 bool——嵌套调用不会提前解除抑制。
    /// </para>
    /// </summary>
    public void SuppressBroadcast(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        _broadcastSuppressed++;
        try { action(); }
        finally { _broadcastSuppressed--; }
    }

    /// <summary>把某个 sourceId 标记为 unresolved（源卸载/文件删除）。</summary>
    public void MarkUnresolved(string sourceId)
    {
        if (string.IsNullOrEmpty(sourceId)) return;
        if (_unresolved.Add(sourceId)) UnresolvedChanged?.Invoke(sourceId);
    }

    /// <summary>源重新可用时清除 unresolved 标记。</summary>
    public void MarkResolved(string sourceId)
    {
        if (_unresolved.Remove(sourceId)) UnresolvedChanged?.Invoke(sourceId);
    }

    /// <summary>证据引用的源当前是否不可用。</summary>
    public bool IsUnresolved(EvidenceRef evidence) => _unresolved.Contains(evidence.SourceId);

    private void Publish(EvidenceRef evidence)
    {
        // 抑制期间整条广播「当作没发生」——连状态都不写。
        // 若只吞事件仍写 SelectedEvidence，定位器写对方 VM 触发的那次
        // 回环广播会把 context 的证据方向覆盖成对方侧，与「这次写入不算数」
        // 的语义相反（子 spec §9.1#9）。
        if (_broadcastSuppressed > 0) return;

        // 注意这里**不检查** IsUnresolved：源失效后用户仍可选中它的帧，
        // 那条选中就是「当前证据」，只是定位器不会拿它去定位。
        // 源失效 ≠ 证据不可产生，只等于「不要再跟着它跳」（§6.4 裁决）。
        SelectedEvidence = evidence;
        SelectedEvidenceChanged?.Invoke(evidence);
    }
}
```

**为什么抑制放在 context 而不是发布者：** 放在发布者里意味着每个发布者都要记得检查一个外部标志，漏一个就回环。放在 `Publish` 的出口是唯一必经之路，无法漏掉。

- [ ] **Step 4: 实现两个发布者**

`TraceSelectionPublisher.cs`：

```csharp
using System.ComponentModel;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 把 <see cref="TraceViewModel.SelectedEntry"/> 转成证据引用发给上下文（2b）。
/// <para>
/// <b>订阅挂在实例生命周期上，不挂 Loaded/Unloaded。</b>AvalonDock 浮动/停回会
/// 触发多次 Unloaded→Loaded，挂那里会让一次选中广播多次（子 spec §6.4 生命周期契约）。
/// </para>
/// </summary>
public sealed class TraceSelectionPublisher : IDisposable
{
    private readonly WorkspaceContext _context;
    private readonly TraceViewModel _vm;
    private readonly EvidenceSourceIdProvider _sourceId;
    private readonly string _viewInstanceId;
    private bool _disposed;

    public TraceSelectionPublisher(
        WorkspaceContext context, TraceViewModel vm,
        EvidenceSourceIdProvider sourceId, string viewInstanceId)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        _sourceId = sourceId ?? throw new ArgumentNullException(nameof(sourceId));
        _viewInstanceId = viewInstanceId;
        _vm.PropertyChanged += OnVmPropertyChanged;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed || e.PropertyName != nameof(TraceViewModel.SelectedEntry)) return;

        // null 也必须广播。Clear()、右键空白区（TraceView.xaml.cs:88）都会把
        // SelectedEntry 置 null；若在这里静默 return，context 会留着上一条证据，
        // Signal 侧仍显示已定位，而 Trace 侧其实已经没有选中——两边脱节。
        if (_vm.SelectedEntry is not { } entry)
        {
            _context.ClearSelectedEvidence();
            return;
        }

        // Trace 侧证据只有帧坐标，没有信号名——Signal 侧定位时由定位器查 DBC 补全。
        _context.PublishTraceEvidence(new EvidenceRef(
            _sourceId.Current,
            entry.Channel.Handle,
            entry.Timestamp.TotalMicroseconds,
            _viewInstanceId,
            FrameIdRaw: entry.Id.Raw,
            FrameIsExtended: entry.Id.Format == PeakCan.HIL.Core.FrameFormat.Extended));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _vm.PropertyChanged -= OnVmPropertyChanged;
    }
}
```

`SignalSelectionPublisher.cs`：

```csharp
using System.ComponentModel;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 把 <see cref="SignalViewModel.SelectedSignalKey"/> 转成证据引用发给上下文（2b）。
/// 选中是键不是引用（子 spec §6.4 ★ 行），证据坐标从当前行取。
/// </summary>
public sealed class SignalSelectionPublisher : IDisposable
{
    private readonly WorkspaceContext _context;
    private readonly SignalViewModel _vm;
    private readonly EvidenceSourceIdProvider _sourceId;
    private readonly string _viewInstanceId;
    private bool _disposed;

    public SignalSelectionPublisher(
        WorkspaceContext context, SignalViewModel vm,
        EvidenceSourceIdProvider sourceId, string viewInstanceId)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        _sourceId = sourceId ?? throw new ArgumentNullException(nameof(sourceId));
        _viewInstanceId = viewInstanceId;
        _vm.PropertyChanged += OnVmPropertyChanged;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed || e.PropertyName != nameof(SignalViewModel.SelectedSignalKey)) return;

        // null 也必须广播，理由同 TraceSelectionPublisher：Reset（换 DBC）会清空
        // 选中，静默跳过会让 context 留着旧证据。
        if (_vm.SelectedSignalKey is not { } key)
        {
            _context.ClearSelectedEvidence();
            return;
        }

        // 键在 Latest 里但不在 FilteredSignals 里（被搜索过滤掉）：这是行级失败，
        // 上报原因但不动 unresolved。键连 Latest 里都没有（Reset 刚清过）：同样是
        // 行级失败，文案不同。
        if (_vm.FindByKey(key) is not { } row)
        {
            _context.ReportLocateFailure(
                _vm.ExistsInLatest(key.Message, key.Signal)
                    ? $"信号 {key.Message}.{key.Signal} 被搜索过滤掉，不在当前表格中"
                    : $"信号 {key.Message}.{key.Signal} 已不存在（DBC 可能已更换）");
            return;
        }

        _context.ClearLocateFailure();
        _context.PublishSignalEvidence(new EvidenceRef(
            _sourceId.Current,
            row.ChannelHandle,
            row.TimestampMicroseconds,
            _viewInstanceId,
            FrameIdRaw: row.FrameIdRaw,
            FrameIsExtended: row.FrameIsExtended,
            MessageName: key.Message,
            SignalName: key.Signal));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _vm.PropertyChanged -= OnVmPropertyChanged;
    }
}
```

- [ ] **Step 5: 实现 `EvidenceLocator`**

```csharp
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 反向定位（2b）：上下文里的证据 → 对方 VM 的选中。
/// <para>
/// <b>回环抑制</b>：写对方 VM 的选中会触发对方的发布者，若不抑制就是 A→B→A
/// 无限循环。抑制点在 <see cref="WorkspaceContext.SuppressBroadcast"/>——它是
/// 所有广播的唯一出口，放在这里无法被漏掉；放在发布者里则每个都要记得检查。
/// </para>
/// </summary>
public sealed class EvidenceLocator : IDisposable
{
    private readonly WorkspaceContext _context;
    private readonly TraceViewModel _trace;
    private readonly SignalViewModel _signal;
    private bool _disposed;

    public EvidenceLocator(
        WorkspaceContext context, TraceViewModel trace, SignalViewModel signal)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _trace = trace ?? throw new ArgumentNullException(nameof(trace));
        _signal = signal ?? throw new ArgumentNullException(nameof(signal));
        _context.SelectedEvidenceChanged += OnSelectedEvidenceChanged;
    }

    private void OnSelectedEvidenceChanged(EvidenceRef? evidence)
    {
        if (_disposed) return;

        // null = 源视图清空了选中（Clear / 右键空白区 / Reset）。
        // 必须把对方的选中一起清掉，否则界面上还亮着上一行，用户以为还在定位。
        if (evidence is null)
        {
            _context.SuppressBroadcast(() =>
            {
                _trace.SelectedEntry = null;
                _signal.SelectedSignalKey = null;
            });
            _context.ClearLocateFailure();
            return;
        }

        if (_context.IsUnresolved(evidence)) return;

        // 方向按 SignalName 有无判定。LocateSignal 补全后不会再写回带信号名的证据，
        // 所以不存在「补全证据再被当成 Signal→Trace」的循环。
        if (evidence.SignalName is not null)
        {
            LocateTrace(evidence);
            return;
        }

        LocateSignal(evidence);
    }

    private void LocateSignal(EvidenceRef evidence)
    {
        // Trace 侧只给了帧坐标，要靠 DBC 把 CanId 映射成消息名。
        // 失败是**帧级**，不是源级——不能写 unresolved（那会让同源的其它帧一起失效）。
        if (!_trace.TryResolveMessage(evidence.FrameIdRaw ?? 0, evidence.FrameIsExtended ?? false,
                                      out var message, out var dbcFailure))
        {
            // TryResolveMessage 契约：返回 false 时 failureReason 必非 null。
            // 用 ?? 兜底而不是 !，避免契约被破坏时抛 NullReferenceException 掩盖真因。
            _context.ReportLocateFailure(dbcFailure ?? "无法把帧映射到 DBC 消息");
            return;
        }

        // 消息里的第一个信号作为落点（本批只做单信号定位，多信号选择属后续）。
        if (message.Signals.Count == 0)
        {
            _context.ReportLocateFailure($"报文 {message.Name} 没有信号，无法定位");
            return;
        }
        var signalName = message.Signals[0].Name;

        // 抑制放在 context 的 Publish 出口：写 VM 选中会触发 SignalSelectionPublisher
        // → context.Publish，不抑制就是 A→B→A。
        bool found = false;
        _context.SuppressBroadcast(() => found = _signal.SelectSignalByKey(message.Name, signalName));

        if (!found)
        {
            // 行级失败。两种情形文案必须不同——「被过滤」用户去清搜索词就好，
            // 「还没解码」用户要等帧或检查连接（子 spec §6.4 三档表）。
            _context.ReportLocateFailure(
                _signal.ExistsInLatest(message.Name, signalName)
                    ? $"信号 {message.Name}.{signalName} 被搜索过滤掉，不在当前表格中"
                    : $"信号 {message.Name}.{signalName} 尚未出现在表格中（可能还没收到对应帧）");
            return;
        }

        _context.ClearLocateFailure();
    }

    private void LocateTrace(EvidenceRef evidence)
    {
        foreach (var entry in _trace.Entries)
        {
            if (entry.IsEvicted) continue;
            if (entry.Id.Raw != (evidence.FrameIdRaw ?? 0)) continue;
            if (entry.Channel.Handle != evidence.ChannelHandle) continue;
            if (entry.Timestamp.TotalMicroseconds != evidence.TimestampMicroseconds) continue;

            // 同值不写：SelectedEntry 已经是它时，赋值不会发 PropertyChanged，
            // 但更关键的是不要制造「定位器写回 = 新选中」的假象。
            // 短路前也要清失败原因——这次定位其实是成功的，上次的失败文案不该留着。
            if (ReferenceEquals(_trace.SelectedEntry, entry))
            {
                _context.ClearLocateFailure();
                return;
            }

            _context.SuppressBroadcast(() => _trace.SelectedEntry = entry);
            _context.ClearLocateFailure();
            return;
        }

        // 找不到：帧级失败，不写 unresolved，不滚到近似帧（§8）。
        // 「已被淘汰」和「尚未收到」要分开说——前者等不回来，后者等等就有。
        // 判据：Entries 里同 ID + 同通道的行还在，且它们的时间戳都比目标新，
        // 说明目标帧曾经存在过、被 FIFO 挤掉了；否则是还没到。
        var evicted = _trace.Entries.Any(e =>
            !e.IsEvicted
            && e.Id.Raw == (evidence.FrameIdRaw ?? 0)
            && e.Channel.Handle == evidence.ChannelHandle
            && e.Timestamp.TotalMicroseconds > evidence.TimestampMicroseconds);

        _context.ReportLocateFailure(evicted
            ? "原帧已被 MaxRows 淘汰，不在 Trace 窗口中"
            : "原帧尚未出现在 Trace 窗口中（可能还没收到）");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _context.SelectedEvidenceChanged -= OnSelectedEvidenceChanged;
    }
}
```

**方向判定只按 `SignalName` 有无，不按 `MessageName`。** 早期写法用「两个都为空 → Trace 侧」会把「Signal 侧发了消息名但没信号名」的边界漏掉；而按 `SignalName` 判方向，`LocateSignal` 补全后的证据天然落入 `LocateTrace` 分支，靠 `ReferenceEquals` 同值短路终止，不会回环。

- [ ] **Step 6: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EvidenceLocatorTests|FullyQualifiedName~SelectionPublisherTests"`
Expected: 全部 PASS。

- [ ] **Step 7: 反向验证**

把 `EvidenceLocator.LocateSignal` 里的 `_context.SuppressBroadcast(...)` 换成直接调用 `_signal.SelectSignalByKey(...)`，跑 `Reverse_Locate_Does_Not_Rebroadcast`，确认红（broadcast 计数变成 2）。改回来，确认绿。

- [ ] **Step 8: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Context/ tests/PeakCan.Host.App.Tests/Workspace/Context/
git commit -m "feat(workspace): add shared context and bidirectional evidence locator

发布者订阅 VM 选中并发证据引用；定位器反向写对方 VM，带回环抑制。
VM 不引用 WorkspaceContext——适配器在组合根接线。"
```

---

### Task 7: DBC 查表与三条错误态

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewModel/DbcBindingFlow.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/TraceViewModelTests.cs`（追加）

**Interfaces:**
- Consumes: Task 6 的 `EvidenceLocator`
- Produces: `TraceViewModel.TryResolveMessage(uint frameIdRaw, bool isExtended, out Message message, out string? failureReason)` —— `failureReason` 区分「DBC 未加载」与「ID 不在 DBC 中」两种帧级失败

- [ ] **Step 1: 写失败测试**

```csharp
    // 本任务的三个测试共用一个最小 DBC 文档构造器。
    // DbcDocument 的 MessagesById 键必须是「合并了 IDE 位的 32 位 ID」，
    // 与 Message.Id 同域——这正是被测逻辑要处理的那个约定。
    private static DbcDocument Doc(params Message[] messages)
        => new(
            Version: "test",
            Nodes: Array.Empty<Node>(),
            Messages: messages,
            MessagesById: messages.ToDictionary(m => m.Id),
            ValueTables: new Dictionary<string, ValueTable>());

    private static Message Message(uint id, string name, params Signal[] signals)
        => new(id, name, Dlc: 8, Sender: "ECU1", Signals: signals,
               IsMultiplexed: false, MultiplexorSignalIndex: null);

    private static Signal Sig(string name)
        => new(name, StartBit: 0, Length: 8, Order: ByteOrder.LittleEndian,
               ValueType: PeakCan.HIL.Core.Dbc.ValueType.Unsigned, Factor: 1.0, Offset: 0.0,
               Min: 0, Max: 0, Unit: "", Receivers: Array.Empty<string>(),
               IsMultiplexor: false, IsMultiplexed: false, MultiplexValue: null);

    /// <summary>
    /// 2b Task 7：Trace→Signal 定位要靠 DBC 把 CanId 映射到消息。
    /// </summary>
    [Fact]
    public void TryResolveMessage_Maps_Frame_Id_Through_Dbc()
    {
        var dbc = new DbcService();
        dbc.SetCurrentForTests(Doc(Message(0x100, "M1", Sig("Speed"))));   // internal 测试入口

        var vm = new TraceViewModel(dbc);

        vm.TryResolveMessage(0x100, isExtended: false, out var msg, out var reason).Should().BeTrue();
        msg.Name.Should().Be("M1");
        reason.Should().BeNull("成功时没有失败原因");
    }

    [Fact]
    public void TryResolveMessage_Returns_False_When_Dbc_Missing()
    {
        var vm = new TraceViewModel(dbc: null);
        vm.TryResolveMessage(0x100, isExtended: false, out _, out var reason).Should().BeFalse();
        reason.Should().Contain("未加载 DBC");
    }

    /// <summary>
    /// 扩展帧：MessagesById 的键是合并了 IDE 位的 32 位 ID。
    /// 裸 29 位 ID 查表必须 OR 0x80000000，否则永远查不到。
    /// </summary>
    [Fact]
    public void TryResolveMessage_Ors_Ide_Bit_For_Extended_Frames()
    {
        var dbc = new DbcService();
        dbc.SetCurrentForTests(Doc(Message(0x18FF50E5u | 0x80000000u, "Ext", Sig("X"))));

        var vm = new TraceViewModel(dbc);
        vm.TryResolveMessage(0x18FF50E5u, isExtended: true, out var msg, out _).Should().BeTrue();
        msg.Name.Should().Be("Ext");
    }
```

`DbcService.SetCurrentForTests(DbcDocument)` 是既有的 `internal` 测试入口（`DbcService.cs:118`），不要另造。`DbcDocument` 的构造签名见 `DbcDocument.cs:23-31`。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceViewModelTests.TryResolveMessage"`
Expected: 编译失败。

- [ ] **Step 3: 实现**

`DbcBindingFlow.cs` 追加：

```csharp
    /// <summary>
    /// 按帧 ID 查 DBC 消息（2b：Trace→Signal 定位用）。
    /// <para>
    /// <see cref="DbcDocument.MessagesById"/> 的键是合并了 IDE 位的 32 位 ID
    /// （扩展帧 bit31 为 1）。裸 29 位 ID 必须先补位，否则永远查不到。
    /// </para>
    /// <para>
    /// <b>两种失败必须分开报</b>（子 spec §8）：「DBC 未加载」与「ID 不在 DBC 中」
    /// 是用户能采取不同行动的两件事——前者去加载 DBC，后者去检查选错了哪一帧。
    /// 合并成一句「找不到」等于没说。
    /// </para>
    /// </summary>
    /// <param name="failureReason">失败原因；成功时为 null。</param>
    public bool TryResolveMessage(
        uint frameIdRaw, bool isExtended, out Message message, out string? failureReason)
    {
        message = null!;
        var doc = _dbcService?.Current;
        if (doc is null)
        {
            failureReason = "未加载 DBC，无法把帧映射到信号";
            return false;
        }

        var key = isExtended ? frameIdRaw | 0x80000000u : frameIdRaw;
        if (!doc.MessagesById.TryGetValue(key, out var found))
        {
            failureReason = $"帧 ID 0x{frameIdRaw:X} 不在当前 DBC 中";
            return false;
        }

        message = found;
        failureReason = null;
        return true;
    }
```

**改签名会波及 Task 6 的调用点**——`LocateSignal` 里要接 `out var dbcFailure`。两者一起改，不要留半截。

- [ ] **Step 3b: 补两种失败各自的测试**

```csharp
    /// <summary>
    /// 2b §9.1#11：两种 DBC 失败原因必须不同。合并成一句等于没说——
    /// 「去加载 DBC」和「检查选错了哪一帧」是两个完全不同的用户动作。
    /// </summary>
    [Fact]
    public void TryResolveMessage_Reports_Distinct_Reasons()
    {
        var noDbc = new TraceViewModel(dbc: null);
        noDbc.TryResolveMessage(0x100, false, out _, out var r1).Should().BeFalse();
        r1.Should().Contain("未加载 DBC");

        var dbc = new DbcService();
        dbc.SetCurrentForTests(Doc(Message(0x200, "Other", Sig("X"))));
        var withDbc = new TraceViewModel(dbc);
        withDbc.TryResolveMessage(0x100, false, out _, out var r2).Should().BeFalse();
        r2.Should().Contain("0x100").And.Contain("不在当前 DBC 中");

        r1.Should().NotBe(r2);
    }
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceViewModelTests"`
Expected: 全部 PASS。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/ViewModels/TraceViewModel/DbcBindingFlow.cs tests/PeakCan.Host.App.Tests/ViewModels/TraceViewModelTests.cs
git commit -m "feat(trace): resolve DBC message from frame id for evidence locating

扩展帧的 MessagesById 键带 IDE 位，裸 29 位 ID 查表必须先补 bit31。"
```

---

### Task 8: 组合根接线与实例生命周期

**Files:**
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ChannelFlow.cs`（连接/断开时起停会话）
- Test: `tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs`（追加）

**Interfaces:**
- Consumes: Task 2 的 `ViewInstanceRemoved`；Task 3–7 的全部类型
- Produces: `AppShell.WorkspaceContext`（`internal` 测试探针）

- [ ] **Step 1: 写失败测试**

追加到 `AppShellDockShellTests.cs`：

```csharp
    /// <summary>
    /// 2b Task 8：组合根必须把 context / 发布者 / 定位器接起来。
    /// 只建类型不接线，§9.1#7 的端到端定位走不通。
    /// </summary>
    [Fact]
    public void Shell_Wires_Context_And_Publishers()
    {
        RunSta(() =>
        {
            var shell = NewShell(NewStore());
            try
            {
                ShowShell(shell);
                shell.WorkspaceContext.Should().NotBeNull();
                shell.TraceSelectionPublisher.Should().NotBeNull();
                shell.SignalSelectionPublisher.Should().NotBeNull();
                shell.EvidenceLocator.Should().NotBeNull();
            }
            finally { shell.Close(); }
        });
    }

    /// <summary>
    /// 2b Task 8：视图 Remove 后发布者必须 Dispose，否则旧实例继续广播。
    /// </summary>
    [Fact]
    public void Removing_A_View_Disposes_Its_Publisher()
    {
        RunSta(() =>
        {
            var shell = NewShell(NewStore());
            try
            {
                ShowShell(shell);
                var vm = (AppShellViewModel)shell.DataContext;
                vm.ShowSignalsCommand.Execute(null);
                Pump();

                var publisher = shell.SignalSelectionPublisher;
                shell.ViewController!.TryClose("signal.data", _ => true);

                // 移除后发布者应已 Dispose（用 Dispose 后再选中的行为验证）
                publisher.IsDisposed.Should().BeTrue();
            }
            finally { shell.Close(); }
        });
    }
```

发布者需要暴露 `internal bool IsDisposed`。Task 6 的两个发布者里把 `private bool _disposed;` 改成：

```csharp
    internal bool IsDisposed { get; private set; }
```

并把 `Dispose` 与 `OnVmPropertyChanged` 里的 `_disposed` 全部换成 `IsDisposed`（`if (IsDisposed) return;` / `IsDisposed = true;`）。这是本任务对 Task 6 代码的唯一改动，在 Task 6 落地时一并写上更省事——若 Task 6 已按 `_disposed` 写完，这里改。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellDockShellTests.Shell_Wires_Context_And_Publishers"`
Expected: 编译失败。

- [ ] **Step 3: 在 `InitializeDockShell` 接线**

`AppShell.xaml.cs` 字段区加：

```csharp
    private WorkspaceContext? _workspaceContext;
    private TraceSelectionPublisher? _tracePublisher;
    private SignalSelectionPublisher? _signalPublisher;
    private EvidenceLocator? _evidenceLocator;
    private readonly EvidenceSourceIdProvider _sourceIdProvider = new();

    internal WorkspaceContext? WorkspaceContext => _workspaceContext;
    internal TraceSelectionPublisher? TraceSelectionPublisher => _tracePublisher;
    internal SignalSelectionPublisher? SignalSelectionPublisher => _signalPublisher;
    internal EvidenceLocator? EvidenceLocator => _evidenceLocator;
```

`InitializeDockShell` 在 `_viewController = new WorkspaceViewController(...)` 之后追加：

```csharp
        // 2b：共享上下文与双向定位的接线点。VM 不认识 context，适配器在这里订阅。
        _workspaceContext = new WorkspaceContext();
        _tracePublisher = new TraceSelectionPublisher(
            _workspaceContext, shell.TraceViewModel, _sourceIdProvider, "trace");
        _signalPublisher = new SignalSelectionPublisher(
            _workspaceContext, shell.SignalViewModel, _sourceIdProvider, "signal.data");
        _evidenceLocator = new EvidenceLocator(
            _workspaceContext, shell.TraceViewModel, shell.SignalViewModel);

        // 实例移除 → 发布者 Dispose。挂在控制器的移除事件上，不挂 Loaded/Unloaded。
        _viewController.ViewInstanceRemoved += OnViewInstanceRemoved;
```

加处理器：

```csharp
    /// <summary>
    /// 2b：视图被移除后释放它的发布者。当前 trace / signal.data 都是单例视图，
    /// 移除即整个工作台不再有该来源；多实例（2c）改为按 viewInstanceId 分派。
    /// </summary>
    private void OnViewInstanceRemoved(string viewInstanceId)
    {
        switch (viewInstanceId)
        {
            case "trace":
                _tracePublisher?.Dispose();
                _tracePublisher = null;
                break;
            case "signal.data":
                _signalPublisher?.Dispose();
                _signalPublisher = null;
                break;
        }
    }
```

- [ ] **Step 4: 连接/断开时起停会话**

`ChannelFlow.cs` 的 `ConnectCoreAsync` 末尾（`ConnectionState = count > 0 ? ...` 之后）加会话开始；`DisconnectAsync` 里加会话结束。`AppShellViewModel` 需要拿到 `EvidenceSourceIdProvider`——通过构造注入或由 `AppShell` 在接线后回填。最小做法：`AppShell` 在 `InitializeDockShell` 里把 `_sourceIdProvider` 交给 VM：

```csharp
        shell.AttachEvidenceSourceIdProvider(_sourceIdProvider);
```

`AppShellViewModel` 加：

```csharp
    private EvidenceSourceIdProvider? _evidenceSourceId;

    internal void AttachEvidenceSourceIdProvider(EvidenceSourceIdProvider provider)
        => _evidenceSourceId = provider;

    /// <summary>2b：连接成功起新会话，断开结束。sourceId 因此与连接同生命周期。</summary>
    private void UpdateEvidenceSession(bool connected)
    {
        if (_evidenceSourceId is null) return;
        if (connected) _evidenceSourceId.BeginSession();
        else _evidenceSourceId.EndSession();
    }
```

在 `ConnectCoreAsync` 的 `count > 0` 分支调 `UpdateEvidenceSession(true)`，在 `DisconnectAsync` 调 `UpdateEvidenceSession(false)`。

- [ ] **Step 5: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellDockShellTests|FullyQualifiedName~AppShellViewModelTests"`
Expected: 全部 PASS。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/AppShell.xaml.cs src/PeakCan.Host.App/ViewModels/AppShellViewModel*.cs src/PeakCan.Host.App/ViewModels/AppShellViewModel/ tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs
git commit -m "feat(workspace): wire shared context into the shell composition root"
```

---

### Task 9: 端到端验收与回归

**Files:**
- Test: `tests/PeakCan.Host.App.Tests/Workspace/Context/EvidenceLocatorTests.cs`（追加）
- Test: `tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs`（追加）

**Interfaces:**
- Consumes: Task 1–8 全部
- Produces: §9.1#7–16 的逐条覆盖

- [ ] **Step 1: 写端到端测试**

追加到 `EvidenceLocatorTests.cs`（复用 Task 6 里已建的 `Rig` / `NewRig` / `Doc` / `Msg` / `Sig` / `Frame` / `Entry`）：

```csharp
    // ============ §9.1#11：帧级/行级失败不得写进 unresolved ============

    /// <summary>
    /// 2b §9.1#11-a：DBC 未加载 → 帧级失败，给出原因，**不写 unresolved**。
    /// 写 unresolved 会让同源的其它合法证据一起失效。
    /// </summary>
    [Fact]
    public void Locate_Without_Dbc_Reports_Reason_But_Not_Unresolved()
    {
        using var rig = NewRig();   // 无 DBC

        rig.Context.PublishTraceEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 1_000_000UL, "trace",
            FrameIdRaw: 0x100, FrameIsExtended: false));

        rig.Signal.SelectedSignalKey.Should().BeNull("DBC 未加载，不知道要定位到哪个信号");
        rig.Context.LastLocateFailure.Should().Contain("未加载 DBC");
        rig.Context.Unresolved.Should().BeEmpty(
            "帧级失败不得写源级 unresolved——同源其它帧还是好的");
    }

    /// <summary>
    /// 2b §9.1#11-b：ID 不在 DBC 中 → 帧级失败，原因与「未加载 DBC」不同。
    /// </summary>
    [Fact]
    public void Locate_With_Unknown_Id_Reports_Distinct_Reason()
    {
        using var rig = NewRig(Doc(Msg(0x200, "Other", Sig("X"))));

        rig.Context.PublishTraceEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 1_000_000UL, "trace",
            FrameIdRaw: 0x100, FrameIsExtended: false));

        rig.Context.LastLocateFailure.Should().Contain("0x100").And.Contain("不在当前 DBC 中");
        rig.Context.LastLocateFailure.Should().NotContain("未加载");
        rig.Context.Unresolved.Should().BeEmpty();
    }

    /// <summary>
    /// 2b §9.1#11-c：DBC 里有这个报文，但报文没有任何信号 → 帧级失败。
    /// 与「ID 不在 DBC」不同：ID 是认识的，只是它解不出信号。
    /// </summary>
    [Fact]
    public void LocateSignal_Message_Without_Signals_Reports_Frame_Level_Failure()
    {
        using var rig = NewRig(Doc(Msg(0x100, "Empty", Array.Empty<Signal>())));

        rig.Context.PublishTraceEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 1_000_000UL, "trace",
            FrameIdRaw: 0x100, FrameIsExtended: false));

        rig.Signal.SelectedSignalKey.Should().BeNull();
        rig.Context.LastLocateFailure.Should().Contain("Empty").And.Contain("没有信号");
        rig.Context.Unresolved.Should().BeEmpty();
    }

    /// <summary>
    /// 2b §9.1#11-c：**走 Trace → Signal 定位路径**，目标行被搜索过滤掉。
    /// <para>
    /// 这条必须从 <see cref="EvidenceLocator.LocateSignal"/> 进入——它测的是
    /// <c>SelectSignalByKey</c> 返回 false 那一支。若写成「Signal 自己选了一个
    /// 被过滤的行」，走的是 SignalSelectionPublisher，覆盖的是另一条分支，
    /// 定位器里的行级失败分支就零覆盖了。
    /// </para>
    /// </summary>
    [Fact]
    public void LocateSignal_Target_Row_Filtered_Out_Reports_Row_Level_Failure()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"))));

        var msg = Msg(0x100, "M1", Sig("Speed"), Sig("Rpm"));
        rig.Signal.ApplyFrame(Frame(0x100, 1), msg);
        rig.Signal.DrainPendingForTest();

        // 过滤掉 Rpm，只留 Speed。定位器会选中消息里的第一个信号（Speed），
        // 所以要让 Speed 被过滤掉才能命中失败分支——改成过滤 Speed。
        rig.Signal.SearchText = "Rpm";

        rig.Context.PublishTraceEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 1_000_000UL, "trace",
            FrameIdRaw: 0x100, FrameIsExtended: false));

        rig.Signal.SelectedSignalKey.Should().BeNull("目标行不在 FilteredSignals 里");
        rig.Context.LastLocateFailure.Should().Contain("被搜索过滤");
        rig.Context.LastLocateFailure.Should().NotContain("尚未出现在表格中",
            "被过滤和还没解码是两回事，文案不能混");
        rig.Context.Unresolved.Should().BeEmpty("行级失败不得写源级 unresolved");
    }

    /// <summary>
    /// 2b §9.1#11-d：**走 Trace → Signal 定位路径**，DBC 有该消息但表格里还没有该行
    /// （帧还没解码出来）。文案与「被过滤」不同。
    /// </summary>
    [Fact]
    public void LocateSignal_Target_Row_Not_Yet_Decoded_Reports_Distinct_Failure()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        // 不给 Signal 推任何帧——表格是空的，但 DBC 里有 M1.Speed
        rig.Context.PublishTraceEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 1_000_000UL, "trace",
            FrameIdRaw: 0x100, FrameIsExtended: false));

        rig.Signal.SelectedSignalKey.Should().BeNull();
        rig.Context.LastLocateFailure.Should().Contain("尚未出现在表格中");
        rig.Context.Unresolved.Should().BeEmpty();
    }

    /// <summary>
    /// 2b §9.1#11-f：**Trace 侧帧级失败**——Signal 选中行反查 Trace，但目标帧不在
    /// Entries 里。「尚未收到」与「已被淘汰」文案必须不同（子 spec §6.4 三档表）。
    /// </summary>
    [Fact]
    public void LocateTrace_Missing_Frame_Reports_Not_Yet_Received()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        // Trace 里没有任何帧
        rig.Context.PublishSignalEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 1_000_000UL, "signal.data",
            FrameIdRaw: 0x100, FrameIsExtended: false,
            MessageName: "M1", SignalName: "Speed"));

        rig.Trace.SelectedEntry.Should().BeNull();
        rig.Context.LastLocateFailure.Should().Contain("尚未出现在 Trace 窗口中");
        rig.Context.LastLocateFailure.Should().NotContain("已被 MaxRows 淘汰");
        rig.Context.Unresolved.Should().BeEmpty("帧级失败不得写源级 unresolved");
    }

    /// <summary>
    /// 2b §9.1#11-g：目标帧**已被淘汰**——Trace 里有同 ID 同通道、但时间戳更新的行，
    /// 说明目标帧曾经存在过、被 FIFO 挤掉了。文案区别于「尚未收到」。
    /// </summary>
    [Fact]
    public void LocateTrace_Evicted_Frame_Reports_Eviction()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        // Trace 里放一帧更新的（时间戳 2s），证据指向更早的 1s —— 说明 1s 那帧已被挤掉
        rig.Trace.AppendBatchCore(new[]
        {
            new CanFrame(new CanId(0x100, FrameFormat.Standard), new byte[] { 0x02 },
                         FrameFlags.None, new ChannelId(0x51),
                         Timestamp.FromMicroseconds(2_000_000UL)),
        });

        rig.Context.PublishSignalEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 1_000_000UL, "signal.data",
            FrameIdRaw: 0x100, FrameIsExtended: false,
            MessageName: "M1", SignalName: "Speed"));

        rig.Trace.SelectedEntry.Should().BeNull("不得滚到近似帧");
        rig.Context.LastLocateFailure.Should().Contain("已被 MaxRows 淘汰");
        rig.Context.Unresolved.Should().BeEmpty();
    }

    /// <summary>
    /// 2b §9.1#11-e：Signal 行被 Reset（换 DBC）清掉 → 行级失败，文案与「被过滤」不同。
    /// <para>
    /// 这条测的是 Signal 侧发布者自身的检测（Reset 后选中键指向的文档已没了），
    /// 与上面两条的定位器路径互补。
    /// </para>
    /// </summary>
    [Fact]
    public void Locate_Signal_Row_After_Reset_Reports_Distinct_Failure()
    {
        using var rig = NewRig();

        var msg = Msg(0x100, "M1", Sig("Speed"));
        rig.Signal.ApplyFrame(Frame(0x100, 1), msg);
        rig.Signal.DrainPendingForTest();

        rig.Signal.Reset();                  // 换 DBC 走 Reset
        rig.Signal.SelectedSignalKey = ("M1", "Speed");

        rig.Context.LastLocateFailure.Should().Contain("已不存在");
        rig.Context.Unresolved.Should().BeEmpty();
    }

    // ============ §9.1#12：源级 unresolved 只由源卸载触发 ============

    /// <summary>
    /// 2b §9.1#12：源级 unresolved 只由源卸载/删除触发，与帧级失败严格分开。
    /// <para>
    /// 断言用「广播前后 LastLocateFailure 不变」而不是「为 null」——后者在一个
    /// 新装置里恒真，证不了「这次没产生帧级失败」。这里先制造一次真实的帧级失败，
    /// 再证明源级跳过不会覆盖它。
    /// </para>
    /// </summary>
    [Fact]
    public void Source_Unload_Marks_Unresolved_And_Blocks_Locating()
    {
        // 先用一个没有 DBC 的装置制造一次帧级失败
        using var rig = NewRig();

        rig.Context.PublishTraceEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 1_000_000UL, "trace",
            FrameIdRaw: 0x100, FrameIsExtended: false));
        rig.Context.LastLocateFailure.Should().Contain("未加载 DBC");
        var failureBefore = rig.Context.LastLocateFailure;

        // 源卸载后再发证据：locator 应直接跳过，不改动失败原因
        rig.Context.MarkUnresolved(rig.SourceId.Current);
        rig.Context.Unresolved.Should().Contain(rig.SourceId.Current);

        rig.Context.PublishTraceEvidence(new EvidenceRef(
            rig.SourceId.Current, 0x51, 2_000_000UL, "trace",
            FrameIdRaw: 0x101, FrameIsExtended: false));

        rig.Context.LastLocateFailure.Should().Be(failureBefore,
            "源级 unresolved 的证据直接跳过定位，不产生也不清除帧级失败");
    }

    /// <summary>
    /// 2b §6.4「源失效时证据保留」：`MarkUnresolved` 不得清空 `SelectedEvidence`。
    /// §7.1 的原文是「停止跟随」，不是「忘掉」——用户还要能追查「我上次选的是哪一帧」。
    /// </summary>
    [Fact]
    public void MarkUnresolved_Keeps_Selected_Evidence()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        rig.Trace.SelectedEntry = Entry(0x100, 0x51, 1_000_000UL);
        var evidence = rig.Context.SelectedEvidence;
        evidence.Should().NotBeNull();

        rig.Context.MarkUnresolved(rig.SourceId.Current);

        rig.Context.SelectedEvidence.Should().BeSameAs(evidence,
            "源失效只是停止跟随，证据本身要留着供用户追查");
        rig.Context.IsUnresolved(evidence!).Should().BeTrue("但要能查出来它已失效");
    }

    /// <summary>
    /// 2b §9.1#12：sourceId 与 viewInstanceId 不同域。
    /// 同一 sourceId 下 Trace 与 Signal 两个视图发的证据，viewInstanceId 各自正确。
    /// </summary>
    [Fact]
    public void Evidence_Carries_Source_Id_And_View_Instance_Id_Separately()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        var seen = new List<EvidenceRef>();
        rig.Context.SelectedEvidenceChanged += e => { if (e is not null) seen.Add(e); };

        rig.Trace.SelectedEntry = Entry(0x100, 0x51, 1_000_000UL);
        seen.Should().ContainSingle();
        seen[0].SourceId.Should().Be(rig.SourceId.Current);
        seen[0].ViewInstanceId.Should().Be("trace");

        rig.Signal.ApplyFrame(Frame(0x100, 1), Msg(0x100, "M1", Sig("Speed")));
        rig.Signal.DrainPendingForTest();
        rig.Signal.SelectedSignalKey = ("M1", "Speed");

        seen.Should().HaveCount(2);
        seen[1].SourceId.Should().Be(rig.SourceId.Current, "同一连接 = 同一 sourceId");
        seen[1].ViewInstanceId.Should().Be("signal.data", "发布者身份不同");
    }

    // ============ §9.1#13：Clear / 右键空白区必须广播「无选中」 ============

    /// <summary>
    /// 2b §9.1#13：Trace 选中被清空时 context 必须同步清空。
    /// 发布者若写成 `if (SelectedEntry is not { } e) return;`，这里会红——
    /// context 留着旧证据，Signal 侧仍显示已定位，两边脱节。
    /// </summary>
    [Fact]
    public void Clearing_Trace_Selection_Clears_Context_Evidence()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        var msg = Msg(0x100, "M1", Sig("Speed"));
        rig.Signal.ApplyFrame(Frame(0x100, 1), msg);
        rig.Signal.DrainPendingForTest();

        rig.Trace.SelectedEntry = Entry(0x100, 0x51, 1_000_000UL);
        rig.Context.SelectedEvidence.Should().NotBeNull();
        rig.Signal.SelectedSignalKey.Should().Be(("M1", "Speed"), "Trace 选中已把 Signal 定位过去");

        // 等价于 Clear() 或右键空白区：视图把 SelectedItem 置 null → VM 置 null
        rig.Trace.SelectedEntry = null;

        rig.Context.SelectedEvidence.Should().BeNull(
            "Trace 侧选中没了，context 必须同步清空，否则 Signal 侧仍显示已定位");
        rig.Signal.SelectedSignalKey.Should().BeNull(
            "对方视图的选中也要一起清掉——只清 context 不清对方，界面上还亮着");
    }
```

- [ ] **Step 2: 跑测试，逐条确认**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EvidenceLocatorTests"`
Expected: 全部 PASS。若有红，按失败信息修实现，不改测试断言（除非断言本身写错了 spec）。

- [ ] **Step 3: 跑本批全部涉及套件**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SignalViewModelTests|FullyQualifiedName~TraceViewModelTests|FullyQualifiedName~WorkspaceViewControllerTests|FullyQualifiedName~WorkspaceContextTests|FullyQualifiedName~EvidenceLocatorTests|FullyQualifiedName~SelectionPublisherTests|FullyQualifiedName~AppShellDockShellTests|FullyQualifiedName~AppShellViewModelTests|FullyQualifiedName~SignalDataViewLayoutTests|FullyQualifiedName~EntryBaselineReconciliationTests"`
Expected: 全部 PASS，0 失败。

- [ ] **Step 4: 构建确认**

Run: `dotnet build PeakCan.Host.slnx -c Debug --no-incremental`
Expected: 0 warnings / 0 errors。

- [ ] **Step 5: 对照 §9.1#7–16 逐条核**

在 SDD 台账写一张表：spec 条目 → 对应测试方法名 → 绿/红。**任何一条没有对应测试的，标「未覆盖」并说明原因**，不得含糊带过。

对照表必须覆盖这 10 条（#7–#16），特别注意：

- **#11 有八个场景**，对应八条测试：
  - 帧级（Trace→Signal）：`Locate_Without_Dbc_Reports_Reason_But_Not_Unresolved`、
    `Locate_With_Unknown_Id_Reports_Distinct_Reason`、
    `LocateSignal_Message_Without_Signals_Reports_Frame_Level_Failure`。
  - 行级（Trace→Signal）：`LocateSignal_Target_Row_Filtered_Out_Reports_Row_Level_Failure`、
    `LocateSignal_Target_Row_Not_Yet_Decoded_Reports_Distinct_Failure`。
  - 帧级（Signal→Trace）：`LocateTrace_Missing_Frame_Reports_Not_Yet_Received`、
    `LocateTrace_Evicted_Frame_Reports_Eviction`。
  - 行级（Signal 侧）：`Locate_Signal_Row_After_Reset_Reports_Distinct_Failure`。
  **七条都要在，且每条断言 `Unresolved.Should().BeEmpty()`。**
- **#12 有两条**（源卸载进 unresolved / sourceId 与 viewInstanceId 分域），
  对应 `Source_Unload_Marks_Unresolved_And_Blocks_Locating`、
  `Evidence_Carries_Source_Id_And_View_Instance_Id_Separately`。
- **#13** 对应 `Clearing_Trace_Selection_Clears_Context_Evidence`。
- **#14** 对应 `Selected_Key_Survives_Drain`（Task 4）。
- **#15/#16** 对应 Task 1 的 `FilteredSignals_Does_Not_Reset_When_Filter_Is_Active_Across_Drains`
  与 Task 4 的 `Selected_Key_Survives_Drain`（后者同时覆盖 #14 与 #16 的行为侧）。

**2026-12-01 实施结果**：覆盖对照表已写入 SDD 台账（`progress.md` 的「Task 9: 覆盖对照表」节）。
18 条逐项绿，两处缺口显式标注：R-7（#8 无独立的 Signal→Trace 正向落点断言，本批不补）、
R-6（`OnViewInstanceRemoved` 的两个 case 当前无产品触发点，已用 `Publisher_Bearing_Views_Currently_Have_No_Remove_Policy`
钉成缺口断言）。行号漂移 13 条按提取器实际输出批量更新，未手算。

- [ ] **Step 6: Commit**

```bash
git add tests/PeakCan.Host.App.Tests/Workspace/Context/ tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs
git commit -m "test(workspace): cover 2b acceptance items end to end"
```

---

## 人工冒烟清单（未勾选前 2b 不得声称 §13.2#3 的 Trace↔Data 部分通过）

1. [ ] 连接一个 CAN 通道，加载 DBC，在 Trace 选中一帧 → Signal Data 自动选中该帧对应的信号行。
2. [ ] 在 Signal Data 选中一行 → Trace 滚动并选中对应帧。
3. [ ] 反向定位后，两端选中都稳定（不再互相触发、不闪烁）。
4. [ ] 在 Signal Data 输入搜索词过滤掉部分行，选中一行，观察 5 秒 → 选中不消失（Task 1 的修复）。
5. [ ] 不加载 DBC 时在 Trace 选中一帧 → 界面明确说明「未加载 DBC，无法定位信号」，不是静默无反应。
   随后加载一个**不含该帧 ID** 的 DBC 再试 → 提示变成「该报文不在当前 DBC 中」，两句文案不同。
6. [ ] 断开连接 → 证据进 unresolved，界面显示缺失原因；重连后重新选中可恢复。
7. [ ] 在 Trace 选中一帧后，**在表头或空白区右键** → 两端选中同时清空（不是只有 Trace 侧没了、Signal 侧还亮着）。

**第 4 条是 Task 1 的验收；第 5 条是 §9.1#11 的两种帧级失败；第 7 条是 §9.1#13 的验收。**
这三条在 2b 之前做不到，是 2b 的核心价值。
