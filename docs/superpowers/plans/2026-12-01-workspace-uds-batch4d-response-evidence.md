# 工作台 §12.2 第 4 批（4d）：UDS 响应帧证据定位 实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 在事务列表里选中一条 UDS 事务，Trace 跳到该事务的**响应帧**。支持多 Trace 实例（最多 4 个）。

**Architecture:** 三件事。**证据对象**加 `Origin` 字段，显式标记证据来自哪一侧（不再靠「有没有 SignalName」猜）。**定位器**从「固定持有一个 `TraceViewModel`」改成「按实例 ID 解析 + 可枚举实例 ID」，这样多实例下能定位到活动实例，并在找不到时区分「在别的实例里」与「已淘汰」。**发布者**在响应字段不全时拒绝构造证据，不兜底成 0。

**Tech Stack:** .NET 10 / WPF / C# 13 / xUnit + FluentAssertions

**Spec:** `docs/superpowers/specs/2026-12-01-workspace-uds-design.md` §4.6（证据发布）、§4.7（定位器改动）。

**依赖：** 4a（事务模型与 `UdsTransaction`）、4b（`uds.session` 视图与 `SelectedTransaction`）。**建议最后执行。**

## Global Constraints

- **提交纪律**：每个任务的「Commit」步骤**仅在用户明确授权提交时执行**。未授权时把改动留在工作区，并在 SDD 台账记录 `未提交`。不得自行 commit/push。
- **只跑定向测试**：禁止全量 `dotnet test`。每个任务只跑本任务列出的 `--filter`。用户曾因跑全量测试发火。
- **TDD**：每个任务先写失败测试（RED），跑出预期失败，再写最小实现（GREEN）。测试必须「去掉修复就变红」。
- **注释语言**：面向用户/业务逻辑用中文；技术 API、外部接口、协议字段用英文。
- **不许静默降级**：异常要么处理，要么显式上报，禁止 `catch { }` 吞掉。
- **`TreatWarningsAsErrors=true` + `AnalysisMode=Recommended` + `EnforceCodeStyleInBuild=true`**。IDE0059/IDE0052/CA1051/CA1822/xUnit1031/CS0162 都是**编译错误**。
- **`EvidenceRef` 是共享值对象**：加字段必须保证默认值让既有构造点行为零变化。`TraceSelectionPublisher` 不传 `Origin` 就该走它原来的路径。
- **回归面**：`EvidenceLocator` 的改造影响全部 Signal↔Trace 定位测试。每个任务结束必须跑既有 `EvidenceLocatorTests`。

## 本计划作出的四项裁决

| 决策点 | 裁决 | 理由 | 错了的代价 |
|---|---|---|---|
| spec §4.7 说按 `Origin` 分派 | **照做，但 `Origin` 默认值必须是 `Trace`**，且 `SignalSelectionPublisher` 显式传 `Origin: Signal` | 生产构造点只有两处：`TraceSelectionPublisher.cs:55`（帧侧）与 `SignalSelectionPublisher.cs:55`（信号侧）。默认 `Trace` 让前者零改动；后者必须显式传，否则它会被当成帧侧证据走「帧 → 信号」，方向反了 | 若漏改后者，Signal→Trace 联动**静默失效**——没有异常，只是选中信号后 Trace 不再跳 |
| spec §4.7 说 `LocateTrace` 用 `trace` 局部变量替代 `_trace`（5 处） | **照做，但另外 6 处也要改**：`LocateSignal`（`TryResolveMessage`）、4 个报告方法、清空选中分支 | spec 只数了 `LocateTrace` 里的 5 处。全文实际 11 处，散在 4 个方法里。只改 `LocateTrace` 会让「错误文案写错实例」「清空时只清主实例」 | 用户看到错误提示出现在**别的窗口**的页头，或者另一个 Trace 窗口还亮着旧选中 |
| spec §4.7 的「已淘汰 vs 尚未收到」判据 | **只在目标实例内判**，不扫全部实例 | `TraceInstanceHub.AppendBatchAsync`（`TraceInstanceHub.cs:104-120`）把同一批帧扇出给所有 sink；晚注册的实例只是起点更晚，它最旧的行就已经比目标新。扫全部实例会把「这个实例注册太晚」误判成「已淘汰」——前者「早点开就能看到」，后者「等不回来」 | 用户以为数据丢了，实际只是那个窗口开得晚 |
| spec §4.6 的「`Orphan` 能发布证据」 | **照做**，且它是四类可发布状态里最有用的 | Orphan 恰恰最需要定位：查「这帧无主的 ECU 应答从哪来」 | 若把 Orphan 排除，用户失去唯一能追查异常响应的手段 |

## Review Focus

1. **信号侧证据被当成帧侧** —— `SignalSelectionPublisher` 沿用默认 `Origin: Trace`，定位器拿信号侧证据走「帧 → 信号」，方向反了。没有异常，只是选中信号后 Trace 不跳。对应 Task 2 的 `Signal_Evidence_Still_Locates_The_Trace_Row`。
2. **响应字段不全时构造了假证据** —— 用 `?? 0` 兜底，`LocateTrace` 报「尚未收到」，而真实原因是「这条事务没有响应帧」。对应 Task 3 的 `A_Pending_Transaction_Publishes_No_Evidence`。
3. **`FrameIsExtended` 缺失导致选错帧** —— `LocateTrace` 的格式比较是 `if (evidence.FrameIsExtended is { } ext && ...)`，null 时整个跳过，退化成三项匹配。标准帧与扩展帧可以有相同 `Raw`。对应 Task 3 的 `An_Orphan_With_Extended_Frame_Publishes_The_Format`。
4. **多实例下错误文案写错窗口** —— 报告方法固定写主实例。用户在 `trace#2` 里看不到失败原因。对应 Task 4 的 `A_Locate_Failure_Lands_On_The_Active_Instance`。
5. **目标帧在另一个实例里却被报成「已淘汰」** —— 用户以为数据丢了。对应 Task 5 的 `A_Frame_In_Another_Instance_Says_So_Instead_Of_Evicted`。

---

## 文件结构

**修改**

| 文件 | 改动 |
|---|---|
| `src/PeakCan.Host.App/Workspace/Context/EvidenceOrigin.cs`（新建） | `enum EvidenceOrigin { Trace, Signal, Uds }` |
| `src/PeakCan.Host.App/Workspace/Context/EvidenceRef.cs` | 加 `Origin` 尾参，默认 `Trace` |
| `src/PeakCan.Host.App/Workspace/Context/WorkspaceContext.cs` | 加 `PublishUdsEvidence` 别名 |
| `src/PeakCan.Host.App/Workspace/Context/SignalSelectionPublisher.cs:55` | 显式传 `Origin: Signal` |
| `src/PeakCan.Host.App/Workspace/Context/EvidenceLocator.cs` | 依赖重构（11 处）+ 按 `Origin` 分派 + 跨实例文案 |
| `src/PeakCan.Host.App/Workspace/Context/UdsSelectionPublisher.cs`（新建） | 订阅 `SelectedTransaction`，发布 UDS 证据 |
| `src/PeakCan.Host.App/AppShell.xaml.cs:709-720` | `EvidenceLocator` 构造点改传三个委托；新增 UDS 发布者 |

**测试**

| 文件 | 职责 |
|---|---|
| `tests/PeakCan.Host.App.Tests/Workspace/Context/EvidenceLocatorTests.cs`（既有，扩充） | Task 1–2、4–5 |
| `tests/PeakCan.Host.App.Tests/Workspace/Context/UdsEvidencePublishTests.cs`（新建） | Task 3 |

---

## Task 1: `EvidenceOrigin` 与 `EvidenceRef.Origin`

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Context/EvidenceOrigin.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Context/EvidenceRef.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Context/WorkspaceContext.cs:42-45`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/Context/EvidenceLocatorTests.cs`

**Interfaces:**
- Consumes: 无
- Produces:
  - `public enum EvidenceOrigin { Trace, Signal, Uds }`
  - `EvidenceRef` 多一个尾参 `EvidenceOrigin Origin = EvidenceOrigin.Trace`
  - `WorkspaceContext.PublishUdsEvidence(EvidenceRef)`

- [ ] **Step 1: 写失败测试**

在 `EvidenceLocatorTests` 里追加：

```csharp
    [Fact]
    public void An_Evidence_Ref_Defaults_To_Trace_Origin()
    {
        // 默认值必须是 Trace：TraceSelectionPublisher 不传 Origin，行为必须零变化。
        var evidence = new EvidenceRef("src", 0x51, 1_000_000UL, "trace", FrameIdRaw: 0x100);

        evidence.Origin.Should().Be(EvidenceOrigin.Trace,
            "默认 Trace 让既有构造点零改动；改默认值会让 Signal→Trace 联动静默失效");
    }

    [Fact]
    public void The_Three_Origins_Are_Distinct()
    {
        Enum.GetValues<EvidenceOrigin>().Should().BeEquivalentTo(
            [EvidenceOrigin.Trace, EvidenceOrigin.Signal, EvidenceOrigin.Uds]);
    }
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~An_Evidence_Ref_Defaults_To_Trace_Origin"`
Expected: 编译失败，`error CS0246: The type or namespace name 'EvidenceOrigin' could not be found`

- [ ] **Step 3: 建枚举**

`src/PeakCan.Host.App/Workspace/Context/EvidenceOrigin.cs`：

```csharp
namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 证据来自哪一侧。**显式标记**而不是靠字段有无去猜：
/// 靠「有没有 SignalName」猜来源会把 UDS 送错分支；靠「有没有 FrameIdRaw」猜
/// 会改变 Trace 的既有行为（它本来就只带帧坐标）。
/// </summary>
public enum EvidenceOrigin
{
    /// <summary>帧侧证据（默认）：带 FrameIdRaw + FrameIsExtended，定位到信号。</summary>
    Trace,

    /// <summary>信号侧证据：带 MessageName + SignalName，定位到帧。</summary>
    Signal,

    /// <summary>UDS 事务证据：带完整响应帧身份（四项），定位到 Trace 里的那一行。</summary>
    Uds,
}
```

- [ ] **Step 4: 加字段**

`EvidenceRef.cs` 末尾加：

```csharp
    /// <summary>证据来自哪一侧。默认 <see cref="EvidenceOrigin.Trace"/> 保证既有构造点零改动。</summary>
    EvidenceOrigin Origin = EvidenceOrigin.Trace);
```

> 注意：`Origin` 必须是**最后一个**参数，且带默认值。C# 的可选参数必须在必填参数之后。

- [ ] **Step 5: 加 context 别名**

`WorkspaceContext.cs`，在 `PublishSignalEvidence` 旁边：

```csharp
    /// <summary>发布 UDS 事务证据。与另两个别名走同一条 <see cref="Publish"/>。</summary>
    public void PublishUdsEvidence(EvidenceRef evidence) => Publish(evidence);
```

- [ ] **Step 6: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EvidenceLocatorTests"`
Expected: 全绿（含既有用例——加字段不该影响任何既有行为）

- [ ] **Step 7: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Context/EvidenceOrigin.cs \
        src/PeakCan.Host.App/Workspace/Context/EvidenceRef.cs \
        src/PeakCan.Host.App/Workspace/Context/WorkspaceContext.cs \
        tests/PeakCan.Host.App.Tests/Workspace/Context/EvidenceLocatorTests.cs
git commit -m "feat(workspace): tag evidence with the side it came from"
```

---

## Task 2: 按 `Origin` 分派，`SignalSelectionPublisher` 显式标 `Signal`

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Context/EvidenceLocator.cs:86-94`
- Modify: `src/PeakCan.Host.App/Workspace/Context/SignalSelectionPublisher.cs:55-62`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/Context/EvidenceLocatorTests.cs`

**Interfaces:**
- Consumes: Task 1 的 `EvidenceOrigin`
- Produces: `OnSelectedEvidenceChanged` 按 `Origin` 分派

- [ ] **Step 1: 写失败测试**

追加：

```csharp
    [Fact]
    public void Signal_Evidence_Still_Locates_The_Trace_Row()
    {
        // 回归：分派改成按 Origin 之后，信号侧证据仍走「信号 → 帧」。
        // 若 SignalSelectionPublisher 漏传 Origin: Signal，它会吃默认值 Trace，
        // 于是走「帧 → 信号」——方向反了，而**不会有任何异常**。
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        rig.Signal.ApplyFrame(Frame(0x100, 1), Msg(0x100, "M1", Sig("Speed")));
        rig.Signal.DrainPendingForTest();

        // SelectedSignalKey 是 (string Message, string Signal)? 的元组，不是独立 record。
        rig.Signal.SelectedSignalKey = ("M1", "Speed");

        rig.Context.SelectedEvidence.Should().NotBeNull("选中信号必须发布证据");
        rig.Context.SelectedEvidence!.Origin.Should().Be(EvidenceOrigin.Signal,
            "SignalSelectionPublisher 必须显式传 Origin: Signal，不能吃默认值 Trace");
    }

    [Fact]
    public void Trace_Evidence_Still_Locates_The_Signal_Row()
    {
        // 回归：帧侧证据仍走「帧 → 信号」，且不需要显式传 Origin（默认 Trace）。
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));

        rig.Signal.ApplyFrame(Frame(0x100, 1), Msg(0x100, "M1", Sig("Speed")));
        rig.Signal.DrainPendingForTest();

        rig.Trace.SelectedEntry = Entry(0x100, 0x51, 1_000_000UL);

        rig.Context.SelectedEvidence.Should().NotBeNull();
        rig.Context.SelectedEvidence!.Origin.Should().Be(EvidenceOrigin.Trace);
        rig.Signal.SelectedSignalKey.Should().NotBeNull(
            "帧侧证据定位后，信号表格必须选中对应行");
    }
```

> `SelectedSignalKey` 的实际类型是 `(string Message, string Signal)?`（`SignalViewModel/SelectionFlow.cs:50`），
> 不是独立 record。上面的赋值写成元组字面量。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Signal_Evidence_Still_Locates_The_Trace_Row"`
Expected: FAIL — `Expected ...Origin to be Signal, but found Trace`

- [ ] **Step 3: 改分派**

`EvidenceLocator.cs:86-94`：

```csharp
        // 按 Origin 显式分派。靠「有没有 SignalName」猜会把 UDS 送错分支，
        // 靠「有没有 FrameIdRaw」猜会改变 Trace 的既有行为。
        switch (evidence.Origin)
        {
            case EvidenceOrigin.Signal:
                // 信号侧证据 → 定位到帧
                LocateTrace(evidence);
                return;
            case EvidenceOrigin.Uds:
                // UDS 事务证据带完整响应帧身份 → 直接定位到 Trace 行
                LocateTrace(evidence);
                return;
            case EvidenceOrigin.Trace:
            default:
                // 帧侧证据 → 定位到信号
                LocateSignal(evidence);
                return;
        }
```

- [ ] **Step 4: `SignalSelectionPublisher` 显式标 Signal**

`SignalSelectionPublisher.cs:55-62` 的构造调用末尾加：

```csharp
            MessageName: key.Message,
            SignalName: key.Signal,
            // 显式标信号侧：默认值 Trace 会让定位器走「帧 → 信号」，方向反了。
            Origin: EvidenceOrigin.Signal));
```

- [ ] **Step 5: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EvidenceLocatorTests"`
Expected: 全绿

- [ ] **Step 6: 反向验证**

把 `Origin: EvidenceOrigin.Signal` 删掉（吃默认值），重跑。
Expected: `Signal_Evidence_Still_Locates_The_Trace_Row` 变红（Origin 变成 Trace）。
改回后重跑，恢复绿。

- [ ] **Step 7: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Context/EvidenceLocator.cs \
        src/PeakCan.Host.App/Workspace/Context/SignalSelectionPublisher.cs \
        tests/PeakCan.Host.App.Tests/Workspace/Context/EvidenceLocatorTests.cs
git commit -m "feat(workspace): dispatch evidence by origin instead of field presence"
```

---

## Task 3: `UdsSelectionPublisher`（响应字段不全就拒绝）

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Context/UdsSelectionPublisher.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/Context/UdsEvidencePublishTests.cs`

**Interfaces:**
- Consumes: `UdsViewModel.SelectedTransaction`（4b）、`UdsTransaction`（4a）、`WorkspaceContext.PublishUdsEvidence`（Task 1）
- Produces: `public sealed class UdsSelectionPublisher : IDisposable`

- [ ] **Step 1: 写失败测试**

新建 `tests/PeakCan.Host.App.Tests/Workspace/Context/UdsEvidencePublishTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Workspace.Context;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Context;

public sealed class UdsEvidencePublishTests
{
    private static UdsTransaction Completed(
        uint frameId = 0x7E8, ushort channel = 0x51, ulong micros = 5_000_000UL, bool extended = false)
        => new(
            Index: 0, RequestSid: 0x22, RequestName: "读取 DID 0xF190",
            State: UdsTransactionState.Completed, Origin: UdsStackOrigin.Diagnostic,
            ResponseTimestampMicroseconds: micros,
            ResponseChannelHandle: channel,
            ResponseFrameIdRaw: frameId,
            ResponseFrameIsExtended: extended);

    [Fact]
    public void Selecting_A_Completed_Transaction_Publishes_Its_Response_Frame()
    {
        var context = new WorkspaceContext();
        using var publisher = new UdsSelectionPublisher(context, "uds.session");

        publisher.Publish(Completed());

        var evidence = context.SelectedEvidence;
        evidence.Should().NotBeNull();
        evidence!.Origin.Should().Be(EvidenceOrigin.Uds);
        evidence.FrameIdRaw.Should().Be(0x7E8);
        evidence.FrameIsExtended.Should().BeFalse();
        evidence.ChannelHandle.Should().Be(0x51);
        evidence.TimestampMicroseconds.Should().Be(5_000_000UL);
    }

    [Fact]
    public void A_Pending_Transaction_Publishes_No_Evidence()
    {
        var context = new WorkspaceContext();
        using var publisher = new UdsSelectionPublisher(context, "uds.session");

        var pending = Completed() with
        {
            State = UdsTransactionState.Pending,
            ResponseTimestampMicroseconds = null,
            ResponseChannelHandle = null,
            ResponseFrameIdRaw = null,
            ResponseFrameIsExtended = null,
        };
        publisher.Publish(pending);

        context.SelectedEvidence.Should().BeNull(
            "响应字段不全时不得构造假证据——用 0 兜底会让定位器报「尚未收到」，"
            + "而真实原因是「这条事务没有响应帧」");
    }

    [Fact]
    public void A_TimedOut_Transaction_Publishes_No_Evidence()
    {
        var context = new WorkspaceContext();
        using var publisher = new UdsSelectionPublisher(context, "uds.session");

        publisher.Publish(Completed() with
        {
            State = UdsTransactionState.TimedOut,
            ResponseTimestampMicroseconds = null,
            ResponseChannelHandle = null,
            ResponseFrameIdRaw = null,
            ResponseFrameIsExtended = null,
        });

        context.SelectedEvidence.Should().BeNull("超时事务没有响应帧可定位");
    }

    [Fact]
    public void An_Orphan_With_Extended_Frame_Publishes_The_Format()
    {
        var context = new WorkspaceContext();
        using var publisher = new UdsSelectionPublisher(context, "uds.session");

        publisher.Publish(Completed(frameId: 0x18DAF110, extended: true) with
        {
            State = UdsTransactionState.Orphan,
        });

        context.SelectedEvidence.Should().NotBeNull(
            "Orphan 恰恰最需要定位：查「这帧无主的 ECU 应答从哪来」");
        context.SelectedEvidence!.FrameIsExtended.Should().BeTrue(
            "格式必须一起发布——null 会让定位器跳过格式比较，选中同号异格式的帧");
    }

    [Fact]
    public void A_Missing_Format_Refuses_To_Publish()
    {
        var context = new WorkspaceContext();
        using var publisher = new UdsSelectionPublisher(context, "uds.session");

        // 只有格式缺失，其余三项齐全——仍然必须拒绝。
        publisher.Publish(Completed() with { ResponseFrameIsExtended = null });

        context.SelectedEvidence.Should().BeNull(
            "四项缺一不可：FrameIsExtended 为 null 时 LocateTrace 的格式比较被整个跳过，"
            + "退化成三项匹配");
    }

    [Fact]
    public void Clearing_The_Selection_Clears_The_Evidence()
    {
        var context = new WorkspaceContext();
        using var publisher = new UdsSelectionPublisher(context, "uds.session");

        publisher.Publish(Completed());
        context.SelectedEvidence.Should().NotBeNull();

        publisher.Publish(null);

        context.SelectedEvidence.Should().BeNull("清空选中必须同步清证据，否则界面还亮着上一行");
    }

    [Fact]
    public void A_Disposed_Publisher_Stops_Publishing()
    {
        var context = new WorkspaceContext();
        var publisher = new UdsSelectionPublisher(context, "uds.session");
        publisher.Publish(Completed());
        var first = context.SelectedEvidence;

        publisher.Dispose();
        publisher.Publish(null);

        context.SelectedEvidence.Should().BeSameAs(first,
            "视图移除后发布者必须停止广播（否则会一直持有已关闭视图）");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsEvidencePublishTests"`
Expected: 编译失败，`error CS0246: The type or namespace name 'UdsSelectionPublisher' could not be found`

- [ ] **Step 3: 实现**

`src/PeakCan.Host.App/Workspace/Context/UdsSelectionPublisher.cs`：

```csharp
using PeakCan.Host.App.Services.Uds;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 把 <c>UdsViewModel.SelectedTransaction</c> 转成证据引用发给上下文。
/// <para>
/// <b>防线放在发布者，不放在 UI</b>：不依赖「DataGrid 行不可点」这种自觉约束——
/// 服务层直接拒绝构造无身份的证据。
/// </para>
/// <para>
/// <b>四个响应字段缺一不可</b>：定位器按四项精确匹配（ID + 格式 + 通道 + 时间戳）。
/// 缺格式会让它跳过格式比较、退化成三项，可能选中同号异格式的帧；缺其余任一项
/// 则根本无从定位。
/// </para>
/// </summary>
public sealed class UdsSelectionPublisher : IDisposable
{
    private readonly WorkspaceContext _context;
    private readonly string _viewInstanceId;
    private bool _disposed;

    public UdsSelectionPublisher(WorkspaceContext context, string viewInstanceId)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        ArgumentException.ThrowIfNullOrWhiteSpace(viewInstanceId);
        _viewInstanceId = viewInstanceId;
    }

    /// <summary>测试探针：释放后必须停止广播。</summary>
    internal bool IsDisposed => _disposed;

    /// <summary>
    /// 发布一条事务的证据。<paramref name="transaction"/> 为 null 表示清空选中。
    /// </summary>
    /// <param name="sourceId">实时会话 ID；调用方从会话提供者取。</param>
    public void Publish(UdsTransaction? transaction, string sourceId = "")
    {
        if (_disposed) return;

        if (transaction is null)
        {
            _context.ClearSelectedEvidence();
            return;
        }

        // 只有这四类有响应侧数据。Pending / TimedOut 没有帧可指向。
        if (transaction.State is UdsTransactionState.Pending or UdsTransactionState.TimedOut)
        {
            _context.ClearSelectedEvidence();
            return;
        }

        if (transaction.ResponseChannelHandle is not { } channel
            || transaction.ResponseTimestampMicroseconds is not { } ts
            || transaction.ResponseFrameIdRaw is not { } frameId
            || transaction.ResponseFrameIsExtended is not { } isExtended)
        {
            // 清掉上一条，不构造假证据。用 0 兜底会让定位器报「尚未收到」——
            // 而真实原因是「这条事务没有完整的响应身份」。
            _context.ClearSelectedEvidence();
            return;
        }

        _context.PublishUdsEvidence(new EvidenceRef(
            SourceId: sourceId,
            ChannelHandle: channel,
            TimestampMicroseconds: ts,
            ViewInstanceId: _viewInstanceId,
            FrameIdRaw: frameId,
            FrameIsExtended: isExtended,
            Origin: EvidenceOrigin.Uds));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
    }
}
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsEvidencePublishTests"`
Expected: PASS 7/7

- [ ] **Step 5: 反向验证（格式缺失）**

把 `|| transaction.ResponseFrameIsExtended is not { } isExtended` 这一行删掉，`isExtended` 改成 `transaction.ResponseFrameIsExtended ?? false`，重跑。
Expected: `A_Missing_Format_Refuses_To_Publish` 变红。
改回后重跑，恢复绿。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Context/UdsSelectionPublisher.cs \
        tests/PeakCan.Host.App.Tests/Workspace/Context/UdsEvidencePublishTests.cs
git commit -m "feat(uds): publish transaction evidence only when all four frame fields exist"
```

---

## Task 4: `EvidenceLocator` 的依赖重构（按实例解析）

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Context/EvidenceLocator.cs`（全文 11 处 `_trace.`）
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs:709-720`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/Context/EvidenceLocatorTests.cs`

**Interfaces:**
- Consumes: Task 1–3
- Produces:
  - `public EvidenceLocator(WorkspaceContext context, Func<string, TraceViewModel?> resolveTrace, Func<IReadOnlyList<string>> traceInstanceIds, Func<string?> activeViewInstanceId, SignalViewModel signal)`
  - 兼容构造器：`public EvidenceLocator(WorkspaceContext, TraceViewModel, SignalViewModel)`（既有 1 处测试构造点靠它）

- [ ] **Step 1: 写失败测试**

追加：

```csharp
    [Fact]
    public void A_Locate_Failure_Lands_On_The_Active_Instance()
    {
        // 多实例下错误提示必须出现在用户正看的那个实例的页头，
        // 而不是固定写主实例——否则用户在 trace#2 里看不到失败原因。
        var context = new WorkspaceContext();
        var sourceId = new EvidenceSourceIdProvider();
        sourceId.BeginSession();

        var primary = new TraceViewModel();
        var secondary = new TraceViewModel();
        var signal = new SignalViewModel();
        var instances = new Dictionary<string, TraceViewModel>(StringComparer.Ordinal)
        {
            ["trace"] = primary,
            ["trace#2"] = secondary,
        };

        using var locator = new EvidenceLocator(
            context,
            id => instances.TryGetValue(id, out var vm) ? vm : null,
            () => instances.Keys.ToArray(),
            () => "trace#2",            // 活动实例是第二个
            signal);

        // 发布一条在**任何实例里都不存在**的帧证据 → 必然定位失败
        context.PublishTraceEvidence(new EvidenceRef(
            sourceId.Current, 0x51, 9_999_999UL, "trace", FrameIdRaw: 0xDEAD, FrameIsExtended: false));

        secondary.LocateFailureText.Should().NotBeNullOrEmpty(
            "失败文案必须写到活动实例的页头——用户看的就是它");
        primary.LocateFailureText.Should().BeEmpty(
            "主实例没被用户看着，往它页头写文案只会让另一个窗口莫名其妙");
    }

    [Fact]
    public void Without_Any_Trace_Instance_The_Failure_Says_So()
    {
        var context = new WorkspaceContext();
        var sourceId = new EvidenceSourceIdProvider();
        sourceId.BeginSession();
        var signal = new SignalViewModel();

        using var locator = new EvidenceLocator(
            context,
            _ => null,                  // 没有任何实例可解析
            () => Array.Empty<string>(), // 实例列表为空
            () => null,
            signal);

        context.PublishTraceEvidence(new EvidenceRef(
            sourceId.Current, 0x51, 1_000_000UL, "trace", FrameIdRaw: 0x100, FrameIsExtended: false));

        context.LastLocateFailure.Should().Be("没有打开的追踪视图，无法定位",
            "所有 Trace 视图都关了时必须明说，而不是报「尚未收到」");
    }
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~A_Locate_Failure_Lands_On_The_Active_Instance|FullyQualifiedName~Without_Any_Trace_Instance_The_Failure_Says_So"`
Expected: 编译失败，`error CS1729: 'EvidenceLocator' does not contain a constructor that takes 5 arguments`

- [ ] **Step 3: 改字段与构造器**

`EvidenceLocator.cs` 头部：

```csharp
    private readonly WorkspaceContext _context;
    private readonly Func<string, TraceViewModel?> _resolveTrace;
    private readonly Func<IReadOnlyList<string>> _traceInstanceIds;
    private readonly Func<string?> _activeViewInstanceId;
    private readonly SignalViewModel _signal;
    private bool _disposed;

    /// <summary>
    /// 多实例构造器（4d）。定位器不再固定持有一个 TraceViewModel——
    /// 目标实例在每次定位时解析（活动视图是 Trace 就用它，否则取第一个存在的实例）。
    /// </summary>
    /// <param name="resolveTrace">实例 ID → VM；找不到返回 null。</param>
    /// <param name="traceInstanceIds">当前全部 Trace 实例 ID（按注册顺序）。</param>
    /// <param name="activeViewInstanceId">当前活动视图的实例 ID（可能是非 Trace 视图）。</param>
    public EvidenceLocator(
        WorkspaceContext context,
        Func<string, TraceViewModel?> resolveTrace,
        Func<IReadOnlyList<string>> traceInstanceIds,
        Func<string?> activeViewInstanceId,
        SignalViewModel signal)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _resolveTrace = resolveTrace ?? throw new ArgumentNullException(nameof(resolveTrace));
        _traceInstanceIds = traceInstanceIds ?? throw new ArgumentNullException(nameof(traceInstanceIds));
        _activeViewInstanceId = activeViewInstanceId ?? throw new ArgumentNullException(nameof(activeViewInstanceId));
        _signal = signal ?? throw new ArgumentNullException(nameof(signal));
        _context.SelectedEvidenceChanged += OnSelectedEvidenceChanged;
        _context.UnresolvedChanged += OnUnresolvedChanged;
    }

    /// <summary>
    /// 单实例兼容构造器：只服务一个 Trace 实例，实例 ID 固定为 <c>"trace"</c>。
    /// 既有测试与无多实例场景用它，行为与改造前一致。
    /// </summary>
    public EvidenceLocator(WorkspaceContext context, TraceViewModel trace, SignalViewModel signal)
        : this(
            context,
            id => string.Equals(id, "trace", StringComparison.Ordinal) ? trace : null,
            () => ["trace"],
            () => "trace",
            signal)
    {
        ArgumentNullException.ThrowIfNull(trace);
    }
```

- [ ] **Step 4: 加目标实例解析**

```csharp
    /// <summary>
    /// 目标实例：活动视图本身是 Trace 就用它；否则按注册顺序取第一个存在的实例。
    /// 两者都没有 → null（无任何 Trace 视图）。
    /// </summary>
    private string? ResolveTargetTraceInstanceId()
    {
        if (_activeViewInstanceId() is { } active && _resolveTrace(active) is not null)
            return active;

        foreach (var id in _traceInstanceIds())
        {
            if (_resolveTrace(id) is not null) return id;
        }
        return null;
    }

    /// <summary>主实例兜底：错误文案总得有个地方可写。</summary>
    private TraceViewModel? PrimaryTraceOrNull() => _resolveTrace("trace");
```

- [ ] **Step 5: 改四个报告方法**

```csharp
    private void ReportFailure(string reason, TraceViewModel? target = null)
    {
        _context.ReportLocateFailure(reason);
        (target ?? PrimaryTraceOrNull())?.LocateFailureText = reason;
        _signal.LocateFailureText = reason;
    }

    private void ClearFailure(TraceViewModel? target = null)
    {
        _context.ClearLocateFailure();
        (target ?? PrimaryTraceOrNull())?.LocateFailureText = "";
        _signal.LocateFailureText = "";
    }

    private void ReportStale(string reason, TraceViewModel? target = null)
    {
        (target ?? PrimaryTraceOrNull())?.EvidenceStaleText = reason;
        _signal.EvidenceStaleText = reason;
    }

    private void ClearStale(TraceViewModel? target = null)
    {
        (target ?? PrimaryTraceOrNull())?.EvidenceStaleText = "";
        _signal.EvidenceStaleText = "";
    }
```

- [ ] **Step 6: 改 `LocateTrace`**

把方法开头的 `_trace.` 全部换成解析出的 `trace` 局部变量：

```csharp
    private void LocateTrace(EvidenceRef evidence)
    {
        var instanceId = ResolveTargetTraceInstanceId();
        if (instanceId is null)
        {
            ReportFailure("没有打开的追踪视图，无法定位");
            return;
        }

        if (_resolveTrace(instanceId) is not { } trace)
        {
            ReportFailure("目标追踪视图不可用");
            return;
        }

        TraceEntry? target = null;
        foreach (var entry in trace.Entries)          // ← 原 _trace.Entries
        {
            if (entry.IsEvicted) continue;
            if (entry.Id.Raw != (evidence.FrameIdRaw ?? 0)) continue;
            if (evidence.FrameIsExtended is { } ext
                && (entry.Id.Format == PeakCan.HIL.Core.FrameFormat.Extended) != ext) continue;
            if (entry.Channel.Handle != evidence.ChannelHandle) continue;
            if (entry.Timestamp.TotalMicroseconds != evidence.TimestampMicroseconds) continue;
            target = entry;
            break;
        }

        if (target is not null)
        {
            if (!trace.EntriesView.Contains(target))   // ← 原 _trace.EntriesView
            {
                ReportFailure("目标帧被 Trace 的过滤条件隐藏，清除过滤后可见", trace);
                return;
            }

            if (ReferenceEquals(trace.SelectedEntry, target))   // ← 原 _trace.SelectedEntry
            {
                ClearFailure(trace);
                return;
            }

            _context.SuppressBroadcast(() => trace.SelectedEntry = target);
            ClearFailure(trace);
            return;
        }

        // 找不到：先查其他实例是否持有该帧，再判「已淘汰 vs 尚未收到」。
        foreach (var otherId in _traceInstanceIds())
        {
            if (string.Equals(otherId, instanceId, StringComparison.Ordinal)) continue;
            if (_resolveTrace(otherId) is not { } other) continue;
            if (!ContainsFrame(other, evidence)) continue;

            ReportFailure($"目标帧在另一个追踪实例中（{otherId}），本批不跨实例定位", trace);
            return;
        }

        // 全部实例都没有。判据**只看目标实例**：扇出给所有实例的是同一批帧，
        // 晚注册的实例只是起点更晚——扫全部实例会把「这个窗口开得晚」误判成「已淘汰」。
        var evicted = trace.Entries.Any(e =>              // ← 原 _trace.Entries
            !e.IsEvicted
            && e.Id.Raw == (evidence.FrameIdRaw ?? 0)
            && (evidence.FrameIsExtended is not { } wantExt
                || (e.Id.Format == PeakCan.HIL.Core.FrameFormat.Extended) == wantExt)
            && e.Channel.Handle == evidence.ChannelHandle
            && e.Timestamp.TotalMicroseconds > evidence.TimestampMicroseconds);

        ReportFailure(evicted
            ? "原帧已被 MaxRows 淘汰，不在 Trace 窗口中"
            : "原帧尚未出现在 Trace 窗口中（可能还没收到）", trace);
    }

    /// <summary>
    /// 某实例是否持有这一帧。四项判定与 <see cref="LocateTrace"/> 的查找循环一致——
    /// 只看 ID 会让「另一实例里同号不同帧」误报成「目标帧在那儿」。
    /// </summary>
    private static bool ContainsFrame(TraceViewModel trace, EvidenceRef evidence)
    {
        foreach (var entry in trace.Entries)
        {
            if (entry.IsEvicted) continue;
            if (entry.Id.Raw != (evidence.FrameIdRaw ?? 0)) continue;
            if (evidence.FrameIsExtended is { } ext
                && (entry.Id.Format == PeakCan.HIL.Core.FrameFormat.Extended) != ext) continue;
            if (entry.Channel.Handle != evidence.ChannelHandle) continue;
            if (entry.Timestamp.TotalMicroseconds != evidence.TimestampMicroseconds) continue;
            return true;
        }
        return false;
    }
```

- [ ] **Step 7: 改 `LocateSignal` 与清空分支**

`LocateSignal` 里的 `_trace.TryResolveMessage` 换成先解析目标实例：

```csharp
    private void LocateSignal(EvidenceRef evidence)
    {
        var instanceId = ResolveTargetTraceInstanceId();
        if (instanceId is null)
        {
            ReportFailure("没有打开的追踪视图，无法定位");
            return;
        }

        if (_resolveTrace(instanceId) is not { } trace)
        {
            ReportFailure("目标追踪视图不可用");
            return;
        }

        // DBC 解析与实例无关（同一个 DBC），但失败文案要写到目标实例。
        if (!trace.TryResolveMessage(evidence.FrameIdRaw ?? 0, evidence.FrameIsExtended ?? false,
                                     out var message, out var dbcFailure))
        {
            ReportFailure(dbcFailure ?? "无法把帧映射到 DBC 消息", trace);
            return;
        }
        // ...其余不变，ReportFailure / ClearFailure 的调用都补上 trace 参数...
    }
```

`OnSelectedEvidenceChanged` 的清空分支（`:67`）改成清**全部实例**：

```csharp
        if (evidence is null)
        {
            _context.SuppressBroadcast(() =>
            {
                // 多实例下只清主实例会让别的 Trace 窗口还亮着旧选中——
                // 用户看到「另一个窗口里还高亮着一行，但 evidence 已经清了」。
                foreach (var id in _traceInstanceIds())
                {
                    if (_resolveTrace(id) is { } vm) vm.SelectedEntry = null;
                }
                _signal.SelectedSignalKey = null;
            });
            ClearFailure();
            ClearStale();
            return;
        }
```

- [ ] **Step 8: 改 `AppShell` 的构造点**

`AppShell.xaml.cs:709-720`：

```csharp
        _evidenceLocator = new EvidenceLocator(
            _workspaceContext,
            id => _traceInstances.TryGetValue(id, out var vm) ? vm : null,
            () => _traceInstances.Keys.ToArray(),
            () => DockHost?.ActiveViewInstanceId,
            shell.SignalViewModel);
```

> `_traceInstances` 是 `Dictionary<string, TraceViewModel>`（`AppShell.xaml.cs:99`），
> 既持有 ID 又持有 VM——是唯一能同时回答「有哪些实例」与「某 ID 对应哪个 VM」的登记处。
> **不要用 `TraceInstanceHub.Instances`**：它只有 VM 列表，没有 ID（`TraceInstanceHub.cs:53-56`）。
>
> **线程**：`_traceInstances` 的读写都在 UI 线程（增删在视图移除/新建路径，
> 枚举在 `OnSelectedEvidenceChanged`）。`UdsSelectionPublisher` 也由 DataGrid 选中驱动，
> 同样在 UI 线程。**两条路径同线程，不需要加锁**——但不要把枚举挪到后台线程。

- [ ] **Step 9: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EvidenceLocatorTests"`
Expected: 全绿

- [ ] **Step 10: 反向验证（报告目标）**

把 `ReportFailure` 里的 `(target ?? PrimaryTraceOrNull())?.LocateFailureText = reason;` 改回固定 `PrimaryTraceOrNull()?.LocateFailureText = reason;`，重跑。
Expected: `A_Locate_Failure_Lands_On_The_Active_Instance` 变红。
改回后重跑，恢复绿。

- [ ] **Step 11: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Context/EvidenceLocator.cs \
        src/PeakCan.Host.App/AppShell.xaml.cs \
        tests/PeakCan.Host.App.Tests/Workspace/Context/EvidenceLocatorTests.cs
git commit -m "feat(workspace): resolve the target trace instance per locate"
```

---

## Task 5: 跨实例文案与 UDS 发布者接线

**Files:**
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`（创建 `UdsSelectionPublisher` 并订阅）
- Test: `tests/PeakCan.Host.App.Tests/Workspace/Context/EvidenceLocatorTests.cs`（追加）

**Interfaces:**
- Consumes: Task 3 的 `UdsSelectionPublisher`、Task 4 的定位器
- Produces: `uds.session` 视图移除时退订

- [ ] **Step 1: 写失败测试**

追加：

```csharp
    [Fact]
    public void A_Frame_In_Another_Instance_Says_So_Instead_Of_Evicted()
    {
        var context = new WorkspaceContext();
        var sourceId = new EvidenceSourceIdProvider();
        sourceId.BeginSession();

        var primary = new TraceViewModel();
        var secondary = new TraceViewModel();
        var signal = new SignalViewModel();
        var instances = new Dictionary<string, TraceViewModel>(StringComparer.Ordinal)
        {
            ["trace"] = primary,
            ["trace#2"] = secondary,
        };

        // 目标帧只在 trace#2 里。
        // 用 AppendBatchCore（同步）而不是 AppendBatchAsync——后者在没有
        // Application.Current 时直接返回 CompletedTask（ReceptionFlow.cs:78-79），
        // 测试里调用它什么都不会发生。
        secondary.AppendBatchCore([new CanFrame(
            new CanId(0x7E8, FrameFormat.Standard),
            new byte[] { 0x03, 0x62, 0xF1, 0x90 }, FrameFlags.None,
            new ChannelId(0x51), Timestamp.FromMicroseconds(5_000_000UL))]);

        using var locator = new EvidenceLocator(
            context,
            id => instances.TryGetValue(id, out var vm) ? vm : null,
            () => instances.Keys.ToArray(),
            () => "trace",              // 活动实例是主实例
            signal);

        context.PublishTraceEvidence(new EvidenceRef(
            sourceId.Current, 0x51, 5_000_000UL, "trace", FrameIdRaw: 0x7E8, FrameIsExtended: false));

        primary.LocateFailureText.Should().Contain("另一个追踪实例",
            "目标帧在 trace#2 里，必须说清楚——报「已淘汰」会让用户以为数据丢了");
        primary.LocateFailureText.Should().Contain("trace#2",
            "文案必须给出真实实例 ID，用户才知道去哪个窗口看");
        primary.LocateFailureText.Should().NotContain("淘汰",
            "「在别的实例里」与「已淘汰」意义相反：前者换个窗口就能看，后者等不回来");
    }

    [Fact]
    public void Evicted_Is_Judged_Inside_The_Target_Instance_Only()
    {
        var context = new WorkspaceContext();
        var sourceId = new EvidenceSourceIdProvider();
        sourceId.BeginSession();

        var primary = new TraceViewModel();
        var signal = new SignalViewModel();
        var instances = new Dictionary<string, TraceViewModel>(StringComparer.Ordinal)
        {
            ["trace"] = primary,
        };

        // 主实例里有一帧时间戳更新的同 ID 帧 → 目标帧被判已淘汰。
        // 同样用 AppendBatchCore（同步、不过 dispatcher）。
        primary.AppendBatchCore([new CanFrame(
            new CanId(0x7E8, FrameFormat.Standard),
            new byte[] { 0x03, 0x62, 0xF1, 0x90 }, FrameFlags.None,
            new ChannelId(0x51), Timestamp.FromMicroseconds(9_000_000UL))]);

        using var locator = new EvidenceLocator(
            context,
            id => instances.TryGetValue(id, out var vm) ? vm : null,
            () => instances.Keys.ToArray(),
            () => "trace",
            signal);

        context.PublishTraceEvidence(new EvidenceRef(
            sourceId.Current, 0x51, 5_000_000UL, "trace", FrameIdRaw: 0x7E8, FrameIsExtended: false));

        primary.LocateFailureText.Should().Contain("淘汰",
            "同 ID 有更新的帧在，说明目标帧曾经存在过、被 FIFO 挤掉了");
    }
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~A_Frame_In_Another_Instance_Says_So_Instead_Of_Evicted|FullyQualifiedName~Evicted_Is_Judged_Inside_The_Target_Instance_Only"`
Expected: `A_Frame_In_Another_Instance...` FAIL（若 Task 4 已实现跨实例查找，这条可能直接绿——那就跳过到 Step 3，只做接线）

- [ ] **Step 3: 接线 UDS 发布者**

`AppShell.xaml.cs`，在 `_tracePublishers["trace"] = ...` 附近加：

```csharp
        // 4d：UDS 事务选中 → 证据。与 Trace 发布者同一生命周期模型：
        // 订阅挂在视图实例上，移除时退订（不挂 Loaded/Unloaded，浮动/停回会重复订阅）。
        _udsPublisher = new UdsSelectionPublisher(_workspaceContext, "uds.session");
        shell.Uds.PropertyChanged += OnUdsSelectionChanged;
```

字段：

```csharp
    private UdsSelectionPublisher? _udsPublisher;
```

处理器：

```csharp
    private void OnUdsSelectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(UdsViewModel.SelectedTransaction)) return;
        if (DataContext is not AppShellViewModel shell) return;

        _udsPublisher?.Publish(
            shell.Uds.SelectedTransaction,
            _sourceIdProvider.Current);
    }
```

`OnViewInstanceRemoved` 里加退订：

```csharp
        // uds.session 被移除 → UDS 发布者停止广播（与 Trace 发布者同一模式）。
        if (string.Equals(viewInstanceId, "uds.session", StringComparison.Ordinal))
        {
            if (DataContext is AppShellViewModel s) s.Uds.PropertyChanged -= OnUdsSelectionChanged;
            _udsPublisher?.Dispose();
            _udsPublisher = null;
        }
```

> **`uds.session` 重新打开时**要重新订阅。在 `WireDockSkeleton` 或 `EnsureInstanceWiring` 里
> 加一次幂等的订阅（`-=` 再 `+=`），并重建 `_udsPublisher`。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EvidenceLocatorTests|FullyQualifiedName~UdsEvidencePublishTests"`
Expected: 全绿

- [ ] **Step 5: 跑既有 2b/2c 定位回归**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Workspace.Context"`
Expected: 全绿。这是「改造没有破坏既有 Signal↔Trace 双向定位」的证据。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/AppShell.xaml.cs \
        tests/PeakCan.Host.App.Tests/Workspace/Context/EvidenceLocatorTests.cs
git commit -m "feat(uds): wire transaction selection to trace evidence"
```

---

## 完成后的验证

- [ ] **定向回归**（不要跑全量）：

```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Workspace.Context"
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsEvidence"
```

- [ ] **构建零警告**：

```bash
dotnet build src/PeakCan.Host.App/PeakCan.Host.App.csproj
```

## 本计划明确不做

- 事务追踪本身（属 4a）
- 视图迁移（属 4b）
- 组合关闭（属 4c）
- 请求帧定位（spike 结论：出站帧无通道/时间戳，不可实现）
- Trace → UDS 反查（从帧推事务，需反向索引，独立工作量）
- AI Handoff（独立子 spec）
