# 工作台 §12.2 第 1 批：视图目录 + 停靠壳接入 AppShell 实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 建立稳定的视图目录（`viewTypeId` → View/VM 工厂），把导航从绝对 Tab 下标改为按稳定 ID 解析，并把 `AppShell` 的主区域与右栏换成可停靠骨架，同时保住全部既有快捷键、可见性偏好和布局持久化语义。

**Architecture:** 四层。第一层是纯数据视图目录（无 WPF 依赖），作为入口唯一来源。第二层是实例控制器：持有 `NotCreated/Visible/Hidden/Removed/Failed` 状态机，负责「解析 → Materialize → 激活」顺序与关闭动作组合。第三层是 `IWorkspaceDockHost` 契约扩展（`Activate`/`IsAttached`/`SetVisible`）与 AvalonDock 适配器。第四层是 `AppShell` 换壳 + 布局快照回写。**关键更正**：承载库的当前布局树是运行时真相，`DockModel` 只是快照；保存前必须从真实布局回写。

**Tech Stack:** .NET 10 / WPF / C# 13 / xUnit + FluentAssertions / Dirkster.AvalonDock 5.1.0（Ms-PL）/ CommunityToolkit.Mvvm

**Spec:** `docs/superpowers/specs/2026-11-29-canoe-workspace-design.md`（第 2 轮评审后修订版：§4.1 视图目录、§4.2 停靠控制器、§5.1 标识与实例状态机、§5.2 解析→Materialize→激活、§5.3 布局真相与 DPI、§5.4 关闭两层语义、§8.3a 批次边界、§9.4 入口映射、§12.2 第 1 批、§13.1 自动测试）

> **本计划是第 2 版。** 第 1 版经两路 spec 评审发现 18 条缺陷（Critical 7），已整体重写。主要变更：
> - 新增 Task 5「实例控制器 + 生命周期状态机」（原计划缺此层，导致 A3/A6）
> - 新增 Task 9「AvalonDock → DockModel 回写」（原计划完全没有，导致 A5 静默丢布局）
> - 关闭语义改为「去向 + 修饰动作」两层（原为单值枚举，导致 A1）
> - Trace 改按 `Single` 注册（原为假 `Multiple`，导致 A2）
> - Signal 的 ID 直接用 `signal.data`（原为 `signal`，与基线冲突，导致 B1）
> - 入口基线新增 `currentLocation`/`migrationStatus`，不改名 `newLocation`（导致 B7）
> - 明确本批**不做** workspace 文件，布局继续用 `LayoutStateDto` 快照（导致 B2/B5）

## Global Constraints

- **提交纪律**：每个任务的「Commit」步骤**仅在用户明确授权提交时执行**。未授权时把改动留在工作区，并在 SDD 台账记录 `未提交`。不得自行 commit/push。
- **只跑定向测试**：禁止全量 `dotnet test`。每个任务只跑本任务列出的 `--filter`。用户曾因跑全量测试发火。
- **TDD**：每个任务先写失败测试（RED），跑出预期失败，再写最小实现（GREEN）。测试必须「去掉修复就变红」，不得写空转断言。
- **注释语言**：面向用户/业务逻辑用中文；技术 API、外部接口、协议字段用英文。
- **不许静默降级**：异常要么处理，要么显式上报，禁止 `catch { }` 吞掉。
- **架构守卫**：AvalonDock 类型允许出现在 `PeakCan.Host.App`（根命名空间，`AppShell` 是 UI 组合根）与 `Workspace.Wpf`；**禁止**出现在 `ViewModels`、`Services`、`Views`、`Workspace` 的非 Wpf 子命名空间。`AvalonDockIsolationTests` 需按此白名单更新（Task 7）。
- **不得重建实例**：`viewInstanceId` 在 Attach/Detach/Reattach 往返后，View 与 ViewModel 必须满足 `ReferenceEquals`（§5.3）。
- **不引入上帝类**：目录、实例控制器、停靠宿主、布局回写各自独立；不得把职责合并回 `AppShellViewModel`。
- **第 1 批不迁移领域行为**：只验收通用外壳。Trace 过滤/滚动、Signal 绘图、Replay 游标等仍由后续批次负责（§12.2）。
- **本批不做 workspace 文件**：布局持久化继续用 `LayoutStateDto` + 新增 `dockLayout` 字段。**不得在任何汇报中把本批说成「§8 已实现」**（§8.3a）。
- **布局真相**：承载库当前树是真相，`DockModel` 是快照。保存前必须回写（§5.3）。只序列化旧快照等于静默丢用户拖动。

## Review Focus

1. **首次激活是否在 Materialize 之前** —— 若 `Activate` 先于 `Attach`，承载库对未知 id 抛异常，应用启动即崩。§5.2 要求「解析 → Materialize → 激活」三步不可颠倒。对应 Task 5 的 `Activate_On_NotCreated_Instance_Materializes_First`。
2. **用户拖动后重启是否丢布局** —— 若只序列化 `DockModel` 而不从真实布局回写，用户每次拖动都在重启后消失。§5.3 明确这是静默数据丢失。对应 Task 9 的 `Capture_Reflects_Current_Leaf_Order_Not_Stale_Model`。
3. **Ctrl+1..5 在换壳后是否仍指向原视图** —— 用户按 Ctrl+3 期待「回放」，若索引与视图解耦后漂移会静默跳错页。§4.1 要求按稳定 ID 解析。对应 Task 3 的 `Show_Commands_Still_Land_On_The_Same_Tabs`。
4. **隐藏视图唤回是否复用旧实例** —— `ShowTraceTab=false` 是折叠（索引不变）；若换壳后变成移除，用户 Ctrl+1 得到「视图不存在」，且重建会丢状态。§5.1 要求 `Hidden` 保留实例。对应 Task 5 的 `Hidden_View_Reactivate_Reuses_Same_Instance`。
5. **懒加载是否退化为启动即建** —— `ScriptView` 含 WebView2，启动即建全部 8 个视图会有可感知延迟，且在无 WebView2 Runtime 的测试环境崩溃。对应 Task 5 的 `Only_First_View_Is_Materialized_On_Startup`。
6. **旧右栏宽度是否被丢弃** —— 现有 `RightPanelColumn.Width` 是 `GridSplitter` 列宽；换壳后该列消失。若写 0 或丢弃，用户调过的宽度每次重启都丢。§8.4 要求映射为分隔比例。对应 Task 10 的 `Legacy_Right_Panel_Width_Becomes_Split_Ratio`。

---

## 文件结构

**新建**

| 文件 | 职责 |
|---|---|
| `src/PeakCan.Host.App/Workspace/Registry/ViewDescriptor.cs` | 视图描述（类型 ID、能力、实例策略、工厂） |
| `src/PeakCan.Host.App/Workspace/Registry/ViewClosePolicy.cs` | 关闭语义：去向 + 修饰动作，两层建模 |
| `src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewRegistry.cs` | 注册表：注册、查询、按类别分组、菜单项 |
| `src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewCatalog.cs` | 把 AppShell 现有视图装配成目录（全应用唯一注册点） |
| `src/PeakCan.Host.App/Workspace/Docking/ViewInstanceState.cs` | 实例状态枚举 |
| `src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs` | 实例控制器：状态机、Materialize、激活顺序、关闭动作编排 |
| `src/PeakCan.Host.App/Workspace/Wpf/WorkspaceDockLayoutBuilder.cs` | 目录默认放置 → `DockModel` 初始树 |
| `src/PeakCan.Host.App/Workspace/Wpf/AvalonDockLayoutSnapshot.cs` | 从 AvalonDock 真实布局回写 `DockModel`（布局真相捕获） |
| `src/PeakCan.Host.App/Workspace/Wpf/LegacyLayoutMigration.cs` | 旧右栏宽度 → 分隔比例 |
| `tests/PeakCan.Host.App.Tests/Workspace/ViewRegistryTests.cs` | 目录契约 |
| `tests/PeakCan.Host.App.Tests/Workspace/ViewClosePolicyTests.cs` | 关闭语义两层建模 |
| `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceViewControllerTests.cs` | 状态机与激活顺序 |
| `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceDockLayoutBuilderTests.cs` | 默认布局树 |
| `tests/PeakCan.Host.App.Tests/Workspace/AvalonDockHostApplyModelTests.cs` | 骨架构建 |
| `tests/PeakCan.Host.App.Tests/Workspace/AvalonDockLayoutSnapshotTests.cs` | 回写正确性 |
| `tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs` | XAML 结构断言 |

**修改**

| 文件 | 改动 |
|---|---|
| `src/PeakCan.Host.App/ViewModels/TabSpec.cs` | 加 `ViewTypeId` 属性 |
| `src/PeakCan.Host.App/ViewModels/AppShellViewModel.cs` | MainTabs/RightTabs 带 viewTypeId；加只读 VM 属性 |
| `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewLayoutFlow.partial.cs` | `FindMainTabIndexByViewTypeId`、`FindRightTabIndexByViewTypeId`、`TryNavigate`、可见性桥接 |
| `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs` | 导航改走 ID 查找 |
| `src/PeakCan.Host.App/Workspace/Wpf/IWorkspaceDockHost.cs` | 加 `Activate`、`IsAttached`、`SetVisible` |
| `src/PeakCan.Host.App/Workspace/Wpf/InMemoryWorkspaceDockHost.cs` | 实现新契约成员 |
| `src/PeakCan.Host.App/Workspace/Wpf/AvalonDockWorkspaceHost.cs` | 实现新契约成员 + `ApplyModel` + `Manager` 暴露 |
| `src/PeakCan.Host.App/Workspace/Docking/DockModel.cs` | 加 `ReplaceRoot` |
| `src/PeakCan.Host.App/Services/Ui/LayoutStateStore.cs` | `LayoutStateDto` 追加 `DockLayoutJson` |
| `src/PeakCan.Host.App/Workspace/EntryBaseline/EntryBaselineStore.cs` | 解析 `currentLocation`/`migrationStatus` |
| `src/PeakCan.Host.App/AppShell.xaml` | 两个 `TabControl` → 一个 `DockingManager` |
| `src/PeakCan.Host.App/AppShell.xaml.cs` | 保存/恢复改走停靠树 + 回写 |
| `tests/PeakCan.Host.App.Tests/Architecture/AvalonDockIsolationTests.cs` | 白名单加根命名空间 `AppShell` |
| `docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json` | 加 `currentLocation`/`migrationStatus`，对齐真实 ID |
| `tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs` | 覆盖性校验 |

---

### Task 1: 视图目录（纯数据层）

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Registry/ViewDescriptor.cs`
- Create: `src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewRegistry.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/ViewRegistryTests.cs`

**Interfaces:**
- Consumes: 无（纯数据，不依赖 WPF 与 AppShell）
- Produces:
  - `[Flags] enum ViewCapability { None = 0, Online = 1, Offline = 2, ReadOnly = 4, Write = 8 }`
  - `enum ViewInstancePolicy { Single, Multiple }`
  - `enum DefaultPlacement { Docked, Floating }`
  - `sealed record ViewInstance(object View, object ViewModel)`
  - `sealed record ViewDescriptor(string ViewTypeId, string Title, string Category, ViewCapability Capabilities, ViewInstancePolicy InstancePolicy, DefaultPlacement DefaultPlacement, Func<ViewInstance> Factory, int MenuOrder = 0)`
  - `sealed class WorkspaceViewRegistry`：`Register(ViewDescriptor)`、`TryGet(string, out ViewDescriptor?)`、`IReadOnlyList<ViewDescriptor> All`、`ByCategory(string)`、`MenuItems()`

  > **关闭策略不在这里**，而是 Task 2 的独立类型。理由见 Task 2。

- [ ] **Step 1: 写失败测试**

```csharp
// tests/PeakCan.Host.App.Tests/Workspace/ViewRegistryTests.cs
using FluentAssertions;
using PeakCan.Host.App.Workspace.Registry;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class ViewRegistryTests
{
    private static ViewDescriptor Descriptor(string id, string category = "main", int order = 0) =>
        new(id, $"标题-{id}", category,
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            () => new ViewInstance(new object(), new object()),
            MenuOrder: order);

    [Fact]
    public void Register_Then_TryGet_Returns_Same_Descriptor()
    {
        var registry = new WorkspaceViewRegistry();
        var descriptor = Descriptor("trace");

        registry.Register(descriptor);

        registry.TryGet("trace", out var found).Should().BeTrue();
        found.Should().BeSameAs(descriptor);
    }

    [Fact]
    public void TryGet_Unknown_Id_Returns_False_Without_Throwing()
    {
        var registry = new WorkspaceViewRegistry();

        registry.TryGet("nope", out var found).Should().BeFalse();
        found.Should().BeNull();
    }

    [Fact]
    public void Register_Duplicate_Id_Throws()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(Descriptor("trace"));

        var act = () => registry.Register(Descriptor("trace"));

        act.Should().Throw<InvalidOperationException>().WithMessage("*trace*");
    }

    [Fact]
    public void MenuItems_Are_Ordered_By_MenuOrder()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(Descriptor("c", order: 30));
        registry.Register(Descriptor("a", order: 10));
        registry.Register(Descriptor("b", order: 20));

        registry.MenuItems().Select(d => d.ViewTypeId).Should().Equal("a", "b", "c");
    }

    [Fact]
    public void ByCategory_Returns_Only_That_Category()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(Descriptor("trace", category: "main"));
        registry.Register(Descriptor("send", category: "right"));

        registry.ByCategory("right").Select(d => d.ViewTypeId).Should().Equal("send");
    }

    [Fact]
    public void Factory_Is_Not_Invoked_Until_Called()
    {
        var calls = 0;
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "trace", "追踪", "main", ViewCapability.None,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            () => { calls++; return new ViewInstance(new object(), new object()); }));

        registry.TryGet("trace", out var descriptor);
        calls.Should().Be(0, "目录只描述工厂，不得在注册或查询时创建视图（懒加载前提）");

        _ = descriptor!.Factory();
        calls.Should().Be(1);
    }
}
```

- [ ] **Step 2: 跑测试确认 RED**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ViewRegistryTests"
```
Expected: 编译失败（`WorkspaceViewRegistry` 不存在）。

- [ ] **Step 3: 实现**

```csharp
// src/PeakCan.Host.App/Workspace/Registry/ViewDescriptor.cs
namespace PeakCan.Host.App.Workspace.Registry;

/// <summary>视图能力声明（§4.1）。用于菜单过滤与写操作守卫分派。</summary>
[Flags]
public enum ViewCapability
{
    None = 0,
    /// <summary>需要实时连接。</summary>
    Online = 1,
    /// <summary>可处理离线资源。</summary>
    Offline = 2,
    /// <summary>不写总线/ECU。</summary>
    ReadOnly = 4,
    /// <summary>可能写总线/ECU，需按上下文守卫。</summary>
    Write = 8,
}

/// <summary>单实例还是允许多实例（§5.1）。</summary>
public enum ViewInstancePolicy
{
    Single,
    Multiple,
}

/// <summary>默认承载方式（§9.3）。</summary>
public enum DefaultPlacement
{
    Docked,
    Floating,
}

/// <summary>工厂产出的视图与 ViewModel 对。</summary>
public sealed record ViewInstance(object View, object ViewModel);

/// <summary>
/// 视图描述（§4.1）。目录是唯一入口来源——菜单、快捷键、布局预设都从这里派生。
/// <para>
/// 刻意**不**包含关闭策略：关闭语义是「去向 + 修饰动作」两层（见 <c>ViewClosePolicy</c>），
/// 塞进这个 record 会退化成单值枚举，无法表达 "Remove + DomainStop + Confirm"。
/// </para>
/// </summary>
public sealed record ViewDescriptor(
    string ViewTypeId,
    string Title,
    string Category,
    ViewCapability Capabilities,
    ViewInstancePolicy InstancePolicy,
    DefaultPlacement DefaultPlacement,
    Func<ViewInstance> Factory,
    int MenuOrder = 0);
```

```csharp
// src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewRegistry.cs
namespace PeakCan.Host.App.Workspace.Registry;

/// <summary>视图目录（§4.1）。注册一次、只读查询；不得在查询时创建视图。</summary>
public sealed class WorkspaceViewRegistry
{
    private readonly Dictionary<string, ViewDescriptor> _byId = new(StringComparer.Ordinal);

    public IReadOnlyList<ViewDescriptor> All => _byId.Values.ToList();

    public void Register(ViewDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.ViewTypeId);

        if (!_byId.TryAdd(descriptor.ViewTypeId, descriptor))
        {
            throw new InvalidOperationException(
                $"view type '{descriptor.ViewTypeId}' is already registered; " +
                "目录是唯一入口来源，重复注册会让菜单出现两个同 ID 项");
        }
    }

    public bool TryGet(string viewTypeId, out ViewDescriptor? descriptor)
        => _byId.TryGetValue(viewTypeId, out descriptor);

    public IReadOnlyList<ViewDescriptor> ByCategory(string category)
        => _byId.Values.Where(d => d.Category == category).OrderBy(d => d.MenuOrder).ToList();

    /// <summary>「窗口」菜单项：按 <see cref="ViewDescriptor.MenuOrder"/> 排序。</summary>
    public IReadOnlyList<ViewDescriptor> MenuItems()
        => _byId.Values.OrderBy(d => d.MenuOrder).ThenBy(d => d.ViewTypeId, StringComparer.Ordinal).ToList();
}
```

- [ ] **Step 4: 跑测试确认 GREEN**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ViewRegistryTests"
```
Expected: 6 passed。

- [ ] **Step 5: 提交（仅当用户授权）**

```bash
git add src/PeakCan.Host.App/Workspace/Registry/ tests/PeakCan.Host.App.Tests/Workspace/ViewRegistryTests.cs
git commit -m "feat(workspace): add view registry as single entry source"
```

---

### Task 2: 关闭语义（去向 + 修饰动作两层）

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Registry/ViewClosePolicy.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/ViewClosePolicyTests.cs`

**Interfaces:**
- Consumes: 无
- Produces:
  - `enum CloseDestination { Hide, Remove }`
  - `[Flags] enum CloseModifier { None = 0, Confirm = 1, DomainStop = 2 }`
  - `sealed record ViewClosePolicy(CloseDestination Destination, CloseModifier Modifiers = CloseModifier.None)`，含静态工厂 `Hide()`、`Remove()`、`RemoveWithStop()`、`RemoveWithStopAndConfirm()`

> **为什么单独一个任务**：评审 A1 指出第 1 版把关闭策略压成 `enum ViewClosePolicy { Hide, Deactivate, DomainStop, Confirm }`，直接违反 §5.4「可组合动作，而不是四选一标签」。真实需求是 Replay = `Remove + DomainStop + Confirm`——四选一表达不了。

- [ ] **Step 1: 写失败测试**

```csharp
// tests/PeakCan.Host.App.Tests/Workspace/ViewClosePolicyTests.cs
using FluentAssertions;
using PeakCan.Host.App.Workspace.Registry;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class ViewClosePolicyTests
{
    [Fact]
    public void Hide_Policy_Has_No_Modifiers()
    {
        var policy = ViewClosePolicy.Hide();

        policy.Destination.Should().Be(CloseDestination.Hide);
        policy.Modifiers.Should().Be(CloseModifier.None);
    }

    [Fact]
    public void RemoveWithStop_Keeps_Both_Semantics()
    {
        // §5.4 的核心：Replay 既要移除又要停领域任务，单值枚举表达不了这个组合。
        var policy = ViewClosePolicy.RemoveWithStop();

        policy.Destination.Should().Be(CloseDestination.Remove);
        policy.Modifiers.Should().HaveFlag(CloseModifier.DomainStop);
        policy.Modifiers.Should().NotHaveFlag(CloseModifier.Confirm);
    }

    [Fact]
    public void RemoveWithStopAndConfirm_Has_Both_Modifiers()
    {
        var policy = ViewClosePolicy.RemoveWithStopAndConfirm();

        policy.Destination.Should().Be(CloseDestination.Remove);
        policy.Modifiers.Should().HaveFlag(CloseModifier.DomainStop);
        policy.Modifiers.Should().HaveFlag(CloseModifier.Confirm);
    }

    [Fact]
    public void Hide_And_Remove_Are_Distinct_Destinations()
    {
        ViewClosePolicy.Hide().Destination
            .Should().NotBe(ViewClosePolicy.Remove().Destination);
    }

    [Fact]
    public void Confirm_Cancellation_Is_Representable_As_No_Op()
    {
        var policy = ViewClosePolicy.RemoveWithStopAndConfirm();
        policy.Modifiers.Should().HaveFlag(CloseModifier.Confirm,
            "取消确认必须能回到'什么都没发生'，所以 Confirm 是前置修饰而不是终态");
    }
}
```

- [ ] **Step 2: 跑测试确认 RED**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ViewClosePolicyTests"
```
Expected: 编译失败（`ViewClosePolicy` 不存在）。

- [ ] **Step 3: 实现**

```csharp
// src/PeakCan.Host.App/Workspace/Registry/ViewClosePolicy.cs
namespace PeakCan.Host.App.Workspace.Registry;

/// <summary>关闭后的去向（§5.4 第一层）。二选一。</summary>
public enum CloseDestination
{
    /// <summary>仅从承载树折叠，保留实例与后台任务，可唤回。</summary>
    Hide,
    /// <summary>从工作区移除。是否释放 View/VM 由修饰动作决定。</summary>
    Remove,
}

/// <summary>关闭前的修饰动作（§5.4 第二层）。可独立开关、可组合。</summary>
[Flags]
public enum CloseModifier
{
    None = 0,
    /// <summary>存在刷写/未保存脚本/运行任务时先确认。取消则无副作用。</summary>
    Confirm = 1,
    /// <summary>执行领域既有停止规则（如 Bench 停发并清武装）。</summary>
    DomainStop = 2,
}

/// <summary>
/// 关闭语义（§5.4）：去向 + 修饰动作，两层建模。
/// <para>
/// 不得压成单值枚举——"移除且先确认再停领域任务"这类真实组合（Replay）无法表达。
/// </para>
/// </summary>
public sealed record ViewClosePolicy(CloseDestination Destination, CloseModifier Modifiers = CloseModifier.None)
{
    public static ViewClosePolicy Hide() => new(CloseDestination.Hide);

    public static ViewClosePolicy Remove() => new(CloseDestination.Remove);

    public static ViewClosePolicy RemoveWithStop() => new(CloseDestination.Remove, CloseModifier.DomainStop);

    public static ViewClosePolicy RemoveWithStopAndConfirm()
        => new(CloseDestination.Remove, CloseModifier.DomainStop | CloseModifier.Confirm);
}
```

- [ ] **Step 4: 跑测试确认 GREEN**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ViewClosePolicyTests"
```
Expected: 5 passed。

- [ ] **Step 5: 提交（仅当用户授权）**

```bash
git add src/PeakCan.Host.App/Workspace/Registry/ViewClosePolicy.cs tests/PeakCan.Host.App.Tests/Workspace/ViewClosePolicyTests.cs
git commit -m "feat(workspace): model close semantics as destination plus modifiers"
```

---

### Task 3: TabSpec 携带 viewTypeId，导航改按稳定 ID

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/TabSpec.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewLayoutFlow.partial.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewLayoutTests.cs`（追加）

**Interfaces:**
- Consumes: 无
- Produces:
  - `TabSpec.ViewTypeId`（`string`）
  - `AppShellViewModel.FindMainTabIndexByViewTypeId(string): int`（`internal`，找不到返回 -1）
  - `AppShellViewModel.FindRightTabIndexByViewTypeId(string): int`（`internal`）
  - `AppShellViewModel.TryNavigate(string): bool`（`internal`）

- [ ] **Step 1: 写失败测试**

```csharp
// 追加到 tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewLayoutTests.cs
    [Fact]
    public void Main_Tabs_Carry_Stable_View_Type_Ids()
    {
        var vm = AppShellViewModelTests.NewVm();

        vm.MainTabs.Select(t => t.ViewTypeId)
            .Should().StartWith(new[] { "trace", "dbc", "replay", "script" },
                "主区域前四项的稳定 ID 是快捷键与入口基线的共同依据（§4.1）");
    }

    [Fact]
    public void Right_Tabs_Carry_Stable_View_Type_Ids()
    {
        var vm = AppShellViewModelTests.NewVm();

        vm.RightTabs.Select(t => t.ViewTypeId).Should().Equal("send", "signal.data", "stats");
    }

    [Fact]
    public void TryNavigate_Finds_Tab_By_Id_Not_Index()
    {
        var vm = AppShellViewModelTests.NewVm();

        vm.TryNavigate("replay").Should().BeTrue();
        vm.SelectedMainTabIndex.Should().Be(
            vm.FindMainTabIndexByViewTypeId("replay"),
            "按 ID 导航必须落在该 ID 对应的下标上，而不是写死的常量");
    }

    [Fact]
    public void TryNavigate_Unknown_Id_Returns_False_And_Reports_Status()
    {
        var vm = AppShellViewModelTests.NewVm();
        var before = vm.SelectedMainTabIndex;

        vm.TryNavigate("no-such-view").Should().BeFalse();
        vm.SelectedMainTabIndex.Should().Be(before, "未知 ID 不得改变当前选中项");
        vm.StatusMessage.Should().Contain("no-such-view", "用户要看到是哪个 ID 没找到");
    }

    [Fact]
    public void Show_Commands_Still_Land_On_The_Same_Tabs()
    {
        // Review Focus #3：换壳后 Ctrl+1..5 必须仍指向原视图。
        var vm = AppShellViewModelTests.NewVm();

        vm.ShowTraceCommand.Execute(null);
        vm.MainTabs[vm.SelectedMainTabIndex].ViewTypeId.Should().Be("trace");

        vm.ShowReplayCommand.Execute(null);
        vm.MainTabs[vm.SelectedMainTabIndex].ViewTypeId.Should().Be("replay");

        vm.ShowScriptCommand.Execute(null);
        vm.MainTabs[vm.SelectedMainTabIndex].ViewTypeId.Should().Be("script");
    }
```

- [ ] **Step 2: 跑测试确认 RED**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellViewLayoutTests"
```
Expected: 编译失败（`TabSpec.ViewTypeId` 不存在）。

- [ ] **Step 3: 实现**

先读 `src/PeakCan.Host.App/ViewModels/TabSpec.cs` 确认现有构造参数，然后加属性与参数：

```csharp
// src/PeakCan.Host.App/ViewModels/TabSpec.cs —— 追加属性
    /// <summary>
    /// 稳定视图类型 ID（§4.1）。快捷键、入口基线、目录都以它为准，不得用下标。
    /// </summary>
    public string ViewTypeId { get; }
```

构造器追加可选参数 `string viewTypeId = ""`（放在既有参数之后，不破坏现有调用点），并在体内赋值。

然后改 `AppShellViewModel.cs` 的 MainTabs/RightTabs 构造：

```csharp
// 主区域
new("追踪", () => new TraceView { DataContext = _traceViewModel }, key: "T", viewTypeId: "trace"),
new("DBC",  () => new DbcView  { DataContext = _dbcViewModel  }, key: "D", viewTypeId: "dbc"),
new("回放", () => new ReplayView { DataContext = _replayViewModel }, key: "R", viewTypeId: "replay"),
new("脚本", () => new ScriptView { DataContext = _scriptViewModel }, key: "S", viewTypeId: "script"),
// XCP 条件追加处：viewTypeId: "xcp.realtime"

// 右栏
new("发送", () => new SendView   { DataContext = _sendViewModel   }, viewTypeId: "send"),
new("信号", () => new SignalView { DataContext = _signalViewModel }, viewTypeId: "signal.data"),
new("统计", () => new StatsView  { DataContext = _statsViewModel  }, viewTypeId: "stats"),
```

> **注意**：`signal.data` 而非 `signal`。基线里三条记录已是 `signal.data`，本批直接用最终 ID 可避免改两次（评审 B1、子 spec §3.1 过渡期约定）。

`ViewLayoutFlow.partial.cs` 追加：

```csharp
    /// <summary>按稳定视图 ID 找主标签下标；找不到返回 -1。</summary>
    internal int FindMainTabIndexByViewTypeId(string viewTypeId)
    {
        for (var i = 0; i < MainTabs.Count; i++)
        {
            if (string.Equals(MainTabs[i].ViewTypeId, viewTypeId, StringComparison.Ordinal)) return i;
        }
        return -1;
    }

    /// <summary>按稳定视图 ID 找右栏下标；找不到返回 -1。</summary>
    internal int FindRightTabIndexByViewTypeId(string viewTypeId)
    {
        for (var i = 0; i < RightTabs.Count; i++)
        {
            if (string.Equals(RightTabs[i].ViewTypeId, viewTypeId, StringComparison.Ordinal)) return i;
        }
        return -1;
    }

    /// <summary>
    /// §4.1：快捷键与菜单按稳定 ID 唤回视图。索引解析保留为内部实现细节——
    /// 调用方不得再按下标导航，否则插标签时会静默跳错页。
    /// </summary>
    internal bool TryNavigate(string viewTypeId)
    {
        var index = FindMainTabIndexByViewTypeId(viewTypeId);
        if (index < 0)
        {
            StatusMessage = $"未知视图「{viewTypeId}」";
            return false;
        }
        return TrySelectMainTab(index);
    }
```

`ViewSwitchFlow.cs` 改导航（命令名不变——`AppShellShortcutLayoutTests` 钉死了 19 条命令名）：

```csharp
    [RelayCommand]
    private void ShowTrace() => TryNavigate("trace");

    [RelayCommand]
    private void ShowDbc() => TryNavigate("dbc");

    [RelayCommand]
    private void ShowReplay() => TryNavigate("replay");

    [RelayCommand]
    private void ShowScript() => TryNavigate("script");

    [RelayCommand]
    private void ShowSend() => SelectedRightTabIndex = FindRightTabIndexByViewTypeId("send");

    [RelayCommand]
    private void ShowSignals() => SelectedRightTabIndex = FindRightTabIndexByViewTypeId("signal.data");

    [RelayCommand]
    private void ShowStats() => SelectedRightTabIndex = FindRightTabIndexByViewTypeId("stats");
```

> **注意**：`ShortcutFlow.cs` 的 `IsTraceTabActive` 等仍用下标比较。本任务**不改**——下标常量仍有效（顺序未变），改它们会扩大本任务面。Task 10 再统一。

- [ ] **Step 4: 跑测试确认 GREEN**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellViewLayoutTests"
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellShortcutLayoutTests"
```
Expected: 全绿。`Key_Map_Matches_The_Documented_Table` 必须仍通过。

- [ ] **Step 5: 提交（仅当用户授权）**

```bash
git add src/PeakCan.Host.App/ViewModels/ tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewLayoutTests.cs
git commit -m "refactor(workspace): resolve tab navigation by stable view type id"
```

---

### Task 4: `IWorkspaceDockHost` 扩展契约 + 两个实现

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Wpf/IWorkspaceDockHost.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Wpf/InMemoryWorkspaceDockHost.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Wpf/AvalonDockWorkspaceHost.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceHostReferenceIdentityTests.cs`（追加）

**Interfaces:**
- Produces（`IWorkspaceDockHost` 新增三成员）：
  - `void Activate(string viewInstanceId)` —— 未挂载时**必须抛** `InvalidOperationException`
  - `bool IsAttached(string viewInstanceId)` —— 只回答「锚点在不在」，**不是实例状态机**
  - `void SetVisible(string viewInstanceId, bool visible)` —— 折叠/展开，不销毁实例

- [ ] **Step 1: 写失败测试**

```csharp
// 追加到 tests/PeakCan.Host.App.Tests/Workspace/WorkspaceHostReferenceIdentityTests.cs
    [Fact]
    public void Activate_On_Unattached_Id_Throws()
    {
        // §5.2：激活未挂载的 id 必须显式失败，不得静默成功。
        var host = new InMemoryWorkspaceDockHost();

        var act = () => host.Activate("never-attached");

        act.Should().Throw<InvalidOperationException>().WithMessage("*never-attached*");
    }

    [Fact]
    public void IsAttached_Reports_Only_Anchor_Presence()
    {
        var host = new InMemoryWorkspaceDockHost();
        host.IsAttached("x").Should().BeFalse();

        host.Attach("x", new object(), new object());
        host.IsAttached("x").Should().BeTrue();

        host.SetVisible("x", visible: false);
        host.IsAttached("x").Should().BeTrue(
            "折叠不等于脱离承载树——IsAttached 只回答锚点在不在（§5.1）");
    }

    [Fact]
    public void SetVisible_False_Then_True_Keeps_Same_Instances()
    {
        var host = new InMemoryWorkspaceDockHost();
        var view = new object();
        var vm = new object();
        host.Attach("x", view, vm);

        host.SetVisible("x", visible: false);
        host.SetVisible("x", visible: true);

        host.GetView("x").Should().BeSameAs(view);
        host.GetViewModel("x").Should().BeSameAs(vm);
    }
```

- [ ] **Step 2: 跑测试确认 RED**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceHostReferenceIdentityTests"
```
Expected: 编译失败（新成员不在接口上）。

- [ ] **Step 3: 实现**

接口追加：

```csharp
// src/PeakCan.Host.App/Workspace/Wpf/IWorkspaceDockHost.cs —— 追加
    /// <summary>
    /// 激活已挂载的视图（切换 Tab 或聚焦浮动窗）。
    /// <para>
    /// <b>未挂载的 id 必须抛 <see cref="InvalidOperationException"/>。</b>
    /// 不得用"激活即隐式创建"代替显式 Materialize——那会让懒加载顺序变成
    /// 隐式约定，换库或升级时静默失效（§5.2）。
    /// </para>
    /// </summary>
    void Activate(string viewInstanceId);

    /// <summary>
    /// 承载树里是否已有该 id 的锚点。
    /// <para>
    /// <b>这不是实例状态机。</b>它不区分"从未创建"、"已折叠"、"创建失败"——
    /// 这三种状态由控制器自己维护（§5.1）。调用方不得用本方法反推"该不该懒创建"。
    /// </para>
    /// </summary>
    bool IsAttached(string viewInstanceId);

    /// <summary>折叠或展开视图，不销毁 View/ViewModel（§5.4 Hide）。</summary>
    void SetVisible(string viewInstanceId, bool visible);
```

`InMemoryWorkspaceDockHost` 追加：

```csharp
// src/PeakCan.Host.App/Workspace/Wpf/InMemoryWorkspaceDockHost.cs —— 追加
    private readonly HashSet<string> _hidden = new(StringComparer.Ordinal);

    public void Activate(string viewInstanceId)
    {
        if (!_attached.ContainsKey(viewInstanceId))
            throw new InvalidOperationException($"view instance '{viewInstanceId}' is not attached");
        _hidden.Remove(viewInstanceId);
    }

    public bool IsAttached(string viewInstanceId) => _attached.ContainsKey(viewInstanceId);

    public void SetVisible(string viewInstanceId, bool visible)
    {
        if (!_attached.ContainsKey(viewInstanceId))
            throw new InvalidOperationException($"view instance '{viewInstanceId}' is not attached");
        if (visible) _hidden.Remove(viewInstanceId);
        else _hidden.Add(viewInstanceId);
    }
```

`AvalonDockWorkspaceHost` 追加（`_attachments` 是现有字段，`Require` 是现有方法，见文件 `:315-318`）：

```csharp
// src/PeakCan.Host.App/Workspace/Wpf/AvalonDockWorkspaceHost.cs —— 追加
    public void Activate(string viewInstanceId)
    {
        var entry = Require(viewInstanceId);
        if (entry.Anchorable.Root is LayoutFloatingWindow)
        {
            var control = _manager.FloatingWindows
                .FirstOrDefault(w => w.Model.Descendents().Contains(entry.Anchorable));
            if (control is null)
                throw new InvalidOperationException(
                    $"视图 '{viewInstanceId}' 处于浮动状态但找不到承载窗口");
            control.Activate();
            return;
        }
        entry.Anchorable.IsActive = true;
    }

    public bool IsAttached(string viewInstanceId) => _attachments.ContainsKey(viewInstanceId);

    public void SetVisible(string viewInstanceId, bool visible)
    {
        var entry = Require(viewInstanceId);
        // AvalonDock 的 Hide 是 LayoutAnchorable.Hide()/Show()，不是移除。
        if (visible) entry.Anchorable.Show();
        else entry.Anchorable.Hide();
    }
```

> **实现者注意**：`AvalonDockWorkspaceHost` 的私有字段名以实际文件为准（`_attachments` 还是 `_entries`），`Require` 签名也要核对。

- [ ] **Step 4: 跑测试确认 GREEN**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceHostReferenceIdentityTests"
```
Expected: 全绿。

- [ ] **Step 5: 提交（仅当用户授权）**

```bash
git add src/PeakCan.Host.App/Workspace/Wpf/ tests/PeakCan.Host.App.Tests/Workspace/WorkspaceHostReferenceIdentityTests.cs
git commit -m "feat(workspace): extend dock host contract with activate, is-attached and visibility"
```

---

### Task 5: 实例控制器 + 生命周期状态机

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Docking/ViewInstanceState.cs`
- Create: `src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceViewControllerTests.cs`

**Interfaces:**
- Consumes: Task 1 的 `WorkspaceViewRegistry`/`ViewDescriptor`/`ViewInstance`；Task 2 的 `ViewClosePolicy`；Task 4 的 `IWorkspaceDockHost`
- Produces:
  - `enum ViewInstanceState { NotCreated, Visible, Hidden, Removed, Failed }`
  - `sealed class WorkspaceViewController`：
    - `WorkspaceViewController(WorkspaceViewRegistry registry, IWorkspaceDockHost host, Func<string, ViewClosePolicy> closePolicyResolver, Action domainStop)`
    - `ViewInstanceState StateOf(string)`
    - `void Materialize(string)` —— `NotCreated` 创建并 Attach；`Hidden` 显示；`Failed` 重试
    - `void Activate(string)` —— **先 Materialize 再激活**
    - `void SetVisible(string, bool)`
    - `bool TryClose(string, Func<ViewClosePolicy, bool> confirm)`
    - `string? FailureReasonOf(string)`

> **这是第 2 版新增的核心任务。** 第 1 版没有这一层，导致评审 A3（激活早于挂载必崩）、A6（无状态机）两个 Critical。

- [ ] **Step 1: 写失败测试**

```csharp
// tests/PeakCan.Host.App.Tests/Workspace/WorkspaceViewControllerTests.cs
using FluentAssertions;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceViewControllerTests
{
    private sealed class Harness
    {
        public WorkspaceViewRegistry Registry { get; } = new();
        public InMemoryWorkspaceDockHost Host { get; } = new();
        public int FactoryCalls { get; private set; }
        public ViewClosePolicy ClosePolicy { get; set; } = ViewClosePolicy.Hide();
        public bool ConfirmResult { get; set; } = true;
        public int ConfirmCalls { get; private set; }
        public int DomainStopCalls { get; private set; }

        public Harness(params string[] viewTypeIds)
        {
            foreach (var id in viewTypeIds)
            {
                Registry.Register(new ViewDescriptor(
                    id, $"标题-{id}", "main", ViewCapability.None,
                    ViewInstancePolicy.Single, DefaultPlacement.Docked,
                    () =>
                    {
                        FactoryCalls++;
                        return new ViewInstance(new object(), new object());
                    }));
            }
        }

        public WorkspaceViewController CreateController() => new(
            Registry, Host,
            _ => ClosePolicy,
            () => { DomainStopCalls++; });

        public bool Confirm(ViewClosePolicy _) { ConfirmCalls++; return ConfirmResult; }
    }

    [Fact]
    public void Activate_On_NotCreated_Instance_Materializes_First()
    {
        // Review Focus #1：先 Materialize 再 Activate，否则宿主对未知 id 抛异常。
        var h = new Harness("trace");
        var controller = h.CreateController();

        controller.StateOf("trace").Should().Be(ViewInstanceState.NotCreated);

        controller.Activate("trace");

        controller.StateOf("trace").Should().Be(ViewInstanceState.Visible);
        h.FactoryCalls.Should().Be(1);
        h.Host.IsAttached("trace").Should().BeTrue();
    }

    [Fact]
    public void Activate_Twice_Does_Not_Rebuild_Instance()
    {
        var h = new Harness("trace");
        var controller = h.CreateController();

        controller.Activate("trace");
        var view = h.Host.GetView("trace");
        controller.Activate("trace");

        h.FactoryCalls.Should().Be(1, "重复激活只切换可见性，不得重建（§5.2 单例只激活）");
        h.Host.GetView("trace").Should().BeSameAs(view);
    }

    [Fact]
    public void Hidden_View_Reactivate_Reuses_Same_Instance()
    {
        // Review Focus #4：隐藏是折叠，唤回必须复用旧实例。
        var h = new Harness("trace");
        var controller = h.CreateController();
        controller.Activate("trace");
        var view = h.Host.GetView("trace");

        controller.SetVisible("trace", visible: false);
        controller.StateOf("trace").Should().Be(ViewInstanceState.Hidden);

        controller.Activate("trace");

        controller.StateOf("trace").Should().Be(ViewInstanceState.Visible);
        h.FactoryCalls.Should().Be(1, "唤回隐藏视图不得重新执行工厂");
        h.Host.GetView("trace").Should().BeSameAs(view);
    }

    [Fact]
    public void Only_First_View_Is_Materialized_On_Startup()
    {
        // Review Focus #5：懒加载——启动只建首个视图。
        var h = new Harness("trace", "dbc", "replay");
        var controller = h.CreateController();

        controller.Activate("trace");

        h.FactoryCalls.Should().Be(1, "其余视图必须保持 NotCreated，否则启动即建全部（WebView2 延迟）");
        controller.StateOf("dbc").Should().Be(ViewInstanceState.NotCreated);
    }

    [Fact]
    public void Factory_Failure_Transitions_To_Failed_And_Retry_Succeeds()
    {
        var registry = new WorkspaceViewRegistry();
        var attempts = 0;
        registry.Register(new ViewDescriptor(
            "boom", "坏视图", "main", ViewCapability.None,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            () =>
            {
                attempts++;
                if (attempts == 1) throw new InvalidOperationException("WebView2 Runtime 缺失");
                return new ViewInstance(new object(), new object());
            }));
        var host = new InMemoryWorkspaceDockHost();
        var controller = new WorkspaceViewController(registry, host, _ => ViewClosePolicy.Hide(), () => { });

        var first = () => controller.Activate("boom");
        first.Should().Throw<InvalidOperationException>().WithMessage("*WebView2*");
        controller.StateOf("boom").Should().Be(ViewInstanceState.Failed);
        controller.FailureReasonOf("boom").Should().Contain("WebView2");

        controller.Activate("boom");
        controller.StateOf("boom").Should().Be(ViewInstanceState.Visible);
        attempts.Should().Be(2);
    }

    [Fact]
    public void TryClose_Hide_Destination_Keeps_Instance()
    {
        var h = new Harness("trace");
        h.ClosePolicy = ViewClosePolicy.Hide();
        var controller = h.CreateController();
        controller.Activate("trace");
        var view = h.Host.GetView("trace");

        var closed = controller.TryClose("trace", h.Confirm);

        closed.Should().BeTrue();
        controller.StateOf("trace").Should().Be(ViewInstanceState.Hidden);
        h.Host.IsAttached("trace").Should().BeTrue("Hide 不脱离承载树");
        h.Host.GetView("trace").Should().BeSameAs(view);
    }

    [Fact]
    public void TryClose_Confirm_Cancelled_Has_No_Side_Effects()
    {
        // §5.4：取消确认必须回到"什么都没发生"。
        var h = new Harness("replay");
        h.ClosePolicy = ViewClosePolicy.RemoveWithStopAndConfirm();
        h.ConfirmResult = false;
        var controller = h.CreateController();
        controller.Activate("replay");
        var view = h.Host.GetView("replay");

        var closed = controller.TryClose("replay", h.Confirm);

        closed.Should().BeFalse();
        h.ConfirmCalls.Should().Be(1);
        h.DomainStopCalls.Should().Be(0, "确认被取消时不得执行领域停止");
        controller.StateOf("replay").Should().Be(ViewInstanceState.Visible);
        h.Host.GetView("replay").Should().BeSameAs(view);
    }

    [Fact]
    public void TryClose_RemoveWithStop_Runs_DomainStop_Before_Removal()
    {
        var h = new Harness("bench");
        h.ClosePolicy = ViewClosePolicy.RemoveWithStop();
        var controller = h.CreateController();
        controller.Activate("bench");

        controller.TryClose("bench", h.Confirm);

        h.DomainStopCalls.Should().Be(1);
        h.ConfirmCalls.Should().Be(0, "没有 Confirm 修饰时不弹确认");
        controller.StateOf("bench").Should().Be(ViewInstanceState.Removed);
        h.Host.IsAttached("bench").Should().BeFalse();
    }

    [Fact]
    public void Materialize_Unknown_Id_Throws_With_Id_In_Message()
    {
        var h = new Harness("trace");
        var controller = h.CreateController();

        var act = () => controller.Materialize("ghost");

        act.Should().Throw<InvalidOperationException>().WithMessage("*ghost*");
    }
}
```

- [ ] **Step 2: 跑测试确认 RED**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceViewControllerTests"
```
Expected: 编译失败（`WorkspaceViewController` 不存在）。

- [ ] **Step 3: 实现**

```csharp
// src/PeakCan.Host.App/Workspace/Docking/ViewInstanceState.cs
namespace PeakCan.Host.App.Workspace.Docking;

/// <summary>
/// 实例生命周期状态（§5.1）。五态，不得省略或合并。
/// <para>
/// 宿主适配器的 <c>IsAttached</c> 不承担这个状态机——它只回答"锚点在不在"，
/// 分不清"从未创建"、"已折叠"、"创建失败"。
/// </para>
/// </summary>
public enum ViewInstanceState
{
    /// <summary>目录里有、从未实例化。占布局位置（空占位）。</summary>
    NotCreated,
    /// <summary>已实例化且可见。</summary>
    Visible,
    /// <summary>已实例化、已折叠，可唤回。保留实例。</summary>
    Hidden,
    /// <summary>已从工作区移除。</summary>
    Removed,
    /// <summary>实例化失败，显示错误占位 + 重试。</summary>
    Failed,
}
```

```csharp
// src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;

namespace PeakCan.Host.App.Workspace.Docking;

/// <summary>
/// 视图实例控制器（§5.1/§5.2/§5.4）：唯一知道每个实例当前状态的地方。
/// <para>
/// 职责：状态机维护、<b>解析 → Materialize → 激活</b>的顺序保证、关闭动作编排。
/// 宿主只负责承载，不承担状态判断。
/// </para>
/// </summary>
public sealed class WorkspaceViewController
{
    private readonly WorkspaceViewRegistry _registry;
    private readonly IWorkspaceDockHost _host;
    private readonly Func<string, ViewClosePolicy> _closePolicyResolver;
    private readonly Action _domainStop;
    private readonly Dictionary<string, ViewInstanceState> _states = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _failures = new(StringComparer.Ordinal);

    public WorkspaceViewController(
        WorkspaceViewRegistry registry,
        IWorkspaceDockHost host,
        Func<string, ViewClosePolicy> closePolicyResolver,
        Action domainStop)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _closePolicyResolver = closePolicyResolver ?? throw new ArgumentNullException(nameof(closePolicyResolver));
        _domainStop = domainStop ?? throw new ArgumentNullException(nameof(domainStop));
    }

    public ViewInstanceState StateOf(string viewInstanceId)
        => _states.TryGetValue(viewInstanceId, out var s) ? s : ViewInstanceState.NotCreated;

    /// <summary>
    /// 确保实例已挂载。NotCreated/Removed → 创建并 Attach；Hidden → 显示；
    /// Visible → 无操作；Failed → 重试创建。
    /// </summary>
    public void Materialize(string viewInstanceId)
    {
        var state = StateOf(viewInstanceId);
        switch (state)
        {
            case ViewInstanceState.Visible:
                return;
            case ViewInstanceState.Hidden:
                _host.SetVisible(viewInstanceId, visible: true);
                _states[viewInstanceId] = ViewInstanceState.Visible;
                return;
        }

        var descriptor = ResolveDescriptor(viewInstanceId);
        try
        {
            var instance = descriptor.Factory();
            _host.Attach(viewInstanceId, instance.View, instance.ViewModel);
            _states[viewInstanceId] = ViewInstanceState.Visible;
            _failures.Remove(viewInstanceId);
        }
        catch (Exception ex)
        {
            // 失败要记录原因供 UI 显示，但不能吞掉——重新抛出，由调用方决定是否展示。
            _states[viewInstanceId] = ViewInstanceState.Failed;
            _failures[viewInstanceId] = ex.Message;
            throw;
        }
    }

    /// <summary>§5.2：先 Materialize 再激活。三步顺序不可颠倒。</summary>
    public void Activate(string viewInstanceId)
    {
        Materialize(viewInstanceId);
        _host.Activate(viewInstanceId);
    }

    public void SetVisible(string viewInstanceId, bool visible)
    {
        if (visible)
        {
            Materialize(viewInstanceId);
            _host.Activate(viewInstanceId);
            return;
        }

        if (StateOf(viewInstanceId) is not ViewInstanceState.Visible) return;
        _host.SetVisible(viewInstanceId, visible: false);
        _states[viewInstanceId] = ViewInstanceState.Hidden;
    }

    /// <summary>
    /// 关闭视图。返回是否真的执行了关闭——确认被取消时返回 false 且无副作用。
    /// </summary>
    public bool TryClose(string viewInstanceId, Func<ViewClosePolicy, bool> confirm)
    {
        ArgumentNullException.ThrowIfNull(confirm);

        var policy = _closePolicyResolver(viewInstanceId);

        // §5.4：Confirm 是前置修饰。取消 → 什么都没发生。
        if (policy.Modifiers.HasFlag(CloseModifier.Confirm) && !confirm(policy))
        {
            return false;
        }

        if (policy.Destination == CloseDestination.Hide)
        {
            SetVisible(viewInstanceId, visible: false);
            return true;
        }

        if (policy.Modifiers.HasFlag(CloseModifier.DomainStop))
        {
            _domainStop();
        }

        _host.Close(viewInstanceId);
        _states[viewInstanceId] = ViewInstanceState.Removed;
        _failures.Remove(viewInstanceId);
        return true;
    }

    /// <summary>取失败原因，供错误占位显示。未失败返回 null。</summary>
    public string? FailureReasonOf(string viewInstanceId)
        => _failures.TryGetValue(viewInstanceId, out var reason) ? reason : null;

    private ViewDescriptor ResolveDescriptor(string viewInstanceId)
    {
        // 单实例视图的实例 ID 约定等于类型 ID；多实例（本批尚未启用）由分配器生成。
        if (_registry.TryGet(viewInstanceId, out var descriptor) && descriptor is not null)
        {
            return descriptor;
        }

        throw new InvalidOperationException(
            $"view instance '{viewInstanceId}' has no matching view type in the registry; " +
            "目录是唯一入口来源，未登记的视图不得创建（§4.1）");
    }
}
```

- [ ] **Step 4: 跑测试确认 GREEN**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceViewControllerTests"
```
Expected: 9 passed。

- [ ] **Step 5: 提交（仅当用户授权）**

```bash
git add src/PeakCan.Host.App/Workspace/Docking/ tests/PeakCan.Host.App.Tests/Workspace/WorkspaceViewControllerTests.cs
git commit -m "feat(workspace): add view instance controller with lifecycle state machine"
```

---

### Task 6: 目录装配 + 默认布局树构建

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewCatalog.cs`
- Create: `src/PeakCan.Host.App/Workspace/Wpf/WorkspaceDockLayoutBuilder.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel.cs`（加只读 VM 属性）
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceDockLayoutBuilderTests.cs`

**Interfaces:**
- Consumes: Task 1 的 `WorkspaceViewRegistry`；`DockModel`/`DockNode`
- Produces:
  - `static WorkspaceViewRegistry WorkspaceViewCatalog.Build(AppShellViewModel shell)`
  - `static class WorkspaceDockLayoutBuilder { const string MainCategory = "main"; const string RightCategory = "right"; static DockModel Build(WorkspaceViewRegistry); static IReadOnlyList<string> FlattenIds(DockNode?); }`
  - `AppShellViewModel` 新增只读属性：`TraceViewModel`、`DbcViewModel`、`ReplayViewModel`、`ScriptViewModel`、`SendViewModel`、`SignalViewModel`、`StatsViewModel`、`XcpViewModel?`

- [ ] **Step 1: 先补 VM 只读属性**

先读 `src/PeakCan.Host.App/ViewModels/AppShellViewModel.cs` 的字段区（约 121-138 行），确认哪些 VM 是 `private readonly` 字段、`XcpViewModel` 是否只有构造参数。

```csharp
// src/PeakCan.Host.App/ViewModels/AppShellViewModel.cs —— 追加只读属性
    /// <summary>供视图目录装配工厂使用（§4.1）。目录是唯一注册点，需要拿到同一份 VM 实例。</summary>
    public TraceViewModel TraceViewModel => _traceViewModel;
    public DbcViewModel DbcViewModel => _dbcViewModel;
    public ReplayViewModel ReplayViewModel => _replayViewModel;
    public ScriptViewModel ScriptViewModel => _scriptViewModel;
    public SendViewModel SendViewModel => _sendViewModel;
    public SignalViewModel SignalViewModel => _signalViewModel;
    public StatsViewModel StatsViewModel => _statsViewModel;

    /// <summary>XCP 可能未注入（与 MainTabs 的条件追加一致），未注入时为 null。</summary>
    public XcpViewModel? XcpViewModel => _xcpViewModel;
```

若 `_xcpViewModel` 字段不存在（当前只是构造参数），需在字段区新增并赋值。

> **实现者注意**：先 `dotnet build src/PeakCan.Host.App` 确认属性名与字段名不冲突（`TraceViewModel` 既是类型名又作属性名，C# 允许但需确认没有既存同名成员）。

- [ ] **Step 2: 写失败测试**

```csharp
// tests/PeakCan.Host.App.Tests/Workspace/WorkspaceDockLayoutBuilderTests.cs
using FluentAssertions;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceDockLayoutBuilderTests
{
    [Fact]
    public void Catalog_Registers_All_Seven_Docked_Views()
    {
        var shell = AppShellViewModelTests.NewVm();
        var registry = WorkspaceViewCatalog.Build(shell);

        registry.All.Select(d => d.ViewTypeId).Should().BeEquivalentTo(
            new[] { "trace", "dbc", "replay", "script", "send", "signal.data", "stats" },
            "主区域四项 + 右栏三项；XCP 未注入时不出现");
    }

    [Fact]
    public void Catalog_Uses_Final_Signal_Id_Not_Intermediate()
    {
        // 评审 B1：基线里已是 signal.data，不得用 signal 这种中间 ID。
        var shell = AppShellViewModelTests.NewVm();
        var registry = WorkspaceViewCatalog.Build(shell);

        registry.TryGet("signal", out _).Should().BeFalse("signal 不是最终 ID，子 spec 定为 signal.data");
        registry.TryGet("signal.data", out _).Should().BeTrue();
    }

    [Fact]
    public void Catalog_Registers_Trace_As_Single_Until_FanOut_Lands()
    {
        // 评审 A2：本批 TraceService 仍是单 VM，注册 Multiple 是假实现。
        var shell = AppShellViewModelTests.NewVm();
        var registry = WorkspaceViewCatalog.Build(shell);

        registry.TryGet("trace", out var trace).Should().BeTrue();
        trace!.InstancePolicy.Should().Be(ViewInstancePolicy.Single,
            "多实例要求 TraceService 扇出（子 spec §3.2），那是第 2 批");
    }

    [Fact]
    public void Catalog_Factories_Return_The_Shells_Own_ViewModels()
    {
        var shell = AppShellViewModelTests.NewVm();
        var registry = WorkspaceViewCatalog.Build(shell);
        registry.TryGet("trace", out var trace).Should().BeTrue();

        var instance = trace!.Factory();

        instance.ViewModel.Should().BeSameAs(shell.TraceViewModel,
            "目录工厂必须复用 AppShell 的 VM 单例，不得新建（§5.3 不得重建实例）");
    }

    [Fact]
    public void Build_Produces_Tree_Containing_Every_Docked_View_Id()
    {
        var shell = AppShellViewModelTests.NewVm();
        var registry = WorkspaceViewCatalog.Build(shell);

        var model = WorkspaceDockLayoutBuilder.Build(registry);

        WorkspaceDockLayoutBuilder.FlattenIds(model.Root).Should().BeEquivalentTo(
            new[] { "trace", "dbc", "replay", "script", "send", "signal.data", "stats" });
    }

    [Fact]
    public void Build_First_Leaf_Is_Trace_So_Startup_Activates_It()
    {
        // 启动只 Materialize 首个视图（Review Focus #5）；首项必须是默认视图。
        var shell = AppShellViewModelTests.NewVm();
        var registry = WorkspaceViewCatalog.Build(shell);

        var model = WorkspaceDockLayoutBuilder.Build(registry);

        WorkspaceDockLayoutBuilder.FlattenIds(model.Root).First().Should().Be("trace");
    }

    [Fact]
    public void Build_Uses_View_Type_Id_As_Instance_Id_For_Single_Views()
    {
        // 单实例视图的实例 ID 约定等于类型 ID（§5.1）。本批所有视图都是单实例。
        var shell = AppShellViewModelTests.NewVm();
        var registry = WorkspaceViewCatalog.Build(shell);

        var model = WorkspaceDockLayoutBuilder.Build(registry);

        var leaf = model.FindLeaf("trace");
        leaf.Should().NotBeNull();
        leaf!.ViewInstanceId.Should().Be("trace");
    }
}
```

- [ ] **Step 3: 跑测试确认 RED**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceDockLayoutBuilderTests"
```
Expected: 编译失败（`WorkspaceViewCatalog` 不存在）。

- [ ] **Step 4: 实现**

```csharp
// src/PeakCan.Host.App/Workspace/Wpf/WorkspaceDockLayoutBuilder.cs
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Registry;

namespace PeakCan.Host.App.Workspace.Wpf;

/// <summary>
/// 把目录的默认放置声明翻译成初始停靠树（§4.1/§5.2）。
/// <para>
/// 本类只建<b>骨架</b>：树里只有 id，没有 View/VM。内容由
/// <see cref="WorkspaceViewController"/> 在首次激活时挂载。
/// </para>
/// </summary>
public static class WorkspaceDockLayoutBuilder
{
    public const string MainCategory = "main";
    public const string RightCategory = "right";

    public static DockModel Build(WorkspaceViewRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        var model = new DockModel();
        foreach (var descriptor in registry.MenuItems())
        {
            // 单实例视图的实例 ID 约定等于类型 ID（§5.1）。
            var instanceId = descriptor.ViewTypeId;

            if (descriptor.DefaultPlacement == DefaultPlacement.Floating)
            {
                model.Float(instanceId, new FloatingState(instanceId, Left: 200, Top: 150, Width: 900, Height: 600));
                continue;
            }

            if (model.Root is null)
            {
                model.AddView(instanceId, target: null, DockSide.Center);
                continue;
            }

            // 同类别叠成 Tab 组；跨类别停到根的右边缘。
            var sameCategory = FlattenIds(model.Root)
                .FirstOrDefault(id => IsInCategory(registry, id, descriptor.Category));

            if (sameCategory is not null)
            {
                model.MoveToTab(instanceId, sameCategory);
            }
            else
            {
                model.AddView(instanceId, target: FlattenIds(model.Root).First(), DockSide.Right);
            }
        }

        return model;
    }

    public static IReadOnlyList<string> FlattenIds(DockNode? node) => node switch
    {
        null => Array.Empty<string>(),
        DockLeaf leaf => new[] { leaf.ViewInstanceId },
        DockTabs tabs => tabs.ViewInstanceIds,
        DockSplit split => FlattenIds(split.First).Concat(FlattenIds(split.Second)).ToList(),
        _ => Array.Empty<string>(),
    };

    private static bool IsInCategory(WorkspaceViewRegistry registry, string viewInstanceId, string category)
        => registry.TryGet(viewInstanceId, out var descriptor)
           && descriptor is not null
           && descriptor.Category == category;
}
```

```csharp
// src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewCatalog.cs
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using PeakCan.Host.App.Workspace.Wpf;

namespace PeakCan.Host.App.Workspace.Registry;

/// <summary>
/// 把 AppShell 现有视图装配成目录（§4.1）。这是全应用唯一的注册点——
/// 新增视图必须在这里登记，否则菜单、快捷键、布局预设都看不到它。
/// </summary>
public static class WorkspaceViewCatalog
{
    public static WorkspaceViewRegistry Build(AppShellViewModel shell)
    {
        ArgumentNullException.ThrowIfNull(shell);
        var registry = new WorkspaceViewRegistry();

        // ---- 主区域（左列）。顺序即默认 Tab 顺序，也是 Ctrl+1..5 的目标。----
        registry.Register(new ViewDescriptor(
            "trace", "追踪", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Online | ViewCapability.Offline | ViewCapability.ReadOnly,
            // 本批按 Single：TraceService 仍是单 VM，Multiple 要求扇出（子 spec §3.2，第 2 批）。
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            () => new ViewInstance(new TraceView { DataContext = shell.TraceViewModel }, shell.TraceViewModel),
            MenuOrder: 10));

        registry.Register(new ViewDescriptor(
            "dbc", "DBC", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            () => new ViewInstance(new DbcView { DataContext = shell.DbcViewModel }, shell.DbcViewModel),
            MenuOrder: 20));

        registry.Register(new ViewDescriptor(
            "replay", "回放", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            () => new ViewInstance(new ReplayView { DataContext = shell.ReplayViewModel }, shell.ReplayViewModel),
            MenuOrder: 30));

        registry.Register(new ViewDescriptor(
            "script", "脚本", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Offline | ViewCapability.Write,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            () => new ViewInstance(new ScriptView { DataContext = shell.ScriptViewModel }, shell.ScriptViewModel),
            MenuOrder: 40));

        // ---- 右栏（右列）。----
        registry.Register(new ViewDescriptor(
            "send", "发送", WorkspaceDockLayoutBuilder.RightCategory,
            ViewCapability.Online | ViewCapability.Write,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            () => new ViewInstance(new SendView { DataContext = shell.SendViewModel }, shell.SendViewModel),
            MenuOrder: 50));

        // 过渡期：Signal 尚未拆成 graphics/data（子 spec §3.1 过渡期约定）。
        // 本批用最终 ID signal.data 承载整体 SignalView，拆分时新增 signal.graphics。
        registry.Register(new ViewDescriptor(
            "signal.data", "信号", WorkspaceDockLayoutBuilder.RightCategory,
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            () => new ViewInstance(new SignalView { DataContext = shell.SignalViewModel }, shell.SignalViewModel),
            MenuOrder: 60));

        registry.Register(new ViewDescriptor(
            "stats", "统计", WorkspaceDockLayoutBuilder.RightCategory,
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            () => new ViewInstance(new StatsView { DataContext = shell.StatsViewModel }, shell.StatsViewModel),
            MenuOrder: 70));

        // XCP 仅在注入时存在（与 MainTabs 的追加条件一致）。
        if (shell.XcpViewModel is { } xcp)
        {
            registry.Register(new ViewDescriptor(
                "xcp.realtime", "XCP", WorkspaceDockLayoutBuilder.MainCategory,
                ViewCapability.Online | ViewCapability.Write,
                ViewInstancePolicy.Single, DefaultPlacement.Docked,
                () => new ViewInstance(new XcpView { DataContext = xcp }, xcp),
                MenuOrder: 45));
        }

        return registry;
    }
}
```

> **实现者注意**：视图类名需回源码确认（`grep -rn "class XcpView\|class DbcView\|class ReplayView\|class ScriptView\|class SendView\|class SignalView\|class StatsView" src/PeakCan.Host.App/Views/`）。XCP 视图若不是 `XcpView`，按实际类型替换。

- [ ] **Step 5: 跑测试确认 GREEN**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceDockLayoutBuilderTests"
```
Expected: 7 passed。

- [ ] **Step 6: 提交（仅当用户授权）**

```bash
git add src/PeakCan.Host.App/Workspace/ src/PeakCan.Host.App/ViewModels/AppShellViewModel.cs tests/PeakCan.Host.App.Tests/Workspace/WorkspaceDockLayoutBuilderTests.cs
git commit -m "feat(workspace): assemble view catalog and build default dock tree"
```

---

### Task 7: 架构守卫白名单 + `ApplyModel` 骨架

**Files:**
- Modify: `tests/PeakCan.Host.App.Tests/Architecture/AvalonDockIsolationTests.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Wpf/AvalonDockWorkspaceHost.cs`（加 `ApplyModel`、`Manager`、`HasAnchorFor`）
- Test: `tests/PeakCan.Host.App.Tests/Workspace/AvalonDockHostApplyModelTests.cs`（新建）

**Interfaces:**
- Produces:
  - `AvalonDockWorkspaceHost.ApplyModel(DockModel)` —— 建空 anchorable（`ContentId = viewInstanceId`、`Content = null`）
  - `AvalonDockWorkspaceHost.Manager` —— 暴露 `DockingManager`（供快照捕获）
  - `AvalonDockWorkspaceHost.HasAnchorFor(string)` —— 测试探针

> **为什么单独一个任务**：评审指出架构守卫不覆盖根命名空间 `AppShell`，而本批计划在 `AppShell.xaml` 直接引用 AvalonDock。守卫与计划自相矛盾，必须先把守卫改成正确的白名单，再让 `AppShell` 用。

- [ ] **Step 1: 写失败测试**

```csharp
// tests/PeakCan.Host.App.Tests/Workspace/AvalonDockHostApplyModelTests.cs
using FluentAssertions;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

[Collection(PeakCan.Host.App.Tests.Collections.WpfAppTestCollection.Name)]
public sealed class AvalonDockHostApplyModelTests
{
    private static DockModel TwoLeafModel()
    {
        var model = new DockModel();
        model.AddView("trace", target: null, DockSide.Center);
        model.AddView("dbc", target: "trace", DockSide.Right);
        return model;
    }

    [Fact]
    public void ApplyModel_Creates_Anchorable_Per_Leaf_Without_Content()
    {
        var host = new AvalonDockWorkspaceHost();

        host.ApplyModel(TwoLeafModel());

        host.IsAttached("trace").Should().BeFalse(
            "ApplyModel 只建骨架，内容由控制器在首次激活时 Attach（懒加载前提）");
        host.HasAnchorFor("trace").Should().BeTrue();
        host.HasAnchorFor("dbc").Should().BeTrue();
    }

    [Fact]
    public void ApplyModel_After_Attach_Throws()
    {
        var host = new AvalonDockWorkspaceHost();
        host.ApplyModel(TwoLeafModel());
        host.Attach("trace", new System.Windows.Controls.Border(), new object());

        var act = () => host.ApplyModel(TwoLeafModel());

        act.Should().Throw<InvalidOperationException>(
            "已有附件时重建骨架会丢内容——必须先 Close 再重建");
    }
}
```

- [ ] **Step 2: 跑测试确认 RED**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AvalonDockHostApplyModelTests"
```
Expected: 编译失败（`ApplyModel`/`HasAnchorFor` 不存在）。

- [ ] **Step 3: 实现 `ApplyModel`**

```csharp
// src/PeakCan.Host.App/Workspace/Wpf/AvalonDockWorkspaceHost.cs —— 追加
    /// <summary>供布局快照捕获使用（§5.3）。</summary>
    public DockingManager Manager => _manager;

    /// <summary>
    /// 用 <see cref="DockModel"/> 重建停靠骨架。只建空 anchorable
    /// （<c>ContentId = viewInstanceId</c>，<c>Content = null</c>），
    /// 不设置内容——内容由控制器在首次激活时通过 <see cref="Attach"/> 挂入。
    /// </summary>
    public void ApplyModel(DockModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (_attachments.Count > 0)
        {
            throw new InvalidOperationException(
                "ApplyModel 只能在挂载任何视图之前调用；已有附件时重建布局会丢内容");
        }

        var root = new LayoutPanel { Orientation = Orientation.Horizontal };
        if (model.Root is not null)
        {
            var built = BuildNode(model.Root);
            if (built is not null) root.Children.Add(built);
        }

        _manager.Layout = new LayoutRoot { RootPanel = root };
    }

    /// <summary>测试探针：布局树里是否存在该 id 的空 anchorable。</summary>
    public bool HasAnchorFor(string viewInstanceId)
        => _manager.Layout?.Descendents()
               .OfType<LayoutAnchorable>()
               .Any(a => a.ContentId == viewInstanceId) == true;
```

`BuildNode` / `MakePane` / `MakeTabsPane` / `MakeSplit` 按 AvalonDock API 补齐：`DockLeaf` → 单 anchorable 的 pane；`DockTabs` → 多 anchorable 的 pane（`SelectedContentIndex` 设 `ActiveIndex`）；`DockSplit` → `LayoutPanel`（`Orientation` 映射）或 `LayoutAnchorablePaneGroup`，比例通过 `DockWidth`/`DockHeight` 的 `GridLength(ratio, GridUnitType.Star)` 表达。

> **实现者注意**：先只实现 `DockLeaf` 让测试过，再补 Tabs/Split。`LayoutGroup<LayoutContent>` 若不是正确返回类型，用 `ILayoutPanelElement`。

- [ ] **Step 4: 更新架构守卫**

```csharp
// tests/PeakCan.Host.App.Tests/Architecture/AvalonDockIsolationTests.cs —— 追加一条正向守卫
    [Fact]
    public void AppAssembly_May_Reference_AvalonDock_For_Composition_Root()
    {
        // §4.2：AppShell 是 UI 组合根，把停靠壳装进窗口的地方。
        // 禁止它引用承载库会让外壳无法实现；守卫的意图是"不渗进 VM/服务/其他视图"。
        var referenced = typeof(PeakCan.Host.App.AppShell).Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name)
            .ToList();

        referenced.Should().Contain("Dirkster.AvalonDock",
            "AppShell 所在的 App 程序集必须能引用停靠库；否则换壳无法编译");
    }
```

> **注意**：现有四条守卫（ViewModels/Services/Views/Workspace-non-Wpf）**保持不变**，本条是新增的正向断言。

- [ ] **Step 5: 跑测试确认 GREEN**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AvalonDockHostApplyModelTests|FullyQualifiedName~AvalonDockIsolationTests"
```
Expected: 全绿。

- [ ] **Step 6: 提交（仅当用户授权）**

```bash
git add src/PeakCan.Host.App/Workspace/Wpf/AvalonDockWorkspaceHost.cs tests/PeakCan.Host.App.Tests/Architecture/AvalonDockIsolationTests.cs tests/PeakCan.Host.App.Tests/Workspace/AvalonDockHostApplyModelTests.cs
git commit -m "feat(workspace): add apply-model skeleton builder and fix guard allowlist"
```

---

### Task 8: AppShell 主区域换停靠壳（右栏暂不动）

**Files:**
- Modify: `src/PeakCan.Host.App/AppShell.xaml`（主 `TabControl` → `DockingManager`；右栏保留）
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`（接线控制器与宿主）
- Test: `tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs`（新建）

**Interfaces:**
- Consumes: Task 5 的 `WorkspaceViewController`；Task 6 的 `WorkspaceViewCatalog`/`WorkspaceDockLayoutBuilder`；Task 7 的 `ApplyModel`
- Produces: `AppShell.MainDock`（`DockingManager`）、`AppShell.DockHost`（`IWorkspaceDockHost`）

- [ ] **Step 1: 写失败测试**

```csharp
// tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs
using System.IO;
using System.Linq;
using System.Xml.Linq;
using FluentAssertions;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

public sealed class AppShellDockShellTests
{
    private static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static XDocument Shell()
        => XDocument.Load(Path.Combine(FindRepoRoot(), "src", "PeakCan.Host.App", "AppShell.xaml"));

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("找不到 PeakCan.Host.slnx");
    }

    [Fact]
    public void Main_Area_Uses_DockingManager()
    {
        var doc = Shell();

        doc.Descendants()
            .Should().Contain(e => e.Name.LocalName == "DockingManager",
                "主区域已换成停靠壳；找不到说明换壳没落地");
    }

    [Fact]
    public void Main_Area_No_Longer_Binds_MainTabs_To_A_TabControl()
    {
        var doc = Shell();

        doc.Descendants(P + "TabControl")
            .Where(tc => ((string?)tc.Attribute("ItemsSource"))?.Contains("MainTabs", StringComparison.Ordinal) == true)
            .Should().BeEmpty("主区域的 TabControl 已由 DockingManager 取代");
    }

    [Fact]
    public void Right_Panel_Still_Exists_As_Separate_TabControl_This_Batch()
    {
        // 本批只动主区域；右栏在 Task 10 才迁移。
        var doc = Shell();

        doc.Descendants(P + "TabControl")
            .Should().Contain(tc => ((string?)tc.Attribute("ItemsSource"))?.Contains("RightTabs", StringComparison.Ordinal) == true,
                "右栏在本批保持原样——分两步换壳，出问题时能定位是主区域还是右栏");
    }
}
```

- [ ] **Step 2: 跑测试确认 RED**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellDockShellTests"
```
Expected: `Main_Area_Uses_DockingManager` 失败。

- [ ] **Step 3: 改 XAML**

先读 `src/PeakCan.Host.App/AppShell.xaml:254-295`，把 `Grid.Column="0"` 的 `TabControl` 替换为 `DockingManager`，并加命名空间（参考 `spike/DockingProbe/ProbeWindow.cs:48` 的 `GenericTheme` 写法）：

```xml
<avalonDock:DockingManager Grid.Column="0"
                          x:Name="MainDock"
                          Theme="{x:Static avalonDockThemes:GenericTheme.Instance}"
                          AllowFloatingWindows="True" />
```

> **实现者注意**：主题程序集名与命名空间以实际包为准（查 `Directory.Packages.props` 与探针工程）。

- [ ] **Step 4: 接线控制器**

```csharp
// src/PeakCan.Host.App/AppShell.xaml.cs —— 追加
    private WorkspaceViewController? _viewController;
    private WorkspaceViewRegistry? _viewRegistry;
    private DockModel? _dockModel;

    private void InitializeDockShell()
    {
        if (DataContext is not AppShellViewModel shell) return;

        _viewRegistry = WorkspaceViewCatalog.Build(shell);
        DockHost = new AvalonDockWorkspaceHost(MainDock);
        _viewController = new WorkspaceViewController(
            _viewRegistry, DockHost, ResolveClosePolicy, DomainStopForClose);

        // §5.2：先建骨架，再解析首个视图，Materialize，最后激活。
        _dockModel = WorkspaceDockLayoutBuilder.Build(_viewRegistry);
        ((AvalonDockWorkspaceHost)DockHost).ApplyModel(_dockModel);

        var first = WorkspaceDockLayoutBuilder.FlattenIds(_dockModel.Root).FirstOrDefault();
        if (first is not null) _viewController.Activate(first);
    }

    private ViewClosePolicy ResolveClosePolicy(string viewInstanceId) => viewInstanceId switch
    {
        // §5.4 典型组合：Trace 隐藏；Replay/Script 移除且停领域任务并确认。
        "trace" => ViewClosePolicy.Hide(),
        "replay" => ViewClosePolicy.RemoveWithStopAndConfirm(),
        "script" => ViewClosePolicy.RemoveWithStopAndConfirm(),
        _ => ViewClosePolicy.Hide(),
    };

    private void DomainStopForClose()
    {
        // 本批没有需要在此停止的领域任务（Bench/HIL 尚未迁入）。
        // 保留钩子：后续批次按关闭的视图分派。
    }
```

在 `OnSourceInitialized`（或现有初始化入口）里调用 `InitializeDockShell()`。

> **实现者注意**：`AvalonDockWorkspaceHost` 当前构造签名需回源码确认（是否接受 `DockingManager`）。

- [ ] **Step 5: 跑测试确认 GREEN**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellDockShellTests"
```
Expected: 3 passed。

- [ ] **Step 6: 手工冒烟（必须在真实应用跑一次）**

```bash
dotnet run --project src/PeakCan.Host.App
```
检查：主区域出现四个 Tab（追踪/DBC/回放/脚本）；Ctrl+1..5 仍能切换；把「追踪」拖出成浮动窗再拖回。

> **本步无法自动化**（真实鼠标拖拽需 UI Automation，本批不引入）。这是 `Review Focus` 第 2 条的唯一真实证据，不得跳过，也不得用单测结果代替。

- [ ] **Step 7: 提交（仅当用户授权）**

```bash
git add src/PeakCan.Host.App/AppShell.xaml src/PeakCan.Host.App/AppShell.xaml.cs tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs
git commit -m "feat(workspace): replace main tab area with dock shell"
```

---

### Task 9: 布局快照回写（AvalonDock → DockModel）

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Wpf/AvalonDockLayoutSnapshot.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Docking/DockModel.cs`（加 `ReplaceRoot`）
- Modify: `src/PeakCan.Host.App/Services/Ui/LayoutStateStore.cs`（`LayoutStateDto` 加字段）
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`（保存前回写）
- Test: `tests/PeakCan.Host.App.Tests/Workspace/AvalonDockLayoutSnapshotTests.cs`（新建）

**Interfaces:**
- Produces:
  - `static DockModel AvalonDockLayoutSnapshot.Capture(DockingManager manager)`
  - `DockModel.ReplaceRoot(DockNode)`
  - `LayoutStateDto` 追加 `[property: JsonPropertyName("dockLayout")] string? DockLayoutJson = null`（**末尾追加，带默认值**）

> **这是第 2 版新增的第二个核心任务。** 第 1 版完全没有回写，导致评审 A5：用户拖动布局后重启即丢，且计划还宣称「保存当前组合」。

- [ ] **Step 1: 写失败测试**

```csharp
// tests/PeakCan.Host.App.Tests/Workspace/AvalonDockLayoutSnapshotTests.cs
using FluentAssertions;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

[Collection(PeakCan.Host.App.Tests.Collections.WpfAppTestCollection.Name)]
public sealed class AvalonDockLayoutSnapshotTests
{
    [Fact]
    public void Capture_Reflects_Current_Layout_Not_Stale_Model()
    {
        // Review Focus #2：保存必须从真实布局回写，不得序列化旧快照。
        var model = new DockModel();
        model.AddView("trace", target: null, DockSide.Center);
        model.AddView("dbc", target: "trace", DockSide.Right);

        var host = new AvalonDockWorkspaceHost();
        host.ApplyModel(model);

        var captured = AvalonDockLayoutSnapshot.Capture(host.Manager);

        captured.FindLeaf("trace").Should().NotBeNull();
        captured.FindLeaf("dbc").Should().NotBeNull();
    }

    [Fact]
    public void Capture_Then_Serialize_Then_Deserialize_Round_Trips()
    {
        var model = new DockModel();
        model.AddView("trace", target: null, DockSide.Center);

        var host = new AvalonDockWorkspaceHost();
        host.ApplyModel(model);

        var captured = AvalonDockLayoutSnapshot.Capture(host.Manager);
        var json = captured.Serialize();
        var back = DockModel.Deserialize(json);

        back.FindLeaf("trace").Should().NotBeNull();
    }
}
```

- [ ] **Step 2: 跑测试确认 RED**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AvalonDockLayoutSnapshotTests"
```
Expected: 编译失败（`AvalonDockLayoutSnapshot` 不存在）。

- [ ] **Step 3: 实现回写**

```csharp
// src/PeakCan.Host.App/Workspace/Wpf/AvalonDockLayoutSnapshot.cs
using AvalonDock;
using AvalonDock.Layout;
using PeakCan.Host.App.Workspace.Docking;

namespace PeakCan.Host.App.Workspace.Wpf;

/// <summary>
/// 从 AvalonDock 的<b>真实布局树</b>捕获快照（§5.3）。
/// <para>
/// 承载库当前树是运行时真相；<see cref="DockModel"/> 只是快照。
/// 保存前必须调用本类回写，否则用户的拖动会在重启后消失——这是静默数据丢失。
/// </para>
/// </summary>
public static class AvalonDockLayoutSnapshot
{
    public static DockModel Capture(DockingManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        var model = new DockModel();
        var root = manager.Layout?.RootPanel;
        if (root is null) return model;

        var node = Convert(root);
        if (node is not null) model.ReplaceRoot(node);

        foreach (var floating in manager.FloatingWindows)
        {
            if (floating.Model is LayoutAnchorable anchorable && anchorable.ContentId is { Length: > 0 } id)
            {
                model.Float(id, new FloatingState(id, floating.Left, floating.Top, floating.Width, floating.Height));
            }
        }

        return model;
    }

    private static DockNode? Convert(ILayoutElement element) => element switch
    {
        LayoutAnchorablePane pane => ConvertPane(pane),
        LayoutDocumentPane docPane => ConvertDocumentPane(docPane),
        LayoutAnchorablePaneGroup group => ConvertGroup(group),
        LayoutPanel panel => ConvertPanel(panel),
        _ => null,
    };

    private static DockNode? ConvertPane(LayoutAnchorablePane pane)
    {
        var ids = pane.Children
            .Select(a => a.ContentId)
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => id!)
            .ToList();
        if (ids.Count == 0) return null;
        if (ids.Count == 1) return new DockLeaf(ids[0]);
        var active = Math.Max(0, pane.Children.IndexOf(pane.SelectedContent));
        return new DockTabs(ids, active);
    }

    // ConvertDocumentPane / ConvertGroup / ConvertPanel：按同样模式补。
    // Group 与 Panel 都按 Orientation + 首子节点比例生成 DockSplit。
}
```

`DockModel` 追加：

```csharp
// src/PeakCan.Host.App/Workspace/Docking/DockModel.cs —— 追加
    /// <summary>整体替换根节点。仅供布局快照回写使用（§5.3）。</summary>
    public void ReplaceRoot(DockNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        Root = node;
    }
```

`LayoutStateDto` 追加字段（**末尾、带默认值**）：

```csharp
// src/PeakCan.Host.App/Services/Ui/LayoutStateStore.cs:9-17
public sealed record LayoutStateDto(
    [property: JsonPropertyName("rightPanelWidth")] double RightPanelWidth,
    [property: JsonPropertyName("selectedMainTab")] int SelectedMainTabIndex,
    [property: JsonPropertyName("selectedRightTab")] int SelectedRightTabIndex,
    [property: JsonPropertyName("compactTables")] bool CompactTables = false,
    [property: JsonPropertyName("visibleMainTabs")] string? VisibleMainTabs = null,
    // 停靠树快照（§5.3）。null = 旧版 layout.json 或首次启动，走目录默认布局。
    // 注意：本字段是布局快照，不是 §8 的版本化工作区文件（§8.3a）。
    [property: JsonPropertyName("dockLayout")] string? DockLayoutJson = null);
```

> **注意**：位置参数 record 新增成员必须带默认值且放在末尾，否则旧 `layout.json`（缺该键）反序列化容易静默走错分支。

- [ ] **Step 4: 保存前回写**

```csharp
// src/PeakCan.Host.App/AppShell.xaml.cs —— SaveLayout 改为先回写再序列化
    private void SaveLayout()
    {
        if (LayoutStateStore is null || DataContext is not AppShellViewModel shell) return;

        // §5.3：承载库当前树是真相，DockModel 只是快照。保存前必须回写。
        if (DockHost is AvalonDockWorkspaceHost avalon)
        {
            _dockModel = AvalonDockLayoutSnapshot.Capture(avalon.Manager);
        }

        LayoutStateStore.Set(new LayoutStateDto(
            // 右栏宽度本批保留原值，不得写 0（评审 B2）；Task 10 迁移后改为比例。
            RightPanelWidth: RightPanelColumn.Width.Value,
            SelectedMainTabIndex: shell.SelectedMainTabIndex,
            SelectedRightTabIndex: shell.SelectedRightTabIndex,
            CompactTables: shell.IsCompactTables,
            VisibleMainTabs: shell.PersistedVisibleMainTabs(),
            DockLayoutJson: _dockModel?.Serialize()));
    }
```

- [ ] **Step 5: 跑测试确认 GREEN**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AvalonDockLayoutSnapshotTests|FullyQualifiedName~LayoutStateStoreTests"
```
Expected: 全绿。

- [ ] **Step 6: 提交（仅当用户授权）**

```bash
git add src/PeakCan.Host.App/Workspace/ src/PeakCan.Host.App/Services/Ui/LayoutStateStore.cs src/PeakCan.Host.App/AppShell.xaml.cs tests/PeakCan.Host.App.Tests/Workspace/AvalonDockLayoutSnapshotTests.cs
git commit -m "feat(workspace): capture real docking layout before persisting"
```

---

### Task 10: 右栏并入同一停靠树 + 可见性迁移 + 旧宽度映射

**Files:**
- Modify: `src/PeakCan.Host.App/AppShell.xaml`（删右栏 `TabControl` 与 `RightPanelColumn`）
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`（订阅可见性桥接）
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewLayoutFlow.partial.cs`（可见性桥接事件）
- Create: `src/PeakCan.Host.App/Workspace/Wpf/LegacyLayoutMigration.cs`
- Test: `tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs`（追加）
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewLayoutTests.cs`（追加）
- Test: `tests/PeakCan.Host.App.Tests/Workspace/AvalonDockLayoutSnapshotTests.cs`（追加）

**Interfaces:**
- Consumes: Task 5 的 `WorkspaceViewController`；Task 9 的回写
- Produces:
  - `AppShellViewModel.MainTabVisibilityChanged`（`event Action<string, bool>?`）
  - `static class LegacyLayoutMigration { static double RightPanelWidthToRatio(double rightWidth, double totalWidth); }`

- [ ] **Step 1: 写失败测试**

```csharp
// 追加到 tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs
    [Fact]
    public void Right_Panel_Is_No_Longer_A_Separate_TabControl()
    {
        var doc = Shell();

        doc.Descendants(P + "TabControl")
            .Where(tc => ((string?)tc.Attribute("ItemsSource"))?.Contains("RightTabs", StringComparison.Ordinal) == true)
            .Should().BeEmpty("右栏已并入同一停靠树；左右两个宿主会让布局保存出现两份真相");
    }

    [Fact]
    public void Right_Panel_Column_Is_Gone()
    {
        var doc = Shell();

        doc.Descendants(P + "ColumnDefinition")
            .Should().NotContain(cd => ((string?)cd.Attribute(X + "Name")) == "RightPanelColumn",
                "列宽持久化改由停靠树承担，旧列必须移除否则会留下无人读写的死配置");
    }
```

```csharp
// 追加到 tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewLayoutTests.cs
    [Fact]
    public void Hidden_View_Stays_In_The_Layout_Model_So_It_Can_Be_Restored()
    {
        var vm = AppShellViewModelTests.NewVm();

        vm.ShowDbcTab = false;

        // §5.4：Hide 只从布局隐藏，保留可唤回状态——不得从模型移除。
        vm.MainTabs.Select(t => t.ViewTypeId).Should().Contain("dbc",
            "隐藏不等于关闭；从模型移除会让用户无法通过菜单恢复");
    }
```

```csharp
// 追加到 tests/PeakCan.Host.App.Tests/Workspace/AvalonDockLayoutSnapshotTests.cs
    [Fact]
    public void Legacy_Right_Panel_Width_Becomes_Split_Ratio()
    {
        // §8.4：旧右栏宽度必须映射为分隔比例，不得丢弃、不得写 0（评审 B2）。
        // 300px 右栏 + 1200px 总宽 → 右栏约占 25%。
        var ratio = LegacyLayoutMigration.RightPanelWidthToRatio(rightWidth: 300, totalWidth: 1200);

        ratio.Should().BeApproximately(0.25, 0.01);
    }

    [Fact]
    public void Legacy_Right_Panel_Width_Clamps_To_Sane_Range()
    {
        // 非法值不得产生 0 或 1 的极端比例。
        var tooSmall = LegacyLayoutMigration.RightPanelWidthToRatio(rightWidth: 0, totalWidth: 1200);
        var tooBig = LegacyLayoutMigration.RightPanelWidthToRatio(rightWidth: 5000, totalWidth: 1200);

        tooSmall.Should().BeGreaterThan(0).And.BeLessThan(0.5);
        tooBig.Should().BeGreaterThan(0.5).And.BeLessThan(1);
    }
```

- [ ] **Step 2: 跑测试确认 RED**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellDockShellTests|FullyQualifiedName~Legacy_Right_Panel"
```
Expected: 右栏测试与宽度测试失败。

- [ ] **Step 3: 改 XAML**

删掉 `AppShell.xaml` 的 `RightPanelColumn`（约 :263）、`GridSplitter`（约 :295）、右栏 `TabControl`（约 :296-304），Grid 改成单列，主 `DockingManager` 占满。

- [ ] **Step 4: 旧宽度映射**

```csharp
// src/PeakCan.Host.App/Workspace/Wpf/LegacyLayoutMigration.cs
namespace PeakCan.Host.App.Workspace.Wpf;

/// <summary>
/// 旧布局字段到停靠树的映射（§8.4）。本批只做右栏宽度→分隔比例。
/// <para>
/// 旧 <c>RightPanelColumn.Width</c> 是 GridSplitter 的像素列宽；换壳后该列消失，
/// 必须映射为初始分隔比例，否则用户调过的宽度每次重启都丢。
/// </para>
/// </summary>
public static class LegacyLayoutMigration
{
    private const double MinRatio = 0.15;
    private const double MaxRatio = 0.75;

    public static double RightPanelWidthToRatio(double rightWidth, double totalWidth)
    {
        if (totalWidth <= 0) return 0.3;
        var ratio = rightWidth / totalWidth;
        if (double.IsNaN(ratio) || ratio <= 0) return MinRatio;
        return Math.Clamp(ratio, MinRatio, MaxRatio);
    }
}
```

- [ ] **Step 5: 可见性桥接**

```csharp
// src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewLayoutFlow.partial.cs —— 追加
    /// <summary>
    /// 供 AppShell 订阅：主标签可见性变化时，通知停靠壳折叠/展开对应视图（§5.4 Hide）。
    /// 可见性是视图层真相，停靠壳是承载——本事件只做桥接，不改变 <see cref="TabSpec.IsVisible"/>。
    /// </summary>
    internal event Action<string, bool>? MainTabVisibilityChanged;

    private void RaiseMainTabVisibilityChanged(string viewTypeId, bool visible)
        => MainTabVisibilityChanged?.Invoke(viewTypeId, visible);
```

在 `SetMainTabVisible` 末尾（`MainTabs[index].IsVisible = value;` 之后）追加：

```csharp
        RaiseMainTabVisibilityChanged(MainTabs[index].ViewTypeId, value);
```

`AppShell.xaml.cs` 订阅：

```csharp
    shell.MainTabVisibilityChanged += (viewTypeId, visible) =>
        _viewController?.SetVisible(viewTypeId, visible);
```

- [ ] **Step 6: 跑测试确认 GREEN**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellDockShellTests|FullyQualifiedName~AppShellViewLayoutTests|FullyQualifiedName~Legacy_Right_Panel"
```
Expected: 全绿。

- [ ] **Step 7: 手工冒烟**

```bash
dotnet run --project src/PeakCan.Host.App
```
检查：右栏三个视图与主区域在同一停靠树；把「发送」拖到主区域叠 Tab；隐藏「DBC」后通过菜单能唤回；重启后布局与右栏宽度都在。

- [ ] **Step 8: 提交（仅当用户授权）**

```bash
git add src/PeakCan.Host.App/ tests/PeakCan.Host.App.Tests/
git commit -m "feat(workspace): merge right panel into dock tree with legacy width migration"
```

---

### Task 11: 入口映射基线 + 覆盖性对账

**Files:**
- Modify: `docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json`
- Modify: `tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs`
- Modify: `src/PeakCan.Host.App/Workspace/EntryBaseline/EntryBaselineStore.cs`（解析新字段）

**Interfaces:**
- Consumes: Task 6 的 `WorkspaceViewCatalog`
- Produces: 基线每条记录新增 `currentLocation`、`migrationStatus`；对账测试新增覆盖性校验

- [ ] **Step 1: 先看现有 Store 与 record 定义**

```bash
grep -n "record WorkspaceEntry" -A 20 src/PeakCan.Host.App/Workspace/EntryBaseline/EntryBaselineStore.cs
```

- [ ] **Step 2: 写失败测试**

```csharp
// 追加到 tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs
    [Fact]
    public void Every_View_Location_In_The_Entry_Map_Exists_In_The_View_Catalog()
    {
        var catalog = WorkspaceViewCatalog.Build(AppShellViewModelTests.NewVm());
        var known = catalog.All.Select(d => d.ViewTypeId).ToHashSet(StringComparer.Ordinal);

        var mapViewLocations = EntryBaselineStore.Load(EntryMapJson)
            .Select(e => e.NewLocation)
            .Where(l => l.StartsWith("view:", StringComparison.Ordinal))
            .Select(l => l["view:".Length..])
            .Distinct(StringComparer.Ordinal)
            .ToList();

        mapViewLocations.Should().NotBeEmpty();
        foreach (var raw in mapViewLocations)
        {
            var viewTypeId = raw.Split('#')[0];
            known.Should().Contain(viewTypeId,
                $"入口映射声明了 view:{raw}，但视图目录里没有该 viewTypeId；"
                + "目录是唯一入口来源（§4.1），映射不得指向不存在的视图");
        }
    }

    [Fact]
    public void NewLocation_Is_Not_Rewritten_To_A_Command_To_Dodge_Reconciliation()
    {
        // 评审 B7：不得把 view:* 改名 command:* 来"修对账"——那会丢最终目标。
        var baseline = EntryBaselineStore.Load(EntryMapJson);

        foreach (var entry in baseline.Where(e => e.MigrationStatus == "pending"))
        {
            entry.NewLocation.Should().StartWith("view:",
                $"'{entry.OldEntryId}' 标为 pending 但 newLocation 不是视图——"
                + "最终目标必须保留，现状用 currentLocation 记录（§9.4）");
            entry.CurrentLocation.Should().NotBeNullOrWhiteSpace(
                $"'{entry.OldEntryId}' 标为 pending 必须给出当前归属");
        }
    }

    [Fact]
    public void Verification_For_Migrated_Entries_Is_Semantically_Related()
    {
        // 评审 B3：只验名字存在不够。禁止把非连接类入口挂到 §13.2 的
        // Start/Stop（#8）或资源恢复（#7）这类全局项上。
        var baseline = EntryBaselineStore.Load(EntryMapJson);
        var globalOnlyItems = new[] { "13.2#7", "13.2#8", "13.2#10" };

        var offenders = baseline
            .Where(e => e.EntryKind is "menu" or "toolbar" or "shortcut")
            .Where(e => globalOnlyItems.Contains(e.Verification))
            .Where(e => !e.OldEntryId.Contains("Connect", StringComparison.OrdinalIgnoreCase)
                        && !e.OldEntryId.Contains("Disconnect", StringComparison.OrdinalIgnoreCase)
                        && !e.OldEntryId.Contains("Session", StringComparison.OrdinalIgnoreCase))
            .ToList();

        offenders.Should().BeEmpty(
            "这些入口与全局 Start/Stop 或资源恢复无关，挂到对应 13.2 项是假覆盖；"
            + "应改指具体测试类或语义相符的验收项");
    }
```

- [ ] **Step 3: 跑测试确认 RED**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EntryBaselineReconciliationTests"
```
Expected: 新测试失败。

- [ ] **Step 4: 扩展 Store 与 JSON**

`EntryBaselineStore` 的 record 加两个可空字段（默认 null），解析时容忍缺失。

JSON 修改规则（**逐条核对 `sourceEvidence`，不得批量替换**）：
- 已迁入本批的 7 个视图（`trace`、`dbc`、`replay`、`script`、`send`、`signal.data`、`stats`）：`migrationStatus = "migrated"`。
- 未迁入的视图（`traceviewer`、`uds.online`、`bench`、`hil`、`ecu.editor`、`multiframe`、`record`）：`migrationStatus = "pending"`，`newLocation` **保持 `view:*` 不变**，`currentLocation` 填当前窗口命令（如 `window:Uds`）。
- 修正 `cmd:NewScript` 的 verification：从 `13.2#8` 改为指向真实覆盖它的测试类（先 `grep -rn "NewScript" tests/` 找实际测试；没有就新增一条并指向它）。

- [ ] **Step 5: 跑测试确认 GREEN**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EntryBaselineReconciliationTests|FullyQualifiedName~ShellEntryExtractorTests"
```
Expected: 全绿。

- [ ] **Step 6: 更新验收文档**

在 `docs/superpowers/specs/2026-11-29-workspace-spike-checklist.md` 的 E 节把「真实应用工作台的停靠接入（`AppShell` 未改）」改为「第 1 批已接入主区域与右栏；H1/H2/H5/H6/H7/H8 的真实路径现在可执行」。**不得**顺手把任何 H 项标成通过——那需要人工签字。

- [ ] **Step 7: 提交（仅当用户授权）**

```bash
git add docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json docs/superpowers/specs/2026-11-29-workspace-spike-checklist.md src/PeakCan.Host.App/Workspace/EntryBaseline/EntryBaselineStore.cs tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs
git commit -m "docs(workspace): record current vs target entry locations and enforce verification relevance"
```

---

## Self-Review

**1. Spec coverage**

| Spec 要求 | 覆盖任务 |
|---|---|
| §4.1 视图目录是唯一入口来源（稳定 ID、能力、单/多实例、默认放置、工厂、菜单） | Task 1、Task 6 |
| §4.1 导航不得依赖固定 Tab 下标；快捷键按稳定 ID 解析 | Task 3 |
| §4.2 AppShell 是 UI 组合根，允许引用承载库 | Task 7 |
| §4.2 添加/唤回/关闭视图；维护布局树 | Task 4、Task 5、Task 8 |
| §4.2 移动时保持同一 View/ViewModel 实例 | Task 4（契约）+ Task 5（`Activate_Twice_Does_Not_Rebuild_Instance`） |
| §5.1 `viewTypeId` / `viewInstanceId` 分离；五态状态机；`IsAttached` 不承担状态机 | Task 1、Task 4、Task 5 |
| §5.1 第 1 批 Trace 按 Single 注册 | Task 6（`Catalog_Registers_Trace_As_Single_Until_FanOut_Lands`） |
| §5.2 解析 → Materialize → 激活；单例只激活不重建；失败占位可重试 | Task 5 |
| §5.3 移动不改变实例；布局真相是承载库当前树；保存前回写 | Task 5、Task 9 |
| §5.4 关闭两层语义（去向 + 修饰动作） | Task 2、Task 5 |
| §8.3a 本批不做 workspace 文件 | Task 9（只用 `LayoutStateDto` 快照） |
| §8.4 旧右栏宽度映射为分隔比例 | Task 10 |
| §9.4 入口映射：`currentLocation`/`migrationStatus`、`newLocation` 不改名、verification 覆盖性 | Task 11 |
| §12.2 第 1 批：停靠骨架 + 视图目录 + 功能映射基线 | Task 1–11 |
| §13.1 视图目录：稳定 ID、单/多实例、菜单生成、唤回和关闭策略 | Task 1、Task 2、Task 5、Task 6 |
| §13.1 插入新视图后旧快捷键仍指向原目标 | Task 3（`Show_Commands_Still_Land_On_The_Same_Tabs`） |

**未覆盖且有意不覆盖**（属后续批次，不得在本批汇报中声称已完成）：
- §5.3 跨显示器/DPI 浮动窗几何恢复（约束已写入 spec，本批只做停靠，不做浮动窗几何持久化）
- §5.4 空工作区与「窗口」菜单唤回入口（本批**临时保留**旧「至少保留一个主标签」约束）
- §8.1–8.3 完整 workspace 文件、旧布局一次性导入、资源指纹与恢复计划
- §13.1 旧布局幂等导入的反向测试（依赖 workspace 文件批次）
- §9.2 七套命名布局预设、§9.3 默认浮动视图
- §13.2 真实鼠标拖拽自动化（本批只有手工冒烟）
- Trace 多实例与 `TraceService` 扇出、Signal 拆分 `signal.graphics`

**2. Placeholder scan**

无 TBD/TODO。标注「实现者注意」的四处是**必须回源码确认的具体项**，均已给出确认命令或判定方式：
- Task 3：`TabSpec` 现有签名
- Task 4：`AvalonDockWorkspaceHost` 私有字段名与 `Require` 签名
- Task 6：视图类名、`_xcpViewModel` 字段是否存在
- Task 7：`MakeTabsPane`/`MakeSplit` 的具体 AvalonDock API

**3. Type consistency**

- `ViewDescriptor` 在 Task 1 定义、Task 6 使用，字段一致（**关闭策略已移出**，Task 2 独立定义）
- `ViewClosePolicy` 在 Task 2 定义、Task 5 消费
- `ViewInstanceState` 在 Task 5 定义并消费
- `WorkspaceViewController` 在 Task 5 定义、Task 8/10 消费；构造签名 `(registry, host, closePolicyResolver, domainStop)` 三处一致
- `IWorkspaceDockHost` 在 Task 4 加 3 个成员；`ApplyModel`/`Manager`/`HasAnchorFor` 在 Task 7 加到实现类（不在接口上）；Task 9 用 `Manager`
- `LayoutStateDto` 在 Task 9 追加 `DockLayoutJson`（末尾带默认值），Task 10 沿用

**4. Review Focus 对应**

| Review Focus | 对应测试 |
|---|---|
| 1. 首次激活早于 Materialize | Task 5 `Activate_On_NotCreated_Instance_Materializes_First` |
| 2. 拖动后重启丢布局 | Task 9 `Capture_Reflects_Current_Layout_Not_Stale_Model` + Task 8 手工冒烟 |
| 3. Ctrl+1..5 指向漂移 | Task 3 `Show_Commands_Still_Land_On_The_Same_Tabs` |
| 4. 隐藏视图唤回丢实例 | Task 5 `Hidden_View_Reactivate_Reuses_Same_Instance` |
| 5. 懒加载退化为启动即建 | Task 5 `Only_First_View_Is_Materialized_On_Startup` |
| 6. 旧右栏宽度被丢弃 | Task 10 `Legacy_Right_Panel_Width_Becomes_Split_Ratio` |

**5. 与第 1 版的差异（可追溯）**

| 评审发现 | 第 1 版问题 | 第 2 版处置 |
|---|---|---|
| A1 | `enum ViewClosePolicy { Hide, Deactivate, DomainStop, Confirm }` | Task 2 两层建模 |
| A2 | Trace 注册 `Multiple`，工厂返回单例 | Task 6 注册 `Single` + 测试钉住 |
| A3 | `Activate` 在 `Attach` 前 | Task 5 `Activate` 先 `Materialize` |
| A4 | 右栏写死索引、页面命令绑单例 | Task 3 右栏索引来自 ID 查找；`ShortcutFlow` 本批不动（顺序未变，Task 10 再统一） |
| A5 | 无回写，右栏宽度写 0 | Task 9 回写；Task 10 宽度映射 |
| A6 | 无状态机 | Task 5 五态状态机 |
| A7 | 旧约束与空工作区冲突 | 本批临时保留旧约束，在「未覆盖」明示 |
| A8 | Replay 关闭顺序不可执行 | 已在 spec 子文档修正；本批 Replay 尚未迁入，策略在 Task 8 预留 |
| A9 | 第 1 批固化错误骨架 | 身份/关闭/激活/回写四项已在第 1 批做对 |
| A10 | Trace 数据来源表述不同步 | spec 子文档已修正 |
| B1 | `signal` vs `signal.data` | Task 3/6 统一用 `signal.data` |
| B2 | 无导入、宽度写 0 | Task 9 写 `RightPanelColumn.Width.Value`；Task 10 映射比例 |
| B3 | verification 只验名字 | Task 11 覆盖性测试 |
| B4 | 导入语义不完整 | 本批不做导入（§8.3a），语义留在 spec §8.4 |
| B5 | 临时文件策略冲突 | 本批不引入 `WorkspaceFileStore`；spec §8.3 已改 |
| B6 | 声称覆盖但无测试 | Task 11 删除未覆盖声称；导入测试留给工作区批次 |
| B7 | 改名丢最终目标 | Task 11 `currentLocation` + `migrationStatus` |
| B8 | Ctrl+S 边界不清 | 本批不改保存命令；spec §9.1 已记录 |

---

## Execution Handoff

计划完成并已整体重写（第 2 版）。执行方式由用户选择：

- **Subagent-driven**（推荐）：11 个任务里 Task 5/8/9/10 是高风险改动（状态机、XAML 换壳、布局回写、右栏合并），独立评审能挡住「测试绿但界面坏」这类问题。
- **Native**：我在本会话逐任务实现，最后派一次整分支评审。
