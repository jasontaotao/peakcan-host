# 工作台 §12.2 第 2c 批：Trace 多实例（上限 4） 实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 让 `trace` 视图从单实例变成最多 4 个独立实例——每实例独立行缓冲、独立过滤、独立选中，且四路径扇出、实例 ID 分配、布局恢复、快捷键分派、Remove 生命周期全部落地。

**Architecture:** 采集流（`TraceService` / `DbcDecodeBackgroundService` / `J1939TpSessionEventSink`）是应用级单例，实例是工作区级的。新增 `TraceInstanceHub` 作为扇出中枢：服务只认 hub，hub 把同一批次分发给全部已注册的 `TraceViewModel`。新增 `ViewInstanceAllocator` 维护 `instanceId → (typeId, ordinal)` 的显式映射，取代「实例 ID 就是类型 ID」这条旧假设。目录工厂签名从 `Func<ViewInstance>` 改为 `Func<string, ViewInstance>`，让每个实例建自己的 VM。

**Tech Stack:** .NET 10 / WPF / C# 13 / CommunityToolkit.Mvvm / xUnit + FluentAssertions

**Spec:** `docs/superpowers/specs/2026-11-29-workspace-trace-replay-signal-design.md` §3.1（注册项与多实例上限）、§3.2（四路径扇出与解码一次分发）、§3.3（实例 ID 分配）、§3.4（布局恢复按实例解析）、§3.5（快捷键按活动实例分派）、§3.6（隐藏与移除）、§3.8（状态归属与内存）、§3.9（移动与关闭）、§7.1（每实例状态无载体）、§9.1#17–25、§9.2#5–8；总 spec `2026-11-29-canoe-workspace-design.md` §5.1、§5.3、§12.2 第 2 批。

## Global Constraints

- **提交纪律**：每个任务的「Commit」步骤**仅在用户明确授权提交时执行**。未授权时把改动留在工作区，并在 SDD 台账记录 `未提交`。不得自行 commit/push。
- **只跑定向测试**：禁止全量 `dotnet test`。每个任务只跑本任务列出的 `--filter`。用户曾因跑全量测试发火。
- **TDD**：每个任务先写失败测试（RED），跑出预期失败，再写最小实现（GREEN）。测试必须「去掉修复就变红」，不得写空转断言。
- **注释语言**：面向用户/业务逻辑用中文；技术 API、外部接口、协议字段用英文。
- **不许静默降级**：异常要么处理，要么显式上报，禁止 `catch { }` 吞掉。扇出失败只记录并继续其余实例——这是**显式策略**，必须留日志，不是吞异常。
- **VM 不得引用工作台类型**：`TraceViewModel` 不得引用 `WorkspaceContext` / `ViewInstanceAllocator`（2b 已建立的硬约束）。`TraceInstanceHub` 放在 `Services/Trace/`，VM 只暴露既有的 `AppendBatchAsync` / `TryCompletePending` / `AddJ1939SessionEvents` / `FlushDecodedBeforeExport`。
- **禁止共享 `Entries`**：不得用「共享集合 + 切换 `ListCollectionView.Filter`」伪装多实例（§3.8 明令禁止）。
- **不得靠字符串前缀猜类型**：`trace#2` 是不透明持久化 ID，类型归属由 `ViewInstanceAllocator` 的显式映射维护，并且该映射**必须持久化**（§3.3）。
- **上限语义**：检查上限与预留 ID 是原子操作；工厂失败释放预留；恢复 `trace#4` 后新实例不得冲突；上限按**当前活动实例数**判断，不按历史最大序号（§3.3）。
- **`"trace"` 这个 ID 必须继续代表第一个实例**：停靠快照、入口基线、既有测试都依赖它。新实例才叫 `trace#2`、`trace#3`、`trace#4`。
- **本批不做每实例展示状态持久化**（§7.1 裁决 B，见下）。不得把「实例恢复了但过滤丢了」汇报成「工作区往返通过」。

## 本计划作出的四项裁决

| 决策点 | 裁决 | 理由 | 错了的代价 |
|---|---|---|---|
| §7.1 每实例过滤/高亮/MaxRows/滚动持久化 | **选 B**：显式记为工作区文件批次缺口。2c 只保证「实例存在 + 布局位置恢复」。§9.1#7 相应改为后续批 | `views[].state` 载体在全仓库不存在，`LayoutStateDto` 只有 `DockLayoutJson`。造载体等于先设计版本化工作区文件 schema，那是工作区文件批次的本职。2c 的核心价值是「多实例不串数据」，B 能把它验完整 | 用户重启后要重设过滤。属于已知、可见、可后续补齐的缺口，不是静默丢失 |
| §3.2 导出 flush 归属 | **选 B**：全局 flush 一次。`_pendingDecoded` 本就按 `TraceEntry` 引用全局存放，与实例无关；hub 在注册时把每个实例的 `FlushDecodedBeforeExport` 指向同一个 flush | 方案 A（每实例独立委托）需要 VM 知道哪些 pending 行属于自己，多一层簿记零收益。全局 flush 天然正确：一次 drain 覆盖所有实例的 pending | 若某实例的 pending 行不在全局缓冲里（不可能，pending 只由 `AppendBatchAsync` 注册），会漏解码。风险为零 |
| §3.2 扇出契约的返回类型 | `ITraceFrameSink.AppendBatchAsync` 用 **`Task`** 而非 spec 草案里的 `ValueTask` | `TraceViewModel.AppendBatchAsync` 已是 `Task`；改成 `ValueTask` 要动 20+ 调用点与全部测试，收益为零 | 与 spec 草案签名不一致，但 spec 已注明「设计名，实施时按项目命名规范调整」 |
| §3.6 Remove 的 UI 入口 | **本批补一个**：视图菜单「新建追踪」/「移除追踪」。没有入口，§9.2#5–8 一条都验不了 | §3.1 明确要求「超限时窗口菜单给出明确拒绝原因」——那条要求本身就假设有添加入口 | 若用户认为 UI 入口属其他批次，本批的 9 条进程内验收仍然成立，入口可整段删除 |
| 实例登记的恢复期一致性 | `AdoptPersistedInstances` 先 `ResetInstances()` 再登记；恢复失败回退默认骨架时同样重置 | `InitializeDockShell` 已为默认骨架登记过一批实例，而快照整棵树替换它。不重置会留下「分配器里有、树里没有」的幽灵实例，`SaveLayout` 写回盘上，下次启动被并集复活——用户移除过的实例会自己回来 | 若忘了重置，表现为「移除的 Trace 重启后自己回来」。可见、可查（`instanceTypes` 里多一条），不是数据损坏 |

## Review Focus

1. **新实例没注册到 hub** —— 目录工厂若只 `new TraceViewModel(...)` 而忘了 `hub.Register`，第二个实例界面正常打开、永远收不到帧，表格永远空。这类失败**没有异常**，只有用户看得见的空表。对应 Task 4 的 `Secondary_Id_Creates_A_Distinct_Vm_And_Registers_It`。
2. **新实例的 `SecOcBadgeResolver` 为 null** —— 主实例在 DI 工厂里赋了 `joiner.Join`，新实例若走另一条构造路径就会全行显示「离线不验」。对应 Task 4 的 `Secondary_Id_Creates_A_Distinct_Vm_And_Registers_It`（同一构造路径）。
3. **移除实例后 `DbcLoaded` 仍挂着** —— `DbcBindingFlow.BindDbc` 只有 `+=` 没有 `-=`。真正 Remove 后旧 VM 无法回收，且 DBC 重新加载时会去刷新一个已不在工作区的 VM。对应 Task 9 的 `DetachDbc_Stops_Reacting_To_Dbc_Reloads`。
4. **恢复时 `trace#2` 被 prune 掉** —— `PruneRestoredViewsOutsideCatalog` 用 `_viewRegistry.TryGet(id)` 直接按实例 ID 查目录，查不到就 `model.Close(id)`。不修则每次重启都静默丢掉第二个实例。对应 Task 7 的 `Restored_Secondary_Instance_Survives_Pruning`。
5. **上限检查与 ID 预留非原子** —— 连点两次「新建追踪」若先查后占，两个请求都看到 count=1 并都拿到 `trace#2`，第二次 `Attach` 抛「already attached」。对应 Task 2 的 `Concurrent_Allocations_Never_Return_The_Same_Id`。

---

## 文件结构

**新建**

| 文件 | 职责 |
|---|---|
| `src/PeakCan.Host.App/Services/Trace/TraceInstanceHub.cs` | 扇出中枢：帧批次 / 解码回填 / J1939 事件分发给全部已注册实例；持有全局 flush 钩子 |
| `src/PeakCan.Host.App/Services/Trace/TraceInstanceFactory.cs` | 按实例 ID 造 `TraceViewModel`：`"trace"` 返回主实例，其余新建并注册到 hub |
| `src/PeakCan.Host.App/Workspace/Docking/ViewInstanceAllocator.cs` | `instanceId → (typeId, ordinal)` 显式映射 + 上限 + 序号分配 |
| `src/PeakCan.Host.App/Workspace/Registry/InstanceTypeMap.cs` | 上述映射的持久化编解码（`layout.json` 的 `instanceTypes` 字段） |
| `tests/PeakCan.Host.App.Tests/Services/Trace/TraceInstanceHubTests.cs` | 扇出、失败隔离、解码分发、注销、flush |
| `tests/PeakCan.Host.App.Tests/Workspace/ViewInstanceAllocatorTests.cs` | 分配、上限、并发、恢复、释放 |
| `tests/PeakCan.Host.App.Tests/Workspace/InstanceTypeMapTests.cs` | 映射往返、旧文件（null）兼容 |
| `tests/PeakCan.Host.App.Tests/Views/TraceMultiInstanceTests.cs` | 真实壳里的多实例：两实例不串数据、快捷键分派、移除生命周期、恢复 |

**修改**

| 文件 | 改动 |
|---|---|
| `src/PeakCan.Host.App/Workspace/Registry/ViewDescriptor.cs` | `Func<ViewInstance> Factory` → `Func<string, ViewInstance> Factory` |
| `src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewCatalog.cs` | 工厂改签名；`trace` 注册为 `Multiple`；接受 `TraceInstanceFactory?` |
| `src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs` | 内建 `ViewInstanceAllocator`；`ResolveDescriptor` 走映射；`TryClose` 支持策略覆盖；新增 `TryAddInstance` / `ResolveTypeId` / `AdoptInstance` / `ReleaseInstance` |
| `src/PeakCan.Host.App/Services/TraceService.cs` | 依赖 `TraceInstanceHub` 取代 `TraceViewModel` |
| `src/PeakCan.Host.App/Services/DbcDecodeBackgroundService.cs` | 同上；解码后 `CompletePendingForAll`；ctor 里 `hub.SetDecodedFlush(FlushPendingDecoded)` |
| `src/PeakCan.Host.App/Composition/J1939TpSessionEventSink.cs` | 依赖 `TraceInstanceHub` 取代 `TraceViewModel` |
| `src/PeakCan.Host.App/ViewModels/TraceViewModel.cs` | 实现 `ITraceFrameSink`（方法已存在，仅加接口声明）；新增 `DetachDbc()` |
| `src/PeakCan.Host.App/ViewModels/TraceViewModel/DbcBindingFlow.cs` | `BindDbc` 配对 `DetachDbc`（`-=` 单点） |
| `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ShortcutFlow.cs` | 快捷键按活动实例分派；新增 `SetActiveTraceInstance` |
| `src/PeakCan.Host.App/Services/Ui/LayoutStateStore.cs` | `LayoutStateDto` 新增 `InstanceTypes` 字段（默认 null，向后兼容） |
| `src/PeakCan.Host.App/AppShell.xaml.cs` | 逐实例解析：prune / 并集 / 标题 / 激活 / 关闭策略 / Remove 生命周期 / 持久化映射 / 新建与移除命令 |
| `src/PeakCan.Host.App/AppShell.xaml` | 视图菜单新增「新建追踪」「移除追踪」 |
| `src/PeakCan.Host.App/Composition/AppHostBuilder/ViewModelsBatch2Flow.cs` | 注册 `TraceInstanceHub` + `TraceInstanceFactory`；主实例注册进 hub |
| `src/PeakCan.Host.App/Composition/AppHostBuilder/AppServicesFlow.cs` | `TraceService` 改取 hub |
| `src/PeakCan.Host.App/Composition/AppHostBuilder.cs` | `DbcDecodeBackgroundService` 改取 hub |
| `src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs` | `AppShell` 注入 hub 与 factory |

**既有测试的机械迁移**（工厂签名 + 服务构造）

- `tests/.../Workspace/ViewRegistryTests.cs`、`WorkspaceDockLayoutBuilderTests.cs`、`WorkspaceViewControllerTests.cs`、`Views/AppShellDockShellTests.cs`：`() => new ViewInstance(...)` → `_ => new ViewInstance(...)`。
- `tests/.../Workspace/WorkspaceDockLayoutBuilderTests.cs:46` 的 `Catalog_Registers_Trace_As_Single_Until_FanOut_Lands` 改为断言 `Multiple`（本批正是切换点，测试语义随之更新，不是删测试）。
- `tests/.../Services/TraceServiceTests.cs`、`Services/DbcDecodeBackgroundServiceTests.cs`、`Composition/J1939TpSessionEventSinkTests.cs`：`new TraceViewModel()` → `TraceInstanceHub.ForSingle(new TraceViewModel())`。

---

### Task 1: `TraceInstanceHub` 扇出中枢

**Files:**
- Create: `src/PeakCan.Host.App/Services/Trace/TraceInstanceHub.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewModel.cs`（只加接口声明）
- Test: `tests/PeakCan.Host.App.Tests/Services/Trace/TraceInstanceHubTests.cs`

**Interfaces:**
- Consumes: `TraceViewModel.AppendBatchAsync(IReadOnlyList<CanFrame>) : Task`、`TraceViewModel.TryCompletePending(TraceEntryKey, out TraceEntry?) : bool`、`TraceViewModel.AddJ1939SessionEvents(IReadOnlyList<J1939SessionEvent>)`、`TraceViewModel.FlushDecodedBeforeExport : Action?`（全部已存在）
- Produces: `TraceInstanceHub.Register(TraceViewModel)` / `Unregister(TraceViewModel)` / `Instances : IReadOnlyList<TraceViewModel>` / `AppendBatchAsync(IReadOnlyList<CanFrame>) : Task` / `CompletePendingForAll(TraceEntryKey, Action<TraceEntry>)` / `AddJ1939SessionEvents(IReadOnlyList<J1939SessionEvent>)` / `SetDecodedFlush(Action)` / `static ForSingle(TraceViewModel, ILogger<TraceInstanceHub>?) : TraceInstanceHub`

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core.J1939;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Trace;

/// <summary>
/// 2c 扇出契约（子 spec §3.2）：一条采集流分发给全部实例，单个实例失败不中断其余。
/// </summary>
public sealed class TraceInstanceHubTests
{
    private static CanFrame Frame(uint id)
        => new(new CanId(id, FrameFormat.Standard), new byte[] { 0x01 },
               FrameFlags.None, new ChannelId(0x51),
               Timestamp.FromMicroseconds(1_000_000UL));

    /// <summary>测试替身：只记 AppendBatchAsync 收到的批次，并可选抛异常。</summary>
    private sealed class RecordingSink : ITraceFrameSink
    {
        public List<IReadOnlyList<CanFrame>> Batches { get; } = new();
        public bool Throw { get; init; }

        public Task AppendBatchAsync(IReadOnlyList<CanFrame> frames)
        {
            if (Throw) throw new InvalidOperationException("boom");
            Batches.Add(frames);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Two_Sinks_Receive_The_Same_Batch()
    {
        var a = new RecordingSink();
        var b = new RecordingSink();
        var hub = new TraceInstanceHub(NullLogger<TraceInstanceHub>.Instance);
        hub.RegisterSink(a);
        hub.RegisterSink(b);

        await hub.AppendBatchAsync(new[] { Frame(0x100), Frame(0x200) });

        a.Batches.Should().ContainSingle().Which.Should().HaveCount(2);
        b.Batches.Should().ContainSingle().Which.Should().HaveCount(2);
    }

    [Fact]
    public async Task One_Sink_Throwing_Does_Not_Stop_The_Others()
    {
        var bad = new RecordingSink { Throw = true };
        var good = new RecordingSink();
        var hub = new TraceInstanceHub(NullLogger<TraceInstanceHub>.Instance);
        hub.RegisterSink(bad);
        hub.RegisterSink(good);

        var act = async () => await hub.AppendBatchAsync(new[] { Frame(0x100) });

        await act.Should().NotThrowAsync("单个实例故障不得中断采集");
        good.Batches.Should().ContainSingle("坏实例之后的实例仍必须收到批次");
    }

    [Fact]
    public void Unregister_Stops_Delivery_To_That_Instance()
    {
        var hub = new TraceInstanceHub(NullLogger<TraceInstanceHub>.Instance);
        var vm = new TraceViewModel();
        hub.Register(vm);

        hub.Unregister(vm);

        hub.Instances.Should().BeEmpty();
    }

    [Fact]
    public void Register_Wires_The_Global_Decoded_Flush()
    {
        var flushes = 0;
        var hub = new TraceInstanceHub(NullLogger<TraceInstanceHub>.Instance);
        hub.SetDecodedFlush(() => flushes++);

        var vm = new TraceViewModel();
        hub.Register(vm);
        vm.FlushDecodedBeforeExport!.Invoke();

        flushes.Should().Be(1, "导出前的 flush 是全局的（§3.2 方案 B）");
    }
}
```

`ITraceFrameSink` 需要一个测试用的登记入口。把 `RegisterSink(ITraceFrameSink)` 做成 `internal`（不是 `private`，也不是 `ForTest` 命名）——生产走 `Register(TraceViewModel)`，测试替身走 `RegisterSink`。`App.Tests` 已通过 `InternalsVisibleTo` 可见。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceInstanceHubTests"`
Expected: 编译失败 —— `ITraceFrameSink` / `TraceInstanceHub` 不存在。

- [ ] **Step 3: 写最小实现**

`src/PeakCan.Host.App/Services/Trace/TraceInstanceHub.cs`：

```csharp
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core.J1939;

namespace PeakCan.Host.App.Services.Trace;

/// <summary>
/// 单个 Trace 实例接收帧批次的契约（子 spec §3.2「扇出契约」）。
/// <para>
/// spec 草案写 <c>ValueTask</c>；实际用 <see cref="Task"/>——<see cref="TraceViewModel.AppendBatchAsync"/>
/// 已是 <c>Task</c>，换 <c>ValueTask</c> 要动 20+ 调用点且零收益（spec 已注明签名可按项目规范调整）。
/// </para>
/// </summary>
public interface ITraceFrameSink
{
    Task AppendBatchAsync(IReadOnlyList<CanFrame> frames);
}

/// <summary>
/// Trace 多实例扇出中枢（子 spec §3.2）。采集流是应用级单例，实例是工作区级的；
/// 本类把一条采集流分发给全部已注册实例。
/// <para>
/// <b>注册/注销与实例生命周期绑定</b>：Hide 不注销，Remove 才注销（§3.6）。
/// </para>
/// <para>
/// <b>失败隔离</b>：单个实例抛异常只记录并继续广播其余实例——一个坏实例不得中断采集。
/// 这不是吞异常：每次失败都经 <see cref="ILogger"/> 留下记录。
/// </para>
/// </summary>
public sealed partial class TraceInstanceHub
{
    private readonly List<ITraceFrameSink> _sinks = new();
    private readonly List<TraceViewModel> _instances = new();
    private readonly object _gate = new();
    private readonly ILogger<TraceInstanceHub> _logger;
    private Action? _flushDecoded;

    public TraceInstanceHub(ILogger<TraceInstanceHub>? logger = null)
        => _logger = logger ?? NullLogger<TraceInstanceHub>.Instance;

    /// <summary>测试与单实例调用点用：只含一个实例的 hub。</summary>
    public static TraceInstanceHub ForSingle(TraceViewModel vm, ILogger<TraceInstanceHub>? logger = null)
    {
        var hub = new TraceInstanceHub(logger);
        hub.Register(vm);
        return hub;
    }

    /// <summary>当前注册实例的快照（按注册顺序）。</summary>
    public IReadOnlyList<TraceViewModel> Instances
    {
        get { lock (_gate) return _instances.ToArray(); }
    }

    /// <summary>
    /// 解码回填的全局 flush（§3.2「导出 flush 的归属」方案 B）。
    /// <para>
    /// <c>DbcDecodeBackgroundService._pendingDecoded</c> 按 <see cref="TraceEntry"/> 引用全局存放，
    /// 与实例无关；一次 flush 覆盖全部实例的 pending，因此不需要每实例独立委托。
    /// </para>
    /// </summary>
    public void SetDecodedFlush(Action flush) => _flushDecoded = flush ?? throw new ArgumentNullException(nameof(flush));

    public void Register(TraceViewModel vm)
    {
        ArgumentNullException.ThrowIfNull(vm);
        RegisterSink(vm);
        lock (_gate)
        {
            if (_instances.Contains(vm)) return;
            _instances.Add(vm);
        }
        // 导出前 flush 是全局的：每个实例都指向同一个缓冲。
        vm.FlushDecodedBeforeExport = () => _flushDecoded?.Invoke();
    }

    /// <summary>只登记帧接收端（测试用；生产走 <see cref="Register"/>）。</summary>
    internal void RegisterSink(ITraceFrameSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        lock (_gate)
        {
            if (!_sinks.Contains(sink)) _sinks.Add(sink);
        }
    }

    public void Unregister(TraceViewModel vm)
    {
        lock (_gate)
        {
            _instances.Remove(vm);
            _sinks.Remove(vm);
        }
    }

    /// <summary>把一批帧分发给全部实例。单个实例抛异常只记录，不中断其余。</summary>
    public async Task AppendBatchAsync(IReadOnlyList<CanFrame> frames)
    {
        ITraceFrameSink[] sinks;
        lock (_gate) sinks = _sinks.ToArray();

        foreach (var sink in sinks)
        {
            try
            {
                await sink.AppendBatchAsync(frames).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogFanOutFailed(_logger, ex);
            }
        }
    }

    /// <summary>
    /// 解码一次、分发多次（§3.2）：对每个实例的 pending 表各出列一行，交给
    /// <paramref name="onCompleted"/>。解码文本由调用方算好一次后复用，不重复解码。
    /// </summary>
    public void CompletePendingForAll(TraceEntryKey key, Action<TraceEntry> onCompleted)
    {
        ArgumentNullException.ThrowIfNull(onCompleted);
        TraceViewModel[] instances;
        lock (_gate) instances = _instances.ToArray();

        foreach (var vm in instances)
        {
            if (vm.TryCompletePending(key, out var entry) && entry is not null)
                onCompleted(entry);
        }
    }

    /// <summary>J1939 会话事件分发给全部实例。单个实例抛异常只记录。</summary>
    public void AddJ1939SessionEvents(IReadOnlyList<J1939SessionEvent> batch)
    {
        TraceViewModel[] instances;
        lock (_gate) instances = _instances.ToArray();

        foreach (var vm in instances)
        {
            try
            {
                vm.AddJ1939SessionEvents(batch);
            }
            catch (Exception ex)
            {
                LogFanOutFailed(_logger, ex);
            }
        }
    }

    [LoggerMessage(EventId = 9401, Level = LogLevel.Error,
        Message = "Trace fan-out to one instance failed; remaining instances continue")]
    private static partial void LogFanOutFailed(ILogger logger, Exception ex);
}
```

`TraceViewModel` 加接口声明（`src/PeakCan.Host.App/ViewModels/TraceViewModel.cs`）：

```csharp
public sealed partial class TraceViewModel : ObservableObject, PeakCan.Host.App.Services.Trace.ITraceFrameSink
```

`AppendBatchAsync` 的签名已与接口一致（`public Task AppendBatchAsync(IReadOnlyList<CanFrame> batch)`），无需改动方法体。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceInstanceHubTests"`
Expected: PASS 4/4。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Services/Trace/TraceInstanceHub.cs src/PeakCan.Host.App/ViewModels/TraceViewModel.cs tests/PeakCan.Host.App.Tests/Services/Trace/TraceInstanceHubTests.cs
git commit -m "feat(trace): add the instance hub that fans one capture stream out to every trace instance (2c)"
```

---

### Task 2: `ViewInstanceAllocator` 实例 ID 分配

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Docking/ViewInstanceAllocator.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/ViewInstanceAllocatorTests.cs`

**Interfaces:**
- Consumes: `ViewInstancePolicy`（`Workspace/Registry/ViewDescriptor.cs`，已存在）
- Produces: `InstanceAllocation(string InstanceId, string ViewTypeId, int Ordinal)`；`ViewInstanceAllocator.TryAllocate(string viewTypeId, ViewInstancePolicy policy, int maxInstances, out InstanceAllocation, out string? rejection) : bool` / `Adopt(string instanceId, string viewTypeId, int ordinal)` / `Release(string instanceId)` / `TryResolve(string instanceId, out InstanceAllocation) : bool` / `LiveCount(string viewTypeId) : int`

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Registry;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// 2c 实例 ID 分配（子 spec §3.3）：单实例返回类型 ID 本身；多实例返回
/// <c>trace</c> / <c>trace#2</c>…；上限按**当前活动实例数**判断，不按历史最大序号。
/// </summary>
public sealed class ViewInstanceAllocatorTests
{
    private static bool Alloc(ViewInstanceAllocator a, string type, out InstanceAllocation alloc, out string? rejection)
        => a.TryAllocate(type, ViewInstancePolicy.Multiple, ViewInstanceAllocator.DefaultMaxInstances, out alloc, out rejection);

    [Fact]
    public void First_Multiple_Instance_Uses_The_Bare_Type_Id()
    {
        var a = new ViewInstanceAllocator();

        Alloc(a, "trace", out var alloc, out _).Should().BeTrue();

        alloc.InstanceId.Should().Be("trace", "第一个实例必须叫 trace——停靠快照与入口基线都依赖这个 ID");
        alloc.Ordinal.Should().Be(1);
    }

    [Fact]
    public void Subsequent_Instances_Get_Numbered_Ids()
    {
        var a = new ViewInstanceAllocator();
        Alloc(a, "trace", out _, out _);
        Alloc(a, "trace", out var second, out _);
        Alloc(a, "trace", out var third, out _);

        second.InstanceId.Should().Be("trace#2");
        second.Ordinal.Should().Be(2);
        third.InstanceId.Should().Be("trace#3");
        third.Ordinal.Should().Be(3);
    }

    [Fact]
    public void Fifth_Instance_Is_Rejected_With_A_Reason()
    {
        var a = new ViewInstanceAllocator();
        for (var i = 0; i < 4; i++) Alloc(a, "trace", out _, out _);

        var ok = Alloc(a, "trace", out _, out var rejection);

        ok.Should().BeFalse();
        rejection.Should().Contain("4", "拒绝原因要能直接显示给用户，说明上限是几");
        a.LiveCount("trace").Should().Be(4, "拒绝不得占名额");
    }

    [Fact]
    public void Releasing_Frees_A_Slot_But_Does_Not_Rewind_The_Sequence()
    {
        var a = new ViewInstanceAllocator();
        Alloc(a, "trace", out _, out _);
        Alloc(a, "trace", out var second, out _);
        a.Release(second.InstanceId);

        Alloc(a, "trace", out var next, out _).Should().BeTrue();

        next.InstanceId.Should().Be("trace#3", "序号不回退，避免与已恢复的 id 冲突");
        a.LiveCount("trace").Should().Be(2);
    }

    [Fact]
    public void Adopted_Instance_Does_Not_Collide_With_New_Allocations()
    {
        var a = new ViewInstanceAllocator();
        a.Adopt("trace#4", "trace", 4);
        a.Adopt("trace", "trace", 1);

        Alloc(a, "trace", out var next, out _).Should().BeTrue();

        next.InstanceId.Should().Be("trace#5", "恢复 trace#4 之后新实例不得分到冲突 ID");
        a.LiveCount("trace").Should().Be(3);
    }

    [Fact]
    public void Single_Instance_Views_Allocate_Idempotently()
    {
        var a = new ViewInstanceAllocator();

        a.TryAllocate("dbc", ViewInstancePolicy.Single, 4, out var first, out _).Should().BeTrue();
        a.TryAllocate("dbc", ViewInstancePolicy.Single, 4, out var again, out _).Should().BeTrue();

        first.InstanceId.Should().Be("dbc");
        again.InstanceId.Should().Be("dbc");
        a.LiveCount("dbc").Should().Be(1);
    }

    [Fact]
    public void Concurrent_Allocations_Never_Return_The_Same_Id()
    {
        var a = new ViewInstanceAllocator();
        var results = new System.Collections.Concurrent.ConcurrentBag<string>();

        Parallel.For(0, 8, _ =>
        {
            if (a.TryAllocate("trace", ViewInstancePolicy.Multiple, 100, out var alloc, out _))
                results.Add(alloc.InstanceId);
        });

        results.Should().OnlyHaveUniqueItems("检查上限与预留 ID 必须是原子操作（§3.3）");
        results.Should().HaveCount(8);
    }

    [Fact]
    public void Resolve_Maps_Instance_Id_Back_To_Its_Type()
    {
        var a = new ViewInstanceAllocator();
        Alloc(a, "trace", out _, out _);
        Alloc(a, "trace", out var second, out _);

        a.TryResolve(second.InstanceId, out var alloc).Should().BeTrue();
        alloc.ViewTypeId.Should().Be("trace");
        alloc.Ordinal.Should().Be(2);
        a.TryResolve("nope", out _).Should().BeFalse();
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ViewInstanceAllocatorTests"`
Expected: 编译失败 —— `ViewInstanceAllocator` / `InstanceAllocation` 不存在。

- [ ] **Step 3: 写最小实现**

`src/PeakCan.Host.App/Workspace/Docking/ViewInstanceAllocator.cs`：

```csharp
using PeakCan.Host.App.Workspace.Registry;

namespace PeakCan.Host.App.Workspace.Docking;

/// <summary>一次分配的结果。<see cref="Ordinal"/> 用于标题（「追踪 2」）。</summary>
public sealed record InstanceAllocation(string InstanceId, string ViewTypeId, int Ordinal);

/// <summary>
/// 视图实例 ID 分配与类型归属（子 spec §3.3）。
/// <para>
/// <b>为什么不靠字符串前缀猜类型</b>：<c>trace#2</c> 是不透明持久化 ID。类型归属由本类
/// 的显式映射维护，且该映射经 <c>layout.json</c> 持久化（见 <c>InstanceTypeMap</c>）。
/// 靠 <c>id.StartsWith("trace")</c> 猜会让「以后新增一个叫 trace-foo 的视图」静默串类型。
/// </para>
/// <para>
/// <b>上限语义</b>：按**当前活动实例数**判断，不按历史最大序号；序号单调递增不回退，
/// 避免与恢复出来的 <c>trace#4</c> 冲突。检查与预留同一把锁，是原子操作。
/// </para>
/// </summary>
public sealed class ViewInstanceAllocator
{
    public const int DefaultMaxInstances = 4;

    private readonly Dictionary<string, InstanceAllocation> _byInstanceId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _liveCount = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _nextOrdinal = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>按实例 ID 反查类型归属与序号。</summary>
    public bool TryResolve(string instanceId, out InstanceAllocation allocation)
        => _byInstanceId.TryGetValue(instanceId, out allocation!);

    /// <summary>某个类型的当前活动实例数。</summary>
    public int LiveCount(string viewTypeId)
        => _liveCount.TryGetValue(viewTypeId, out var c) ? c : 0;

    /// <summary>
    /// 申请一个实例 ID。失败时 <paramref name="rejection"/> 是可直接显示给用户的原因。
    /// </summary>
    public bool TryAllocate(
        string viewTypeId,
        ViewInstancePolicy policy,
        int maxInstances,
        out InstanceAllocation allocation,
        out string? rejection)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(viewTypeId);
        lock (_gate)
        {
            rejection = null;

            if (policy == ViewInstancePolicy.Single)
            {
                // 单实例：ID 就是类型 ID，重复申请是幂等的（§5.1 约定）。
                if (!_byInstanceId.TryGetValue(viewTypeId, out allocation!))
                {
                    allocation = new InstanceAllocation(viewTypeId, viewTypeId, 1);
                    _byInstanceId[viewTypeId] = allocation;
                    _liveCount[viewTypeId] = 1;
                    _nextOrdinal[viewTypeId] = 2;
                }
                return true;
            }

            var live = _liveCount.TryGetValue(viewTypeId, out var c) ? c : 0;
            if (live >= maxInstances)
            {
                allocation = null!;
                rejection = $"「{viewTypeId}」最多 {maxInstances} 个实例，已达上限；请先移除一个再新建";
                return false;
            }

            var ordinal = _nextOrdinal.TryGetValue(viewTypeId, out var n) ? n : 1;
            var instanceId = ordinal == 1 ? viewTypeId : $"{viewTypeId}#{ordinal}";
            // 恢复出来的实例可能已经占用这个 id（Adopt 走的是同一条登记路径）。
            while (_byInstanceId.ContainsKey(instanceId))
            {
                ordinal++;
                instanceId = $"{viewTypeId}#{ordinal}";
            }

            allocation = new InstanceAllocation(instanceId, viewTypeId, ordinal);
            _byInstanceId[instanceId] = allocation;
            _liveCount[viewTypeId] = live + 1;
            _nextOrdinal[viewTypeId] = ordinal + 1;
            return true;
        }
    }

    /// <summary>恢复路径：登记一个已存在的实例，不额外占序号。</summary>
    public void Adopt(string instanceId, string viewTypeId, int ordinal)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(viewTypeId);
        lock (_gate)
        {
            if (_byInstanceId.ContainsKey(instanceId)) return;
            _byInstanceId[instanceId] = new InstanceAllocation(instanceId, viewTypeId, ordinal);
            _liveCount[viewTypeId] = (_liveCount.TryGetValue(viewTypeId, out var c) ? c : 0) + 1;
            if (!_nextOrdinal.TryGetValue(viewTypeId, out var n) || n <= ordinal)
                _nextOrdinal[viewTypeId] = ordinal + 1;
        }
    }

    /// <summary>实例被移除：释放名额，但不回退序号。</summary>
    public void Release(string instanceId)
    {
        lock (_gate)
        {
            if (!_byInstanceId.Remove(instanceId, out var allocation)) return;
            if (_liveCount.TryGetValue(allocation.ViewTypeId, out var c) && c > 0)
                _liveCount[allocation.ViewTypeId] = c - 1;
        }
    }

    /// <summary>
    /// 清空全部登记（恢复快照前调用）。
    /// <para>
    /// <c>InitializeDockShell</c> 会先为默认骨架登记一批实例，而快照随后整棵树替换它。
    /// 不清空就会留下「分配器里有、树里没有」的幽灵实例，保存时写回盘上、下次启动被并集复活。
    /// </para>
    /// </summary>
    public void Reset()
    {
        lock (_gate)
        {
            _byInstanceId.Clear();
            _liveCount.Clear();
            _nextOrdinal.Clear();
        }
    }
}
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ViewInstanceAllocatorTests"`
Expected: PASS 8/8。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Docking/ViewInstanceAllocator.cs tests/PeakCan.Host.App.Tests/Workspace/ViewInstanceAllocatorTests.cs
git commit -m "feat(workspace): allocate opaque trace instance ids with an explicit type map (2c)"
```

---

### Task 3: 工厂签名改为按实例 ID 构造 + 控制器按映射解析

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Registry/ViewDescriptor.cs:49`
- Modify: `src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewCatalog.cs`（工厂签名；`trace` 改 `Multiple`）
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceViewControllerTests.cs`（追加用例 + 机械迁移）
- 机械迁移：`tests/.../Workspace/ViewRegistryTests.cs`、`WorkspaceDockLayoutBuilderTests.cs`、`Views/AppShellDockShellTests.cs`

**Interfaces:**
- Consumes: `ViewInstanceAllocator`（Task 2）
- Produces: `ViewDescriptor.Factory : Func<string, ViewInstance>`；`WorkspaceViewController.TryAddInstance(string viewTypeId, out string instanceId, out string? rejection) : bool`；`WorkspaceViewController.ResolveTypeId(string instanceId) : string?`；`WorkspaceViewController.AdoptInstance(string instanceId, string viewTypeId, int ordinal)`；`WorkspaceViewController.ReleaseInstance(string instanceId)`；`WorkspaceViewController.TryClose(string viewInstanceId, Func<ViewClosePolicy,bool> confirm, ViewClosePolicy? policyOverride = null) : bool`；`WorkspaceViewController.Allocations : IReadOnlyList<InstanceAllocation>`

- [ ] **Step 1: 写失败测试**

追加到 `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceViewControllerTests.cs`：

```csharp
/// <summary>
/// 2c：多实例目录的工厂必须拿到实例 ID，控制器必须能按映射把 trace#2 解析回 trace。
/// </summary>
[Fact]
public void Multiple_Instance_Factory_Receives_The_Instance_Id()
{
    var registry = new WorkspaceViewRegistry();
    var seen = new List<string>();
    registry.Register(new ViewDescriptor(
        "trace", "追踪", "main", ViewCapability.None,
        ViewInstancePolicy.Multiple, DefaultPlacement.Docked,
        id => { seen.Add(id); return new ViewInstance(new object(), new object()); }));

    var host = new InMemoryWorkspaceDockHost();
    var controller = new WorkspaceViewController(registry, host, _ => ViewClosePolicy.Hide(), () => { });

    controller.TryAddInstance("trace", out var first, out _).Should().BeTrue();
    controller.TryAddInstance("trace", out var second, out _).Should().BeTrue();

    first.Should().Be("trace");
    second.Should().Be("trace#2");

    controller.Materialize(first);
    controller.Materialize(second);

    seen.Should().Equal("trace", "trace#2", "工厂按实例 ID 构造，不能只给一个无参工厂");
    controller.ResolveTypeId("trace#2").Should().Be("trace");
}

[Fact]
public void Fifth_Instance_Is_Rejected_And_Does_Not_Consume_A_Slot()
{
    var registry = new WorkspaceViewRegistry();
    registry.Register(new ViewDescriptor(
        "trace", "追踪", "main", ViewCapability.None,
        ViewInstancePolicy.Multiple, DefaultPlacement.Docked,
        _ => new ViewInstance(new object(), new object())));

    var controller = new WorkspaceViewController(
        registry, new InMemoryWorkspaceDockHost(), _ => ViewClosePolicy.Hide(), () => { });

    for (var i = 0; i < 4; i++)
        controller.TryAddInstance("trace", out _, out _).Should().BeTrue();

    controller.TryAddInstance("trace", out _, out var rejection).Should().BeFalse();
    rejection.Should().Contain("4");
    controller.Allocations.Count(a => a.ViewTypeId == "trace").Should().Be(4);
}

[Fact]
public void Factory_Failure_Releases_The_Reserved_Slot()
{
    var registry = new WorkspaceViewRegistry();
    var calls = 0;
    registry.Register(new ViewDescriptor(
        "trace", "追踪", "main", ViewCapability.None,
        ViewInstancePolicy.Multiple, DefaultPlacement.Docked,
        _ =>
        {
            calls++;
            if (calls == 2) throw new InvalidOperationException("boom");
            return new ViewInstance(new object(), new object());
        }));

    var controller = new WorkspaceViewController(
        registry, new InMemoryWorkspaceDockHost(), _ => ViewClosePolicy.Hide(), () => { });

    controller.TryAddInstance("trace", out _, out _).Should().BeTrue();
    var act = () => controller.Materialize("trace#2");
    act.Should().Throw<InvalidOperationException>();

    controller.Allocations.Count(a => a.ViewTypeId == "trace")
        .Should().Be(1, "工厂失败后必须释放预留，不占名额（§3.3）");
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceViewControllerTests"`
Expected: 编译失败 —— `TryAddInstance` / `ResolveTypeId` / `Allocations` 不存在；工厂签名不匹配。

- [ ] **Step 3: 改签名 + 实现**

`ViewDescriptor.cs`：

```csharp
public sealed record ViewDescriptor(
    string ViewTypeId,
    string Title,
    string Category,
    ViewCapability Capabilities,
    ViewInstancePolicy InstancePolicy,
    DefaultPlacement DefaultPlacement,
    // 2c：工厂接收实例 ID——多实例视图必须按 ID 建各自的 ViewModel（§3.3）。
    Func<string, ViewInstance> Factory,
    int MenuOrder = 0);
```

`WorkspaceViewController.cs` 关键改动：

```csharp
private readonly ViewInstanceAllocator _allocator = new();

/// <summary>当前已登记的实例分配（标题、持久化映射都从这里取）。</summary>
public IReadOnlyList<InstanceAllocation> Allocations => _allocator.Snapshot();

/// <summary>
/// 2c：申请一个新实例并登记。失败时 <paramref name="rejection"/> 可直接显示给用户。
/// 这里只分配 ID，不建视图——建视图仍走 <see cref="Materialize"/>。
/// </summary>
public bool TryAddInstance(string viewTypeId, out string instanceId, out string? rejection)
{
    instanceId = "";
    if (_registry.TryGet(viewTypeId, out var descriptor) && descriptor is not null)
    {
        if (!_allocator.TryAllocate(viewTypeId, descriptor.InstancePolicy,
                ViewInstanceAllocator.DefaultMaxInstances, out var alloc, out rejection))
            return false;
        instanceId = alloc.InstanceId;
        return true;
    }
    rejection = $"未登记的视图类型「{viewTypeId}」，目录是唯一入口来源";
    return false;
}

/// <summary>按实例 ID 解析类型 ID；解析不出返回 null（未知实例不得创建）。</summary>
public string? ResolveTypeId(string instanceId)
{
    if (_allocator.TryResolve(instanceId, out var alloc)) return alloc.ViewTypeId;
    // §5.1 约定：单实例视图的实例 ID 等于类型 ID。这是显式约定，不是前缀猜测。
    return _registry.TryGet(instanceId, out _) ? instanceId : null;
}

/// <summary>恢复路径：登记快照里已存在的实例。</summary>
public void AdoptInstance(string instanceId, string viewTypeId, int ordinal)
    => _allocator.Adopt(instanceId, viewTypeId, ordinal);

/// <summary>实例被移除：释放名额。</summary>
public void ReleaseInstance(string instanceId) => _allocator.Release(instanceId);

/// <summary>
/// 清空全部实例登记（恢复快照前用）。默认骨架的登记描述的是「默认布局」，
/// 快照整棵树替换后那些登记就失效了；留着会让保存写回幽灵实例（Task 7）。
/// </summary>
public void ResetInstances() => _allocator.Reset();
```

`Materialize` 的改动：

```csharp
var descriptor = ResolveDescriptor(viewInstanceId);
EnsureAllocated(viewInstanceId, descriptor);
try
{
    var instance = descriptor.Factory(viewInstanceId);
    _host.Attach(viewInstanceId, instance.View, instance.ViewModel);
    ...
}
```

```csharp
/// <summary>保证实例在分配器里有登记（单实例视图首次物化时补登记）。</summary>
private void EnsureAllocated(string viewInstanceId, ViewDescriptor descriptor)
{
    if (_allocator.TryResolve(viewInstanceId, out _)) return;
    _allocator.Adopt(viewInstanceId, descriptor.ViewTypeId, ordinal: 1);
}

private ViewDescriptor ResolveDescriptor(string viewInstanceId)
{
    if (_allocator.TryResolve(viewInstanceId, out var alloc)
        && _registry.TryGet(alloc.ViewTypeId, out var mapped) && mapped is not null)
    {
        return mapped;
    }

    // 单实例视图：实例 ID 就是类型 ID（§5.1）。
    if (_registry.TryGet(viewInstanceId, out var direct) && direct is not null) return direct;

    throw new InvalidOperationException(
        $"view instance '{viewInstanceId}' has no matching view type in the registry; " +
        "目录是唯一入口来源，未登记的视图不得创建（§4.1）");
}
```

`TryClose` 增加策略覆盖（2c 的「移除」命令用）：

```csharp
public bool TryClose(string viewInstanceId, Func<ViewClosePolicy, bool> confirm, ViewClosePolicy? policyOverride = null)
{
    ...
    var policy = policyOverride ?? _closePolicyResolver(viewInstanceId);
    ...
    // Remove 分支成功后：
    _allocator.Release(viewInstanceId);
    ViewInstanceRemoved?.Invoke(viewInstanceId);
}
```

（`Hide` 分支不释放——隐藏的实例还能唤回。）

`ViewInstanceAllocator` 补 `Snapshot()`：

```csharp
/// <summary>当前全部登记的只读快照（持久化与标题用）。</summary>
public IReadOnlyList<InstanceAllocation> Snapshot()
{
    lock (_gate) return _byInstanceId.Values.OrderBy(a => a.ViewTypeId, StringComparer.Ordinal)
                                            .ThenBy(a => a.Ordinal).ToArray();
}
```

`WorkspaceViewCatalog.cs` 工厂改签名并切 `Multiple`：

```csharp
registry.Register(new ViewDescriptor(
    "trace", "追踪", WorkspaceDockLayoutBuilder.MainCategory,
    ViewCapability.Online | ViewCapability.ReadOnly,
    // 2c：扇出（TraceInstanceHub）已落地，多实例不再是假实现（子 spec §3.1）。
    ViewInstancePolicy.Multiple, DefaultPlacement.Docked,
    instanceId => traceFactory.Create(instanceId),
    MenuOrder: 10));
```

`Build` 签名：

```csharp
public static WorkspaceViewRegistry Build(
    AppShellViewModel shell, TraceInstanceFactory? traceFactory = null)
{
    ...
    var factory = traceFactory ?? TraceInstanceFactory.PrimaryOnly(shell.TraceViewModel);
    ...
}
```

其余视图的工厂全部由 `() => ...` 改为 `_ => ...`。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceViewControllerTests|FullyQualifiedName~ViewRegistryTests|FullyQualifiedName~WorkspaceDockLayoutBuilderTests"`
Expected: PASS（含 3 条新用例）。`WorkspaceDockLayoutBuilderTests` 里原 `Catalog_Registers_Trace_As_Single_Until_FanOut_Lands` 必须同步改为：

```csharp
[Fact]
public void Catalog_Registers_Trace_As_Multiple_Now_That_FanOut_Lands()
{
    // 2c：扇出（TraceInstanceHub）已落地，注册 Multiple 不再是假实现。
    var shell = AppShellViewModelTests.NewVm();
    var registry = WorkspaceViewCatalog.Build(shell);

    registry.TryGet("trace", out var trace).Should().BeTrue();
    trace!.InstancePolicy.Should().Be(ViewInstancePolicy.Multiple);
}
```

- [ ] **Step 5: Commit**

```bash
git add -A src/PeakCan.Host.App/Workspace tests/PeakCan.Host.App.Tests/Workspace
git commit -m "feat(workspace): pass the instance id to view factories and resolve types through the allocator (2c)"
```

---

### Task 4: `TraceInstanceFactory` + 扇出接线

**Files:**
- Create: `src/PeakCan.Host.App/Services/Trace/TraceInstanceFactory.cs`
- Modify: `src/PeakCan.Host.App/Services/TraceService.cs`
- Modify: `src/PeakCan.Host.App/Services/DbcDecodeBackgroundService.cs`
- Modify: `src/PeakCan.Host.App/Composition/J1939TpSessionEventSink.cs`
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/ViewModelsBatch2Flow.cs`
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/AppServicesFlow.cs`
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Trace/TraceInstanceFactoryTests.cs`（新建）

**Interfaces:**
- Consumes: `TraceInstanceHub`（Task 1）、`DbcService`、`SecOcBadgeJoiner`
- Produces: `TraceInstanceFactory.Create(string instanceId) : TraceViewModel`；`TraceInstanceFactory.PrimaryOnly(TraceViewModel) : TraceInstanceFactory`；`TraceService(TraceInstanceHub, ILogger<TraceService>?, ITimerFactory)`；`DbcDecodeBackgroundService(DbcService, SignalViewModel, TraceInstanceHub, LiveFrameSlot, ILogger<...>)`；`J1939TpSessionEventSink(J1939TpLayer, TraceInstanceHub, ILogger<...>?, ITimerFactory?)`

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Trace;

/// <summary>
/// 2c：每个实例必须拿到自己的 VM，并且**自动注册进扇出中枢**——
/// 漏注册的失败形态是「界面打开、永远空表」，没有任何异常提示。
/// </summary>
public sealed class TraceInstanceFactoryTests
{
    private static TraceInstanceFactory NewFactory(TraceInstanceHub hub, TraceViewModel primary)
        => new(new DbcService(NullLogger<DbcService>.Instance), secOcJoiner: null, hub, primary);

    [Fact]
    public void Base_Id_Returns_The_Shells_Primary_Instance()
    {
        var primary = new TraceViewModel();
        var hub = new TraceInstanceHub();
        var factory = NewFactory(hub, primary);

        factory.Create("trace").Should().BeSameAs(primary,
            "第一个实例必须复用 AppShell 注入的主 VM（§5.3 不得重建实例）");
    }

    [Fact]
    public void Secondary_Id_Creates_A_Distinct_Vm_And_Registers_It()
    {
        var primary = new TraceViewModel();
        var hub = new TraceInstanceHub();
        var factory = NewFactory(hub, primary);
        hub.Register(primary);

        var second = factory.Create("trace#2");

        second.Should().NotBeSameAs(primary);
        hub.Instances.Should().Contain(second, "新实例必须自动进扇出中枢，否则永远收不到帧");
    }

    [Fact]
    public void Secondary_Instance_Gets_A_Fresh_Empty_Buffer()
    {
        var primary = new TraceViewModel();
        var hub = new TraceInstanceHub();
        var factory = NewFactory(hub, primary);

        var second = factory.Create("trace#2");

        second.Entries.Should().BeEmpty();
        second.MaxRows.Should().Be(5_000, "每实例独立的默认上限");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceInstanceFactoryTests"`
Expected: 编译失败 —— `TraceInstanceFactory` 不存在。

- [ ] **Step 3: 写实现**

`src/PeakCan.Host.App/Services/Trace/TraceInstanceFactory.cs`：

```csharp
using PeakCan.Host.App.Services.SecOc;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Services.Trace;

/// <summary>
/// 按实例 ID 造 <see cref="TraceViewModel"/>（子 spec §3.2「DI 单例」与 §3.3「工厂签名」）。
/// <para>
/// <b>第一个实例复用 AppShell 注入的主 VM</b>（ID 就是 <c>"trace"</c>）——停靠快照、
/// 入口基线与既有测试都依赖它，且 §5.3 要求移动/重建不得换 VM 实例。
/// 其余实例各建一份，并**自动注册进 <see cref="TraceInstanceHub"/>**：漏注册的失败形态是
/// 「界面正常打开、表格永远空」，没有异常可抓，只能靠这条注册保证。
/// </para>
/// </summary>
public sealed class TraceInstanceFactory
{
    private readonly DbcService? _dbc;
    private readonly SecOcBadgeJoiner? _secOcJoiner;
    private readonly TraceInstanceHub _hub;
    private readonly TraceViewModel _primary;

    public TraceInstanceFactory(
        DbcService dbc, SecOcBadgeJoiner? secOcJoiner, TraceInstanceHub hub, TraceViewModel primary)
    {
        _dbc = dbc ?? throw new ArgumentNullException(nameof(dbc));
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        _primary = primary ?? throw new ArgumentNullException(nameof(primary));
        _secOcJoiner = secOcJoiner;
    }

    /// <summary>
    /// 只支持主实例的退化工厂：给不测多实例的既有调用点用（<c>WorkspaceViewCatalog.Build(shell)</c>）。
    /// 申请 <c>trace#2</c> 时**显式抛错**，不静默返回主实例——那会让两个视图共享一个行缓冲，
    /// 而界面看起来完全正常（假多实例，与总 spec §5.1 的 A2 缺陷同类）。
    /// </summary>
    public static TraceInstanceFactory PrimaryOnly(TraceViewModel primary) => new(primary);

    private readonly bool _primaryOnly;

    /// <summary>退化构造：只服务主实例，申请第二个实例直接抛错。</summary>
    private TraceInstanceFactory(TraceViewModel primary)
    {
        _primary = primary ?? throw new ArgumentNullException(nameof(primary));
        _hub = new TraceInstanceHub();
        _dbc = null;
        _secOcJoiner = null;
        _primaryOnly = true;
    }

    public TraceViewModel Create(string instanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        if (string.Equals(instanceId, "trace", StringComparison.Ordinal))
            return _primary;

        // 退化工厂只有主实例：申请第二个必须显式失败，不得静默共享主实例的缓冲。
        if (_primaryOnly)
            throw new InvalidOperationException(
                $"instance '{instanceId}' requested from a primary-only trace factory; " +
                "多实例要求注入完整的 TraceInstanceFactory（子 spec §3.2）");

        var vm = new TraceViewModel(_dbc);
        // 主实例在 DI 工厂里赋 resolver；新实例若漏这一步，整表显示「离线不验」。
        if (_secOcJoiner is not null) vm.SecOcBadgeResolver = _secOcJoiner.Join;
        _hub.Register(vm);
        return vm;
    }
}
```

`TraceService` 改造（`_vm` → `_hub`）：

```csharp
private readonly TraceInstanceHub _hub;

public TraceService(TraceInstanceHub hub, ILogger<TraceService>? logger = null)
    : this(hub, logger, new PeriodicTimerFactory()) { }

internal TraceService(TraceInstanceHub hub, ILogger<TraceService>? logger, ITimerFactory timerFactory)
{
    _hub = hub ?? throw new ArgumentNullException(nameof(hub));
    ...
}

// ExecuteAsync 内：
if (buf.Count > 0) await _hub.AppendBatchAsync(buf);
```

`DbcDecodeBackgroundService` 改造：

```csharp
private readonly TraceInstanceHub _hub;

public DbcDecodeBackgroundService(
    DbcService dbc, SignalViewModel signalVm, TraceInstanceHub hub,
    LiveFrameSlot liveSlot, ILogger<DbcDecodeBackgroundService> logger)
{
    ...
    _hub = hub ?? throw new ArgumentNullException(nameof(hub));
    // 导出前 flush 是全局的（§3.2 方案 B）：hub 一次 drain 覆盖所有实例的 pending。
    _hub.SetDecodedFlush(FlushPendingDecoded);
}

// worker 内原三行替换为：
var pendingKey = new TraceEntryKey(
    frame.Id.Raw, frame.Timestamp.TotalMicroseconds, frame.Channel.Handle);
// 解码只算一次（CPU 热点），结果分发给所有实例的 pending 行（§3.2「一次、分发」）。
var decoded = FormatDecoded(msg, frame);
_hub.CompletePendingForAll(pendingKey, entry => EnqueueDecoded(entry, decoded));
```

`J1939TpSessionEventSink` 改造：`_vm` → `_hub`，`DrainPending` 内 `_hub.AddJ1939SessionEvents(batch)`。

DI 改动：

- `ViewModelsBatch2Flow.cs`：在 `TraceViewModel` 工厂里 `hub.Register(vm)`；新增

```csharp
services.AddSingleton<TraceInstanceHub>(sp => new TraceInstanceHub(
    sp.GetRequiredService<ILogger<TraceInstanceHub>>()));
services.AddSingleton<TraceInstanceFactory>(sp => new TraceInstanceFactory(
    sp.GetRequiredService<DbcService>(),
    sp.GetService<SecOcBadgeJoiner>(),
    sp.GetRequiredService<TraceInstanceHub>(),
    sp.GetRequiredService<TraceViewModel>()));
```

注意顺序：`TraceViewModel` 的工厂会解析 `TraceInstanceHub`，hub 无 VM 依赖，不成环。

- `AppServicesFlow.cs`：`new TraceService(sp.GetRequiredService<TraceInstanceHub>(), logger)`。
- `AppHostBuilder.cs`：`new DbcDecodeBackgroundService(dbc, signalVm, sp.GetRequiredService<TraceInstanceHub>(), liveSlot, logger)`。

测试迁移（机械）：`TraceServiceTests`、`DbcDecodeBackgroundServiceTests`、`J1939TpSessionEventSinkTests` 里所有 `new TraceService(new TraceViewModel(), ...)` 改为 `new TraceService(TraceInstanceHub.ForSingle(new TraceViewModel()), ...)`，`DbcDecodeBackgroundService(dbc, sigVm, traceVm, ...)` 改为 `(dbc, sigVm, TraceInstanceHub.ForSingle(traceVm), ...)`。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceInstanceFactoryTests|FullyQualifiedName~TraceServiceTests|FullyQualifiedName~DbcDecodeBackgroundServiceTests|FullyQualifiedName~J1939TpSessionEventSinkTests"`
Expected: PASS（含 3 条新用例 + 既有全部迁移后用例）。

- [ ] **Step 5: Commit**

```bash
git add -A src/PeakCan.Host.App tests/PeakCan.Host.App.Tests
git commit -m "feat(trace): fan one capture stream out to every trace instance through the hub (2c)"
```

---

### Task 5: 解码一次分发的端到端钉住

**Files:**
- Test: `tests/PeakCan.Host.App.Tests/Services/DbcDecodeBackgroundServiceTests.cs`（追加）

**Interfaces:**
- Consumes: Task 1 + Task 4 的 `TraceInstanceHub.CompletePendingForAll` 与 `DbcDecodeBackgroundService`
- Produces: 无（纯验证任务）

- [ ] **Step 1: 写失败测试**

```csharp
/// <summary>
/// 2c §9.1#18：两个实例持有同 key、不同 TraceEntry 引用时，两行都得到解码；
/// 一个实例 Clear 不影响另一个。
/// </summary>
[Fact]
public void Decoded_Text_Reaches_Every_Instance_Holding_The_Same_Key()
{
    var dbc = new DbcService(NullLogger<DbcService>.Instance);
    dbc.SetCurrentForTests(DocWithOneSignal());   // 本文件既有 helper：0x100 → M1
    var signals = new SignalViewModel();
    var a = new TraceViewModel();
    var b = new TraceViewModel();
    var hub = TraceInstanceHub.ForSingle(a);
    hub.Register(b);

    var key = new TraceEntryKey(0x100, 0UL, 0x51);
    // 两行是同 key、不同引用——每个实例的 pending 表各持一行（§3.2 契约第 2 条）。
    var rowA = new TraceEntry
    {
        Id = new CanId(0x100, FrameFormat.Standard),
        Timestamp = Timestamp.FromMicroseconds(0UL),
        Channel = new ChannelId(0x51),
        DataHex = "42",
    };
    var rowB = new TraceEntry
    {
        Id = new CanId(0x100, FrameFormat.Standard),
        Timestamp = Timestamp.FromMicroseconds(0UL),
        Channel = new ChannelId(0x51),
        DataHex = "42",
    };
    a.RegisterForTesting(key, rowA);
    b.RegisterForTesting(key, rowB);

    var svc = new DbcDecodeBackgroundService(
        dbc, signals, hub, new LiveFrameSlot(), NullLogger<DbcDecodeBackgroundService>.Instance);

    using var startCts = new System.Threading.CancellationTokenSource();
    await svc.StartAsync(startCts.Token);
    svc.OnFrame(new CanFrame(new CanId(0x100, FrameFormat.Standard), new byte[] { 0x42 },
                             FrameFlags.None, new ChannelId(0x51),
                             Timestamp.FromMicroseconds(0UL)));
    // 等 worker 解完并投递；既有用例用同样的有界等待。
    await Task.Delay(200);
    svc.FlushPendingDecoded();   // 既有接缝：把 33ms 缓冲立刻落地

    rowA.Decoded.Should().NotBeNullOrEmpty("实例 A 的行必须得到解码");
    rowB.Decoded.Should().NotBeNullOrEmpty("实例 B 的同 key 行也必须得到解码——不得「首个命中即停」");
    rowB.Decoded.Should().Be(rowA.Decoded, "解码文本只算一次，分发复用");

    await svc.StopAsync(startCts.Token);
}

/// <summary>
/// 2c §9.1#18 后半：一个实例 Clear 不得影响另一个已解码的行。
/// </summary>
[Fact]
public void Clearing_One_Instance_Does_Not_Undo_The_Others_Decoded_Row()
{
    var a = new TraceViewModel();
    var b = new TraceViewModel();
    var key = new TraceEntryKey(0x100, 0UL, 0x51);
    var rowB = new TraceEntry
    {
        Id = new CanId(0x100, FrameFormat.Standard),
        Timestamp = Timestamp.FromMicroseconds(0UL),
        Channel = new ChannelId(0x51),
        DataHex = "42",
    };
    b.RegisterForTesting(key, rowB);

    a.ClearCommand.Execute(null);

    b.TryCompletePending(key, out var dequeued).Should().BeTrue(
        "实例 A 的 Clear 只清自己的 pending 表");
    dequeued.Should().BeSameAs(rowB);
}
```

> `RegisterForTesting` 已存在（`ReceptionFlow.cs:25`），`ClearCommand` 由 `[RelayCommand] Clear()` 生成，`DbcService.SetCurrentForTests` 是本文件既有接缝。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DbcDecodeBackgroundServiceTests.Decoded_Text_Reaches_Every_Instance_Holding_The_Same_Key"`
Expected: FAIL —— `rowB.Decoded` 为空（旧实现只回填第一个 VM）。

- [ ] **Step 3: 修实现**

若 Task 4 的实现正确，此测试应直接通过。若失败，检查 `CompletePendingForAll` 是否对**每个**实例都调用了 `TryCompletePending`（不得在首个成功后就 `return`）。修正点只在 `TraceInstanceHub.CompletePendingForAll`。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DbcDecodeBackgroundServiceTests"`
Expected: PASS。

- [ ] **Step 5: Commit**

```bash
git add tests/PeakCan.Host.App.Tests/Services/DbcDecodeBackgroundServiceTests.cs
git commit -m "test(trace): pin decode-once-fan-out-to-all for multiple instances (2c)"
```

---

### Task 6: 实例标题与类型映射持久化

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Registry/InstanceTypeMap.cs`
- Modify: `src/PeakCan.Host.App/Services/Ui/LayoutStateStore.cs`（`LayoutStateDto` 加字段）
- Test: `tests/PeakCan.Host.App.Tests/Workspace/InstanceTypeMapTests.cs`

**Interfaces:**
- Consumes: `InstanceAllocation`（Task 2）
- Produces: `InstanceTypeMap.Serialize(IEnumerable<InstanceAllocation>) : string`；`InstanceTypeMap.Deserialize(string?) : IReadOnlyList<InstanceAllocation>`；`WorkspaceViewController.TitleFor(string instanceId) : string?`；`LayoutStateDto.InstanceTypes : string?`

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Registry;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// 2c §3.3/§3.4：实例 → 类型映射必须持久化，否则重启后 <c>trace#2</c> 无法解析类型，
/// 会被 prune 当成「目录里没有的视图」静默删掉。
/// </summary>
public sealed class InstanceTypeMapTests
{
    [Fact]
    public void Round_Trips_The_Type_And_Ordinal()
    {
        var allocations = new[]
        {
            new InstanceAllocation("trace", "trace", 1),
            new InstanceAllocation("trace#2", "trace", 2),
            new InstanceAllocation("dbc", "dbc", 1),
        };

        var json = InstanceTypeMap.Serialize(allocations);
        var back = InstanceTypeMap.Deserialize(json);

        back.Should().BeEquivalentTo(allocations);
    }

    [Fact]
    public void Null_Or_Empty_Deserializes_To_Empty_List()
    {
        // 旧 layout.json 没有这个字段 —— 必须当作「没有多实例」而不是失败。
        InstanceTypeMap.Deserialize(null).Should().BeEmpty();
        InstanceTypeMap.Deserialize("").Should().BeEmpty();
    }

    [Fact]
    public void Corrupt_Json_Throws_Rather_Than_Silently_Losing_Instances()
    {
        // 坏数据必须显式失败：静默返回空列表会让所有 trace#N 在恢复时被 prune，
        // 用户看到的是「实例无故消失」，且没有任何提示。
        var act = () => InstanceTypeMap.Deserialize("{ not json");
        act.Should().Throw<System.Text.Json.JsonException>();
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~InstanceTypeMapTests"`
Expected: 编译失败 —— `InstanceTypeMap` 不存在。

- [ ] **Step 3: 写实现**

`src/PeakCan.Host.App/Workspace/Registry/InstanceTypeMap.cs`：

```csharp
using System.Text.Json;
using System.Text.Json.Serialization;
using PeakCan.Host.App.Workspace.Docking;

namespace PeakCan.Host.App.Workspace.Registry;

/// <summary>持久化用的实例条目。<c>id</c> 是不透明实例 ID，<c>type</c> 是类型 ID。</summary>
public sealed record PersistedInstanceType(
    [property: JsonPropertyName("id")] string InstanceId,
    [property: JsonPropertyName("type")] string ViewTypeId,
    [property: JsonPropertyName("ordinal")] int Ordinal);

/// <summary>
/// 实例 → 类型映射的编解码（子 spec §3.3「实例元数据」/ §3.4「布局恢复按实例解析」）。
/// <para>
/// 不解析这个映射，恢复链路会把 <c>trace#2</c> 当成「目录里没有的视图」静默删掉——
/// 用户看到的是「重启后少了一个实例」，且没有任何提示。
/// </para>
/// </summary>
public static class InstanceTypeMap
{
    public static string Serialize(IEnumerable<InstanceAllocation> allocations)
    {
        ArgumentNullException.ThrowIfNull(allocations);
        var rows = allocations.Select(a => new PersistedInstanceType(a.InstanceId, a.ViewTypeId, a.Ordinal));
        return JsonSerializer.Serialize(rows);
    }

    /// <summary>null / 空串 → 空列表（旧 layout.json 没有该字段）。坏 JSON 照常抛。</summary>
    public static IReadOnlyList<InstanceAllocation> Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<InstanceAllocation>();

        var rows = JsonSerializer.Deserialize<List<PersistedInstanceType>>(json)
                   ?? new List<PersistedInstanceType>();
        return rows.Select(r => new InstanceAllocation(r.InstanceId, r.ViewTypeId, r.Ordinal)).ToArray();
    }
}
```

`LayoutStateStore.cs` 的 `LayoutStateDto` 追加参数（默认 null，既有调用点不受影响）：

```csharp
// 2c：实例 → 类型映射（§3.3）。null = 旧文件或没有多实例。
[property: JsonPropertyName("instanceTypes")] string? InstanceTypes = null);
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~InstanceTypeMapTests|FullyQualifiedName~LayoutStateStoreTests"`
Expected: PASS。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Registry/InstanceTypeMap.cs src/PeakCan.Host.App/Services/Ui/LayoutStateStore.cs tests/PeakCan.Host.App.Tests/Workspace/InstanceTypeMapTests.cs
git commit -m "feat(workspace): persist the instance-to-type map so restored instances survive pruning (2c)"
```

---

### Task 7: 布局恢复按实例解析

**Files:**
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`（`TryRestoreDockLayout`、`PruneRestoredViewsOutsideCatalog`、`UnionMissingDockedViews`、`ApplySkeletonTitles`、`ActivateMainView`、`OnAnchorableIsSelectedChanged`、`SaveLayout`、`InitializeDockShell`、新增 `TraceInstanceFactory` / `TraceInstanceHub` 注入属性）
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs`（把两个依赖注入 AppShell）
- Test: `tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs`（追加）

**Interfaces:**
- Consumes: `ViewInstanceAllocator`（Task 2）、`InstanceTypeMap`（Task 6）、`WorkspaceViewController.ResolveTypeId` / `AdoptInstance` / `Allocations`（Task 3）
- Produces: 无新类型；AppShell 的恢复链路全部改走「实例 → 类型」映射

- [ ] **Step 1: 写失败测试**

先给测试 harness 补上多实例依赖（否则 `trace#2` 会撞上退化工厂的显式拒绝）：

```csharp
private static AppShell NewShell(LayoutStateStore store, AppShellViewModel? vm = null)
{
    var shellVm = vm ?? AppShellViewModelTests.NewVm();
    var hub = new TraceInstanceHub();
    hub.Register(shellVm.TraceViewModel);
    return new AppShell
    {
        WindowStateStore = null,
        LayoutStateStore = store,
        DataContext = shellVm,
        // 2c：多实例测试必须给真实工厂；不给就退回只服务主实例的退化工厂，
        // 第二条 trace 会在目录工厂里显式抛错（那正是退化工厂的设计意图）。
        TraceInstanceHub = hub,
        TraceInstanceFactory = new TraceInstanceFactory(
            new DbcService(NullLogger<DbcService>.Instance),
            secOcJoiner: null, hub, shellVm.TraceViewModel),
    };
}
```

其余既有用例调用 `NewShell(store)` 不受影响——退化到主实例仍能正常工作，只是第二条 trace 会被拒绝。

然后写三条恢复测试：

```csharp
/// <summary>
/// 2c §9.1#21 / §9.2#6：含 trace#2 的快照重启后实例仍在——不得被 prune 删掉。
/// </summary>
[Fact]
public void Restored_Secondary_Instance_Survives_Pruning()
{
    RunSta(() =>
    {
        var storePath = Path.Combine(Path.GetTempPath(), $"dock-2c-{Guid.NewGuid():N}.json");
        var store = new LayoutStateStore(NullLogger<LayoutStateStore>.Instance, storePath);

        var model = new DockModel();
        model.AddView("trace", target: null, DockSide.Center);
        model.MoveToTab("trace#2", "trace");          // 两个 Trace 叠成标签组
        model.AddView("dbc", target: "trace", DockSide.Right);

        store.Set(new LayoutStateDto(300, 0, 0,
            DockLayoutJson: model.Serialize(),
            InstanceTypes: InstanceTypeMap.Serialize(new[]
            {
                new InstanceAllocation("trace", "trace", 1),
                new InstanceAllocation("trace#2", "trace", 2),
                new InstanceAllocation("dbc", "dbc", 1),
            })));

        var shell = NewShell(store);
        try
        {
            ShowShell(shell);

            DockedIds(shell).Should().Contain("trace#2",
                "恢复链路必须按实例→类型映射解析，不得把 trace#2 当成未知视图删掉");
            DockedIds(shell).Should().Contain("trace");
        }
        finally { shell.Close(); }
    });
}

/// <summary>2c：第二个实例的标题带序号，第一个保持原样。</summary>
[Fact]
public void Secondary_Instance_Title_Carries_The_Ordinal()
{
    RunSta(() =>
    {
        var store = NewStore();
        var model = new DockModel();
        model.AddView("trace", target: null, DockSide.Center);
        model.MoveToTab("trace#2", "trace");
        store.Set(new LayoutStateDto(300, 0, 0,
            DockLayoutJson: model.Serialize(),
            InstanceTypes: InstanceTypeMap.Serialize(new[]
            {
                new InstanceAllocation("trace", "trace", 1),
                new InstanceAllocation("trace#2", "trace", 2),
            })));

        var shell = NewShell(store);
        try
        {
            ShowShell(shell);
            var titles = shell.MainDock.Layout!.Descendents().OfType<LayoutAnchorable>()
                .ToDictionary(a => a.ContentId!, a => a.Title);

            titles["trace"].Should().Be("追踪");
            titles["trace#2"].Should().Be("追踪 2", "同类型第二个实例标题带序号，用户才分得清");
        }
        finally { shell.Close(); }
    });
}

/// <summary>2c：并集补缺失视图时按类型判断，不按 ID——已有一个 Trace 实例就不该再补。</summary>
[Fact]
public void Union_Does_Not_Resurrect_The_Base_Trace_When_A_Secondary_Instance_Is_Present()
{
    RunSta(() =>
    {
        var store = NewStore();
        var model = new DockModel();
        model.AddView("trace#2", target: null, DockSide.Center);
        model.AddView("dbc", target: "trace#2", DockSide.Right);
        store.Set(new LayoutStateDto(300, 0, 0,
            DockLayoutJson: model.Serialize(),
            InstanceTypes: InstanceTypeMap.Serialize(new[]
            {
                new InstanceAllocation("trace#2", "trace", 2),
                new InstanceAllocation("dbc", "dbc", 1),
            })));

        var shell = NewShell(store);
        try
        {
            ShowShell(shell);
            var traceIds = DockedIds(shell).Where(id => id == "trace" || id.StartsWith("trace#")).ToList();

            traceIds.Should().Equal(new[] { "trace#2" },
                "用户移除过基础实例时，并集不得把它复活");
        }
        finally { shell.Close(); }
    });
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellDockShellTests.Restored_Secondary_Instance_Survives_Pruning|FullyQualifiedName~AppShellDockShellTests.Secondary_Instance_Title_Carries_The_Ordinal|FullyQualifiedName~AppShellDockShellTests.Union_Does_Not_Resurrect_The_Base_Trace_When_A_Secondary_Instance_Is_Present"`
Expected: FAIL —— `trace#2` 被 prune；标题是 `trace#2`；并集补出了多余的 `trace`。

- [ ] **Step 3: 改实现**

AppShell 新增两个注入属性（与既有 `LayoutStateStore` 同一模式，DI 在 `WindowAndHostedServicesFlow` 里赋值）：

```csharp
/// <summary>2c：多实例目录工厂。null 时目录退回只服务主实例的退化工厂。</summary>
public TraceInstanceFactory? TraceInstanceFactory { get; set; }

/// <summary>2c：扇出中枢。移除实例时要在这里注销（Task 9）。</summary>
public TraceInstanceHub? TraceInstanceHub { get; set; }
```

`InitializeDockShell` 建目录时传进去：

```csharp
_viewRegistry = TestViewRegistry ?? WorkspaceViewCatalog.Build(shell, TraceInstanceFactory);
```

`WindowAndHostedServicesFlow.cs` 的 AppShell 工厂补两行：

```csharp
return new AppShell
{
    DataContext = sp.GetRequiredService<AppShellViewModel>(),
    WindowStateStore = windowStateStore,
    LayoutStateStore = layoutStore,
    // 2c：多实例目录工厂与扇出中枢。
    TraceInstanceFactory = sp.GetRequiredService<TraceInstanceFactory>(),
    TraceInstanceHub = sp.GetRequiredService<TraceInstanceHub>(),
    Prompt = sp.GetRequiredService<...IMessageBoxPrompt>(),
};
```

`TryRestoreDockLayout`：反序列化后、prune 之前先登记实例映射：

```csharp
var restored = DockModel.Deserialize(json);
// 2c：先把实例→类型映射灌进控制器，prune / 并集 / 标题才能按类型解析。
AdoptPersistedInstances(state);
PruneRestoredViewsOutsideCatalog(restored);
UnionMissingDockedViews(restored, shell);
```

```csharp
/// <summary>
/// 2c §3.4：把持久化的实例→类型映射登记进控制器。没有这个映射，<c>trace#2</c>
/// 会在 <see cref="PruneRestoredViewsOutsideCatalog"/> 里被当成未知视图删掉。
/// 旧文件（字段为 null）没有多实例，只需登记单实例视图（ID 即类型 ID）。
/// <para>
/// <b>必须先清空再登记。</b><see cref="InitializeDockShell"/> 已为默认骨架登记过一批
/// 基础实例；那些登记描述的是**默认骨架**，而快照会整棵树替换掉它。不清空就会留下
/// 「分配器里有一个 trace，树里却没有」的幽灵实例，<c>SaveLayout</c> 再把它写回盘上，
/// 下次启动并集又把它复活——用户移除过的实例会自己回来。
/// </para>
/// </summary>
private void AdoptPersistedInstances(LayoutStateDto state)
{
    if (_viewController is null || _viewRegistry is null) return;

    _viewController.ResetInstances();

    var persisted = InstanceTypeMap.Deserialize(state.InstanceTypes);
    if (persisted.Count > 0)
    {
        foreach (var alloc in persisted)
            _viewController.AdoptInstance(alloc.InstanceId, alloc.ViewTypeId, alloc.Ordinal);
        return;
    }

    // 旧文件：目录里每个类型各有一个实例，ID 就是类型 ID（§5.1 约定）。
    foreach (var descriptor in _viewRegistry.MenuItems())
        _viewController.AdoptInstance(descriptor.ViewTypeId, descriptor.ViewTypeId, 1);
}
```

`TryRestoreDockLayout` 的 `catch` 分支必须把登记恢复成默认骨架的（否则回退默认布局后，分配器描述的是那份没被采用的快照）：

```csharp
catch (Exception ex)
{
    Log.Error(ex, "Dock layout restore failed; falling back to the default layout");
    DockRestoreFailure = $"停靠布局恢复失败，已回退默认布局：{ex.Message}";
    shell.StatusMessage = DockRestoreFailure;
    LayoutStateStore?.Set(state with { DockLayoutJson = null });
    // 2c：快照没被采用，实例登记必须退回默认骨架的那一批；
    // 否则分配器里留着快照的实例，保存时会把它们写回盘上，下次启动被并集复活。
    RegisterDefaultSkeletonInstances();
    return false;
}
```

`InitializeDockShell` 里的登记逻辑抽成方法，两处共用：

```csharp
/// <summary>为当前停靠骨架里的每个视图登记实例（默认骨架与恢复失败回退都走这里）。</summary>
private void RegisterDefaultSkeletonInstances()
{
    if (_viewController is null || _dockModel is null) return;
    _viewController.ResetInstances();
    foreach (var id in WorkspaceDockLayoutBuilder.FlattenIds(_dockModel.Root))
    {
        if (_viewController.ResolveTypeId(id) is not { } typeId) continue;
        _viewController.AdoptInstance(id, typeId, ordinal: 1);
    }
}
```

`PruneRestoredViewsOutsideCatalog`：

```csharp
foreach (var id in WorkspaceDockLayoutBuilder.FlattenIds(model.Root))
{
    // 2c：按实例→类型映射判断，不能直接拿实例 ID 查目录（trace#2 查不到）。
    if (_viewController?.ResolveTypeId(id) is null) model.Close(id);
}
```

`UnionMissingDockedViews`：把「ID 在不在树里」改为「这个类型有没有任何实例在树里」：

```csharp
foreach (var descriptor in _viewRegistry.MenuItems())
{
    if (descriptor.DefaultPlacement == DefaultPlacement.Floating) continue;

    var present = WorkspaceDockLayoutBuilder.FlattenIds(model.Root);
    // 2c：按类型判断。树里已有 trace#2 时不得再补一个 trace（会把用户移除的实例复活）。
    var alreadyPresent = present.Any(id => string.Equals(
        _viewController?.ResolveTypeId(id), descriptor.ViewTypeId, StringComparison.Ordinal));
    if (alreadyPresent) continue;
    if (!IsViewVisible(shell, descriptor)) continue;

    var id = descriptor.ViewTypeId;
    ...（其余逻辑不变，但要用现算的 present）
}
```

`ApplySkeletonTitles`：

```csharp
foreach (var anchorable in MainDock.Layout.Descendents().OfType<LayoutAnchorable>())
{
    if (anchorable.ContentId is not { Length: > 0 } id) continue;
    if (_viewController?.ResolveTypeId(id) is not { } typeId) continue;
    if (_viewRegistry?.TryGet(typeId, out var descriptor) != true || descriptor is null) continue;

    // 2c：同类型第二个实例标题带序号（「追踪 2」），第一个保持原样。
    var ordinal = _viewController.TryGetOrdinal(id, out var o) ? o : 1;
    anchorable.Title = ordinal <= 1 ? descriptor.Title : $"{descriptor.Title} {ordinal}";
}
```

`WorkspaceViewController` 补一个 `TryGetOrdinal`：

```csharp
/// <summary>实例序号（标题用）；未知实例返回 false。</summary>
public bool TryGetOrdinal(string instanceId, out int ordinal)
{
    if (_allocator.TryResolve(instanceId, out var alloc)) { ordinal = alloc.Ordinal; return true; }
    ordinal = 1;
    return false;
}
```

`ActivateMainView` 与 `OnAnchorableIsSelectedChanged` 里的 `_viewRegistry.TryGet(id, out _)` 全部改为 `_viewController?.ResolveTypeId(id) is not null`：

```csharp
private void ActivateMainView(string viewInstanceId)
{
    if (_viewController is null || _viewRegistry is null || DockHost is null) return;
    if (_viewController.ResolveTypeId(viewInstanceId) is null) return;
    ...
}
```

`SaveLayout`：写回实例映射。

```csharp
LayoutStateStore.Set(new LayoutStateDto(
    ...
    DockLayoutJson: _dockModel?.Serialize(),
    InstanceTypes: InstanceTypeMap.Serialize(
        _viewController?.Allocations ?? Array.Empty<InstanceAllocation>())));
```

`InitializeDockShell`：默认骨架建好后登记基础实例（否则第一次「新建追踪」会重复分配 `trace`）：

```csharp
host.ApplyModel(_dockModel);
// 2c：默认骨架里的实例也必须有分配记录，否则第一次「新建追踪」会重复拿到 "trace"。
RegisterDefaultSkeletonInstances();
WireDockSkeleton(shell);
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellDockShellTests|FullyQualifiedName~WorkspaceViewControllerTests"`
Expected: PASS（含 3 条新用例 + 既有全部）。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/AppShell.xaml.cs src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs
git commit -m "feat(workspace): resolve restored views by instance-to-type map instead of raw id (2c)"
```

---

### Task 8: 快捷键按活动实例分派

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ShortcutFlow.cs`
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`（激活时上报活动实例）
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/AppShellShortcutTests.cs`（追加）

**Interfaces:**
- Consumes: 无新类型
- Produces: `AppShellViewModel.SetActiveTraceInstance(string? instanceId, TraceViewModel? vm)`；`AppShellViewModel.ActiveTraceInstanceId : string?`

- [ ] **Step 1: 写失败测试**

```csharp
/// <summary>
/// 2c §9.1#22：活动实例为 trace#2 时，Ctrl+P/L/E 必须作用在 trace#2 上。
/// </summary>
[Fact]
public void Shortcuts_Target_The_Active_Trace_Instance()
{
    var primary = new TraceViewModel();
    var second = new TraceViewModel();
    primary.AppendBatchCore(new[] { Frame(0x100) });
    second.AppendBatchCore(new[] { Frame(0x200), Frame(0x300) });
    var vm = AppShellViewModelTests.NewVm(traceVm: primary);

    vm.SetActiveTraceInstance("trace#2", second);
    vm.SelectedMainTabIndex = 1;   // 停在非追踪页也不该切断实例分派
    vm.ClearTraceFramesCommand.CanExecute(null).Should().BeTrue();
    vm.ClearTraceFramesCommand.Execute(null);

    second.Entries.Should().BeEmpty("快捷键作用于活动实例 trace#2");
    primary.Entries.Should().HaveCount(1, "非活动实例不得被清空");

    vm.ToggleTracePauseCommand.Execute(null);
    second.IsPaused.Should().BeTrue();
    primary.IsPaused.Should().BeFalse();
}

/// <summary>
/// 壳上报「没有活动的 Trace 视图」后，快捷键必须完全失效——**不得**回退到主实例。
/// 回退会让用户在 Signal 页按 Ctrl+L 时静默清掉后台 Trace 的缓冲。
/// </summary>
[Fact]
public void Reported_Null_Disables_Trace_Shortcuts_Even_On_The_Trace_Tab()
{
    var primary = new TraceViewModel();
    primary.AppendBatchCore(new[] { Frame(0x100) });
    var vm = AppShellViewModelTests.NewVm(traceVm: primary);

    vm.SetActiveTraceInstance(null, null);
    vm.SelectedMainTabIndex = 0;   // 停在追踪页也不行——权威是壳的上报

    vm.ClearTraceFramesCommand.CanExecute(null).Should().BeFalse("壳明确说了没有活动实例");
    vm.ClearTraceFramesCommand.Execute(null);
    primary.Entries.Should().HaveCount(1, "不得回退到主实例");
}

/// <summary>壳还没上报过时（无停靠宿主场景）保持旧的标签索引门控。</summary>
[Fact]
public void Before_Any_Report_The_Tab_Gate_Still_Applies()
{
    var primary = new TraceViewModel();
    primary.AppendBatchCore(new[] { Frame(0x100) });
    var vm = AppShellViewModelTests.NewVm(traceVm: primary);

    vm.SelectedMainTabIndex = 1;
    vm.ClearTraceFramesCommand.CanExecute(null).Should().BeFalse("不在追踪页");

    vm.SelectedMainTabIndex = 0;
    vm.ClearTraceFramesCommand.CanExecute(null).Should().BeTrue();
    vm.ClearTraceFramesCommand.Execute(null);
    primary.Entries.Should().BeEmpty("无壳场景走主实例");
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellShortcutTests.Shortcuts_Target_The_Active_Trace_Instance|FullyQualifiedName~AppShellShortcutTests.Reported_Null_Disables_Trace_Shortcuts_Even_On_The_Trace_Tab|FullyQualifiedName~AppShellShortcutTests.Before_Any_Report_The_Tab_Gate_Still_Applies"`
Expected: 编译失败 —— `SetActiveTraceInstance` 不存在。

- [ ] **Step 3: 改实现**

`ShortcutFlow.cs`：

```csharp
/// <summary>
/// 当前活动的 Trace 实例 ID（壳在锚点激活时写入；null = 没有活动的 Trace 视图）。
/// </summary>
public string? ActiveTraceInstanceId { get; private set; }

private TraceViewModel? _activeTraceViewModel;
// 壳是否已上报过（含「上报了 null」）。用它区分「没有活动的 Trace 视图」与
// 「壳还没上报过」——后者必须回退到标签索引门控，否则无壳场景的快捷键全失效。
private bool _activeTraceReported;

/// <summary>
/// 2c §3.5：壳在锚点激活时上报「现在活动的是哪个 Trace 实例」。
/// 传 null 表示活动视图不是 Trace（或全部 Trace 都被移除）。
/// </summary>
internal void SetActiveTraceInstance(string? instanceId, TraceViewModel? vm)
{
    ActiveTraceInstanceId = instanceId;
    _activeTraceViewModel = vm;
    _activeTraceReported = true;
}

/// <summary>
/// 当前快捷键作用对象。壳上报过就以它为准（多实例下这才是权威，包括「上报了 null」
/// 表示不该作用在任何实例上）；壳还没上报过时回退到主实例 + 标签索引门控，
/// 保持无壳场景（既有测试、非停靠宿主）行为不变。
/// </summary>
private TraceViewModel? ActiveTrace
    => _activeTraceReported
        ? _activeTraceViewModel
        : (SelectedMainTabIndex == TraceTabIndex ? _traceViewModel : null);

private bool IsTraceTabActive => ActiveTrace is not null;
```

> 注意：`_activeTraceReported` 不能省。只判 `_activeTraceViewModel is not null` 会让「壳上报了 null」与「壳没上报」混为一谈——前者要求快捷键完全失效，后者要求走旧门控。这两条在 Task 8 的两条测试里各占一条。

三个命令改为：

```csharp
private void ToggleTracePause()
{
    if (ActiveTrace is not { } vm) return;
    vm.IsPaused = !vm.IsPaused;
}

private void ClearTraceFrames()
{
    if (!CanClearTraceFrames()) return;
    ActiveTrace!.ClearCommand.Execute(null);
}

private bool CanClearTraceFrames() => ActiveTrace is { Entries.Count: > 0 };

private void ExportTraceCsv()
{
    if (!CanExportTraceCsv()) return;
    ActiveTrace!.ExportCsvCommand.Execute(null);
}

private bool CanExportTraceCsv() => ActiveTrace is { EntriesView.Count: > 0 };
```

`AppShell.xaml.cs`：在锚点激活/选中时上报。

```csharp
/// <summary>
/// 2c §3.5：把「当前活动的 Trace 实例」告诉 VM，快捷键据此分派。
/// 非 Trace 视图激活时上报 null——否则会一直作用在上一个 Trace 实例上。
/// </summary>
private void ReportActiveTraceInstance(string viewInstanceId)
{
    if (DataContext is not AppShellViewModel shell) return;

    if (string.Equals(_viewController?.ResolveTypeId(viewInstanceId), "trace", StringComparison.Ordinal)
        && DockHost?.IsAttached(viewInstanceId) == true
        && DockHost.GetViewModel(viewInstanceId) is TraceViewModel vm)
    {
        shell.SetActiveTraceInstance(viewInstanceId, vm);
        return;
    }

    shell.SetActiveTraceInstance(null, null);
}
```

在 `OnAnchorableIsActiveChanged` 与 `OnAnchorableIsSelectedChanged` 的入口（拿到 `id` 之后）各调一次 `ReportActiveTraceInstance(id)`。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellShortcutTests"`
Expected: PASS（含 2 条新用例 + 既有全部）。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/ViewModels/AppShellViewModel/ShortcutFlow.cs src/PeakCan.Host.App/AppShell.xaml.cs tests/PeakCan.Host.App.Tests/ViewModels/AppShellShortcutTests.cs
git commit -m "feat(trace): dispatch trace shortcuts to the active instance instead of a fixed vm (2c)"
```

---

### Task 9: Remove 生命周期

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewModel.cs`（`DetachDbc`）
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewModel/DbcBindingFlow.cs`（配对 `-=`）
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`（逐实例发布者表、`OnViewInstanceRemoved`、`DisposeWorkspaceContext`、`ResolveClosePolicy`）
- Test: `tests/PeakCan.Host.App.Tests/Views/TraceMultiInstanceTests.cs`（新建）

**Interfaces:**
- Consumes: `TraceInstanceHub.Unregister`（Task 1）、`WorkspaceViewController.ReleaseInstance` / `ResolveTypeId`（Task 3）
- Produces: `TraceViewModel.DetachDbc() : void`（internal）

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// 2c §3.6 / §9.1#24：真正移除实例时，帧接收、发布者、DbcLoaded 事件全部退订，
/// 实例可回收。Hide 不触发这些——隐藏的实例还能唤回。
/// </summary>
public sealed class TraceMultiInstanceTests
{
    private static CanFrame Frame(uint id)
        => new(new CanId(id, FrameFormat.Standard), new byte[] { 0x01 },
               FrameFlags.None, new ChannelId(0x51),
               Timestamp.FromMicroseconds(1_000_000UL));

    [Fact]
    public async Task Removed_Instance_Stops_Receiving_Frames()
    {
        var vm = new TraceViewModel();
        var hub = new TraceInstanceHub();
        hub.Register(vm);

        hub.Unregister(vm);
        await hub.AppendBatchAsync(new[] { Frame(0x100) });

        vm.Entries.Should().BeEmpty("移除后实例不得继续收帧（否则旧实例继续占内存）");
    }

    [Fact]
    public async Task DetachDbc_Stops_Reacting_To_Dbc_Reloads()
    {
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        var vm = new TraceViewModel(dbc);

        vm.DetachDbc();

        // DbcLoaded 只由真实解析成功触发（DbcService 没有 raise 接缝），
        // 所以写一个最小 DBC 文件走一次真实加载——既有 DBC 测试就是这条路径。
        var path = Path.Combine(Path.GetTempPath(), $"detach-{Guid.NewGuid():N}.dbc");
        await File.WriteAllTextAsync(path,
            "VERSION \"\"\nNS_ :\nBS_ :\nBU_: ECU1\nBO_ 256 M1: 8 ECU1\n" +
            " SG_ S1 : 0|8@1+ (1,0) [0|255] \"u\" ECU1\n");
        try
        {
            await dbc.LoadAsync(path, CancellationToken.None);

            vm.DbcMessageNames.Should().BeEmpty(
                "退订后 DBC 重新加载不得再刷新已移除的实例");
        }
        finally { File.Delete(path); }
    }
}
```

> `DbcService.LoadAsync(string path, CancellationToken ct = default)` 在 `Services/DbcService/LoadLifecycle.partial.cs:40`；`DbcMessageNames` 是 `ObservableCollection<string>`（`FilterStateFlow.cs:84`）。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceMultiInstanceTests"`
Expected: 编译失败 —— `DetachDbc` 不存在。

- [ ] **Step 3: 改实现**

`DbcBindingFlow.cs`：

```csharp
/// <summary>
/// 2c §3.6：移除实例时退订 DBC 事件。原先 <see cref="BindDbc"/> 只有 <c>+=</c> 没有
/// <c>-=</c>，真正 Remove 后旧 VM 被 <see cref="DbcService.DbcLoaded"/> 一直持有，
/// 无法回收，且 DBC 重新加载时会去刷新一个已不在工作区的实例。
/// </summary>
internal void DetachDbc()
{
    if (_dbcService is null) return;
    _dbcService.DbcLoaded -= OnDbcLoaded;
    _dbcService = null;
}
```

`AppShell.xaml.cs`：把单值 `_tracePublisher` 换成按实例 ID 的字典。

```csharp
private readonly Dictionary<string, TraceSelectionPublisher> _tracePublishers = new(StringComparer.Ordinal);
private readonly Dictionary<string, TraceViewModel> _traceInstances = new(StringComparer.Ordinal);

internal TraceSelectionPublisher? TraceSelectionPublisher
    => _tracePublishers.TryGetValue("trace", out var p) ? p : null;
```

`InitializeDockShell` 里把原来的单例发布者创建改为登记进字典：

```csharp
_tracePublishers["trace"] = new TraceSelectionPublisher(
    _workspaceContext, shell.TraceViewModel, _sourceIdProvider, "trace");
_traceInstances["trace"] = shell.TraceViewModel;
```

新增 `EnsureInstanceWiring`，在 `ActivateMainView` 成功之后调用：

```csharp
/// <summary>
/// 2c：每个 Trace 实例各自一个发布者（证据里的 viewInstanceId 必须区分实例）。
/// 订阅挂在实例生命周期上，不挂 Loaded/Unloaded（§3.9）。
/// </summary>
private void EnsureInstanceWiring(string viewInstanceId)
{
    if (_workspaceContext is null) return;
    if (!string.Equals(_viewController?.ResolveTypeId(viewInstanceId), "trace", StringComparison.Ordinal)) return;
    if (DockHost?.GetViewModel(viewInstanceId) is not TraceViewModel vm) return;

    if (!_tracePublishers.ContainsKey(viewInstanceId))
        _tracePublishers[viewInstanceId] = new TraceSelectionPublisher(
            _workspaceContext, vm, _sourceIdProvider, viewInstanceId);
    _traceInstances[viewInstanceId] = vm;
}
```

`OnViewInstanceRemoved` 重写：

```csharp
private void OnViewInstanceRemoved(string viewInstanceId)
{
    var typeId = _viewController?.ResolveTypeId(viewInstanceId);

    if (string.Equals(typeId, "trace", StringComparison.Ordinal))
    {
        if (_tracePublishers.Remove(viewInstanceId, out var publisher)) publisher.Dispose();
        if (_traceInstances.Remove(viewInstanceId, out var vm))
        {
            vm.DetachDbc();
            TraceInstanceHub?.Unregister(vm);
        }
        if (string.Equals(ActiveTraceInstanceId, viewInstanceId, StringComparison.Ordinal))
            (DataContext as AppShellViewModel)?.SetActiveTraceInstance(null, null);
        return;
    }

    if (string.Equals(typeId, "signal.data", StringComparison.Ordinal))
    {
        _signalPublisher?.Dispose();
        _signalPublisher = null;
    }
}
```

`DisposeWorkspaceContext` 追加：

```csharp
foreach (var publisher in _tracePublishers.Values) publisher.Dispose();
_tracePublishers.Clear();
_traceInstances.Clear();
```

`ResolveClosePolicy` 改为按类型解析：

```csharp
private ViewClosePolicy ResolveClosePolicy(string viewInstanceId)
    => _viewController?.ResolveTypeId(viewInstanceId) switch
    {
        "trace" => ViewClosePolicy.Hide(),   // 关闭按钮 = 隐藏；「移除追踪」命令显式传 Remove 覆盖
        "replay" => ViewClosePolicy.RemoveWithStopAndConfirm(),
        "script" => ViewClosePolicy.RemoveWithStopAndConfirm(),
        _ => ViewClosePolicy.Hide(),
    };
```

（`ResolveClosePolicy` 由 `static` 改为实例方法——它现在要问控制器。）

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceMultiInstanceTests|FullyQualifiedName~AppShellDockShellTests|FullyQualifiedName~SelectionPublisherTests"`
Expected: PASS。

- [ ] **Step 5: Commit**

```bash
git add -A src/PeakCan.Host.App tests/PeakCan.Host.App.Tests
git commit -m "feat(trace): release frame, publisher and DBC subscriptions when an instance is removed (2c)"
```

---

### Task 10: 新建 / 移除追踪实例的入口

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs`（两个命令）
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewLayoutFlow.partial.cs`（`ViewInstanceRequested` 事件）
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`（处理事件）
- Modify: `src/PeakCan.Host.App/AppShell.xaml`（两个菜单项）
- Test: `tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs`（追加）

**Interfaces:**
- Consumes: `WorkspaceViewController.TryAddInstance` / `TryClose(..., policyOverride)`（Task 3）、`TraceInstanceHub`（Task 1）
- Produces: `AppShellViewModel.AddTraceInstanceCommand` / `RemoveActiveTraceInstanceCommand`；`AppShellViewModel.ViewInstanceRequested : Action<ViewInstanceRequest>`（internal）；`ViewInstanceRequest(string Kind, string? InstanceId)`

- [ ] **Step 1: 写失败测试**

```csharp
/// <summary>
/// 2c §3.1 / §9.2#5：可以从菜单再开一个 Trace；第 5 个被拒绝并给出可读原因。
/// </summary>
[Fact]
public void Adding_Trace_Instances_Stops_At_The_Limit_With_A_Readable_Reason()
{
    RunSta(() =>
    {
        var shell = NewShell(NewStore());
        try
        {
            ShowShell(shell);

            for (var i = 0; i < 3; i++) shell.AddTraceInstanceForTest();

            var ids = DockedIds(shell).Where(id => id == "trace" || id.StartsWith("trace#")).ToList();
            ids.Should().HaveCount(4, "默认骨架里已有一个 trace，再加三个正好到上限");

            shell.AddTraceInstanceForTest();

            ids = DockedIds(shell).Where(id => id == "trace" || id.StartsWith("trace#")).ToList();
            ids.Should().HaveCount(4, "第 5 个必须被拒绝");
            (shell.DataContext as AppShellViewModel)!.StatusMessage
                .Should().Contain("4", "拒绝原因必须能直接显示给用户（§3.1 不得静默忽略）");
        }
        finally { shell.Close(); }
    });
}

/// <summary>2c §9.1#19：两个实例的过滤互不影响。</summary>
[Fact]
public void Two_Instances_Keep_Independent_Filters()
{
    RunSta(() =>
    {
        var shell = NewShell(NewStore());
        try
        {
            ShowShell(shell);
            shell.AddTraceInstanceForTest();

            var a = (TraceViewModel)shell.DockHost!.GetViewModel("trace");
            var b = (TraceViewModel)shell.DockHost!.GetViewModel("trace#2");
            a.Should().NotBeSameAs(b, "每个实例必须有自己的 VM 与行缓冲");

            a.AppendBatchCore(new[] { Frame(0x100), Frame(0x200) });
            b.AppendBatchCore(new[] { Frame(0x100), Frame(0x200) });

            // ShowOnlyThisId → TryRebuildSpec → ApplyActiveSpec 内同步 Refresh()，
            // 断言前无需 pump（2b 已用探针证明 Refresh 是同步的）。
            a.ShowOnlyThisIdCommand.Execute(a.Entries[0]);   // 实例 A 只留 0x100

            a.EntriesView.Count.Should().Be(1);
            b.EntriesView.Count.Should().Be(2, "实例 B 的过滤不得被 A 影响（§9.1#19）");
        }
        finally { shell.Close(); }
    });
}

/// <summary>
/// 2c §9.2#5 的进程内版本：移除其中一个实例后，另一个的行缓冲与过滤原封不动。
/// </summary>
[Fact]
public void Removing_One_Instance_Leaves_The_Other_Untouched()
{
    RunSta(() =>
    {
        var shell = NewShell(NewStore());
        try
        {
            ShowShell(shell);
            shell.AddTraceInstanceForTest();

            var a = (TraceViewModel)shell.DockHost!.GetViewModel("trace");
            var b = (TraceViewModel)shell.DockHost!.GetViewModel("trace#2");
            a.AppendBatchCore(new[] { Frame(0x100), Frame(0x200) });
            b.AppendBatchCore(new[] { Frame(0x100), Frame(0x200) });
            b.ShowOnlyThisIdCommand.Execute(b.Entries[0]);
            b.EntriesView.Count.Should().Be(1);

            // 让 trace#2 成为活动实例，再移除它。
            shell.ViewController!.Activate("trace#2");
            shell.SetActiveTraceInstanceForTest("trace#2", b);
            shell.RemoveActiveTraceInstance();

            DockedIds(shell).Should().NotContain("trace#2");
            DockedIds(shell).Should().Contain("trace");

            a.Entries.Should().HaveCount(2, "另一个实例的行缓冲不得被清空");
            a.EntriesView.Count.Should().Be(2, "另一个实例的过滤不得被重置");
            b.EntriesView.Count.Should().Be(1, "被移除实例自身的状态在移除前保持不变（用于断言没有串写）");
        }
        finally { shell.Close(); }
    });
}
```

`AppShell` 加两个 internal 测试接缝，与生产命令走同一条路径：

```csharp
internal void AddTraceInstanceForTest() => AddTraceInstance();

internal void SetActiveTraceInstanceForTest(string instanceId, TraceViewModel vm)
    => (DataContext as AppShellViewModel)?.SetActiveTraceInstance(instanceId, vm);
```

测试文件需要 `using PeakCan.HIL.Core;` 与一个本地 helper（本文件目前没有帧工厂）：

```csharp
private static CanFrame Frame(uint id)
    => new(new CanId(id, FrameFormat.Standard), new byte[] { 0x01 },
           FrameFlags.None, new ChannelId(0x51),
           Timestamp.FromMicroseconds(1_000_000UL));
```

`NewShell` 的多实例依赖在 Task 7 已经补好，这里直接用。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellDockShellTests.Adding_Trace_Instances_Stops_At_The_Limit_With_A_Readable_Reason|FullyQualifiedName~AppShellDockShellTests.Two_Instances_Keep_Independent_Filters"`
Expected: 编译失败 —— `AddTraceInstanceForTest` 不存在。

- [ ] **Step 3: 改实现**

`ViewLayoutFlow.partial.cs`：

```csharp
/// <summary>实例级动作请求（2c）。VM 不持有控制器，只发意图，壳执行。</summary>
internal enum ViewInstanceRequestKind { AddTrace, RemoveActiveTrace }

internal event Action<ViewInstanceRequestKind>? ViewInstanceRequested;
```

`ViewSwitchFlow.cs`：

```csharp
/// <summary>2c §3.1：再开一个追踪实例。上限与拒绝原因由控制器给出。</summary>
[RelayCommand]
private void AddTraceInstance() => ViewInstanceRequested?.Invoke(ViewInstanceRequestKind.AddTrace);

/// <summary>2c §3.6：把当前活动的追踪实例从工作区移除（区别于隐藏）。</summary>
[RelayCommand]
private void RemoveActiveTraceInstance()
    => ViewInstanceRequested?.Invoke(ViewInstanceRequestKind.RemoveActiveTrace);

private bool CanRemoveActiveTraceInstance() => ActiveTraceInstanceId is not null;
```

`AppShell.xaml.cs`：

```csharp
private void OnViewInstanceRequested(ViewInstanceRequestKind kind)
{
    switch (kind)
    {
        case ViewInstanceRequestKind.AddTrace:
            AddTraceInstance();
            return;
        case ViewInstanceRequestKind.RemoveActiveTrace:
            RemoveActiveTraceInstance();
            return;
    }
}

/// <summary>
/// 2c：新建一个 trace 实例。先分配 ID（失败直接显示原因），再物化并激活；
/// 物化失败要释放预留，不占名额（§3.3）。
/// </summary>
internal void AddTraceInstance()
{
    if (DataContext is not AppShellViewModel shell) return;
    if (_viewController is null) return;

    if (!_viewController.TryAddInstance("trace", out var instanceId, out var rejection))
    {
        // §3.1：拒绝原因必须明确给到用户，不得静默忽略。
        shell.StatusMessage = rejection ?? "无法新建追踪实例";
        return;
    }

    try
    {
        _viewController.Activate(instanceId);
    }
    catch (Exception ex)
    {
        _viewController.ReleaseInstance(instanceId);
        ReportActivationFailure(instanceId, ex);
        return;
    }

    EnsureInstanceWiring(instanceId);
    WireDockSkeleton(shell);
    ReportActiveTraceInstance(instanceId);
}

/// <summary>2c：移除当前活动的追踪实例（显式 Remove，不是 Hide）。</summary>
internal void RemoveActiveTraceInstance()
{
    if (DataContext is not AppShellViewModel shell) return;
    if (_viewController is null) return;
    if (shell.ActiveTraceInstanceId is not { Length: > 0 } instanceId) return;

    try
    {
        // 显式移除：策略覆盖为 Remove，与「关闭按钮 = 隐藏」区分开（§3.6）。
        _viewController.TryClose(instanceId, _ => true, ViewClosePolicy.Remove());
    }
    catch (Exception ex)
    {
        ReportActivationFailure(instanceId, ex);
        return;
    }

    WireDockSkeleton(shell);
    shell.SetActiveTraceInstance(null, null);
}

/// <summary>测试接缝：与生产命令走同一条路径。</summary>
internal void AddTraceInstanceForTest() => AddTraceInstance();
```

`InitializeDockShell` 里订阅：

```csharp
shell.ViewInstanceRequested -= OnViewInstanceRequested;
shell.ViewInstanceRequested += OnViewInstanceRequested;
```

`AppShell.xaml` 视图菜单（「回放」项之前插入）：

```xml
<!-- 2c：Trace 多实例（上限 4，子 spec §3.1）。第 5 个会被拒绝并在状态栏说明原因。 -->
<MenuItem Header="新建追踪(_N)" Command="{Binding AddTraceInstanceCommand}" />
<MenuItem Header="移除追踪(_R)" Command="{Binding RemoveActiveTraceInstanceCommand}" />
```

`ReportActiveTraceInstance` 里的 `DockHost.GetViewModel` 在刚 `Activate` 之后已可用（`Attach` 已完成），无需额外等待。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellDockShellTests|FullyQualifiedName~AppShellViewModelTests|FullyQualifiedName~EntryBaselineReconciliationTests"`
Expected: PASS（含 2 条新用例 + 既有全部）。

- [ ] **Step 5: 全批定向回归**

Run:

```
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceInstanceHubTests|FullyQualifiedName~ViewInstanceAllocatorTests|FullyQualifiedName~InstanceTypeMapTests|FullyQualifiedName~TraceInstanceFactoryTests|FullyQualifiedName~TraceMultiInstanceTests|FullyQualifiedName~WorkspaceViewControllerTests|FullyQualifiedName~ViewRegistryTests|FullyQualifiedName~WorkspaceDockLayoutBuilderTests|FullyQualifiedName~AppShellDockShellTests|FullyQualifiedName~AppShellViewModelTests|FullyQualifiedName~AppShellShortcutTests|FullyQualifiedName~TraceServiceTests|FullyQualifiedName~DbcDecodeBackgroundServiceTests|FullyQualifiedName~J1939TpSessionEventSinkTests|FullyQualifiedName~WorkspaceContextTests|FullyQualifiedName~EvidenceLocatorTests|FullyQualifiedName~SelectionPublisherTests|FullyQualifiedName~EntryBaselineReconciliationTests|FullyQualifiedName~LayoutStateStoreTests|FullyQualifiedName~AvalonDockLayoutSnapshotTests|FullyQualifiedName~TraceMoveBenchmarkTests|FullyQualifiedName~TraceViewModelTests"
```

Expected: 全绿。任何红都必须在收尾前修掉或明确记为已知失败（不得只报「其余都过了」）。

- [ ] **Step 6: Commit**

```bash
git add -A src/PeakCan.Host.App tests/PeakCan.Host.App.Tests
git commit -m "feat(trace): add and remove trace instances from the view menu with a readable limit message (2c)"
```

---

## 收尾检查

- [ ] **§9.1#17** 扇出：Task 1 `Two_Sinks_Receive_The_Same_Batch` + `One_Sink_Throwing_Does_Not_Stop_The_Others`。
- [ ] **§9.1#18** 解码一次分发：Task 5。
- [ ] **§9.1#19** 过滤互不影响：Task 10 `Two_Instances_Keep_Independent_Filters`。
- [ ] **§9.1#20** 上限/失败释放/恢复不冲突：Task 2 四条 + Task 3 `Fifth_Instance_Is_Rejected...` / `Factory_Failure_Releases_The_Reserved_Slot`。
- [ ] **§9.1#21** 布局恢复：Task 7 `Restored_Secondary_Instance_Survives_Pruning`。
- [ ] **§9.1#22** 快捷键分派：Task 8。
- [ ] **§9.1#23** 移动 ReferenceEquals：既有 `WorkspaceHostReferenceIdentityTests` + `TraceMoveBenchmarkTests` 不回归（Task 10 全批回归覆盖）。
- [ ] **§9.1#24** Remove 生命周期：Task 9。
- [ ] **§9.1#25** 导出 flush 不覆盖：Task 1 `Register_Wires_The_Global_Decoded_Flush` + Task 4 的全局 flush 接线。
- [ ] **§7.1 裁决 B 已记录**：每实例过滤/滚动持久化记为工作区文件批次缺口。**不得**在验收时声称「工作区往返通过」。
- [ ] **人工冒烟（§9.2#5–8）** 留给用户；本批不声称已通过。
- [ ] **spec 回写**：2c 落地后把 §3.1 的「2c（2a/2b 期间保持 Single）」状态、§7.1 的裁决 B、§3.2 的 flush 方案 B 写进子 spec 的修订记录。
