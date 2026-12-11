# 菜单栏信息架构重构 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 把「视图」菜单从手写 22 项改成由目录分组生成，收敛顶层菜单为 5 个，并把模态设置收进「工具」菜单。

**Architecture:** `ViewDescriptor` 增加 `MenuGroup` / `ShortcutText` 两个可选字段；`WorkspaceViewRegistry.MenuGroups()` 按固定组顺序派生分组；`AppShellViewModel` 暴露 `ViewMenuGroups` 并用统一的 `OpenView(viewTypeId)` 打开视图；`AppShell.xaml` 的视图菜单改为数据绑定，手写项删除。

**Tech Stack:** .NET 10 / WPF / C# / CommunityToolkit.Mvvm / xUnit + FluentAssertions + NSubstitute。

**Spec:** `docs/superpowers/specs/2026-12-06-menu-bar-information-architecture-design.md`

## Global Constraints

- **不自动 commit / push。** 每个任务末尾的提交步骤默认跳过，只有用户明确要求时才执行。
- **只跑定向测试。** 用 `--filter` 定位测试类，不跑全量；测试不得弹出窗口或影响用户桌面。
- **测试失败如实上报**，贴命令与输出，不粉饰。
- **不许静默降级。** 未知 `viewTypeId`、缺失日志目录、未注入的 Bench VM 都必须写 `StatusMessage`。
- 菜单文案用中文；代码标识符、协议术语保持英文。
- 现有 `ShowXxxCommand` 全部保留，行为不得改变；旧命令改为委托 `OpenView`。
- 生产目录在有 XCP / Bench / AI 注入时是 22 个视图。分组必须覆盖全部视图，包括 `DefaultPlacement.Hidden` 的 `ai`。

## Review Focus

1. **用户隐藏主标签后从菜单点它**（`ShowTraceTab = false` 后点「追踪」）：应显示「标签已隐藏（视图 → 主标签 可恢复）」并保持隐藏，不得强行显示。Task 3 的 `OpenView_Hidden_Main_Tab_Reports_Status` 覆盖。
2. **目录与菜单失配的未知 ID**（菜单传来不存在的 `viewTypeId`）：应写状态栏，不得静默无效或抛异常。Task 3 的 `OpenView_Unknown_Id_Reports_Status` 覆盖。
3. **`record` 视图的菜单项**：应保持开/关切换，不能退化成只能打开的裸激活。Task 3 的 `OpenView_Record_Toggles_Instead_Of_Activating` 覆盖。
4. **`bench` 未注入**（裁剪构建或测试）：应提示「台架面板不可用」，不得空引用崩溃。Task 3 的 `OpenView_Bench_Without_Vm_Reports_Status` 覆盖。
5. **XAML 绑定路径写错**：WPF 绑定失败不报错，菜单会静默为空。Task 4 的 XAML 结构守卫覆盖。
6. **日志目录不存在**：应写带绝对路径的状态消息，不得抛异常。Task 5 的 `OpenLogDirectory_Reports_Missing_Directory_Without_Throwing` 覆盖。

---

## File Structure

**修改：**
- `src/PeakCan.Host.App/Workspace/Registry/ViewDescriptor.cs` — 增加 `MenuGroup` / `ShortcutText`
- `src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewRegistry.cs` — 增加 `MenuGroups()`
- `src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewCatalog.cs` — 22 个注册点标注分组
- `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs` — `ViewMenuGroups`、`OpenView`、旧命令委托
- `src/PeakCan.Host.App/AppShell.xaml.cs` — dock 初始化后给 VM 赋值
- `src/PeakCan.Host.App/AppShell.xaml` — 视图菜单数据绑定、工具菜单、文件菜单删 DBC
- `docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json` — 登记 `cmd:OpenView`、`cmd:OpenLogDirectory`
- `tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs` — 入口守卫迁移
- `tests/PeakCan.Host.App.Tests/Views/AppShellShortcutLayoutTests.cs` — 目录侧手势检查

**新建：**
- `src/PeakCan.Host.App/Workspace/Registry/ViewMenuGroup.cs` — 分组的不可变记录
- `tests/PeakCan.Host.App.Tests/Workspace/ViewMenuGroupTests.cs` — 分组派生单元测试
- `tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewMenuTests.cs` — `OpenView` 行为测试
- `tests/PeakCan.Host.App.Tests/Views/AppShellMenuLayoutTests.cs` — XAML 结构守卫
- `tests/PeakCan.Host.App.Tests/ViewModels/AppShellMenuActionTests.cs` — 工具菜单动作测试

---

### Task 1: 目录分组模型与派生

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Registry/ViewDescriptor.cs:51-61`
- Modify: `src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewRegistry.cs`
- Create: `src/PeakCan.Host.App/Workspace/Registry/ViewMenuGroup.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/ViewMenuGroupTests.cs`

**Interfaces:**
- Produces:
  - `ViewDescriptor(..., int MenuOrder = 0, string? MenuGroup = null, string? ShortcutText = null)`
  - `public sealed record ViewMenuGroup(string Title, IReadOnlyList<ViewDescriptor> Views);`
  - `public IReadOnlyList<ViewMenuGroup> WorkspaceViewRegistry.MenuGroups();`
  - `public const string WorkspaceViewRegistry.OtherMenuGroupTitle = "其他";`

- [ ] **Step 1: 写失败测试**

创建 `tests/PeakCan.Host.App.Tests/Workspace/ViewMenuGroupTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.Workspace.Registry;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class ViewMenuGroupTests
{
    private static ViewDescriptor Descriptor(
        string id, int order = 0, string? group = null)
        => new(id, $"标题-{id}", "main",
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => throw new InvalidOperationException("菜单派生不得调用工厂"),
            MenuOrder: order, MenuGroup: group);

    [Fact]
    public void MenuGroups_Use_Fixed_Group_Order_And_Sort_Within_Group()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(Descriptor("b", order: 20, group: "实时测量"));
        registry.Register(Descriptor("a", order: 10, group: "实时测量"));
        registry.Register(Descriptor("c", order: 5, group: "自动化"));

        var groups = registry.MenuGroups();

        groups.Select(g => g.Title).Should().Equal("实时测量", "自动化");
        groups[0].Views.Select(v => v.ViewTypeId).Should().Equal("a", "b");
        groups[1].Views.Select(v => v.ViewTypeId).Should().Equal("c");
    }

    [Fact]
    public void MenuGroups_Put_Unlabeled_And_Unknown_Group_Views_In_Other_Last()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(Descriptor("a", order: 10, group: "实时测量"));
        registry.Register(Descriptor("b", order: 5));
        registry.Register(Descriptor("c", order: 1, group: "拼错的组名"));

        var groups = registry.MenuGroups();

        groups.Select(g => g.Title).Should().Equal("实时测量", WorkspaceViewRegistry.OtherMenuGroupTitle);
        groups[^1].Views.Select(v => v.ViewTypeId).Should().Equal("c", "b");
    }

    [Fact]
    public void MenuGroups_Do_Not_Invoke_Factories()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(Descriptor("a", group: "实时测量"));

        var act = () => registry.MenuGroups();

        act.Should().NotThrow("菜单派生是纯查询，工厂只能在用户打开视图时调用");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ViewMenuGroupTests"
```
Expected: 编译失败，`MenuGroup` / `MenuGroups` 不存在。

- [ ] **Step 3: 实现**

`ViewDescriptor.cs` 的 record 改为：

```csharp
public sealed record ViewDescriptor(
    string ViewTypeId,
    string Title,
    string Category,
    ViewCapability Capabilities,
    ViewInstancePolicy InstancePolicy,
    DefaultPlacement DefaultPlacement,
    Func<string, ViewInstance> Factory,
    int MenuOrder = 0,
    string? MenuGroup = null,
    string? ShortcutText = null);
```

创建 `ViewMenuGroup.cs`：

```csharp
namespace PeakCan.Host.App.Workspace.Registry;

/// <summary>「视图」菜单的一个用户可见分组。</summary>
public sealed record ViewMenuGroup(string Title, IReadOnlyList<ViewDescriptor> Views);
```

`WorkspaceViewRegistry.cs` 增加：

```csharp
/// <summary>菜单分组顺序。新增分组必须在这里登记，否则会落到「其他」。</summary>
private static readonly string[] MenuGroupOrder =
    ["实时测量", "发送与台架", "离线分析", "诊断与标定", "自动化"];

public const string OtherMenuGroupTitle = "其他";

/// <summary>按固定组顺序派生「视图」菜单分组；组内按 MenuOrder 排序。</summary>
public IReadOnlyList<ViewMenuGroup> MenuGroups()
{
    var ordered = _byId.Values
        .OrderBy(d => d.MenuOrder)
        .ThenBy(d => d.ViewTypeId, StringComparer.Ordinal)
        .ToList();

    var groups = new List<ViewMenuGroup>();
    foreach (var title in MenuGroupOrder)
    {
        var views = ordered
            .Where(d => string.Equals(d.MenuGroup, title, StringComparison.Ordinal))
            .ToList();
        if (views.Count > 0)
            groups.Add(new ViewMenuGroup(title, views));
    }

    var other = ordered
        .Where(d => d.MenuGroup is null
            || !MenuGroupOrder.Contains(d.MenuGroup, StringComparer.Ordinal))
        .ToList();
    if (other.Count > 0)
        groups.Add(new ViewMenuGroup(OtherMenuGroupTitle, other));

    return groups;
}
```

- [ ] **Step 4: 跑测试确认通过**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ViewMenuGroupTests"
```
Expected: 3 passed。

- [ ] **Step 5: 提交（默认跳过）**

仅当用户明确要求提交时执行：

```bash
git add src/PeakCan.Host.App/Workspace/Registry/ViewDescriptor.cs \
        src/PeakCan.Host.App/Workspace/Registry/ViewMenuGroup.cs \
        src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewRegistry.cs \
        tests/PeakCan.Host.App.Tests/Workspace/ViewMenuGroupTests.cs
git commit -m "feat(menu): derive view menu groups from the catalog"
```

---

### Task 2: 生产目录标注分组与手势

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewCatalog.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/ViewRegistryTests.cs`

**Interfaces:**
- Consumes: Task 1 的 `MenuGroup`、`ShortcutText`、`MenuGroups()`。
- Produces: 生产目录中每个 `ViewDescriptor.MenuGroup` 非空，且属于固定 5 组。

- [ ] **Step 1: 写失败测试**

在 `ViewRegistryTests.cs` 末尾（`RunStaWithViewResources` 之前）加入：

```csharp
[Fact]
public void Production_Catalog_Labels_Every_View_With_A_Known_Menu_Group()
{
    using var bench = new BenchPanelHarness();
    var registry = WorkspaceViewCatalog.Build(
        AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel(), benchVm: bench.Vm),
        aiVm: AppShellViewModelTests.NewAiConversationVm());

    string[] known = ["实时测量", "发送与台架", "离线分析", "诊断与标定", "自动化"];

    registry.All.Should().OnlyContain(d => !string.IsNullOrWhiteSpace(d.MenuGroup),
        "每个视图都必须有用户可见的菜单分组");
    registry.All.Should().OnlyContain(d => known.Contains(d.MenuGroup!),
        "分组名必须来自固定表，拼错会落到「其他」");

    registry.MenuGroups().SelectMany(g => g.Views)
        .Select(d => d.ViewTypeId)
        .Should().BeEquivalentTo(registry.All.Select(d => d.ViewTypeId),
            "菜单分组必须覆盖目录里的每一个视图");
}

[Fact]
public void Production_Catalog_Shortcut_Texts_Match_The_KeyBindings()
{
    using var bench = new BenchPanelHarness();
    var registry = WorkspaceViewCatalog.Build(
        AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel(), benchVm: bench.Vm),
        aiVm: AppShellViewModelTests.NewAiConversationVm());

    registry.TryGet("trace", out var trace);
    trace!.ShortcutText.Should().Be("Ctrl+1");
    registry.TryGet("dbc", out var dbc);
    dbc!.ShortcutText.Should().Be("Ctrl+2");
    registry.TryGet("replay", out var replay);
    replay!.ShortcutText.Should().Be("Ctrl+3");
    registry.TryGet("script", out var script);
    script!.ShortcutText.Should().Be("Ctrl+4");
    registry.TryGet("xcp.realtime", out var xcp);
    xcp!.ShortcutText.Should().Be("Ctrl+5");
    registry.TryGet("send", out var send);
    send!.ShortcutText.Should().Be("Ctrl+Shift+1");
    registry.TryGet("signal.data", out var signal);
    signal!.ShortcutText.Should().Be("Ctrl+Shift+2");
    registry.TryGet("stats", out var stats);
    stats!.ShortcutText.Should().Be("Ctrl+Shift+3");
}
```

- [ ] **Step 2: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Production_Catalog"
```
Expected: FAIL，`MenuGroup` 为 null。

- [ ] **Step 3: 给 22 个注册点加 `MenuGroup` / `ShortcutText`**

按下表在 `WorkspaceViewCatalog.cs` 每个 `registry.Register(new ViewDescriptor(...))` 的 `MenuOrder:` 之后追加命名参数：

| ViewTypeId | MenuGroup | ShortcutText |
|---|---|---|
| trace | 实时测量 | "Ctrl+1" |
| dbc | 离线分析 | "Ctrl+2" |
| replay | 发送与台架 | "Ctrl+3" |
| script | 自动化 | "Ctrl+4" |
| xcp.realtime | 诊断与标定 | "Ctrl+5" |
| hil | 自动化 | null |
| ecu.editor | 自动化 | null |
| traceviewer | 离线分析 | null |
| send | 发送与台架 | "Ctrl+Shift+1" |
| multiframe | 发送与台架 | null |
| signal.data | 实时测量 | "Ctrl+Shift+2" |
| signal.graphics | 实时测量 | null |
| stats | 实时测量 | "Ctrl+Shift+3" |
| record | 实时测量 | null |
| bench | 发送与台架 | null |
| uds.session | 诊断与标定 | null |
| uds.did | 诊断与标定 | null |
| uds.routine | 诊断与标定 | null |
| uds.dtc | 诊断与标定 | null |
| uds.flash | 诊断与标定 | null |
| uds.logAnalysis | 离线分析 | null |
| ai | 离线分析 | null |

示例（trace）：

```csharp
registry.Register(new ViewDescriptor(
    "trace", "追踪", WorkspaceDockLayoutBuilder.MainCategory,
    ViewCapability.Online | ViewCapability.ReadOnly,
    ViewInstancePolicy.Multiple, DefaultPlacement.Docked,
    instanceId =>
    {
        var vm = trace.Create(instanceId);
        return new ViewInstance(new TraceView { DataContext = vm }, vm);
    },
    MenuOrder: 10,
    MenuGroup: "实时测量",
    ShortcutText: "Ctrl+1"));
```

其余注册点只追加 `MenuGroup:`（有手势的再加 `ShortcutText:`），不动其他参数。

- [ ] **Step 4: 跑测试确认通过**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Production_Catalog"
```
Expected: 2 passed。

- [ ] **Step 5: 提交（默认跳过）**

仅当用户明确要求提交时执行：

```bash
git add src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewCatalog.cs \
        tests/PeakCan.Host.App.Tests/Workspace/ViewRegistryTests.cs
git commit -m "feat(menu): label every catalog view with a menu group and shortcut"
```

---

### Task 3: ViewModel 暴露菜单分组与统一打开命令

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs`
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs:1109-1121`
- Modify: `docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json`（追加一条 `cmd:OpenView`）
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewMenuTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs`（现有基线下全绿）

**Interfaces:**
- Consumes: Task 2 的 `MenuGroups()`。
- Produces:
  - `public IReadOnlyList<ViewMenuGroup> AppShellViewModel.ViewMenuGroups { get; set; }`（`[ObservableProperty]` 生成）
  - `internal IReadOnlySet<string> AppShellViewModel.KnownViewTypeIds { get; set; }`
  - `public IRelayCommand AppShellViewModel.OpenViewCommand`（参数 `string? viewTypeId`）

- [ ] **Step 1: 写失败测试**

创建 `tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewMenuTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.Tests.ViewModels.Bench;
using PeakCan.Host.App.ViewModels.Xcp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class AppShellViewMenuTests
{
    [Fact]
    public void OpenView_Activates_Floating_View_By_Id()
    {
        var vm = AppShellViewModelTests.NewVm();
        var activated = new List<string>();
        vm.ViewActivated += activated.Add;

        vm.OpenViewCommand.Execute("hil");

        activated.Should().Equal("hil");
    }

    [Fact]
    public void OpenView_Selects_Main_Tab_View()
    {
        var vm = AppShellViewModelTests.NewVm();

        vm.OpenViewCommand.Execute("dbc");

        vm.SelectedMainTabIndex.Should().Be(vm.FindMainTabIndexByViewTypeId("dbc"),
            "主标签视图应复用原来 ShowDbc 的导航语义");
    }

    [Fact]
    public void OpenView_Hidden_Main_Tab_Reports_Status()
    {
        var vm = AppShellViewModelTests.NewVm();
        vm.ShowTraceTab = false;

        vm.OpenViewCommand.Execute("trace");

        vm.StatusMessage.Should().Contain("已隐藏");
        vm.ShowTraceTab.Should().BeFalse("隐藏是用户意图，菜单不得强行恢复");
    }

    [Fact]
    public void OpenView_Record_Toggles_Instead_Of_Activating()
    {
        var vm = AppShellViewModelTests.NewVm();
        var toggles = 0;
        vm.ToggleRecordingPanelRequested += () => toggles++;

        vm.OpenViewCommand.Execute("record");

        toggles.Should().Be(1, "录制菜单项是开/关切换，不是裸激活");
    }

    [Fact]
    public void OpenView_Bench_Without_Vm_Reports_Status()
    {
        var vm = AppShellViewModelTests.NewVm();
        var activated = new List<string>();
        vm.ViewActivated += activated.Add;

        vm.OpenViewCommand.Execute("bench");

        vm.StatusMessage.Should().Contain("台架面板不可用");
        activated.Should().BeEmpty();
    }

    [Fact]
    public void OpenView_Bench_With_Vm_Activates()
    {
        using var bench = new BenchPanelHarness();
        var vm = AppShellViewModelTests.NewVm(benchVm: bench.Vm);
        var activated = new List<string>();
        vm.ViewActivated += activated.Add;

        vm.OpenViewCommand.Execute("bench");

        activated.Should().Equal("bench");
    }

    [Fact]
    public void OpenView_Ecu_Editor_Seeds_And_Activates()
    {
        var vm = AppShellViewModelTests.NewVm();
        var activated = new List<string>();
        vm.ViewActivated += activated.Add;

        vm.OpenViewCommand.Execute("ecu.editor");

        activated.Should().Equal("ecu.editor");
    }

    [Fact]
    public void OpenView_Right_Panel_View_Syncs_Selected_Tab()
    {
        var vm = AppShellViewModelTests.NewVm();

        vm.OpenViewCommand.Execute("send");

        vm.SelectedRightTabIndex.Should().Be(vm.FindRightTabIndexByViewTypeId("send"));
    }

    [Fact]
    public void OpenView_Unknown_Id_Reports_Status()
    {
        var vm = AppShellViewModelTests.NewVm();
        vm.KnownViewTypeIds = new HashSet<string>(StringComparer.Ordinal) { "trace" };

        vm.OpenViewCommand.Execute("does-not-exist");

        vm.StatusMessage.Should().Contain("未知视图");
    }

    [Fact]
    public void OpenView_Empty_Id_Reports_Status()
    {
        var vm = AppShellViewModelTests.NewVm();

        vm.OpenViewCommand.Execute(null);

        vm.StatusMessage.Should().Contain("未知视图");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellViewMenuTests"
```
Expected: 编译失败，`OpenViewCommand` / `KnownViewTypeIds` 不存在。

- [ ] **Step 3: 实现 ViewModel**

在 `ViewSwitchFlow.cs` 顶部（类内）加入：

```csharp
using System.Collections.Generic;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.ViewModels;

[ObservableProperty]
private IReadOnlyList<ViewMenuGroup> _viewMenuGroups = [];

/// <summary>dock 初始化后由壳写入；非空时用于把未知 ID 从静默失败变成状态栏上报。</summary>
internal IReadOnlySet<string> KnownViewTypeIds { get; set; } =
    new HashSet<string>(StringComparer.Ordinal);

/// <summary>
/// 「视图」菜单的统一打开入口。分派规则必须与现有 ShowXxxCommand 等价：
/// 主标签视图走 TrySelectMainTab（保留「已隐藏」提示），右栏视图同步下标，
/// 其余发 ViewActivated。
/// </summary>
[RelayCommand]
private void OpenView(string? viewTypeId)
{
    if (string.IsNullOrWhiteSpace(viewTypeId))
    {
        StatusMessage = "未知视图：<空>";
        return;
    }

    if (KnownViewTypeIds.Count > 0 && !KnownViewTypeIds.Contains(viewTypeId))
    {
        StatusMessage = $"未知视图「{viewTypeId}」";
        return;
    }

    switch (viewTypeId)
    {
        case "record":
            ToggleRecordingPanel();
            return;
        case "ecu.editor":
            _ecuScriptEditorViewModel.SeedIfEmpty(_hilViewModel.EcuScriptPath);
            break;
        case "bench" when _benchPanelViewModel is null:
            StatusMessage = "台架面板不可用：未注入 BenchPanelViewModel";
            return;
    }

    var mainIndex = FindMainTabIndexByViewTypeId(viewTypeId);
    if (mainIndex >= 0)
    {
        TrySelectMainTab(mainIndex);
        return;
    }

    var rightIndex = FindRightTabIndexByViewTypeId(viewTypeId);
    if (rightIndex >= 0)
        SelectedRightTabIndex = rightIndex;

    ViewActivated?.Invoke(viewTypeId);
}
```

同一文件里把现有单视图命令改为委托（复合入口 `ShowSignals`、`ShowUds` 保持原样）：

```csharp
[RelayCommand] private void ShowTrace() => OpenView("trace");
[RelayCommand] private void ShowDbc() => OpenView("dbc");
[RelayCommand] private void ShowSend() => OpenView("send");
[RelayCommand] private void ShowSignalGraphics() => OpenView("signal.graphics");
[RelayCommand] private void ShowStats() => OpenView("stats");
[RelayCommand] private void ShowUdsRoutine() => OpenView("uds.routine");
[RelayCommand] private void ShowUdsFlash() => OpenView("uds.flash");
[RelayCommand] private void ShowUdsLogAnalysis() => OpenView("uds.logAnalysis");
[RelayCommand] private void ShowAiView() => OpenView("ai");
[RelayCommand] private void ShowReplay() => OpenView("replay");
[RelayCommand] private void OpenMultiFrame() => OpenView("multiframe");
[RelayCommand] private void ShowHil() => OpenView("hil");
[RelayCommand] private void ShowBenchPanel() => OpenView("bench");
[RelayCommand] private void ShowTraceViewer() => OpenView("traceviewer");
[RelayCommand] private void ShowEcuScriptEditor() => OpenView("ecu.editor");
```

`ShowTraceViewer` 原有的注释块保留。`ShowEcuScriptEditor` 原来的 `SeedIfEmpty` 调用删除（已移入 `OpenView`）。`ShowBenchPanel` 原来的 null 检查删除（已移入 `OpenView`）。`OnMultiFrameOpenRequested` 改为 `OpenView("multiframe")`。

文件顶部 using 区补：

```csharp
using CommunityToolkit.Mvvm.ComponentModel;
using PeakCan.Host.App.Workspace.Registry;
```

- [ ] **Step 4: 壳初始化时赋值**

`AppShell.xaml.cs` 的 `InitializeDockShell()` 中，`_viewRegistry = ...` 之后：

```csharp
shell.ViewMenuGroups = _viewRegistry.MenuGroups();
shell.KnownViewTypeIds = _viewRegistry.All
    .Select(d => d.ViewTypeId)
    .ToHashSet(StringComparer.Ordinal);
```

- [ ] **Step 5: 登记新入口到基线**

`docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json` 追加一条（放在 `cmd:ShowStats` 附近，保持 cmd 组内顺序）：

```json
{
  "oldEntryId": "cmd:OpenView",
  "sourceEvidence": "ViewSwitchFlow.cs",
  "entryKind": "menu",
  "newLocation": "command:OpenView",
  "ownerSpec": "total",
  "verification": "AppShellViewMenuTests.OpenView_Activates_Floating_View_By_Id",
  "currentLocation": "command:OpenView",
  "migrationStatus": "new"
}
```

- [ ] **Step 6: 跑测试确认通过**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellViewMenuTests"
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EntryBaselineReconciliationTests"
```
Expected: 10 passed；基线测试全绿（`OpenView` 委托不改变任何现有命令的提取结果）。

- [ ] **Step 7: 提交（默认跳过）**

仅当用户明确要求提交时执行：

```bash
git add src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs \
        src/PeakCan.Host.App/AppShell.xaml.cs \
        docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json \
        tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewMenuTests.cs
git commit -m "feat(menu): add catalog-driven OpenView command"
```

---

### Task 4: 视图菜单改为数据绑定

**Files:**
- Modify: `src/PeakCan.Host.App/AppShell.xaml:112-160`
- Modify: `tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs:468-553`
- Create: `tests/PeakCan.Host.App.Tests/Views/AppShellMenuLayoutTests.cs`

**Interfaces:**
- Consumes: Task 3 的 `ViewMenuGroups`、`OpenViewCommand`。
- Produces: 视图菜单不再包含逐视图手写项；入口守卫改为目录覆盖断言。

- [ ] **Step 1: 写失败测试**

创建 `tests/PeakCan.Host.App.Tests/Views/AppShellMenuLayoutTests.cs`：

```csharp
using System.IO;
using System.Xml.Linq;
using FluentAssertions;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

public sealed class AppShellMenuLayoutTests
{
    private static readonly XNamespace P =
        "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    private static XDocument LoadAppShellXaml()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null
               && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;
        var root = dir?.FullName
            ?? throw new DirectoryNotFoundException("找不到 PeakCan.Host.slnx");
        return XDocument.Load(Path.Combine(root, "src", "PeakCan.Host.App", "AppShell.xaml"));
    }

    [Fact]
    public void View_Menu_Is_Generated_From_Catalog()
    {
        var viewMenu = LoadAppShellXaml()
            .Descendants(P + "MenuItem")
            .Single(m => (string?)m.Attribute("Header") == "视图(_V)");

        ((string?)viewMenu.Attribute("ItemsSource"))
            .Should().Be("{Binding ViewMenuGroups}");

        var commands = viewMenu.Descendants(P + "MenuItem")
            .Select(m => (string?)m.Attribute("Command") ?? "")
            .ToList();

        commands.Should().NotContain(c => c.Contains("ShowTraceCommand", StringComparison.Ordinal),
            "视图菜单必须由目录生成，不得回退到手写逐视图项");
        commands.Should().Contain("{Binding ShowUdsCommand}",
            "复合入口不是单个视图，保留手写");
    }

    [Fact]
    public void View_Menu_Keeps_Instance_And_Close_Actions()
    {
        var viewMenu = LoadAppShellXaml()
            .Descendants(P + "MenuItem")
            .Single(m => (string?)m.Attribute("Header") == "视图(_V)");

        var commands = viewMenu.Descendants(P + "MenuItem")
            .Select(m => (string?)m.Attribute("Command") ?? "")
            .ToList();

        commands.Should().Contain("{Binding AddTraceInstanceCommand}");
        commands.Should().Contain("{Binding RemoveActiveTraceInstanceCommand}");
        commands.Should().Contain("{Binding CloseActiveViewCommand}");
    }
}
```

同时修改 `EntryBaselineReconciliationTests.cs`，把 `Every_Catalog_View_Has_A_Menu_Entry_That_Opens_It` 整体替换为：

```csharp
[Fact]
public void Every_Catalog_View_Appears_In_Exactly_One_Generated_Menu_Group()
{
    // §4.1「菜单由目录生成」已落地：不再需要「视图 ID → 手写命令」的映射表。
    // 守卫改为直接验证目录派生的分组覆盖全部视图——目录新增视图却不给分组，
    // 会在这里红，而不是等用户发现菜单里没有入口。
    using var bench = new PeakCan.Host.App.Tests.ViewModels.Bench.BenchPanelHarness();
    var catalog = WorkspaceViewCatalog.Build(
        AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel(), benchVm: bench.Vm),
        aiVm: AppShellViewModelTests.NewAiConversationVm());

    var menuViewIds = catalog.MenuGroups()
        .SelectMany(g => g.Views)
        .Select(d => d.ViewTypeId)
        .ToArray();

    catalog.All.Should().OnlyContain(d => !string.IsNullOrWhiteSpace(d.MenuGroup),
        "生产目录的每个视图都必须有菜单分组");
    menuViewIds.Should().OnlyHaveUniqueItems("一个视图只能出现在一个菜单分组里");
    menuViewIds.Should().BeEquivalentTo(
        catalog.All.Select(d => d.ViewTypeId),
        "视图菜单必须覆盖目录里的每一个视图");
}
```

- [ ] **Step 2: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellMenuLayoutTests"
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Every_Catalog_View_Appears_In_Exactly_One_Generated_Menu_Group"
```
Expected: `AppShellMenuLayoutTests` 的 `View_Menu_Is_Generated_From_Catalog` FAIL（`ItemsSource` 为 null）；目录覆盖测试此时应已 PASS（Task 2 已完成标注）。

- [ ] **Step 3: 替换 XAML 视图菜单**

删除 `AppShell.xaml` 中 `<MenuItem Header="视图(_V)">` 到对应 `</MenuItem>` 之间的全部内容（当前 112-160 行），替换为：

```xml
<MenuItem Header="视图(_V)" ItemsSource="{Binding ViewMenuGroups}">
    <MenuItem.ItemContainerStyle>
        <Style TargetType="MenuItem">
            <Setter Property="Header" Value="{Binding Title}" />
            <Setter Property="ItemsSource" Value="{Binding Views}" />
            <Setter Property="ItemContainerStyle">
                <Setter.Value>
                    <Style TargetType="MenuItem">
                        <Setter Property="Header" Value="{Binding Title}" />
                        <Setter Property="InputGestureText" Value="{Binding ShortcutText}" />
                        <Setter Property="Command"
                                Value="{Binding DataContext.OpenViewCommand,
                                                RelativeSource={RelativeSource AncestorType=Menu}}" />
                        <Setter Property="CommandParameter" Value="{Binding ViewTypeId}" />
                    </Style>
                </Setter.Value>
            </Setter>
        </Style>
    </MenuItem.ItemContainerStyle>
    <Separator />
    <MenuItem Header="新建追踪(_N)" Command="{Binding AddTraceInstanceCommand}" />
    <MenuItem Header="移除追踪(_R)" Command="{Binding RemoveActiveTraceInstanceCommand}" />
    <MenuItem Header="关闭当前视图(_W)" Command="{Binding CloseActiveViewCommand}" />
    <Separator />
    <MenuItem Header="打开诊断组合（会话 + DID + DTC）" Command="{Binding ShowUdsCommand}" />
    <MenuItem Header="打开信号组合（数据 + 曲线）" Command="{Binding ShowSignalsCommand}" />
</MenuItem>
```

注意：`record` 的勾选态不再显示；行为仍是开/关切换（spec §8 的已知取舍）。

- [ ] **Step 4: 跑测试确认通过**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellMenuLayoutTests"
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EntryBaselineReconciliationTests"
```
Expected: 2 passed；基线测试全绿。

- [ ] **Step 5: 提交（默认跳过）**

仅当用户明确要求提交时执行：

```bash
git add src/PeakCan.Host.App/AppShell.xaml \
        tests/PeakCan.Host.App.Tests/Views/AppShellMenuLayoutTests.cs \
        tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs
git commit -m "feat(menu): render the view menu from catalog groups"
```

---

### Task 5: 工具菜单、日志目录与文件菜单收敛

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs`
- Modify: `src/PeakCan.Host.App/AppShell.xaml:63-87`（文件菜单）、`AppShell.xaml:160-164`（在视图菜单之后插入工具菜单）
- Modify: `docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/AppShellMenuActionTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Views/AppShellMenuLayoutTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Views/AppShellShortcutLayoutTests.cs`

**Interfaces:**
- Produces:
  - `internal static bool AppShellViewModel.TryOpenDirectory(string directory, out string? error)`
  - `public IRelayCommand AppShellViewModel.OpenLogDirectoryCommand`

- [ ] **Step 1: 写失败测试**

创建 `tests/PeakCan.Host.App.Tests/ViewModels/AppShellMenuActionTests.cs`：

```csharp
using System.IO;
using FluentAssertions;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class AppShellMenuActionTests
{
    [Fact]
    public void OpenLogDirectory_Reports_Missing_Directory_Without_Throwing()
    {
        var vm = AppShellViewModelTests.NewVm();
        // 只断言命令存在；执行会打开资源管理器，不能跑在测试机上。
        vm.OpenLogDirectoryCommand.Should().NotBeNull();

        var missing = Path.Combine(Path.GetTempPath(), $"pcan-missing-{Guid.NewGuid():N}");
        var opened = AppShellViewModel.TryOpenDirectory(missing, out var error);

        opened.Should().BeFalse();
        error.Should().Contain(missing, "状态消息必须带绝对路径，用户才知道去哪找");
    }
}
```

在 `AppShellMenuLayoutTests.cs` 追加：

```csharp
[Fact]
public void Tools_Menu_Exposes_Settings_And_Log_Directory()
{
    var tools = LoadAppShellXaml()
        .Descendants(P + "MenuItem")
        .Single(m => (string?)m.Attribute("Header") == "工具(_T)");

    var commands = tools.Descendants(P + "MenuItem")
        .Select(m => (string?)m.Attribute("Command") ?? "")
        .ToList();

    commands.Should().Contain("{Binding OpenConnectionSettingsCommand}");
    commands.Should().Contain("{Binding OpenSecOcSettingsCommand}");
    commands.Should().Contain("{Binding OpenLogDirectoryCommand}");
}

[Fact]
public void File_Menu_No_Longer_Owns_Dbc_Import()
{
    var file = LoadAppShellXaml()
        .Descendants(P + "MenuItem")
        .Single(m => (string?)m.Attribute("Header") == "文件(_F)");

    file.Descendants(P + "MenuItem")
        .Select(m => (string?)m.Attribute("Header") ?? "")
        .Should().NotContain(h => h.StartsWith("打开 DBC", StringComparison.Ordinal),
            "DBC 导入已由 DBC 视图承载，文件菜单不再重复");
}
```

在 `AppShellShortcutLayoutTests.cs` 追加：

```csharp
[Fact]
public void Catalog_Shortcut_Texts_Are_Backed_By_KeyBindings()
{
    using var bench = new PeakCan.Host.App.Tests.ViewModels.Bench.BenchPanelHarness();
    var catalog = PeakCan.Host.App.Workspace.Registry.WorkspaceViewCatalog.Build(
        AppShellViewModelTests.NewVm(
            xcpVm: new PeakCan.Host.App.ViewModels.Xcp.XcpViewModel(), benchVm: bench.Vm),
        aiVm: AppShellViewModelTests.NewAiConversationVm());
    var bound = KeyBindings(LoadXaml("src", "PeakCan.Host.App", "AppShell.xaml"))
        .Select(b => (b.Key, b.Modifiers))
        .ToHashSet();

    foreach (var descriptor in catalog.All.Where(d => d.ShortcutText is not null))
    {
        bound.Should().Contain(ParseGestureText(descriptor.ShortcutText!),
            $"视图 '{descriptor.ViewTypeId}' 的菜单宣称 {descriptor.ShortcutText} 可用");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellMenuActionTests|FullyQualifiedName~Tools_Menu|FullyQualifiedName~File_Menu_No_Longer"
```
Expected: 编译失败或断言失败（`OpenLogDirectoryCommand`、工具菜单、DBC 项均不存在）。

- [ ] **Step 3: 实现命令与 XAML**

`ViewSwitchFlow.cs` 追加：

```csharp
using System.Diagnostics;
using System.IO;
using PeakCan.Host.App.Services;

/// <summary>
/// 打开目录并返回是否成功。目录不存在时返回 false 并给出带绝对路径的错误——
/// 不弹资源管理器、不抛异常，调用方负责写状态栏。
/// </summary>
internal static bool TryOpenDirectory(string directory, out string? error)
{
    if (!Directory.Exists(directory))
    {
        error = $"日志目录不存在：{directory}";
        return false;
    }

    try
    {
        Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        error = null;
        return true;
    }
    catch (Exception ex)
    {
        error = $"无法打开日志目录：{ex.Message}";
        return false;
    }
}

[RelayCommand]
private void OpenLogDirectory()
{
    if (!TryOpenDirectory(AppLogPaths.LogDirectory, out var error))
        StatusMessage = error!;
}
```

`AppShell.xaml` 文件菜单删除这一行：

```xml
<MenuItem Header="打开 DBC(_D)..." Command="{Binding OpenDbcCommand}" />
```

在「窗口」菜单之前插入：

```xml
<MenuItem Header="工具(_T)">
    <MenuItem Header="连接设置(_C)..." Command="{Binding OpenConnectionSettingsCommand}" />
    <MenuItem Header="SecOC 设置(_O)..." Command="{Binding OpenSecOcSettingsCommand}" />
    <Separator />
    <MenuItem Header="打开日志目录(_L)" Command="{Binding OpenLogDirectoryCommand}" />
</MenuItem>
```

- [ ] **Step 4: 登记新入口到基线**

在 `entry-map.json` 追加：

```json
{
  "oldEntryId": "cmd:OpenLogDirectory",
  "sourceEvidence": "AppShell.xaml",
  "entryKind": "menu",
  "newLocation": "command:OpenLogDirectory",
  "ownerSpec": "total",
  "verification": "AppShellMenuActionTests.OpenLogDirectory_Reports_Missing_Directory_Without_Throwing",
  "currentLocation": "command:OpenLogDirectory",
  "migrationStatus": "new"
}
```

- [ ] **Step 5: 跑测试确认通过**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellMenuActionTests"
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellMenuLayoutTests"
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellShortcutLayoutTests"
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EntryBaselineReconciliationTests"
```
Expected: 全部 PASS。

- [ ] **Step 6: 提交（默认跳过）**

仅当用户明确要求提交时执行：

```bash
git add src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs \
        src/PeakCan.Host.App/AppShell.xaml \
        docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json \
        tests/PeakCan.Host.App.Tests/ViewModels/AppShellMenuActionTests.cs \
        tests/PeakCan.Host.App.Tests/Views/AppShellMenuLayoutTests.cs \
        tests/PeakCan.Host.App.Tests/Views/AppShellShortcutLayoutTests.cs
git commit -m "feat(menu): add tools menu and retire the DBC menu import"
```

---

### Task 6: 定向回归与运行时冒烟

**Files:**
- Test only; no production changes.

**Interfaces:**
- Consumes: Tasks 1-5 的全部产物。

- [ ] **Step 1: 跑菜单相关定向测试**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ViewMenuGroupTests|FullyQualifiedName~Production_Catalog|FullyQualifiedName~AppShellViewMenuTests|FullyQualifiedName~AppShellMenuActionTests|FullyQualifiedName~AppShellMenuLayoutTests"
```
Expected: 全部 PASS。

- [ ] **Step 2: 跑受影响的既有测试文件**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EntryBaselineReconciliationTests"
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellShortcutLayoutTests"
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ViewRegistryTests"
```
Expected: 全部 PASS。若失败，贴输出并修复，不得跳过。

- [ ] **Step 3: 确认没有遗漏的视图菜单手写项**

Run:
```bash
rg -n "ShowTraceCommand|ShowDbcCommand|ShowReplayCommand" src/PeakCan.Host.App/AppShell.xaml
```
Expected: 只在 `KeyBindings` 区出现，不再出现在 `MenuItem` 上。

- [ ] **Step 4: 提交（默认跳过）**

仅当用户明确要求提交时执行；本任务通常无代码变更，无需提交。

---

## Execution Corrections

执行后与计划原文不同的地方（均已在 SDD ledger 留下 ruling）：

1. **入口提取器不读 `[RelayCommand]`。** `ShellEntryExtractor` 只读 XAML 绑定和 `WindowKey.*`；手写菜单删除后，17 条 `cmd:` 记录的来源消失。处理：按既有 `window:Uds` 先例标 `sourceRetired: true`，新增 `cmd:OpenViewCommand` / `cmd:OpenLogDirectory` 两条 `new`；条数 96 → 98，`new` 8 → 10。
2. **WPF 禁止 `ItemsSource` 与手写子项共存。** `视图` 菜单改为纯目录；实例操作与复合入口移到 `工作区`，显示偏好移到 `工具`。见 spec §4.3。
3. **`script` 需要特例。** Floating 视图在索引已选中时赋值同值不发通知，`OpenView` 必须无条件补发 `ViewActivated`；`ShowScript` 改为委托 `OpenView`。
4. **`signal.data` 不再显示 `Ctrl+Shift+2`。** 该键是「数据+曲线」复合入口，不是单项手势。
5. **复审修复**：补了菜单绑定反射守卫与 `ViewMenuGroups` 非空冒烟测试；隐藏标签提示改为「工具 → 主标签」；删除文件菜单顶部残留 Separator；`OpenDbc` 命令保留但注释明确菜单入口已退役。

## Self-Review

**1. Spec coverage**

| Spec 条目 | 任务 |
|---|---|
| §4 顶层 5 菜单 | Task 4（视图）、Task 5（工具）、文件/工作区/窗口保持不变 |
| §4.1 删除「打开 DBC…」 | Task 5 |
| §4.3 视图分组 + 底部动作 | Task 2（分组）、Task 4（XAML） |
| §4.4 工具菜单 + 日志目录 | Task 5 |
| §5.1 `MenuGroup` / `ShortcutText` | Task 1 |
| §5.2 `MenuGroups()` | Task 1 |
| §5.3 `OpenView` 与特例 | Task 3 |
| §5.4 数据绑定 | Task 3（VM）、Task 4（XAML） |
| §6 既有测试迁移 | Task 4、Task 5 |
| §7 测试计划 | Tasks 1-5 全覆盖 |
| §8 风险对策 | Task 4（XAML 守卫）、Task 3（逐视图行为）、Task 2（分组守卫） |

无遗漏。

**2. Placeholder scan**

无 TBD / TODO / “类似 Task N” / 无代码的步骤。所有步骤含具体代码或命令。

**3. Type consistency**

- `ViewMenuGroup(string Title, IReadOnlyList<ViewDescriptor> Views)`：Task 1 定义，Task 3/4 使用一致。
- `MenuGroups()`：Task 1 定义，Task 2/3 调用一致。
- `OpenViewCommand`、`KnownViewTypeIds`、`ViewMenuGroups`：Task 3 定义，Task 4/5 使用一致。
- `TryOpenDirectory(string, out string?)`：Task 5 测试与实现签名一致。

**4. Review Focus**

6 条全部有对应测试，见 Review Focus 表。
