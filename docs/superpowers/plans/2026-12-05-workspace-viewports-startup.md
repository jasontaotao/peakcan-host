# 工作区 Viewports 与启动恢复（9c）实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 让工作区在启动/打开时真实恢复 Trace/Replay 资源与 TraceViewer 的绘制 series、viewports，并用单一门闩保证启动恢复与旧 AutoSaver 不互相踩踏。

**Architecture:** 以 9b 的 Inspect → Plan → Stage → Commit 为唯一资源恢复管线；启动与用户 Open 共用 `FinalizeRestoredDocument` 记账。Viewport 持久身份统一为 9b 的 `persistedSourceId`，保存侧由 live 投影带出 runtime↔persisted 映射，打开侧由最终 staging 带出 binding→runtime 映射；TraceViewer codec 按稳定身份逐项合并状态。AutoSaver 通过进程级 `WorkspaceRestoreGate` 与 Open/启动互斥。

**Tech Stack:** .NET 10 / C# / WPF / System.Text.Json.Nodes / ScottPlot / xUnit + FluentAssertions + NSubstitute。

**Spec:** `docs/superpowers/specs/2026-12-03-workspace-viewports-startup-design.md`（9c，D3，已批准）。执行时先读本计划，再读 spec 对应章节；spec 是权威，本计划是它的实施论证。

## Global Constraints

- 只跑定向测试，不跑全量；统一命令：`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~<类名>"`。测试不得弹真实对话框；资源选择/关闭提示/文件对话框一律用注入的 fake 或不可见测试宿主。
- 不 commit / push 到主仓库；只在当前 worktree 分支 `worktree-workspace-docking-spike` 上做任务级 commit。每个任务结束前 `git status` 只包含本任务改动。
- 禁止静默降级：异常要么处理，要么结构化上报；不得 `catch { }` 后继续。恢复失败必须进入 Partial/pin 或返回结构化错误。
- 不修改 `.tmtrace` 的 bundle 格式；不把 viewports 写回 bundle。`TraceSessionBundleDto.Viewports` 生产路径恒为空。
- workspace schema 仍是 v1；未知字段必须原样保留。运行时 source GUID 永远不得写进 `views[].state` 或 `sessionBindings[]`。
- `sharedEvidence`、`timeCursor`、`linkGroups`、`followOptions` 保持不透明透传；不得解释、生成或校验。
- 中文注释用于业务语义；英文注释用于技术 API/协议字段。
- 提交信息用 `feat(workspace): ...` / `test(workspace): ...` / `fix(workspace): ...`。
- 反向验证按 spec §7 的 R1a–R29c 逐行执行：一行只注入一个生产破坏，RED 必须来自行为断言，不得用编译失败或别的断言顺带变红。

## Review Focus

| # | 高风险输入/条件 | 合理预期 | 钉住它的测试 |
|---|---|---|---|
| 1 | hidden TraceViewer 在启动恢复后才被用户从菜单打开 | 此时不经过 `RestoreDocument` 的物化循环，仍必须通过壳层 `ViewMaterialized` 生产事件应用保存的 series/viewport，不得只测协调器私有方法 | `Hidden_UserReopen_AppliesViewportState` |
| 2 | 保存成功与 Pending→DeferredOriginal 的先后 | 只有工作区真的写盘成功后，Pending 项才转 Deferred；保存失败/取消必须保持 Pending 并继续抑制同步 | `Save_PendingBecomesDeferred_AllowsNewLiveCapture` / `Save_Failure_KeepsPending` |
| 3 | 视图 Remove→Create | 壳在 `DisposeCurrentTraceViewer()` 之前调用 `OnViewRemoving`；重建时协调器必须能取回最后一次捕获或原始 state | `Remove_Recreate_TraceViewer_ReappliesViewportState` |
| 4 | 启动期间用户关闭窗口后选 Cancel / 路径选择器取消 | State 必须保持 `Restoring`，启动 token 不取消，随后能完成 Commit/Finalize；不得经 `EndClosingAttempt` 回 Idle | `Startup_CloseCancel_KeepsRestoring_TokenNotCancelled` |
| 5 | S2 空 resolver 的 codec.Apply | 是合法暂存（登记 Pending），不得抛错、pin 或写空 `plottedSeries`；旧运行时 key state 只 skip+warning | `Startup_RawWorkspace_RestoresSources_AndViewports` / `Legacy_Runtime_Key_State_Is_Skipped_With_Warning` |

## File Structure

**新增：**
- `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceSourceIdentityMap.cs` — runtime↔persisted 复合键映射与唯一性校验。
- `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceRestoreGate.cs` — 进程级恢复门闩（Task 17 前只提供 `Close`/`IsClosed` 骨架，后续补排他）。
- `src/PeakCan.Host.App/Workspace/Layout/TraceViewerViewportState.cs` — `traceviewer` state 的解析、序列化、三路合并纯逻辑。
- `src/PeakCan.Host.App/Workspace/Layout/TraceViewerWorkspaceCodec.cs` — 生产 `IWorkspaceViewStateCodec`。
- `src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/ViewportRestoreFlow.cs` — series 重建、每 series 状态、延迟 Apply、Deferred/用户移除。
- `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStartupTests.cs`
- `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceSourceIdentityTests.cs`（已有同名文件则扩展）
- `tests/PeakCan.Host.App.Tests/Workspace/TraceViewerViewportStateTests.cs`
- `tests/PeakCan.Host.App.Tests/ViewModels/TraceViewerViewModel/ViewportRestoreFlowTests.cs`
- `tests/PeakCan.Host.App.Tests/Services/Trace/WorkspaceRestoreGateTests.cs`

**修改（主要）：**
- `WorkspaceViewStateCodec.cs`、`WorkspaceCoordinator.cs`
- `WorkspaceLiveProjection.cs`、`WorkspaceStagedSession.cs`、`WorkspaceRecoveryHost.cs`
- `TraceSessionService.cs` / `ITraceSessionService.cs`（`RawSourceResults`）
- `TraceChartViewModel/ViewportFlow.cs`、`TraceViewerViewModel/ChartSeriesFlow.cs`、`SourceFlow.cs`、`TraceViewerView.xaml.cs`
- `SessionAutoSaver.cs`、`TraceSessionAutoSaver.cs`、`ReplaySessionAutoSaver.cs`
- `App.xaml.cs`、`AppShell.xaml.cs`、`AppShell.Workspace.cs`、`WindowAndHostedServicesFlow.cs`
- 既有 codec fake：`WorkspaceCoordinatorTests.cs`、`TestWorkspaceShellAdapter.cs`、`WorkspaceDirtyExitTests.cs`

---

## Phase A：契约与身份映射

### Task 1: codec 三参契约、context 与 identity resolver

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceViewStateCodec.cs`
- Create: `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceSourceIdentityResolver.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs`
- Modify: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceCoordinatorTests.cs`
- Modify: `tests/PeakCan.Host.App.Tests/Workspace/TestWorkspaceShellAdapter.cs`
- Modify: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceDirtyExitTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceSourceIdentityTests.cs`

**Interfaces:**
- Produces:
  - `WorkspaceViewStateContext(IWorkspaceSourceIdentityResolver Sources, IReadOnlyDictionary<string,string> PersistedSourceIdRemap, IReadOnlySet<string> UnresolvedPersistedSourceIds)`；静态 `Empty`。
  - `IWorkspaceViewStateCodec.Capture(string instanceId, JsonNode originalState, WorkspaceViewStateContext context)`；`Apply(string, JsonNode, WorkspaceViewStateContext)`；`JsonNode RemapPersistedSourceIds(JsonNode state, IReadOnlyDictionary<string,string> persistedSourceIdRemap)`。
  - `IWorkspaceSourceIdentityResolver`（域+视图+persisted 双查询）；`WorkspaceSourceIdentityResolver`（成对映射构造、双向唯一性校验、空实例）。
  - 复合键口径 `WorkspaceSourceIdentityResolver.CompositeKey(domain, viewInstance, id)`，供 Task 2/3 的映射复用。

- [ ] **Step 1: 写失败测试**

```csharp
// tests/PeakCan.Host.App.Tests/Workspace/WorkspaceSourceIdentityTests.cs
using FluentAssertions;
using PeakCan.Host.App.Workspace.Recovery;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceSourceIdentityResolverTests
{
    private static (WorkspaceSourceDomain, string, string, string) Pair(
        string persisted, string runtime, string view = "traceviewer")
        => (WorkspaceSourceDomain.TraceViewer, view, persisted, runtime);

    [Fact]
    public void Resolves_Both_Directions_With_Domain_And_View()
    {
        var sut = new WorkspaceSourceIdentityResolver([
            Pair("src:a", "runtime-a"),
            Pair("src:b", "runtime-b", view: "traceviewer"),
        ]);

        sut.ToRuntimeSourceId(WorkspaceSourceDomain.TraceViewer, "traceviewer", "src:a")
            .Should().Be("runtime-a");
        sut.ToPersistedSourceId(WorkspaceSourceDomain.TraceViewer, "traceviewer", "runtime-b")
            .Should().Be("src:b");
        sut.ToRuntimeSourceId(WorkspaceSourceDomain.Replay, "traceviewer", "src:a")
            .Should().BeNull("域是键的一部分");
        sut.ToRuntimeSourceId(WorkspaceSourceDomain.TraceViewer, "trace#2", "src:a")
            .Should().BeNull("视图实例是键的一部分");
    }

    [Fact]
    public void Rejects_Two_Persisted_Ids_For_One_Runtime()
    {
        var act = () => new WorkspaceSourceIdentityResolver([
            Pair("src:a", "runtime"),
            Pair("src:b", "runtime"),
        ]);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*runtime*");
    }

    [Fact]
    public void Rejects_Two_Runtime_Ids_For_One_Persisted()
    {
        var act = () => new WorkspaceSourceIdentityResolver([
            Pair("src:a", "runtime-1"),
            Pair("src:a", "runtime-2"),
        ]);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*src:a*");
    }

    [Fact]
    public void Empty_Resolver_Returns_Null_For_Everything()
    {
        WorkspaceSourceIdentityResolver.Empty
            .ToRuntimeSourceId(WorkspaceSourceDomain.TraceViewer, "traceviewer", "src:a")
            .Should().BeNull();
        WorkspaceSourceIdentityResolver.Empty
            .ToPersistedSourceId(WorkspaceSourceDomain.TraceViewer, "traceviewer", "rt")
            .Should().BeNull();
    }
}
```

同一文件补 codec 上下文断言（放在 `WorkspaceCoordinatorTests` 更贴近调用点）：

```csharp
// WorkspaceCoordinatorTests
[Fact]
public void Codec_Capture_Receives_OriginalState_And_Context()
{
    JsonNode? seenOriginal = null;
    WorkspaceViewStateContext? seenContext = null;
    var codecs = new WorkspaceViewStateCodecRegistry();
    var codec = Substitute.For<IWorkspaceViewStateCodec>();
    codec.Capture("trace", Arg.Any<JsonNode>(), Arg.Any<WorkspaceViewStateContext>())
        .Returns(ci =>
        {
            seenOriginal = ci.Arg<JsonNode>();
            seenContext = ci.Arg<WorkspaceViewStateContext>();
            return JsonNode.Parse("""{"live":1}""")!;
        });
    codecs.Register("trace", codec);
    var (coordinator, shell, session, path) = NewCoordinator(codecs: codecs);
    session.SetWorkspace(path);
    var document = DocumentWithState("""{"saved":1}""");
    coordinator.SetCurrentDocumentForTest(document, path);
    shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
    shell.Capture = () => new WorkspaceDockTree(
        DockNodeJson.Write(new DockLeaf("trace")), "trace", [], null);

    var result = coordinator.SaveCore();

    result.Ok.Should().BeTrue(result.Message);
    seenOriginal!["saved"]!.GetValue<int>().Should().Be(1, "原始 state 必须传给 codec");
    seenContext.Should().NotBeNull();
    seenContext!.Sources.Should().NotBeNull();
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceSourceIdentityResolverTests"`
Expected: 编译失败（`WorkspaceSourceIdentityResolver` / 三参方法不存在）。

- [ ] **Step 3: 实现契约与 resolver**

```csharp
// WorkspaceViewStateCodec.cs（整文件替换接口部分）
using System.Text.Json.Nodes;
using PeakCan.Host.App.Workspace.Recovery;

namespace PeakCan.Host.App.Workspace.Layout;

public sealed record WorkspaceViewStateContext(
    IWorkspaceSourceIdentityResolver Sources,
    IReadOnlyDictionary<string, string> PersistedSourceIdRemap,
    IReadOnlySet<string> UnresolvedPersistedSourceIds)
{
    public static WorkspaceViewStateContext Empty { get; } = new(
        WorkspaceSourceIdentityResolver.Empty,
        new Dictionary<string, string>(StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal));
}

public interface IWorkspaceViewStateCodec
{
    /// <summary>Capture live state. <paramref name="originalState"/> is never null;
    /// missing original state is normalized to an empty object so unknown fields survive.</summary>
    JsonNode Capture(string instanceId, JsonNode originalState, WorkspaceViewStateContext context);

    void Apply(string instanceId, JsonNode state, WorkspaceViewStateContext context);

    /// <summary>UseAsNew：把 state 内的旧 persisted id 改写为新 id；View 特定实现。</summary>
    JsonNode RemapPersistedSourceIds(
        JsonNode state, IReadOnlyDictionary<string, string> persistedSourceIdRemap);
}
```

```csharp
// WorkspaceSourceIdentityResolver.cs
using PeakCan.Host.App.Workspace.Layout;

namespace PeakCan.Host.App.Workspace.Recovery;

public interface IWorkspaceSourceIdentityResolver
{
    string? ToRuntimeSourceId(
        WorkspaceSourceDomain domain, string viewInstance, string persistedSourceId);

    string? ToPersistedSourceId(
        WorkspaceSourceDomain domain, string viewInstance, string runtimeSourceId);
}

/// <summary>
/// 打开/保存共用的双向身份映射。键必须带 domain + viewInstance；同一侧出现
/// 一对多直接抛错——宁可在构造点失败，也不在恢复中途静默挑一个。
/// </summary>
public sealed class WorkspaceSourceIdentityResolver : IWorkspaceSourceIdentityResolver
{
    private readonly Dictionary<string, string> _toRuntime;
    private readonly Dictionary<string, string> _toPersisted;

    public static WorkspaceSourceIdentityResolver Empty { get; } = new([]);

    public WorkspaceSourceIdentityResolver(
        IEnumerable<(WorkspaceSourceDomain Domain, string ViewInstance,
            string PersistedSourceId, string RuntimeSourceId)> pairs)
    {
        ArgumentNullException.ThrowIfNull(pairs);
        _toRuntime = new Dictionary<string, string>(StringComparer.Ordinal);
        _toPersisted = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (domain, view, persisted, runtime) in pairs)
        {
            ArgumentException.ThrowIfNullOrEmpty(view);
            ArgumentException.ThrowIfNullOrEmpty(persisted);
            ArgumentException.ThrowIfNullOrEmpty(runtime);
            var runtimeKey = CompositeKey(domain, view, persisted);
            var persistedKey = CompositeKey(domain, view, runtime);
            if (_toRuntime.TryGetValue(runtimeKey, out var existingRuntime)
                || _toPersisted.TryGetValue(persistedKey, out var existingPersisted))
            {
                throw new InvalidOperationException(
                    $"workspace source identity is not one-to-one: " +
                    $"persisted '{persisted}' / runtime '{runtime}' conflicts with " +
                    $"'{existingPersisted}' / '{existingRuntime}'");
            }

            _toRuntime[runtimeKey] = runtime;
            _toPersisted[persistedKey] = persisted;
        }
    }

    public string? ToRuntimeSourceId(
        WorkspaceSourceDomain domain, string viewInstance, string persistedSourceId)
        => _toRuntime.GetValueOrDefault(CompositeKey(domain, viewInstance, persistedSourceId));

    public string? ToPersistedSourceId(
        WorkspaceSourceDomain domain, string viewInstance, string runtimeSourceId)
        => _toPersisted.GetValueOrDefault(CompositeKey(domain, viewInstance, runtimeSourceId));

    internal static string CompositeKey(
        WorkspaceSourceDomain domain, string viewInstance, string id)
        => domain + "\u001f" + viewInstance + "\u001f" + id;
}
```

协调器两个调用点先接线到空 context（身份映射后续任务安装）：

```csharp
// WorkspaceCoordinator.BuildViewEntries
var originalState = original is not null && original.TypeId == typeId
    ? original.State
    : new JsonObject();
state = codec.Capture(id, originalState, BuildViewStateContext());

// WorkspaceCoordinator.MaterializeOne
codec.Apply(view.InstanceId, view.State.DeepClone(), BuildViewStateContext());

// WorkspaceCoordinator
private IWorkspaceSourceIdentityResolver _sourceResolver = WorkspaceSourceIdentityResolver.Empty;

private WorkspaceViewStateContext BuildViewStateContext()
    => new(_sourceResolver, _persistedSourceIdRemap, _unresolvedPersistedSourceIds);

private Dictionary<string, string> _persistedSourceIdRemap = new(StringComparer.Ordinal);
private HashSet<string> _unresolvedPersistedSourceIds = new(StringComparer.Ordinal);
```

所有测试 fake 同步三参签名；NSubstitute 的 setup 改为：

```csharp
codec.Capture("trace", Arg.Any<JsonNode>(), Arg.Any<WorkspaceViewStateContext>())
    .Returns(JsonNode.Parse("""{"zoom":3}""")!);
```

`HugeStateCodec` / `MarkDirtyOnCaptureCodec` 的 `Capture` 签名加两参；`Apply` 加 context；新增空实现的 `RemapPersistedSourceIds`（返回 `state.DeepClone()`）。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceSourceIdentityResolverTests|FullyQualifiedName~WorkspaceCoordinatorTests|FullyQualifiedName~WorkspaceDirtyExitTests"`
Expected: PASS（既有 codec 未知字段断言全部保留）。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/WorkspaceViewStateCodec.cs \
  src/PeakCan.Host.App/Workspace/Recovery/WorkspaceSourceIdentityResolver.cs \
  src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs \
  tests/PeakCan.Host.App.Tests/Workspace/
git commit -m "feat(workspace): extend view state codec contract with identity context"
```

---

### Task 2: 保存侧 runtime↔persisted 映射

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceSourceIdentityMap.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceLiveProjection.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceLiveProjectionTests.cs`

**Interfaces:**
- Consumes: `WorkspaceBindingAssignment(Bindings, RuntimeSourceIds, Warnings)`。
- Produces: `WorkspaceSourceIdentityMap(RuntimeToPersisted, PersistedToRuntime)`，键为 `WorkspaceSourceIdentityResolver.CompositeKey(domain, viewInstance, id)`；`WorkspaceLiveProjectionResult.SourceIdentity`。

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public void Project_Exposes_Runtime_To_Persisted_Identity_Map()
{
    var live = new[]
    {
        new WorkspaceLiveSource(
            WorkspaceSourceDomain.TraceViewer, "traceviewer", "rt-1",
            "bundle-src-1", null, 0, "A", null, "a.asc"),
        new WorkspaceLiveSource(
            WorkspaceSourceDomain.Replay, "replay", "replay",
            null, null, 1, "B", null, "b.asc"),
    };

    var result = WorkspaceLiveProjection.Project(
        WorkspaceResourceParseResult.Empty, live, @"C:\ws\ws.pcworkspace.json",
        () => "src:11111111-1111-1111-1111-111111111111",
        () => "resource:1");

    result.SourceIdentity.RuntimeToPersisted.Should().HaveCount(2);
    var traceKey = WorkspaceSourceIdentityResolver.CompositeKey(
        WorkspaceSourceDomain.TraceViewer, "traceviewer", "rt-1");
    result.SourceIdentity.RuntimeToPersisted[traceKey]
        .Should().Be("src:11111111-1111-1111-1111-111111111111");
    result.SourceIdentity.PersistedToRuntime[
        WorkspaceSourceIdentityResolver.CompositeKey(
            WorkspaceSourceDomain.TraceViewer, "traceviewer",
            "src:11111111-1111-1111-1111-111111111111")]
        .Should().Be("rt-1");
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceLiveProjectionTests"`
Expected: 编译失败（`SourceIdentity` 不存在）。

- [ ] **Step 3: 实现映射**

```csharp
// WorkspaceSourceIdentityMap.cs
using PeakCan.Host.App.Workspace.Layout;

namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>
/// 保存侧/打开侧共享的复合键双向映射。键固定为 domain + viewInstance + id，
/// 不允许裸双向字典——TraceViewer 之外的域将来加入时不会串键。
/// </summary>
public sealed record WorkspaceSourceIdentityMap(
    IReadOnlyDictionary<string, string> RuntimeToPersisted,
    IReadOnlyDictionary<string, string> PersistedToRuntime)
{
    public static WorkspaceSourceIdentityMap Empty { get; } = new(
        new Dictionary<string, string>(StringComparer.Ordinal),
        new Dictionary<string, string>(StringComparer.Ordinal));

    public static WorkspaceSourceIdentityMap FromAssignment(WorkspaceBindingAssignment assignment)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        var runtimeToPersisted = new Dictionary<string, string>(StringComparer.Ordinal);
        var persistedToRuntime = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var binding in assignment.Bindings)
        {
            if (!assignment.RuntimeSourceIds.TryGetValue(binding.Key, out var runtime))
                continue;
            var runtimeKey = WorkspaceSourceIdentityResolver.CompositeKey(
                binding.Domain, binding.ViewInstance, runtime);
            var persistedKey = WorkspaceSourceIdentityResolver.CompositeKey(
                binding.Domain, binding.ViewInstance, binding.PersistedSourceId);
            if (!runtimeToPersisted.TryAdd(runtimeKey, binding.PersistedSourceId))
                throw new InvalidOperationException(
                    $"workspace source identity is not one-to-one: runtime '{runtime}'");
            if (!persistedToRuntime.TryAdd(persistedKey, runtime))
                throw new InvalidOperationException(
                    $"workspace source identity is not one-to-one: persisted '{binding.PersistedSourceId}'");
        }

        return new WorkspaceSourceIdentityMap(runtimeToPersisted, persistedToRuntime);
    }

    /// <summary>打开侧：binding.Key → runtime id 与 binding 列表合成映射；缺失项不进入映射。</summary>
    public static WorkspaceSourceIdentityMap FromBindingRuntimeMap(
        IReadOnlyList<WorkspaceSessionBinding> bindings,
        IReadOnlyDictionary<string, string> bindingRuntimeSourceIds)
    {
        var runtimeToPersisted = new Dictionary<string, string>(StringComparer.Ordinal);
        var persistedToRuntime = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var binding in bindings)
        {
            if (!bindingRuntimeSourceIds.TryGetValue(binding.Key, out var runtime)) continue;
            var runtimeKey = WorkspaceSourceIdentityResolver.CompositeKey(
                binding.Domain, binding.ViewInstance, runtime);
            var persistedKey = WorkspaceSourceIdentityResolver.CompositeKey(
                binding.Domain, binding.ViewInstance, binding.PersistedSourceId);
            if (!runtimeToPersisted.TryAdd(runtimeKey, binding.PersistedSourceId)
                || !persistedToRuntime.TryAdd(persistedKey, runtime))
            {
                throw new InvalidOperationException(
                    $"workspace source identity is not one-to-one: " +
                    $"persisted '{binding.PersistedSourceId}' / runtime '{runtime}'");
            }
        }

        return new WorkspaceSourceIdentityMap(runtimeToPersisted, persistedToRuntime);
    }

    public WorkspaceSourceIdentityResolver ToResolver()
        => WorkspaceSourceIdentityResolver.FromMap(this);
}

// WorkspaceSourceIdentityResolver.cs（本任务追加；Task 1 的类内新方法）
public static WorkspaceSourceIdentityResolver FromMap(WorkspaceSourceIdentityMap map)
{
    ArgumentNullException.ThrowIfNull(map);
    var pairs = new List<(WorkspaceSourceDomain, string, string, string)>();
    foreach (var (composite, runtime) in map.PersistedToRuntime)
    {
        var parts = composite.Split('\u001f');
        if (parts.Length != 3 || !Enum.TryParse<WorkspaceSourceDomain>(parts[0], out var domain))
            throw new InvalidOperationException(
                $"invalid workspace source identity key: '{composite}'");
        pairs.Add((domain, parts[1], parts[2], runtime));
    }

    return new WorkspaceSourceIdentityResolver(pairs);
}
```

`WorkspaceLiveProjectionResult` 增加 `WorkspaceSourceIdentityMap SourceIdentity`，`Project` 末尾返回 `WorkspaceSourceIdentityMap.FromAssignment(assignment)`。

- [ ] **Step 4: 跑测试通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceLiveProjectionTests"`
Expected: PASS。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Recovery/WorkspaceSourceIdentityMap.cs \
  src/PeakCan.Host.App/Workspace/Recovery/WorkspaceLiveProjection.cs \
  tests/PeakCan.Host.App.Tests/Workspace/WorkspaceLiveProjectionTests.cs
git commit -m "feat(workspace): expose stable source identity map from live projection"
```

---

### Task 3: 打开侧 staging 映射与 raw occurrence

**Files:**
- Modify: `src/PeakCan.Host.App/Services/Trace/TraceSessionService.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceStagedSession.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceRecoveryHost.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStagingTests.cs`

**Interfaces:**
- Produces:
  - `TraceSourceStagingResult(int Index, string Path, string? RuntimeSourceId, string? Error)`；
    `TraceSessionStaging.RawSourceResults`（与 `StageSourcesAsync` 输入顺序一一对应）。
  - `WorkspaceStagedSession.BindingRuntimeSourceIds`（binding.Key → runtime id）、`UnresolvedBindingKeys`、`SourceIdentity`（`WorkspaceSourceIdentityMap`）。

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public async Task StageSources_Records_Raw_Results_By_Input_Occurrence()
{
    var ascA = Asc("dup.asc");
    var ascB = Asc("dup.asc"); // 同名不同目录（覆盖 occurrence 而非文件名）
    var (service, _, _) = MakeService();

    var staging = await service.StageSourcesAsync([ascA, ascB, Path.Combine(_dir, "missing.asc")]);

    staging.RawSourceResults.Should().HaveCount(3);
    staging.RawSourceResults[0].Index.Should().Be(0);
    staging.RawSourceResults[0].Path.Should().Be(ascA);
    staging.RawSourceResults[0].RuntimeSourceId.Should().NotBeNullOrEmpty();
    staging.RawSourceResults[1].RuntimeSourceId.Should().NotBeNullOrEmpty();
    staging.RawSourceResults[0].RuntimeSourceId.Should()
        .NotBe(staging.RawSourceResults[1].RuntimeSourceId);
    staging.RawSourceResults[2].RuntimeSourceId.Should().BeNull();
    staging.RawSourceResults[2].Error.Should().NotBeNullOrEmpty();
}

[Fact]
public async Task StageAsync_Maps_Raw_Bindings_To_Runtime_By_Occurrence()
{
    var ascA = Asc("same.asc");
    var ascB = Asc("same.asc");
    var (service, library, _) = MakeService();
    var replay = MakeReplay();
    var host = new WorkspaceRecoveryHost(
        service, replay, library, Substitute.For<IWorkspaceContentHasher>());
    var bindings = new[]
    {
        NewBinding("r1", WorkspaceSourceDomain.TraceViewer, "src:a"),
        NewBinding("r2", WorkspaceSourceDomain.TraceViewer, "src:b"),
    };
    var plan = NewPlan(bindings);
    var inspection = NewInspection(("r1", ascA), ("r2", ascB));

    var staged = await host.StageAsync(inspection, plan, WorkspaceDecisionSet.Empty);

    staged.BindingRuntimeSourceIds[bindings[0].Key].Should().NotBeNullOrEmpty();
    staged.BindingRuntimeSourceIds[bindings[1].Key].Should().NotBeNullOrEmpty();
    staged.BindingRuntimeSourceIds[bindings[0].Key]
        .Should().NotBe(staged.BindingRuntimeSourceIds[bindings[1].Key]);
    staged.SourceIdentity.PersistedToRuntime[
        WorkspaceSourceIdentityResolver.CompositeKey(
            WorkspaceSourceDomain.TraceViewer, "v", "src:a")]
        .Should().Be(staged.BindingRuntimeSourceIds[bindings[0].Key]);
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceStagingTests"`
Expected: 编译失败（`RawSourceResults` / `BindingRuntimeSourceIds` 不存在）。

- [ ] **Step 3: 实现**

```csharp
// TraceSessionService.cs
public sealed record TraceSourceStagingResult(
    int Index, string Path, string? RuntimeSourceId, string? Error);

// TraceSessionStaging（既有类内追加这一个成员；其余成员不变）
internal List<TraceSourceStagingResult> RawSourceResults { get; } = [];
```

`StageSourcesAsync` 改为按下标循环：

```csharp
for (var index = 0; index < paths.Count; index++)
{
    var path = paths[index];
    ct.ThrowIfCancellationRequested();
    try
    {
        var loaded = await stagingRegistry.LoadAsync(path, ct).ConfigureAwait(true);
        staging.RawSourceResults.Add(new(index, path, loaded.SourceId, null));
        if (firstLoaded) { staging.MigratedMasterSourceId = loaded.SourceId; firstLoaded = false; }
    }
    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException
        or ReplayException)
    {
        staging.MissingPaths.Add(path);
        staging.RawSourceResults.Add(new(index, path, null, ex.Message));
        staging.Warnings.Add($"RawSourceMissing:{path}");
        LogSourceMissing(_logger, path, ex);
    }
}
```

`WorkspaceStagedSession` 构造函数末尾追加：

```csharp
// WorkspaceStagedSession：替换既有 ctor 与新增属性
internal WorkspaceStagedSession(
    TraceSessionStaging? trace, ReplayStaging? replay, IReadOnlyList<string> warnings,
    IReadOnlyList<WorkspaceSessionBinding>? bindings = null,
    IReadOnlyList<string>? restoredResourceIds = null,
    IReadOnlyList<string>? restoredBindingKeys = null,
    IReadOnlyDictionary<string, string>? bindingRuntimeSourceIds = null,
    IReadOnlyList<string>? unresolvedBindingKeys = null)
{
    Trace = trace;
    Replay = replay;
    Warnings = warnings;
    Bindings = bindings ?? [];
    RestoredResourceIds = restoredResourceIds ?? [];
    RestoredBindingKeys = restoredBindingKeys ?? [];
    BindingRuntimeSourceIds = bindingRuntimeSourceIds
        ?? new Dictionary<string, string>(StringComparer.Ordinal);
    UnresolvedBindingKeys = unresolvedBindingKeys ?? [];
    SourceIdentity = WorkspaceSourceIdentityMap.FromBindingRuntimeMap(
        Bindings, BindingRuntimeSourceIds);
}

public IReadOnlyDictionary<string, string> BindingRuntimeSourceIds { get; }
public IReadOnlyList<string> UnresolvedBindingKeys { get; }
public WorkspaceSourceIdentityMap SourceIdentity { get; }
```

`WorkspaceSourceIdentityMap.FromBindingRuntimeMap` 按 binding.Key 查 runtime，生成双向复合键映射；找不到的 binding 不进入映射（由 `UnresolvedBindingKeys` 表达）。

`WorkspaceRecoveryHost.StageAsync`：

```csharp
var bindingRuntime = new Dictionary<string, string>(StringComparer.Ordinal);
var unresolved = new List<string>();

// bundle 分支
foreach (var status in bundleGroup)
{
    var bundleSourceId = chosenSources.GetValueOrDefault(status.Binding.Key)
        ?? status.Binding.BundleSourceId;
    if (bundleSourceId is not null
        && traceStaging.BundleToRuntimeSourceIds.TryGetValue(bundleSourceId, out var runtime))
    {
        bindingRuntime[status.Binding.Key] = runtime;
    }
    else if (!restoredBindingKeys.Contains(status.Binding.Key))
    {
        unresolved.Add(status.Binding.Key);
    }
}

// raw 分支：按输入顺序消费同路径 occurrence
var pools = traceStaging.RawSourceResults
    .GroupBy(r => Path.GetFullPath(r.Path), StringComparer.OrdinalIgnoreCase)
    .ToDictionary(g => g.Key, g => new Queue<TraceSourceStagingResult>(g),
        StringComparer.OrdinalIgnoreCase);
foreach (var (resourceId, path) in rawPaths)
{
    var group = traceGroups.First(g => g.Key == resourceId);
    var full = Path.GetFullPath(path);
    TraceSourceStagingResult? match = null;
    if (pools.TryGetValue(full, out var queue) && queue.Count > 0)
        match = queue.Dequeue();
    if (match?.RuntimeSourceId is { } runtime)
    {
        foreach (var status in group)
            bindingRuntime[status.Binding.Key] = runtime;
    }
    else
    {
        foreach (var status in group)
            unresolved.Add(status.Binding.Key);
    }
}

// Replay：绑定的运行时 id 固定为 "replay"
foreach (var status in supported)
    bindingRuntime[status.Binding.Key] = "replay";
```

返回时传入 `bindingRuntime` 和 `unresolved.Distinct()`。

- [ ] **Step 4: 跑测试通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceStagingTests"`
Expected: PASS。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Services/Trace/TraceSessionService.cs \
  src/PeakCan.Host.App/Workspace/Recovery/WorkspaceStagedSession.cs \
  src/PeakCan.Host.App/Workspace/Recovery/WorkspaceRecoveryHost.cs \
  tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStagingTests.cs
git commit -m "feat(workspace): map staged bindings to runtime sources by occurrence"
```

---

### Task 4: 协调器安装 resolver、UseAsNew remap 与生命周期

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceCoordinatorTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStagingTests.cs`

**Interfaces:**
- Consumes: `WorkspaceStagedSession.SourceIdentity`、`BindingRuntimeSourceIds`、`UnresolvedBindingKeys`。
- Produces: `WorkspaceCoordinator` 在 Commit 成功后安装 `_sourceResolver`、`_unresolvedPersistedSourceIds`；`OpenAsync`/`NewAsync`/`ApplyStartup` 的 teardown 点清空。

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public async Task Open_Installs_Resolver_For_Apply_And_Caps_Capture_Without_Runtime_Guid()
{
    var (coordinator, host, codec) = NewCoordinatorWithRecovery();
    var document = WorkspaceStartupDocuments.OneRawBinding();
    var source = WriteDocument(document);
    host.StageAsync(Arg.Any<WorkspaceRecoveryInspection>(),
            Arg.Any<WorkspaceRestorePlan>(), Arg.Any<WorkspaceDecisionSet>(),
            Arg.Any<CancellationToken>())
        .Returns(StagedWithBinding(
            WorkspaceSourceDomain.TraceViewer, "src:a", "runtime-fixed", "traceviewer"));

    var opened = await coordinator.OpenAsync(source, null);

    opened.Ok.Should().BeTrue(opened.Message);
    codec.AppliedContexts.Should().ContainSingle(
        "真实 Open 的 RestoreDocument 会调用 codec.Apply");
    codec.AppliedContexts[0].Sources.ToRuntimeSourceId(
        WorkspaceSourceDomain.TraceViewer, "traceviewer", "src:fixed")
        .Should().Be("runtime-fixed");
}
```

`NewCoordinatorWithRecovery` 是本任务新增的局部夹具：`WorkspaceRecoveryHost` 用 NSubstitute（`InspectAsync` 返回空 inspection、`StageAsync` 返回可配置 staged、`Commit` 记录），`IWorkspaceContentHasher` 返回稳定指纹。`StagedWithBinding` 构造 `WorkspaceStagedSession`（InternalsVisibleTo 可用 internal ctor）并带 `BindingRuntimeSourceIds`。

本任务还要补齐 §6.2 的其余用例（名称完整，fixture 规则如下）：

- `SameFile_MultipleBindings_MapsByPersistedId`：同路径两个 raw 输入，两个 binding 的 runtime id 必须不同。
- `Bundle_MultiSource_BindingToRuntime`：bundle 内两个源，各自 binding 映射到各自 runtime。
- `CandidateChoice_RemapsToChosenSource`：候选选择写回 `bundleSourceId` 后，resolver 指向所选 runtime。
- `Relocate_UseNew_DoNotChangePersistedId`：只改资源路径/指纹，binding 的 `persistedSourceId` 不变。
- `UseAsNew_RemapsHiddenPinnedViewState`：hidden 与 `_pinnedViewStates` 的 state 都调用 `RemapPersistedSourceIds`。
- `SaveAs_KeepsIdentity_ChangesOnlyPaths`：SaveAs 后 resolver 不变，`resources[].path` 变。
- `Capture_UnresolvedSource_KeepsOriginal_WritesNoRuntimeGuid`：codec Capture 输出的 JSON 不含 `runtime-` 前缀。
- `Apply_UnresolvedSource_SkipsAndKeepsOriginal`：空 resolver Apply 只登记 Pending，不清空原文。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceCoordinatorTests.Open_Installs_Resolver"`
Expected: FAIL（resolver 仍为空）。

- [ ] **Step 3: 实现安装与清理**

在 `OpenAsync` 的 commit 成功分支（`restoredCommitted == true`）后：

```csharp
// staged 在 commit 后会被置 null；身份映射必须提前捕获成局部变量。
var stagedSourceIdentity = staged?.SourceIdentity
    ?? WorkspaceSourceIdentityMap.Empty;
var stagedUnresolvedKeys = staged?.UnresolvedBindingKeys ?? [];

_sourceResolver = stagedSourceIdentity.ToResolver();
_pinnedViewStates.Clear();
_unresolvedPersistedSourceIds = stagedUnresolvedKeys
    .Select(key => WorkingBindingByKey(workingDocument, key)?.PersistedSourceId)
    .Where(id => id is not null)
    .Select(id => id!)
    .ToHashSet(StringComparer.Ordinal);
```

`WorkingBindingByKey` 是对 `workingDocument.SessionBindings` 的安全解析（复用 `BindingKeyOf` 口径），找不到返回 null：

```csharp
private static WorkspaceSessionBinding? WorkingBindingByKey(
    WorkspaceDocument document, string bindingKey)
{
    try
    {
        return WorkspaceResourceDocument.Parse(document).Bindings
            .FirstOrDefault(binding => binding.Key == bindingKey);
    }
    catch (Exception)
    {
        return null;
    }
}
```

这里捕获的是“解析失败返回 null”的结构化降级：调用方只在 Commit 成功后的已知有效文档上使用；解析异常不得向上冒泡打断恢复记账。若 `WorkspaceResourceDocument.Parse` 对无效输入抛的是 `WorkspaceDocumentException`，只捕获该类型，不要 `catch (Exception)` 吞掉编程错误。

teardown 点（`OpenAsync` 的 `ResetCapturedProjection()` 之后、`NewAsync` 与 `BeginStartup` 开头）追加：

```csharp
_sourceResolver = WorkspaceSourceIdentityResolver.Empty;
_persistedSourceIdRemap.Clear();
_unresolvedPersistedSourceIds.Clear();
```

UseAsNew 迁移后、`RestoreDocument` 之前，对所有声明 codec 的视图（含 hidden）执行一次 remap：

```csharp
if (persistedIdRemap.Count > 0)
{
    var views = new List<WorkspaceViewEntry>(workingDocument.Views.Count);
    foreach (var view in workingDocument.Views)
    {
        views.Add(_codecs.TryGet(view.TypeId, out var codec) && codec is not null
            ? view with { State = codec.RemapPersistedSourceIds(view.State, persistedIdRemap) }
            : view);
    }

    foreach (var id in _pinnedViewStates.Keys.ToList())
    {
        var typeId = _shell.LiveViews.FirstOrDefault(v => v.InstanceId == id)?.TypeId;
        if (typeId is not null && _codecs.TryGet(typeId, out var pinnedCodec) && pinnedCodec is not null)
            _pinnedViewStates[id] = pinnedCodec.RemapPersistedSourceIds(
                _pinnedViewStates[id], persistedIdRemap);
    }

    workingDocument = workingDocument with { Views = views };
    _persistedSourceIdRemap = new Dictionary<string, string>(
        persistedIdRemap, StringComparer.Ordinal);
}
```

`persistedIdRemap` 由 `bindingKeyRemap` 推导：`binding:{domain}:{oldId}` → `binding:{domain}:{newId}`，只保留 oldId 不同的项。

- [ ] **Step 4: 跑测试通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceCoordinatorTests|FullyQualifiedName~WorkspaceStagingTests"`
Expected: PASS。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs \
  tests/PeakCan.Host.App.Tests/Workspace/
git commit -m "feat(workspace): install source resolver after commit and remap use-as-new state"
```

---

### Task 5: 抽出 `FinalizeRestoredDocument`（Open 先行）

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceCoordinatorTests.cs`

**Interfaces:**
- Produces:
  - `private FinalizeOutcome FinalizeRestoredDocument(WorkspaceDocument document, IReadOnlyList<string> restoredResourceIds, IReadOnlyList<string> restoredBindingKeys, IReadOnlyDictionary<string,string>? bindingKeyRemap, bool decisionsApplied, bool startup, string path, List<string> warnings)`
  - `FinalizeOutcome(bool Complete, bool DecisionDirty, List<string> Warnings)`
  - `public event Action<string?>? WorkspacePathCommitted`（Task 9 接壳）。

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public async Task Open_Uses_Shared_Finalize_Bookkeeping()
{
    var (coordinator, shell, session, path) = NewCoordinator();
    var document = DocumentWithResourcesAndState(); // 1 个 resource + 1 个 binding
    var source = WriteDocument(document);
    var codecs = new RecordingCodecRegistry(); // Capture 返回 originalState
    coordinator = coordinator.WithCodecs(codecs.Registry);
    shell.MaterializeHandler = id => codecs.RaiseApplied(id);
    string? committedPath = null;
    coordinator.WorkspacePathCommitted += p => committedPath = p;

    var result = await coordinator.OpenAsync(source, null);

    result.Ok.Should().BeTrue(result.Message);
    committedPath.Should().Be(source, "壳身份只由 Finalize 统一提交");
    session.CurrentPath.Should().Be(source);
    session.IsDirty.Should().BeFalse("无资源决策写回时完整成功必须 clean");
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceCoordinatorTests.Open_Uses_Shared_Finalize"`
Expected: FAIL（事件不存在，路径仍由壳层/旧逻辑处理）。

- [ ] **Step 3: 抽取实现**

把 `OpenAsync` 从 commit 之后到返回的记账搬进新方法，Open 只保留：

```csharp
var finalized = FinalizeRestoredDocument(
    workingDocument,
    _restoredResourceIds.ToList(),
    _restoredBindingKeys.ToList(),
    bindingKeyRemap,
    decisionsApplied: migrationApplied || locatorApplied || bindingChoiceApplied,
    startup: false, path, warnings);
if (!finalized.Complete)
    return new WorkspaceOpenResult(false, null,
        "工作区仅部分恢复；已进入未命名脏状态，保存将以当前 live 布局为准",
        finalized.Warnings, null);
return new WorkspaceOpenResult(true, null, null, finalized.Warnings, path);
```

`FinalizeRestoredDocument` 内部顺序固定：

1. 用最终 restored 集合 `CaptureOriginal`（restore-aware；只保留未恢复项）；
2. `_currentDocument = document`；
3. Complete：`_partialRestore = false`；`_session.SetWorkspace(path)`；若 `decisionsApplied` 则 `_session.MarkDirty()`；
4. Partial：`_partialRestore = true`；`_session.BeginPartialSwitch()`；
5. 只有 Complete 才 `RecordRecent(path)` 并 `WorkspacePathCommitted?.Invoke(path)`；Partial 触发 `WorkspacePathCommitted?.Invoke(null)`；
6. 返回 `FinalizeOutcome(Complete: !partial, DecisionDirty: decisionsApplied, Warnings: warnings)`。

- [ ] **Step 4: 全量 Open 定向测试通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceCoordinatorTests|FullyQualifiedName~WorkspaceOpen|FullyQualifiedName~WorkspaceDirtyExitTests"`
Expected: PASS（行为不变；只多一条路径提交事件）。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs \
  tests/PeakCan.Host.App.Tests/Workspace/WorkspaceCoordinatorTests.cs
git commit -m "refactor(workspace): extract shared restored-document finalize contract"
```

---

## Phase B：启动恢复

> 依赖说明：本阶段先用 recording codec 验证状态机与记账；真实的 TraceViewer codec/viewport 断言在 Phase C 完成后由 Task 16 补齐。Task 6 先落 `WorkspaceRestoreGate` 的 `Close`/`IsClosed` 骨架，Task 17 再补排他 API 并接 AutoSaver。

### Task 6: 启动 S1–S2、门闩关闭与 Outcome

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceRestoreGate.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceSession.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs`
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`（最小调用点切换）
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStartupTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceSessionTests.cs`（若无则并入 `WorkspaceCoordinatorTests`）

**Interfaces:**
- Produces:
  - `public enum WorkspaceStartupOutcome { None, Failed, Applied }`
  - `public sealed record WorkspaceStartupResolution(WorkspaceStartupOutcome Outcome, string? Path, bool NeedsAsyncCompletion, IReadOnlyList<string> Warnings, string? Message)`
  - `WorkspaceCoordinator.BeginStartup(WorkspaceDocument document, string path)` → `WorkspaceStartupResolution`
  - `WorkspaceCoordinator.StartupOutcome { get; }`、`event Action<string?>? WorkspacePathCommitted`
  - `WorkspaceRestoreGate`（`Close()`、`bool IsClosed`；Task 17 扩展）

- [ ] **Step 1: 写失败测试**

```csharp
// tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStartupTests.cs
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.App.Workspace.Registry;
using Xunit;
using static PeakCan.Host.App.Tests.Workspace.WorkspaceTestData;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceStartupTests
{
    private static WorkspaceDocument Doc(JsonArray? resources = null, JsonArray? bindings = null)
        => new(1, "ws", null,
            [new WorkspaceViewEntry("trace", "trace", WorkspaceLifecycle.Visible,
                new JsonObject(), null)],
            new WorkspaceDockTree(null, null, [], null), null,
            resources ?? new JsonArray(), bindings ?? new JsonArray(),
            null, null, new JsonArray(), new JsonObject(), null, null);

    private static WorkspaceCoordinator NewCoordinator(
        out TestWorkspaceShellAdapter shell, out WorkspaceSession session, out WorkspaceRestoreGate gate)
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var store = new WorkspaceStore(new WorkspaceFileStore());
        shell = new TestWorkspaceShellAdapter();
        session = new WorkspaceSession();
        gate = new WorkspaceRestoreGate();
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), new WorkspaceViewRegistry(),
            new WorkspaceViewStateCodecRegistry(), session, shell,
            new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance,
            recoveryHost: Substitute.For<IWorkspaceRecoveryHost>(),
            choicePrompt: Substitute.For<IWorkspaceResourceChoicePrompt>(),
            contentHasher: Substitute.For<IWorkspaceContentHasher>());
        return coordinator.WithRestoreGateForTest(gate);
    }

    [Fact]
    public void Startup_ParseFailure_DoesNotCloseLatch_AndDoesNotApplyDocument()
    {
        var coordinator = NewCoordinator(out var shell, out var session, out var gate);
        var bad = Doc(
            resources: [JsonNode.Parse("""{"id":"r1","kind":"dbc","path":"a.dbc","fingerprint":"md5:bad"}""")]!.AsArray(),
            bindings: new JsonArray());

        var resolution = coordinator.BeginStartup(bad, @"C:\ws\ws.pcworkspace.json");

        resolution.Outcome.Should().Be(WorkspaceStartupOutcome.Failed);
        gate.IsClosed.Should().BeFalse("解析失败必须保持 NormalStartup");
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
        shell.Adopted.Should().BeEmpty("坏文档不得进入骨架恢复");
        session.CurrentPath.Should().BeNull();
    }

    [Fact]
    public void Startup_ValidResources_ClosesLatch_AndWaitsForAsyncCompletion()
    {
        var coordinator = NewCoordinator(out var shell, out _, out var gate);
        var doc = Doc(
            resources: [JsonNode.Parse("""{"id":"r1","kind":"asc","path":"a.asc"}""")]!.AsArray(),
            bindings: [JsonNode.Parse(
                """{"resourceId":"r1","viewInstance":"trace","sourceDomain":"TraceViewer","persistedSourceId":"src:11111111-1111-1111-1111-111111111111"}""")]!.AsArray());

        var resolution = coordinator.BeginStartup(doc, @"C:\ws\ws.pcworkspace.json");

        resolution.Outcome.Should().Be(WorkspaceStartupOutcome.Applied);
        resolution.NeedsAsyncCompletion.Should().BeTrue();
        gate.IsClosed.Should().BeTrue("S1 解析成功即关门");
        coordinator.State.Should().Be(WorkspaceOperation.Restoring);
        shell.Adopted.Should().Contain(("trace", "trace", 1));
    }

    [Fact]
    public void Startup_NoResources_FinalizesSynchronously_AndCommitsPath()
    {
        var coordinator = NewCoordinator(out var shell, out var session, out var gate);
        string? committed = null;
        coordinator.WorkspacePathCommitted += p => committed = p;
        var doc = Doc();

        var resolution = coordinator.BeginStartup(doc, @"C:\ws\ws.pcworkspace.json");

        resolution.Outcome.Should().Be(WorkspaceStartupOutcome.Applied);
        resolution.NeedsAsyncCompletion.Should().BeFalse("9a 文档 S2 后直接 S6-C");
        gate.IsClosed.Should().BeTrue();
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
        session.CurrentPath.Should().Be(@"C:\ws\ws.pcworkspace.json");
        committed.Should().Be(@"C:\ws\ws.pcworkspace.json");
        session.IsDirty.Should().BeFalse();
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceStartupTests"`
Expected: 编译失败（`BeginStartup` / `WorkspaceRestoreGate` 不存在）。

- [ ] **Step 3: 实现**

```csharp
// WorkspaceRestoreGate.cs（本阶段骨架；Task 17 补排他 API）
namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>
/// 进程级恢复门闩。关门单向、不复位：一旦启动解析出工作区文档，
/// 旧 Trace/Replay AutoSaver 在本进程内不得再提示或应用快照。
/// </summary>
public sealed class WorkspaceRestoreGate
{
    private volatile bool _closed;

    public bool IsClosed => _closed;

    public void Close() => _closed = true;
}
```

`WorkspaceSession` 的恢复作用域改为可嵌套计数（Commit 与重放必须共同处于抑制区内）：

```csharp
private int _restoreDepth;

public bool IsRestoring => _restoreDepth > 0;

public void BeginRestore() => _restoreDepth++;

public void EndRestore()
{
    if (_restoreDepth > 0) _restoreDepth--;
}
```

协调器新增：

```csharp
public enum WorkspaceStartupOutcome { None, Failed, Applied }

public sealed record WorkspaceStartupResolution(
    WorkspaceStartupOutcome Outcome,
    string? Path,
    bool NeedsAsyncCompletion,
    IReadOnlyList<string> Warnings,
    string? Message);

private WorkspaceRestoreGate _restoreGate = new();
private WorkspaceDocument? _startupDocument;
private string? _startupPath;
private bool _startupPending;
private WorkspaceStartupOutcome _startupOutcome = WorkspaceStartupOutcome.None;

public WorkspaceStartupOutcome StartupOutcome => _startupOutcome;
public event Action<string?>? WorkspacePathCommitted;

/// <summary>测试探针：当前启动/打开操作的 token（关闭协议断言用）。</summary>
internal WorkspaceOperationToken? ActiveTokenForTest => _activeToken;

internal WorkspaceCoordinator WithRestoreGateForTest(WorkspaceRestoreGate gate)
{
    _restoreGate = gate ?? throw new ArgumentNullException(nameof(gate));
    return this;
}
```

`ApplyStartup` 替换为 `BeginStartup`（删除旧 void 方法；AppShell 调用点本任务同步改）：

```csharp
public WorkspaceStartupResolution BeginStartup(WorkspaceDocument document, string path)
{
    ArgumentNullException.ThrowIfNull(document);
    ArgumentException.ThrowIfNullOrEmpty(path);

    // teardown 点：旧会话身份/投影不得跨启动残留。
    ResetCapturedProjection();
    _failedViewInstances.Clear();
    _pinnedViewStates.Clear();
    _restoredResourceIds.Clear();
    _restoredBindingKeys.Clear();
    _sourceResolver = WorkspaceSourceIdentityResolver.Empty;
    _persistedSourceIdRemap.Clear();
    _unresolvedPersistedSourceIds.Clear();
    _startupDocument = null;
    _startupPath = null;
    _startupPending = false;
    _startupOutcome = WorkspaceStartupOutcome.None;

    // S1：有资源时先同步解析；失败保持 NormalStartup（门闩不关、不应用坏文档）。
    if (document.Resources.Count > 0 || document.SessionBindings.Count > 0)
    {
        WorkspaceResourceParseResult parsed;
        try
        {
            parsed = WorkspaceResourceDocument.Parse(document);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "workspace startup resource parse failed");
            return new WorkspaceStartupResolution(
                WorkspaceStartupOutcome.Failed, null, false, [], "资源结构解析失败");
        }

        if (parsed.Errors.Count > 0)
        {
            return new WorkspaceStartupResolution(
                WorkspaceStartupOutcome.Failed, null, false, parsed.Errors, parsed.Errors[0]);
        }
    }

    // S1 成功：同步关门；此后失败只能进 Partial，不得回 NormalStartup。
    _restoreGate.Close();
    _startupOutcome = WorkspaceStartupOutcome.Applied;
    _startupDocument = document;
    _startupPath = path;

    var token = new WorkspaceOperationToken(++_generation, CancellationToken.None);
    _activeToken = token;
    State = WorkspaceOperation.Restoring;
    _session.BeginRestore();
    try
    {
        List<string> warnings = [];
        var partial = RestoreDocument(document, token, out warnings);
        _currentDocument = document;

        if (document.Resources.Count == 0 && document.SessionBindings.Count == 0)
        {
            // 9a 文档：S2 即 S6-C。
            _session.EndRestore();
            _startupPending = false;
            var finalized = FinalizeRestoredDocument(
                document, [], [], null, decisionsApplied: false,
                startup: true, path, warnings);
            State = WorkspaceOperation.Idle;
            token.Cancel();
            return new WorkspaceStartupResolution(
                WorkspaceStartupOutcome.Applied, path, false,
                finalized.Warnings, null);
        }

        _startupPending = true;
        return new WorkspaceStartupResolution(
            WorkspaceStartupOutcome.Applied, path, true,
            warnings.Concat(partial ? ["StartupSkeletonPartial"] : []).ToList(), null);
    }
    catch (Exception ex)
    {
        _session.EndRestore();
        _logger.LogError(ex, "workspace startup skeleton restore failed");
        _startupPending = false;
        _startupOutcome = WorkspaceStartupOutcome.Applied;
        _partialRestore = true;
        _session.BeginPartialSwitch();
        _currentDocument = document;
        State = WorkspaceOperation.Idle;
        token.Cancel();
        return new WorkspaceStartupResolution(
            WorkspaceStartupOutcome.Applied, null, false, ["RestoreFailed"], ex.Message);
    }
}
```

注意：现有 `AppShell.OnSourceInitialized` 的 `coordinator.ApplyStartup(document, path)` 在本任务改为 `BeginStartup` 并暂存 resolution；完整接线在 Task 9。

- [ ] **Step 4: 跑测试通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceStartupTests|FullyQualifiedName~WorkspaceCoordinatorTests"`
Expected: PASS。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Recovery/WorkspaceRestoreGate.cs \
  src/PeakCan.Host.App/Workspace/Layout/WorkspaceSession.cs \
  src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs \
  src/PeakCan.Host.App/AppShell.xaml.cs \
  tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStartupTests.cs
git commit -m "feat(workspace): add startup skeleton phase and restore latch"
```

---

> `BeginStartup` 的每条返回路径都必须 `token.Cancel()`、清 `_activeToken`（仅当引用相等）并 `token.Dispose()`；与 `OpenAsync` 的 finally 同口径。异步完成路径由 `CompleteStartupRestoreAsync` 负责收尾。

### Task 7: 启动 S3–S6 资源管线与共用 Finalize

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStartupTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/TestWorkspaceShellAdapter.cs`（新增事件与 Raise 方法）

**Interfaces:**
- Produces: `Task<WorkspaceStartupCompletion> CompleteStartupRestoreAsync(Window? owner, CancellationToken ct = default)`；
  `WorkspaceStartupCompletion(WorkspaceStartupOutcome Outcome, bool Complete, IReadOnlyList<string> Warnings, string? Message)`。
- Consumes: `IWorkspaceRecoveryHost.InspectAsync/StageAsync/Commit`；`WorkspaceRestorePlanner.PlanAsync`；`WorkspaceDecisionPlanner.Validate`；`FinalizeRestoredDocument`。

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public async Task Startup_Complete_RestoresSources_ReplaysVisibleViews_AndBindsPath()
{
    var (coordinator, host, shell, session, gate, codec) = NewStartupFixture();
    var doc = StartupDocWithOneRawBinding();
    var path = WriteStartupDocument(doc);
    SetupHost(host, restored: true);
    var resolution = coordinator.BeginStartup(doc, path);
    resolution.NeedsAsyncCompletion.Should().BeTrue();

    var completion = await coordinator.CompleteStartupRestoreAsync(null);

    completion.Complete.Should().BeTrue(completion.Message);
    host.Received(1).Commit(Arg.Any<WorkspaceStagedSession>());
    codec.AppliedStates.Should().ContainSingle("visible codec 必须在 S5 重放一次");
    session.CurrentPath.Should().Be(path);
    session.IsDirty.Should().BeFalse();
    gate.IsClosed.Should().BeTrue();
    coordinator.State.Should().Be(WorkspaceOperation.Idle);
}

[Fact]
public async Task Startup_Partial_IsUntitledDirty_AndKeepsOriginal()
{
    var (coordinator, host, shell, session, _, _) = NewStartupFixture();
    var doc = StartupDocWithOneRawBinding();
    var path = WriteStartupDocument(doc);
    SetupHost(host, restored: false); // staging 未恢复该 binding

    coordinator.BeginStartup(doc, path);
    var completion = await coordinator.CompleteStartupRestoreAsync(null);

    completion.Complete.Should().BeFalse();
    session.CurrentPath.Should().BeNull("Partial 必须进入 untitled");
    session.IsDirty.Should().BeTrue();
    coordinator.IsPartialRestore.Should().BeTrue();
    coordinator.CurrentDocument!.SessionBindings.Count.Should().Be(1,
        "未恢复 binding 必须按 original 保留");
}

[Fact]
public async Task Startup_CommitFailure_DoesNotExposeRuntimeIds_AndStaysPartial()
{
    var (coordinator, host, _, session, _, codec) = NewStartupFixture();
    var doc = StartupDocWithOneRawBinding();
    var path = WriteStartupDocument(doc);
    SetupHost(host, restored: true);
    host.When(h => h.Commit(Arg.Any<WorkspaceStagedSession>()))
        .Do(_ => throw new InvalidOperationException("swap failed"));

    coordinator.BeginStartup(doc, path);
    var completion = await coordinator.CompleteStartupRestoreAsync(null);

    completion.Complete.Should().BeFalse();
    coordinator.IsPartialRestore.Should().BeTrue();
    codec.AppliedStates.Should().BeEmpty("Commit 失败不得重放");
    session.IsDirty.Should().BeTrue();
}
```

`NewStartupFixture` 建 coordinator + `Substitute.For<IWorkspaceRecoveryHost>()`，`SetupHost` 让 `InspectAsync` 返回空候选，`StageAsync` 返回带/不带 `BindingRuntimeSourceIds` 的 `WorkspaceStagedSession`（internal ctor 可用）。`codec` 是 recording codec，`Capture` 返回 originalState，`Apply` 记录 state/context。

**Complete 用例的 planner 前置**：`WorkspaceRestorePlanner.PlanAsync` 只有在 binding 命中可恢复候选时才进入 Resolved 分支。`SetupHost(restored: true)` 必须同时让 `InspectAsync` 返回一个与 binding 匹配的 `WorkspaceLocatorCandidate`（resource id + 相同 fingerprint），否则会走 `NeedsDecisions`，测试目标实际变成 Partial。`Startup_Partial` 用空候选是有意为之；两个 fixture 不得共用同一 inspection。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceStartupTests.Startup_Complete|FullyQualifiedName~WorkspaceStartupTests.Startup_Partial|FullyQualifiedName~WorkspaceStartupTests.Startup_CommitFailure"`
Expected: 编译失败（`CompleteStartupRestoreAsync` 不存在）。

- [ ] **Step 3: 实现启动续体**

```csharp
public sealed record WorkspaceStartupCompletion(
    WorkspaceStartupOutcome Outcome, bool Complete,
    IReadOnlyList<string> Warnings, string? Message);

public async Task<WorkspaceStartupCompletion> CompleteStartupRestoreAsync(
    Window? owner, CancellationToken ct = default)
{
    if (!_startupPending || _startupDocument is not { } document || _startupPath is not { } path)
        return new WorkspaceStartupCompletion(
            _startupOutcome, !_partialRestore, [], null);

    var token = _activeToken ?? throw new InvalidOperationException(
        "startup continuation without an active operation token");
    var warnings = new List<string>();
    WorkspaceStagedSession? staged = null;
    var decisionsApplied = false;
    var bindingKeyRemap = new Dictionary<string, string>(StringComparer.Ordinal);

    try
    {
        var parsed = WorkspaceResourceDocument.Parse(document);
        var inspection = await _recoveryHost!.InspectAsync(parsed, path, token.LinkedToken)
            .ConfigureAwait(true);
        if (!await ContinueStartupAsync(token, ct)) return StartupCancelled();

        var plan = await WorkspaceRestorePlanner.PlanAsync(
            parsed, path, _contentHasher!, inspection.CandidatesByBindingKey,
            token.LinkedToken).ConfigureAwait(true);
        warnings.AddRange(plan.Warnings);
        if (!await ContinueStartupAsync(token, ct)) return StartupCancelled();

        State = WorkspaceOperation.Preparing;
        staged = await _recoveryHost.StageAsync(
            inspection, plan, WorkspaceDecisionSet.Empty, token.LinkedToken)
            .ConfigureAwait(true);
        warnings.AddRange(staged.Warnings);
        if (!await ContinueStartupAsync(token, ct)) { staged.Dispose(); return StartupCancelled(); }

        if (plan.NeedsDecisions)
        {
            State = WorkspaceOperation.AwaitingResourceChoices;
            var choice = AskResourceChoices(plan, owner);
            if (choice.Cancelled)
            {
                staged.Dispose();
                return await FinalizeStartupPartialAsync(document, path, warnings,
                    "用户取消资源选择", token);
            }

            var decisions = new WorkspaceDecisionSet(choice.Resources, choice.Bindings);
            var (migration, errors) = WorkspaceDecisionPlanner.Validate(
                plan, decisions, parsed.Bindings, _session.NewPersistedSourceId);
            if (errors.Count > 0)
            {
                staged.Dispose();
                return await FinalizeStartupPartialAsync(document, path, warnings,
                    errors[0], token);
            }

            if (migration is not null || decisions.Resources.Count > 0
                || decisions.Bindings.Count > 0)
            {
                staged.Dispose();
                staged = await _recoveryHost.StageAsync(
                    inspection, plan, decisions, token.LinkedToken).ConfigureAwait(true);
                warnings.AddRange(staged.Warnings);
                if (!await ContinueStartupAsync(token, ct))
                {
                    staged.Dispose();
                    return StartupCancelled();
                }
            }

            if (migration is { Bindings.Count: > 0 })
            {
                bindingKeyRemap = migration.Bindings.ToDictionary(
                    m => m.OldKey, m => m.Updated.Key, StringComparer.Ordinal);
                // 与 OpenAsync 同一段重写：保留每条 binding 的未知字段。
                var updates = migration.Bindings.ToDictionary(
                    m => m.OldKey, m => m.Updated, StringComparer.Ordinal);
                var migratedBindings = new JsonArray();
                foreach (var node in document.SessionBindings)
                {
                    var key = BindingKeyOf(node);
                    migratedBindings.Add(key is not null && updates.TryGetValue(key, out var updated)
                        ? updated.ToJson()
                        : node?.DeepClone());
                }

                document = document with { SessionBindings = migratedBindings };
                decisionsApplied = true;
            }

            if (decisions.Resources.Any(d => d.Kind
                    is WorkspaceDecisionKind.Relocate or WorkspaceDecisionKind.UseNew))
            {
                document = await ApplyResourceLocatorUpdatesAsync(
                    document, decisions.Resources, path, token.LinkedToken).ConfigureAwait(true);
                decisionsApplied = true;
            }

            if (decisions.Bindings.Any(d => !string.IsNullOrWhiteSpace(d.RuntimeSourceId)))
            {
                document = ApplyBindingChoiceUpdates(document, decisions.Bindings);
                decisionsApplied = true;
            }

            State = WorkspaceOperation.Preparing;
        }

        // Commit/安装 resolver/重放/Finalize 是无 await 同步区：关闭请求不可能插进中间。
        if (!ContinueStartupSynchronously(token)) { staged.Dispose(); return StartupCancelled(); }
        var restoredResourceIds = staged.RestoredResourceIds;
        var restoredBindingKeys = staged.RestoredBindingKeys;
        var sourceIdentity = staged.SourceIdentity;
        var unresolvedKeys = staged.UnresolvedBindingKeys;
        try
        {
            _recoveryHost!.Commit(staged);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "workspace startup commit failed");
            staged.Dispose();
            staged = null;
            warnings.Add("CommitFailed");
            return await FinalizeStartupPartialAsync(
                document, path, warnings, "资源提交失败", token);
        }

        staged = null;
        _sourceResolver = sourceIdentity.ToResolver();
        _restoredResourceIds = restoredResourceIds.ToHashSet(StringComparer.Ordinal);
        _restoredBindingKeys = restoredBindingKeys
            .Select(key => bindingKeyRemap.GetValueOrDefault(key) ?? key)
            .ToHashSet(StringComparer.Ordinal);
        _unresolvedPersistedSourceIds = unresolvedKeys
            .Select(key => BindingPersistedIdOf(document, key))
            .Where(id => id is not null).Select(id => id!)
            .ToHashSet(StringComparer.Ordinal);

        ReplayVisibleViews(document, token);

        _session.EndRestore();
        var finalized = FinalizeRestoredDocument(
            document, _restoredResourceIds.ToList(), _restoredBindingKeys.ToList(),
            bindingKeyRemap, decisionsApplied, startup: true, path, warnings);
        _startupPending = false;
        State = WorkspaceOperation.Idle;
        token.Cancel();
        return new WorkspaceStartupCompletion(
            WorkspaceStartupOutcome.Applied, finalized.Complete,
            finalized.Warnings, finalized.Complete ? null : "工作区仅部分恢复");
    }
    catch (OperationCanceledException)
    {
        staged?.Dispose();
        return StartupCancelled();
    }
    catch (Exception ex)
    {
        _logger.LogError(ex, "workspace startup restore failed");
        staged?.Dispose();
        return await FinalizeStartupPartialAsync(document, path, warnings, ex.Message, token);
    }
}
```

`CompleteStartupRestoreAsync` 的成功/取消/部分恢复返回路径同样要清 `_activeToken` 并 `token.Dispose()`；`StartupCancelled` 与 `FinalizeStartupPartialAsync` 已 `token.Cancel()`，补引用清理即可。

关键辅助：

```csharp
private async Task<bool> ContinueStartupAsync(
    WorkspaceOperationToken token, CancellationToken ct)
{
    while (_startupClosePending && _startupCloseDecision is { } pending)
    {
        var decision = await pending.Task.ConfigureAwait(true);
        if (decision == WorkspaceStartupCloseDecision.Continue) continue;
        return false;
    }

    ct.ThrowIfCancellationRequested();
    return !token.IsCancelled;
}

private bool ContinueStartupSynchronously(WorkspaceOperationToken token)
    => !_startupClosePending && !token.IsCancelled;

private WorkspaceStartupCompletion StartupCancelled()
{
    _session.EndRestore();
    _startupPending = false;
    State = WorkspaceOperation.Idle;
    return new WorkspaceStartupCompletion(
        _startupOutcome, false, ["StartupCancelled"], "启动恢复已取消");
}

private async Task<WorkspaceStartupCompletion> FinalizeStartupPartialAsync(
    WorkspaceDocument document, string path, List<string> warnings, string message,
    WorkspaceOperationToken token)
{
    _session.EndRestore();
    _currentDocument = document;
    _restoredResourceIds.Clear();
    _restoredBindingKeys.Clear();
    _sourceResolver = WorkspaceSourceIdentityResolver.Empty;
    // 未恢复项必须按 original 保留；commit 失败时不得把回滚掉的 runtime id 写进 overlay。
    CaptureOverlayOriginal(document);
    _session.BeginPartialSwitch();
    _startupPending = false;
    State = WorkspaceOperation.Idle;
    token.Cancel();
    return new WorkspaceStartupCompletion(
        WorkspaceStartupOutcome.Applied, false,
        warnings.Concat(["StartupPartialRestore"]).ToList(), message);
}
```

`ReplayVisibleViews` 只对 visible 且声明 codec 的视图调用一次 `Apply(instanceId, state, context)`；hidden 不动。`BindingPersistedIdOf` 实现：

```csharp
private static string? BindingPersistedIdOf(WorkspaceDocument document, string bindingKey)
    => document.SessionBindings.OfType<JsonObject>()
        .FirstOrDefault(node => BindingKeyOf(node) == bindingKey) is { } obj
        && obj["persistedSourceId"] is JsonValue value
        && value.TryGetValue<string>(out var persisted)
            ? persisted
            : null;
```

`ReplayVisibleViews` 实现：

```csharp
private void ReplayVisibleViews(WorkspaceDocument document, WorkspaceOperationToken token)
{
    if (token.IsCancelled) return;
    foreach (var view in document.Views.Where(v =>
                 v.Lifecycle == WorkspaceLifecycle.Visible))
    {
        if (!_codecs.TryGet(view.TypeId, out var codec) || codec is null) continue;
        try
        {
            codec.Apply(view.InstanceId, view.State.DeepClone(), BuildViewStateContext());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "workspace startup replay failed for {Instance}", view.InstanceId);
            _failedViewInstances.Add(view.InstanceId);
            _pinnedViewStates[view.InstanceId] = view.State.DeepClone();
        }
    }
}
```

- [ ] **Step 4: 跑测试通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceStartupTests"`
Expected: PASS。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs \
  tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStartupTests.cs
git commit -m "feat(workspace): run staged resource recovery during startup"
```

---

### Task 8: 启动期间关闭协议

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs`
- Modify: `src/PeakCan.Host.App/AppShell.Workspace.cs`（Hooks 增加 ChooseSavePath）
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStartupTests.cs`

**Interfaces:**
- Produces:
  - `WorkspaceClosingHooks` 增加 `Func<Window?, string?>? ChooseSavePath = null`。
  - `WorkspaceCoordinator` 内部 `_startupClosePending`、`_startupCloseDecision`、`WorkspaceStartupCloseDecision { Continue, Save, Discard }`。
- Consumes: 既有 `HandleClosing`、`SaveCore`/`SaveAsCore`、`EndClosingAttempt`。

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public void Startup_CloseCancel_KeepsRestoring_TokenNotCancelled()
{
    var (coordinator, host, shell, session, _, _) = NewStartupFixture();
    var doc = StartupDocWithOneRawBinding();
    var path = WriteStartupDocument(doc);
    SetupHost(host, restored: true);
    coordinator.BeginStartup(doc, path);
    var token = coordinator.ActiveTokenForTest;
    coordinator.SetClosePromptForTest(new FixedClosePrompt(WorkspaceCloseChoice.Cancel));

    var decision = coordinator.HandleClosing(null, NoopHooks());

    decision.Should().Be(WorkspaceClosingDecision.Stay);
    coordinator.State.Should().Be(WorkspaceOperation.Restoring);
    token!.IsCancelled.Should().BeFalse("Cancel 不得取消启动 token");
}

[Fact]
public async Task Startup_CloseCancel_ThenStartupCanStillCommitAndFinalize()
{
    var (coordinator, host, _, session, _, _) = NewStartupFixture();
    var doc = StartupDocWithOneRawBinding();
    var path = WriteStartupDocument(doc);
    SetupHost(host, restored: true);
    coordinator.BeginStartup(doc, path);
    coordinator.SetClosePromptForTest(new FixedClosePrompt(WorkspaceCloseChoice.Cancel));
    coordinator.HandleClosing(null, NoopHooks());

    var completion = await coordinator.CompleteStartupRestoreAsync(null);

    completion.Complete.Should().BeTrue(completion.Message);
    session.CurrentPath.Should().Be(path);
    coordinator.State.Should().Be(WorkspaceOperation.Idle);
}

[Fact]
public void Startup_ClosePathChooserCancel_KeepsRestoring()
{
    var (coordinator, host, _, _, _, _) = NewStartupFixture();
    var doc = StartupDocWithOneRawBinding();
    coordinator.BeginStartup(doc, WriteStartupDocument(doc));
    coordinator.SetClosePromptForTest(new FixedClosePrompt(WorkspaceCloseChoice.Save));
    var hooks = NoopHooks() with { ChooseSavePath = _ => null };

    var decision = coordinator.HandleClosing(null, hooks);

    decision.Should().Be(WorkspaceClosingDecision.Stay);
    coordinator.State.Should().Be(WorkspaceOperation.Restoring);
}

[Fact]
public void Startup_CloseSaveFailure_StaysPartial_NoResume()
{
    var (coordinator, host, _, session, _, _) = NewStartupFixture();
    var doc = StartupDocWithOneRawBinding();
    coordinator.BeginStartup(doc, WriteStartupDocument(doc));
    coordinator.SetClosePromptForTest(new FixedClosePrompt(WorkspaceCloseChoice.Save));
    var hooks = NoopHooks() with { ChooseSavePath = _ => Path.Combine(
        Path.GetTempPath(), Guid.NewGuid().ToString("N"), "dir", "ws.pcworkspace.json") };

    var decision = coordinator.HandleClosing(null, hooks);

    decision.Should().Be(WorkspaceClosingDecision.Stay);
    coordinator.State.Should().Be(WorkspaceOperation.Idle, "保存失败必须释放 Closing");
    coordinator.ActiveTokenForTest!.IsCancelled.Should().BeTrue("Save 确认后启动 token 已取消");
    session.IsDirty.Should().BeTrue();
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceStartupTests.Startup_Close"`
Expected: FAIL（非 Idle 直接 Stay，或 Cancel 后 State 变 Idle）。

- [ ] **Step 3: 实现启动关闭分支**

`HandleClosing` 在既有 Idle 门禁之前插入：

```csharp
if (_startupPending
    && State is WorkspaceOperation.Restoring or WorkspaceOperation.AwaitingResourceChoices)
{
    return HandleStartupClosing(owner, hooks, onSaveFailure);
}
```

```csharp
private enum WorkspaceStartupCloseDecision { Continue, Save, Discard }

private bool _startupClosePending;
private TaskCompletionSource<WorkspaceStartupCloseDecision>? _startupCloseDecision;
private WorkspaceOperation _previousStartupState;
private (Window? Owner, WorkspaceClosingHooks Hooks, Action<WorkspaceSaveResult>? OnSaveFailure)?
    _deferredStartupClose;

private WorkspaceClosingDecision HandleStartupClosing(
    Window? owner, WorkspaceClosingHooks hooks, Action<WorkspaceSaveResult>? onSaveFailure)
{
    // 已有一个关闭决策在途：嵌套关闭静默拒绝。
    if (_startupClosePending) return WorkspaceClosingDecision.Stay;

    _previousStartupState = State;
    _startupClosePending = true;
    var pending = _startupCloseDecision =
        new TaskCompletionSource<WorkspaceStartupCloseDecision>(
            TaskCreationOptions.RunContinuationsAsynchronously);

    try
    {
        if (!hooks.ConfirmExitRisks() || !hooks.FlushScriptDraft())
        {
            ResumeStartup();
            return WorkspaceClosingDecision.Stay;
        }

        // 启动期间即使还没置脏也要给用户保存/放弃/取消的选择：
        // 未恢复项原文只能通过保存落盘。
        WorkspaceCloseChoice choice;
        try
        {
            choice = _closePrompt.Ask(
                "保存工作区", "工作区正在恢复，是否保存当前恢复状态？\n\n保存 / 放弃 / 取消？", owner);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "startup close prompt failed; treating as cancel");
            ResumeStartup();
            return WorkspaceClosingDecision.Stay;
        }

        if (choice == WorkspaceCloseChoice.Cancel)
        {
            ResumeStartup();
            return WorkspaceClosingDecision.Stay;
        }

        string? savePath = null;
        if (choice == WorkspaceCloseChoice.Save)
        {
            savePath = _session.CurrentPath;
            if (string.IsNullOrWhiteSpace(savePath))
            {
                savePath = hooks.ChooseSavePath?.Invoke(owner);
                if (string.IsNullOrWhiteSpace(savePath))
                {
                    ResumeStartup();
                    return WorkspaceClosingDecision.Stay;
                }
            }
        }

        // 确定 Save（已取得路径）/ Discard：进入 Closing、取消启动 token。
        var attempt = new ClosingAttempt
        {
            Token = new WorkspaceOperationToken(++_generation, CancellationToken.None),
        };
        _closingAttempt = attempt;
        State = WorkspaceOperation.Closing;
        _activeToken?.Cancel();
        _startupClosePending = false;
        pending.TrySetResult(choice == WorkspaceCloseChoice.Save
            ? WorkspaceStartupCloseDecision.Save
            : WorkspaceStartupCloseDecision.Discard);
        _startupCloseDecision = null;

        if (choice == WorkspaceCloseChoice.Save)
        {
            var saved = _session.CurrentPath is null
                ? SaveAsResultAsSave(SaveAsCore(savePath!, attempt.Token))
                : SaveCore(attempt.Token);
            if (!saved.Ok)
            {
                try { onSaveFailure?.Invoke(saved); }
                catch (Exception callbackEx)
                {
                    _logger.LogWarning(callbackEx,
                        "workspace startup close save-failure callback failed");
                }

                EndClosingAttempt(attempt); // State -> Idle；启动不恢复
                // 与“保存失败保持 Partial/dirty”一致：启动不再续跑，用户可重试保存/关闭。
                _partialRestore = true;
                _session.BeginPartialSwitch();
                _currentDocument = _startupDocument;
                return WorkspaceClosingDecision.Stay;
            }
        }

        try { hooks.RunFinalWrites(); }
        catch (Exception ex) { _logger.LogWarning(ex, "workspace final writes failed"); }

        attempt.Committed = true;
        _exitCommitted = true;
        State = WorkspaceOperation.Closing;
        return WorkspaceClosingDecision.Exit;
    }
    catch
    {
        ResumeStartup();
        throw;
    }
}

private void ResumeStartup()
{
    _startupClosePending = false;
    _startupCloseDecision?.TrySetResult(WorkspaceStartupCloseDecision.Continue);
    _startupCloseDecision = null;
    if (State is WorkspaceOperation.Closing) State = _previousStartupState;
}
```

`SaveAsResultAsSave` 把 `WorkspaceSaveAsResult` 转成 `WorkspaceSaveResult`。`NoopHooks()` 测试辅助构造 `new WorkspaceClosingHooks(() => true, () => true, () => { })`。

**`AwaitingResourceChoices` 的程序化关闭延迟**：资源选择 prompt 是模态的，关闭请求不得在 prompt 的嵌套 dispatcher 里重入。`HandleClosing` 的启动分支开头：

```csharp
if (State == WorkspaceOperation.AwaitingResourceChoices)
{
    _deferredStartupClose = (owner, hooks, onSaveFailure);
    return WorkspaceClosingDecision.Stay;
}
```

`CompleteStartupRestoreAsync` 在 `AskResourceChoices` 返回后：

```csharp
if (_deferredStartupClose is { } deferred)
{
    _deferredStartupClose = null;
    var closeDecision = HandleStartupClosing(
        deferred.Owner, deferred.Hooks, deferred.OnSaveFailure);
    if (closeDecision == WorkspaceClosingDecision.Exit)
        return StartupCancelled(); // token 已取消，保存/丢弃已由关闭分支完成
    if (!await ContinueStartupAsync(token, ct)) return StartupCancelled();
}
```

测试 `Startup_CloseDuringPrompt_DeferredUntilPromptReturns` 用一个会阻塞的 choice prompt：先在 prompt 未返回时调用 `HandleClosing`（断言 Stay 且未出现第二个关闭 prompt），放行 prompt 后再断言关闭协议执行。

- [ ] **Step 4: 跑测试通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceStartupTests.Startup_Close|FullyQualifiedName~WorkspaceDirtyExitTests|FullyQualifiedName~WorkspaceClosePromptTests"`
Expected: PASS（普通关闭语义不回归）。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs \
  src/PeakCan.Host.App/AppShell.Workspace.cs \
  tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStartupTests.cs
git commit -m "feat(workspace): add startup-aware close protocol"
```

---

### Task 9: App/AppShell 启动接线与 Show 时序

**Files:**
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`
- Modify: `src/PeakCan.Host.App/AppShell.Workspace.cs`
- Modify: `src/PeakCan.Host.App/App.xaml.cs`
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs`
- Test: `tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs`（或新建 `AppShellStartupTests.cs`）

**Interfaces:**
- Produces:
  - `AppShell.WorkspaceStartupOutcome`、`AppShell.CompleteStartupRestoreAsync()`。
  - `WorkspaceRuntimeServices.RestoreGate`（DI 单例注入；Task 17 还会用）。
  - `internal static bool ShouldSkipStartupAutoSavers(WorkspaceStartupOutcome outcome)`（App 的可测决策点）。

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public void Show_RaisesSourceInitializedSynchronously_OutcomeDetermined()
{
    RunSta(() =>
    {
        var store = AppShellDockShellTests.NewStore();
        var shell = AppShellDockShellTests.NewShell(store);
        try
        {
            AppShellDockShellTests.ShowShell(shell);
            shell.WorkspaceStartupOutcome.Should().BeOneOf(
                WorkspaceStartupOutcome.None, WorkspaceStartupOutcome.Failed,
                WorkspaceStartupOutcome.Applied);
        }
        finally { shell.Close(); }
    });
}

[Fact]
public void ShouldSkip_AutoSavers_Only_When_Workspace_Applied()
{
    App.ShouldSkipStartupAutoSavers(WorkspaceStartupOutcome.Applied).Should().BeTrue();
    App.ShouldSkipStartupAutoSavers(WorkspaceStartupOutcome.Failed).Should().BeFalse();
    App.ShouldSkipStartupAutoSavers(WorkspaceStartupOutcome.None).Should().BeFalse();
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Show_RaisesSourceInitializedSynchronously|FullyQualifiedName~ShouldSkip_AutoSavers"`
Expected: 编译失败（属性/方法不存在）。

- [ ] **Step 3: 实现接线**

`WorkspaceRuntimeServices` 增加 `WorkspaceRestoreGate? RestoreGate = null`，组合根注册单例并传入；`WorkspaceCoordinator` 构造函数增加可选 `WorkspaceRestoreGate? restoreGate = null`，`_restoreGate = restoreGate ?? new()`。

`AppShell.Workspace.cs`：

```csharp
public WorkspaceStartupOutcome WorkspaceStartupOutcome
    => WorkspaceCoordinator?.StartupOutcome ?? WorkspaceStartupOutcome.None;

public Task<WorkspaceStartupCompletion> CompleteStartupRestoreAsync()
    => WorkspaceCoordinator is { } coordinator
        ? coordinator.CompleteStartupRestoreAsync(this)
        : Task.FromResult(new WorkspaceStartupCompletion(
            WorkspaceStartupOutcome.None, true, [], null));
```

`InitializeWorkspace` 订阅：

```csharp
WorkspaceCoordinator.WorkspacePathCommitted += path =>
    (DataContext as AppShellViewModel)?.SetWorkspacePath(path);
```

同时删除 `ApplyOpenResult` 里直接 `SetWorkspacePath(result.Path)` 的代码：Open 与启动的身份更新只经 Finalize 事件，避免两处写同一状态。

`OnSourceInitialized`：

```csharp
var resolution = coordinator.BeginStartup(document, path);
if (resolution.Outcome == WorkspaceStartupOutcome.Applied)
{
    workspaceApplied = true;
    if (resolution.Warnings.Count > 0 && DataContext is AppShellViewModel workspaceVm)
    {
        workspaceVm.StatusMessage =
            $"工作区恢复中（{resolution.Warnings.Count} 条提示：{resolution.Warnings[0]}）";
    }
}
else
{
    (DataContext as AppShellViewModel)?.SetWorkspacePath(null);
    if (resolution.Message is not null || resolution.Outcome == WorkspaceStartupOutcome.Failed)
    {
        (DataContext as AppShellViewModel)?.StatusMessage =
            $"工作区加载失败：{resolution.Message}";
    }
}
```

删除原 `ApplyStartup` + `SetWorkspacePath(path)` 直调；`resolution.Path` 只用于日志。

`App.xaml.cs` 的 dispatcher 块：

```csharp
Application.Current.MainWindow = shell;
shell.Show();

if (App.ShouldSkipStartupAutoSavers(shell.WorkspaceStartupOutcome))
{
    try
    {
        var completion = await shell.CompleteStartupRestoreAsync();
        if (!completion.Complete)
            Log.Logger.Warning("Workspace startup finished partially: {Message}", completion.Message);
    }
    catch (Exception ex)
    {
        Log.Logger.Warning(ex, "Workspace startup completion failed");
    }

    return; // 文档存在（Partial 也算）时跳过两条旧 AutoSaver
}

try { await autoSaver.ApplyAutoSnapshotAsync(traceSession, CancellationToken.None); }
catch (Exception ex) { Log.Logger.Warning(ex, "Auto-restore prompt failed"); }
try { await replaySaver.ApplyAutoSnapshotAsync(replayVm, CancellationToken.None); }
catch (Exception ex) { Log.Logger.Warning(ex, "Replay auto-restore prompt failed"); }
```

```csharp
internal static bool ShouldSkipStartupAutoSavers(WorkspaceStartupOutcome outcome)
    => outcome == WorkspaceStartupOutcome.Applied;
```

- [ ] **Step 4: 跑测试通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellDockShellTests|FullyQualifiedName~ShouldSkip_AutoSavers|FullyQualifiedName~WorkspaceStartupTests"`
Expected: PASS。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/AppShell.xaml.cs \
  src/PeakCan.Host.App/AppShell.Workspace.cs \
  src/PeakCan.Host.App/App.xaml.cs \
  src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs \
  tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs
git commit -m "feat(workspace): wire startup recovery into app startup"
```

---

### Task 10: 启动状态机验收（fake host + recording codec）

**Files:**
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStartupTests.cs`

**Interfaces:**
- Consumes: 前四个任务的 coordinator/host/codec 接缝。
- Produces: 覆盖 spec §6.1 中不依赖真实 TraceViewer 的启动用例。

- [ ] **Step 1: 补齐失败测试**

```csharp
[Fact]
public async Task Startup_SaveDuringStage_PinsPendingOriginal()
{
    var (coordinator, host, shell, session, _, _) = NewStartupFixture();
    var doc = StartupDocWithOneRawBinding();
    var path = WriteStartupDocument(doc);
    SetupHost(host, restored: true);
    shell.Views.Add(new WorkspaceLiveView(
        "traceviewer", "traceviewer", ViewInstanceState.Visible));
    coordinator.BeginStartup(doc, path);
    coordinator.SetClosePromptForTest(new FixedClosePrompt(WorkspaceCloseChoice.Save));

    var decision = coordinator.HandleClosing(null, NoopHooks(_ => path));
    decision.Should().Be(WorkspaceClosingDecision.Exit);
    session.CurrentPath.Should().Be(path);

    var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(path);
    saved.Document!.SessionBindings.Count.Should().Be(1,
        "S3 期间关闭保存必须保留 pending binding 原文");
    var state = saved.Document.Views.Single(v => v.TypeId == "traceviewer").State;
    JsonNode.DeepEquals(state, doc.Views.Single(v => v.TypeId == "traceviewer").State)
        .Should().BeTrue("recording codec 必须把 pending 原文保存进 state");
    session.IsDirty.Should().BeFalse("保存成功后 dirty 归零");
    await Task.CompletedTask;
}

[Fact]
public async Task Startup_Failure_DoesNotCloseLatch()
{
    var (coordinator, _, _, _, gate, _) = NewStartupFixture();
    var bad = StartupDocWithCorruptResource();
    var resolution = coordinator.BeginStartup(bad, WriteStartupDocument(bad));

    resolution.Outcome.Should().Be(WorkspaceStartupOutcome.Failed);
    gate.IsClosed.Should().BeFalse();
    coordinator.StartupOutcome.Should().Be(WorkspaceStartupOutcome.Failed);
}

[Fact]
public async Task Startup_LiveSourceConflict_IsPartialGuard()
{
    var (coordinator, host, shell, session, _, _) = NewStartupFixture();
    var doc = StartupDocWithOneRawBinding();
    SetupHost(host, restored: true);
    shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
    // 启动前已有 live 源：BeginStartup 必须按 Partial 上报，不得静默覆盖。
    var resolution = coordinator.BeginStartup(doc, WriteStartupDocument(doc));
    var completion = await coordinator.CompleteStartupRestoreAsync(null);

    resolution.Outcome.Should().Be(WorkspaceStartupOutcome.Applied);
    completion.Complete.Should().BeFalse();
    completion.Warnings.Should().Contain("StartupLiveSourceConflict");
    session.IsDirty.Should().BeTrue();
}
```

其余 §6.1 用例在本任务补成可执行测试（名称必须完整）：

- `Startup_CloseDuringPrompt_DeferredUntilPromptReturns`
- `Startup_CloseCancel_KeepsRestoring_TokenNotCancelled`（Task 8 已写，纳入本组回归）
- `Startup_ClosePathChooserCancel_KeepsRestoring`
- `Startup_CloseRiskCancel_KeepsRestoring`
- `Startup_CloseSaveFailure_StaysPartial_NoResume`
- `Startup_CloseDiscard_CancelsStartup_NoWrite`
- `Startup_Complete_BindsPath_OnlyAfterFinalize`
- `Startup_HiddenViewer_AppliesOnFirstMaterialize`
- `Startup_CompleteWithDecision_IsDirty`（Relocate/UseNew/UseAsNew/候选选择各一条）
- `Startup_CompleteWithoutDecision_IsClean`
- `Startup_SaveAfterRestore_DoesNotResurrectOriginal`
- `Startup_AndOpen_SameFinalizeBookkeeping`

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceStartupTests"`
Expected: 新增用例 FAIL（保存路径未走启动关闭分支 / LiveSourceConflict 未实现）。

- [ ] **Step 3: 实现防御与保存路径**

`BeginStartup` 在 S1 后检查 `_shell.LiveViews`（或 `_shell` 适配器的 live 视图）是否已有 visible 源：

```csharp
if (_shell.LiveViews.Any(v => v.State is ViewInstanceState.Visible))
{
    // 骨架尚未重置；启动前已有 live 源说明调用方接线错误。
    // 保留现场并进入 Partial，不静默覆盖。
    _restoreGate.Close();
    _startupOutcome = WorkspaceStartupOutcome.Applied;
    _startupDocument = document;
    _startupPath = path;
    _startupPending = true;
    State = WorkspaceOperation.Restoring;
    _session.BeginRestore();
    _partialRestore = true;
    _currentDocument = document;
    return new WorkspaceStartupResolution(
        WorkspaceStartupOutcome.Applied, path, true,
        ["StartupLiveSourceConflict"], "启动前已有 live 源，按部分恢复处理");
}
```

`CompleteStartupRestoreAsync` 开头若 `_partialRestore` 已因冲突置位，跳过 staging：

```csharp
if (_partialRestore)
{
    _session.EndRestore();
    _startupPending = false;
    State = WorkspaceOperation.Idle;
    token.Cancel();
    return new WorkspaceStartupCompletion(
        WorkspaceStartupOutcome.Applied, false,
        ["StartupLiveSourceConflict"], "启动前已有 live 源，按部分恢复处理");
}
```

保存时 pending 原文：`BuildViewEntries` 对 `_failedViewInstances`/pinned 走原 state；启动 S2 的 Pending 不进入 failed。真实 traceviewer codec 会在 `Capture` 中把 `Pending` 原文写回（Phase C）；本任务用 recording codec 的 `Capture` 返回 `originalState` 模拟。

- [ ] **Step 4: 跑测试通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceStartupTests"`
Expected: PASS。

- [ ] **Step 5: Commit**

```bash
git add tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStartupTests.cs \
  src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs
git commit -m "test(workspace): pin startup state machine acceptance cases"
```

---

## Phase C：TraceViewer Viewports

### Task 11: viewport 状态形状、解析与三路合并（纯逻辑）

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Layout/TraceViewerViewportState.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/TraceViewerViewportStateTests.cs`

**Interfaces:**
- Produces:
  - `TraceViewerPlottedSeriesKey(string PersistedSourceId, string MessageName, string CanIdHex, string SignalName)`；`StableKey`。
  - `TraceViewerViewportEntry(TraceViewerPlottedSeriesKey Key, double XMin, double XMax, bool IsFocused, bool IsCollapsed)`。
  - `TraceViewerViewportState(IReadOnlyList<TraceViewerPlottedSeriesKey> PlottedSeries, IReadOnlyList<TraceViewerViewportEntry> Viewports, IReadOnlyList<string> Warnings)`。
  - `TraceViewerLiveViewport(TraceViewerPlottedSeriesKey? Key, string? PersistedSourceId, double? XMin, double? XMax, bool IsFocused, bool IsCollapsed)`。
  - `TraceViewerViewportState.Parse(JsonNode state)`；`TraceViewerViewportState.Merge(JsonNode originalState, IReadOnlyList<TraceViewerLiveViewport> live, IReadOnlySet<string> unresolvedPersistedSourceIds, IReadOnlySet<string> userRemovedStableKeys)`；`Remap(JsonNode state, IReadOnlyDictionary<string,string> remap)`。

- [ ] **Step 1: 写失败测试**

```csharp
// tests/PeakCan.Host.App.Tests/Workspace/TraceViewerViewportStateTests.cs
using System.Text.Json.Nodes;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Layout;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class TraceViewerViewportStateTests
{
    private const string Src = "src:11111111-1111-1111-1111-111111111111";

    private static JsonNode Original() => JsonNode.Parse($$"""
        {
          "futureField": "keep",
          "plottedSeries": [
            { "persistedSourceId": "{{Src}}", "messageName": "EngineData",
              "canIdHex": "0x100", "signalName": "RPM", "unknownSeries": 7 }
          ],
          "viewports": [
            { "persistedSourceId": "{{Src}}", "messageName": "EngineData",
              "canIdHex": "0x100", "signalName": "RPM",
              "xMin": 1.0, "xMax": 2.0, "isFocused": false, "isCollapsed": false,
              "unknownViewport": "keep" }
          ]
        }
        """)!;

    private static TraceViewerPlottedSeriesKey Key(string sig = "RPM")
        => new(Src, "EngineData", "0x100", sig);

    [Fact]
    public void Parse_Reads_Known_Fields_And_Skips_Legacy_Runtime_Key_With_Warning()
    {
        var legacy = JsonNode.Parse("""
            {"plottedSeries":[{"effectiveKey":"runtime-guid.EngineData|0x100.RPM"}]}
            """)!;

        var parsed = TraceViewerViewportState.Parse(legacy);

        parsed.PlottedSeries.Should().BeEmpty();
        parsed.Warnings.Should().ContainMatch("*unrecognized*");
    }

    [Fact]
    public void Parse_Rejects_Duplicate_Identity_After_First()
    {
        var state = JsonNode.Parse($$"""
            {"plottedSeries":[
              {"persistedSourceId":"{{Src}}","messageName":"EngineData","canIdHex":"0x100","signalName":"RPM"},
              {"persistedSourceId":"{{Src}}","messageName":"EngineData","canIdHex":"0x100","signalName":"RPM"}
            ]}
            """)!;

        var parsed = TraceViewerViewportState.Parse(state);

        parsed.PlottedSeries.Should().ContainSingle();
        parsed.Warnings.Should().ContainMatch("*duplicate*");
    }

    [Fact]
    public void Merge_Updates_Live_And_Preserves_Unknown_Fields()
    {
        var merged = TraceViewerViewportState.Merge(
            Original(),
            [new TraceViewerLiveViewport(Key(), Src, 5.0, 6.0, true, false)],
            new HashSet<string>(), new HashSet<string>());

        var root = merged.AsObject();
        root["futureField"]!.GetValue<string>().Should().Be("keep");
        var series = root["plottedSeries"]!.AsArray().Single()!.AsObject();
        series["unknownSeries"]!.GetValue<int>().Should().Be(7);
        var viewport = root["viewports"]!.AsArray().Single()!.AsObject();
        viewport["unknownViewport"]!.GetValue<string>().Should().Be("keep");
        viewport["xMin"]!.GetValue<double>().Should().Be(5.0);
        viewport["isFocused"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public void Merge_Deletes_Only_UserRemoved_Applied_Item()
    {
        var merged = TraceViewerViewportState.Merge(
            Original(), [],
            new HashSet<string>(),
            new HashSet<string> { Key().StableKey });

        var root = merged.AsObject();
        root["plottedSeries"]!.AsArray().Should().BeEmpty();
        root["viewports"]!.AsArray().Should().BeEmpty();
        root["futureField"]!.GetValue<string>().Should().Be("keep");
    }

    [Fact]
    public void Merge_Keeps_Unresolved_Item_And_Never_Writes_Runtime_Id()
    {
        var unresolved = new HashSet<string> { Src };
        var liveWithNullPersisted = new TraceViewerLiveViewport(
            Key(), null, 9.0, 10.0, false, false);

        var merged = TraceViewerViewportState.Merge(
            Original(), [liveWithNullPersisted], unresolved, new HashSet<string>());

        var viewport = merged["viewports"]!.AsArray().Single()!.AsObject();
        viewport["persistedSourceId"]!.GetValue<string>().Should().Be(Src);
        viewport["xMin"]!.GetValue<double>().Should().Be(1.0,
            "无法解析 persisted id 时保留原文，不得写 runtime GUID 或新轴");
        merged.ToJsonString().Should().NotContain("runtime-");
    }

    [Fact]
    public void Remap_Rewrites_Both_Arrays_And_Preserves_Unknown_Fields()
    {
        var remapped = TraceViewerViewportState.Remap(
            Original(), new Dictionary<string, string> { [Src] = "src:new" });

        var root = remapped.AsObject();
        root["futureField"]!.GetValue<string>().Should().Be("keep");
        root["plottedSeries"]!.AsArray().Single()!["persistedSourceId"]!
            .GetValue<string>().Should().Be("src:new");
        root["viewports"]!.AsArray().Single()!["unknownViewport"]!
            .GetValue<string>().Should().Be("keep");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceViewerViewportStateTests"`
Expected: 编译失败（类型不存在）。

- [ ] **Step 3: 实现纯逻辑**

```csharp
// TraceViewerViewportState.cs
using System.Globalization;
using System.Text.Json.Nodes;

namespace PeakCan.Host.App.Workspace.Layout;

public sealed record TraceViewerPlottedSeriesKey(
    string PersistedSourceId, string MessageName, string CanIdHex, string SignalName)
{
    public string StableKey => string.Join("\u001f",
        PersistedSourceId, MessageName, CanIdHex, SignalName);
}

public sealed record TraceViewerViewportEntry(
    TraceViewerPlottedSeriesKey Key,
    double XMin, double XMax, bool IsFocused, bool IsCollapsed);

public sealed record TraceViewerLiveViewport(
    TraceViewerPlottedSeriesKey? Key, string? PersistedSourceId,
    double? XMin, double? XMax, bool IsFocused, bool IsCollapsed);

public sealed record TraceViewerViewportState(
    IReadOnlyList<TraceViewerPlottedSeriesKey> PlottedSeries,
    IReadOnlyList<TraceViewerViewportEntry> Viewports,
    IReadOnlyList<string> Warnings)
{
    private const string Unrecognized = "ViewportEntryUnrecognized";
    private const string Duplicate = "ViewportDuplicateIdentity";

    public static TraceViewerViewportState Parse(JsonNode state)
    {
        var series = new List<TraceViewerPlottedSeriesKey>();
        var viewports = new List<TraceViewerViewportEntry>();
        var warnings = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (state is JsonObject obj && obj["plottedSeries"] is JsonArray plotted)
        {
            foreach (var node in plotted)
            {
                if (TryReadKey(node, requireAxes: false, out var key, out _))
                {
                    if (seen.Add(key.StableKey)) series.Add(key);
                    else warnings.Add(Duplicate);
                }
                else warnings.Add(Unrecognized);
            }
        }

        if (state is JsonObject root && root["viewports"] is JsonArray vps)
        {
            foreach (var node in vps)
            {
                if (TryReadKey(node, requireAxes: true, out var key, out var entry))
                {
                    if (!seen.Contains(key.StableKey))
                    {
                        viewports.Add(entry!);
                    }
                    else warnings.Add(Duplicate);
                }
                else warnings.Add(Unrecognized);
            }
        }

        return new TraceViewerViewportState(series, viewports, warnings);
    }

    public static JsonNode Merge(
        JsonNode originalState,
        IReadOnlyList<TraceViewerLiveViewport> live,
        IReadOnlySet<string> unresolvedPersistedSourceIds,
        IReadOnlySet<string> userRemovedStableKeys)
    {
        var root = originalState.DeepClone().AsObject();
        var originalSeries = (root["plottedSeries"] as JsonArray)?.ToList() ?? [];
        var originalViewports = (root["viewports"] as JsonArray)?.ToList() ?? [];
        var liveByKey = live
            .Where(l => l.PersistedSourceId is not null && l.Key is not null)
            .GroupBy(l => l.Key!.StableKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var consumed = new HashSet<string>(StringComparer.Ordinal);
        var removedConsumed = new HashSet<string>(StringComparer.Ordinal);
        var seriesOut = new JsonArray();
        var viewportsOut = new JsonArray();

        foreach (var node in originalSeries)
        {
            var key = ReadKeyOrNull(node);
            if (key is null) { seriesOut.Add(node?.DeepClone()); continue; }

            if (!consumed.Contains(key.StableKey)
                && liveByKey.TryGetValue(key.StableKey, out var item))
            {
                consumed.Add(key.StableKey);
                var merged = (node as JsonObject)?.DeepClone().AsObject() ?? new JsonObject();
                WriteKey(merged, item);
                seriesOut.Add(merged);
            }
            else if (!removedConsumed.Contains(key.StableKey)
                     && userRemovedStableKeys.Contains(key.StableKey))
            {
                // 只有 codec 记录了真实用户 Unplot/Remove 才到这里；
                // 重复身份的首项已恢复，其余项按 original 保留（spec §4.1）。
                removedConsumed.Add(key.StableKey);
                continue;
            }
            else
            {
                seriesOut.Add(node?.DeepClone());
            }
        }

        foreach (var item in live)
        {
            if (item.PersistedSourceId is null || item.Key is null) continue;
            if (consumed.Contains(item.Key.StableKey)) continue;
            if (unresolvedPersistedSourceIds.Contains(item.PersistedSourceId)) continue;
            var added = new JsonObject();
            WriteKey(added, item);
            seriesOut.Add(added);
        }

        var viewportConsumed = new HashSet<string>(StringComparer.Ordinal);
        var viewportRemovedConsumed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in originalViewports)
        {
            var key = ReadKeyOrNull(node);
            if (key is null) { viewportsOut.Add(node?.DeepClone()); continue; }

            if (!viewportConsumed.Contains(key.StableKey)
                && liveByKey.TryGetValue(key.StableKey, out var item))
            {
                viewportConsumed.Add(key.StableKey);
                var merged = (node as JsonObject)?.DeepClone().AsObject() ?? new JsonObject();
                WriteKey(merged, item);
                if (item.XMin is { } xMin && item.XMax is { } xMax)
                {
                    merged["xMin"] = xMin;
                    merged["xMax"] = xMax;
                    merged["isFocused"] = item.IsFocused;
                    merged["isCollapsed"] = item.IsCollapsed;
                }
                viewportsOut.Add(merged);
            }
            else if (!viewportRemovedConsumed.Contains(key.StableKey)
                     && userRemovedStableKeys.Contains(key.StableKey))
            {
                viewportRemovedConsumed.Add(key.StableKey);
                continue;
            }
            else
            {
                viewportsOut.Add(node?.DeepClone());
            }
        }

        foreach (var item in live)
        {
            if (item.PersistedSourceId is null || item.Key is null || item.XMin is null
                || item.XMax is null) continue;
            if (consumed.Contains(item.Key.StableKey)) continue;
            if (unresolvedPersistedSourceIds.Contains(item.PersistedSourceId)) continue;
            var added = new JsonObject();
            WriteKey(added, item);
            added["xMin"] = item.XMin;
            added["xMax"] = item.XMax;
            added["isFocused"] = item.IsFocused;
            added["isCollapsed"] = item.IsCollapsed;
            viewportsOut.Add(added);
        }

        root["plottedSeries"] = seriesOut;
        root["viewports"] = viewportsOut;
        return root;
    }

    public static JsonNode Remap(
        JsonNode state, IReadOnlyDictionary<string, string> remap)
    {
        var root = state.DeepClone().AsObject();
        RemapArray(root["plottedSeries"] as JsonArray, remap);
        RemapArray(root["viewports"] as JsonArray, remap);
        return root;
    }

    private static void RemapArray(JsonArray? array, IReadOnlyDictionary<string, string> remap)
    {
        if (array is null) return;
        foreach (var node in array)
        {
            if (node is not JsonObject obj) continue;
            if (obj["persistedSourceId"] is JsonValue value
                && value.TryGetValue<string>(out var id)
                && remap.TryGetValue(id, out var updated))
            {
                obj["persistedSourceId"] = updated;
            }
        }
    }
```

`TryReadKey` 的圆口径：`persistedSourceId` 必须以 `src:` 开头；`messageName` 可为空字符串但字段必须存在；`canIdHex` 必须匹配 `0x` + 3/8 位十六进制；`signalName` 非空。`viewports` 还要求 `xMin/xMax` 是有限 double。

- [ ] **Step 4: 跑测试通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceViewerViewportStateTests"`
Expected: PASS。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/TraceViewerViewportState.cs \
  tests/PeakCan.Host.App.Tests/Workspace/TraceViewerViewportStateTests.cs
git commit -m "feat(workspace): add stable traceviewer viewport state model"
```

---

### Task 12: VM series 重建、每 series 状态与轴抑制

**Files:**
- Create: `src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/ViewportRestoreFlow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/ChartSeriesFlow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/SourceFlow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/WatchFlow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/TraceChartViewModel/ViewportFlow.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/TraceViewerViewModel/ViewportRestoreFlowTests.cs`

**Interfaces:**
- Produces:
  - `internal enum TraceSeriesRestoreState { Pending, Built, PlotReady, Applied, DeferredOriginal }`
  - `TraceViewerViewModel.RestoreViewports(TraceViewerViewportState state, WorkspaceViewStateContext context)` → `TraceViewerRestoreReport(Warnings, Rebuilt, Pending)`
  - `NotifyPlotReady(string effectiveKey)`；`IsViewportRestorePending(string effectiveKey)`；`IsViewportRestoreManaged(string effectiveKey)`；`IsViewportRestoreActive { get; }`；`MarkSavedAndDeferPending()`；`UserRemovedViewportKeys`；`CaptureViewportSeries(WorkspaceViewStateContext context)`；`AppliedViewportCountForTest`。
  - `TraceChartViewModel.ApplyViewportTo(string effectiveKey, double xMin, double xMax, bool isFocused, bool isCollapsed)`。

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public void Restore_Rebuilds_Series_From_Persisted_Identity_And_Applies_Axis_On_PlotReady()
{
    var (vm, registry, dbc) = ViewportFixture.New();
    var context = ViewportFixture.Context(("src:a", "runtime-a"));
    var plot = new ScottPlot.Plot();
    vm.ChartViewModel.PlotResolver = _ => plot;
    var saved = ViewportFixture.State(("src:a", "EngineData", "0x100", "RPM", 1.5, 7.5, true, false));

    var report = vm.RestoreViewports(saved, context);

    report.Rebuilt.Should().Be(1);
    vm.ChartViewModel.Series.Should().ContainSingle();
    vm.ChartViewModel.Series[0].EffectiveKey.Should().Contain("runtime-a");
    vm.IsViewportRestoreActive.Should().BeTrue("PlotReady 之前仍是 Pending");

    vm.NotifyPlotReady(vm.ChartViewModel.Series[0].EffectiveKey);

    plot.Axes.Bottom.Min.Should().Be(1.5);
    plot.Axes.Bottom.Max.Should().Be(7.5);
    vm.ChartViewModel.Series[0].IsFocused.Should().BeTrue();
    vm.IsViewportRestoreActive.Should().BeFalse();
}

[Fact]
public void Restore_Unknown_Source_Keeps_Original_And_Warns()
{
    var (vm, _, _) = ViewportFixture.New();
    var saved = ViewportFixture.State(("src:missing", "EngineData", "0x100", "RPM", 1, 2, false, false));

    var report = vm.RestoreViewports(saved, ViewportFixture.Context());

    report.Rebuilt.Should().Be(0);
    report.Warnings.Should().ContainMatch("*src:missing*");
    vm.ChartViewModel.Series.Should().BeEmpty();
}

[Fact]
public void TwoSeries_With_Different_Axes_Both_Survive()
{
    var (vm, _, _) = ViewportFixture.New(
        ("src:a", "runtime-a", "EngineData", "0x100", "RPM"),
        ("src:b", "runtime-b", "EngineTemp", "0x101", "Temp"));
    var plots = new Dictionary<string, ScottPlot.Plot>();
    vm.ChartViewModel.PlotResolver = key => plots.GetValueOrDefault(key);
    var saved = ViewportFixture.State(
        ("src:a", "EngineData", "0x100", "RPM", 1, 2, false, false),
        ("src:b", "EngineTemp", "0x101", "Temp", 10, 20, false, false));

    vm.RestoreViewports(saved, ViewportFixture.Context(("src:a", "runtime-a"), ("src:b", "runtime-b")));
    foreach (var series in vm.ChartViewModel.Series)
    {
        plots[series.EffectiveKey] = new ScottPlot.Plot();
        vm.NotifyPlotReady(series.EffectiveKey);
    }

    var a = vm.ChartViewModel.Series.Single(s => s.SourceId == "runtime-a");
    var b = vm.ChartViewModel.Series.Single(s => s.SourceId == "runtime-b");
    plots[a.EffectiveKey].Axes.Bottom.Min.Should().Be(1);
    plots[a.EffectiveKey].Axes.Bottom.Max.Should().Be(2);
    plots[b.EffectiveKey].Axes.Bottom.Min.Should().Be(10);
    plots[b.EffectiveKey].Axes.Bottom.Max.Should().Be(20);
}

[Fact]
public void SourcesChanged_During_Restore_Does_Not_Sync_Axes()
{
    var (vm, registry, _) = ViewportFixture.New();
    var plot = new ScottPlot.Plot();
    vm.ChartViewModel.PlotResolver = _ => plot;
    vm.RestoreViewports(
        ViewportFixture.State(("src:a", "EngineData", "0x100", "RPM", 1, 2, false, false)),
        ViewportFixture.Context(("src:a", "runtime-a")));
    var series = vm.ChartViewModel.Series.Single();
    vm.NotifyPlotReady(series.EffectiveKey);
    plot.Axes.SetLimitsX(1, 2);

    registry.SourcesChanged += Raise.Event<Action>();

    plot.Axes.Bottom.Min.Should().Be(1);
    plot.Axes.Bottom.Max.Should().Be(2);
}
```

`ViewportFixture` 建真实 DBC（`EngineData`/`RPM`、`EngineTemp`/`Temp`）与 registry 替身，`LoadedFrames` 含对应帧，`SourcesChanged` 可 Raise；具体代码见本任务 Step 3 末尾。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ViewportRestoreFlowTests"`
Expected: 编译失败（`RestoreViewports` 不存在）。

- [ ] **Step 3: 实现 VM 恢复流**

```csharp
// ViewportRestoreFlow.cs
using System.Globalization;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.ViewModels;

public sealed record TraceViewerRestoreReport(
    IReadOnlyList<string> Warnings, int Rebuilt, int Pending);

internal enum TraceSeriesRestoreState
{ Pending, Built, PlotReady, Applied, DeferredOriginal }

public sealed partial class TraceViewerViewModel
{
    private sealed class ViewportRestoreSession
    {
        public Dictionary<string, TraceSeriesRestoreState> States { get; } =
            new(StringComparer.Ordinal);
        public Dictionary<string, string> SavedToEffective { get; } =
            new(StringComparer.Ordinal);
        public Dictionary<string, TraceViewerViewportEntry> Viewports { get; } =
            new(StringComparer.Ordinal);
        public HashSet<string> UserRemoved { get; } = new(StringComparer.Ordinal);

        public bool Active => States.Values.Any(s =>
            s is TraceSeriesRestoreState.Pending or TraceSeriesRestoreState.Built
                or TraceSeriesRestoreState.PlotReady);
    }

    private ViewportRestoreSession? _viewportRestore;

    public bool IsViewportRestoreActive => _viewportRestore?.Active == true;

    public IReadOnlySet<string> UserRemovedViewportKeys =>
        _viewportRestore?.UserRemoved ?? new HashSet<string>();

    public TraceViewerRestoreReport RestoreViewports(
        TraceViewerViewportState state, WorkspaceViewStateContext context)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(context);

        var session = _viewportRestore ??= new ViewportRestoreSession();
        var warnings = new List<string>(state.Warnings);
        var rebuilt = 0;

        foreach (var key in state.PlottedSeries)
        {
            if (!context.Sources.ToRuntimeSourceId(
                    WorkspaceSourceDomain.TraceViewer, "traceviewer", key.PersistedSourceId)
                is { } runtimeSourceId)
            {
                warnings.Add($"ViewportSourceUnresolved:{key.PersistedSourceId}");
                session.States[key.StableKey] = TraceSeriesRestoreState.Pending;
                continue;
            }

            if (session.States.TryGetValue(key.StableKey, out var existing)
                && existing is not TraceSeriesRestoreState.Pending)
            {
                continue; // 重复 Apply/Loaded：每项最多重建一次
            }

            var source = _registry.Sources.FirstOrDefault(s => s.SourceId == runtimeSourceId);
            if (source is null || _dbcService.Current is not { } dbc)
            {
                warnings.Add($"ViewportSourceMissing:{runtimeSourceId}");
                session.States[key.StableKey] = TraceSeriesRestoreState.Pending;
                continue;
            }

            var merged = (uint)(ParseCanIdHex(key.CanIdHex, out var isExtended) & 0x7FFFFFFFu);
            var msg = FindMessageForWatch(dbc, merged | (isExtended ? 0x80000000u : 0));
            var sig = msg?.Signals.FirstOrDefault(s => s.Name == key.SignalName);
            if (msg is null || sig is null)
            {
                warnings.Add($"ViewportSignalMissing:{key.CanIdHex}.{key.SignalName}");
                session.States[key.StableKey] = TraceSeriesRestoreState.Pending;
                continue;
            }

            var built = BuildOneChartSeriesForSource(
                source, sig, merged, key.CanIdHex, key.SignalName, isExtended, msg.Name);
            if (built is null)
            {
                warnings.Add($"ViewportZeroFrame:{key.CanIdHex}.{key.SignalName}");
                session.States[key.StableKey] = TraceSeriesRestoreState.Pending;
                continue;
            }

            if (!ChartViewModel.Series.Any(s => s.EffectiveKey == built.EffectiveKey))
                ChartViewModel.AddSeries(built);
            session.SavedToEffective[key.StableKey] = built.EffectiveKey;
            var viewport = state.Viewports.FirstOrDefault(v => v.Key.StableKey == key.StableKey);
            if (viewport is not null) session.Viewports[key.StableKey] = viewport;
            session.States[key.StableKey] = TraceSeriesRestoreState.Built;
            rebuilt++;
        }

        foreach (var (savedKey, effectiveKey) in session.SavedToEffective)
        {
            if (session.States[savedKey] == TraceSeriesRestoreState.Built
                && ChartViewModel.PlotResolver?.Invoke(effectiveKey) is { })
            {
                NotifyPlotReady(effectiveKey);
            }
        }

        return new TraceViewerRestoreReport(
            warnings, rebuilt, session.States.Count(s => s.Value is
                TraceSeriesRestoreState.Pending or TraceSeriesRestoreState.Built
                or TraceSeriesRestoreState.PlotReady));
    }

    /// <summary>View 在 OnChartPlotLoaded（RegisterPlot + PopulatePlot 之后）调用。</summary>
    public void NotifyPlotReady(string effectiveKey)
    {
        var session = _viewportRestore;
        if (session is null) return;
        var pair = session.SavedToEffective.FirstOrDefault(p => p.Value == effectiveKey);
        if (pair.Key is null) return;
        if (session.States[pair.Key] is not (TraceSeriesRestoreState.Built
            or TraceSeriesRestoreState.PlotReady or TraceSeriesRestoreState.Applied))
            return;

        if (session.States[pair.Key] == TraceSeriesRestoreState.Built)
            session.States[pair.Key] = TraceSeriesRestoreState.PlotReady;

        if (session.Viewports.TryGetValue(pair.Key, out var viewport)
            && ChartViewModel.ApplyViewportTo(
                effectiveKey, viewport.XMin, viewport.XMax,
                viewport.IsFocused, viewport.IsCollapsed))
        {
            session.States[pair.Key] = TraceSeriesRestoreState.Applied;
            AppliedViewportCountForTest++;
        }
    }

    public bool IsViewportRestorePending(string effectiveKey)
    {
        var session = _viewportRestore;
        if (session is null) return false;
        var pair = session.SavedToEffective.FirstOrDefault(p => p.Value == effectiveKey);
        return pair.Key is not null
               && session.States.GetValueOrDefault(pair.Key)
                   is TraceSeriesRestoreState.Pending or TraceSeriesRestoreState.Built
                   or TraceSeriesRestoreState.PlotReady;
    }

    /// <summary>该 series 是否来自保存的 viewport（含 Deferred/Applied）；决定完成回调是否允许改 X。</summary>
    public bool IsViewportRestoreManaged(string effectiveKey)
        => _viewportRestore?.SavedToEffective.Values
            .Contains(effectiveKey, StringComparer.Ordinal) == true;

    /// <summary>测试探针：成功 Apply 的次数（重复 Loaded 幂等重放会计多次）。</summary>
    internal int AppliedViewportCountForTest { get; private set; }

    public void MarkSavedAndDeferPending()
    {
        if (_viewportRestore is not { } session) return;
        foreach (var key in session.States.Keys.ToList())
        {
            if (session.States[key] is TraceSeriesRestoreState.Pending
                or TraceSeriesRestoreState.Built or TraceSeriesRestoreState.PlotReady)
            {
                session.States[key] = TraceSeriesRestoreState.DeferredOriginal;
            }
        }
    }

    internal void RecordUserRemoved(string effectiveKey)
    {
        if (_viewportRestore is not { } session) return;
        var pair = session.SavedToEffective.FirstOrDefault(p => p.Value == effectiveKey);
        if (pair.Key is not null && session.States.GetValueOrDefault(pair.Key)
            == TraceSeriesRestoreState.Applied)
        {
            session.UserRemoved.Add(pair.Key);
        }
    }

    public IReadOnlyList<TraceViewerLiveViewport> CaptureViewportSeries(
        WorkspaceViewStateContext context)
    {
        var items = new List<TraceViewerLiveViewport>(ChartViewModel.Series.Count);
        foreach (var series in ChartViewModel.Series)
        {
            var persisted = context.Sources.ToPersistedSourceId(
                WorkspaceSourceDomain.TraceViewer, "traceviewer", series.SourceId);
            var plot = ChartViewModel.PlotResolver?.Invoke(series.EffectiveKey);
            double? xMin = null, xMax = null;
            if (plot is not null)
            {
                var min = plot.Axes.Bottom.Min;
                var max = plot.Axes.Bottom.Max;
                if (!double.IsNaN(min) && !double.IsNaN(max)) { xMin = min; xMax = max; }
            }

            var key = persisted is null
                ? null
                : new TraceViewerPlottedSeriesKey(
                    persisted,
                    series.MessageName ?? "",
                    CanIdHexOf(series.SignalKey),
                    SignalNameOf(series.SignalKey));
            items.Add(new TraceViewerLiveViewport(
                key, persisted, xMin, xMax, series.IsFocused, series.IsCollapsed));
        }

        return items;
    }
}
```

`CanIdHexOf/SignalNameOf` 从 `SignalKey`（`0x100.RPM`）派生；派生失败返回空符号。`CaptureViewportSeries` 的 `MessageName` 若为空，codec 合并时仍匹配 `messageName=""` 的原文。

`TraceChartViewModel.ApplyViewportTo`：

```csharp
public bool ApplyViewportTo(
    string effectiveKey, double xMin, double xMax, bool isFocused, bool isCollapsed)
{
    var plot = PlotResolver?.Invoke(effectiveKey);
    if (plot is null) return false;
    plot.Axes.SetLimitsX(xMin, xMax);
    var index = Series.ToList().FindIndex(s => s.EffectiveKey == effectiveKey);
    if (index >= 0)
    {
        var current = Series[index];
        if (current.IsFocused != isFocused || current.IsCollapsed != isCollapsed)
            Series[index] = current with { IsFocused = isFocused, IsCollapsed = isCollapsed };
        current.RefreshCallback?.Invoke();
        if (isFocused || isCollapsed) RecomputeHeights();
    }
    return true;
}
```

`CaptureViewports` 与 `ApplyViewports` 改为走 `PlotResolver`（Task 14 统一，但本任务先改读取路径）：

```csharp
var plot = PlotResolver?.Invoke(s.EffectiveKey) ?? s.Plot;
```

`PopulatePlot` 守卫：

```csharp
if (added && !IsViewportRestorePending(series.EffectiveKey))
    plot.Axes.AutoScale();
```

`OnRegistrySourcesChanged` 守卫：

```csharp
if (!IsViewportRestoreActive) RemoveOrphanChartSeries();
ChartViewModel.SyncYAxes();
if (!IsViewportRestoreActive)
    ChartViewModel.SyncXAxis(0, _masterService?.TotalDuration ?? 0);
```

`UnplotSignalFromTableRow` 在删除前记录用户动作：

```csharp
foreach (var s in matches)
{
    RecordUserRemoved(s.EffectiveKey);
    ChartViewModel.RemoveSeries(s);
}
```

`ViewportFixture`（测试文件底部）：

```csharp
internal static class ViewportFixture
{
    public static (TraceViewerViewModel Vm, ITraceSessionRegistry Registry, DbcService Dbc)
        New(params (string Persisted, string Runtime, string Message, string CanId, string Signal)[] sources)
    {
        var registry = Substitute.For<ITraceSessionRegistry>();
        var traceSources = sources.Select(s => new TraceSource(
            s.Runtime, s.Persisted, s.Persisted + ".asc", Colors.Blue, new LineStyle())).ToList();
        registry.Sources.Returns(traceSources);
        var services = new Dictionary<string, ITraceViewerService>();
        foreach (var s in sources)
        {
            var service = Substitute.For<ITraceViewerService>();
            service.LoadedFrames.Returns([Frame(0x100, 0), Frame(0x101, 0)]);
            service.TotalDuration.Returns(1.0);
            registry.GetService(s.Runtime).Returns(service);
            services[s.Runtime] = service;
        }

        var dbc = Substitute.For<DbcService>(Substitute.For<ILogger<DbcService>>());
        dbc.Current.Returns(Document(sources));
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var vm = new TraceViewerViewModel(
            session, registry, dbc, NullLogger<TraceViewerViewModel>.Instance,
            new TraceSessionLibrary(
                Path.Combine(Path.GetTempPath(), $"tmtrace-{Guid.NewGuid():N}.tmtrace"),
                NullLogger<TraceSessionLibrary>.Instance));
        foreach (var s in sources)
        {
            if (vm.WatchedSignals.Any(r =>
                    r.CanIdHex == s.CanId && r.SignalName == s.Signal)) continue;
            vm.WatchedSignals.Add(new WatchedSignalRow(
                canIdHex: s.CanId, messageName: s.Message,
                signalName: s.Signal, unit: "", sourceId: s.Runtime));
        }

        registry.SourcesChanged += Raise.Event<Action>();
        return (vm, registry, dbc);
    }

    private static ReplayFrame Frame(uint id, double timestamp)
        => new(timestamp, id, 8, new byte[8], FrameFlags.None);

    private static DbcDocument Document(
        (string Persisted, string Runtime, string Message, string CanId, string Signal)[] sources)
    {
        var messages = new List<Message>();
        var byId = new Dictionary<uint, Message>();
        foreach (var s in sources)
        {
            var id = uint.Parse(s.CanId[2..], NumberStyles.HexNumber);
            var mergedId = s.CanId.Length > 6 ? id | 0x80000000u : id;
            var signal = new Signal(
                s.Signal, 0, 8, ByteOrder.LittleEndian, DbcValueType.Unsigned,
                1.0, 0.0, 0, 255, "", Array.Empty<string>());
            var message = new Message(
                mergedId, s.Message, 8, "src", [signal],
                IsMultiplexed: false, MultiplexorSignalIndex: null);
            messages.Add(message);
            byId[mergedId] = message;
        }

        return new DbcDocument(
            "", Array.Empty<Node>(), messages, byId,
            new Dictionary<string, ValueTable>());
    }
}
```

（`Frame` / `Document` 用 `ReplayFrame`、`Message`、`Signal`、`DbcDocument` 构造；DBC 的 `MessagesById` 同时登记标准 `0x100` 与扩展位键，测试信号按 `CanIdHex` 区分。）

- [ ] **Step 4: 跑测试通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ViewportRestoreFlowTests|FullyQualifiedName~TraceChartViewModelTests"`
Expected: PASS（既有 viewport 测试不回归）。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/ \
  src/PeakCan.Host.App/ViewModels/TraceChartViewModel/ViewportFlow.cs \
  tests/PeakCan.Host.App.Tests/ViewModels/TraceViewerViewModel/ViewportRestoreFlowTests.cs
git commit -m "feat(workspace): rebuild traceviewer series and apply saved viewports"
```

---

### Task 13: TraceViewer production codec 与注册

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Layout/TraceViewerWorkspaceCodec.cs`
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/TraceViewerWorkspaceCodecTests.cs`

**Interfaces:**
- Produces: `TraceViewerWorkspaceCodec(Func<TraceViewerViewModel?> vmProvider)` 实现 `IWorkspaceViewStateCodec`；组合根 `registry.Register("traceviewer", new TraceViewerWorkspaceCodec(() => (shell.DataContext as AppShellViewModel)?.TraceViewer))`。

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public void Capture_Starts_From_Original_State_And_Keeps_Unknown_Fields()
{
    var (vm, _, _) = ViewportFixture.New(("src:a", "runtime-a", "EngineData", "0x100", "RPM"));
    var codec = new TraceViewerWorkspaceCodec(() => vm);
    var context = ViewportFixture.Context(("src:a", "runtime-a"));
    // 模拟已恢复并应用：直接用 VM 的恢复流建 series，然后注册 Plot。
    vm.RestoreViewports(ViewportFixture.State(
        ("src:a", "EngineData", "0x100", "RPM", 3, 4, false, false)), context);
    var plot = new ScottPlot.Plot();
    vm.ChartViewModel.PlotResolver = _ => plot;
    vm.NotifyPlotReady(vm.ChartViewModel.Series.Single().EffectiveKey);

    var captured = codec.Capture(
        "traceviewer", ViewportFixture.OriginalStateWithUnknown(), context);

    captured["futureField"]!.GetValue<string>().Should().Be("keep");
    captured["viewports"]!.AsArray().Single()!["xMin"]!.GetValue<double>().Should().Be(3);
}

[Fact]
public void Apply_With_Empty_Resolver_Registers_Pending_Without_Throwing()
{
    var (vm, _, _) = ViewportFixture.New();
    var codec = new TraceViewerWorkspaceCodec(() => vm);

    var act = () => codec.Apply("traceviewer", ViewportFixture.State(
        ("src:a", "EngineData", "0x100", "RPM", 1, 2, false, false)),
        WorkspaceViewStateContext.Empty);

    act.Should().NotThrow("S2 空 resolver 是合法暂存");
    vm.IsViewportRestoreActive.Should().BeTrue("Pending 已登记，等待源就绪");
    vm.ChartViewModel.Series.Should().BeEmpty("空 resolver 不得伪造 series");
}

[Fact]
public void Remap_Rewrites_State_Without_Touching_Unknown_Fields()
{
    var (vm, _, _) = ViewportFixture.New();
    var codec = new TraceViewerWorkspaceCodec(() => vm);

    var remapped = codec.RemapPersistedSourceIds(
        ViewportFixture.OriginalStateWithUnknown(),
        new Dictionary<string, string> { ["src:a"] = "src:b" });

    remapped["futureField"]!.GetValue<string>().Should().Be("keep");
    remapped["plottedSeries"]!.AsArray().Single()!["persistedSourceId"]!
        .GetValue<string>().Should().Be("src:b");
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceViewerWorkspaceCodecTests"`
Expected: 编译失败。

- [ ] **Step 3: 实现 codec 与注册**

```csharp
// TraceViewerWorkspaceCodec.cs
using System.Text.Json.Nodes;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Workspace.Layout;

public sealed class TraceViewerWorkspaceCodec(Func<TraceViewerViewModel?> vmProvider)
    : IWorkspaceViewStateCodec
{
    private readonly Func<TraceViewerViewModel?> _vmProvider =
        vmProvider ?? throw new ArgumentNullException(nameof(vmProvider));

    public JsonNode Capture(
        string instanceId, JsonNode originalState, WorkspaceViewStateContext context)
    {
        var vm = _vmProvider() ?? throw new InvalidOperationException(
            $"traceviewer codec capture: VM 未物化 ({instanceId})");
        return TraceViewerViewportState.Merge(
            originalState, vm.CaptureViewportSeries(context),
            context.UnresolvedPersistedSourceIds, vm.UserRemovedViewportKeys);
    }

    public void Apply(string instanceId, JsonNode state, WorkspaceViewStateContext context)
    {
        var vm = _vmProvider() ?? throw new InvalidOperationException(
            $"traceviewer codec apply: VM 未物化 ({instanceId})");
        vm.RestoreViewports(TraceViewerViewportState.Parse(state), context);
    }

    public JsonNode RemapPersistedSourceIds(
        JsonNode state, IReadOnlyDictionary<string, string> persistedSourceIdRemap)
        => TraceViewerViewportState.Remap(state, persistedSourceIdRemap);
}
```

组合根注册（`WindowAndHostedServicesFlow`，在 shell 构造后、`WorkspaceRuntime` 赋值前）：

```csharp
var codecs = sp.GetRequiredService<WorkspaceViewStateCodecRegistry>();
codecs.Register("traceviewer",
    new TraceViewerWorkspaceCodec(() => (shell.DataContext as AppShellViewModel)?.TraceViewer));
```

注意 `shell` 变量在 `new AppShell` 后才存在；把 codecs 注册放到 shell 构造之后、`WorkspaceRuntime = new(...)` 之前。

- [ ] **Step 4: 跑测试通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceViewerWorkspaceCodecTests|FullyQualifiedName~WorkspaceCoordinatorTests"`
Expected: PASS。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/TraceViewerWorkspaceCodec.cs \
  src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs \
  tests/PeakCan.Host.App.Tests/Workspace/TraceViewerWorkspaceCodecTests.cs
git commit -m "feat(workspace): register production traceviewer view state codec"
```

---

### Task 14: View 延迟 Apply、PlotResolver 与完成回调守卫

**Files:**
- Modify: `src/PeakCan.Host.App/Views/TraceViewerView.xaml.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/TraceChartViewModel/ViewportFlow.cs`
- Test: `tests/PeakCan.Host.App.Tests/Views/TraceViewerViewLifecycleTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/TraceChartViewModelTests.cs`

**Interfaces:**
- Consumes: `TraceViewerViewModel.NotifyPlotReady`、`IsViewportRestorePending`、`IsViewportRestoreActive`。
- Produces: `TraceViewerView.OnChartPlotLoaded` 在 `PopulatePlot` 后调用 `vm.NotifyPlotReady(series.EffectiveKey)`；`ApplyCompletionFit(Plot, yMin, yMax, bool fitX)`。

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public void OnChartPlotLoaded_Applies_Pending_Viewport_Exactly_Once()
{
    var (vm, _, _) = ViewportFixture.New(("src:a", "runtime-a", "EngineData", "0x100", "RPM"));
    var context = ViewportFixture.Context(("src:a", "runtime-a"));
    var view = new TraceViewerView(vm);
    var plot = new WpfPlot { DataContext = vm.ChartViewModel.Series[0] };
    vm.RestoreViewports(ViewportFixture.State(
        ("src:a", "EngineData", "0x100", "RPM", 2, 8, false, false)), context);
    vm.ChartViewModel.PlotResolver = key => key == vm.ChartViewModel.Series[0].EffectiveKey
        ? plot.Plot : null;

    InvokeLoaded(view, plot);
    InvokeLoaded(view, plot); // 重复 Loaded 必须是幂等重放

    plot.Plot.Axes.Bottom.Min.Should().Be(2);
    plot.Plot.Axes.Bottom.Max.Should().Be(8);
    vm.AppliedViewportCountForTest.Should().Be(2,
        "每次 Loaded 都幂等重放同一保存轴，但不重建 series");
    vm.ChartViewModel.Series.Should().ContainSingle();
}

[Fact]
public void ApplyCompletionFit_Does_Not_Overwrite_X_When_RestoreManaged()
{
    var plot = new ScottPlot.Plot();
    plot.Axes.SetLimitsX(2, 8);

    TraceViewerView.ApplyCompletionFit(plot, 0, 100, fitX: false);

    plot.Axes.Bottom.Min.Should().Be(2);
    plot.Axes.Bottom.Max.Should().Be(8);
}
```

`InvokeLoaded` 复用 `TraceViewerViewLifecycleTests` 现有反射调用；`AppliedViewportCountForTest` 是 VM 内部计数器（test seam），在 `NotifyPlotReady` 成功应用时自增。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~OnChartPlotLoaded_Applies_Pending_Viewport|FullyQualifiedName~ApplyCompletionFit_Does_Not_Overwrite_X"`
Expected: FAIL（延迟 Apply 未接、fitX 参数不存在）。

- [ ] **Step 3: 实现**

`OnChartPlotLoaded` 在 `PopulatePlot` 之后、interactivity 之前：

```csharp
var addedScatter = vm.PopulatePlot(plot.Plot, series);
// 恢复路径的延迟 Apply：Plot 已登记 + 已填充，应用一次保存轴。
vm.NotifyPlotReady(series.EffectiveKey);
```

`ApplyCompletionFit`：

```csharp
internal static void ApplyCompletionFit(Plot plot, double yMin, double yMax, bool fitX)
{
    ArgumentNullException.ThrowIfNull(plot);
    if (fitX) plot.Axes.AutoScale();
    plot.Axes.SetLimitsY(yMin, yMax);
}
```

完成回调处传入：

```csharp
var restoreManaged = vm.IsViewportRestoreManaged(series.EffectiveKey);
ApplyCompletionFit(plot.Plot, yMin, yMax, fitX: !restoreManaged);
```

`TraceViewerViewModel.IsViewportRestoreManaged(effectiveKey)`：该 effective key 属于 `_viewportRestore.SavedToEffective` 的任一状态（Pending/Built/PlotReady/Applied/Deferred）。Deferred 也属于 managed，但不再阻塞同步。

`AppliedViewportCountForTest`：`internal int AppliedViewportCountForTest { get; private set; }`，在 `NotifyPlotReady` 的 `ApplyViewportTo` 返回 true 时自增。

- [ ] **Step 4: 跑测试通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceViewerViewLifecycleTests|FullyQualifiedName~TraceChartViewModelTests|FullyQualifiedName~ViewportRestoreFlowTests"`
Expected: PASS。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Views/TraceViewerView.xaml.cs \
  src/PeakCan.Host.App/ViewModels/TraceChartViewModel/ViewportFlow.cs \
  src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/ViewportRestoreFlow.cs \
  tests/PeakCan.Host.App.Tests/
git commit -m "feat(workspace): apply saved viewports on chart plot load"
```

---

### Task 15: hidden 延迟物化与 Remove→Create 生命周期钩子

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs`（`IWorkspaceShellAdapter` 接口，位于文件开头）
- Modify: `src/PeakCan.Host.App/AppShell.Workspace.cs`
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`
- Modify: `tests/PeakCan.Host.App.Tests/Workspace/TestWorkspaceShellAdapter.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStartupTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs`

**Interfaces:**
- Produces:
  - `IWorkspaceShellAdapter` 增加 `event Action<string>? ViewMaterialized`、`event Action<string>? ViewRemoving`。
  - `WorkspaceCoordinator.OnViewRemoving(string)`、`OnViewMaterialized(string)`；`_removedViewStates` 缓存。
  - `AppShell` 在 `OnViewInstanceRemoved` 的 traceviewer 分支先调 `WorkspaceCoordinator?.OnViewRemoving(id)` 再 `DisposeCurrentTraceViewer()`。

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public void Hidden_UserReopen_AppliesViewportState_Through_ShellEvent()
{
    var (coordinator, shell, codec) = NewCoordinatorWithRecordingCodec();
    var document = DocumentWithHiddenViewer("""{"saved":1}""");
    coordinator.SetCurrentDocumentForTest(document, @"C:\ws\ws.pcworkspace.json");

    shell.RaiseViewMaterialized("traceviewer");

    codec.AppliedStates.Should().ContainSingle()
        .Which["saved"]!.GetValue<int>().Should().Be(1);
}

[Fact]
public void Remove_Recreate_Captures_Before_Dispose_And_Reapplies_Last_State()
{
    var (coordinator, shell, codec) = NewCoordinatorWithRecordingCodec();
    var document = DocumentWithVisibleViewer("""{"saved":2}""");
    coordinator.SetCurrentDocumentForTest(document, @"C:\ws\ws.pcworkspace.json");
    shell.Views.Add(new WorkspaceLiveView("traceviewer", "traceviewer", ViewInstanceState.Visible));
    codec.CaptureResult = JsonNode.Parse("""{"last":3}""")!;

    shell.CloseView("traceviewer"); // 适配器在关闭前触发 ViewRemoving
    shell.RaiseViewMaterialized("traceviewer");

    codec.AppliedStates.Should().ContainSingle()
        .Which["last"]!.GetValue<int>().Should().Be(3);
}

[Fact]
public void Startup_HiddenViewer_Is_NotMaterialized_Until_UserOpens()
{
    // 启动不物化 hidden；用户从菜单打开时由壳的 ViewMaterialized 事件重放当前文档 state。
    var (coordinator, shell, codec) = NewCoordinatorWithRecordingCodec();
    var document = DocumentWithHiddenViewer("""{"hidden":1}""");

    coordinator.BeginStartup(document, @"C:\ws\ws.pcworkspace.json");

    shell.Materialized.Should().NotContain("traceviewer");
    codec.AppliedStates.Should().BeEmpty("启动期不得强制物化 hidden 视图");

    shell.RaiseViewMaterialized("traceviewer");

    codec.AppliedStates.Should().ContainSingle()
        .Which["hidden"]!.GetValue<int>().Should().Be(1);
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Hidden_UserReopen|FullyQualifiedName~Remove_Recreate|FullyQualifiedName~MaterializeOne_HiddenView"`
Expected: 编译失败（事件/方法不存在）。

- [ ] **Step 3: 实现**

接口追加：

```csharp
public interface IWorkspaceShellAdapter
{
    /// <summary>壳完成一次视图物化后触发（含用户重新打开 hidden 视图）。</summary>
    event Action<string>? ViewMaterialized;

    /// <summary>视图即将被移除、VM 仍存活时触发；必须在 Dispose 之前。</summary>
    event Action<string>? ViewRemoving;
}
```

`TestWorkspaceShellAdapter` 实现：

```csharp
public event Action<string>? ViewMaterialized;
public event Action<string>? ViewRemoving;

public void RaiseViewMaterialized(string id) => ViewMaterialized?.Invoke(id);
public void RaiseViewRemoving(string id) => ViewRemoving?.Invoke(id);

public void Materialize(string id)
{
    Materialized.Add(id);
    Events.Add("materialize:" + id);
    MaterializeHandler(id);
    ViewMaterialized?.Invoke(id);
}

public bool CloseView(string id)
{
    Events.Add("close:" + id);
    ViewRemoving?.Invoke(id); // 生产壳在 Dispose 之前触发；测试替身保持同一顺序
    return Close(id);
}
```

真实适配器 `WorkspaceShellAdapter`：

```csharp
public event Action<string>? ViewMaterialized;
public event Action<string>? ViewRemoving;

public void Materialize(string id)
{
    try
    {
        _shell._viewController!.Materialize(id);
        _shell.EnsureInstanceWiring(id);
        ViewMaterialized?.Invoke(id);
    }
    catch (Exception ex) { _shell.ReportActivationFailure(id, ex); throw; }
}
```

协调器构造函数订阅：

```csharp
_shell.ViewRemoving += OnViewRemoving;
_shell.ViewMaterialized += OnViewMaterialized;
```

协调器实现：

```csharp
private readonly Dictionary<string, JsonNode> _removedViewStates =
    new(StringComparer.Ordinal);

internal void OnViewRemoving(string instanceId)
{
    var view = _currentDocument?.Views.FirstOrDefault(v =>
        string.Equals(v.InstanceId, instanceId, StringComparison.Ordinal));
    if (view is null) return;
    if (!_codecs.TryGet(view.TypeId, out var codec) || codec is null) return;

    var originalState = view.State;
    try
    {
        _removedViewStates[instanceId] =
            codec.Capture(instanceId, originalState, BuildViewStateContext());
    }
    catch (Exception ex)
    {
        _logger.LogWarning(ex, "workspace view capture on remove failed for {Instance}", instanceId);
        _removedViewStates[instanceId] = originalState.DeepClone();
    }
}

internal void OnViewMaterialized(string instanceId)
{
    var view = _currentDocument?.Views.FirstOrDefault(v =>
        string.Equals(v.InstanceId, instanceId, StringComparison.Ordinal));
    if (view is null || _failedViewInstances.Contains(instanceId)) return;
    if (!_codecs.TryGet(view.TypeId, out var codec) || codec is null) return;

    var state = _removedViewStates.TryGetValue(instanceId, out var cached)
        ? cached
        : view.State;
    try
    {
        codec.Apply(instanceId, state.DeepClone(), BuildViewStateContext());
    }
    catch (Exception ex)
    {
        _logger.LogError(ex, "workspace view apply on materialize failed for {Instance}", instanceId);
        _failedViewInstances.Add(instanceId);
        _pinnedViewStates[instanceId] = state.DeepClone();
    }
}
```

`MaterializeOne` 改为：

```csharp
_shell.Materialize(view.InstanceId);
if (_codecs.TryGet(view.TypeId, out var codec) && codec is not null)
{
    var state = _removedViewStates.TryGetValue(view.InstanceId, out var cached)
        ? cached : view.State;
    codec.Apply(view.InstanceId, state.DeepClone(), BuildViewStateContext());
}
```

保存成功后清缓存：`SaveCoreCore`/`SaveAsCoreCore` 成功分支加 `_removedViewStates.Clear();`；teardown 点（Open/New/BeginStartup）同样清空。

`AppShell.OnViewInstanceRemoved` 的 traceviewer 分支：

```csharp
if (string.Equals(typeId, "traceviewer", StringComparison.Ordinal))
{
    WorkspaceCoordinator?.OnViewRemoving(viewInstanceId);
    if (DataContext is AppShellViewModel shellVm)
        shellVm.DisposeCurrentTraceViewer();
    return;
}
```

- [ ] **Step 4: 跑测试通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceStartupTests|FullyQualifiedName~WorkspaceCoordinatorTests|FullyQualifiedName~AppShellDockShellTests"`
Expected: PASS。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs \
  src/PeakCan.Host.App/AppShell.Workspace.cs \
  src/PeakCan.Host.App/AppShell.xaml.cs \
  tests/PeakCan.Host.App.Tests/
git commit -m "feat(workspace): reapply view state across hidden materialize and remove recreate"
```

---

### Task 16: 保存转 Deferred、用户移除信号与真实往返

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Layout/TraceViewerWorkspaceCodec.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/ViewportRestoreFlow.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/TraceViewerViewModel/ViewportRestoreFlowTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/TraceViewerWorkspaceCodecTests.cs`

**Interfaces:**
- Produces: `IWorkspaceViewStateCodecSaveAware { void OnWorkspaceSaved(string instanceId); }`；协调器保存成功后通知 live codec；VM `MarkSavedAndDeferPending` 由 codec 调用。
- Consumes: 用户移除只在 `UnplotSignalFromTableRow` 记录（Task 12）。

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public void Save_PendingBecomesDeferred_AllowsNewLiveCapture()
{
    var (vm, _, _) = ViewportFixture.New(
        ("src:a", "runtime-a", "EngineData", "0x100", "RPM"),
        ("src:new", "runtime-new", "EngineTemp", "0x101", "Temp"));
    var codec = new TraceViewerWorkspaceCodec(() => vm);
    vm.RestoreViewports(ViewportFixture.State(
        ("src:a", "EngineData", "0x100", "RPM", 1, 2, false, false)),
        ViewportFixture.Context(("src:a", "runtime-a")));
    vm.MarkSavedAndDeferPending();

    var live = vm.CaptureViewportSeries(ViewportFixture.Context(
        ("src:a", "runtime-a"), ("src:new", "runtime-new")));

    live.Should().HaveCount(1, "Pending 已转 Deferred，只有新 live 曲线参与捕获");
    live.Single().PersistedSourceId.Should().Be("src:new");
}

[Fact]
public void DeferredOriginal_NoGlobalSyncSuppression()
{
    var (vm, _, _) = ViewportFixture.New(("src:a", "runtime-a", "EngineData", "0x100", "RPM"));
    vm.RestoreViewports(ViewportFixture.State(
        ("src:a", "EngineData", "0x100", "RPM", 1, 2, false, false)),
        ViewportFixture.Context(("src:a", "runtime-a")));
    vm.MarkSavedAndDeferPending();

    vm.IsViewportRestoreActive.Should().BeFalse();
    vm.IsViewportRestorePending(vm.ChartViewModel.Series.FirstOrDefault()?.EffectiveKey ?? "")
        .Should().BeFalse();
}

[Fact]
public void AppliedThenUserRemoved_DropsItem_OnlyAfterSaveCapture()
{
    var (vm, _, _) = ViewportFixture.New(("src:a", "runtime-a", "EngineData", "0x100", "RPM"));
    var context = ViewportFixture.Context(("src:a", "runtime-a"));
    var plot = new ScottPlot.Plot();
    vm.ChartViewModel.PlotResolver = _ => plot;
    vm.RestoreViewports(ViewportFixture.State(
        ("src:a", "EngineData", "0x100", "RPM", 1, 2, false, false)), context);
    var series = vm.ChartViewModel.Series.Single();
    vm.NotifyPlotReady(series.EffectiveKey);
    vm.SetPlotOptIn(vm.WatchedSignals.Single(r => r.SignalName == "RPM"), optIn: false);

    var merged = TraceViewerViewportState.Merge(
        ViewportFixture.OriginalStateWithOneSeries(), vm.CaptureViewportSeries(context),
        new HashSet<string>(), vm.UserRemovedViewportKeys);

    merged["plottedSeries"]!.AsArray().Should().BeEmpty();
}

[Fact]
public void Save_Failure_KeepsPending()
{
    // 协调器保存失败时不得调用 OnWorkspaceSaved。
    var (vm, _, _) = ViewportFixture.New(("src:a", "runtime-a", "EngineData", "0x100", "RPM"));
    vm.RestoreViewports(ViewportFixture.State(
        ("src:a", "EngineData", "0x100", "RPM", 1, 2, false, false)),
        ViewportFixture.Context(("src:a", "runtime-a")));
    var coordinator = CoordinatorWithCodec(vm, out var store, out var path);
    // 让写盘失败（目标目录被占用）
    Directory.CreateDirectory(path);

    var result = coordinator.SaveCore();

    result.Ok.Should().BeFalse();
    vm.IsViewportRestoreActive.Should().BeTrue("保存失败必须保持 Pending 与同步抑制");
}
```

其余 §6.3 用例在本任务补齐（名称完整）：

- `TraceViewer_Viewport_RoundTrips`（上面的真实 Open 往返；覆盖带/不带 message-name 前缀两种 key）
- `ZeroFrameSeries_Is_Not_Recovered_Preserves_Original`：builder 返回 null → 原项保留 + warning。
- `TwoSeries_DifferentAxes_BothSurvive_Rebuild`（Task 12 已写）
- `FillCompletion_Before_And_After_Apply_Keeps_SavedAxes`：两种顺序都只允许 Y 变化。
- `RepeatedLoaded_ReappliesAxes_WithoutRebuild`（Task 14 已写）
- `SourcesChanged_DuringRestore_DoesNotSyncAxes`（Task 12 已写）
- `Remove_Recreate_TraceViewer_ReappliesViewportState`（Task 15 已写）
- `PartialSeriesRestore_Save_KeepsFailedItems_AndLiveAxes`：整视图 pin 不能通过（失败项原文保留、成功项写新轴）。
- `BuiltThenApplyFailed_KeepsOriginal`：Built 后 `ApplyViewportTo` 抛错/返回 false，保存不得删除原项。
- `DeferredOriginal_NotDeletedWithoutUserRemove`：Deferred 项无用户信号时保存保留。
- `Codec_Apply_Failure_Keeps_Original_State_On_Save`：Apply 抛错 → coordinator pin 原 state；保存不丢。
- `RemapPersistedSourceIds_UseAsNew`：state 两数组都改写到新 id。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Save_PendingBecomesDeferred|FullyQualifiedName~DeferredOriginal_NoGlobalSyncSuppression|FullyQualifiedName~Save_Failure_KeepsPending"`
Expected: FAIL（无保存通知，Pending 不转态）。

- [ ] **Step 3: 实现保存通知与真实往返**

codec：

```csharp
public interface IWorkspaceViewStateCodecSaveAware
{
    void OnWorkspaceSaved(string instanceId);
}

public sealed class TraceViewerWorkspaceCodec(
    Func<TraceViewerViewModel?> vmProvider) : IWorkspaceViewStateCodec,
    IWorkspaceViewStateCodecSaveAware
{
    public void OnWorkspaceSaved(string instanceId)
        => _vmProvider()?.MarkSavedAndDeferPending();
}
```

协调器 `SaveCoreCore` / `SaveAsCoreCore` 成功分支（`_session.MarkSaved` 之后）：

```csharp
foreach (var liveView in liveViews)
{
    if (_codecs.TryGet(liveView.TypeId, out var codec)
        && codec is IWorkspaceViewStateCodecSaveAware saveAware)
    {
        try { saveAware.OnWorkspaceSaved(liveView.InstanceId); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "workspace saved hook failed for {Instance}",
                liveView.InstanceId);
        }
    }
}
_removedViewStates.Clear();
```

注意：`OnWorkspaceSaved` 必须在 `_store.Save` 成功之后调用，不得在 `CaptureLiveProjectionAsync` 或 `BuildDocument` 阶段调用。

用户移除记录只在 `UnplotSignalFromTableRow`（Task 12）；`OnRegistrySourcesChanged` 的 orphan 移除不得调用 `RecordUserRemoved`。

真实往返测试（扩展 `TraceViewerWorkspaceCodecTests`）：

```csharp
[Fact]
public async Task TraceViewer_Viewport_RoundTrips_Through_Real_Open()
{
    var (vm, registry, dbc) = ViewportFixture.New(
        ("src:a", "runtime-a", "EngineData", "0x100", "RPM"));
    var codec = new TraceViewerWorkspaceCodec(() => vm);
    var codecs = new WorkspaceViewStateCodecRegistry();
    codecs.Register("traceviewer", codec);
    var shell = new TestWorkspaceShellAdapter();
    shell.Views.Add(new WorkspaceLiveView("traceviewer", "traceviewer", ViewInstanceState.Visible));
    shell.MaterializeHandler = _ => { }; // VM 已由 codec provider 提供
    var coordinator = CoordinatorWithShell(shell, codecs, out var store, out var path);
    var document = DocumentWithViewportState("src:a");
    store.Save(document, path).Ok.Should().BeTrue();

    var opened = await coordinator.OpenAsync(path, null);
    opened.Ok.Should().BeTrue(opened.Message);

    // 打开后重建的 series 必须拿到保存轴（Plot 由 View 在 OnChartPlotLoaded 注册，
    // 测试里用真实 WpfPlot 走同一回调）。
    var series = vm.ChartViewModel.Series.Single();
    var plot = new ScottPlot.WPF.WpfPlot { DataContext = series };
    TraceViewerViewLifecycleTests.InvokeLoaded(new TraceViewerView(vm), plot);

    plot.Plot.Axes.Bottom.Min.Should().Be(1.5);
    plot.Plot.Axes.Bottom.Max.Should().Be(7.5);
    vm.AppliedViewportCountForTest.Should().Be(1);

    var second = new WorkspaceViewStateCodecRegistry();
    second.Register("traceviewer", codec);
    var captured = codec.Capture(
        "traceviewer", document.Views.Single().State, ViewportFixture.Context(("src:a", "runtime-a")));
    captured["viewports"]!.AsArray().Single()!["xMin"]!.GetValue<double>()
        .Should().Be(1.5, "保存必须写回真实轴值");
}
```

（`CoordinatorWithShell` 复用 `WorkspaceCoordinatorTests.NewCoordinator` 的形状；`DocumentWithViewportState` 的 state 使用 Task 11 的持久形状。）

- [ ] **Step 4: 跑测试通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ViewportRestoreFlowTests|FullyQualifiedName~TraceViewerWorkspaceCodecTests|FullyQualifiedName~WorkspaceCoordinatorTests"`
Expected: PASS。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs \
  src/PeakCan.Host.App/Workspace/Layout/TraceViewerWorkspaceCodec.cs \
  src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/ViewportRestoreFlow.cs \
  tests/PeakCan.Host.App.Tests/
git commit -m "feat(workspace): defer pending viewports after save and honor user removal"
```

---

## Phase D：启动 AutoSaver 门闩

### Task 17: WorkspaceRestoreGate 排他、AutoSaver 检查点与 App 接线

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceRestoreGate.cs`
- Modify: `src/PeakCan.Host.App/Services/Trace/SessionAutoSaver.cs`
- Modify: `src/PeakCan.Host.App/Services/Trace/TraceSessionAutoSaver.cs`
- Modify: `src/PeakCan.Host.App/Services/Trace/ReplaySessionAutoSaver.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/WorkspaceFlow.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs`
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs`
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/ViewModelsBatch2Flow.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Trace/WorkspaceRestoreGateTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Trace/TraceSessionAutoSaverTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Trace/ReplaySessionAutoSaverTests.cs`

**Interfaces:**
- Produces:
  - `IWorkspaceRestoreGate { void Close(); bool IsClosed { get; } Task<IDisposable> EnterRestoreAsync(CancellationToken); Task WaitForRestoresToFinishAsync(CancellationToken); }`
  - `WorkspaceRestoreSuppressedException`；`RestoreAnswer.Suppressed`；`RestoreOutcome.Suppressed`。
  - `SessionAutoSaver` 基类可选 `IWorkspaceRestoreGate? gate`；Outcome `Suppressed` 不写 prefs、不提示、不应用。
  - `AppShellViewModel.WorkspaceRestoreGate` 属性（组合根注入）；`OpenWorkspace`/`OpenRecentWorkspace` 在弹对话框前 `Close()`。
  - `WorkspaceCoordinator.OpenAsync` 入口 `Close()` + `WaitForRestoresToFinishAsync`。

- [ ] **Step 1: 写失败测试**

```csharp
// WorkspaceRestoreGateTests.cs
[Fact]
public async Task Close_Makes_EnterRestore_Suppressed()
{
    var gate = new WorkspaceRestoreGate();
    gate.Close();

    var act = async () => await gate.EnterRestoreAsync(CancellationToken.None);

    await act.Should().ThrowAsync<WorkspaceRestoreSuppressedException>();
    gate.IsClosed.Should().BeTrue();
}

[Fact]
public async Task WaitForRestoresToFinish_Blocks_Until_Lease_Disposed()
{
    var gate = new WorkspaceRestoreGate();
    var lease = await gate.EnterRestoreAsync(CancellationToken.None);
    var waiter = gate.WaitForRestoresToFinishAsync(CancellationToken.None);
    await Task.Delay(20);
    waiter.IsCompleted.Should().BeFalse("排他通道仍被 auto-saver 持有");

    lease.Dispose();

    await waiter;
}
```

AutoSaver：

```csharp
[Fact]
public async Task PromptYes_ClosedBeforeApply_NoApply()
{
    var (saver, session, prompt, prefs, gate) = NewGateFixture();
    prompt.Result = MessageBoxResult.Yes;
    gate.Close();

    var outcome = await saver.ApplyAutoSnapshotAsync(session, CancellationToken.None);

    outcome.Answer.Should().Be(RestoreAnswer.Suppressed);
    outcome.Applied.Should().BeFalse();
    prompt.Calls.Should().Be(0, "门闩关闭时不得提示");
    prefs.SaveCount.Should().Be(0, "Suppressed 不得写 preferences");
    await session.DidNotReceive().OpenSessionAsync(Arg.Any<string>());
}

[Fact]
public async Task PromptNo_ClosedBeforePrefsSave_NeverRestoreUnchanged()
{
    var (saver, session, prompt, prefs, gate) = NewGateFixture();
    prompt.Result = MessageBoxResult.No;
    var savesBefore = prefs.SaveCount;

    gate.Close();
    var outcome = await saver.ApplyAutoSnapshotAsync(session, CancellationToken.None);

    outcome.Answer.Should().Be(RestoreAnswer.Suppressed);
    prefs.SaveCount.Should().Be(savesBefore, "Suppressed 不得写 preferences");
    prefs.Current.NeverRestore.Should().BeFalse();
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceRestoreGateTests|FullyQualifiedName~PromptYes_ClosedBeforeApply"`
Expected: 编译失败（门闩 API / Suppressed 不存在）。

- [ ] **Step 3: 实现**

```csharp
// WorkspaceRestoreGate.cs（补全）
public interface IWorkspaceRestoreGate
{
    void Close();
    bool IsClosed { get; }
    Task<IDisposable> EnterRestoreAsync(CancellationToken ct);
    Task WaitForRestoresToFinishAsync(CancellationToken ct);
}

public sealed class WorkspaceRestoreSuppressedException : Exception
{
    public WorkspaceRestoreSuppressedException()
        : base("workspace restore latch is closed") { }
}

public sealed class WorkspaceRestoreGate : IWorkspaceRestoreGate
{
    private readonly SemaphoreSlim _mutex = new(1, 1);
    private volatile bool _closed;

    public bool IsClosed => _closed;

    public void Close() => _closed = true;

    public async Task<IDisposable> EnterRestoreAsync(CancellationToken ct)
    {
        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        if (_closed)
        {
            _mutex.Release();
            throw new WorkspaceRestoreSuppressedException();
        }

        return new Lease(this);
    }

    public async Task WaitForRestoresToFinishAsync(CancellationToken ct)
    {
        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        _mutex.Release();
    }

    private sealed class Lease(WorkspaceRestoreGate owner) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner._mutex.Release();
        }
    }
}
```

`SessionAutoSaver`：

```csharp
private readonly IWorkspaceRestoreGate? _gate;

protected SessionAutoSaver(
    TraceSessionLibrary library, IAutoSavePrefsStore prefs, IMessageBoxPrompt prompt,
    ILogger logger, string autoSavePath, IWorkspaceRestoreGate? gate = null)
{
    _library = library ?? throw new ArgumentNullException(nameof(library));
    _prefs = prefs ?? throw new ArgumentNullException(nameof(prefs));
    _prompt = prompt ?? throw new ArgumentNullException(nameof(prompt));
    _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    AutoSavePath = autoSavePath ?? throw new ArgumentNullException(nameof(autoSavePath));
    _gate = gate;
    var dir = Path.GetDirectoryName(AutoSavePath);
    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
}

public async Task<RestoreOutcome> ApplyAutoSnapshotAsync(TVm vm, CancellationToken ct)
{
    ArgumentNullException.ThrowIfNull(vm);
    IDisposable? lease = null;
    if (_gate is not null)
    {
        try { lease = await _gate.EnterRestoreAsync(ct).ConfigureAwait(true); }
        catch (WorkspaceRestoreSuppressedException) { return RestoreOutcome.Suppressed; }
    }

    try
    {
        if (_gate?.IsClosed == true) return RestoreOutcome.Suppressed;

        var prefs = await _prefs.LoadAsync(ct).ConfigureAwait(true);
        if (_gate?.IsClosed == true) return RestoreOutcome.Suppressed;
        if (prefs.NeverRestore)
            return new RestoreOutcome(false, false, RestoreAnswer.NeverRestore);

        var load = await TryLoadAutoSnapshotAsync(ct).ConfigureAwait(true);
        if (_gate?.IsClosed == true) return RestoreOutcome.Suppressed;
        if (load.Dto is null)
            return new RestoreOutcome(false, false, RestoreAnswer.NoFile);

        var owner = Application.Current?.MainWindow;
        var answer = await _prompt.ShowAsync(
            RestorePromptTitle, FormatRestoreMessage(load.SavedAt), owner).ConfigureAwait(true);
        if (_gate?.IsClosed == true) return RestoreOutcome.Suppressed;

        if (answer != MessageBoxResult.Yes)
        {
            if (_gate?.IsClosed == true) return RestoreOutcome.Suppressed;
            await _prefs.SaveAsync(new AutoSavePrefs(NeverRestore: true), ct).ConfigureAwait(true);
            return new RestoreOutcome(false, true, RestoreAnswer.No);
        }

        if (_gate?.IsClosed == true) return RestoreOutcome.Suppressed;
        var missing = await ApplySnapshotToVmAsync(vm, load.SourceFile).ConfigureAwait(true);
        if (missing.Count > 0) OnMissing(load.SourceFile, missing.Count);
        return new RestoreOutcome(true, true, RestoreAnswer.Yes);
    }
    catch (Exception ex)
    {
        OnApplyFailed(ex);
        return new RestoreOutcome(false, true, RestoreAnswer.ApplyFailed);
    }
    finally
    {
        lease?.Dispose();
    }
}
```

`RestoreAnswer.Suppressed` 追加枚举值；`RestoreOutcome.Suppressed { get; } = new(false, false, RestoreAnswer.Suppressed);`。

测试辅助 `InMemoryPrefsStore` 增加：

```csharp
public int SaveCount { get; private set; }
public Task SaveAsync(AutoSavePrefs prefs, CancellationToken ct)
{
    SaveCount++;
    Current = prefs;
    return Task.CompletedTask;
}
```

`TraceSessionAutoSaver` / `ReplaySessionAutoSaver` 两个 ctor 末尾加 `IWorkspaceRestoreGate? gate = null` 并透传 base。DI 注册顺序保证单例：

```csharp
services.AddSingleton<PeakCan.Host.App.Workspace.Recovery.IWorkspaceRestoreGate,
    PeakCan.Host.App.Workspace.Recovery.WorkspaceRestoreGate>();
```

`WorkspaceCoordinator.OpenAsync` 入口（busy 检查之后）：

```csharp
_restoreGate.Close();
await _restoreGate.WaitForRestoresToFinishAsync(ct).ConfigureAwait(true);
```

`AppShellViewModel.WorkspaceFlow`：

```csharp
public IWorkspaceRestoreGate? WorkspaceRestoreGate { get; set; }

[RelayCommand]
private void OpenWorkspace()
{
    WorkspaceRestoreGate?.Close(); // 文件对话框之前关门
    var path = _fileDialogs.ShowOpenDialog(
        "PeakCan 工作区 (*.pcworkspace.json)|*.pcworkspace.json|所有文件 (*.*)|*.*");
    if (!string.IsNullOrWhiteSpace(path))
        Request(new(WorkspaceCommandKind.Open, path));
}

[RelayCommand]
private void OpenRecentWorkspace(string? path)
{
    WorkspaceRestoreGate?.Close();
    if (!string.IsNullOrWhiteSpace(path))
        Request(new(WorkspaceCommandKind.OpenRecent, path));
}
```

组合根在构造 `AppShellViewModel` 后设置 `WorkspaceRestoreGate`（或作为可选 ctor 参数）；`AppShell.OnWorkspaceCommandRequested` 在 dispatch 前 `WorkspaceRuntime?.RestoreGate?.Close()` 作为第二道防线。

本任务还要补齐 §6.4 的全部用例（名称完整）：

- `OpenWorkspace_Startup_Does_Not_Invoke_Trace_AutoSaver`
- `OpenWorkspace_Startup_Does_Not_Invoke_Replay_AutoSaver`
- `Late_Trace_AutoSaver_After_Open_Does_Not_Prompt_Or_Apply`
- `Late_Replay_AutoSaver_After_Open_Does_Not_Prompt_Or_Apply`
- `Open_Failure_Leaves_Latch_Closed`
- `Open_Cancel_Leaves_Latch_Closed`
- `OpenDialog_NotReturned_LatchClosed_NoPromptApply`
- `PromptYes_ClosedBeforeApply_NoApply`
- `PromptNo_ClosedBeforePrefsSave_NeverRestoreUnchanged`
- `Normal_Startup_Still_Allows_Both_Prompts`（Yes/Yes、Yes/No、No/Yes、No/No）
- `PartialRestore_Startup_Skips_AutoSavers`
- `OnExit_Saves_Each_Service_Exactly_Once`
- `Suppressed_Outcome_IsNot_NoYesOrApplyFailed`

每条 fixture 必须让快照内容与 workspace 明确不同；正对照用独立 NormalStartup fixture，不能复用被抑制的那一份。

- [ ] **Step 4: 跑 AutoSaver 全组测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceRestoreGateTests|FullyQualifiedName~TraceSessionAutoSaverTests|FullyQualifiedName~ReplaySessionAutoSaverTests|FullyQualifiedName~SessionAutoSaverBaseTests"`
Expected: PASS；新增用例覆盖 §6.4 的 startup/late/races/prefs/OnExit。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Recovery/WorkspaceRestoreGate.cs \
  src/PeakCan.Host.App/Services/Trace/ \
  src/PeakCan.Host.App/ViewModels/AppShellViewModel/WorkspaceFlow.cs \
  src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs \
  src/PeakCan.Host.App/Composition/AppHostBuilder/ \
  tests/PeakCan.Host.App.Tests/Services/Trace/
git commit -m "feat(workspace): serialize auto-saver restore with workspace recovery"
```

---

## Phase E：反向验证与收尾

### Task 18: R1a–R29c 反向验证、验收边界与最终审查

**Files:**
- Modify: `.superpowers/sdd/2026-12-05-workspace-viewports/progress.md`（本计划的 SDD ledger）
- Modify: `.superpowers/sdd/2026-12-05-workspace-viewports/decisions.md`（记录实施裁决）
- No production changes except required fixes found by verification.

**Interfaces:**
- Consumes: spec §7 四列表；全部 9c 测试。
- Produces: ledger 中每行的实际 RED/GREEN 命令与输出摘要；验收边界声明。

- [ ] **Step 1: 把 spec §7 表原样落入 ledger**

在 `progress.md` 复制 spec §7 的 R1a–R29c 表头与 29 行（四列：唯一生产锚点、注入步骤、完整测试名、精确红断言/fixture）。每行下方留：

```markdown
- RED: `<命令>` → `<测试名>` 失败：<实际断言消息>
- REVERT: `git checkout -- <文件>`；GREEN: `<命令>` → PASS
```

- [ ] **Step 2: 逐行执行反向验证**

对每一行：

1. 只改该行指定的唯一生产锚点；
2. 跑该行指定测试（完整 `--filter` 名称）；
3. 记录 RED（必须是行为断言失败；编译失败不算）；
4. `git checkout -- <改动文件>` 恢复；
5. 再跑同一测试确认 GREEN；
6. 把实际输出摘要写入 ledger。

禁止合并破坏点；禁止用“删掉整段后测试没跑”当 RED。若某行 RED 不出现，先查 fixture 是否被兜底分支满足（spec §7 的自约束），补 fixture 而不是改断言。

- [ ] **Step 3: 验收边界核对**

逐条对照 spec §1.2 非目标：

```markdown
- sharedEvidence / timeCursor / linkGroups / followOptions：仍不透明透传，无生成/校验。
- TraceViewer 共享证据发布/定位：未实现（无生产者）。
- .tmtrace bundle 格式与 Viewports 字段：未改，生产仍为空。
- Trace/Replay 无 chart subplots：空 Viewports 是正确行为。
- bundle+raw 混合、多 bundle：沿用 9b warning 跳过，9c 未定义合并顺序。
- UDS/Signal/DBC/ODX/A2L/参数集/Bench producer：未实现。
```

在 ledger 写明：**9b+9c 通过 ≠ 总 spec §8 完整**；上述四项另立 spec。

- [ ] **Step 4: 全量定向测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Workspace|FullyQualifiedName~TraceViewer"`

记录通过/失败数；失败必须如实贴输出，不得以“已知失败”带过。若出现与本计划无关的既有失败，先确认基线（`git stash` 禁止；用 HEAD 的测试结果对照），在 ledger 标注归属，不要顺手修。

- [ ] **Step 5: 最终代码审查**

按 subagent-driven-development 的收尾要求，派一次 whole-branch review（最 capable 模型），重点：

```text
- 启动 S0–S6 的每个终态是否都有测试；
- 任何 codec Capture 是否仍可能写入 runtime GUID；
- Pending→Deferred 是否只在 Save 成功之后；
- OnViewRemoving 是否真的在 DisposeCurrentTraceViewer 之前；
- 门闩是否可能被复位或被绕过；
- §7 每行 RED 是否来自行为断言。
```

审查发现按 receiving-code-review 处理；load-bearing 问题修复后重跑对应定向测试并更新 ledger。

- [ ] **Step 6: 计划完成记录**

在 ledger 追加：

```markdown
Task 18: complete — R1a–R29c executed; 9c acceptance boundary recorded.
```

不 commit / push 到主仓库；分支整合方式由用户决定。

---

## Self-Review 记录（撰写后自检）

- **Spec 覆盖**：§1.1 三项范围分别落到 Task 1–10（启动）、1–4+11–16（身份/Viewports）、17（AutoSaver）；§3.4 共享 Finalize 在 Task 5/7；§4.7 三路合并在 Task 11/16；§5 门闩在 Task 6/17；§6 测试映射到各任务；§7 在 Task 18。
- **占位符扫描**：未使用 TBD/TODO；每个代码步骤都给了签名与行为；测试辅助类 `ViewportFixture` 给了构造口径。
- **类型一致性**：`WorkspaceViewStateContext`/`IWorkspaceSourceIdentityResolver`/`WorkspaceSourceIdentityMap` 在 Task 1/2 定义，Task 3/4/12/13/16 复用同一名称；`WorkspaceStartupOutcome`/`WorkspaceStartupCompletion` 在 Task 6/7 定义，Task 9 复用。
- **Review Focus**：五条高风险均在对应任务有测试（hidden 重开 Task 15、保存转态 Task 16、Remove→Create Task 15、启动关闭 Task 8、S2 空 resolver Task 12/13）。

> 执行顺序按 Phase A → B → C → D → E；每个任务先 RED 后 GREEN，任务级 commit 只落在当前 worktree 分支。

---

## 附录：共享测试夹具（各任务直接复用，不得另造）

```csharp
// tests/PeakCan.Host.App.Tests/Workspace/WorkspaceTestSupport.cs
internal sealed class FixedClosePrompt(WorkspaceCloseChoice choice) : IWorkspaceClosePrompt
{
    public WorkspaceCloseChoice Choice { get; set; } = choice;
    public int Calls { get; private set; }

    public WorkspaceCloseChoice Ask(string title, string message, Window? owner)
    {
        Calls++;
        return Choice;
    }
}

internal static WorkspaceClosingHooks NoopHooks(
    Func<Window?, string?>? chooseSavePath = null)
    => new(() => true, () => true, () => { }) { ChooseSavePath = chooseSavePath };

/// <summary>记录 Apply/Capture；Capture 返回 originalState（或预设结果）。</summary>
internal sealed class TestRecordingCodec : IWorkspaceViewStateCodec
{
    public List<JsonNode> AppliedStates { get; } = [];
    public List<WorkspaceViewStateContext> AppliedContexts { get; } = [];
    public List<JsonNode> CapturedOriginals { get; } = [];
    public JsonNode? CaptureResult { get; set; }

    public JsonNode Capture(
        string instanceId, JsonNode originalState, WorkspaceViewStateContext context)
    {
        CapturedOriginals.Add(originalState.DeepClone());
        return CaptureResult?.DeepClone() ?? originalState.DeepClone();
    }

    public void Apply(string instanceId, JsonNode state, WorkspaceViewStateContext context)
    {
        AppliedStates.Add(state.DeepClone());
        AppliedContexts.Add(context);
    }

    public JsonNode RemapPersistedSourceIds(
        JsonNode state, IReadOnlyDictionary<string, string> persistedSourceIdRemap)
        => TraceViewerViewportState.Remap(state, persistedSourceIdRemap);
}

/// <summary>
/// 启动测试夹具：coordinator + 假 recovery host + recording codec + 门闩。
/// host.InspectAsync 返回空候选；StageAsync 由 SetupHost 配置。
/// </summary>
internal sealed class StartupFixture
{
    public WorkspaceCoordinator Coordinator { get; }
    public IWorkspaceRecoveryHost Host { get; }
    public TestWorkspaceShellAdapter Shell { get; }
    public WorkspaceSession Session { get; }
    public WorkspaceRestoreGate Gate { get; }
    public TestRecordingCodec Codec { get; }

    public StartupFixture()
    {
        var dir = Directory.CreateTempSubdirectory();
        WorkspacePath = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        Store = new WorkspaceStore(new WorkspaceFileStore());
        Shell = new TestWorkspaceShellAdapter();
        Session = new WorkspaceSession();
        Gate = new WorkspaceRestoreGate();
        Codec = new TestRecordingCodec();
        var codecs = new WorkspaceViewStateCodecRegistry();
        codecs.Register("traceviewer", Codec);
        Host = Substitute.For<IWorkspaceRecoveryHost>();
        Host.InspectAsync(Arg.Any<WorkspaceResourceParseResult>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(new WorkspaceRecoveryInspection(
                new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>(),
                new Dictionary<string, TraceSessionBundleDto>(),
                new Dictionary<string, string>()));
        Coordinator = new WorkspaceCoordinator(
            Store, new ImmediateLoader(Store), new WorkspaceViewRegistry(), codecs,
            Session, Shell, new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance, Host,
            Substitute.For<IWorkspaceResourceChoicePrompt>(),
            Substitute.For<IWorkspaceContentHasher>())
            .WithRestoreGateForTest(Gate);
    }

    public string WorkspacePath { get; }
    public WorkspaceStore Store { get; }

    public void StageRestored(bool restored)
    {
        var binding = new WorkspaceSessionBinding(
            "r1", "traceviewer", WorkspaceSourceDomain.TraceViewer, "TraceViewer",
            "src:a", null, null, null, null, null, null, new JsonObject());
        var staged = new WorkspaceStagedSession(
            trace: null, replay: null, warnings: [],
            bindings: [binding],
            restoredResourceIds: restored ? ["r1"] : [],
            restoredBindingKeys: restored ? [binding.Key] : [],
            bindingRuntimeSourceIds: restored
                ? new Dictionary<string, string> { [binding.Key] = "runtime-a" }
                : new Dictionary<string, string>(),
            unresolvedBindingKeys: restored ? [] : [binding.Key])
        {
            TraceBundleResourceId = null,
            ReplayBundleResourceId = null,
        };
        if (!restored) staged.Dispose();
        Host.StageAsync(Arg.Any<WorkspaceRecoveryInspection>(),
                Arg.Any<WorkspaceRestorePlan>(), Arg.Any<WorkspaceDecisionSet>(),
                Arg.Any<CancellationToken>())
            .Returns(staged);
    }
}

internal static class WorkspaceStartupDocuments
{
    public static WorkspaceDocument OneRawBinding() => new(
        1, "ws", null,
        [new WorkspaceViewEntry("traceviewer", "traceviewer",
            WorkspaceLifecycle.Visible, new JsonObject(), null)],
        new WorkspaceDockTree(null, null, [], null), null,
        [JsonNode.Parse(
            """{"id":"r1","kind":"asc","path":"a.asc","pathKind":"relative"}""")!.AsObject()],
        [JsonNode.Parse(
            """{"resourceId":"r1","viewInstance":"traceviewer","sourceDomain":"TraceViewer","persistedSourceId":"src:a"}""")!.AsObject()],
        null, null, new JsonArray(), new JsonObject(), null, null);

    public static WorkspaceDocument CorruptResource() => new(
        1, "ws", null, [], new WorkspaceDockTree(null, null, [], null), null,
        [JsonNode.Parse("""{"id":"r1","kind":"dbc","path":"a.dbc","fingerprint":"md5:bad"}""")!.AsObject()],
        new JsonArray(), null, null, new JsonArray(), new JsonObject(), null, null);
}
```

`WorkspaceStartupTests` 的 `NewStartupFixture()` 返回 `new StartupFixture()` 的字段元组；`SetupHost(host, restored)` 调 `fixture.StageRestored(restored)`；`WriteStartupDocument(doc)` 用 `fixture.Store.Save(doc, fixture.WorkspacePath)`（先 `Directory.CreateDirectory`）。`StartupDocWithOneRawBinding`/`StartupDocWithCorruptResource` 分别委托 `WorkspaceStartupDocuments.OneRawBinding()` / `CorruptResource()`。

Viewport 测试夹具（`ViewportFixture`）在 Task 12 Step 3 已定义；补两个便捷方法：

```csharp
public static WorkspaceViewStateContext Context(params (string Persisted, string Runtime)[] pairs)
    => new(
        new WorkspaceSourceIdentityResolver(pairs.Select(p => (
            WorkspaceSourceDomain.TraceViewer, "traceviewer", p.Persisted, p.Runtime))),
        new Dictionary<string, string>(),
        new HashSet<string>());

public static TraceViewerViewportState State(
    params (string Persisted, string Message, string CanId, string Signal,
        double XMin, double XMax, bool Focused, bool Collapsed)[] items)
{
    var series = items.Select(i => new TraceViewerPlottedSeriesKey(
        i.Persisted, i.Message, i.CanId, i.Signal)).ToList();
    var viewports = items.Select(i => new TraceViewerViewportEntry(
        new TraceViewerPlottedSeriesKey(i.Persisted, i.Message, i.CanId, i.Signal),
        i.XMin, i.XMax, i.Focused, i.Collapsed)).ToList();
    return new TraceViewerViewState(series, viewports, []);
}

public static JsonNode OriginalStateWithUnknown() => JsonNode.Parse("""
    {"futureField":"keep","plottedSeries":[{"persistedSourceId":"src:a","messageName":"EngineData","canIdHex":"0x100","signalName":"RPM","unknownSeries":7}],
     "viewports":[{"persistedSourceId":"src:a","messageName":"EngineData","canIdHex":"0x100","signalName":"RPM","xMin":1,"xMax":2,"isFocused":false,"isCollapsed":false,"unknownViewport":"keep"}]}
    """)!;

public static JsonNode OriginalStateWithOneSeries() => OriginalStateWithUnknown();
```

`InvokeLoaded` 直接复用 `TraceViewerViewLifecycleTests` 的反射调用（定义在该测试类内部，设为 `internal static` 供 codec 测试调用）：

```csharp
internal static void InvokeLoaded(TraceViewerView view, WpfPlot plot)
    => typeof(TraceViewerView)
        .GetMethod("OnChartPlotLoaded", BindingFlags.NonPublic | BindingFlags.Instance)!
        .Invoke(view, [plot, new RoutedEventArgs(FrameworkElement.LoadedEvent)]);
```

AutoSaver 夹具：

```csharp
// tests/PeakCan.Host.App.Tests/Services/Trace/GateFixture.cs
internal sealed class GateFixture
{
    public TraceSessionAutoSaver Saver { get; }
    public ITraceSessionService Session { get; }
    public TestPrompt Prompt { get; } = new();
    public InMemoryPrefsStore Prefs { get; } = new();
    public WorkspaceRestoreGate Gate { get; } = new();

    public GateFixture(string tempDir)
    {
        Session = Substitute.For<ITraceSessionService>();
        Session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        Session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        Session.HasContent.Returns(true);
        Session.BuildSnapshot().Returns(new TraceSessionBundleDto
        {
            Sources = [new BundleSourceDto { SourceId = "s1", Path = "a.asc" }],
        });
        var path = Path.Combine(tempDir, $"auto-{Guid.NewGuid():N}.tmtrace");
        var library = new TraceSessionLibrary(path, NullLogger<TraceSessionLibrary>.Instance);
        Session.OpenSessionAsync(Arg.Any<string>())
            .Returns(Task.FromResult<IReadOnlyList<string>>([]));
        Saver = new TraceSessionAutoSaver(
            Session, library, Prefs, Prompt,
            NullLogger<TraceSessionAutoSaver>.Instance, path, Gate);
    }
}
```

```csharp
internal sealed class TestPrompt : IMessageBoxPrompt
{
    public MessageBoxResult Result { get; set; } = MessageBoxResult.Cancel;
    public int Calls { get; private set; }

    public Task<MessageBoxResult> ShowAsync(string title, string message, Window? owner)
    {
        Calls++;
        return Task.FromResult(Result);
    }

    public Task<MessageBoxResult> ShowInformationAsync(
        string title, string message, Window? owner)
        => Task.FromResult(MessageBoxResult.OK);

    public bool Confirm(string title, string message, Window? owner) => true;
}

private static (TraceSessionAutoSaver Saver, ITraceSessionService Session,
    TestPrompt Prompt, InMemoryPrefsStore Prefs, WorkspaceRestoreGate Gate) NewGateFixture()
{
    var fixture = new GateFixture(Directory.CreateTempSubdirectory().FullName);
    return (fixture.Saver, fixture.Session, fixture.Prompt, fixture.Prefs, fixture.Gate);
}
```

`NewGateFixture()` 返回五元组 `(Saver, Session, Prompt, Prefs, Gate)`。

`WorkspaceStartupTests` 的启动文档辅助（与 `StartupFixture` 配合）：

```csharp
private static (WorkspaceCoordinator Coordinator, IWorkspaceRecoveryHost Host,
    TestWorkspaceShellAdapter Shell, WorkspaceSession Session,
    WorkspaceRestoreGate Gate, TestRecordingCodec Codec) NewStartupFixture()
{
    var fixture = new StartupFixture();
    return (fixture.Coordinator, fixture.Host, fixture.Shell,
        fixture.Session, fixture.Gate, fixture.Codec);
}

private static void SetupHost(IWorkspaceRecoveryHost host, bool restored)
{
    var binding = new WorkspaceSessionBinding(
        "r1", "traceviewer", WorkspaceSourceDomain.TraceViewer, "TraceViewer",
        "src:a", null, null, null, null, null, null, new JsonObject());
    var staged = new WorkspaceStagedSession(
        trace: null, replay: null, warnings: [], bindings: [binding],
        restoredResourceIds: restored ? ["r1"] : [],
        restoredBindingKeys: restored ? [binding.Key] : [],
        bindingRuntimeSourceIds: restored
            ? new Dictionary<string, string> { [binding.Key] = "runtime-a" }
            : new Dictionary<string, string>(),
        unresolvedBindingKeys: restored ? [] : [binding.Key]);
    host.StageAsync(Arg.Any<WorkspaceRecoveryInspection>(),
            Arg.Any<WorkspaceRestorePlan>(), Arg.Any<WorkspaceDecisionSet>(),
            Arg.Any<CancellationToken>())
        .Returns(staged);
}

private static string WriteStartupDocument(WorkspaceDocument document)
{
    var dir = Directory.CreateTempSubdirectory();
    var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
    var saved = new WorkspaceStore(new WorkspaceFileStore()).Save(document, path);
    saved.Ok.Should().BeTrue(saved.Message);
    return path;
}

private static WorkspaceDocument StartupDocWithOneRawBinding()
    => WorkspaceStartupDocuments.OneRawBinding();

private static WorkspaceDocument StartupDocWithCorruptResource()
    => WorkspaceStartupDocuments.CorruptResource();
```

其余协调器测试辅助（放在对应测试文件内，跨文件用 `internal static`）：

```csharp
// WorkspaceCoordinatorTests（Task 4/15）
private static (WorkspaceCoordinator Coordinator, IWorkspaceRecoveryHost Host,
    TestRecordingCodec Codec) NewCoordinatorWithRecovery()
{
    var dir = Directory.CreateTempSubdirectory();
    var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
    var store = new WorkspaceStore(new WorkspaceFileStore());
    var shell = new TestWorkspaceShellAdapter();
    var codec = new TestRecordingCodec();
    var codecs = new WorkspaceViewStateCodecRegistry();
    codecs.Register("traceviewer", codec);
    var host = Substitute.For<IWorkspaceRecoveryHost>();
    host.InspectAsync(Arg.Any<WorkspaceResourceParseResult>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>())
        .Returns(new WorkspaceRecoveryInspection(
            new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>(),
            new Dictionary<string, TraceSessionBundleDto>(),
            new Dictionary<string, string>()));
    var coordinator = new WorkspaceCoordinator(
        store, new ImmediateLoader(store), new WorkspaceViewRegistry(), codecs,
        new WorkspaceSession(), shell, new AlwaysSavePrompt(), new RecordingRecent(),
        NullLogger<WorkspaceCoordinator>.Instance, host,
        Substitute.For<IWorkspaceResourceChoicePrompt>(), new Sha256WorkspaceContentHasher());
    return (coordinator, host, codec);
}

private static WorkspaceStagedSession StagedWithBinding(
    WorkspaceSourceDomain domain, string persisted, string runtime, string view)
{
    var binding = new WorkspaceSessionBinding(
        "r1", view, domain, domain.ToString(), persisted,
        null, null, null, null, null, null, new JsonObject());
    return new WorkspaceStagedSession(
        trace: null, replay: null, warnings: [], bindings: [binding],
        restoredResourceIds: ["r1"], restoredBindingKeys: [binding.Key],
        bindingRuntimeSourceIds: new Dictionary<string, string> { [binding.Key] = runtime },
        unresolvedBindingKeys: []);
}

private static (WorkspaceCoordinator Coordinator, TestWorkspaceShellAdapter Shell,
    TestRecordingCodec Codec) NewCoordinatorWithRecordingCodec()
{
    var dir = Directory.CreateTempSubdirectory();
    var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
    var store = new WorkspaceStore(new WorkspaceFileStore());
    var shell = new TestWorkspaceShellAdapter();
    var codec = new TestRecordingCodec();
    var codecs = new WorkspaceViewStateCodecRegistry();
    codecs.Register("traceviewer", codec);
    var coordinator = new WorkspaceCoordinator(
        store, new ImmediateLoader(store), new WorkspaceViewRegistry(), codecs,
        new WorkspaceSession(), shell, new AlwaysSavePrompt(), new RecordingRecent(),
        NullLogger<WorkspaceCoordinator>.Instance);
    return (coordinator, shell, codec);
}

private static WorkspaceDocument DocumentWithHiddenViewer(string stateJson) => new(
    1, "ws", null,
    [new WorkspaceViewEntry("traceviewer", "traceviewer", WorkspaceLifecycle.Hidden,
        JsonNode.Parse(stateJson)!, null)],
    new WorkspaceDockTree(null, null, [], null), null,
    new JsonArray(), new JsonArray(), null, null, new JsonArray(), new JsonObject(), null, null);

private static WorkspaceDocument DocumentWithVisibleViewer(string stateJson)
    => DocumentWithHiddenViewer(stateJson) with
    {
        Views =
        [
            new WorkspaceViewEntry("traceviewer", "traceviewer", WorkspaceLifecycle.Visible,
                JsonNode.Parse(stateJson)!, null),
        ],
    };
```

> `NewCoordinatorWithRecovery` 返回的 host 由测试用 NSubstitute 配置 `StageAsync`；需要 shell 的测试改用 `NewCoordinatorWithRecordingCodec`（返回 shell）。

```csharp
// TraceViewerWorkspaceCodecTests（Task 16）
private static WorkspaceCoordinator CoordinatorWithCodec(
    TraceViewerViewModel vm, out WorkspaceStore store, out string path)
{
    var dir = Directory.CreateTempSubdirectory();
    path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
    store = new WorkspaceStore(new WorkspaceFileStore());
    var codecs = new WorkspaceViewStateCodecRegistry();
    codecs.Register("traceviewer", new TraceViewerWorkspaceCodec(() => vm));
    var shell = new TestWorkspaceShellAdapter();
    shell.Views.Add(new WorkspaceLiveView("traceviewer", "traceviewer",
        ViewInstanceState.Visible));
    return new WorkspaceCoordinator(
        store, new ImmediateLoader(store), new WorkspaceViewRegistry(), codecs,
        new WorkspaceSession(), shell, new AlwaysSavePrompt(), new RecordingRecent(),
        NullLogger<WorkspaceCoordinator>.Instance);
}

private static WorkspaceCoordinator CoordinatorWithShell(
    TestWorkspaceShellAdapter shell, WorkspaceViewStateCodecRegistry codecs,
    out WorkspaceStore store, out string path)
{
    var dir = Directory.CreateTempSubdirectory();
    path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
    store = new WorkspaceStore(new WorkspaceFileStore());
    var host = Substitute.For<IWorkspaceRecoveryHost>();
    host.InspectAsync(Arg.Any<WorkspaceResourceParseResult>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>())
        .Returns(new WorkspaceRecoveryInspection(
            new Dictionary<string, IReadOnlyList<WorkspaceLocatorCandidate>>(),
            new Dictionary<string, TraceSessionBundleDto>(),
            new Dictionary<string, string>()));
    var binding = new WorkspaceSessionBinding(
        "r1", "traceviewer", WorkspaceSourceDomain.TraceViewer, "TraceViewer",
        "src:a", null, null, null, null, null, null, new JsonObject());
    host.StageAsync(Arg.Any<WorkspaceRecoveryInspection>(),
            Arg.Any<WorkspaceRestorePlan>(), Arg.Any<WorkspaceDecisionSet>(),
            Arg.Any<CancellationToken>())
        .Returns(new WorkspaceStagedSession(
            trace: null, replay: null, warnings: [], bindings: [binding],
            restoredResourceIds: ["r1"], restoredBindingKeys: [binding.Key],
            bindingRuntimeSourceIds: new Dictionary<string, string>
                { [binding.Key] = "runtime-a" },
            unresolvedBindingKeys: []));
    return new WorkspaceCoordinator(
        store, new ImmediateLoader(store), new WorkspaceViewRegistry(), codecs,
        new WorkspaceSession(), shell, new AlwaysSavePrompt(), new RecordingRecent(),
        NullLogger<WorkspaceCoordinator>.Instance, host,
        Substitute.For<IWorkspaceResourceChoicePrompt>(), new Sha256WorkspaceContentHasher());
}

private static WorkspaceDocument DocumentWithViewportState(string persisted) => new(
    1, "ws", null,
    [new WorkspaceViewEntry("traceviewer", "traceviewer", WorkspaceLifecycle.Visible,
        JsonNode.Parse($$"""
            {"plottedSeries":[{"persistedSourceId":"{{persisted}}","messageName":"EngineData","canIdHex":"0x100","signalName":"RPM"}],
             "viewports":[{"persistedSourceId":"{{persisted}}","messageName":"EngineData","canIdHex":"0x100","signalName":"RPM","xMin":1.5,"xMax":7.5,"isFocused":false,"isCollapsed":false}]}
            """)!, null)],
    new WorkspaceDockTree(null, null, [], null), null,
    [JsonNode.Parse("""{"id":"r1","kind":"asc","path":"a.asc","pathKind":"relative"}""")!.AsObject()],
    [JsonNode.Parse(
        $$"""{"resourceId":"r1","viewInstance":"traceviewer","sourceDomain":"TraceViewer","persistedSourceId":"{{persisted}}"}""")!.AsObject()],
    null, null, new JsonArray(), new JsonObject(), null, null);
```

`CoordinatorWithShell` 与 `CoordinatorWithCodec` 同形，只多接收 `TestWorkspaceShellAdapter` 与 codec registry；`DocumentWithHiddenViewer` 的 state 只放 `{"saved":1}` 这类任意 JSON，由 recording codec 原样回放。

> 附录中的 helper 只允许在测试项目使用；生产代码不得引用 `TestRecordingCodec` / `FixedClosePrompt`。



