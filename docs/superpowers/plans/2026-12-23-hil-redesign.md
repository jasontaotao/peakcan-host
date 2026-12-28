# HIL 运行链路与页面重构实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 让 HIL 的运行行为、预检、结果和界面都来自同一份按用例/通道解析的配置，并修复故障跨用例、无 DBC 强制和日志不可追溯。

**Architecture:** Core 提供能力扫描和 DBC 绑定解析；Infrastructure 按冻结配置执行并返回产物状态；App 只在点击运行时冻结一次 `HilRunRequest`，预检和结果读取同一份解析结果。故障注入由用例步骤触发，每个用例开始/结束隔离；DBC 仅由实际信号需求触发。

**Tech Stack:** C# 14 / .NET 10、WPF、CommunityToolkit.Mvvm、Microsoft.Extensions.DependencyInjection、xUnit + FluentAssertions、`peakcan-hil-core` sibling repo。

**Spec:** `docs/superpowers/specs/2026-12-23-hil-redesign-design.md`

## Global Constraints

- 业务注释用中文，协议/API 注释用英文；不添加版权头。
- 不提交 git；当前仓库已有大量无关未提交改动，禁止整仓 `git add`。
- 不保留旧版 `EnableFaultInjection` / `--enable-faults` 兼容层。
- 所有测试使用 `--artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify`，避免锁定运行中的 DLL。
- 测试先失败再实现；每次只改当前任务列出的文件。
- 界面只使用现有主题资源，不新增硬编码颜色。

---

### Task 1: 故障规则可彻底清除且不会延迟泄漏

**Files:**
- Modify: `src/PeakCan.Host.Infrastructure/Channel/FaultInjector.cs`
- Modify: `src/PeakCan.Host.Infrastructure/Channel/ReceivePathFaultInjector.cs`
- Test: `tests/PeakCan.Host.Infrastructure.Tests/Channel/FaultInjectorTests.cs`
- Test: `tests/PeakCan.Host.Infrastructure.Tests/Channel/ReceivePathFaultInjectorTests.cs`

**Interfaces:**
- Produces: `FaultInjector.ClearAll(): void`
- Produces: `ReceivePathFaultInjector.ClearAll(): void`
- Guarantees: `ClearAll` 清掉未登记句柄的规则；接收延迟任务在清除后不得继续投递。

- [ ] **Step 1: 写失败测试**

在 `FaultInjectorTests` 添加：

```csharp
[Fact]
public async Task ClearAll_Removes_Rules_That_Were_Never_Tagged()
{
    var inner = new VirtualChannel();
    var injector = new FaultInjector(inner);
    injector.AddFault(new FaultRule { Type = FaultType.Drop, TargetCanId = 0x123, Probability = 1 });

    injector.ClearAll();
    await injector.WriteAsync(Frame(0x123));

    Assert.Equal(1, inner.WrittenFrames.Count);
}
```

在 `ReceivePathFaultInjectorTests` 添加一个 80ms Delay 规则，写入帧后立即 `ClearAll()`，等待 120ms，断言订阅者收到 0 帧；另加“通过句柄 Dispose 只清该规则”的同样测试，确保定向 `ClearFault(id)` 也阻止已排队帧在清除后投递。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Infrastructure.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~FaultInjectorTests|FullyQualifiedName~ReceivePathFaultInjectorTests"`

Expected: `ClearAll` 不存在，编译失败。

- [ ] **Step 3: 最小实现**

`FaultInjector` 增加：

```csharp
public void ClearAll()
{
    lock (_faultsLock) _activeFaults.Clear();
}
```

`ReceivePathFaultInjector` 增加代际号，延迟任务调度前捕获，投递前核对：

```csharp
private long _generation;

public void ClearAll()
{
    lock (_faultsLock)
    {
        _receiveFaults.Clear();
        _generation++;
    }
}
```

延迟分支捕获 `var generation = Volatile.Read(ref _generation);`。任何规则移除（`ClearAll` 或句柄 Dispose）都在锁内递增 `_generation`；投递和代际检查由 `_dispatchLock` 串行化，确保 `ClearAll/ClearFault` 返回后不会再有旧延迟帧投递。`DisposeAsync` 调用 `ClearAll()`。

- [ ] **Step 4: 跑测试确认通过**

Run: 上一条测试命令。Expected: 全绿。

---

### Task 2: 单/多通道上下文都支持故障注入并按用例清理

**Files:**
- Modify: `src/PeakCan.Host.Core/HIL/Contracts/IFaultInjectionContext.cs`
- Create: `src/PeakCan.Host.Infrastructure/HIL/FaultInjectorResolver.cs`
- Modify: `src/PeakCan.Host.Infrastructure/HIL/HILAssertionContext.cs`
- Modify: `src/PeakCan.Host.Infrastructure/HIL/SingleChannelContext.cs`
- Modify: `src/PeakCan.Host.Infrastructure/HIL/PeakCanAssertionContext.cs`
- Modify: `src/PeakCan.Host.Infrastructure/HIL/MultiChannelAssertionContext.cs`
- Modify: `src/PeakCan.Host.Infrastructure/Channel/SecOc/HilChannelComposer.cs`
- Modify: `src/PeakCan.Host.Infrastructure/HIL/HeadlessHostBuilder.cs`
- Modify: `src/PeakCan.Host.Core/HIL/StepExecutor/InjectFaultStepExecutor.cs`
- Modify: `src/PeakCan.Host.Core/HIL/StepExecutor/ClearFaultStepExecutor.cs`
- Modify: `src/PeakCan.Host.Core/HIL/TestSuiteEngine.cs`
- Modify sibling: `../peakcan-hil-core/src/PeakCan.HIL.Core/HIL/StepParams/InjectFaultStep.cs`
- Modify sibling: `../peakcan-hil-core/src/PeakCan.HIL.Core/HIL/StepParams/StepParametersFactory.cs`
- Test: `tests/PeakCan.Host.Core.Tests/HIL/TestSuiteEngineFaultIsolationTests.cs`
- Test: `tests/PeakCan.Host.Core.Tests/HIL/StepExecutor/InjectFaultStepExecutorTests.cs`
- Test: `tests/PeakCan.Host.Infrastructure.Tests/HIL/HILAssertionContextFaultInjectionTests.cs`
- Test: `tests/PeakCan.Host.Infrastructure.Tests/HIL/Multichannel/MultiChannelAssertionContextTests.cs`

**Interfaces:**
- Contract:

```csharp
public interface IFaultInjectionContext
{
    IDisposable AddFault(FaultRule fault, string? channelName = null);
    IDisposable AddReceiveFault(FaultRule fault, string? channelName = null);
    void TagFault(string faultId, IDisposable handle);
    void ClearFaults(string? faultId = null);
}
```

- `InjectFaultStep` 增加 `public string? TargetChannel { get; init; }`，JSON 工厂读取同名属性。
- `HilChannelComposer.Compose(ICanChannel raw, ...)` 删除 `bool enableFaultInjection` 参数并始终包装两个注入器；重复调用不得叠加同类型装饰器。

- [ ] **Step 1: 写核心行为测试**

新增 `TestSuiteEngineFaultIsolationTests`，用实现 `IFaultInjectionContext` 的假上下文记录 `ClearFaults(null)` 次数。测试两件事：

```csharp
[Fact]
public async Task Two_Cases_Clear_Faults_At_Start_And_End_Of_Each_Case()
{
    var ctx = new RecordingFaultContext();
    var engine = new TestSuiteEngine(new FakeFixtureResolver(), Array.Empty<IStepExecutor>());
    await engine.ExecuteAsync(TwoCases(), ctx, new TestSuiteConfig());
    Assert.Equal(4, ctx.ClearAllCalls);
}
```

再加一个清理抛异常测试：第一用例结束清理失败时，结果 `Passed=false` 且第二用例没有执行。

在 `InjectFaultStepExecutorTests` 验证 `TargetChannel="bus-a"` 传给上下文，且 `FaultId="f1"` 的 Both 方向两个句柄都通过同一个 `"f1"` 登记；`ClearFaultStepExecutor` 只调用一次 `ClearFaults("f1")`。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Core.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~FaultIsolation|FullyQualifiedName~InjectFaultStepExecutorTests|FullyQualifiedName~ClearFaultStepExecutorTests"`

Expected: 新接口/属性/隔离逻辑缺失。

- [ ] **Step 3: 实现上下文与引擎**

抽出 `FaultInjectorResolver.Resolve(ICanChannel)`，`HILAssertionContext` 和 `SingleChannelContext` 共用。`SingleChannelContext` 的故障句柄按逻辑 ID 保存多值：

```csharp
private readonly ConcurrentDictionary<string, List<IDisposable>> _faultHandles = new(StringComparer.Ordinal);

public void TagFault(string faultId, IDisposable handle)
{
    var list = _faultHandles.GetOrAdd(faultId, _ => []);
    lock (list) list.Add(handle);
}
```

`ClearFaults(null)` 清空注入器全部规则并释放所有登记句柄；`ClearFaults(id)` 移除该 ID 的全部句柄。注入器缺失时 `AddFault` 抛明确 `InvalidOperationException`。单通道非空 `channelName` 直接拒绝。

`PeakCanAssertionContext` 委托内部 `SingleChannelContext`。`MultiChannelAssertionContext` 实现接口，`Add*` 路由到 `ResolveChannel(channelName)`，未知通道抛 `KeyNotFoundException`；它持有自己的故障 ID 句柄表，`ClearFaults(null)` 遍历所有子上下文并释放所有 ID 句柄。

`InjectFaultStepExecutor` 用 `p.TargetChannel` 调用 `Add*`，Both 的两个句柄都以 `p.FaultId` 登记，不再拼接 `_tx/_rx`。消息包含方向和通道。`ClearFaultStepExecutor` 捕获异常并返回 `Failed`。

`TestSuiteEngine.ExecuteAsync` 的用例循环外包一层隔离：

```csharp
var before = TryClearFaults(ctx);
if (before is not null) { caseResults.Add(FailedCase(testCase, before)); break; }

TestCaseResult caseResult;
string? after;
try
{
    caseResult = await ExecuteCaseAsync(
        testCase, ctx, config, caseIndex, sinkFactory, frameStats,
        suite.Parameters, linkedCt, externalCt, channelCtx);
}
finally
{
    after = TryClearFaults(ctx);
}

if (after is not null)
{
    caseResults.Add(caseResult with
    {
        Passed = false,
        FailureReason = $"Fault cleanup failed; aborting run: {after}"
    });
    break;
}
caseResults.Add(caseResult);
```

`TryClearFaults` 捕获异常返回中文原因，不吞异常。用例开始的清理放在 `ResetPerCase` 前。

- [ ] **Step 4: 组装与多通道测试**

在 Infrastructure 测试中构造 `VirtualChannel -> FaultInjector -> ReceivePathFaultInjector` 链，验证单通道和多通道上下文都能添加/清理；`MultiChannelAssertionContext` 向 bus-a 注入不影响 bus-b。增加“对同一组装结果再次 Compose，链上仍只有一个 FaultInjector 和一个 ReceivePathFaultInjector”的断言。更新 `HilChannelComposer` 调用方，删除 `enableFaultInjection:false`。

- [ ] **Step 5: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.Core.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~FaultIsolation|FullyQualifiedName~FaultStepExecutor"`

Run: `dotnet test tests/PeakCan.Host.Infrastructure.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~FaultInjection|FullyQualifiedName~MultiChannelAssertionContext|FullyQualifiedName~HilChannelComposer"`

Expected: 全绿。

---

### Task 3: 删除运行级故障开关、旧 CLI 与旧报告字段

**Files:**
- Modify: `src/PeakCan.Host.Core/HIL/HilRunRequest.cs`
- Modify: `src/PeakCan.Host.Infrastructure/Cli/CliArgs.cs`
- Modify: `src/PeakCan.Host.Infrastructure/HIL/HilRunRequestExtensions.cs`
- Modify: `src/PeakCan.Host.Infrastructure/HIL/HilInputFingerprint.cs`
- Modify: `src/PeakCan.Host.Cli/HilRunSnapshot.cs`
- Modify: `src/PeakCan.Host.App/Services/HIL/HilPanelStateStore.cs`
- Modify: `src/PeakCan.Host.App/Services/HIL/HilRunDetail.cs`
- Modify: `src/PeakCan.Host.App/Services/HIL/HilEvidenceReport.cs`
- Modify: `docs/secoc-m2-demo-walkthrough.md`
- Modify: `docs/secoc-fault-layout-recipe.md`
- Test: `tests/PeakCan.Host.Infrastructure.Tests/HIL/HilInputFingerprintTests.cs`
- Test: `tests/PeakCan.Host.Cli.Tests/HilRunSnapshotTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/HIL/HilPanelStateStoreTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/HIL/HilEvidenceReportTests.cs`

**Interfaces:**
- 删除 `HilRunRequest.EnableFaultInjection`、`CliArgs.EnableFaultInjection`、`HilPanelStateDto.EnableFaultInjection`、`HilReviewSettings.FaultInjection`。
- `HilInputFingerprint` identity 不再包含开关。
- 复盘/证据报告按 `HilReviewStep.Kind == TestCaseStepKind.InjectFault` 判断用例是否含注入。

- [ ] **Step 1: 写兼容边界测试**

添加/更新测试：

```csharp
[Fact]
public async Task Panel_With_Legacy_EnableFaultInjection_Field_Loads_And_Ignores_It()
{
    var json = """{"version":"hil-panel/v1","panel":{"enableFaultInjection":true,"suitePath":"a.json"}}""";
    // 写入临时文件后 LoadAsync，断言不抛且 SuitePath 正常。
}

[Fact]
public void Snapshot_Without_Fault_Switch_Has_Stable_Identity()
{
    // 同一请求两次指纹相同；请求类型上不再存在 EnableFaultInjection 属性。
    Assert.Null(typeof(HilRunRequest).GetProperty("EnableFaultInjection"));
}
```

CLI 解析测试断言 `--enable-faults` 被视为未知参数。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Infrastructure.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~HilInputFingerprintTests"`

Expected: 属性仍存在或旧参数仍被接受。

- [ ] **Step 3: 删除字段并修所有构造调用**

所有位置参数调用改为命名参数，避免删除 bool 后参数错位。`HilPanelStateStore` 继续使用默认 `JsonSerializer` 忽略未知字段，不加迁移代码。证据报告改为：

```csharp
var injectCount = detail.Cases.Count(c =>
    c.Steps.Any(s => s.Kind == TestCaseStepKind.InjectFault));
```

HTML 文案写“含故障注入用例 {injectCount} 个”，并在每个含注入的用例下按步骤列出方向、目标通道和故障类型；不输出全局开/关。用例详情固定附一句：“硬件模式仅改变主机发送或接收路径，不等同于篡改 ECU 的物理接收。”删除两份 SecOC 文档里的 `--enable-faults` 示例。

- [ ] **Step 4: 跑相关测试确认通过**

Run: `dotnet test tests/PeakCan.Host.Cli.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~HilRunSnapshot"`

Run: `dotnet test tests/PeakCan.Host.App.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~HilPanelState|FullyQualifiedName~HilEvidence"`

Expected: 全绿。

---

### Task 4: 递归扫描用例能力与统一 DBC 绑定优先级

**Files:**
- Create: `src/PeakCan.Host.Core/HIL/Planning/CaseCapabilityProfile.cs`
- Create: `src/PeakCan.Host.Core/HIL/Planning/CaseRequirementScanner.cs`
- Create: `src/PeakCan.Host.Core/HIL/Planning/DbcBindingResolver.cs`
- Modify: `src/PeakCan.Host.Core/HIL/Analysis/DataFlowScanner.cs`
- Test: `tests/PeakCan.Host.Core.Tests/HIL/Planning/CaseRequirementScannerTests.cs`
- Test: `tests/PeakCan.Host.Core.Tests/HIL/Planning/DbcBindingResolverTests.cs`

**Interfaces:**

```csharp
public enum CaseDbcNeedKind { SignalStep, SignalExpression, EnvironmentSignal }
public sealed record CaseDbcNeed(
    string? Channel, CaseDbcNeedKind Kind, string? MessageName,
    string? SignalName, string StepPath, bool IsDynamic);
public sealed record CaseFaultAction(
    string? Channel, FaultType Type, FaultDirection Direction,
    string? FaultId, string StepPath);
public sealed record CaseCapabilityProfile(
    IReadOnlyList<CaseFaultAction> Faults,
    IReadOnlyList<CaseDbcNeed> DbcNeeds,
    IReadOnlyList<string> Channels,
    bool UsesEnvironment,
    bool HasVerification);

public sealed record DbcChannelSelection(string Name, string? OverridePath, string? SuitePath);
public enum DbcBindingSource { Override, Suite, Global, Missing }
public sealed record ResolvedDbcBinding(
    string ChannelName, string? Path, DbcBindingSource Source);
```

- [ ] **Step 1: 写扫描与优先级测试**

`CaseRequirementScannerTests` 至少覆盖：

```csharp
[Fact]
public void Finds_Signal_And_Fault_Inside_Nested_Bodies()
{
    // If.Body -> Repeat.Body -> InjectFault(TargetChannel="bus-a") + AssertSignal
    var profile = new CaseRequirementScanner().Scan(testCase);
    Assert.Single(profile.Faults);
    Assert.Contains(profile.DbcNeeds, n => n.Kind == CaseDbcNeedKind.SignalStep);
    Assert.Equal(["bus-a"], profile.Channels);
}
```

再覆盖 `Loop.Body`、表达式 `signal.Message.Name`、字符串 `${signal.Message.Name}` 动态需求、原始帧步骤无 DBC、`SetEnvironmentSignal`、`HasVerification`。

`DbcBindingResolverTests` 断言：覆盖值赢套件值，套件值赢全局值，空值回落，全部为空返回 `Missing`；多通道分别解析，不能拿别的通道结果替代。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Core.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~CaseRequirementScannerTests|FullyQualifiedName~DbcBindingResolverTests"`

Expected: 类型不存在。

- [ ] **Step 3: 实现递归扫描**

`CaseRequirementScanner` 用显式递归处理 `If.Body/ElseBody`、`Repeat.Body`、`Loop.Body`，路径沿用 `0.1.2`。信号步骤映射：

```csharp
case AssertSignalStep s: AddSignal(s.SignalName, target: null, path);
case AssertRangeStep s: AddSignal(s.SignalName, target: null, path);
case WaitForSignalStep s: AddSignal(s.SignalName, target: null, path);
case AssertSignalWithinStep s: AddSignal(s.SignalName, s.TargetChannel, path);
case AssertStableStep s: AddSignal(s.SignalName, s.TargetChannel, path);
case SetEnvironmentSignalStep s: AddEnvironmentSignal(s.MessageName, s.SignalName, path);
case InjectFaultStep s: AddFault(s, path);
```

`HasVerification` 只认真正的断言/UDS 结果判定步骤，不把 `InjectFault`、`ClearFault`、`SendFrame` 算作验证。表达式引用复用从 `DataFlowScanner` 抽出的 AST 收集函数，避免两套解析规则；无法静态解析或包含插值时 `IsDynamic=true`。

`DbcBindingResolver.Resolve` 保持纯函数：

```csharp
if (!string.IsNullOrWhiteSpace(selection.OverridePath))
    return new(selection.Name, Path.GetFullPath(selection.OverridePath), DbcBindingSource.Override);
if (!string.IsNullOrWhiteSpace(selection.SuitePath))
    return new(selection.Name, Path.GetFullPath(selection.SuitePath), DbcBindingSource.Suite);
if (!string.IsNullOrWhiteSpace(globalPath))
    return new(selection.Name, Path.GetFullPath(globalPath), DbcBindingSource.Global);
return new(selection.Name, null, DbcBindingSource.Missing);
```

无通道声明时创建单个 `"default"` 绑定。

- [ ] **Step 4: 跑测试确认通过**

Run: 上一条测试命令。Expected: 全绿。

---

### Task 5: 运行链路允许无 DBC，并按最终绑定加载

**Files:**
- Create: `src/PeakCan.Host.Infrastructure/HIL/DbcRuntimeDocuments.cs`
- Create: `src/PeakCan.Host.Infrastructure/HIL/EmptyDbcLookup.cs`
- Modify: `src/PeakCan.Host.Core/HIL/HilRunRequest.cs`
- Modify: `src/PeakCan.Host.Infrastructure/Cli/CliArgs.cs`
- Modify: `src/PeakCan.Host.Infrastructure/HIL/HilRunnerService.cs`
- Modify: `src/PeakCan.Host.Infrastructure/HIL/HeadlessHostBuilder.cs`
- Modify: `src/PeakCan.Host.Cli/Program.cs`
- Test: `tests/PeakCan.Host.Infrastructure.Tests/HIL/NoDbcRunTests.cs`
- Test: `tests/PeakCan.Host.Infrastructure.Tests/HIL/HilRunnerChannelDbcTests.cs`

**Interfaces:**

```csharp
public sealed record DbcRuntimeDocuments(
    DbcDocument? Global,
    IReadOnlyDictionary<ChannelId, DbcDocument> PerChannel);

internal sealed class EmptyDbcLookup : IDbcLookup
{
    public static readonly EmptyDbcLookup Instance = new();
    public Message? FindMessage(uint canId) => null;
    public IEnumerable<Message> GetAllMessages() => [];
}
```

- [ ] **Step 1: 写无 DBC 端到端测试**

用 `VirtualChannel`/trace 模式构造只含 `SendFrame` + `AssertNoFrame` 的套件，`DbcPath=null`：

```csharp
var request = new HilRunRequest(DbcPath: null, SuitePath: suitePath, Mode: HilMode.TraceReplay, TracePath: trace);
var result = await new HilRunnerService(NullLogger<HilRunnerService>.Instance).RunAsync(request);
Assert.True(result.AllPassed);
Assert.Null(runner.LastDbcDocument);
```

多通道测试：bus-a 覆盖 DBC、bus-b 继承全局，检查运行实际加载的文档/报告字典与解析结果一致；某通道无文档时该通道使用空 lookup，另一通道仍能解码。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Infrastructure.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~NoDbcRunTests|FullyQualifiedName~HilRunnerChannelDbcTests"`

Expected: 空 DBC 在 `DbcDocumentCache.Load` 抛错。

- [ ] **Step 3: 先解析再建 host**

`HilRunnerService` 先读取 suite，再用 `DbcBindingResolver` 计算最终绑定；把最终 DBC 路径写进传给 host 的有效 `ChannelConfig`。UI 传入的 `HardwareChannels[].DbcPath` 仅代表本次覆盖，不能把套件原值误当覆盖。

`HeadlessHostBuilder` 不再无条件 `DbcDocumentCache.Load(args.DbcPath)`：

```csharp
static IDbcLookup LookupFor(DbcDocument? document)
    => document is null ? EmptyDbcLookup.Instance : new HeadlessDbcLookup(document);
```

单通道/虚拟/矩阵/回放解析 `DbcRuntimeDocuments.Global`；多通道逐 `ChannelId` 解析。只有文档非空才加入 `PerChannel`。`HilRunnerService.LastDbcDocument`/`LastPerChannelDbcs` 从 holder 读取；`EnvironmentRuntime` 也使用 holder 的全局文档。`Program` 继续用可选 `GetService<DbcDocument>()`，缺失时报告走 hex。

- [ ] **Step 4: 跑测试确认通过**

Run: 上一条测试命令。Expected: 全绿，且原有无 DBC 报告测试仍通过。

---

### Task 6: 预检按选中用例、步骤树和通道判断 DBC

**Files:**
- Modify: `src/PeakCan.Host.App/Services/HIL/SuitePreflightService.cs`
- Modify: `src/PeakCan.Host.Core/HIL/Analysis/StepValidatorRegistry.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/HIL/SuitePreflightServiceTests.cs`
- Test: `tests/PeakCan.Host.Core.Tests/HIL/Multichannel/TargetChannelValidatorTests.cs`

**Interfaces:**

```csharp
public sealed record PreflightIssue(
    string Code, string Message, PreflightSeverity Severity,
    string? CaseName = null, string? ChannelName = null,
    string? StepPath = null, string? SuggestedAction = null);

public sealed record HilPreflightRequest(
    string SuitePath, string? DbcPath, string? TracePath,
    string? EcuScriptPath, string? MatrixPath, string? CaseLogDirectory,
    HilMode Mode, IReadOnlyList<string>? SelectedCaseNames = null,
    IReadOnlyList<ChannelConfig>? ChannelOverrides = null,
    bool CaptureCaseLogs = false);
```

`ChannelOverrides` 按 `Name` 匹配套件通道；其 `DbcPath` 非空才表示界面覆盖，空表示继承套件/全局。端口、波特率字段不参与预检。DBC 文件解析直接使用 `PeakCan.HIL.Core.Dbc` 的解析器，不引用 Infrastructure。

- [ ] **Step 1: 写预检测试**

添加这些独立用例：

```csharp
[Fact]
public async Task Raw_Frame_Cases_Run_Without_Dbc()
{
    var suite = WriteSuiteWithCase("raw", "SendFrame", "AssertNoFrame");
    var result = await _service.RunAsync(Request(suite, dbc: null, selected: ["raw"]));
    Assert.False(result.HasCritical);
}

[Fact]
public async Task Nested_Signal_Case_Without_Dbc_Names_Case_Channel_And_Path()
{
    var result = await _service.RunAsync(Request(/* If->Loop->AssertSignal, bus-b */));
    var issue = Assert.Single(result.Issues, i => i.Code == "DBC_REQUIRED");
    Assert.Equal("signal-case", issue.CaseName);
    Assert.Equal("bus-b", issue.ChannelName);
    Assert.Equal("0.0.1", issue.StepPath);
}
```

再覆盖：未选中的信号用例缺 DBC 不阻断；选中后阻断；填了不存在的可选 DBC 仍阻断；DBC 缺消息/信号阻断；动态表达式 Warning；`DbcSignalsSource` 未选用例也要求 DBC；`FixedHexSource` 不要求；`InjectFault.TargetChannel` 非法阻断；有注入无断言 Warning。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~SuitePreflightServiceTests"`

Expected: 新字段/规则失败。

- [ ] **Step 3: 实现预检**

流程固定为：

1. 检查套件和模式文件；DBC 为空不直接报错，非空则检查存在。
2. 读取 suite，按 `SelectedCaseNames ?? all` 选用例。
3. 用 `CaseRequirementScanner` 扫描选中用例；单独扫描 suite `Environment` 的 `DbcSignalsSource`。
4. 用 `DbcBindingResolver` 得到通道最终路径；加载每个非空路径。
5. 逐需求检查绑定、消息和信号，产出带用例/通道/路径/处理建议的问题。
6. 运行 `StepValidatorRegistry`；用所有已加载文档组成只用于名称检查的 lookup，通道精确归属仍由第 5 步判断。
7. 添加“注入但无验证”Warning 和非法目标通道 Critical。

`TryGetTargetChannel` 增加 `InjectFaultStep s => s.TargetChannel`。预检不修改任何状态文件。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~SuitePreflightServiceTests"`

Run: `dotnet test tests/PeakCan.Host.Core.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~TargetChannelValidatorTests"`

Expected: 全绿。

---

### Task 7: 统一日志目录并让产物失败进入结果

**Files:**
- Create: `src/PeakCan.Host.Core/HIL/HilCaseLogDirectory.cs`
- Modify: `src/PeakCan.Host.Core/HIL/Contracts/IHilRunnerService.cs`
- Modify: `src/PeakCan.Host.Infrastructure/HIL/HilRunnerService.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/HilViewModel.cs`
- Modify: `src/PeakCan.Host.App/Services/HIL/SuitePreflightService.cs`
- Test: `tests/PeakCan.Host.Core.Tests/HIL/HilCaseLogDirectoryTests.cs`
- Test: `tests/PeakCan.Host.Infrastructure.Tests/HIL/HilRunnerArtifactTests.cs`

**Interfaces:**

```csharp
public static string Resolve(string? configuredDirectory, string? localAppData = null);
public sealed record HilArtifactIssue(string Kind, string Message, string? Path);
```

`IHilRunnerService` 增加以下成员，沿用现有 `LastCaseLogs`：

```csharp
IReadOnlyList<HilArtifactIssue> LastArtifactIssues { get; }
```

- [ ] **Step 1: 写测试**

测试空白目录、带首尾空格、相对路径都解析为同一个绝对路径；默认路径为 `%LocalAppData%\PeakCanHost\hil-reports\case-logs`。Runner 在目录不可创建时仍返回测试结果，但 `LastArtifactIssues` 含 `case-log` 项且 `LastCaseLogDirectory=null`。关闭记录时目录不创建、无日志入口。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Core.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~HilCaseLogDirectoryTests"`

Expected: 类型不存在。

- [ ] **Step 3: 实现**

Runner 删除自己的 `ResolveCaseLogDirectory`，改用 Core 方法。日志创建 catch 不再只写 logger：记录 `LastArtifactIssues`，保留测试执行。UI 的 `OpenCaseLogDirectory` 使用同一解析器，只允许当次结果中实际存在的目录，不用当前可编辑文本框。

预检仅在 `CaptureCaseLogs=true` 时检查解析后的目录可创建；失败给 Critical，不让关闭日志的运行被无效路径拦住。

- [ ] **Step 4: 跑测试确认通过**

Run: 上一条命令及 `dotnet test tests/PeakCan.Host.Infrastructure.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~HilRunnerArtifactTests"`

Expected: 全绿。

---

### Task 8: 冻结运行配置、隔离预检代际、建立明确页面状态

**Files:**
- Create: `src/PeakCan.Host.App/ViewModels/HilViewModel/WorkflowState.cs`
- Create: `src/PeakCan.Host.App/ViewModels/HilViewModel/RunSnapshot.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/HilViewModel.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/HilViewModel/RunFlow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/HilViewModel/ChannelBindingFlow.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/HilRunSnapshotTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/HilPreflightGenerationTests.cs`

**Interfaces:**

```csharp
internal enum HilWorkflowState
{
    Idle, PreflightRunning, Ready, Blocked, Running, Cancelling, Completed, Failed
}

internal sealed record HilFrozenRun(
    long Generation, HilRunRequest Request, int Rounds,
    IReadOnlyList<string> SelectedCases,
    IReadOnlyList<ResolvedDbcBinding> DbcBindings,
    IReadOnlyList<ChannelBindingSnapshot> Channels,
    string? CaseLogDirectory);
```

- [ ] **Step 1: 写快照与代际测试**

```csharp
[Fact]
public async Task Editing_Directory_After_Run_Start_Does_Not_Change_Frozen_Request()
{
    // 用 TaskCompletionSource runner 挂起运行，启动后改 CaseLogDirectory，
    // 断言 runner 收到的 request 和结果页日志目录仍是旧值。
}

[Fact]
public async Task Stale_Preflight_Result_Is_Discarded_When_Cases_Change()
{
    // 第一次预检挂起，改选中用例触发第二次；先释放第二次，再释放第一次，
    // 断言最终 PreflightIssues 来自第二次。
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~HilRunSnapshotTests|FullyQualifiedName~HilPreflightGenerationTests"`

Expected: 现有运行读取可变 VM 属性，测试失败。

- [ ] **Step 3: 实现状态与冻结**

`HilViewModel` 用 `HilWorkflowState State` 作为唯一状态源；`IsRunning`、`CanConfigureRun`、`CanEditCaseSelection` 等变为从状态推导的属性，切换状态时统一发通知。`CanRun` 仍负责检查当前可编辑配置是否完整。

`BuildFrozenRun()` 复制数组、解析最终 DBC、解析日志目录、记录轮数/模式/端口，生成 `HilRunRequest`。`RunAsync` 后续只读 `HilFrozenRun`；结果保存 `(Frozen, TestSuiteResult, Logs, ArtifactIssues, ReportPath)`，结果页绑定这份记录。

预检用 `Interlocked.Increment(ref _preflightGeneration)`，请求带代际，await 后不相等就丢弃。套件、用例勾选、DBC、模式路径、通道映射变化都调用 `InvalidateAndQueuePreflight()`；映射变化仍清除 `_confirmed`。

单轮运行完成后把主 Tab 切到“结果”；多轮仍切到“稳定性”。运行中结果页保留上一结果但标题显示“上一运行结果”。失败不弹阻断对话框，报告和日志产物状态随后更新到本次结果。

- [ ] **Step 4: 跑测试确认通过**

Run: 上一条命令。Expected: 全绿。

---

### Task 9: ViewModel 提供能力标签、通道 DBC、结果联动和可读状态

**Files:**
- Create: `src/PeakCan.Host.App/ViewModels/HIL/HilStatusText.cs`
- Create: `src/PeakCan.Host.App/ViewModels/HIL/HilDbcSummary.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/HilViewModel.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/HilViewModel/ChannelBindingFlow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/HilViewModel/RunFlow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/TestCaseSelection.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/HilResultNode.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/HilViewModelDbcFlowTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/HilViewModelResultsTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/HilStatusTextTests.cs`

**Interfaces:**
- `TestCaseSelection` 增加 `CapabilityTags`、`RequiredChannels`、`FaultSummary`。
- `ChannelBindingRow` 增加 `DbcPathOverride`、`EffectiveDbcPath`、`DbcSourceLabel`。
- `HilViewModel` 增加 `SelectedResultCase`、`VisibleResultTree`、`SelectedCaseCountText`、`RunDisabledReason`、`DbcSummary`、`SelectedCaseLogPath`、`LastArtifactIssues`、`MainTabIndex`、`CanEditRunConfiguration`、`CanEditCaseSelection`、`IsVirtualOrMatrixMode`。

- [ ] **Step 1: 写 ViewModel 测试**

覆盖：

```csharp
[Fact]
public async Task Changing_Channel_Dbc_Invalidates_Confirmation_And_Preflight()
{
    // 多通道已确认后设置 row.DbcPathOverride，断言 HardwareMappingReady=false、
    // DbcSummary 显示 Override，确认前 RunDisabledReason 指向重新确认。
}

[Fact]
public void Selecting_Result_Case_Shows_Only_Its_Steps()
{
    // 两个结果用例，选择第二个后 VisibleResultTree 只有一个节点且名字匹配。
}
```

再测试无 DBC 的原始帧套件 `CanRunForTest()==true`；信号用例缺 DBC 的原因包含用例/通道；注入/清除步骤显示“已执行/执行失败”而非“通过”；复选框点击标签区域由控件本身处理（ViewModel 不接收无关空白命令）。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~HilViewModelDbcFlowTests|FullyQualifiedName~HilViewModelResultsTests|FullyQualifiedName~HilStatusTextTests"`

Expected: 属性不存在。

- [ ] **Step 3: 实现 ViewModel 数据**

加载套件时用 `CaseRequirementScanner` 计算标签，不另写扫描逻辑。`ChannelBindingRow` 保存“本次覆盖”，不把套件路径复制成覆盖；行显示最终路径和来源。单通道也建一行，但套件无多通道时只显示逻辑名/端口/DBC，不展开多通道说明。

增加命令 `BrowseChannelDbc(ChannelBindingRow)`、`ClearChannelDbc(ChannelBindingRow)`、`OpenRunCaseLogs()`、`OpenSelectedCaseLog()`。任何 DBC 编辑调用 `OnMappingEdited()` 并重新预检；修改端口同样清确认。结果树过滤不改原始结果对象。

`RunDisabledReason` 与 `CanRun` 共用按顺序计算的条件，避免按钮禁用但原因不同。`SelectedCaseCountText` 为“已选 N / 共 M”，过滤后的批量选择只遍历 `FilteredCases`。

`HilStatusText` 映射 `HilMode`、`StepStatus`、`PreflightSeverity`，对 `InjectFault/ClearFault` 单独显示动作状态。

`DbcSummary` 使用扫描结果和最终绑定生成“已选 N 个用例；M 个需要 DBC；bus-a 已配置，bus-b 缺少 DBC”或“这些用例不需要 DBC”。`HilRunResultView` 保存 `Frozen`、结果、实际日志、产物错误和报告路径，任何属性都不再读取当前编辑框。

- [ ] **Step 4: 跑测试确认通过**

Run: 上一条命令。Expected: 全绿。

---

### Task 10: HIL 页面改为设置、用例与检查、结果三段

**Files:**
- Create: `src/PeakCan.Host.App/Views/HIL/HilRunSetupView.xaml`
- Create: `src/PeakCan.Host.App/Views/HIL/HilRunSetupView.xaml.cs`
- Create: `src/PeakCan.Host.App/Views/HIL/HilCasesPanel.xaml`
- Create: `src/PeakCan.Host.App/Views/HIL/HilCasesPanel.xaml.cs`
- Create: `src/PeakCan.Host.App/Views/HIL/HilResultsPanel.xaml`
- Create: `src/PeakCan.Host.App/Views/HIL/HilResultsPanel.xaml.cs`
- Modify: `src/PeakCan.Host.App/Views/HilView.xaml`
- Modify: `src/PeakCan.Host.App/Views/HilView.xaml.cs`
- Test: `tests/PeakCan.Host.App.Tests/Views/HilViewRedesignTests.cs`

**Interfaces:**
- 三个 UserControl 继承 `HilViewModel` DataContext，不新建重复 VM。
- `HilRunSetupView`：模式、套件、模式文件、默认 DBC、通道/DBC 表、输出折叠区。
- `HilCasesPanel`：选中统计、筛选、用例表、运行前检查。
- `HilResultsPanel`：结果用例/步骤、产物按钮、分析状态。

- [ ] **Step 1: 写视图结构失败测试**

读取 XAML 文本断言：

```csharp
Assert.DoesNotContain("EnableFaultInjection", xaml);
Assert.DoesNotContain("Content=\"注入故障\"", xaml);
Assert.Contains("默认 DBC（可选）", setupXaml);
Assert.Contains("SelectedCaseCountText", casesXaml);
Assert.Contains("PreflightIssues", casesXaml);
Assert.Contains("RunDisabledReason", setupXaml);
Assert.Contains("ToolTipService.ShowOnDisabled=\"True\"", setupXaml);
Assert.Contains("SelectedResultCase", resultsXaml);
Assert.Contains("VisibleResultTree", resultsXaml);
Assert.Contains("OpenRunCaseLogsCommand", resultsXaml);
Assert.DoesNotContain("打开日志", setupXaml);
```

测试模式选项显示中文资源，不直接显示 `HilMode` 枚举名。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~HilViewRedesignTests"`

Expected: 旧 XAML 仍包含总开关和旧工具条。

- [ ] **Step 3: 重排页面**

`HilView.xaml` 保留现有复盘/稳定性/报告/趋势覆盖层，只把主工作区替换为：

```xml
<Grid Margin="16">
    <Grid.RowDefinitions>
        <RowDefinition Height="Auto"/>
        <RowDefinition Height="*"/>
    </Grid.RowDefinitions>
    <views:HilRunSetupView Grid.Row="0"/>
    <TabControl Grid.Row="1" SelectedIndex="{Binding MainTabIndex, Mode=TwoWay}">
        <TabItem Header="用例与检查">
            <views:HilCasesPanel/>
        </TabItem>
        <TabItem Header="结果">
            <views:HilResultsPanel/>
        </TabItem>
        <!-- 现有稳定性、报告、复盘 Tab 原样迁移 -->
    </TabControl>
</Grid>
```

`HilRunSetupView` 用两列表单和可换行 `WrapPanel`，长路径 `TextTrimming=CharacterEllipsis` + 完整 ToolTip；不要整页横向滚动。通道行显示逻辑通道、端口 ComboBox、最终 DBC、来源、“选择…”和“清除覆盖”。无已连接端口时显示“尚未连接 CAN 通道”和连接设置入口。

`HilCasesPanel` 表头显示“已选 N / 共 M”，列含名称、测试内容标签、所需通道；预检区逐条显示严重度文字/图标、用例、通道、处理建议。运行按钮旁直接显示 `RunDisabledReason`，仍设置 disabled ToolTip。

`HilResultsPanel` 左列表绑定 `SelectedResultCase`，右树绑定 `VisibleResultTree`；动作按钮分别为“打开报告”“打开本次报文目录”“复盘失败”“分析失败原因”。日志按钮 `CanExecute` 依赖当次日志存在。产物错误用独立列表显示。分析空结果区域折叠，自动分析改叫“失败后自动分析”。

`HilRunSetupView` 的配置控件绑定 `IsEnabled="{Binding CanEditRunConfiguration}"`；用例复选框绑定 `CanEditCaseSelection`。试运行状态直接显示 `TrialRunStatus`。

同一任务补齐 spec 的其余可见变化：环境表头改“模拟节点 / 已发报文 / 已触发响应 / UDS 应答”；“打开 ECU 编辑器”仅在虚拟 ECU/矩阵模式显示；运行按钮文案为“运行 N 个用例”；配置区保留“输出与分析”折叠组；手动按钮只叫“分析失败原因”，自动开关只叫“失败后自动分析”，空分析框折叠。

- [ ] **Step 4: 跑测试确认通过**

Run: 上一条命令。Expected: 全绿。

---

### Task 11: 端到端回归、文档与真实窗口走查

**Files:**
- Modify: `README.md` 的 HIL 运行/故障注入/DBC 说明
- Modify: `docs/secoc-m2-demo-walkthrough.md`（若 Task 3 已清干净则只补新流程）
- Create: `docs/superpowers/acceptance/2026-12-23-hil-redesign-checklist.md`
- Test: 新增跨层用例可放在对应项目的 `HilRedesignIntegrationTests.cs`

**Interfaces:**
- 验收清单逐项引用 spec §9，不能只写“人工检查”。

- [ ] **Step 1: 补跨层集成测试**

新增一条真实 runner + virtual channel 集成：两用例，A `InjectFault(Drop)` 后失败，B 收帧正常；A 的结果显示注入动作但失败原因来自断言。再新增原始帧无 DBC 运行，检查 ASC 和 hex 报告可读。

- [ ] **Step 2: 跑定向与全量测试**

Run:

```powershell
dotnet test tests/PeakCan.Host.Core.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~HIL"
dotnet test tests/PeakCan.Host.Infrastructure.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~HIL"
dotnet test tests/PeakCan.Host.App.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~Hil"
dotnet test tests/PeakCan.Host.Cli.Tests --artifacts-path D:\claude_proj2\peakcan-host\.tmp\artifacts-verify --filter "FullyQualifiedName~Hil"
```

Expected: 新增和相关测试全绿。记录现有无关失败，不能把它们算成本次通过，也不能顺手修改。

- [ ] **Step 3: 启动真实 WPF 窗口走查**

使用独立构建输出启动应用，分别把窗口设为 1280×720 和 1920×1080，执行并记录：

1. 纯原始帧套件不选 DBC，预检可运行，运行完成自动进入结果。
2. 信号套件缺 DBC，运行前显示具体用例/通道；补 DBC 后消失。
3. 多通道修改覆盖 DBC，确认前不能运行，确认后预检和结果显示同一来源。
4. 勾选用例变化后旧预检不能覆盖新结果；运行中设置只读但用例可看。
5. 无连接端口时有明确空态和连接入口。
6. 日志默认目录可见，关闭记录无打开按钮，运行后打开的是本次目录。
7. 仅用键盘走完选择、检查、运行、查看结果；点击复选框文字不误触无关区域。
8. 硬件模式含注入的用例和报告明确显示“仅主机路径规则，不等同于 ECU 物理故障”的边界说明。

把实际结果和截图路径写入验收清单；未执行的项保留未勾选并说明原因。

- [ ] **Step 4: 最终差异审查**

Run: `git status --short` 与 `git diff --stat`。

Expected: 只包含本计划文件；不把已有连接/发送/图标改动混入本次说明。不要提交。
