# 工作台 §12.2 第 3 批（3a-1 + 3b）：视图级数据来源与全局测量 实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 让「停止采集」成为真实的应用层控制（不是显示暂停），并让顶部状态能说清「采集中/已停止 + 实时/回放 + 在跑的任务」。

**Architecture:** 两件互相独立、只在顶部状态汇合的事。
**(3a-1)** 视图的数据来源由目录（`ViewDescriptor`）决定，经停靠壳上报的「当前活动视图」解析出来，顶部显示「实时」或「回放」。
**(3b)** 新增 `GlobalMeasurementCoordinator` 聚合 13 个领域参与者，执行两阶段 Start/Stop；CAN 采集的停止由 `ChannelRouter` 上一个**应用层采集门**实现——门关时测量类 sink 不再收帧，诊断类（ISO-TP / 记录 / 脚本）继续，并用 `DeliveredWhileOpen` / `DroppedWhileClosed` 两个服务层读数证明分发确实停了。

**Tech Stack:** .NET 10 / WPF / C# 13 / CommunityToolkit.Mvvm / xUnit + FluentAssertions / Dirkster.AvalonDock 5.0.2

**Spec:** `docs/superpowers/specs/2026-11-29-workspace-trace-replay-signal-design.md` §11.1–§11.11；总 spec `docs/superpowers/specs/2026-11-29-canoe-workspace-design.md` §4.4、§6.2、§6.3、§6.4、§12.2 第 3 批、§13.2 #4/#8/#10。

## Global Constraints

- **提交纪律**：每个任务的「Commit」步骤**仅在用户明确授权提交时执行**。未授权时把改动留在工作区，并在 SDD 台账记录 `未提交`。不得自行 commit/push。
- **只跑定向测试**：禁止全量 `dotnet test`。每个任务只跑本任务列出的 `--filter`。用户曾因跑全量测试发火。
- **TDD**：每个任务先写失败测试（RED），跑出预期失败，再写最小实现（GREEN）。测试必须「去掉修复就变红」，不得写空转断言。
- **注释语言**：面向用户/业务逻辑用中文；技术 API、外部接口、协议字段用英文。
- **不许静默降级**：异常要么处理，要么显式上报，禁止 `catch { }` 吞掉。参与者的停止失败必须落到 `StopOutcome.Failed` 并显示给用户，不得报成成功。
- **不得用显示暂停冒充真实控制**（总 spec §2.3）：CAN 停止必须走采集门 + 服务层读数；只 detach 一个 sink 是假实现。
- **不得让 `OfflineReadOnly` 有任何真实代码路径**（§11.3）：枚举值先定义，本批无任何视图返回它。
- **AvalonDock 类型只允许出现在 `Workspace/Wpf/AvalonDockWorkspaceHost.cs`**（ADR §8.3，`AvalonDockIsolationTests` 守卫）。
- **`AppShellViewModel` 新增依赖一律做成可选参数**：它有 9 处测试构造点，必填参数会全红。但**可选参数必须由一条生产组合根断言守住**——这正是 2c 的 C2 教训（`TraceInstanceFactory` 漏注入无编译错，只让功能静默失效）。

## 本计划作出的六项裁决

| 决策点 | 裁决 | 理由 | 错了的代价 |
|---|---|---|---|
| §11.3 的 `IViewDataSourceProvider` 接口 + `DataSourceChanged` 事件 | **不建接口**，改为 `WorkspaceViewController.ResolveDataSource(instanceId)` 纯函数；数据来源由 `ViewDescriptor` 决定 | 本批数据来源**只由视图类型决定**（`replay` → Replay，其余 → Realtime），不存在运行时变更。造一个没人触发的事件，等于给 3a-2 留一个假扩展点——与 §11.3 自己「不得有任何代码路径返回 OfflineReadOnly」同一条纪律 | 将来某视图真能在实时/回放间切换时，要补事件源。属新增能力，不是返工 |
| §11.4 的 `IMeasurementParticipant.StopAsync` 返回类型 | 保留 `Task<StopOutcome>`，但 `PartiallyStopped` 由**通用参与者基类**统一计算（`HasResidualAfterStop ? PartiallyStopped : Stopped`），不在每个参与者里重复 | 契约与 spec 一致；判断只写一次 | 若某参与者需要非二元残余描述，要加 `Detail` 文案。零风险 |
| §11.4 参与者清单需要 DAG 层号 | 接口新增 `int StopOrder { get; }`（1..5，小的先停） | §11.6 的执行顺序是 DAG，没有层号就只能把顺序写死在协调器里，与「参与者自己声明能力」冲突 | 层号写错 → 停记录早于停采集 → 文件尾部丢帧。由 Task 7 的层序测试钉住 |
| `CanApi`（脚本 `can.onFrame`）归哪类 sink | **诊断类**（不受采集门影响） | 脚本是用户显式开启的独立任务，与记录同类。若归测量类，按 Stop 会静默掐断正在跑的诊断脚本，且脚本作者无从得知 | 若将来要求「Stop 也停脚本」，脚本已有 `script` 参与者单独管，不需要走采集门 |
| 采集门关闭时的帧计数口径 | `DeliveredWhileOpen` 每帧在门开时 +1；`DroppedWhileClosed` 每帧在门关且**至少跳过了一个测量类 sink** 时 +1 | 读数是「有多少帧没进测量管线」，不是「跳过了多少次 sink 调用」。后者会随 sink 数量膨胀，没法当证据 | 口径若被理解成按 sink 计，读数会大 5 倍。注释里写死 |
| 全局 Start/Stop 的确认框 | **计划非空即弹框**（列出将停止的任务与各参与者的 `StopConfirmation`），用户取消 → 零副作用 | 总 spec §6.3 两阶段 Stop 的原文要求。取消零副作用是 §13.2#10 的验收项 | 每次 Stop 多一次点击。若用户嫌烦，可后续加「记住选择」，不属本批 |

## Review Focus

1. **门关着时用户点「连接」** —— 重连后采集门必须自动打开。漏了这一步，用户按过一次 Stop 之后 Trace 永久冻结，而且没有任何异常、没有任何提示，只有「表格不再动」。对应 Task 3 的 `Reconnect_Reopens_Acquisition_Gate`。
2. **记录进行中按全局 Start** —— `RecordService.StartRecording` 首行是 `if (_isRecording) StopRecordingInner()`，随后 `append: false` 重开同一文件。记录参与者若不做 `IsActive` 短路，全局 Start 会**静默截断正在录的文件**。对应 Task 8 的 `Start_Does_Not_Truncate_An_In_Progress_Recording`。
3. **全局 Stop 时正在刷写** —— 必须走 `FlashPanelViewModel` 的安全停止流程，不得强杀；且必须要求确认。对应 Task 6 的 `Flash_Participant_Stops_Via_Safe_Path_With_Confirmation`。
4. **用户在确认框点取消** —— 必须零副作用：不调任何 `StopAsync`、不改任何状态、不关采集门。对应 Task 7 的 `Cancelling_The_Confirmation_Leaves_Everything_Running`。
5. **第二次按 Stop** —— 计划为空直接成功，不弹框、不重复停。对应 Task 7 的 `Second_Stop_With_Empty_Plan_Returns_Success_Without_Prompt`。

---

## 文件结构

**新增**

| 文件 | 职责 |
|---|---|
| `src/PeakCan.Host.Infrastructure/Channel/IMeasurementSink.cs` | 空标记接口：该 sink 属于测量管线，受采集门管辖 |
| `src/PeakCan.Host.Infrastructure/Channel/ChannelRouter/AcquisitionGate.partial.cs` | 采集门状态、两个读数、开/关与变更事件 |
| `src/PeakCan.Host.App/Services/Measurement/IMeasurementParticipant.cs` | 参与者契约 + `StopStatus` / `StopOutcome` / `StartOutcome` |
| `src/PeakCan.Host.App/Services/Measurement/MeasurementParticipant.cs` | 通用参与者实现（委托 + 状态源） |
| `src/PeakCan.Host.App/Services/Measurement/GlobalMeasurementCoordinator.cs` | 两阶段 Start/Stop、三态聚合、`MeasurementState` 推导 |
| `src/PeakCan.Host.App/Services/Measurement/MeasurementState.cs` | 状态枚举 |
| `src/PeakCan.Host.App/Services/Measurement/StopReport.cs` / `StartReport.cs` | 汇总结果与文案 |
| `src/PeakCan.Host.App/Workspace/Context/ViewDataSource.cs` | 视图数据来源枚举（3a-1） |
| `src/PeakCan.Host.App/ViewModels/AppShellViewModel/MeasurementFlow.cs` | `StartMeasurementCommand` / `StopMeasurementCommand` / 状态文案 |

**修改**

| 文件 | 改动 |
|---|---|
| `src/PeakCan.Host.Infrastructure/Channel/ChannelRouter/FrameRouting.partial.cs` | `OnChannelFrame` 加采集门判定 |
| `src/PeakCan.Host.App/Services/TraceService.cs`、`Services/Bench/BenchFrameHub.cs`、`Services/DbcDecodeBackgroundService.cs`、`Composition/J1939TpSinkAdapter.cs`、`Infrastructure/Statistics/BusStatisticsCollector.cs` | 实现 `IMeasurementSink` |
| `src/PeakCan.Host.App/Services/ChannelConnectionCoordinator.cs` | 连接成功后 `OpenAcquisition()` |
| `src/PeakCan.Host.App/Services/RecordService.cs` + `RecordService/Lifecycle.partial.cs` | 新增 `RecordingStateChanged` 事件 |
| `src/PeakCan.Host.App/ViewModels/RecordViewModel.cs` | 新增 `IsArmed` |
| `src/PeakCan.Host.App/ViewModels/Uds/SessionPanelViewModel.cs` | `StopTesterPresentLoop` 改 `internal` |
| `src/PeakCan.Host.App/Workspace/Wpf/IWorkspaceDockHost.cs` | 新增 `ActiveViewInstanceId` + `ActiveViewChanged` |
| `src/PeakCan.Host.App/Workspace/Wpf/AvalonDockWorkspaceHost.cs` | 订阅 `DockingManager.ActiveContentChanged` |
| `src/PeakCan.Host.App/Workspace/Wpf/InMemoryWorkspaceDockHost.cs` | `Activate` 时触发 |
| `src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs` | 新增 `ResolveDataSource` |
| `src/PeakCan.Host.App/ViewModels/AppShellViewModel.cs` | 新增可选 `GlobalMeasurementCoordinator` + 活动视图/来源属性 |
| `src/PeakCan.Host.App/AppShell.xaml` | 工具栏加「开始 / 停止 + 状态文字」 |
| `src/PeakCan.Host.App/AppShell.xaml.cs` | 订阅 `ActiveViewChanged`，上报活动主视图 |
| `src/PeakCan.Host.App/Composition/AppHostBuilder/AppServicesFlow.cs` | 注册参与者与协调器 |
| `src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs` | AppShell 工厂注入协调器 |
| `docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json` | 入口基线 +2 条、行号漂移 |

---

## Task 1: `ChannelRouter` 应用层采集门

**Files:**
- Create: `src/PeakCan.Host.Infrastructure/Channel/IMeasurementSink.cs`
- Create: `src/PeakCan.Host.Infrastructure/Channel/ChannelRouter/AcquisitionGate.partial.cs`
- Modify: `src/PeakCan.Host.Infrastructure/Channel/ChannelRouter/FrameRouting.partial.cs:29-100`
- Test: `tests/PeakCan.Host.Infrastructure.Tests/ChannelRouterAcquisitionGateTests.cs`

**Interfaces:**
- Consumes: 无（本批第一个任务）
- Produces:
  - `namespace PeakCan.Host.Infrastructure.Channel; public interface IMeasurementSink { }`
  - `ChannelRouter.IsAcquisitionOpen : bool`
  - `ChannelRouter.DeliveredWhileOpen : long`
  - `ChannelRouter.DroppedWhileClosed : long`
  - `ChannelRouter.CloseAcquisition() : void`
  - `ChannelRouter.OpenAcquisition() : void`
  - `ChannelRouter.AcquisitionGateChanged : event Action?`

- [ ] **Step 1: 写失败测试**

创建 `tests/PeakCan.Host.Infrastructure.Tests/ChannelRouterAcquisitionGateTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.Core;
using PeakCan.Host.Infrastructure.Channel;
using Xunit;

namespace PeakCan.Host.Infrastructure.Tests;

/// <summary>
/// 采集门：门关时测量类 sink 不再收帧，诊断类继续；两个服务层读数可证明分发确实停了。
/// </summary>
public class ChannelRouterAcquisitionGateTests
{
    private sealed class MeasurementFake : IMeasurementSink
    {
        public int Count;
        public void OnFrame(CanFrame f) => Count++;
        public void OnError(Exception ex) { }
    }

    private sealed class DiagnosticFake
    {
        public int Count;
        public void OnFrame(CanFrame f) => Count++;
        public void OnError(Exception ex) { }
    }

    /// <summary>诊断类 sink 的 IFrameSink 包装（不实现 IMeasurementSink）。</summary>
    private sealed class DiagnosticSink : IFrameSink
    {
        private readonly DiagnosticFake _inner;
        public DiagnosticSink(DiagnosticFake inner) => _inner = inner;
        public void OnFrame(CanFrame f) => _inner.OnFrame(f);
        public void OnError(Exception ex) => _inner.OnError(ex);
    }

    private sealed class MeasurementSink : IFrameSink, IMeasurementSink
    {
        private readonly MeasurementFake _inner;
        public MeasurementSink(MeasurementFake inner) => _inner = inner;
        public void OnFrame(CanFrame f) => _inner.OnFrame(f);
        public void OnError(Exception ex) => _inner.OnError(ex);
    }

    private sealed class FakeChannel : ICanChannel
    {
        // 照抄 ChannelRouterTests.FakeChannel 的形状：Id 用 ChannelId.None。
        // 不要自创 `new ChannelId(1)`——该类型没有公开的 int 构造器。
        public ChannelId Id => ChannelId.None;
        public bool IsConnected => true;
        public event Action<CanFrame>? FrameReceived;
        public event Action<ReadLoopError>? ReadLoopError;
        public Task<Result<Unit>> ConnectAsync(BaudRate baud, bool fd, CancellationToken ct = default)
            => Task.FromResult(Result<Unit>.Ok(default));
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask<Result<Unit>> WriteAsync(CanFrame frame, CancellationToken ct = default)
            => ValueTask.FromResult(Result<Unit>.Ok(default));
        public void Raise(CanFrame f) => FrameReceived?.Invoke(f);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static CanFrame Frame() =>
        new(new CanId(0x100, FrameFormat.Standard), new byte[] { 0x01 }, FrameFlags.None, ChannelId.None, default);

    [Fact]
    public void Closed_Gate_Stops_Measurement_Sinks_But_Not_Diagnostic_Sinks()
    {
        var ch = new FakeChannel();
        var measurement = new MeasurementFake();
        var diagnostic = new DiagnosticFake();
        var router = new ChannelRouter();
        router.RegisterChannel(ch);
        router.AttachSink(new MeasurementSink(measurement));
        router.AttachSink(new DiagnosticSink(diagnostic));

        router.CloseAcquisition();
        ch.Raise(Frame());

        measurement.Count.Should().Be(0, "门关后测量类 sink 不得再收到帧——这就是「停止采集」的本体");
        diagnostic.Count.Should().Be(1, "诊断类（ISO-TP / 记录 / 脚本）必须继续，否则 Stop 会打断正在进行的刷写");
    }

    [Fact]
    public void Open_Gate_Delivers_To_Every_Sink()
    {
        var ch = new FakeChannel();
        var measurement = new MeasurementFake();
        var diagnostic = new DiagnosticFake();
        var router = new ChannelRouter();
        router.RegisterChannel(ch);
        router.AttachSink(new MeasurementSink(measurement));
        router.AttachSink(new DiagnosticSink(diagnostic));

        ch.Raise(Frame());

        measurement.Count.Should().Be(1);
        diagnostic.Count.Should().Be(1);
    }

    [Fact]
    public void Counters_Prove_Delivery_And_Drop()
    {
        var ch = new FakeChannel();
        var router = new ChannelRouter();
        router.RegisterChannel(ch);
        router.AttachSink(new MeasurementSink(new MeasurementFake()));

        ch.Raise(Frame());
        ch.Raise(Frame());
        router.DeliveredWhileOpen.Should().Be(2);
        router.DroppedWhileClosed.Should().Be(0);

        router.CloseAcquisition();
        ch.Raise(Frame());
        ch.Raise(Frame());
        ch.Raise(Frame());

        router.DeliveredWhileOpen.Should().Be(2, "门关后不得再计投递");
        router.DroppedWhileClosed.Should().Be(3, "门关时按帧计一次丢弃，不按 sink 计");
    }

    [Fact]
    public void Gate_Is_Open_By_Default()
    {
        new ChannelRouter().IsAcquisitionOpen.Should().BeTrue(
            "宿主启动即开始采集是既有行为；采集门默认必须是开的，否则升级即静默断流");
    }

    [Fact]
    public void Open_And_Close_Are_Idempotent_And_Raise_Change_Event()
    {
        var router = new ChannelRouter();
        var raised = 0;
        router.AcquisitionGateChanged += () => raised++;

        router.OpenAcquisition();   // 门默认已开 → 空操作，不通知
        router.CloseAcquisition();  // 第一次真实翻转 → 通知
        router.CloseAcquisition();  // 幂等 → 不通知

        router.IsAcquisitionOpen.Should().BeFalse();
        raised.Should().Be(1, "门默认是开的，Open 是空操作；只有第一次 Close 是真实翻转，重复 Close 不重复通知");
    }

    [Fact]
    public void Reopen_From_Closed_Flips_State_And_Raises_Once()
    {
        // 这条单独立出来，是因为上面的 Open_And_Close 里 Open 是在「门已开」时调的，
        // 属空操作——把 OpenAcquisition 的实现体删空，那条测试照样全绿。
        // 只有从「门关」到「门开」的真实翻转才能钉住 Open 的行为。
        var router = new ChannelRouter();
        var raised = 0;
        router.AcquisitionGateChanged += () => raised++;

        router.CloseAcquisition();          // 真实翻转 1
        router.OpenAcquisition();           // 真实翻转 2
        router.OpenAcquisition();           // 幂等，不通知

        router.IsAcquisitionOpen.Should().BeTrue();
        raised.Should().Be(2, "关→开是第二次真实翻转；重复 Open 不重复通知");
    }

    [Fact]
    public void Closed_Gate_With_Only_Diagnostic_Sinks_Does_Not_Count_As_Delivered()
    {
        // 门关 + 路由器上只有诊断类 sink：帧照常送达诊断 sink，但两个读数都不动。
        // 它们衡量的是测量管线的吞吐/丢弃，不是 router 的总吞吐。
        var ch = new FakeChannel();
        var diagnostic = new DiagnosticFake();
        var router = new ChannelRouter();
        router.RegisterChannel(ch);
        router.AttachSink(new DiagnosticSink(diagnostic));

        router.CloseAcquisition();
        ch.Raise(Frame());

        diagnostic.Count.Should().Be(1, "诊断类 sink 在门关时仍要收帧");
        router.DeliveredWhileOpen.Should().Be(0, "门关时不得计入投递");
        router.DroppedWhileClosed.Should().Be(0, "没有测量类 sink 被跳过，不算丢弃");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Infrastructure.Tests --filter FullyQualifiedName~ChannelRouterAcquisitionGateTests`
Expected: 编译失败 —— `IMeasurementSink` / `CloseAcquisition` / `DeliveredWhileOpen` 等不存在。

- [ ] **Step 3: 写最小实现**

创建 `src/PeakCan.Host.Infrastructure/Channel/IMeasurementSink.cs`：

```csharp
namespace PeakCan.Host.Infrastructure.Channel;

/// <summary>
/// 标记：该 sink 属于「测量管线」（Trace / 统计 / DBC 解码 / J1939 / 台架读回）。
/// <para>
/// <see cref="ChannelRouter.CloseAcquisition"/> 之后，帧不再分发给实现了本接口的 sink。
/// 未实现者（诊断类：ISO-TP、记录、脚本 <c>CanApi</c>）继续收帧——停止采集不得打断
/// 正在进行的刷写或诊断。
/// </para>
/// <para>
/// 空接口是刻意的：它不引入任何行为，只是一个分类标记。用类型名硬编码判断会让
/// Infrastructure 层反向依赖 App 层的具体类型。
/// </para>
/// </summary>
public interface IMeasurementSink
{
}
```

创建 `src/PeakCan.Host.Infrastructure/Channel/ChannelRouter/AcquisitionGate.partial.cs`：

```csharp
// ChannelRouter/AcquisitionGate.partial.cs —— 应用层采集门（总 spec §2.3 / §4.4 / §6.3）。
//
// 与连接状态正交：可以「已连接 + 采集门关闭」。关的是应用层分发，不是硬件读循环。
// 读循环仍在跑，帧仍在到达——DroppedWhileClosed 会持续增长，这是刻意的诚实读数。

namespace PeakCan.Host.Infrastructure.Channel;

public sealed partial class ChannelRouter
{
    // volatile：OnChannelFrame 在 SDK 读线程上读，Open/Close 从 UI 线程写。
    private volatile bool _acquisitionOpen = true;
    private long _deliveredWhileOpen;
    private long _droppedWhileClosed;

    /// <summary>采集门是否打开。默认打开——宿主启动即采集是既有行为。</summary>
    public bool IsAcquisitionOpen => _acquisitionOpen;

    /// <summary>
    /// 门开期间分发的帧数。<b>按帧计</b>，不按 sink 计。
    /// 服务层读数：用于证明「采集确实在进行」，不是靠 UI 文字。
    /// </summary>
    public long DeliveredWhileOpen => Interlocked.Read(ref _deliveredWhileOpen);

    /// <summary>
    /// 门关期间被拦下的帧数。<b>按帧计一次</b>——一帧只要跳过了至少一个测量类 sink
    /// 就记一次，不随 sink 数量膨胀。
    /// </summary>
    public long DroppedWhileClosed => Interlocked.Read(ref _droppedWhileClosed);

    /// <summary>门状态翻转。只有真实翻转才触发，重复 Close/Open 不重复通知。</summary>
    public event Action? AcquisitionGateChanged;

    /// <summary>
    /// 关闭采集门：此后帧只分发给诊断类 sink（ISO-TP / 记录 / 脚本）。
    /// 幂等。
    /// </summary>
    public void CloseAcquisition()
    {
        if (!_acquisitionOpen) return;
        _acquisitionOpen = false;
        AcquisitionGateChanged?.Invoke();
    }

    /// <summary>
    /// 打开采集门：恢复向全部 sink 分发。幂等。
    /// <para>
    /// 恢复触发点有三个，缺一不可（子 spec §11.5）：全局 Start、重连成功、
    /// Trace 的「恢复实时」。缺了重连那一个，用户按过一次 Stop 之后 Trace 永久冻结。
    /// </para>
    /// </summary>
    public void OpenAcquisition()
    {
        if (_acquisitionOpen) return;
        _acquisitionOpen = true;
        AcquisitionGateChanged?.Invoke();
    }
}
```

修改 `src/PeakCan.Host.Infrastructure/Channel/ChannelRouter/FrameRouting.partial.cs` 的 `OnChannelFrame`：把 sink 循环包上采集门判定。修改后的方法体：

```csharp
    private void OnChannelFrame(CanFrame frame)
    {
        // v3.5.7 PATCH: Volatile.Read on a reference-type field is the
        // canonical acquire-fence read — single load, no constraint
        // gymnastics, no per-frame Interlocked.MemoryBarrier.
        var sinks = Volatile.Read(ref _sinks) ?? EmptySinks;

        // 采集门（总 spec §2.3）：关着时跳过测量类 sink，诊断类继续。
        // 按「帧」记一次丢弃，不按 sink 记——读数是「有多少帧没进测量管线」。
        var open = _acquisitionOpen;
        var droppedThisFrame = false;

        for (var i = 0; i < sinks.Length; i++)
        {
            var s = sinks[i];
            if (!open && s is IMeasurementSink)
            {
                droppedThisFrame = true;
                continue;
            }
            try
            {
                s.OnFrame(frame);
            }
            // OperationCanceledException is allowed to propagate so a sink
            // that is mid-shutdown (per ICanChannel's CTS disposal contract)
            // can abort the read loop cleanly. Other exceptions are caught
            // and rerouted to OnError for per-sink isolation.
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // v1.2.13 PATCH Item 9: log the ORIGINAL OnFrame exception BEFORE
                // delegating to OnError. The inner OnError exception (logged by
                // LogSinkOnError below) is the secondary; operators need the root
                // cause from OnFrame to diagnose misbehaving sinks.
                LogChannelRouterSinkOnFrameFailed(_logger, ex, s.GetType().Name);

                // Per-sink isolation: surface the failure to the same sink
                // so it can log. Do not propagate to the channel's read
                // loop (that would silently kill traffic for all sinks).
                try
                {
                    s.OnError(ex);
                }
                catch (Exception onErrorEx)
                {
                    // Per spec section 6.2 ("Never silently swallow errors"),
                    // the secondary exception must be observable. v1.2.12
                    // PATCH Item 11: route through ILogger so Release builds
                    // retain the record (the previous Debug.WriteLine was
                    // stripped when DEBUG was not defined). The original
                    // exception is captured via `when` filter + scope; the
                    // structured exception object carries the full ToString.
                    LogSinkOnError(_logger, onErrorEx, s.GetType().Name);
                    // v3.14.0 MINOR A5: wrap DetachSink in an inner try/catch.
                    // The class xmldoc (lines 67-71) says "do not reorder and
                    // do not wrap DetachSink in another try/catch". The intent
                    try
                    {
                        DetachSink(s);
                    }
                    catch (Exception detachEx)
                    {
                        LogDetachSinkFailed(_logger, detachEx, s.GetType().Name);
                    }
                }
            }
        }

        // 口径：DroppedWhileClosed 只在「门关且跳过了测量类 sink」时 +1；
        // DeliveredWhileOpen 只在「门开」时 +1。门关但无测量 sink（只剩诊断类）时
        // 两个计数都不动——那两个读数衡量的是测量管线的吞吐/丢弃，不是 router 的总吞吐。
        if (droppedThisFrame) Interlocked.Increment(ref _droppedWhileClosed);
        else if (open) Interlocked.Increment(ref _deliveredWhileOpen);
    }
```

> **注意**：`FrameRouting.partial.cs` 原有的注释块（v3.5.7 / v1.2.13 / v3.14.0）必须**逐字保留**——它们是这个文件的变更史，删掉会让后来的人重新踩同样的坑。只加采集门那几行。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.Infrastructure.Tests --filter FullyQualifiedName~ChannelRouterAcquisitionGateTests`
Expected: 5/5 pass。

再跑既有扇出测试确认零回归：
Run: `dotnet test tests/PeakCan.Host.Infrastructure.Tests --filter FullyQualifiedName~ChannelRouterTests`
Expected: 全绿。

- [ ] **Step 5: 反向验证**

把 `if (!open && s is IMeasurementSink)` 改成 `if (false && s is IMeasurementSink)`，重跑 Step 4 第一条命令。
Expected: `Closed_Gate_Stops_Measurement_Sinks_But_Not_Diagnostic_Sinks` 变红（measurement.Count 为 1）。
还原后再跑，必须恢复全绿。**不做反向验证就不算完成本任务。**

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.Infrastructure/Channel/ tests/PeakCan.Host.Infrastructure.Tests/ChannelRouterAcquisitionGateTests.cs
git commit -m "feat(infra): add an application-level acquisition gate to ChannelRouter"
```

---

## Task 2: 给五个测量类 sink 打标记，并用清单测试守住分类

**Files:**
- Modify: `src/PeakCan.Host.App/Services/TraceService.cs:49`
- Modify: `src/PeakCan.Host.App/Services/Bench/BenchFrameHub.cs:23`
- Modify: `src/PeakCan.Host.App/Services/DbcDecodeBackgroundService.cs:32`
- Modify: `src/PeakCan.Host.App/Composition/J1939TpSinkAdapter.cs:48`
- Modify: `src/PeakCan.Host.Infrastructure/Statistics/BusStatisticsCollector.cs:47`
- Test: `tests/PeakCan.Host.App.Tests/Services/MeasurementSinkClassificationTests.cs`

**Interfaces:**
- Consumes: Task 1 的 `IMeasurementSink`
- Produces: 无新 API，只是让 5 个既有类型实现标记接口

- [ ] **Step 1: 写失败测试**

创建 `tests/PeakCan.Host.App.Tests/Services/MeasurementSinkClassificationTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.Composition;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.App.Services.Scripting;
using PeakCan.Host.Infrastructure.Channel;
using PeakCan.Host.Infrastructure.Statistics;
using Xunit;

namespace PeakCan.Host.App.Tests.Services;

/// <summary>
/// 采集门的分类清单守卫。
/// <para>
/// 这条测试存在的理由：分类漏掉一个 sink，表现为「按了停止，那个面板还在动」——
/// 没有异常、没有日志，只有用户看得见的假停止。清单测试让「漏分类」在 CI 上变红。
/// </para>
/// <para>
/// 新增 sink 时必须二选一：归测量类就实现 <see cref="IMeasurementSink"/> 并加进下面
/// 第一个 Theory；归诊断类就加进第二个。两边都不加 → 没有测试守它，但也不会假绿。
/// </para>
/// </summary>
public class MeasurementSinkClassificationTests
{
    // 清单的单一来源：Theory 与 Fact 都从这里派生，新增 sink 只改这一处。
    private static readonly Type[] KnownMeasurementSinks =
    [
        typeof(TraceService),              // Trace 是测量管线的第一站
        typeof(BusStatisticsCollector),    // 统计随采集停止
        typeof(DbcDecodeBackgroundService),// 解码随采集停止
        typeof(J1939TpSinkAdapter),        // J1939 面板随采集停止
        typeof(BenchFrameHub),             // 台架读回随采集停止
    ];

    private static readonly Type[] KnownDiagnosticSinks =
    [
        typeof(RecordService),      // 记录是用户显式开启的独立任务，由 record 参与者单独停
        typeof(IsoTpSinkAdapter),   // ISO-TP 继续，否则 Stop 会打断正在进行的刷写
        typeof(CanApi),             // 脚本是独立任务，Stop 不应静默掐断正在跑的诊断脚本
    ];

    public static TheoryData<Type> MeasurementSinkTypes()
    {
        var data = new TheoryData<Type>();
        foreach (var t in KnownMeasurementSinks) data.Add(t);
        return data;
    }

    public static TheoryData<Type> DiagnosticSinkTypes()
    {
        var data = new TheoryData<Type>();
        foreach (var t in KnownDiagnosticSinks) data.Add(t);
        return data;
    }

    [Theory]
    [MemberData(nameof(MeasurementSinkTypes))]
    public void Measurement_Sinks_Are_Marked(Type sinkType)
        => typeof(IMeasurementSink).IsAssignableFrom(sinkType).Should().BeTrue(
            $"{sinkType.Name} 属于测量类，必须实现 IMeasurementSink，否则停止采集后它还在更新");

    [Theory]
    [MemberData(nameof(DiagnosticSinkTypes))]
    public void Diagnostic_Sinks_Are_Not_Marked(Type sinkType)
        => typeof(IMeasurementSink).IsAssignableFrom(sinkType).Should().BeFalse(
            $"{sinkType.Name} 属于诊断类，不得实现 IMeasurementSink");

    /// <summary>
    /// 分类是 fail-open 的：新加的 sink 忘了实现 <see cref="IMeasurementSink"/>，
    /// 门关时它照样收帧，且没有任何报错。上面两条 Theory 只枚举「当前已知」的类型，
    /// 挡不住未来新增。这条扫描 <c>PeakCan.Host.App</c> 与 <c>PeakCan.Host.Infrastructure</c>
    /// 两个程序集里的全部非抽象 <see cref="IFrameSink"/> 实现，要求每一个都在已知清单里之一。
    /// <para>
    /// <b>扫描范围是这两个程序集，不是「全部」</b>——第三个程序集里加 sink 这条扫不到。
    /// 下面 <see cref="Only_App_And_Cli_Reference_Infrastructure"/> 钉住引用 Infrastructure 的
    /// 项目清单，扩项目时在那里变红，提示同步扩大本守卫的扫描范围。
    /// </para>
    /// </summary>
    [Fact]
    public void Every_Frame_Sink_Is_Explicitly_Classified()
    {
        var known = KnownMeasurementSinks.Concat(KnownDiagnosticSinks).ToHashSet();

        var appAssembly = typeof(TraceService).Assembly;
        var infraAssembly = typeof(BusStatisticsCollector).Assembly;
        // 不要加 IsClass: true——struct 实现的 sink 同样要归类。
        var implementers = appAssembly.GetTypes()
            .Concat(infraAssembly.GetTypes())
            .Where(t => !t.IsAbstract && typeof(IFrameSink).IsAssignableFrom(t))
            .ToArray();

        var unclassified = implementers.Where(t => !known.Contains(t)).Select(t => t.FullName).ToArray();

        unclassified.Should().BeEmpty(
            "新增 IFrameSink 实现必须显式归类：测量类实现 IMeasurementSink 并加进 KnownMeasurementSinks，"
            + "诊断类加进 KnownDiagnosticSinks。两边都不加，门关时它会静默继续收帧（fail-open）");
    }

    /// <summary>
    /// 上面那条守卫只扫 App 与 Infrastructure。若将来有新项目引用
    /// <c>PeakCan.Host.Infrastructure</c> 并加了 <see cref="IFrameSink"/> 实现，它就扫不到。
    /// 这条钉住「引用 Infrastructure 的项目清单」，扩项目时在这里变红。
    /// </summary>
    [Fact]
    public void Only_App_And_Cli_Reference_Infrastructure()
    {
        var repoRoot = FindRepoRoot();
        var referencing = Directory.GetFiles(Path.Combine(repoRoot, "src"), "*.csproj",
                SearchOption.AllDirectories)
            .Where(f => File.ReadAllText(f).Contains("PeakCan.Host.Infrastructure.csproj",
                StringComparison.Ordinal))
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        referencing.Should().Equal(["PeakCan.Host.App", "PeakCan.Host.Cli"],
            "新项目引用 Infrastructure 后，Every_Frame_Sink_Is_Explicitly_Classified 就扫不到它的 sink 了；"
            + "扩清单时请同步扩大那条守卫的扫描范围");

        var cliSinks = Directory.GetFiles(Path.Combine(repoRoot, "src", "PeakCan.Host.Cli"), "*.cs",
                SearchOption.AllDirectories)
            .Where(f => File.ReadAllText(f).Contains(": IFrameSink", StringComparison.Ordinal))
            .ToArray();
        cliSinks.Should().BeEmpty("CLI 里出现 IFrameSink 实现时，必须把它的程序集纳入分类守卫的扫描范围");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("找不到 PeakCan.Host.slnx");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests --filter FullyQualifiedName~MeasurementSinkClassificationTests`
Expected: 5 个测量类用例失败（`IsAssignableFrom` 返回 false）。

- [ ] **Step 3: 写最小实现**

五个类型各改一处声明（只加接口名，不加任何成员）：

| 文件:行 | 改前 | 改后 |
|---|---|---|
| `Services/TraceService.cs:49` | `public sealed partial class TraceService : BackgroundService, IFrameSink` | `public sealed partial class TraceService : BackgroundService, IFrameSink, IMeasurementSink` |
| `Services/Bench/BenchFrameHub.cs:23` | `public sealed class BenchFrameHub : IFrameSink` | `public sealed class BenchFrameHub : IFrameSink, IMeasurementSink` |
| `Services/DbcDecodeBackgroundService.cs:32` | `public sealed partial class DbcDecodeBackgroundService : BackgroundService, IFrameSink` | `public sealed partial class DbcDecodeBackgroundService : BackgroundService, IFrameSink, IMeasurementSink` |
| `Composition/J1939TpSinkAdapter.cs:48` | `internal sealed partial class J1939TpSinkAdapter : IFrameSink` | `internal sealed partial class J1939TpSinkAdapter : IFrameSink, IMeasurementSink` |
| `Infrastructure/Statistics/BusStatisticsCollector.cs:47` | `public sealed class BusStatisticsCollector : IFrameSink` | `public sealed class BusStatisticsCollector : IFrameSink, IMeasurementSink` |

五个文件都需要 `using PeakCan.Host.Infrastructure.Channel;`（多数已有，缺的补上）。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests --filter FullyQualifiedName~MeasurementSinkClassificationTests`
Expected: 8/8 pass。

- [ ] **Step 5: 反向验证**

把 `TraceService` 的声明改回 `: BackgroundService, IFrameSink`，重跑。
Expected: `Measurement_Sinks_Are_Marked(sinkType: TraceService, ...)` 变红。还原。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Services/ src/PeakCan.Host.App/Composition/J1939TpSinkAdapter.cs src/PeakCan.Host.Infrastructure/Statistics/BusStatisticsCollector.cs tests/PeakCan.Host.App.Tests/Services/MeasurementSinkClassificationTests.cs
git commit -m "feat(app): classify the five measurement sinks behind the acquisition gate"
```

---

## Task 3: 重连后自动打开采集门

**Files:**
- Modify: `src/PeakCan.Host.App/Services/ChannelConnectionCoordinator.cs:107-200`
- Test: `tests/PeakCan.Host.App.Tests/Services/ChannelConnectionCoordinatorAcquisitionTests.cs`

**Interfaces:**
- Consumes: `ChannelRouter.OpenAcquisition()`（Task 1）
- Produces: 无新 API

- [ ] **Step 1: 写失败测试**

创建 `tests/PeakCan.Host.App.Tests/Services/ChannelConnectionCoordinatorAcquisitionTests.cs`。

> **已核实**：`ChannelConnectionCoordinatorSecOcTests.cs` 里**没有** `NewCoordinator` / `SingleChannelConfig`。
> 可照抄的是它的 `FakeCanChannel`（`Id => ChannelId.None` 或 `new ChannelId(handle)`）、
> `Cfg(ushort handle = 0x51)` 与三参构造
> `new ChannelConnectionCoordinator(factory, router, sendService)`（其余参数全可选）。
> **不要修改既有测试文件**，在本测试类里自建辅助。

下面用例里的 `NewCoordinator()` / `SingleChannelConfig()` 需要你在本类内实现，例如：

```csharp
    private static (ChannelConnectionCoordinator, ChannelRouter, IChannelFactory) NewCoordinator()
    {
        var router = new ChannelRouter(NullLogger<ChannelRouter>.Instance);
        var factory = Substitute.For<IChannelFactory>();
        factory.Create(Arg.Any<ChannelId>()).Returns(_ => new FakeCanChannel(ChannelId.None));
        var coordinator = new ChannelConnectionCoordinator(
            factory, router, new SendService(NullLogger<SendService>.Instance));
        return (coordinator, router, factory);
    }

    private static ConnectionConfig SingleChannelConfig() => new(
        new ChannelInfo(0x51, "PCAN_USBBUS1"), BaudRate.CanFd1Mbps, IsFd: true);
```
（`FakeCanChannel` 照抄 SecOc 测试里那个：`ConnectAsync` 返回 Ok、`Id` 可给 `ChannelId.None`、其余成员空实现。）

```csharp
    [Fact]
    public async Task Reconnect_Reopens_Acquisition_Gate()
    {
        // 场景：用户按过全局 Stop（门已关），随后断开再连接。
        // 门若不自动打开，Trace 会永久冻结——没有异常，只有「表格不再动」。
        var (coordinator, router, _) = NewCoordinator();
        router.CloseAcquisition();
        router.IsAcquisitionOpen.Should().BeFalse();

        await coordinator.ConnectAllAsync([SingleChannelConfig()]);

        router.IsAcquisitionOpen.Should().BeTrue(
            "重连是三个恢复触发点之一（子 spec §11.5）；漏了它，Stop 之后 Trace 永久冻结");
    }

    [Fact]
    public async Task Failed_Connect_Does_Not_Open_Acquisition_Gate()
    {
        // 一路都没连上时不该开门：门开着会让 Trace 以为有数据在流，
        // 而实际上一帧都不会到。用户看到「采集中」却什么都没有。
        // 这条钉住「不能无条件开门」——只有正向用例的话，实现写成
        // 无条件 OpenAcquisition() 也会全绿。
        var (coordinator, router, factory) = NewCoordinator();
        factory.Create(Arg.Any<ChannelId>()).Returns(_ => new FailingCanChannel());
        router.CloseAcquisition();

        await coordinator.ConnectAllAsync([SingleChannelConfig()]);

        router.IsAcquisitionOpen.Should().BeFalse(
            "一路都没连上，开门只会让 UI 显示「采集中」而实际无数据");
    }
```

`FailingCanChannel` 照 `FakeCanChannel` 抄，只改 `ConnectAsync` 返回失败
（`Result<Unit>.Fail(...)` 的具体写法照抄 SecOc 测试或 Core 里现成的失败构造）。

> 若 `ChannelConnectionCoordinatorSecOcTests.cs` 里没有可直接复用的 `NewCoordinator` / `SingleChannelConfig`，就在本测试类里照抄它的构造辅助（保持同款 `FakeChannel` 与 `IChannelFactory` 替身），不要修改既有测试文件。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests --filter FullyQualifiedName~ChannelConnectionCoordinatorAcquisitionTests`
Expected: FAIL —— `IsAcquisitionOpen` 仍为 false。

- [ ] **Step 3: 写最小实现**

在 `ChannelConnectionCoordinator.ConnectAllAsync` 里，**只要有任意一路连接成功**就打开采集门。

已核实的插入点（`ChannelConnectionCoordinator.cs:190-195`）：

```csharp
        var connected = Connections.Where(c => c.State == "已连接").ToList();
        _sendService.SetChannels(connected.ToDictionary(c => c.Channel.Id, c => c.Channel));
        _sendService.ActiveChannel = connected.FirstOrDefault()?.Channel;

        return new ConnectRunResult(connected.Count, lastFailureText);
```

在这段 `_sendService.ActiveChannel = ...` 之后、`return new ConnectRunResult(...)` 之前插入：

```csharp
        // 子 spec §11.5 恢复触发点之二：重连成功后必须打开采集门。
        // 否则用户按过一次全局 Stop 之后，重连也拿不回采集——Trace 永久冻结，
        // 且没有任何异常可抓（帧到了 router 就被门挡掉，读循环一切正常）。
        if (connected.Count > 0)
        {
            _router.OpenAcquisition();
        }
```

用该方法里已有的 `connected` 局部变量（上面刚查出来的成功列表），**不要**新增统计变量。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests --filter FullyQualifiedName~ChannelConnectionCoordinator`
Expected: 新用例 pass，既有 SecOc 用例全绿。

- [ ] **Step 5: 反向验证**

A. 把 Step 3 加的行注释掉，重跑 Step 4。
Expected: `Reconnect_Reopens_Acquisition_Gate` 变红。还原。

B. 把 Step 3 改成无条件的 `_router.OpenAcquisition();`（去掉 `if`），重跑 Step 4。
Expected: `Failed_Connect_Does_Not_Open_Acquisition_Gate` 变红。还原。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Services/ChannelConnectionCoordinator.cs tests/PeakCan.Host.App.Tests/Services/ChannelConnectionCoordinatorAcquisitionTests.cs
git commit -m "feat(app): reopen the acquisition gate when a connection succeeds"
```

---

## Task 4: 测量领域契约与 `GlobalMeasurementCoordinator` 骨架

**Files:**
- Create: `src/PeakCan.Host.App/Services/Measurement/MeasurementState.cs`
- Create: `src/PeakCan.Host.App/Services/Measurement/IMeasurementParticipant.cs`
- Create: `src/PeakCan.Host.App/Services/Measurement/MeasurementParticipant.cs`
- Create: `src/PeakCan.Host.App/Services/Measurement/GlobalMeasurementCoordinator.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Measurement/GlobalMeasurementCoordinatorTests.cs`

**Interfaces:**
- Consumes: 无
- Produces:
  - `enum StopStatus { Stopped, PartiallyStopped, Failed }`
  - `sealed record StopOutcome(string ParticipantId, string DisplayName, StopStatus Status, string? Detail)`
  - `sealed record StartOutcome(string ParticipantId, string DisplayName, bool Succeeded, string? Detail)`
  - `interface IMeasurementParticipant`（见下）
  - `enum MeasurementState { Stopped, Running, Starting, Stopping, Faulted }`
  - `sealed class GlobalMeasurementCoordinator`：`State`、`StateChanged`、`ActiveParticipantNames`、`StopAsync(Window?, CancellationToken)`、`StartAsync(CancellationToken)`

- [ ] **Step 1: 写失败测试**

先创建共享测试替身 `tests/PeakCan.Host.App.Tests/Services/Measurement/FakeParticipant.cs`（Task 7/8/10 都会用到，**不要**把它写成某个测试类的嵌套类）：

```csharp
using PeakCan.Host.App.Services.Measurement;

namespace PeakCan.Host.App.Tests.Services.Measurement;

/// <summary>可控参与者：测试自己决定何时活动、何时翻转、何时失败。</summary>
public sealed class FakeParticipant : IMeasurementParticipant
{
    private bool _active;

    public FakeParticipant(string id, int stopOrder = 1, bool residual = false, string? confirmation = null)
    {
        ParticipantId = id;
        DisplayName = id;
        StopOrder = stopOrder;
        HasResidualAfterStop = residual;
        StopConfirmation = confirmation;
    }

    public string ParticipantId { get; }
    public string DisplayName { get; }
    public int StopOrder { get; }
    public bool HasResidualAfterStop { get; }
    public string? StopConfirmation { get; }
    public bool IsActive => _active;

    public int StopCalls;
    public int StartCalls;
    public bool ThrowOnStop;
    public Func<Task<StartOutcome?>>? StartBehavior;

    public Task<StopOutcome> StopAsync(CancellationToken ct)
    {
        StopCalls++;
        if (ThrowOnStop) throw new InvalidOperationException($"{ParticipantId} stop failed");
        _active = false;
        return Task.FromResult(new StopOutcome(
            ParticipantId, DisplayName,
            HasResidualAfterStop ? StopStatus.PartiallyStopped : StopStatus.Stopped,
            null));
    }

    public async Task<StartOutcome?> StartAsync(CancellationToken ct)
    {
        StartCalls++;
        if (StartBehavior is not null) return await StartBehavior();
        _active = true;
        return new StartOutcome(ParticipantId, DisplayName, true, null);
    }

    public event EventHandler? ActiveChanged;

    public void SetActive(bool value)
    {
        if (_active == value) return;
        _active = value;
        ActiveChanged?.Invoke(this, EventArgs.Empty);
    }
}
```

再创建 `tests/PeakCan.Host.App.Tests/Services/Measurement/GlobalMeasurementCoordinatorTests.cs`。本任务只测**状态推导与参与者事件订阅**，Stop/Start 流程在 Task 7/8：

```csharp
using FluentAssertions;
using PeakCan.Host.App.Services.Measurement;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Measurement;

public class GlobalMeasurementCoordinatorTests
{
    [Fact]
    public void State_Is_Stopped_When_No_Participant_Is_Active()
    {
        var c = new GlobalMeasurementCoordinator([new FakeParticipant("a")], null, null);
        c.State.Should().Be(MeasurementState.Stopped);
    }

    [Fact]
    public void State_Becomes_Running_When_Any_Participant_Becomes_Active()
    {
        var p = new FakeParticipant("a");
        var c = new GlobalMeasurementCoordinator([p], null, null);
        var raised = 0;
        c.StateChanged += (_, _) => raised++;

        p.SetActive(true);

        c.State.Should().Be(MeasurementState.Running,
            "协调器必须订阅参与者的 ActiveChanged 刷新状态，不靠轮询（子 spec §11.8）");
        raised.Should().BeGreaterThan(0);
    }

    [Fact]
    public void ActiveParticipantNames_List_Only_Active_Ones_In_StopOrder()
    {
        var a = new FakeParticipant("later", stopOrder: 5);
        var b = new FakeParticipant("earlier", stopOrder: 1);
        var c = new GlobalMeasurementCoordinator([a, b], null, null);
        a.SetActive(true);
        b.SetActive(true);

        c.ActiveParticipantNames.Should().Equal(["earlier", "later"],
            "在跑任务按停止顺序列出，用户才知道 Stop 会先动谁");
    }

    [Fact]
    public void MeasurementParticipant_Reports_PartiallyStopped_When_It_Has_Residual()
    {
        var p = new MeasurementParticipant(
            "acquisition.can", "CAN 采集", stopOrder: 4,
            isActive: () => true,
            stop: _ => Task.CompletedTask,
            hasResidualAfterStop: true);

        var outcome = p.StopAsync(CancellationToken.None).GetAwaiter().GetResult();

        outcome.Status.Should().Be(StopStatus.PartiallyStopped,
            "有残余的领域不得报「已停止」——CAN 门关了但硬件仍连接");
    }

    [Fact]
    public void MeasurementParticipant_Reports_Failed_When_Stop_Throws()
    {
        var p = new MeasurementParticipant(
            "x", "X", stopOrder: 1,
            isActive: () => true,
            stop: _ => throw new InvalidOperationException("boom"));

        var outcome = p.StopAsync(CancellationToken.None).GetAwaiter().GetResult();

        outcome.Status.Should().Be(StopStatus.Failed);
        outcome.Detail.Should().Contain("boom", "失败原因必须带给用户，不得吞掉");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests --filter FullyQualifiedName~GlobalMeasurementCoordinatorTests`
Expected: 编译失败——类型不存在。

- [ ] **Step 3: 写最小实现**

创建 `src/PeakCan.Host.App/Services/Measurement/MeasurementState.cs`：

```csharp
namespace PeakCan.Host.App.Services.Measurement;

/// <summary>全局测量的宏观状态（总 spec §6.4）。</summary>
public enum MeasurementState
{
    /// <summary>没有任何参与者处于活动状态。</summary>
    Stopped,
    /// <summary>至少一个参与者在跑，且没有 Start/Stop 正在执行。</summary>
    Running,
    /// <summary>全局 Start 执行中。</summary>
    Starting,
    /// <summary>全局 Stop 执行中。</summary>
    Stopping,
    /// <summary>最近一次 Start 或 Stop 有失败项，且用户尚未清除。</summary>
    Faulted,
}
```

创建 `src/PeakCan.Host.App/Services/Measurement/IMeasurementParticipant.cs`：

```csharp
namespace PeakCan.Host.App.Services.Measurement;

/// <summary>停止结果的三态（总 spec §6.3）。</summary>
public enum StopStatus
{
    /// <summary>完全停止。</summary>
    Stopped,
    /// <summary>主功能已停，但仍有残余（如 CAN 硬件仍连接）。</summary>
    PartiallyStopped,
    /// <summary>停止失败。</summary>
    Failed,
}

/// <summary>单个参与者的停止结果。</summary>
/// <param name="ParticipantId">稳定标识，不是显示名——两个「周期发送」不能混淆。</param>
/// <param name="DisplayName">给用户看的名字。</param>
/// <param name="Status">三态。</param>
/// <param name="Detail">残余说明或失败原因；无则 null。</param>
public sealed record StopOutcome(string ParticipantId, string DisplayName, StopStatus Status, string? Detail);

/// <summary>单个参与者的启动结果。</summary>
public sealed record StartOutcome(string ParticipantId, string DisplayName, bool Succeeded, string? Detail);

/// <summary>
/// 一个可被全局 Start/Stop 管辖的领域（总 spec §4.4）。
/// <para>
/// 协调器**不接管任何领域内部**——它只调用这里声明的公开控制面。领域自己保证
/// 停止顺序的内部正确性（例如 XCP 的 <c>BeforeStopAsync</c> 先停记录再停采集）。
/// </para>
/// </summary>
public interface IMeasurementParticipant
{
    /// <summary>稳定标识（如 <c>acquisition.can</c>）。不得用显示名代替。</summary>
    string ParticipantId { get; }

    /// <summary>显示名。</summary>
    string DisplayName { get; }

    /// <summary>
    /// 停止层号，小的先停（总 spec §6.3 的 DAG）：
    /// 1 = 写类（周期发送 / 台架 / HIL / 脚本 / 刷写 / TesterPresent），
    /// 2 = 回放，3 = XCP 采集，4 = CAN 采集门，5 = 记录。
    /// </summary>
    int StopOrder { get; }

    /// <summary>该领域当前是否还有可停止的活动。必须读服务真值，不得读轮询缓存。</summary>
    bool IsActive { get; }

    /// <summary>
    /// 停止后是否有残余。为 true 时汇总必须报 <see cref="StopStatus.PartiallyStopped"/>。
    /// <para>
    /// 与 <see cref="IsActive"/> 是两个维度：CAN 采集门关闭后 <see cref="IsActive"/> 为 false
    /// （不再向测量 sink 分发），但本属性为 true（硬件仍连接、ISO-TP 仍接收）。
    /// 分开之后，Stop 按钮不会因为硬件常连而永久可用，汇总也不会把残余报成「已停止」。
    /// </para>
    /// </summary>
    bool HasResidualAfterStop { get; }

    /// <summary>停止前的确认文案；null = 无需额外确认。</summary>
    string? StopConfirmation { get; }

    /// <summary>执行停止。返回真实结果，不得吞异常后报成功。</summary>
    Task<StopOutcome> StopAsync(CancellationToken ct);

    /// <summary>全局 Start 时的动作。不参与 Start 的领域返回 null（不产生 StartOutcome）。</summary>
    Task<StartOutcome?> StartAsync(CancellationToken ct);

    /// <summary>活动状态变化。协调器据此刷新按钮可用性与任务计数。</summary>
    event EventHandler? ActiveChanged;
}
```

创建 `src/PeakCan.Host.App/Services/Measurement/MeasurementParticipant.cs`：

```csharp
using System.ComponentModel;

namespace PeakCan.Host.App.Services.Measurement;

/// <summary>
/// 通用参与者：把「读状态 + 执行停止」包成 <see cref="IMeasurementParticipant"/>。
/// <para>
/// 十三个领域里有九个的形状是一样的（读一个 bool 属性、调一个已有的 Stop 方法），
/// 为它们各写一个类只是复制粘贴。<b>CAN 采集、记录、XCP、刷写</b> 有特殊语义，
/// 另用专门的构造参数表达，不另立类。
/// </para>
/// </summary>
internal sealed class MeasurementParticipant : IMeasurementParticipant
{
    private readonly Func<bool> _isActive;
    private readonly Func<CancellationToken, Task> _stop;
    private readonly Func<CancellationToken, Task<StartOutcome?>>? _start;
    private readonly INotifyPropertyChanged? _stateSource;
    private readonly string[] _activePropertyNames;

    public MeasurementParticipant(
        string participantId,
        string displayName,
        int stopOrder,
        Func<bool> isActive,
        Func<CancellationToken, Task> stop,
        bool hasResidualAfterStop = false,
        string? stopConfirmation = null,
        Func<CancellationToken, Task<StartOutcome?>>? start = null,
        INotifyPropertyChanged? stateSource = null,
        params string[] activePropertyNames)
    {
        ParticipantId = participantId ?? throw new ArgumentNullException(nameof(participantId));
        DisplayName = displayName ?? throw new ArgumentNullException(nameof(displayName));
        StopOrder = stopOrder;
        _isActive = isActive ?? throw new ArgumentNullException(nameof(isActive));
        _stop = stop ?? throw new ArgumentNullException(nameof(stop));
        HasResidualAfterStop = hasResidualAfterStop;
        StopConfirmation = stopConfirmation;
        _start = start;
        _stateSource = stateSource;
        _activePropertyNames = activePropertyNames;

        if (_stateSource is not null)
        {
            _stateSource.PropertyChanged += OnStateSourcePropertyChanged;
        }
    }

    public string ParticipantId { get; }
    public string DisplayName { get; }
    public int StopOrder { get; }
    public bool HasResidualAfterStop { get; }
    public string? StopConfirmation { get; }
    public bool IsActive => _isActive();

    public event EventHandler? ActiveChanged;

    public async Task<StopOutcome> StopAsync(CancellationToken ct)
    {
        try
        {
            await _stop(ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // 取消不是「停止成功」也不是「停止失败」——它是用户中断。
            // 报 Failed 并带原因，让汇总能如实显示，不混进「已停止」。
            return new StopOutcome(ParticipantId, DisplayName, StopStatus.Failed, "停止被取消");
        }
        catch (Exception ex)
        {
            // 不得吞异常后报成功（总 spec §6.3）。原因带给用户。
            return new StopOutcome(ParticipantId, DisplayName, StopStatus.Failed, ex.Message);
        }

        return new StopOutcome(
            ParticipantId,
            DisplayName,
            HasResidualAfterStop ? StopStatus.PartiallyStopped : StopStatus.Stopped,
            HasResidualAfterStop ? "硬件仍连接，仍在接收" : null);
    }

    public Task<StartOutcome?> StartAsync(CancellationToken ct)
        => _start is null ? Task.FromResult<StartOutcome?>(null) : _start(ct);

    private void OnStateSourcePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 只关心会改变 IsActive 的属性。不过滤会让 Trace 那种高频 PropertyChanged
        // 的 VM 把 CanExecute 刷新打成热点。
        if (_activePropertyNames.Length == 0) return;
        for (var i = 0; i < _activePropertyNames.Length; i++)
        {
            if (string.Equals(_activePropertyNames[i], e.PropertyName, StringComparison.Ordinal))
            {
                ActiveChanged?.Invoke(this, EventArgs.Empty);
                return;
            }
        }
    }
}
```

创建 `src/PeakCan.Host.App/Services/Measurement/GlobalMeasurementCoordinator.cs`：

```csharp
using System.Windows;

namespace PeakCan.Host.App.Services.Measurement;

/// <summary>
/// 全局测量协调器（总 spec §4.4）。聚合各领域状态、执行两阶段 Start/Stop。
/// <para>
/// <b>不接管任何领域内部</b>：它只调用 <see cref="IMeasurementParticipant"/> 暴露的
/// 公开控制面。两阶段 Stop 的流程（计划 → 确认 → 执行 → 汇总）在 Task 7 落地；
/// 本任务只建立状态推导与参与者事件订阅。
/// </para>
/// </summary>
public sealed class GlobalMeasurementCoordinator
{
    private readonly IReadOnlyList<IMeasurementParticipant> _participants;
    private readonly Func<Window?>? _ownerProvider;
    private MeasurementState _state = MeasurementState.Stopped;

    /// <param name="participants">参与者集合（DI 注入）。</param>
    /// <param name="prompt">确认框抽象；null = 不弹框（测试与无 UI 场景）。</param>
    /// <param name="ownerProvider">确认框的 owner 窗口提供者。</param>
    public GlobalMeasurementCoordinator(
        IEnumerable<IMeasurementParticipant> participants,
        PeakCan.Host.App.Services.Trace.IMessageBoxPrompt? prompt,
        Func<Window?>? ownerProvider)
    {
        ArgumentNullException.ThrowIfNull(participants);
        _participants = participants
            .OrderBy(p => p.StopOrder)
            .ThenBy(p => p.ParticipantId, StringComparer.Ordinal)
            .ToArray();
        Prompt = prompt;
        _ownerProvider = ownerProvider;

        foreach (var p in _participants)
        {
            p.ActiveChanged += OnParticipantActiveChanged;
        }

        RecomputeState();
    }

    /// <summary>确认框抽象（两阶段 Stop 用）。测试注入 fake。</summary>
    internal PeakCan.Host.App.Services.Trace.IMessageBoxPrompt? Prompt { get; }

    /// <summary>确认框 owner（无 UI 场景为 null）。</summary>
    internal Window? Owner => _ownerProvider?.Invoke();

    /// <summary>宏观状态。</summary>
    public MeasurementState State => _state;

    /// <summary>状态变化（按钮 CanExecute 与顶部文案据此刷新）。</summary>
    public event EventHandler? StateChanged;

    /// <summary>当前在跑的参与者显示名，按停止顺序排列。</summary>
    public IReadOnlyList<string> ActiveParticipantNames =>
        _participants.Where(p => p.IsActive).Select(p => p.DisplayName).ToArray();

    /// <summary>全部参与者（测试与 UI 只读访问）。</summary>
    public IReadOnlyList<IMeasurementParticipant> Participants => _participants;

    /// <summary>是否有任一参与者活动（Stop 按钮可用性）。</summary>
    public bool HasActiveParticipant => _participants.Any(p => p.IsActive);

    internal void SetState(MeasurementState next)
    {
        if (_state == next) return;
        _state = next;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnParticipantActiveChanged(object? sender, EventArgs e)
    {
        // Start/Stop 执行期间不覆盖 Starting/Stopping：那是协调器自己的状态，
        // 参与者的翻转只是它的副作用。
        if (_state is MeasurementState.Starting or MeasurementState.Stopping) return;
        RecomputeState();
    }

    private void RecomputeState()
        => SetState(_participants.Any(p => p.IsActive) ? MeasurementState.Running : MeasurementState.Stopped);
}
```

> `StopAsync` / `StartAsync` 在 Task 7 / Task 8 加，本任务不写，否则测试会因为没有调用方而无法反向验证。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests --filter FullyQualifiedName~GlobalMeasurementCoordinatorTests`
Expected: 5/5 pass。

- [ ] **Step 5: 反向验证**

把 `OnParticipantActiveChanged` 里 `RecomputeState();` 删掉，重跑。
Expected: `State_Becomes_Running_When_Any_Participant_Becomes_Active` 变红。还原。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Services/Measurement/ tests/PeakCan.Host.App.Tests/Services/Measurement/
git commit -m "feat(app): add the measurement participant contract and coordinator state machine"
```

---

## Task 5: CAN 采集与记录两个参与者（含记录武装）

**Files:**
- Modify: `src/PeakCan.Host.App/Services/RecordService.cs:99`
- Modify: `src/PeakCan.Host.App/Services/RecordService/Lifecycle.partial.cs:18-52`
- Modify: `src/PeakCan.Host.App/ViewModels/RecordViewModel.cs:36-50`
- Create: `src/PeakCan.Host.App/Services/Measurement/CanAcquisitionParticipant.cs`
- Create: `src/PeakCan.Host.App/Services/Measurement/RecordParticipant.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Measurement/CanAcquisitionParticipantTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Measurement/RecordParticipantTests.cs`

**Interfaces:**
- Consumes: `ChannelRouter.CloseAcquisition/OpenAcquisition/AcquisitionGateChanged`（Task 1）、`IMeasurementParticipant`（Task 4）
- Produces:
  - `RecordService.RecordingStateChanged : event Action?`
  - `RecordViewModel.IsArmed : bool`（`[ObservableProperty]`）
  - `internal sealed class CanAcquisitionParticipant : IMeasurementParticipant`
  - `internal sealed class RecordParticipant : IMeasurementParticipant`

- [ ] **Step 1: 写失败测试**

创建 `tests/PeakCan.Host.App.Tests/Services/Measurement/CanAcquisitionParticipantTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.Infrastructure.Channel;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Measurement;

public class CanAcquisitionParticipantTests
{
    [Fact]
    public void Stop_Closes_The_Gate_And_Reports_Residual()
    {
        var router = new ChannelRouter();
        var p = new CanAcquisitionParticipant(router);

        var outcome = p.StopAsync(CancellationToken.None).GetAwaiter().GetResult();

        router.IsAcquisitionOpen.Should().BeFalse("停止采集的本体就是关门");
        outcome.Status.Should().Be(StopStatus.PartiallyStopped,
            "硬件仍连接，不得报「已停止」");
        outcome.Detail.Should().NotBeNullOrEmpty("残余必须说清楚");
    }

    [Fact]
    public void IsActive_Tracks_The_Gate()
    {
        var router = new ChannelRouter();
        var p = new CanAcquisitionParticipant(router);
        p.IsActive.Should().BeTrue("门默认开着");

        router.CloseAcquisition();
        p.IsActive.Should().BeFalse("门关后 Stop 无事可做，按钮不该还亮着");

        router.OpenAcquisition();
        p.IsActive.Should().BeTrue();
    }

    [Fact]
    public void ActiveChanged_Fires_When_The_Gate_Toggles()
    {
        var router = new ChannelRouter();
        var p = new CanAcquisitionParticipant(router);
        var raised = 0;
        p.ActiveChanged += (_, _) => raised++;

        router.CloseAcquisition();
        router.OpenAcquisition();

        raised.Should().Be(2, "参与者必须把门的翻转转发成 ActiveChanged，协调器才不用轮询");
    }

    [Fact]
    public void Start_Opens_The_Gate()
    {
        var router = new ChannelRouter();
        router.CloseAcquisition();
        var p = new CanAcquisitionParticipant(router);

        var outcome = p.StartAsync(CancellationToken.None).GetAwaiter().GetResult();

        router.IsAcquisitionOpen.Should().BeTrue("全局 Start 必须打开采集门（恢复触发点之一）");
        outcome!.Succeeded.Should().BeTrue();
    }
}
```

创建 `tests/PeakCan.Host.App.Tests/Services/Measurement/RecordParticipantTests.cs`：

```csharp
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.ViewModels;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Measurement;

public sealed class RecordParticipantTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "record-participant-" + Guid.NewGuid().ToString("N"));

    public RecordParticipantTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var vm in _vms) vm.Dispose();
        // 临时目录清理失败不影响断言：这里吞掉是「已决定不关心」，不是掩盖缺陷。
        // 明确列出两类预期异常，其余照常上抛——避免把真实问题也一起吞了。
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // RecordViewModel 构造时起了一个 DispatcherTimer；不 Dispose 会留下后台定时器
    // 跨用例泄漏。这里把每个造出来的 vm 记下来，Dispose 时统一释放。
    private readonly List<RecordViewModel> _vms = new();

    private (RecordService, RecordViewModel) NewPair()
    {
        var service = new RecordService(NullLogger<RecordService>.Instance);
        var vm = new RecordViewModel(service, NullLogger<RecordViewModel>.Instance);
        vm.OutputPath = Path.Combine(_dir, "cap.asc");
        _vms.Add(vm);
        return (service, vm);
    }

    [Fact]
    public void Start_Does_Nothing_When_Not_Armed()
    {
        var (service, vm) = NewPair();
        var p = new RecordParticipant(service, vm);

        var outcome = p.StartAsync(CancellationToken.None).GetAwaiter().GetResult();

        outcome.Should().BeNull("未武装的记录不参与全局 Start（总 spec §6.2）");
        service.IsRecording.Should().BeFalse();
    }

    [Fact]
    public void Start_Records_When_Armed()
    {
        var (service, vm) = NewPair();
        vm.IsArmed = true;
        var p = new RecordParticipant(service, vm);

        var outcome = p.StartAsync(CancellationToken.None).GetAwaiter().GetResult();

        outcome!.Succeeded.Should().BeTrue();
        service.IsRecording.Should().BeTrue();
        service.StopRecording();
    }

    [Fact]
    public void Start_Is_NoOp_When_Already_Recording()
    {
        var (service, vm) = NewPair();
        vm.IsArmed = true;
        service.StartRecording(vm.OutputPath, RecordService.RecordFormat.Asc);
        var p = new RecordParticipant(service, vm);

        p.StartAsync(CancellationToken.None).GetAwaiter().GetResult();

        // StartRecording 首行是 if (_isRecording) StopRecordingInner()，随后 append:false 重开——
        // 不短路就是静默截断正在录的文件。
        service.IsRecording.Should().BeTrue();
        service.FrameCount.Should().Be(0);
        service.StopRecording();
    }

    [Fact]
    public void Start_Reports_Invalid_Path_Without_Claiming_Not_Armed()
    {
        var (service, vm) = NewPair();
        vm.IsArmed = true;
        vm.OutputPath = "";
        var p = new RecordParticipant(service, vm);

        var outcome = p.StartAsync(CancellationToken.None).GetAwaiter().GetResult();

        outcome!.Succeeded.Should().BeFalse();
        outcome.Detail.Should().Contain("路径", "必须说「已武装但路径无效」，不能说成「未武装」，否则用户以为勾选丢了");
        service.IsRecording.Should().BeFalse();
    }

    [Fact]
    public void Stop_Stops_Recording()
    {
        var (service, vm) = NewPair();
        service.StartRecording(vm.OutputPath, RecordService.RecordFormat.Asc);
        var p = new RecordParticipant(service, vm);

        var outcome = p.StopAsync(CancellationToken.None).GetAwaiter().GetResult();

        service.IsRecording.Should().BeFalse();
        outcome.Status.Should().Be(StopStatus.Stopped);
    }

    [Fact]
    public void RecordingStateChanged_Fires_On_Start_And_Stop()
    {
        var (service, vm) = NewPair();
        var raised = 0;
        service.RecordingStateChanged += () => raised++;

        service.StartRecording(vm.OutputPath, RecordService.RecordFormat.Asc);
        service.StopRecording();

        raised.Should().Be(2, "参与者靠这个事件刷 ActiveChanged，不靠 200ms 轮询");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests --filter "FullyQualifiedName~CanAcquisitionParticipantTests|FullyQualifiedName~RecordParticipantTests"`
Expected: 编译失败——`CanAcquisitionParticipant` / `RecordParticipant` / `RecordingStateChanged` / `IsArmed` 不存在。

- [ ] **Step 3: 写最小实现**

**3a. `RecordService` 加事件**

在 `src/PeakCan.Host.App/Services/RecordService.cs` 的 `IsRecording` 属性旁加：

```csharp
    /// <summary>
    /// 录制开关翻转（含「已录制中再次 StartRecording 导致的重开」）。
    /// 全局测量的记录参与者据此刷新 <c>ActiveChanged</c>，不靠 200 ms 轮询——
    /// 轮询意味着用户按下 Stop 后按钮最多还亮 200 ms，且期间再按一次会重复执行。
    /// </summary>
    public event Action? RecordingStateChanged;
```

在 `Lifecycle.partial.cs` 的 `StartRecording` 成功分支（`LogRecordingStarted(...)` 之后）加 `RecordingStateChanged?.Invoke();`。

在 `StopRecordingInner` 里，**紧跟在 `_isRecording = false;` 之后**加 `RecordingStateChanged?.Invoke();`。

> **为什么不在 `finally` 里触发**：该方法开头就有 `if (!_isRecording) return;`（幂等短路），所以进到 `_isRecording = false;` 这一行时一定是从「录制中」翻出去的，这正是状态翻转的精确时刻。后面还有一条**代次守卫**早退路径（`if (Volatile.Read(ref _recordingGeneration) != gen) { ClearStopPending(); return; }`）——它表示等待期间已有新录制开启，本次停止不该报「已停止」。放在 `finally` 会在那条路径上误报；放在赋值之后则天然正确。

**3b. `RecordViewModel` 加 `IsArmed`**

在 `_isRecording` 属性旁加：

```csharp
    /// <summary>
    /// 记录武装：下次全局 Start 时自动开录（总 spec §6.2）。
    /// <para>
    /// <b>会话级，不持久化</b>——§6.2 明令「武装状态不跨应用重启恢复」。
    /// 不得写进 layout.json 或任何设置文件。
    /// </para>
    /// </summary>
    [ObservableProperty]
    private bool _isArmed;
```

**3c. 创建 `CanAcquisitionParticipant`**

```csharp
using PeakCan.Host.Infrastructure.Channel;

namespace PeakCan.Host.App.Services.Measurement;

/// <summary>
/// CAN 采集参与者：停止 = 关闭 <see cref="ChannelRouter"/> 的应用层采集门。
/// <para>
/// <b>这不是显示暂停。</b>门关后测量类 sink（Trace / 统计 / 解码 / J1939 / 台架）
/// 不再收到帧，有 <c>DroppedWhileClosed</c> 服务层读数可证明。诊断类继续收帧，
/// 所以 Stop 不会打断正在进行的刷写。
/// </para>
/// <para>
/// <b>残余是诚实的</b>：硬件读循环仍在跑，帧仍在到达（只是不分发）。
/// 所以 <see cref="HasResidualAfterStop"/> 恒为 true，汇总报「部分停止」。
/// 若将来要求「Stop 后硬件真的不接收」，需重做采集层，作为独立批次立项。
/// </para>
/// </summary>
internal sealed class CanAcquisitionParticipant : IMeasurementParticipant
{
    private readonly ChannelRouter _router;

    public CanAcquisitionParticipant(ChannelRouter router)
    {
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _router.AcquisitionGateChanged += OnGateChanged;
    }

    public string ParticipantId => "acquisition.can";
    public string DisplayName => "CAN 采集";
    public int StopOrder => 4;
    public bool IsActive => _router.IsAcquisitionOpen;
    public bool HasResidualAfterStop => true;
    public string? StopConfirmation => null;

    public event EventHandler? ActiveChanged;

    public Task<StopOutcome> StopAsync(CancellationToken ct)
    {
        _router.CloseAcquisition();
        return Task.FromResult(new StopOutcome(
            ParticipantId, DisplayName, StopStatus.PartiallyStopped,
            "应用采集已停止，硬件仍连接并接收"));
    }

    public Task<StartOutcome?> StartAsync(CancellationToken ct)
    {
        _router.OpenAcquisition();
        return Task.FromResult<StartOutcome?>(
            new StartOutcome(ParticipantId, DisplayName, true, null));
    }

    private void OnGateChanged() => ActiveChanged?.Invoke(this, EventArgs.Empty);
}
```

**3d. 创建 `RecordParticipant`**

```csharp
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Services.Measurement;

/// <summary>
/// 记录参与者：停止 = <see cref="RecordService.StopRecording"/>；启动 = 仅在已武装时开录。
/// <para>
/// <b>Start 必须先判 IsActive 短路。</b><c>RecordService.StartRecording</c> 首行是
/// <c>if (_isRecording) StopRecordingInner()</c>，随后以 <c>append: false</c> 重开同一文件——
/// 记录中再按全局 Start 会静默截断当前文件。这不是理论风险，是 Read 到的第一行代码。
/// </para>
/// </summary>
internal sealed class RecordParticipant : IMeasurementParticipant
{
    private readonly RecordService _record;
    private readonly RecordViewModel _vm;

    public RecordParticipant(RecordService record, RecordViewModel vm)
    {
        _record = record ?? throw new ArgumentNullException(nameof(record));
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        _record.RecordingStateChanged += OnRecordingStateChanged;
    }

    public string ParticipantId => "record";
    public string DisplayName => "记录";
    public int StopOrder => 5;
    public bool IsActive => _record.IsRecording;
    public bool HasResidualAfterStop => false;
    public string? StopConfirmation => null;

    public event EventHandler? ActiveChanged;

    public Task<StopOutcome> StopAsync(CancellationToken ct)
    {
        _record.StopRecording();
        return Task.FromResult(new StopOutcome(ParticipantId, DisplayName, StopStatus.Stopped, null));
    }

    public Task<StartOutcome?> StartAsync(CancellationToken ct)
    {
        // 已在录：no-op。不短路就是静默截断文件。
        if (_record.IsRecording) return Task.FromResult<StartOutcome?>(null);

        if (!_vm.IsArmed) return Task.FromResult<StartOutcome?>(null);

        if (string.IsNullOrWhiteSpace(_vm.OutputPath))
        {
            // 必须区分「已武装但路径无效」与「未武装」——后者会让用户以为勾选丢了。
            return Task.FromResult<StartOutcome?>(
                new StartOutcome(ParticipantId, DisplayName, false, "记录已武装但输出路径无效，未开始录制"));
        }

        _record.StartRecording(_vm.OutputPath, _vm.Format);
        return Task.FromResult<StartOutcome?>(
            new StartOutcome(ParticipantId, DisplayName, true, null));
    }

    private void OnRecordingStateChanged() => ActiveChanged?.Invoke(this, EventArgs.Empty);
}
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests --filter "FullyQualifiedName~CanAcquisitionParticipantTests|FullyQualifiedName~RecordParticipantTests"`
Expected: 10/10 pass。

再跑记录相关的既有测试确认零回归：
Run: `dotnet test tests/PeakCan.Host.App.Tests --filter "FullyQualifiedName~RecordServiceTests|FullyQualifiedName~RecordViewModelTests"`
Expected: 全绿。

- [ ] **Step 5: 反向验证**

把 `RecordParticipant.StartAsync` 里的 `if (_record.IsRecording) return ...;` 删掉，重跑 Step 4 第一条。
Expected: `Start_Is_NoOp_When_Already_Recording` 变红（FrameCount 归零，文件被重开）。还原。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Services/RecordService.cs src/PeakCan.Host.App/Services/RecordService/Lifecycle.partial.cs src/PeakCan.Host.App/ViewModels/RecordViewModel.cs src/PeakCan.Host.App/Services/Measurement/ tests/PeakCan.Host.App.Tests/Services/Measurement/
git commit -m "feat(app): add CAN acquisition and record participants, plus record arming"
```

---

## Task 6: 其余十一个参与者

**Files:**
- Create: `src/PeakCan.Host.App/Services/Measurement/MeasurementParticipantFactory.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/SessionPanelViewModel.cs:318`
- Test: `tests/PeakCan.Host.App.Tests/Services/Measurement/MeasurementParticipantFactoryTests.cs`

**Interfaces:**
- Consumes: `MeasurementParticipant`（Task 4）
- Produces: `internal static class MeasurementParticipantFactory { public static IReadOnlyList<IMeasurementParticipant> Build(MeasurementParticipantDependencies deps); }`

- [ ] **Step 1: 写失败测试**

创建 `tests/PeakCan.Host.App.Tests/Services/Measurement/MeasurementParticipantFactoryTests.cs`。先读 `AppHostBuilderTests.cs` 里如何构造完整宿主，本任务只断言**参与者清单的形状**，不起 WPF：

```csharp
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PeakCan.Host.App.Composition;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Tests.Collections;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Measurement;

/// <summary>
/// 参与者清单守卫。
/// <para>
/// 清单漏一项 = 那个领域在全局 Stop 时被漏掉，用户以为停了其实还在跑。
/// 没有异常、没有日志。所以清单本身要有一条测试钉住。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public class MeasurementParticipantFactoryTests
{
    [Fact]
    public void Participant_List_Covers_Every_Domain_The_Spec_Names()
    {
        using var host = new AppHostBuilder().Build();
        var coordinator = host.Services.GetRequiredService<GlobalMeasurementCoordinator>();

        var ids = coordinator.Participants.Select(p => p.ParticipantId).ToArray();

        ids.Should().BeEquivalentTo(
        [
            "acquisition.can",
            "record",
            "xcp.acquisition",
            "replay",
            "bench.cyclic",
            "send.cyclic",
            "send.cyclic.dbc",
            "send.cyclic.j1939",
            "send.multiframe",
            "script",
            "hil.run",
            "hil.trial",
            "uds.testerpresent",
            "uds.flash",
        ], "总 spec §6.3 列出的每一个可停领域都必须有参与者（子 spec §11.4 清单）");
    }

    [Fact]
    public void Stop_Order_Follows_The_Spec_Dag()
    {
        using var host = new AppHostBuilder().Build();
        var coordinator = host.Services.GetRequiredService<GlobalMeasurementCoordinator>();

        int OrderOf(string id) => coordinator.Participants.Single(p => p.ParticipantId == id).StopOrder;

        // 总 spec §6.3：先停写类 → 回放 → XCP 采集 → CAN 采集门 → 记录。
        OrderOf("send.cyclic").Should().BeLessThan(OrderOf("replay"));
        OrderOf("hil.run").Should().BeLessThan(OrderOf("replay"));
        OrderOf("uds.flash").Should().BeLessThan(OrderOf("replay"));
        OrderOf("replay").Should().BeLessThan(OrderOf("xcp.acquisition"));
        OrderOf("xcp.acquisition").Should().BeLessThan(OrderOf("acquisition.can"));
        OrderOf("acquisition.can").Should().BeLessThan(OrderOf("record"),
            "记录最后停，避免文件尾部异常");
    }

    [Fact]
    public void Flash_Participant_Requires_Confirmation()
    {
        using var host = new AppHostBuilder().Build();
        var coordinator = host.Services.GetRequiredService<GlobalMeasurementCoordinator>();

        var flash = coordinator.Participants.Single(p => p.ParticipantId == "uds.flash");

        flash.StopConfirmation.Should().NotBeNullOrEmpty(
            "刷写不得被粗暴中断，必须先提示（总 spec §6.3）");
        flash.HasResidualAfterStop.Should().BeFalse();
    }
}
```

> `AppHostBuilder().Build()` 需要 `using Microsoft.Extensions.DependencyInjection;`。若构建完整宿主在本测试类里太慢或需要 STA，就改为读 `AppServicesFlow` 的注册清单：把参与者构造抽成 `MeasurementParticipantFactory.Build(deps)`，测试直接构造 `deps` 的替身并调 `Build`。**优先走后者**（快、不依赖 WPF），上面三条用例改成调工厂。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests --filter FullyQualifiedName~MeasurementParticipantFactoryTests`
Expected: 编译失败——工厂/DI 注册不存在。

- [ ] **Step 3: 写最小实现**

**3a.** `SessionPanelViewModel.StopTesterPresentLoop` 的可见性从 `private` 改为 `internal`（只改可见性，不动方法体）。

**3b.** 创建 `src/PeakCan.Host.App/Services/Measurement/MeasurementParticipantFactory.cs`：

```csharp
using PeakCan.Host.App.Services.Scripting;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Bench;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.App.ViewModels.Xcp;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Infrastructure.Channel;

namespace PeakCan.Host.App.Services.Measurement;

/// <summary>构造参与者所需的依赖（全部是既有 DI 单例）。</summary>
internal sealed record MeasurementParticipantDependencies(
    ChannelRouter Router,
    RecordService Record,
    RecordViewModel RecordVm,
    XcpAcquisitionPanelViewModel XcpAcquisition,
    IReplayService Replay,
    ReplayViewModel ReplayVm,
    BenchPanelViewModel Bench,
    CyclicSendService CyclicSend,
    SendViewModel SendVm,
    CyclicDbcSendService CyclicDbcSend,
    DbcSendViewModel DbcSendVm,
    J1939.J1939CyclicSendService CyclicJ1939Send,
    MultiFrameSendViewModel MultiFrame,
    ScriptEngine ScriptEngine,
    ScriptViewModel ScriptVm,
    HilViewModel Hil,
    SessionPanelViewModel Session,
    FlashPanelViewModel Flash);

/// <summary>
/// 参与者清单的唯一来源。
/// <para>
/// 清单集中在一处，是为了让「漏掉一个领域」这件事有一个可以被测试钉住的地方——
/// 散在 DI 注册代码里的话，少写一行不会有任何信号。
/// </para>
/// </summary>
internal static class MeasurementParticipantFactory
{
    public static IReadOnlyList<IMeasurementParticipant> Build(MeasurementParticipantDependencies d)
    {
        ArgumentNullException.ThrowIfNull(d);

        return
        [
            // ---- 层 1：写类。先停写，避免停采集后还有写请求在总线上。----
            new MeasurementParticipant(
                "send.cyclic", "裸帧周期发送", stopOrder: 1,
                isActive: () => d.SendVm.IsCyclicRunning,
                stop: _ => { d.CyclicSend.Stop(); return Task.CompletedTask; },
                stateSource: d.SendVm, activePropertyNames: [nameof(SendViewModel.IsCyclicRunning)]),

            new MeasurementParticipant(
                "send.cyclic.dbc", "DBC 周期发送", stopOrder: 1,
                isActive: () => d.DbcSendVm.IsDbcCyclicRunning,
                stop: _ => { d.CyclicDbcSend.Stop(); return Task.CompletedTask; },
                stateSource: d.DbcSendVm, activePropertyNames: [nameof(DbcSendViewModel.IsDbcCyclicRunning)]),

            new MeasurementParticipant(
                "send.cyclic.j1939", "J1939 周期发送", stopOrder: 1,
                isActive: () => d.CyclicJ1939Send.IsRunning,
                stop: _ => { d.CyclicJ1939Send.Stop(); return Task.CompletedTask; }),

            // MultiFrame 的 Stop 是 private 的 [RelayCommand]，只能经命令触发。
            // 命令属性由源生成器产出为 public，Execute 走它的 CanExecute 之外的直调。
            new MeasurementParticipant(
                "send.multiframe", "多帧发送", stopOrder: 1,
                isActive: () => d.MultiFrame.IsRunning,
                stop: _ => { d.MultiFrame.StopCommand.Execute(null); return Task.CompletedTask; },
                stateSource: d.MultiFrame, activePropertyNames: [nameof(MultiFrameSendViewModel.IsRunning)]),

            new MeasurementParticipant(
                "bench.cyclic", "台架周期发送", stopOrder: 1,
                isActive: () => d.Bench.IsRunning,
                stop: _ => { d.Bench.StopAllGroups(); return Task.CompletedTask; },
                stateSource: d.Bench, activePropertyNames: [nameof(BenchPanelViewModel.IsRunning)]),

            new MeasurementParticipant(
                "script", "脚本", stopOrder: 1,
                isActive: () => d.ScriptEngine.IsRunning,
                stop: _ => { d.ScriptEngine.Stop(); return Task.CompletedTask; },
                stateSource: d.ScriptVm, activePropertyNames: [nameof(ScriptViewModel.IsRunning)]),

            new MeasurementParticipant(
                "hil.run", "HIL 运行", stopOrder: 1,
                isActive: () => d.Hil.IsRunning,
                stop: _ => { d.Hil.StopCommand.Execute(null); return Task.CompletedTask; },
                stateSource: d.Hil, activePropertyNames: [nameof(HilViewModel.IsRunning)]),

            // HIL 试运行：StopCommand 只 cancel _runCts（正式运行），对试运行无效——
            // 试运行用的是 AsyncRelayCommand 自己的 CancellationToken。
            // 必须走 TrialRunEnvironmentCommand.Cancel()，否则按 Stop 后试运行继续跑，
            // 而汇总报「已停止」。
            new MeasurementParticipant(
                "hil.trial", "HIL 试运行", stopOrder: 1,
                isActive: () => d.Hil.IsTrialing,
                stop: _ => { d.Hil.TrialRunEnvironmentCommand.Cancel(); return Task.CompletedTask; },
                stateSource: d.Hil, activePropertyNames: [nameof(HilViewModel.IsTrialing)]),

            new MeasurementParticipant(
                "uds.testerpresent", "TesterPresent 保活", stopOrder: 1,
                isActive: () => d.Session.TesterPresentActive,
                stop: _ => { d.Session.StopTesterPresentLoop(); return Task.CompletedTask; },
                stateSource: d.Session, activePropertyNames: [nameof(SessionPanelViewModel.TesterPresentActive)]),

            // 刷写：总 spec §6.3「提示用户并调用现有安全停止流程」。
            // 不是 CanStop=false——那与原文相反。
            // StopCommand 由 [RelayCommand] 生成，属性为 public（方法体 private 不影响命令可达）。
            new MeasurementParticipant(
                "uds.flash", "刷写", stopOrder: 1,
                isActive: () => d.Flash.IsFlashing,
                stop: _ => { d.Flash.StopCommand.Execute(null); return Task.CompletedTask; },
                stopConfirmation: "刷写进行中，将调用现有安全停止流程",
                stateSource: d.Flash, activePropertyNames: [nameof(FlashPanelViewModel.IsFlashing)]),

            // ---- 层 2：回放（也写总线）。用 Pause 保留游标，不归零（§6.3 原文）。----
            new MeasurementParticipant(
                "replay", "回放", stopOrder: 2,
                isActive: () => d.Replay.State == ReplayState.Playing,
                stop: _ => { d.Replay.Pause(); return Task.CompletedTask; },
                stateSource: d.ReplayVm, activePropertyNames: [nameof(ReplayViewModel.IsPlaying)]),

            // ---- 层 3：XCP 采集。它内部已实现「先停记录再停采集」，协调器不得代劳。----
            new MeasurementParticipant(
                "xcp.acquisition", "XCP 采集", stopOrder: 3,
                isActive: () => d.XcpAcquisition.IsAcquiring,
                stop: _ => d.XcpAcquisition.StopAsync(),
                start: async _ =>
                {
                    // §6.2 原文：「XCP 采集启动包含既有 CONNECT/DAQ 配置等协议下发，
                    // 属于本条款明确允许的测量准备」。所以参与全局 Start。
                    var ok = await d.XcpAcquisition.StartAsync().ConfigureAwait(true);
                    return new StartOutcome("xcp.acquisition", "XCP 采集", ok,
                        ok ? null : "XCP 采集启动被拒绝，详见 XCP 面板状态");
                },
                stateSource: d.XcpAcquisition, activePropertyNames: [nameof(XcpAcquisitionPanelViewModel.IsAcquiring)]),

            // ---- 层 4 / 5：CAN 采集门与记录，有专门类。----
            new CanAcquisitionParticipant(d.Router),
            new RecordParticipant(d.Record, d.RecordVm),
        ];
    }
}
```

> **必须逐项回源码核对**属性名与方法名是否与本计划一致（`IsCyclicRunning` / `IsDbcCyclicRunning` / `IsRunning` / `IsTrialing` / `IsAcquiring` / `IsFlashing` / `TesterPresentActive`）。本计划已按 2026-12-01 的源码核实，但如果你在执行时发现名字不同，**以源码为准并在台账记 Ruling**，不要改源码去迁就计划。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests --filter FullyQualifiedName~MeasurementParticipantFactoryTests`
Expected: 3/3 pass。

- [ ] **Step 5: 反向验证**

从清单里删掉 `"uds.flash"` 那一条，重跑。
Expected: `Participant_List_Covers_Every_Domain_The_Spec_Names` 变红。还原。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Services/Measurement/MeasurementParticipantFactory.cs src/PeakCan.Host.App/ViewModels/Uds/SessionPanelViewModel.cs tests/PeakCan.Host.App.Tests/Services/Measurement/MeasurementParticipantFactoryTests.cs
git commit -m "feat(app): cover all thirteen measurement domains with participants"
```

---

## Task 7: 两阶段 Stop

**Files:**
- Create: `src/PeakCan.Host.App/Services/Measurement/StopReport.cs`
- Modify: `src/PeakCan.Host.App/Services/Measurement/GlobalMeasurementCoordinator.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Measurement/GlobalMeasurementCoordinatorStopTests.cs`

**Interfaces:**
- Consumes: Task 4/5/6
- Produces:
  - `sealed record StopReport(IReadOnlyList<StopOutcome> Outcomes)`，含 `IsEmpty`、`Summary`
  - `GlobalMeasurementCoordinator.StopAsync(Window? owner, CancellationToken ct) : Task<StopReport>`

- [ ] **Step 1: 写失败测试**

创建 `tests/PeakCan.Host.App.Tests/Services/Measurement/GlobalMeasurementCoordinatorStopTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Services.Trace;
using System.Windows;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Measurement;

public class GlobalMeasurementCoordinatorStopTests
{
    /// <summary>可控的确认框：记录调用次数与内容，返回预设结果。</summary>
    private sealed class FakePrompt : IMessageBoxPrompt
    {
        public MessageBoxResult Result { get; set; } = MessageBoxResult.Yes;
        public int Calls;
        public string LastMessage = "";
        public Task<MessageBoxResult> ShowAsync(string title, string message, Window? owner)
        {
            Calls++; LastMessage = message;
            return Task.FromResult(Result);
        }
        public Task<MessageBoxResult> ShowInformationAsync(string title, string message, Window? owner)
            => Task.FromResult(MessageBoxResult.OK);
        // 接口第三个成员：同步确认，供 Window.Closing 这类不能 await 的路径用。
        public bool Confirm(string title, string message, Window? owner)
            => Result == MessageBoxResult.Yes;
    }

    private static GlobalMeasurementCoordinator NewCoordinator(
        IEnumerable<IMeasurementParticipant> participants, FakePrompt? prompt = null)
        => new(participants, prompt, null);

    [Fact]
    public async Task Second_Stop_With_Empty_Plan_Returns_Success_Without_Prompt()
    {
        var p = new FakeParticipant("a");
        var prompt = new FakePrompt();
        var c = NewCoordinator([p], prompt);

        await c.StopAsync(null, CancellationToken.None);   // 第一次：p 不 active，计划为空

        prompt.Calls.Should().Be(0, "空计划直接成功，不弹框（幂等，§11.6）");
        p.StopCalls.Should().Be(0);
    }

    [Fact]
    public async Task Cancelling_The_Confirmation_Leaves_Everything_Running()
    {
        var p = new FakeParticipant("a");
        p.SetActive(true);
        var prompt = new FakePrompt { Result = MessageBoxResult.No };
        var c = NewCoordinator([p], prompt);

        var report = await c.StopAsync(null, CancellationToken.None);

        prompt.Calls.Should().Be(1);
        p.StopCalls.Should().Be(0, "用户取消 → 不调任何 StopAsync，零副作用（§13.2#10）");
        p.IsActive.Should().BeTrue("状态不得改动");
        report.IsEmpty.Should().BeTrue();
    }

    [Fact]
    public async Task Stop_Executes_Participants_In_StopOrder()
    {
        var late = new FakeParticipant("late", stopOrder: 5);
        var early = new FakeParticipant("early", stopOrder: 1);
        late.SetActive(true); early.SetActive(true);

        // 用 ActiveChanged 观察执行顺序不够——直接看汇总里的顺序。
        var c = NewCoordinator([late, early], new FakePrompt());
        var report = await c.StopAsync(null, CancellationToken.None);

        report.Outcomes.Select(o => o.ParticipantId).Should().Equal(["early", "late"],
            "汇总必须按停止顺序，用户才知道先停的谁");
        early.StopCalls.Should().Be(1);
        late.StopCalls.Should().Be(1);
    }

    [Fact]
    public async Task Partial_And_Failed_Are_Reported_Separately_Never_Merged_Into_Stopped()
    {
        var ok = new FakeParticipant("ok");
        var partial = new FakeParticipant("partial", residual: true);
        var bad = new FakeParticipant("bad") { ThrowOnStop = true };
        ok.SetActive(true); partial.SetActive(true); bad.SetActive(true);
        var c = NewCoordinator([ok, partial, bad], new FakePrompt());

        var report = await c.StopAsync(null, CancellationToken.None);

        report.Outcomes.Single(o => o.ParticipantId == "ok").Status.Should().Be(StopStatus.Stopped);
        report.Outcomes.Single(o => o.ParticipantId == "partial").Status.Should().Be(StopStatus.PartiallyStopped);
        report.Outcomes.Single(o => o.ParticipantId == "bad").Status.Should().Be(StopStatus.Failed);

        report.Summary.Should().Contain("部分停止");
        report.Summary.Should().Contain("失败");
        report.Summary.Should().NotContain("全部已停止",
            "存在部分停止或失败时，不得说「全部已停止」");
    }

    [Fact]
    public async Task Stop_Continues_After_A_Participant_Fails()
    {
        var bad = new FakeParticipant("bad") { ThrowOnStop = true };
        var after = new FakeParticipant("after", stopOrder: 5);
        bad.SetActive(true); after.SetActive(true);
        var c = NewCoordinator([bad, after], new FakePrompt());

        await c.StopAsync(null, CancellationToken.None);

        after.StopCalls.Should().Be(1, "一个领域停失败不得让其余领域漏停");
    }

    [Fact]
    public async Task Confirmation_Message_Lists_Tasks_And_Flash_Warning()
    {
        var p = new FakeParticipant("a", confirmation: "刷写进行中，将调用现有安全停止流程");
        p.SetActive(true);
        var prompt = new FakePrompt();
        var c = NewCoordinator([p], prompt);

        await c.StopAsync(null, CancellationToken.None);

        prompt.LastMessage.Should().Contain("a");
        prompt.LastMessage.Should().Contain("刷写进行中");
    }

    [Fact]
    public async Task State_Ends_Stopped_After_A_Successful_Stop()
    {
        var p = new FakeParticipant("a");
        p.SetActive(true);
        var c = NewCoordinator([p], new FakePrompt());

        await c.StopAsync(null, CancellationToken.None);

        c.State.Should().Be(MeasurementState.Stopped);
    }
}
```

> `FakePrompt` 实现 `IMessageBoxPrompt` 需要 `using PeakCan.Host.App.Services.Trace;`。若该接口还有第三个成员，一并实现。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests --filter FullyQualifiedName~GlobalMeasurementCoordinatorStopTests`
Expected: 编译失败——`StopAsync` 不存在。

- [ ] **Step 3: 写最小实现**

创建 `src/PeakCan.Host.App/Services/Measurement/StopReport.cs`：

```csharp
namespace PeakCan.Host.App.Services.Measurement;

/// <summary>一次全局 Stop 的汇总（总 spec §6.3 的三态聚合）。</summary>
public sealed record StopReport(IReadOnlyList<StopOutcome> Outcomes)
{
    public static StopReport Empty { get; } = new([]);

    public bool IsEmpty => Outcomes.Count == 0;

    /// <summary>
    /// 给用户看的汇总文字。规则（§11.6）：
    /// 全部 Stopped → 「已停止 N 项」；有 PartiallyStopped → 明说 M 项部分停止 + 残余；
    /// 有 Failed → 单列失败项与原因。<b>不得</b>把后两类混进「已停止」。
    /// </summary>
    public string Summary
    {
        get
        {
            if (IsEmpty) return "没有需要停止的任务";

            var stopped = Outcomes.Count(o => o.Status == StopStatus.Stopped);
            var partial = Outcomes.Where(o => o.Status == StopStatus.PartiallyStopped).ToArray();
            var failed = Outcomes.Where(o => o.Status == StopStatus.Failed).ToArray();

            var parts = new List<string>();
            if (stopped > 0) parts.Add($"已停止 {stopped} 项");
            if (partial.Length > 0)
            {
                parts.Add($"其中 {partial.Length} 项部分停止（" +
                          string.Join("；", partial.Select(o => $"{o.DisplayName}：{o.Detail}")) + "）");
            }
            if (failed.Length > 0)
            {
                parts.Add($"失败 {failed.Length} 项（" +
                          string.Join("；", failed.Select(o => $"{o.DisplayName}：{o.Detail}")) + "）");
            }
            return string.Join("，", parts);
        }
    }
}
```

在 `GlobalMeasurementCoordinator` 里加：

```csharp
    /// <summary>
    /// 两阶段停止（总 spec §6.3）。
    /// <list type="number">
    ///   <item>计划：收集所有 <see cref="IMeasurementParticipant.IsActive"/> 的参与者。</item>
    ///   <item>确认：列出将停止的任务与各参与者的 <see cref="IMeasurementParticipant.StopConfirmation"/>。
    ///         用户取消 → <b>零副作用</b>，不调任何 StopAsync。</item>
    ///   <item>执行：按 <see cref="IMeasurementParticipant.StopOrder"/> 逐层执行，单项失败不中断。</item>
    ///   <item>汇总：三态聚合。</item>
    /// </list>
    /// </summary>
    public async Task<StopReport> StopAsync(Window? owner, CancellationToken ct)
    {
        var plan = _participants.Where(p => p.IsActive).ToArray();

        // 空计划：幂等成功，不弹框。
        if (plan.Length == 0)
        {
            RecomputeState();
            return StopReport.Empty;
        }

        // 确认：取消即零副作用。
        if (Prompt is { } prompt)
        {
            var lines = plan.Select(p =>
                p.StopConfirmation is { Length: > 0 } warning
                    ? $"  • {p.DisplayName}（{warning}）"
                    : $"  • {p.DisplayName}");
            var message = "即将停止以下任务：" + Environment.NewLine +
                          string.Join(Environment.NewLine, lines);

            var answer = await prompt.ShowAsync("停止采集", message, owner).ConfigureAwait(true);
            if (answer != MessageBoxResult.Yes) return StopReport.Empty;
        }

        SetState(MeasurementState.Stopping);
        var outcomes = new List<StopOutcome>(plan.Length);
        try
        {
            // 按层执行。层内顺序已由构造时的 OrderBy 固定，这里再排一次是为了
            // 让「计划集合」与「执行集合」用同一个顺序（plan 是 Where 的结果）。
            foreach (var p in plan.OrderBy(x => x.StopOrder).ThenBy(x => x.ParticipantId, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                // 单项失败不中断：后面的领域还要停。失败进汇总，不吞。
                outcomes.Add(await p.StopAsync(ct).ConfigureAwait(true));
            }
        }
        catch (OperationCanceledException)
        {
            // 取消：把已完成的与未完成的分开报，不得把没跑的算成「已停止」。
            outcomes.Add(new StopOutcome("(cancelled)", "剩余任务", StopStatus.Failed, "停止被用户中断"));
        }
        finally
        {
            var hasFailure = outcomes.Any(o => o.Status == StopStatus.Failed);
            SetState(hasFailure ? MeasurementState.Faulted : MeasurementState.Stopped);
            if (!hasFailure) RecomputeState();
        }

        return new StopReport(outcomes);
    }
```

> `MessageBoxResult` / `Window` 需要 `using System.Windows;`。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests --filter "FullyQualifiedName~GlobalMeasurementCoordinator"`
Expected: 全部 pass（Task 4 的 5 条 + 本任务 7 条）。

- [ ] **Step 5: 反向验证**

把 `if (answer != MessageBoxResult.Yes) return StopReport.Empty;` 改成 `if (false) return StopReport.Empty;`，重跑。
Expected: `Cancelling_The_Confirmation_Leaves_Everything_Running` 变红。还原。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Services/Measurement/ tests/PeakCan.Host.App.Tests/Services/Measurement/
git commit -m "feat(app): implement the two-phase global stop with tri-state aggregation"
```

---

## Task 8: 全局 Start

**Files:**
- Create: `src/PeakCan.Host.App/Services/Measurement/StartReport.cs`
- Modify: `src/PeakCan.Host.App/Services/Measurement/GlobalMeasurementCoordinator.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Measurement/GlobalMeasurementCoordinatorStartTests.cs`

**Interfaces:**
- Consumes: Task 4/5/6
- Produces: `sealed record StartReport(IReadOnlyList<StartOutcome> Outcomes)`；`GlobalMeasurementCoordinator.StartAsync(CancellationToken) : Task<StartReport>`

- [ ] **Step 1: 写失败测试**

创建 `tests/PeakCan.Host.App.Tests/Services/Measurement/GlobalMeasurementCoordinatorStartTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.Services.Measurement;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Measurement;

public class GlobalMeasurementCoordinatorStartTests
{
    [Fact]
    public async Task Start_Runs_Xcp_Before_Record()
    {
        // §6.2 原文：先 XCP 采集、后记录。
        var trace = new List<string>();
        var xcp = new FakeParticipant("xcp.acquisition", stopOrder: 3);
        xcp.StartBehavior = () => { trace.Add("xcp"); return Task.FromResult<StartOutcome?>(
            new StartOutcome("xcp.acquisition", "XCP 采集", true, null)); };
        var rec = new FakeParticipant("record", stopOrder: 5);
        rec.StartBehavior = () => { trace.Add("record"); return Task.FromResult<StartOutcome?>(
            new StartOutcome("record", "记录", true, null)); };

        var c = new GlobalMeasurementCoordinator([xcp, rec], null, null);
        await c.StartAsync(CancellationToken.None);

        trace.Should().Equal(["xcp", "record"]);
    }

    [Fact]
    public async Task Start_Skips_Participants_That_Return_Null()
    {
        var noop = new FakeParticipant("noop");
        noop.StartBehavior = () => Task.FromResult<StartOutcome?>(null);
        var c = new GlobalMeasurementCoordinator([noop], null, null);

        var report = await c.StartAsync(CancellationToken.None);

        report.Outcomes.Should().BeEmpty("不参与 Start 的领域不产生 StartOutcome（§11.7）");
    }

    [Fact]
    public async Task Start_Reports_Refused_Participants()
    {
        var refused = new FakeParticipant("x");
        refused.StartBehavior = () => Task.FromResult<StartOutcome?>(
            new StartOutcome("x", "X", false, "采集配置无效"));
        var c = new GlobalMeasurementCoordinator([refused], null, null);

        var report = await c.StartAsync(CancellationToken.None);

        report.Outcomes.Single().Succeeded.Should().BeFalse();
        report.Summary.Should().Contain("采集配置无效");
    }

    [Fact]
    public async Task Start_Continues_After_A_Participant_Throws()
    {
        var bad = new FakeParticipant("bad");
        bad.StartBehavior = () => throw new InvalidOperationException("boom");
        var after = new FakeParticipant("after");
        var c = new GlobalMeasurementCoordinator([bad, after], null, null);

        var report = await c.StartAsync(CancellationToken.None);

        after.StartCalls.Should().Be(1, "一个领域启动抛异常不得让其余领域漏启动");
        report.Outcomes.Should().Contain(o => o.ParticipantId == "bad" && !o.Succeeded);
    }

    [Fact]
    public async Task State_Ends_Running_After_A_Successful_Start()
    {
        var p = new FakeParticipant("a");
        var c = new GlobalMeasurementCoordinator([p], null, null);

        await c.StartAsync(CancellationToken.None);

        c.State.Should().Be(MeasurementState.Running);
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests --filter FullyQualifiedName~GlobalMeasurementCoordinatorStartTests`
Expected: 编译失败——`StartAsync` 不存在。

- [ ] **Step 3: 写最小实现**

创建 `src/PeakCan.Host.App/Services/Measurement/StartReport.cs`：

```csharp
namespace PeakCan.Host.App.Services.Measurement;

/// <summary>一次全局 Start 的汇总。</summary>
public sealed record StartReport(IReadOnlyList<StartOutcome> Outcomes)
{
    public static StartReport Empty { get; } = new([]);

    public bool IsEmpty => Outcomes.Count == 0;

    public string Summary
    {
        get
        {
            if (IsEmpty) return "没有可启动的任务";
            var ok = Outcomes.Count(o => o.Succeeded);
            var failed = Outcomes.Where(o => !o.Succeeded).ToArray();
            var parts = new List<string>();
            if (ok > 0) parts.Add($"已启动 {ok} 项");
            if (failed.Length > 0)
            {
                parts.Add($"未启动 {failed.Length} 项（" +
                          string.Join("；", failed.Select(o => $"{o.DisplayName}：{o.Detail}")) + "）");
            }
            return string.Join("，", parts);
        }
    }
}
```

在 `GlobalMeasurementCoordinator` 里加：

```csharp
    /// <summary>
    /// 全局 Start（总 spec §6.2）。
    /// <para>
    /// <b>顺序</b>：先 XCP 采集、后记录（§6.2 原文）。实现上分两趟：
    /// 第一趟跑 <see cref="IMeasurementParticipant.StopOrder"/> ≤ 4 的（XCP 是 3），
    /// 第二趟跑 ≥ 5 的（记录是 5）。<b>不得</b>把两个条件反过来——那样记录先于 XCP 启动，
    /// 与 §6.2 明文相反。
    /// </para>
    /// <para>
    /// <b>幂等</b>：已 active 的参与者由各自 <c>StartAsync</c> 内部短路，协调器不额外判断——
    /// 记录参与者的短路是唯一防止文件被截断的地方，不能有两处实现。
    /// </para>
    /// </summary>
    public async Task<StartReport> StartAsync(CancellationToken ct)
    {
        SetState(MeasurementState.Starting);
        var outcomes = new List<StartOutcome>();
        try
        {
            // 第一趟：XCP 采集（StopOrder 3）。§6.2 要求它先于记录。
            foreach (var p in _participants
                         .Where(x => x.StopOrder <= 4)
                         .OrderBy(x => x.StopOrder)
                         .ThenBy(x => x.ParticipantId, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                await RunOneStartAsync(p, outcomes, ct).ConfigureAwait(true);
            }

            // 第二趟：记录（StopOrder 5）。
            foreach (var p in _participants
                         .Where(x => x.StopOrder >= 5)
                         .OrderBy(x => x.StopOrder)
                         .ThenBy(x => x.ParticipantId, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                await RunOneStartAsync(p, outcomes, ct).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            outcomes.Add(new StartOutcome("(cancelled)", "剩余任务", false, "启动被用户中断"));
        }
        finally
        {
            var hasFailure = outcomes.Any(o => !o.Succeeded);
            SetState(hasFailure ? MeasurementState.Faulted : MeasurementState.Running);
            if (!hasFailure) RecomputeState();
        }

        return new StartReport(outcomes);
    }

    private static async Task RunOneStartAsync(
        IMeasurementParticipant p, List<StartOutcome> outcomes, CancellationToken ct)
    {
        try
        {
            var outcome = await p.StartAsync(ct).ConfigureAwait(true);
            if (outcome is not null) outcomes.Add(outcome);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 一个领域启动失败不得让其余领域漏启动。失败进汇总，不吞。
            outcomes.Add(new StartOutcome(p.ParticipantId, p.DisplayName, false, ex.Message));
        }
    }
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests --filter "FullyQualifiedName~GlobalMeasurementCoordinator"`
Expected: 全部 pass。

- [ ] **Step 5: 反向验证**

把 `StartAsync` 里两个循环的 `Where` 条件对调（`<= 4` 与 `>= 5` 互换），重跑。
Expected: `Start_Runs_Xcp_Before_Record` 变红。还原。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Services/Measurement/ tests/PeakCan.Host.App.Tests/Services/Measurement/
git commit -m "feat(app): implement global start with xcp-before-record ordering"
```

---

## Task 9: 3a-1 —— 视图级数据来源与活动视图上报

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Context/ViewDataSource.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Wpf/IWorkspaceDockHost.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Wpf/AvalonDockWorkspaceHost.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Wpf/InMemoryWorkspaceDockHost.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/ViewDataSourceTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/AvalonDockHostActiveViewTests.cs`

**Interfaces:**
- Consumes: 无（独立于 3b）
- Produces:
  - `enum ViewDataSource { Realtime, Replay, OfflineReadOnly }`
  - `IWorkspaceDockHost.ActiveViewInstanceId : string?`
  - `IWorkspaceDockHost.ActiveViewChanged : event Action<string?>?`
  - `WorkspaceViewController.ResolveDataSource(string instanceId) : ViewDataSource?`

- [ ] **Step 1: 写失败测试**

创建 `tests/PeakCan.Host.App.Tests/Workspace/ViewDataSourceTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// 3a-1：视图的数据来源由视图类型决定（子 spec §11.3）。
/// </summary>
public class ViewDataSourceTests
{
    private static WorkspaceViewController NewController()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "replay", "回放", "main", ViewCapability.Offline | ViewCapability.Write,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), new object())));
        registry.Register(new ViewDescriptor(
            "trace", "追踪", "main", ViewCapability.Online | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new object(), new object())));
        var host = new InMemoryWorkspaceDockHost();
        return new WorkspaceViewController(registry, host, _ => ViewClosePolicy.Hide(), domainStop: () => { });
    }

    [Fact]
    public void Replay_View_Reports_Replay()
    {
        var c = NewController();
        c.ResolveDataSource("replay").Should().Be(ViewDataSource.Replay);
    }

    [Fact]
    public void Every_Other_View_Reports_Realtime()
    {
        var c = NewController();
        c.ResolveDataSource("trace").Should().Be(ViewDataSource.Realtime,
            "本批没有其他离线来源，其余视图一律实时");
    }

    [Fact]
    public void Unknown_View_Reports_Null_Not_Realtime()
    {
        var c = NewController();
        c.ResolveDataSource("nope").Should().BeNull(
            "取不到活动视图时顶部显示「—」，不得默认成「实时」（§11.3）");
    }

    [Fact]
    public void No_View_Returns_OfflineReadOnly()
    {
        // 枚举值先定义，但本批不得有任何代码路径返回它（§11.3）。
        var c = NewController();
        c.ResolveDataSource("replay").Should().NotBe(ViewDataSource.OfflineReadOnly);
        c.ResolveDataSource("trace").Should().NotBe(ViewDataSource.OfflineReadOnly);
    }
}
```

创建 `tests/PeakCan.Host.App.Tests/Workspace/AvalonDockHostActiveViewTests.cs`（归入 `WpfAppTestCollection`，参照 `AppShellDockShellTests` 的 STA 与 collection 写法）：

已核实的宿主准备写法在 `tests/PeakCan.Host.App.Tests/Workspace/AvalonDockHostApplyModelTests.cs`：
`new AvalonDockWorkspaceHost(new DockingManager())` → `host.ApplyModel(model)` →
`host.Attach(id, view, vm)`，且必须跑在 STA 线程（该类里有个现成的 `RunSta` 辅助，
连同 `LeakedApplicationReset.CleanupLeakedApplication()` 的清理逻辑，**照抄一份**）。

```csharp
using System.Threading;
using System.Windows.Controls;
using AvalonDock;
using FluentAssertions;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

[Collection(WpfAppTestCollection.Name)]
public sealed class AvalonDockHostActiveViewTests
{
    [Fact]
    public void ActiveViewChanged_Fires_With_The_Instance_Id_When_A_View_Is_Activated()
    {
        RunSta(() =>
        {
            // 用户点标签页时，激活不走 WorkspaceViewController.Activate——它直接改
            // DockingManager.ActiveContent。所以壳必须订阅 ActiveContentChanged，
            // 否则顶部「实时/回放」在用户点标签后永远不更新。
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            var model = new DockModel();
            model.AddView("trace", target: null, DockSide.Center);
            model.AddView("dbc", target: "trace", DockSide.Right);
            host.ApplyModel(model);
            host.Attach("trace", new Border(), new object());
            host.Attach("dbc", new Border(), new object());

            var seen = new List<string?>();
            host.ActiveViewChanged += id => seen.Add(id);

            host.Activate("dbc");

            seen.Should().Contain("dbc",
                "壳必须把 ActiveContent 的变化翻译成实例 ID，否则顶部数据来源永远不更新");
            host.ActiveViewInstanceId.Should().Be("dbc");
        });
    }

    [Fact]
    public void ActiveViewInstanceId_Is_Null_When_Nothing_Is_Active()
    {
        RunSta(() =>
        {
            var host = new AvalonDockWorkspaceHost(new DockingManager());
            host.ApplyModel(new DockModel());

            host.ActiveViewInstanceId.Should().BeNull(
                "没有活动内容时报 null，上层据此显示「—」，不得默认成「实时」");
        });
    }

    /// <summary>
    /// 照抄 <c>AvalonDockHostApplyModelTests.RunSta</c>：DockingManager 是
    /// FrameworkElement，xunit 的 MTA 线程构造它会抛异常。
    /// </summary>
    private static void RunSta(Action body)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            body();
            return;
        }

        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { caught = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        LeakedApplicationReset.CleanupLeakedApplication();
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30));
        LeakedApplicationReset.CleanupLeakedApplication();

        if (thread.IsAlive)
            throw new TimeoutException("STA thread did not complete within 30 s — likely a WPF dispatcher deadlock");
        if (caught is not null) throw caught;
    }
}
```

> `DockModel.AddView` / `DockSide.Center` 的签名照 `AvalonDockHostApplyModelTests.cs:33-37`。
> 若 `ActiveViewInstanceId` 在 `Activate` 之后仍为 null，说明 `ResolveInstanceId` 的
> 映射写错了（`_attachments` 里的 view 引用与 `ActiveContent` 不是同一个对象）——
> 那是真实缺陷，修实现，不要改测试期望。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests --filter "FullyQualifiedName~ViewDataSourceTests|FullyQualifiedName~AvalonDockHostActiveViewTests"`
Expected: 编译失败——`ViewDataSource` / `ResolveDataSource` / `ActiveViewChanged` 不存在。

- [ ] **Step 3: 写最小实现**

**3a.** 创建 `src/PeakCan.Host.App/Workspace/Context/ViewDataSource.cs`：

```csharp
namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 一个视图当前的数据来源。不是全局状态——同一时刻不同视图可以有不同来源。
/// <para>
/// <b><see cref="OfflineReadOnly"/> 在本批没有任何视图会返回它</b>——那是 3a-2 搁置的内容。
/// 枚举值先定义是因为它属于同一个概念域；但不得有任何代码路径返回它，否则就是给
/// 3a-2 造了个假实现（子 spec §11.3）。
/// </para>
/// </summary>
public enum ViewDataSource
{
    /// <summary>跟随实时采集流。</summary>
    Realtime,

    /// <summary>回放已录制的文件。</summary>
    Replay,

    /// <summary>只读查看离线文件，不写总线。<b>本批无任何代码路径返回它。</b></summary>
    OfflineReadOnly,
}
```

**3b.** `IWorkspaceDockHost` 新增两个成员：

```csharp
    /// <summary>
    /// 当前活动视图的实例 ID；无活动内容时为 null。
    /// <para>
    /// 用户点标签页改变激活时，<b>不经过</b> <c>WorkspaceViewController.Activate</c>——
    /// 底层库直接改自己的 ActiveContent。所以这里必须由宿主自己上报。
    /// </para>
    /// </summary>
    string? ActiveViewInstanceId { get; }

    /// <summary>活动视图变化。参数是新的实例 ID；无活动内容时为 null。</summary>
    event Action<string?>? ActiveViewChanged;
```

**3c.** `AvalonDockWorkspaceHost` 实现：

```csharp
    public string? ActiveViewInstanceId => ResolveInstanceId(_manager.ActiveContent);

    public event Action<string?>? ActiveViewChanged;

    // 在构造函数里订阅：
    //     _manager.ActiveContentChanged += OnActiveContentChanged;
    private void OnActiveContentChanged(object? sender, EventArgs e)
        => ActiveViewChanged?.Invoke(ResolveInstanceId(_manager.ActiveContent));

    /// <summary>把 ActiveContent（一个 FrameworkElement）映射回它的实例 ID。</summary>
    private string? ResolveInstanceId(object? content)
    {
        if (content is null) return null;
        foreach (var (id, attachment) in _attachments)
        {
            if (ReferenceEquals(attachment.View, content)) return id;
        }
        return null;
    }
```

> `_attachments` 的元素类型按源码实际结构写（`Attach` 里用的是 `attachment.View` / `attachment.Anchorable`）。若字段名不同，以源码为准。

**3d.** `InMemoryWorkspaceDockHost` 实现：

```csharp
    private string? _activeViewInstanceId;

    public string? ActiveViewInstanceId => _activeViewInstanceId;

    public event Action<string?>? ActiveViewChanged;

    public void Activate(string viewInstanceId)
    {
        if (!_attached.ContainsKey(viewInstanceId))
            throw new InvalidOperationException($"view instance '{viewInstanceId}' is not attached");

        _hidden.Remove(viewInstanceId);
        if (!string.Equals(_activeViewInstanceId, viewInstanceId, StringComparison.Ordinal))
        {
            _activeViewInstanceId = viewInstanceId;
            ActiveViewChanged?.Invoke(viewInstanceId);
        }
    }
```

**3e.** `WorkspaceViewController` 新增：

```csharp
    /// <summary>
    /// 视图实例的数据来源（3a-1）。解析不出类型时返回 null——
    /// 顶部据此显示「—」，<b>不得</b>默认成 <see cref="ViewDataSource.Realtime"/>。
    /// </summary>
    public ViewDataSource? ResolveDataSource(string instanceId)
    {
        var typeId = ResolveTypeId(instanceId);
        if (typeId is null) return null;

        // 本批规则刻意最小：只有 replay 是回放，其余一律实时。
        // 数据来源由视图类型决定，不由运行时状态决定——所以这里没有事件、
        // 没有 IViewDataSourceProvider。造一个没人触发的事件等于给 3a-2 造假扩展点。
        return string.Equals(typeId, "replay", StringComparison.Ordinal)
            ? ViewDataSource.Replay
            : ViewDataSource.Realtime;
    }
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests --filter "FullyQualifiedName~ViewDataSourceTests|FullyQualifiedName~AvalonDockHostActiveViewTests"`
Expected: 全绿。

再跑停靠零回归：
Run: `dotnet test tests/PeakCan.Host.App.Tests --filter "FullyQualifiedName~WorkspaceViewControllerTests|FullyQualifiedName~AppShellDockShellTests"`
Expected: 全绿。

- [ ] **Step 5: 反向验证**

把 `ResolveDataSource` 的 `if (typeId is null) return null;` 改成 `if (typeId is null) return ViewDataSource.Realtime;`，重跑。
Expected: `Unknown_View_Reports_Null_Not_Realtime` 变红。还原。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/ tests/PeakCan.Host.App.Tests/Workspace/
git commit -m "feat(workspace): expose per-view data source and active-view reporting"
```

---

## Task 10: 壳接线 —— 活动视图上报、协调器命令、状态文案

**Files:**
- Create: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/MeasurementFlow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel.cs:424-500`
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`（订阅 `ActiveViewChanged`）
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewModelMeasurementTests.cs`

**Interfaces:**
- Consumes: Task 7/8/9
- Produces:
  - `AppShellViewModel.StartMeasurementCommand : IAsyncRelayCommand`
  - `AppShellViewModel.StopMeasurementCommand : IAsyncRelayCommand`
  - `AppShellViewModel.MeasurementStatusText : string`
  - `AppShellViewModel.ActiveDataSource : ViewDataSource?`
  - `AppShellViewModel.SetActiveViewInstance(string? instanceId, ViewDataSource? dataSource) : void`

- [ ] **Step 1: 写失败测试**

创建 `tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewModelMeasurementTests.cs`，复用 `AppShellViewModelTests.NewVm` 的构造辅助（读该文件确认签名），加：

```csharp
using FluentAssertions;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Tests.Services.Measurement;
using PeakCan.Host.App.Workspace.Context;
using Xunit;

// FakeParticipant 在 PeakCan.Host.App.Tests.Services.Measurement 命名空间，
// 与本类不同命名空间，所以上面的 using 是必要的（不是冗余）。

namespace PeakCan.Host.App.Tests.ViewModels;

public class AppShellViewModelMeasurementTests
{
    [Fact]
    public void Without_A_Coordinator_The_Commands_Are_Disabled_Not_Throwing()
    {
        var vm = NewVm();   // 既有辅助：不传协调器
        vm.MeasurementStatusText.Should().NotBeNull(
            "没有协调器时状态文字必须有一个确定的文案，不得抛异常");
        vm.StartMeasurementCommand.CanExecute(null).Should().BeFalse(
            "没有协调器就没有采集控制，按钮必须置灰而不是点了报错");
    }

    [Fact]
    public void Status_Text_Says_Unknown_When_No_Active_View()
    {
        var vm = NewVm();
        vm.SetActiveViewInstance(null, null);
        vm.MeasurementStatusText.Should().Contain("—",
            "取不到活动视图时显示「—」，不得默认成「实时」");
    }

    [Fact]
    public void Status_Text_Reflects_Replay_For_The_Replay_View()
    {
        var vm = NewVm();
        vm.SetActiveViewInstance("replay", ViewDataSource.Replay);
        vm.ActiveDataSource.Should().Be(ViewDataSource.Replay);
        vm.MeasurementStatusText.Should().Contain("回放");
    }

    [Fact]
    public void Status_Text_Lists_Active_Participants()
    {
        var p = new FakeParticipant("周期发送");
        p.SetActive(true);
        var coordinator = new GlobalMeasurementCoordinator([p], null, null);
        var vm = NewVm(measurementCoordinator: coordinator);

        vm.MeasurementStatusText.Should().Contain("周期发送",
            "顶部要能看出哪些任务在跑（总 spec §6.4）");
    }
}
```

> **执行前必做**：`NewVm` 目前**没有** `coordinator` 参数（已核实签名：`probe / traceVm / udsVm / recordVm / prompt / scriptVm / shellDialogs / xcpVm / benchVm / traceViewerFactory`）。先在 `AppShellViewModelTests.cs` 的 `NewVm` 参数列表**末尾**加一个可选参数 `GlobalMeasurementCoordinator? measurementCoordinator = null`，并把它透传给 `new AppShellViewModel(...)` 的对应参数（同样加在末尾）。既有 9 处调用点因是可选参数而零改动。`NewVm` 是 `internal static`，同程序集内可调用。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests --filter FullyQualifiedName~AppShellViewModelMeasurementTests`
Expected: 编译失败——命令与属性不存在。

- [ ] **Step 3: 写最小实现**

**3a.** 创建 `src/PeakCan.Host.App/ViewModels/AppShellViewModel/MeasurementFlow.cs`：

```csharp
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Workspace.Context;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class AppShellViewModel
{
    // 由构造器注入（可选参数，见 AppShellViewModel.cs）。
    private GlobalMeasurementCoordinator? _measurement;

    /// <summary>当前活动主视图的实例 ID；null = 无。</summary>
    private string? _activeViewInstanceId;

    /// <summary>当前活动主视图的数据来源（3a-1）。取不到时为 null。</summary>
    public ViewDataSource? ActiveDataSource { get; private set; }

    /// <summary>
    /// 顶部状态文字（总 spec §6.4）。四段：采集态 + 实时/回放 + 在跑的任务 + 既有徽章。
    /// </summary>
    public string MeasurementStatusText
    {
        get
        {
            var parts = new List<string>();

            if (_measurement is null)
            {
                parts.Add("无采集控制");
            }
            else
            {
                parts.Add(_measurement.State switch
                {
                    MeasurementState.Running => "采集中",
                    MeasurementState.Starting => "启动中",
                    MeasurementState.Stopping => "停止中",
                    MeasurementState.Faulted => "有任务失败",
                    _ => "已停止",
                });

                var active = _measurement.ActiveParticipantNames;
                if (active.Count > 0) parts.Add(string.Join("、", active));
            }

            parts.Add(ActiveDataSource switch
            {
                ViewDataSource.Realtime => "实时",
                ViewDataSource.Replay => "回放",
                ViewDataSource.OfflineReadOnly => "离线只读",
                // 取不到活动视图时显示「—」，不得默认成「实时」（§11.3）。
                _ => "—",
            });

            return string.Join(" · ", parts);
        }
    }

    /// <summary>
    /// 活动主视图变化（由 <c>AppShell.xaml.cs</c> 订阅停靠壳的 ActiveViewChanged 后调用）。
    /// 右栏视图不改变这里——主区域没变，顶部就不该跳。
    /// </summary>
    /// <param name="instanceId">活动实例 ID；null = 无活动视图。</param>
    /// <param name="dataSource">
    /// 该实例的数据来源。<b>由调用方解析后传入</b>——`WorkspaceViewController` 属于
    /// <c>AppShell</c>（窗口），不在本 VM 的依赖里；VM 不得反向引用工作台宿主。
    /// </param>
    public void SetActiveViewInstance(string? instanceId, ViewDataSource? dataSource)
    {
        _activeViewInstanceId = instanceId;
        ActiveDataSource = dataSource;
        OnPropertyChanged(nameof(ActiveDataSource));
        OnPropertyChanged(nameof(MeasurementStatusText));
    }

    /// <summary>全局开始采集（总 spec §6.2）。</summary>
    [RelayCommand(CanExecute = nameof(CanStartMeasurement))]
    private async Task StartMeasurementAsync()
    {
        if (_measurement is null) return;
        var report = await _measurement.StartAsync(CancellationToken.None);
        StatusMessage = report.Summary;
        RefreshMeasurementCommandState();
    }

    private bool CanStartMeasurement() => _measurement is not null;

    /// <summary>全局停止采集（总 spec §6.3，两阶段）。</summary>
    [RelayCommand(CanExecute = nameof(CanStopMeasurement))]
    private async Task StopMeasurementAsync()
    {
        if (_measurement is null) return;
        // owner 取主窗口：VM 层不持有 Window 引用，用既有的一处 Application.Current
        // 访问点即可（本类已有同款用法：ApplyWindowLayout 等处的 Application.Current?.MainWindow）。
        var report = await _measurement.StopAsync(
            System.Windows.Application.Current?.MainWindow, CancellationToken.None);
        StatusMessage = report.Summary;
        RefreshMeasurementCommandState();
    }

    private bool CanStopMeasurement() => _measurement is { HasActiveParticipant: true };

    private void RefreshMeasurementCommandState()
    {
        StartMeasurementCommand.NotifyCanExecuteChanged();
        StopMeasurementCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(MeasurementStatusText));
    }

    private void AttachMeasurement(GlobalMeasurementCoordinator? coordinator)
    {
        _measurement = coordinator;
        if (coordinator is null) return;
        coordinator.StateChanged += (_, _) => RefreshMeasurementCommandState();
        RefreshMeasurementCommandState();
    }
}
```

> `_ownerWindow` 需要 `AppShellViewModel` 里已有的窗口引用；若没有，用 `System.Windows.Application.Current?.MainWindow`。读源码确认已有字段，不得新造一个。

**3b.** `AppShellViewModel` 构造器加**可选**参数（放在参数列表末尾）：

```csharp
        // 3b：全局测量协调器。可选注入——9 处测试构造点不传即 null，命令置灰。
        // 但生产组合根必须注入，否则功能到不了线上且无编译错（2c 的 C2 教训）。
        GlobalMeasurementCoordinator? measurementCoordinator = null)
```

并在构造体末尾（`_recentSessions.LoadAsync` 之后）加：

```csharp
        AttachMeasurement(measurementCoordinator);
```

**3c.** `AppShell.xaml.cs` 订阅活动视图变化。在 `InitializeDockShell`（或现有的 `SubscribeViewActivation` 附近）加：

```csharp
    /// <summary>
    /// 3a-1：订阅停靠壳的活动视图变化，把「主区域当前显示哪个视图」上报给 VM。
    /// <para>
    /// 用户点标签页不经过 <c>WorkspaceViewController.Activate</c>，底层库直接改自己的
    /// ActiveContent——所以必须由宿主上报，否则顶部「实时/回放」在用户点标签后不更新。
    /// </para>
    /// <para>
    /// 右栏视图不改变这里：主区域没变，顶部就不该跳（与 <c>ReportActiveTraceInstance</c> 同款判断）。
    /// </para>
    /// </summary>
    private void SubscribeActiveViewChanged()
    {
        if (DockHost is null) return;
        DockHost.ActiveViewChanged -= OnActiveViewChanged;
        DockHost.ActiveViewChanged += OnActiveViewChanged;
    }

    private void OnActiveViewChanged(string? instanceId)
    {
        if (DataContext is not AppShellViewModel shell) return;

        if (instanceId is not null)
        {
            var typeId = _viewController?.ResolveTypeId(instanceId);
            if (typeId is not null
                && _viewRegistry?.TryGet(typeId, out var descriptor) == true
                && descriptor is { Category: WorkspaceDockLayoutBuilder.RightCategory })
            {
                return;   // 右栏激活不改变「活动主视图」
            }
        }

        // 数据来源在这里解析：WorkspaceViewController 属于 AppShell（窗口），
        // 不在 VM 的依赖里。VM 只接收解析结果。
        var source = instanceId is null ? null : _viewController?.ResolveDataSource(instanceId);
        shell.SetActiveViewInstance(instanceId, source);
    }
```

在 `InitializeDockShell` 里调用 `SubscribeActiveViewChanged();`（放在 `SubscribeViewActivation(shell);` 旁边）。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests --filter FullyQualifiedName~AppShellViewModelMeasurementTests`
Expected: 4/4 pass。

再跑壳零回归：
Run: `dotnet test tests/PeakCan.Host.App.Tests --filter "FullyQualifiedName~AppShellViewModelTests|FullyQualifiedName~AppShellDockShellTests|FullyQualifiedName~AppShellShortcutTests"`
Expected: 全绿。**任何一条红都必须先修，不得跳过。**

- [ ] **Step 5: 反向验证**

把 `OnActiveViewChanged` 里的右栏早退（`return;`）删掉，重跑 Step 4 第二条。
Expected: 若既有测试覆盖了右栏激活不改变主视图，则变红；若没有覆盖，说明这条保护缺测试——补一条 `Right_Panel_Activation_Does_Not_Change_Top_Bar_Data_Source` 到本任务，再反向验证。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/ViewModels/AppShellViewModel/MeasurementFlow.cs src/PeakCan.Host.App/ViewModels/AppShellViewModel.cs src/PeakCan.Host.App/AppShell.xaml.cs tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewModelMeasurementTests.cs
git commit -m "feat(app): wire the shell to the measurement coordinator and active view source"
```

---

## Task 11: 顶部 UI 与入口基线

**Files:**
- Modify: `src/PeakCan.Host.App/AppShell.xaml:195-200`
- Modify: `src/PeakCan.Host.App/Views/RecordView.xaml:20`
- Modify: `docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json`
- Modify: `tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs:462`

**Interfaces:**
- Consumes: Task 10 的命令与属性
- Produces: 无

- [ ] **Step 1: 写失败测试**

在 `tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs` 里加一条结构测试：

```csharp
    [Fact]
    public void Toolbar_Has_Global_Start_And_Stop_With_Status_Text()
    {
        var doc = Shell();

        var toolbar = doc.Descendants(P + "ToolBar").Single();
        var commands = toolbar.Descendants(P + "Button")
            .Select(b => (string?)b.Attribute("Command"))
            .Where(c => c is not null)
            .ToArray();

        commands.Should().Contain("{Binding StartMeasurementCommand}",
            "工具栏必须有全局开始采集入口（总 spec §6.4 / 子 spec §11.8）");
        commands.Should().Contain("{Binding StopMeasurementCommand}",
            "工具栏必须有全局停止采集入口");

        toolbar.Descendants(P + "TextBlock")
            .Select(t => (string?)t.Attribute("Text"))
            .Should().Contain("{Binding MeasurementStatusText}",
                "顶部状态文字必须绑到协调器的状态，不能是静态文案");
    }
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests --filter FullyQualifiedName~AppShellDockShellTests`
Expected: 新用例 FAIL（找不到这些绑定）。

- [ ] **Step 3: 写最小实现**

**3a.** `AppShell.xaml` 在「断开」按钮之后、「录制」ToggleButton 之前插入（约第 195 行）：

```xml
                <Separator />
                <Button Content="▶ 开始" Command="{Binding StartMeasurementCommand}" Padding="6,2"
                        AutomationProperties.Name="开始采集"
                        ToolTip="按当前配置开始 CAN / XCP 采集与已武装的记录" />
                <Button Content="■ 停止" Command="{Binding StopMeasurementCommand}" Padding="6,2"
                        AutomationProperties.Name="停止采集"
                        ToolTip="停止全部在跑的采集任务（会先列出清单让你确认）" />
                <TextBlock Text="{Binding MeasurementStatusText}" VerticalAlignment="Center"
                           Margin="6,0" FontWeight="SemiBold" />
```

**3b.** `RecordView.xaml` 在「开始 / 停止」按钮那一行加武装勾选（约第 20 行）：

```xml
            <CheckBox Content="下次全局开始采集时自动开录" IsChecked="{Binding IsArmed}"
                      VerticalAlignment="Center" Margin="12,0,0,0"
                      ToolTip="仅本次会话有效，重启后不保留（总 spec §6.2）" />
```

**3c.** 更新入口基线。步骤：

1. 运行 `dotnet test tests/PeakCan.Host.App.Tests --filter FullyQualifiedName~EntryBaselineReconciliationTests`。
2. 测试会打印**全部** mismatch（`Source_Evidence_Matches_The_Extractor` 已改成打印完整列表）。按列表逐条更新 `2026-11-29-canoe-workspace-entry-map.json` 里 `sourceEvidence` 的行号。
3. 追加两条新条目（放在 `entries` 数组末尾，行号按实际填入）：

```json
    {
      "oldEntryId": "cmd:StartMeasurement",
      "sourceEvidence": "AppShell.xaml:<实际行号>",
      "entryKind": "toolbar",
      "newLocation": "command:start-measurement",
      "ownerSpec": "total",
      "verification": "AppShellDockShellTests",
      "currentLocation": "command:start-measurement",
      "migrationStatus": "migrated"
    },
    {
      "oldEntryId": "cmd:StopMeasurement",
      "sourceEvidence": "AppShell.xaml:<实际行号>",
      "entryKind": "toolbar",
      "newLocation": "command:stop-measurement",
      "ownerSpec": "total",
      "verification": "AppShellDockShellTests",
      "currentLocation": "command:stop-measurement",
      "migrationStatus": "migrated"
    }
```

4. 把 `EntryBaselineReconciliationTests.cs:462` 的 `HaveCount(76, ...)` 改成 `HaveCount(78, ...)`，并更新说明文字为「入口基线是 78 条机器可读记录（§9.4）」。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests --filter "FullyQualifiedName~AppShellDockShellTests|FullyQualifiedName~EntryBaselineReconciliationTests|FullyQualifiedName~ShellEntryExtractorTests"`
Expected: 全绿。

- [ ] **Step 5: 反向验证**

把 `AppShell.xaml` 里的 `Text="{Binding MeasurementStatusText}"` 改成静态 `Text="就绪"`，重跑 Step 4 第一条。
Expected: `Toolbar_Has_Global_Start_And_Stop_With_Status_Text` 变红。还原。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/AppShell.xaml src/PeakCan.Host.App/Views/RecordView.xaml docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs
git commit -m "feat(app): add the global start/stop toolbar with live status text"
```

---

## Task 12: DI 接线与生产组合根守卫

**Files:**
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/AppServicesFlow.cs`
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs`
- Test: `tests/PeakCan.Host.App.Tests/Composition/AppHostBuilderTests.cs`

**Interfaces:**
- Consumes: Task 6/7/8 的工厂与协调器
- Produces: `GlobalMeasurementCoordinator` 为 DI 单例；`AppShell` 工厂注入它

- [ ] **Step 1: 写失败测试**

在 `AppHostBuilderTests.Build_Registers_AppShell_As_Singleton` 里，紧跟 2c 的两条断言之后加：

```csharp
        // 3b：协调器漏注入没有编译错——AppShellViewModel 的可选参数为 null，
        // 全局开始/停止按钮永远置灰。2c 的 TraceInstanceFactory 就是这样漏过一轮的。
        appShell.MeasurementCoordinator.Should().NotBeNull(
            "AppShell must receive GlobalMeasurementCoordinator from the DI factory (3b)");
```

并在同一测试类加一条：

```csharp
    [Fact]
    public void Build_Registers_GlobalMeasurementCoordinator_As_Singleton()
    {
        using var host = new AppHostBuilder().Build();
        var a = host.Services.GetService<GlobalMeasurementCoordinator>();
        var b = host.Services.GetService<GlobalMeasurementCoordinator>();

        a.Should().NotBeNull("协调器必须由 DI 注册");
        a.Should().BeSameAs(b, "必须是单例——两个协调器会各自维护一份参与者状态");
    }
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests --filter FullyQualifiedName~AppHostBuilderTests`
Expected: 两条新用例 FAIL。

- [ ] **Step 3: 写最小实现**

**3a.** `AppShell` 加一个只读属性 `MeasurementCoordinator`（在既有 `TraceInstanceFactory` / `TraceInstanceHub` 属性旁），由 DI 工厂赋值。

**3b.** `AppServicesFlow.cs` 注册协调器（放在 `AddSingleton<RecordService>()` 附近，确保参与者依赖的服务都已注册）：

```csharp
        // 3b：全局测量协调器。参与者清单的唯一来源是 MeasurementParticipantFactory，
        // 集中在一处才有一条测试能钉住「漏掉一个领域」。
        services.AddSingleton<GlobalMeasurementCoordinator>(sp =>
        {
            var deps = new MeasurementParticipantDependencies(
                sp.GetRequiredService<ChannelRouter>(),
                sp.GetRequiredService<RecordService>(),
                sp.GetRequiredService<RecordViewModel>(),
                sp.GetRequiredService<XcpAcquisitionPanelViewModel>(),
                sp.GetRequiredService<IReplayService>(),
                sp.GetRequiredService<ReplayViewModel>(),
                sp.GetRequiredService<BenchPanelViewModel>(),
                sp.GetRequiredService<CyclicSendService>(),
                sp.GetRequiredService<SendViewModel>(),
                sp.GetRequiredService<CyclicDbcSendService>(),
                sp.GetRequiredService<DbcSendViewModel>(),
                sp.GetRequiredService<J1939CyclicSendService>(),
                sp.GetRequiredService<MultiFrameSendViewModel>(),
                sp.GetRequiredService<ScriptEngine>(),
                sp.GetRequiredService<ScriptViewModel>(),
                sp.GetRequiredService<HilViewModel>(),
                sp.GetRequiredService<SessionPanelViewModel>(),
                sp.GetRequiredService<FlashPanelViewModel>());

            return new GlobalMeasurementCoordinator(
                MeasurementParticipantFactory.Build(deps),
                sp.GetRequiredService<IMessageBoxPrompt>(),
                () => System.Windows.Application.Current?.MainWindow);
        });
```

> `MeasurementParticipantFactory` 是 `internal`；`AppServicesFlow` 在同一程序集，可直接用。`using` 需补 `PeakCan.Host.App.Services.Measurement`、`PeakCan.Host.App.ViewModels.*`、`PeakCan.Host.Core.Replay`、`PeakCan.Host.Infrastructure.Channel`。

**3c.** `WindowAndHostedServicesFlow.cs` 的 AppShell 工厂里补：

```csharp
        // 3b：全局测量协调器。漏了它按钮永远置灰，且没有任何编译错——
        // 与 2c 的 TraceInstanceFactory 同款陷阱，所以这里显式接上并配一条断言。
        MeasurementCoordinator = sp.GetRequiredService<GlobalMeasurementCoordinator>(),
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests --filter "FullyQualifiedName~AppHostBuilderTests|FullyQualifiedName~MeasurementParticipantFactoryTests"`
Expected: 全绿。

- [ ] **Step 5: 反向验证**

把 `WindowAndHostedServicesFlow.cs` 里 `MeasurementCoordinator = ...` 那一行注释掉，重跑 Step 4 第一条。
Expected: `Build_Registers_AppShell_As_Singleton` 变红（`MeasurementCoordinator` 为 null）。还原。

- [ ] **Step 6: 全批定向回归**

Run:
```
dotnet test tests/PeakCan.Host.Infrastructure.Tests --filter "FullyQualifiedName~ChannelRouter"
dotnet test tests/PeakCan.Host.App.Tests --filter "FullyQualifiedName~Measurement|FullyQualifiedName~ChannelConnectionCoordinator|FullyQualifiedName~RecordServiceTests|FullyQualifiedName~RecordViewModelTests|FullyQualifiedName~Workspace|FullyQualifiedName~AppShell|FullyQualifiedName~AppHostBuilderTests|FullyQualifiedName~SinkWiringServiceTests"
```
Expected: 全绿。**任何红都必须先修再收尾。** 并在台账记录实际通过数。

- [ ] **Step 7: 整库构建**

Run: `dotnet build PeakCan.Host.slnx -warnaserror`
Expected: 0 error 0 warning。（本仓库既有 CA 规则严格，`-warnaserror` 是常态要求。）

- [ ] **Step 8: Commit**

```bash
git add src/PeakCan.Host.App/Composition/ src/PeakCan.Host.App/AppShell.xaml.cs tests/PeakCan.Host.App.Tests/Composition/AppHostBuilderTests.cs
git commit -m "feat(app): register the measurement coordinator and guard the production wiring"
```

---

## 收尾检查

- [ ] 总 spec §13.2 #8（全局 Start/Stop 按 §6 执行）：参与者清单 13 项齐全、刷写走安全停止、CAN 用采集门 + 服务层读数。**不得**汇报成「完全通过」——`#4` 的「查看历史帧」仍不在本批。
- [ ] 总 spec §13.2 #10（Stop 取消无副作用、重复 Stop 幂等、部分失败分项显示）：Task 7 的 7 条用例覆盖。
- [ ] 总 spec §13.2 #4：**只覆盖了「顶部状态明确」那一半**。缺口是「查看历史帧 / 回到实时入口」，已在 spec §11.9 与 §11.10 明写不做。汇报时必须说「部分」。
- [ ] 子 spec §11.10 的六条「明确不做」逐条对照，确认没有偷偷做。
- [ ] `OfflineReadOnly` 全仓库零返回路径（`grep -rn "ViewDataSource.OfflineReadOnly" src/` 只应命中定义处与测试）。
