# 工作台 §12.2 第 4 批（4c）：UDS 组合关闭语义 实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 关闭最后一个 `uds.*` 视图时，停止 5 类在途工作；只关其中几个时什么都不停。刷写中关最后一个要先确认，点「否」零副作用。

**Architecture:** 不新建平行机制，补完既有的 `ViewClosePolicy` 编排。三处改动：`WorkspaceViewController.TryClose` 的 `confirm` 委托从 `Func<ViewClosePolicy, bool>` 改为 `Func<string, ViewClosePolicy, bool>`（让它能拿到实例 ID 做条件确认）；构造器的 `domainStop` 从 `Action` 改为 `Action<string>`（让它能按视图分派）；`AppShell.ResolveClosePolicy` 为 `uds.*` 返回 `RemoveWithStop()` 还是 `Remove()`，由「是不是最后一个存活的 uds 实例」决定。再加一个产品级关闭命令，否则验收根本执行不了。

**Tech Stack:** .NET 10 / WPF / C# 13 / CommunityToolkit.Mvvm / xUnit + FluentAssertions

**Spec:** `docs/superpowers/specs/2026-12-01-workspace-uds-design.md` §5（§5.1 触发条件、§5.2 实现挂点、§5.2.1–§5.2.4、§5.2a 产品关闭入口、§5.3 刷写确认、§5.4 停止顺序）。

**这是 4 份计划中的第 3 份，但建议第 2 个执行**（4a → **4c** → 4b → 4d）。理由：本份改的是 `TryClose` 与 `WorkspaceViewController` 构造器的**公开签名**，先落地，4b 写视图时就不用返工。本份不依赖 4a。

## Global Constraints

- **提交纪律**：每个任务的「Commit」步骤**仅在用户明确授权提交时执行**。未授权时把改动留在工作区，并在 SDD 台账记录 `未提交`。不得自行 commit/push。
- **只跑定向测试**：禁止全量 `dotnet test`。每个任务只跑本任务列出的 `--filter`。用户曾因跑全量测试发火。
- **TDD**：每个任务先写失败测试（RED），跑出预期失败，再写最小实现（GREEN）。测试必须「去掉修复就变红」。
- **注释语言**：面向用户/业务逻辑用中文；技术 API、外部接口、协议字段用英文。
- **不许静默降级**：异常要么处理，要么显式上报，禁止 `catch { }` 吞掉。
- **`TreatWarningsAsErrors=true` + `AnalysisMode=Recommended` + `EnforceCodeStyleInBuild=true`**。IDE0059/IDE0052/CA1051/CA1822/xUnit1031/CS0162 都是**编译错误**。
- **确认必须在停止之前**：`TryClose` 现有的顺序（Confirm → DomainStop → 宿主移除）不得改动。改顺序就等于「先停再问」，用户点「否」时五项已经停了。
- **AvalonDock 类型只允许出现在 `Workspace/Wpf/AvalonDockWorkspaceHost.cs`**（既有守卫 `AvalonDockIsolationTests`）。

## 本计划作出的四项裁决

| 决策点 | 裁决 | 理由 | 错了的代价 |
|---|---|---|---|
| spec §5.2.1 说 `confirm` 改成 `Func<string, ViewClosePolicy, bool>` | **照做**，但同时保留一个 `Func<ViewClosePolicy, bool>` 的兼容重载 | 全仓库有 **9 处** `new WorkspaceViewController(...)` 与 **12 处** `TryClose(...)` 调用（含测试）。直接改签名会让全部红，而那些调用点大多与 UDS 无关（Trace 的显式移除、隐藏、既有回放测试）。加一个把 ID 丢弃的兼容重载，既有调用点一行不改 | 多一个重载。若将来发现「丢弃 ID 的调用点其实需要 ID」，要逐个迁移——但那时是功能需求，不是返工 |
| spec §5.2.4 说新增 `WorkspaceViewController.HasOtherLiveInstanceOfPrefix(instanceId, prefix)` | **改为 `HasOtherLiveInstanceOfType(string instanceId, string typePrefix)`**，且只比对**类型 ID**，不比对实例 ID | UDS 全是 `Single` 实例策略，实例 ID 恒等于类型 ID。但拿实例 ID 做前缀匹配会在多实例视图（Trace）上误判——`trace#2` 不以 `uds.` 开头，看着没问题，但同样的方法若被别处复用就会出错。按类型 ID 比对是语义正确的判据 | 若将来 UDS 改成多实例，要重新定义「最后一个」的含义。属新增需求 |
| spec 没说「存活」是否包含 `Hidden` | **包含**（`Visible` + `Hidden` 都算活着） | `Hidden` 的实例保留、可唤回，且 `StopForWindowClose` 会断掉它背后的 TesterPresent。把它当「已死」会让「用户折叠了 uds.did、只留着 uds.session」这种情况在关 session 时不停止——那是漏停 | 用户折叠所有 UDS 视图后仍算「活着」，关最后一个才停。符合直觉 |
| spec §3.2 说关闭 `uds.session` 时若有未保存的通信参数编辑要确认 | **做，但确认逻辑放在 `AppShell` 的 confirm 委托里，不放 `TransportParamsViewModel`** | `TransportParamsViewModel` 不认识 `IMessageBoxPrompt`，也不该认识——它是纯面板 VM。确认是壳的职责（与刷写确认同一处） | 若将来别处也需要「未保存编辑」确认，要抽一个共用谓词。一处小重构 |

## Review Focus

1. **刷写中点「否」后视图还是没了** —— 确认被放在 `DomainStop` 之后、或 `TryClose` 在 `confirm` 返回 false 后仍继续执行，用户的选择就成了假选择。对应 Task 2 的 `Cancelling_The_Confirmation_Leaves_The_View_Visible_And_Nothing_Stopped`。
2. **关掉 uds.did 但 uds.dtc 还开着，TesterPresent 被断了** —— policy 解析没判「是不是最后一个」。对应 Task 3 的 `Closing_One_Uds_View_While_Another_Is_Open_Does_Not_Stop_Anything`。
3. **折叠（Hidden）的 uds 视图被当成已死** —— 用户折叠了 uds.did、只留着 uds.session，关 session 时不停。对应 Task 3 的 `A_Hidden_Uds_Instance_Still_Counts_As_Alive`。
4. **同一个视图关两次，领域停止跑了两遍** —— `TryClose` 对已移除实例必须幂等返回 true。既有行为，本份的签名改动不得破坏它。对应 Task 2 的 `Closing_Twice_Does_Not_Repeat_The_Domain_Stop`。
5. **没有任何 UI 入口能关闭视图** —— 承载库的 Close/Hide 被禁用（`AvalonDockWorkspaceHost.cs:183-211`），不新增命令，§9.2 的真实 WPF 验收执行不了。对应 Task 5。

---

## 文件结构

**修改**

| 文件 | 改动 |
|---|---|
| `src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs` | `_domainStop` 改 `Action<string>`；`TryClose` 加 `Func<string, ViewClosePolicy, bool>` 重载；新增 `HasOtherLiveInstanceOfType` |
| `src/PeakCan.Host.App/AppShell.xaml.cs` | `ResolveClosePolicy` 处理 `uds.*`；`DomainStopForClose` 改带参并按视图分派；新增 `IsLastLiveUdsInstance` 与 UDS 确认 |
| `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewLayoutFlow.partial.cs` | 新增「关闭当前视图」命令 |
| `src/PeakCan.Host.App/AppShell.xaml` | 视图菜单加一项 |

**测试**

| 文件 | 职责 |
|---|---|
| `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceViewControllerTests.cs`（既有，扩充） | Task 1–2 |
| `tests/PeakCan.Host.App.Tests/Workspace/UdsViewCloseTests.cs`（新增） | Task 3 |
| `tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewModelUdsCloseTests.cs`（新增） | Task 4–5 |

---

## Task 1: `DomainStop` 接收视图 ID

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs:24, 33-42, 262-266`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceViewControllerTests.cs`

**Interfaces:**
- Consumes: 无
- Produces: `public WorkspaceViewController(WorkspaceViewRegistry, IWorkspaceDockHost, Func<string, ViewClosePolicy>, Action<string> domainStop)`

- [ ] **Step 1: 写失败测试**

在 `WorkspaceViewControllerTests` 里追加：

```csharp
    [Fact]
    public void Domain_Stop_Receives_The_Instance_Id_Being_Closed()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "uds.session", "诊断会话", "main", ViewCapability.None,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), new object())));
        var host = new InMemoryWorkspaceDockHost();

        string? stopped = null;
        var controller = new WorkspaceViewController(
            registry, host,
            _ => ViewClosePolicy.RemoveWithStop(),
            id => stopped = id);

        controller.Activate("uds.session");
        controller.TryClose("uds.session", _ => true);

        stopped.Should().Be("uds.session",
            "领域停止必须知道自己停的是哪个视图——无参 Action 只能全局停，"
            + "而 UDS 与 Replay 的停止规则完全不同");
    }
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Domain_Stop_Receives_The_Instance_Id"`
Expected: 编译失败，`error CS1660: Cannot convert lambda expression to type 'Action' because it is not a delegate type`（`id => ...` 无法赋给 `Action`）

- [ ] **Step 3: 改字段与构造器**

`WorkspaceViewController.cs`：

```csharp
    private readonly Action<string> _domainStop;
```

构造器：

```csharp
    public WorkspaceViewController(
        WorkspaceViewRegistry registry,
        IWorkspaceDockHost host,
        Func<string, ViewClosePolicy> closePolicyResolver,
        Action<string> domainStop)
```

> **同时保留一个兼容构造器**（见裁决表第一行）：
>
> ```csharp
>     /// <summary>
>     /// 兼容构造器：接受无参的领域停止委托，丢弃实例 ID。
>     /// <para>
>     /// 既有调用点（Trace 的显式移除、隐藏、非 UDS 的关闭测试）不关心「停的是哪个」，
>     /// 保留这个重载让它们一行不改。真正需要按视图分派的调用点用上面的主构造器。
>     /// </para>
>     /// </summary>
>     public WorkspaceViewController(
>         WorkspaceViewRegistry registry,
>         IWorkspaceDockHost host,
>         Func<string, ViewClosePolicy> closePolicyResolver,
>         Action domainStop)
>         : this(registry, host, closePolicyResolver, _ => domainStop())
>     {
>     }
> ```
>
> 两个构造器的参数列表只有最后一参类型不同，不会产生调用歧义。

- [ ] **Step 4: 改 `TryClose` 的调用**

```csharp
        if (policy.Modifiers.HasFlag(CloseModifier.DomainStop))
        {
            _domainStop(viewInstanceId);
        }
```

- [ ] **Step 5: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Domain_Stop_Receives_The_Instance_Id"`
Expected: PASS 1/1

- [ ] **Step 6: 跑既有控制器回归**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceViewControllerTests"`
Expected: 全绿。9 处构造点靠兼容重载保持源码兼容。

- [ ] **Step 7: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceViewControllerTests.cs
git commit -m "feat(workspace): pass the closing instance id to domain stop"
```

---

## Task 2: `confirm` 接收实例 ID（条件确认的前提）

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs:234-252`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceViewControllerTests.cs`

**Interfaces:**
- Consumes: Task 1 的构造器
- Produces:
  - `public bool TryClose(string viewInstanceId, Func<string, ViewClosePolicy, bool> confirm, ViewClosePolicy? policyOverride = null)`
  - 兼容重载：`public bool TryClose(string viewInstanceId, Func<ViewClosePolicy, bool> confirm, ViewClosePolicy? policyOverride = null)`

- [ ] **Step 1: 写失败测试**

追加三条：

```csharp
    [Fact]
    public void Confirm_Receives_The_Instance_Id()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "uds.flash", "刷写", "main", ViewCapability.None,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), new object())));
        var host = new InMemoryWorkspaceDockHost();
        var controller = new WorkspaceViewController(
            registry, host, _ => ViewClosePolicy.RemoveWithStopAndConfirm(), _ => { });

        string? confirmedId = null;
        controller.Activate("uds.flash");
        var closed = controller.TryClose("uds.flash", (id, _) => { confirmedId = id; return true; });

        closed.Should().BeTrue();
        confirmedId.Should().Be("uds.flash",
            "确认条件依赖运行时状态（是否刷写中、是否有未保存编辑），不拿到实例 ID 就没法判断");
    }

    [Fact]
    public void Cancelling_The_Confirmation_Leaves_The_View_Visible_And_Nothing_Stopped()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "uds.session", "诊断会话", "main", ViewCapability.None,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), new object())));
        var host = new InMemoryWorkspaceDockHost();
        var stopped = 0;
        var controller = new WorkspaceViewController(
            registry, host, _ => ViewClosePolicy.RemoveWithStopAndConfirm(), _ => stopped++);

        controller.Activate("uds.session");
        var closed = controller.TryClose("uds.session", (_, _) => false);

        closed.Should().BeFalse("用户点「否」时关闭必须取消");
        controller.StateOf("uds.session").Should().Be(ViewInstanceState.Visible,
            "取消必须零副作用——视图还在");
        stopped.Should().Be(0,
            "确认在停止之前：点「否」时五项一项都不能停");
    }

    [Fact]
    public void Closing_Twice_Does_Not_Repeat_The_Domain_Stop()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "uds.session", "诊断会话", "main", ViewCapability.None,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), new object())));
        var host = new InMemoryWorkspaceDockHost();
        var stopped = 0;
        var controller = new WorkspaceViewController(
            registry, host, _ => ViewClosePolicy.RemoveWithStop(), _ => stopped++);

        controller.Activate("uds.session");
        controller.TryClose("uds.session", (_, _) => true);
        controller.TryClose("uds.session", (_, _) => true);

        stopped.Should().Be(1, "关一个已经关掉的视图不得重复领域停止（幂等）");
    }
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Confirm_Receives_The_Instance_Id|FullyQualifiedName~Cancelling_The_Confirmation_Leaves|FullyQualifiedName~Closing_Twice_Does_Not_Repeat"`
Expected: 编译失败，`error CS1593: Delegate 'Func<ViewClosePolicy, bool>' does not take 2 arguments`

- [ ] **Step 3: 改 `TryClose`**

```csharp
    /// <summary>
    /// 关闭视图。返回是否真的执行了关闭——确认被取消时返回 false 且无副作用。
    /// <para>
    /// <paramref name="confirm"/> 拿到实例 ID 与已解析的策略：UDS 的确认条件是运行时
    /// 状态（是否刷写中、通信参数是否有未保存编辑），不拿到 ID 就没法判断。
    /// </para>
    /// <para>
    /// <paramref name="policyOverride"/> 供「显式移除」命令使用：Trace 的关闭按钮是 Hide
    /// （§3.6），只有显式移除才传 <c>ViewClosePolicy.Remove()</c>。
    /// </para>
    /// </summary>
    public bool TryClose(
        string viewInstanceId,
        Func<string, ViewClosePolicy, bool> confirm,
        ViewClosePolicy? policyOverride = null)
    {
        ArgumentNullException.ThrowIfNull(confirm);

        if (StateOf(viewInstanceId) is ViewInstanceState.Removed)
        {
            return true;
        }

        var policy = policyOverride ?? _closePolicyResolver(viewInstanceId);

        // §5.4：Confirm 是前置修饰。取消 → 什么都没发生。
        if (policy.Modifiers.HasFlag(CloseModifier.Confirm) && !confirm(viewInstanceId, policy))
        {
            return false;
        }
        // ...以下不变...
    }

    /// <summary>
    /// 兼容重载：丢弃实例 ID。既有调用点（Trace 的显式移除、隐藏、非 UDS 的关闭测试）
    /// 不关心「关的是哪个」，保留这个重载让它们一行不改。
    /// </summary>
    public bool TryClose(
        string viewInstanceId,
        Func<ViewClosePolicy, bool> confirm,
        ViewClosePolicy? policyOverride = null)
        => TryClose(viewInstanceId, (_, policy) => confirm(policy), policyOverride);
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceViewControllerTests"`
Expected: PASS 全绿（含既有 12 条 TryClose 用例）

- [ ] **Step 5: 反向验证**

把 `!confirm(viewInstanceId, policy)` 改成 `!confirm(viewInstanceId, policy)` **之后再补一行 `_domainStop(viewInstanceId);`**（模拟「先停再问」），重跑。
Expected: `Cancelling_The_Confirmation_Leaves_The_View_Visible_And_Nothing_Stopped` 变红（`stopped` 变成 1）。
改回后重跑，恢复绿。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceViewControllerTests.cs
git commit -m "feat(workspace): let the close confirmation see the instance id"
```

---

## Task 3: 存活判定与 `uds.*` 的 policy 解析

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs`（新增 `HasOtherLiveInstanceOfType`）
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs:1490-1506`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/UdsViewCloseTests.cs`

**Interfaces:**
- Consumes: Task 1、2 的控制器签名
- Produces:
  - `public bool WorkspaceViewController.HasOtherLiveInstanceOfType(string viewInstanceId, string viewTypeId)`
  - `AppShell.ResolveClosePolicy` 对 `uds.*` 返回 `RemoveWithStop()` 或 `Remove()`

- [ ] **Step 1: 写失败测试**

新建 `tests/PeakCan.Host.App.Tests/Workspace/UdsViewCloseTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// §5.1 / §5.2.4：最后一个 uds.* 关闭时才停 5 项。存活判定决定 policy，
/// policy 决定停不停——所以这里测的是「活着」的定义。
/// </summary>
public sealed class UdsViewCloseTests
{
    private static readonly string[] UdsViewIds =
        ["uds.session", "uds.did", "uds.routine", "uds.dtc", "uds.flash", "uds.logAnalysis"];

    private static (WorkspaceViewController Controller, InMemoryWorkspaceDockHost Host) NewController()
    {
        var registry = new WorkspaceViewRegistry();
        foreach (var id in UdsViewIds)
        {
            registry.Register(new ViewDescriptor(
                id, $"标题-{id}", "main", ViewCapability.None,
                ViewInstancePolicy.Single, DefaultPlacement.Docked,
                _ => new ViewInstance(new object(), new object())));
        }
        var host = new InMemoryWorkspaceDockHost();
        return (new WorkspaceViewController(registry, host, _ => ViewClosePolicy.Hide(), _ => { }), host);
    }

    [Fact]
    public void A_Visible_Instance_Counts_As_Alive()
    {
        var (controller, _) = NewController();
        controller.Activate("uds.session");
        controller.Activate("uds.did");

        controller.HasOtherLiveInstanceOfType("uds.session", "uds.did")
            .Should().BeFalse("HasOther 问的是「除了我之外」");
        controller.HasOtherLiveInstanceOfType("uds.did", "uds.session")
            .Should().BeTrue("uds.session 可见，算活着");
    }

    [Fact]
    public void A_Hidden_Uds_Instance_Still_Counts_As_Alive()
    {
        var (controller, _) = NewController();
        controller.Activate("uds.session");
        controller.Activate("uds.did");
        controller.SetVisible("uds.did", visible: false);

        controller.StateOf("uds.did").Should().Be(ViewInstanceState.Hidden, "前置条件：确实折叠了");
        controller.HasOtherLiveInstanceOfType("uds.session", "uds.did")
            .Should().BeTrue(
                "折叠的实例保留、可唤回，且它背后的 TesterPresent 还在跑——"
                + "把它当已死会让关 uds.session 时漏停");
    }

    [Fact]
    public void A_Removed_Instance_Does_Not_Count_As_Alive()
    {
        var (controller, _) = NewController();
        controller.Activate("uds.session");
        controller.Activate("uds.did");
        controller.TryClose("uds.did", (_, _) => true, ViewClosePolicy.Remove());

        controller.StateOf("uds.did").Should().Be(ViewInstanceState.Removed);
        controller.HasOtherLiveInstanceOfType("uds.session", "uds.did")
            .Should().BeFalse("已经移除了，没有后台任务可停");
    }

    [Fact]
    public void A_Not_Created_Instance_Does_Not_Count_As_Alive()
    {
        var (controller, _) = NewController();
        controller.Activate("uds.session");

        // uds.did 在目录里但从未激活 → NotCreated
        controller.StateOf("uds.did").Should().Be(ViewInstanceState.NotCreated);
        controller.HasOtherLiveInstanceOfType("uds.session", "uds.did")
            .Should().BeFalse("从未物化的实例没有后台任务可停");
    }

    [Fact]
    public void An_Instance_Does_Not_Count_As_Its_Own_Other()
    {
        var (controller, _) = NewController();
        controller.Activate("uds.session");

        controller.HasOtherLiveInstanceOfType("uds.session", "uds.session")
            .Should().BeFalse("排除自己，否则永远「还有别的存活实例」，永远不停");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsViewCloseTests"`
Expected: 编译失败，`error CS1061: 'WorkspaceViewController' does not contain a definition for 'HasOtherLiveInstanceOfType'`

- [ ] **Step 3: 实现存活判定**

`WorkspaceViewController.cs`，放在 `ResolveTypeId` 附近：

```csharp
    /// <summary>
    /// 除了 <paramref name="viewInstanceId"/> 之外，是否还有**同类型**的存活实例。
    /// <para>
    /// 「存活」= <see cref="ViewInstanceState.Visible"/> 或 <see cref="ViewInstanceState.Hidden"/>。
    /// Hidden 算活着：实例保留、可唤回，它背后的在途工作（如 TesterPresent）仍在跑。
    /// NotCreated / Removed / Failed 都不算——没有后台任务可停。
    /// </para>
    /// <para>
    /// <b>按类型 ID 比对，不按实例 ID 前缀</b>：UDS 全是 Single 策略，实例 ID 恒等于类型 ID；
    /// 但前缀匹配在别的视图上会误判，类型比对才是语义正确的判据。
    /// </para>
    /// </summary>
    public bool HasOtherLiveInstanceOfType(string viewInstanceId, string viewTypeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(viewInstanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(viewTypeId);

        foreach (var (instanceId, state) in _states)
        {
            if (string.Equals(instanceId, viewInstanceId, StringComparison.Ordinal)) continue;
            if (state is not (ViewInstanceState.Visible or ViewInstanceState.Hidden)) continue;
            if (string.Equals(ResolveTypeId(instanceId), viewTypeId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsViewCloseTests"`
Expected: PASS 5/5

- [ ] **Step 5: 改 `AppShell` 的 policy 解析与领域停止**

`AppShell.xaml.cs`。`ResolveClosePolicy`：

```csharp
    private ViewClosePolicy ResolveClosePolicy(string viewInstanceId)
        => _viewController?.ResolveTypeId(viewInstanceId) switch
        {
            // §5.4 典型组合：Trace 隐藏；Replay/Script 移除且停领域任务并确认。
            // Trace 的「移除」走显式命令（TryClose 的 policyOverride），不走这里。
            "trace" => ViewClosePolicy.Hide(),
            "replay" => ViewClosePolicy.RemoveWithStopAndConfirm(),
            "script" => ViewClosePolicy.RemoveWithStopAndConfirm(),
            // §5.2.3：UDS 一族看「是不是最后一个」——最后一个才停 5 项。
            // 注意「是不是最后一个」先于「是不是 flash」：关 uds.flash 本身时，
            // 若还有别的 uds.* 同伴，policy 是 Remove()，不停也不确认。
            { } t when t.StartsWith("uds.", StringComparison.Ordinal) =>
                IsLastLiveUdsInstance(viewInstanceId)
                    ? ViewClosePolicy.RemoveWithStop()
                    : ViewClosePolicy.Remove(),
            _ => ViewClosePolicy.Hide(),
        };

    /// <summary>
    /// 该实例是不是「最后一个存活的 uds.*」。判据见
    /// <see cref="WorkspaceViewController.HasOtherLiveInstanceOfType"/>：Visible 与 Hidden 都算活着。
    /// </summary>
    private bool IsLastLiveUdsInstance(string viewInstanceId)
    {
        if (_viewController is null) return false;
        foreach (var typeId in UdsViewTypeIds)
        {
            if (_viewController.HasOtherLiveInstanceOfType(viewInstanceId, typeId)) return false;
        }
        return true;
    }

    private static readonly string[] UdsViewTypeIds =
        ["uds.session", "uds.did", "uds.routine", "uds.dtc", "uds.flash", "uds.logAnalysis"];
```

`DomainStopForClose`：

```csharp
    /// <summary>
    /// 按视图分派的领域停止（§5.2.2）。**只负责停，不负责问**——确认已在
    /// <see cref="ConfirmClose"/> 里做过，且一定发生在停止之前。
    /// </summary>
    private void DomainStopForClose(string viewInstanceId)
    {
        var typeId = _viewController?.ResolveTypeId(viewInstanceId);
        if (typeId is null || !typeId.StartsWith("uds.", StringComparison.Ordinal)) return;

        if (DataContext is not AppShellViewModel shell) return;

        // §5.4：顺序是会话 → 刷写 → DTC → 日志分析 → 通信参数轮询。
        // 会话先失效能防止晚到的 0x27 握手把「已解锁」写回共享单例；
        // 刷写次之（它有原生句柄要释放）；其余是取消类操作。
        shell.Uds.Session.StopForWindowClose();
        shell.Uds.Flash.StopForWindowClose();
        shell.Uds.Dtc.StopForWindowClose();
        shell.Uds.LogAnalysis?.StopForWindowClose();
        shell.Uds.Params.StopPolling();
    }
```

构造器处（`AppShell.xaml.cs:709-710`）保持不变——它已经传 `DomainStopForClose`，签名改了就自动对上。

- [ ] **Step 6: 跑定向回归**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsViewCloseTests|FullyQualifiedName~WorkspaceViewControllerTests"`
Expected: 全绿

- [ ] **Step 7: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs \
        src/PeakCan.Host.App/AppShell.xaml.cs \
        tests/PeakCan.Host.App.Tests/Workspace/UdsViewCloseTests.cs
git commit -m "feat(uds): stop the UDS domain only when the last view closes"
```

---

## Task 4: UDS 的条件确认（刷写中 + 通信参数未保存编辑）

**Files:**
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`（新增 `ConfirmClose`，替换构造器里传的 confirm 委托）
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewModelUdsCloseTests.cs`

**Interfaces:**
- Consumes: Task 2 的 `Func<string, ViewClosePolicy, bool>` 签名
- Produces: `private bool AppShell.ConfirmClose(string viewInstanceId, ViewClosePolicy policy)`

- [ ] **Step 1: 写失败测试**

新建 `tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewModelUdsCloseTests.cs`。这个文件测的是**谓词**，不是窗口——把判定逻辑抽成可独立调用的静态方法，才不依赖 WPF 实例：

```csharp
using FluentAssertions;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// §5.2.1 / §3.2：UDS 关闭的条件确认。判定本体是静态纯函数，
/// 便于脱离 WPF 实例断言「什么时候该问、问什么」。
/// </summary>
public sealed class AppShellViewModelUdsCloseTests
{
    [Fact]
    public void Closing_The_Last_Uds_View_While_Flashing_Asks_For_Confirmation()
    {
        var reason = AppShell.ClosePromptReasonForTest(
            isUdsView: true, isLastLiveUds: true, isFlashing: true, hasUnsavedTransportEdits: false);

        reason.Should().NotBeNull("刷写中关最后一个诊断视图会中止刷写，必须确认");
        reason.Should().Contain("刷写", "文案必须说清会发生什么");
    }

    [Fact]
    public void Closing_A_Uds_View_That_Is_Not_The_Last_Does_Not_Ask()
    {
        var reason = AppShell.ClosePromptReasonForTest(
            isUdsView: true, isLastLiveUds: false, isFlashing: true, hasUnsavedTransportEdits: false);

        reason.Should().BeNull(
            "关 uds.did 但 uds.session 还开着时刷写不受影响，不该打扰用户");
    }

    [Fact]
    public void Closing_The_Session_View_With_Unsaved_Transport_Edits_Asks()
    {
        var reason = AppShell.ClosePromptReasonForTest(
            isUdsView: true, isLastLiveUds: true, isFlashing: false, hasUnsavedTransportEdits: true);

        reason.Should().NotBeNull("通信参数有未应用编辑时关 uds.session，改动会丢，必须确认");
        reason.Should().Contain("通信参数");
    }

    [Fact]
    public void Closing_The_Last_Uds_View_When_Idle_Does_Not_Ask()
    {
        var reason = AppShell.ClosePromptReasonForTest(
            isUdsView: true, isLastLiveUds: true, isFlashing: false, hasUnsavedTransportEdits: false);

        reason.Should().BeNull("没有任何危险时不要打扰用户");
    }

    [Fact]
    public void Closing_A_Non_Uds_View_Never_Asks_Here()
    {
        var reason = AppShell.ClosePromptReasonForTest(
            isUdsView: false, isLastLiveUds: false, isFlashing: true, hasUnsavedTransportEdits: true);

        reason.Should().BeNull(
            "非 UDS 视图的条件确认归各自的分支（Replay/Script 走 policy 的 Confirm 修饰），"
            + "UDS 这条谓词不得越界");
    }

    [Fact]
    public void Flashing_Takes_Priority_Over_Unsaved_Edits_In_The_Message()
    {
        var reason = AppShell.ClosePromptReasonForTest(
            isUdsView: true, isLastLiveUds: true, isFlashing: true, hasUnsavedTransportEdits: true);

        reason.Should().Contain("刷写",
            "两个条件同时成立时，中止刷写是更严重的后果，文案必须先说它");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellViewModelUdsCloseTests"`
Expected: 编译失败，`error CS0117: 'AppShell' does not contain a definition for 'ClosePromptReasonForTest'`

- [ ] **Step 3: 实现谓词与确认**

`AppShell.xaml.cs` 加：

```csharp
    /// <summary>
    /// UDS 关闭的条件确认（§5.2.1）。返回 <c>null</c> = 不需要确认；非 null = 需要，
    /// 值是给用户看的原因（也是确认框正文的核心）。
    /// <para>
    /// 抽成静态纯函数：判定「什么时候该问」不依赖 WPF 实例，可以脱离窗口断言。
    /// 真正弹框由 <see cref="ConfirmClose"/> 做。
    /// </para>
    /// </summary>
    internal static string? ClosePromptReasonForTest(
        bool isUdsView, bool isLastLiveUds, bool isFlashing, bool hasUnsavedTransportEdits)
    {
        if (!isUdsView || !isLastLiveUds) return null;

        // 刷写优先：中止刷写比丢掉未应用的参数编辑严重得多。
        if (isFlashing)
            return "关闭最后一个诊断视图会立即中止正在进行的刷写。\n"
                 + "ECU 可能停留在编程会话，严重时需要重新刷写才能恢复。\n\n"
                 + "仍要关闭吗？";

        if (hasUnsavedTransportEdits)
            return "通信参数有未应用的编辑，关闭诊断会话视图会丢弃这些改动。\n\n"
                 + "仍要关闭吗？";

        return null;
    }

    /// <summary>
    /// 传给 <see cref="WorkspaceViewController.TryClose"/> 的确认委托。
    /// <para>
    /// 只在「关最后一个 uds.* 且有危险」时弹框。其余情况（Replay/Script 的 Confirm 修饰）
    /// 由 policy 决定是否走到这里——走到就说明该问。
    /// </para>
    /// </summary>
    private bool ConfirmClose(string viewInstanceId, ViewClosePolicy policy)
    {
        if (DataContext is not AppShellViewModel shell) return true;

        var typeId = _viewController?.ResolveTypeId(viewInstanceId);
        var isUdsView = typeId?.StartsWith("uds.", StringComparison.Ordinal) == true;

        var reason = ClosePromptReasonForTest(
            isUdsView: isUdsView,
            isLastLiveUds: isUdsView && IsLastLiveUdsInstance(viewInstanceId),
            isFlashing: shell.Uds.Flash.IsFlashing,
            hasUnsavedTransportEdits: shell.Uds.Params.HasUnsavedEdits);

        if (reason is null) return true;

        return Prompt.Confirm(
            shell.Uds.Flash.IsFlashing ? "刷写进行中" : "有未保存的编辑",
            reason,
            this);
    }
```

构造器里的 confirm 实参改成 `ConfirmClose`：

```csharp
        _viewController = new WorkspaceViewController(
            _viewRegistry, host, ResolveClosePolicy, DomainStopForClose);
```

> 构造器本身不用改——`WorkspaceViewController` 的构造器不收 confirm；confirm 是每次
> `TryClose` 调用时传的。所以 `ConfirmClose` 在**调用点**使用，见 Task 5 的命令。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellViewModelUdsCloseTests"`
Expected: PASS 6/6

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/AppShell.xaml.cs \
        tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewModelUdsCloseTests.cs
git commit -m "feat(uds): confirm before closing the last UDS view while flashing"
```

---

## Task 5: 产品关闭入口（否则验收执行不了）

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewLayoutFlow.partial.cs`
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`（订阅 VM 的关闭意图）
- Modify: `src/PeakCan.Host.App/AppShell.xaml:88-120`（视图菜单）
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewModelUdsCloseTests.cs`（追加）

**Interfaces:**
- Consumes: Task 4 的 `ConfirmClose`
- Produces:
  - `public string? ActiveViewInstanceId { get; private set; }`（VM 现在**丢掉**了 instanceId，必须补上）
  - `internal event Action? CloseActiveViewRequested`（VM → 壳）
  - `[RelayCommand] private void CloseActiveView()`

> **前置事实（必须先修）**：`AppShellViewModel.SetActiveViewInstance(string?, ViewDataSource?)`
> （`ViewModels/AppShellViewModel/MeasurementFlow.cs:85`）**只用了 dataSource，把 instanceId 丢了**。
> 注释里写着「保留参数是为了与宿主事件签名一一对应」，所以现在 VM 里没有任何
> `ActiveViewInstanceId` 属性——只有 `ActiveTraceInstanceId`（`ShortcutFlow.cs:44`），
> 那是 Trace 专用、由另一条路径写入的。本任务第一步就是把这个 ID 存下来。

- [ ] **Step 1: 写失败测试**

追加：

```csharp
    [Fact]
    public void The_Active_View_Instance_Id_Is_Retained()
    {
        var vm = AppShellViewModelTests.NewVm();

        vm.SetActiveViewInstance("uds.session", ViewDataSource.Realtime);

        vm.ActiveViewInstanceId.Should().Be("uds.session",
            "VM 现在把 instanceId 丢了，只留了 dataSource——"
            + "而「关闭当前视图」必须知道关的是哪个实例");
    }

    [Fact]
    public void The_Close_Command_Is_Disabled_When_There_Is_No_Active_View()
    {
        var vm = AppShellViewModelTests.NewVm();
        vm.SetActiveViewInstance(null, null);

        vm.CloseActiveViewCommand.CanExecute(null).Should().BeFalse(
            "没有活动视图时无从关闭，按钮必须置灰而不是点了报错");
    }

    [Fact]
    public void The_Close_Command_Raises_The_Request_When_A_View_Is_Active()
    {
        var vm = AppShellViewModelTests.NewVm();
        vm.SetActiveViewInstance("uds.session", ViewDataSource.Realtime);

        var raised = 0;
        vm.CloseActiveViewRequested += () => raised++;

        vm.CloseActiveViewCommand.Execute(null);

        raised.Should().Be(1,
            "命令只发意图，真正的 TryClose 由壳执行（VM 不认识控制器）");
    }
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~The_Close_Command"`
Expected: 编译失败，`error CS1061: 'AppShellViewModel' does not contain a definition for 'CloseActiveViewCommand'`

- [ ] **Step 3: VM 保留实例 ID**

`ViewModels/AppShellViewModel/MeasurementFlow.cs:85` 的 `SetActiveViewInstance`：

```csharp
    /// <summary>
    /// 当前活动视图的实例 ID；null = 无活动内容。
    /// <para>
    /// 2c 时这个参数被刻意丢弃（当时只需要 dataSource），4c 的「关闭当前视图」
    /// 必须知道关的是哪个实例，所以现在把它存下来。
    /// </para>
    /// </summary>
    public string? ActiveViewInstanceId { get; private set; }

    public void SetActiveViewInstance(string? instanceId, ViewDataSource? dataSource)
    {
        ActiveViewInstanceId = instanceId;
        ActiveDataSource = dataSource;
        OnPropertyChanged(nameof(ActiveDataSource));
        OnPropertyChanged(nameof(ActiveViewInstanceId));
        OnPropertyChanged(nameof(MeasurementStatusText));
        // 活动视图变了，「关闭当前视图」的可用性跟着变。
        CloseActiveViewCommand.NotifyCanExecuteChanged();
    }
```

> 原方法的三行既有逻辑（赋 `ActiveDataSource`、两个 `OnPropertyChanged`）一行不改，
> 只**追加** `ActiveViewInstanceId` 的保存、它的 `OnPropertyChanged`，以及命令可用性通知。

- [ ] **Step 4: 实现 VM 命令**

`ViewLayoutFlow.partial.cs`（`ViewActivated` 事件就在这个文件，`:122`）：

```csharp
    /// <summary>VM 请求关闭当前活动视图。壳订阅并执行 TryClose（VM 不认识控制器）。</summary>
    internal event Action? CloseActiveViewRequested;

    /// <summary>没有活动视图时无从关闭。</summary>
    private bool CanCloseActiveView() => !string.IsNullOrEmpty(ActiveViewInstanceId);

    [RelayCommand(CanExecute = nameof(CanCloseActiveView))]
    private void CloseActiveView() => CloseActiveViewRequested?.Invoke();
```

- [ ] **Step 5: 壳订阅并执行**

`AppShell.xaml.cs` 的 `SubscribeViewActivation` 旁边加订阅：

```csharp
        shell.CloseActiveViewRequested -= OnCloseActiveViewRequested;
        shell.CloseActiveViewRequested += OnCloseActiveViewRequested;
```

新增处理方法：

```csharp
    /// <summary>
    /// §5.2a：产品级关闭入口。承载库的 Close/Hide 被禁用（AvalonDockWorkspaceHost.cs:183-211），
    /// 没有这个命令，§9.2 的真实 WPF 验收根本执行不了。
    /// </summary>
    private void OnCloseActiveViewRequested()
    {
        if (DataContext is not AppShellViewModel shell) return;
        if (_viewController is null) return;
        if (shell.ActiveViewInstanceId is not { Length: > 0 } instanceId) return;

        try
        {
            // policyOverride 必须传 null：让 ResolveClosePolicy 决定 Remove() 还是
            // RemoveWithStop()。传 Remove() 会绕过「最后一个 uds.* 要停 5 项」。
            _viewController.TryClose(instanceId, ConfirmClose, policyOverride: null);
        }
        catch (Exception ex)
        {
            ReportActivationFailure(instanceId, ex);
            return;
        }

        WireDockSkeleton(shell);
    }
```

- [ ] **Step 6: 菜单项**

`AppShell.xaml` 的「视图」菜单，放在「新建追踪」附近：

```xml
                <!-- 4c：产品级关闭入口。承载库的关闭按钮被禁用，没有这一项用户关不掉视图。 -->
                <MenuItem Header="关闭当前视图(_W)" Command="{Binding CloseActiveViewCommand}" />
```

- [ ] **Step 7: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellViewModelUdsCloseTests"`
Expected: PASS 9/9

- [ ] **Step 8: 跑菜单守卫回归**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EntryBaselineReconciliationTests"`
Expected: 全绿。新菜单项是命令不是视图入口，不影响 `Every_Catalog_View_Has_A_Menu_Entry_That_Opens_It`。

- [ ] **Step 9: 反向验证说明**

把 `policyOverride: null` 改成 `policyOverride: ViewClosePolicy.Remove()`，重跑 Step 7。
Expected: 现有测试**不会红**——这条只能靠代码审阅保证，因为「绕过 RemoveWithStop」的后果要在真实关最后一个 uds 视图时才显现，而 Task 5 的测试只验证命令发意图。
**所以这条不写反向验证，改为在代码注释里钉死原因**（上面 Step 4 的注释已写）。若将来加集成测试，应验证「关最后一个 uds.* 时 `StopForWindowClose` 被调用」。

- [ ] **Step 10: Commit**

```bash
git add src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewLayoutFlow.partial.cs \
        src/PeakCan.Host.App/AppShell.xaml.cs \
        src/PeakCan.Host.App/AppShell.xaml \
        tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewModelUdsCloseTests.cs
git commit -m "feat(workspace): add a menu command to close the active view"
```

---

## 完成后的验证

- [ ] **定向回归**（不要跑全量）：

```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceViewControllerTests"
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsViewCloseTests"
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellViewModelUdsCloseTests"
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellDockShellTests"
```

Expected: 全绿。`AppShellDockShellTests` 有 3 处 `TryClose` 调用，靠兼容重载保持。

- [ ] **构建零警告**：

```bash
dotnet build src/PeakCan.Host.App/PeakCan.Host.App.csproj
```

Expected: 0 error / 0 warning

## 本计划明确不做

- 视图本身的迁移与旧窗口删除（属 4b）
- 事务追踪（属 4a）
- 证据定位（属 4d）
- 把协调器接进 `App.RunShutdownAsync`（3b 遗留缺口，属全局测量批次）
- 应用退出路径的改动（`AppShell.OnClosing` 已覆盖刷写确认，本批不动）
