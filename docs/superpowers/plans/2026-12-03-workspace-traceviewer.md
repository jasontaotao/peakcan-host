# 第 8 批 TraceViewer 接入工作台实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 把 `TraceViewerView` 从顶级 `Window` 收敛为工作区 `UserControl` 视图，删除 `WindowKey.TraceViewer` 窗口宿主路径，补齐关闭失败、保存竞态、启动恢复与回调清理语义。

**Architecture:** 目录注册 `traceviewer`（main / Offline|ReadOnly / Single / Floating / 48）；`TraceViewerViewModel` 保持 transient，由壳的 `TraceViewerFlow` 持有当前实例并在 Remove 时 Dispose。宿主关闭改为 `WorkspaceDockCloseResult` 两态契约；控制器按实例缓存失败结果，壳据此决定是否可释放 VM/替换占位。启动恢复改为单一候选循环 + 排除集。

**Tech Stack:** .NET 10 / WPF / CommunityToolkit.Mvvm / Dirkster.AvalonDock 5.1.0 / xUnit / FluentAssertions / NSubstitute

**Spec:** `docs/superpowers/specs/2026-12-03-workspace-traceviewer-design.md`

## Global Constraints

- 只做 8a：TraceViewer 视图迁移；3a-2 离线写守卫、§8 工作区文件、§9.2 布局预设、§5.3 浮动几何持久化均不做。
- 不修改 TraceViewer 的多源/锚点/J1939/NM/AI 算法；只换承载壳并补生命周期/错误路径。
- 所有测试只跑定向过滤，不跑全量；真实 WPF 用例必须走 offscreen（`ShowShell` 把窗口移到 -32000）且不得弹到用户桌面。
- 未得到用户明确指示前不执行 `git commit` / `git push`。每个 Task 末尾的提交步骤是计划动作，执行前必须确认用户授权。
- 生产代码注释：业务语义用中文，API/协议字段用英文。
- 测试失败必须贴原始输出，不得静默跳过或用 `catch { }` 掩盖。
- `TraceViewerViewModel` 是 sealed，不得用 `Substitute.For<TraceViewerViewModel>()` 执行工厂；需要真实执行时注入真实实例。
- 测试命令统一使用：
  `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~<ClassName>"`
- 计划中的代码片段是设计意图，不是逐字可编译保证。执行时先核对实际签名（AvalonDock API、`Signal` 构造、`DockModel.ReplaceRoot`、`TraceSessionBundleDto` 默认构造等）；签名不符时按实际 API 修正片段再写测试，**不得为迁就片段而改生产语义**。

## Review Focus

- 宿主关闭中途失败（Detach / pane cleanup）时真实 View/VM 仍存活：不得 Dispose、不得 `CompleteRemoval`、不得用失败占位替换内容。
- 保存会话的对话框或异步快照期间视图被移除：不得写文件、不得写 `RecentSessions`、不得再从 `WindowHost` 缓存取 VM。
- 存档把 `traceviewer` 存成活动 anchor 或失败 anchor：启动必须真正物化它或回退到下一个可物化主视图，主区域不能空白。
- Remove/Dispose 后已排队的图表 refresh、fit、NM dispatcher 回调：不得再触碰已移除视图或重启 NM 分析。
- `TraceViewerView` 在 `UserControl` 宿主中解析 `AncestorType=Window`：绑定会静默失效，必须改成本视图类型。

---

### Task 1: 壳的 TraceViewer 状态与保存会话

**Files:**
- Create: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/TraceViewerFlow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewerViewModel.cs`（Disposed 事件）
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/SessionFlow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/SessionFlow.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewModelMessageBoxPromptTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/TraceViewerViewModelTests.cs`

**Interfaces:**
- Consumes: `AppShellViewModel._traceViewerFactory`（已有）、`ITraceSessionService`、`IFileDialogService`、`IMessageBoxPrompt`。
- Produces:
  - `public TraceViewerViewModel? AppShellViewModel.TraceViewer { get; }`
  - `public bool AppShellViewModel.TraceViewerUsable { get; }`
  - `internal TraceViewerViewModel AppShellViewModel.CreateTraceViewerViewModel()`
  - `internal void AppShellViewModel.DisposeCurrentTraceViewer()`
  - `internal void AppShellViewModel.UpdateTraceViewerState(ViewInstanceState state)`
  - `public event EventHandler? TraceViewerViewModel.Disposed`
  - `public Task<bool> TraceViewerViewModel.SaveSessionAsync(string? path)`
  - `internal Func<CancellationToken, Task<TraceSessionBundleDto>>? TraceViewerViewModel.SnapshotForTest { get; set; }`
  - `internal Action<TraceSessionBundleDto, string>? TraceViewerViewModel.SaveForTest { get; set; }`

- [ ] **Step 1: 写失败测试（壳状态 + 保存拒绝 + 异步 Dispose）**

在 `AppShellViewModelMessageBoxPromptTests` 中替换旧的 `SaveSessionAsync_WithNoTraceViewerWindow_ShowsGuidance_AndDoesNotSave` 为：

```csharp
[Fact]
public async Task SaveSessionAsync_WithoutTraceViewer_PromptsToOpenTheView()
{
    var session = Substitute.For<ITraceSessionService>();
    var prompt = Substitute.For<IMessageBoxPrompt>();
    prompt.ShowInformationAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>())
        .Returns(MessageBoxResult.OK);
    var savePath = Track(Path.Combine(_tempDir, "save-no-view.tmtrace"));
    var dialog = new StubFileDialogService { StubPath = savePath };
    var vm = MakeVm(prompt, dialog, session);

    await vm.SaveSessionCommand.ExecuteAsync(null);

    dialog.SaveDialogCalls.Should().Be(0,
        "未物化时必须先拒绝，不能让用户白选一次保存路径");
    await prompt.Received(1).ShowInformationAsync(
        "Save Session",
        Arg.Is<string>(m => m.Contains("追踪查看器视图")),
        Arg.Any<Window?>());
    File.Exists(savePath).Should().BeFalse();
}
```

`MakeVm` 增加可选真实工厂参数（默认仍替身，既有用例零改动）：

```csharp
private static AppShellViewModel MakeVm(
    IMessageBoxPrompt prompt,
    IFileDialogService fileDialogs,
    ITraceSessionService session,
    Func<TraceViewerViewModel>? traceViewerFactory = null)
    // ...ctor 参数原样...
    traceViewerFactory ?? (() => Substitute.For<TraceViewerViewModel>()),
```

`StubFileDialogService` 增加计数与对话框回调：

```csharp
public int SaveDialogCalls { get; private set; }
public Action? OnShowSave { get; set; }
public string? ShowSaveDialog(string filter, string? defaultExt, string? initialDirectory)
{
    SaveDialogCalls++;
    OnShowSave?.Invoke();
    return StubPath;
}
```

同一测试类新增「对话框返回前视图被移除」用例：

```csharp
[Fact]
public async Task SaveSessionAsync_Removed_During_Dialog_DoesNotWrite()
{
    var session = Substitute.For<ITraceSessionService>();
    session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
    session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
    var registry = Substitute.For<ITraceSessionRegistry>();
    registry.Sources.Returns(Array.Empty<TraceSource>());
    var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
    var prompt = Substitute.For<IMessageBoxPrompt>();
    prompt.ShowInformationAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>())
        .Returns(MessageBoxResult.OK);
    var savePath = Track(Path.Combine(_tempDir, "removed-during-dialog.tmtrace"));
    var dialog = new StubFileDialogService { StubPath = savePath };
    var vm = MakeVm(prompt, dialog, session, () => new TraceViewerViewModel(
        session, registry, dbc, NullLogger<TraceViewerViewModel>.Instance,
        new TraceSessionLibrary(savePath + ".lib", NullLogger<TraceSessionLibrary>.Instance)));

    vm.CreateTraceViewerViewModel();
    vm.UpdateTraceViewerState(ViewInstanceState.Visible);
    dialog.OnShowSave = vm.DisposeCurrentTraceViewer;

    await vm.SaveSessionCommand.ExecuteAsync(null);

    dialog.SaveDialogCalls.Should().Be(1, "用户已经选过一次路径");
    await prompt.Received(1).ShowInformationAsync(
        "Save Session",
        Arg.Is<string>(m => m.Contains("追踪查看器视图")),
        Arg.Any<Window?>());
    File.Exists(savePath).Should().BeFalse("对话框期间视图被移除，不得写文件");
}
```

在 `TraceViewerViewModelTests` 中新增：

```csharp
[Fact]
public async Task SaveSessionAsync_Aborts_When_Disposed_During_Snapshot()
{
    var vm = NewVm();
    var gate = new TaskCompletionSource<TraceSessionBundleDto>(
        TaskCreationOptions.RunContinuationsAsynchronously);
    var saveCalls = 0;
    vm.SnapshotForTest = _ => gate.Task;
    vm.SaveForTest = (_, _) => saveCalls++;

    var save = vm.SaveSessionAsync(Path.Combine(Path.GetTempPath(), $"never-{Guid.NewGuid():N}.tmtrace"));
    vm.Dispose();
    gate.SetResult(new TraceSessionBundleDto());
    (await save).Should().BeFalse("快照返回后已 Dispose，不得进入写盘");

    saveCalls.Should().Be(0);
}
```

- [ ] **Step 2: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SaveSessionAsync_WithoutTraceViewer_PromptsToOpenTheView|FullyQualifiedName~SaveSessionAsync_Aborts_When_Disposed_During_Snapshot"`
Expected: 编译失败（`SaveDialogCalls`、`SnapshotForTest`、`SaveForTest` 不存在）。

- [ ] **Step 3: 实现壳状态**

新建 `TraceViewerFlow.cs`：

```csharp
using PeakCan.Host.App.Workspace.Docking;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class AppShellViewModel
{
    private TraceViewerViewModel? _traceViewerViewModel;

    /// <summary>当前 traceviewer 的 ViewModel；未物化或已移除时为 null。</summary>
    public TraceViewerViewModel? TraceViewer => _traceViewerViewModel;

    /// <summary>控制器状态为 Visible/Hidden 时为 true；保存会话据此拒绝失败/已移除实例。</summary>
    public bool TraceViewerUsable { get; private set; }

    /// <summary>
    /// 由目录工厂调用：确保单实例并返回新建的 VM。
    /// 已有当前实例时直接抛错——重复创建说明控制器/事件接线有 bug。
    /// </summary>
    internal TraceViewerViewModel CreateTraceViewerViewModel()
    {
        if (_traceViewerViewModel is not null)
            throw new InvalidOperationException("追踪查看器已有当前实例；单实例策略下不得重复创建");

        var vm = _traceViewerFactory();
        _traceViewerViewModel = vm;
        OnPropertyChanged(nameof(TraceViewer));
        return vm;
    }

    /// <summary>释放当前 VM（Remove / 应用退出 / 失败且内容已脱离时调用）。幂等。</summary>
    internal void DisposeCurrentTraceViewer()
    {
        var vm = _traceViewerViewModel;
        if (vm is null) return;

        _traceViewerViewModel = null;
        TraceViewerUsable = false;
        OnPropertyChanged(nameof(TraceViewer));
        OnPropertyChanged(nameof(TraceViewerUsable));
        vm.Dispose();
    }

    /// <summary>控制器状态回写；只有 Visible/Hidden 可保存会话。</summary>
    internal void UpdateTraceViewerState(ViewInstanceState state)
    {
        var usable = state is ViewInstanceState.Visible or ViewInstanceState.Hidden;
        if (usable == TraceViewerUsable) return;

        TraceViewerUsable = usable;
        OnPropertyChanged(nameof(TraceViewerUsable));
    }
}
```

- [ ] **Step 4: 实现 VM Disposed 事件与保存守卫**

在 `TraceViewerViewModel.cs` 增加：

```csharp
/// <summary>Dispose 完成（填充/NM/订阅清理之后）触发；视图据此退订集合事件。</summary>
public event EventHandler? Disposed;

internal bool IsDisposedForTest => _disposed;
```

在 `Dispose()` 末尾、`GC.SuppressFinalize(this)` 之前：

```csharp
// 事件必须在填充回调清理之后发：视图收到后只退订集合，不能再触碰已取消的填充链。
Disposed?.Invoke(this, EventArgs.Empty);
```

`TraceViewerViewModel/SessionFlow.cs` 改为：

```csharp
/// <summary>注入式快照 seam；null 时走真实 BuildSnapshotAsync。</summary>
internal Func<CancellationToken, Task<TraceSessionBundleDto>>? SnapshotForTest { get; set; }

/// <summary>注入式写盘 seam；null 时走真实 _sessionLibrary.Save。</summary>
internal Action<TraceSessionBundleDto, string>? SaveForTest { get; set; }

[RelayCommand]
public async Task<bool> SaveSessionAsync(string? path)
{
    if (string.IsNullOrEmpty(path) || _disposed) return false;

    var snapshot = await (SnapshotForTest is { } snapshotForTest
            ? snapshotForTest(CancellationToken.None)
            : BuildSnapshotAsync())
        .ConfigureAwait(true);
    if (_disposed) return false;

    var save = SaveForTest ?? _sessionLibrary.Save;
    await Task.Run(() =>
    {
        if (_disposed) return;
        save(snapshot, path);
    }).ConfigureAwait(true);

    return !_disposed;
}
```

- [ ] **Step 5: 改写壳的 SaveSessionAsync**

`AppShellViewModel/SessionFlow.cs` 的 `SaveSessionAsync` 全文替换为：

```csharp
private async Task SaveSessionAsync()
{
    var vm = TraceViewer;
    if (vm is null || !TraceViewerUsable)
    {
        await PromptTraceViewerNotOpen().ConfigureAwait(true);
        return;
    }

    var path = _fileDialogs.ShowSaveDialog(
        "Trace Viewer session|*.tmtrace|All files|*.*",
        ".tmtrace",
        null);
    if (string.IsNullOrEmpty(path)) return;

    // 对话框是同步阻塞的模态调用，但期间视图仍可能被关闭（例如用户用快捷键/其他窗口）。
    vm = TraceViewer;
    if (vm is null || !TraceViewerUsable)
    {
        await PromptTraceViewerNotOpen().ConfigureAwait(true);
        return;
    }

    if (!await vm.SaveSessionAsync(path).ConfigureAwait(true)) return;
    _recentSessions.Add(path, "trace");
}

private Task PromptTraceViewerNotOpen()
    => _messageBoxPrompt.ShowInformationAsync(
        "Save Session",
        "请先打开追踪查看器视图，再保存会话。",
        Application.Current?.MainWindow);
```

- [ ] **Step 6: 运行测试，确认通过**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellViewModelMessageBoxPromptTests|FullyQualifiedName~TraceViewerViewModelTests|FullyQualifiedName~TraceViewerSessionSaveThreadingTests"`
Expected: PASS。

- [ ] **Step 7: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/ViewModels/AppShellViewModel/TraceViewerFlow.cs \
        src/PeakCan.Host.App/ViewModels/TraceViewerViewModel.cs \
        src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/SessionFlow.cs \
        src/PeakCan.Host.App/ViewModels/AppShellViewModel/SessionFlow.cs \
        tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewModelMessageBoxPromptTests.cs \
        tests/PeakCan.Host.App.Tests/ViewModels/TraceViewerViewModelTests.cs
git commit -m "feat(traceviewer): hold current vm in shell and guard session save"
```

---

### Task 2: 目录注册、数据来源与关闭策略

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewCatalog.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Context/ViewDataSource.cs`
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`（`ResolveClosePolicyCore`）
- Test: `tests/PeakCan.Host.App.Tests/Workspace/ViewRegistryTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceDockLayoutBuilderTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/ViewDataSourceTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/ViewClosePolicyTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs`（顶部来源；helper 在 Task 7 定义前可先内联真实 VM 构造）

**Interfaces:**
- Consumes: Task 1 的 `AppShellViewModel.CreateTraceViewerViewModel()` / `DisposeCurrentTraceViewer()`。
- Produces: 目录项 `traceviewer`（main、`Offline|ReadOnly`、Single、Floating、48）；`ResolveDataSource("traceviewer") == ViewDataSource.OfflineReadOnly`；`ResolveClosePolicyCore("traceviewer")` 为 `Remove()`。

- [ ] **Step 1: 写失败测试**

`WorkspaceDockLayoutBuilderTests`：

```csharp
private static readonly string[] ExpectedRegisteredIds =
    [.. ExpectedDockedIds, "multiframe", "script", "hil", "ecu.editor", "traceviewer"];
```

`Build_Does_Not_Preopen_Floating_Views` 追加：

```csharp
WorkspaceDockLayoutBuilder.FlattenIds(model.Root)
    .Should().NotContain("traceviewer",
        "traceviewer 默认浮动，不得进入启动骨架；错注册成 Docked 时本用例会红");
```

`ViewRegistryTests` 新增（工厂会真实执行，必须注入真实 VM；默认 `Substitute.For<TraceViewerViewModel>()` 会因 sealed 抛 `TypeLoadException`）：

```csharp
private static Func<TraceViewerViewModel> RealTraceViewerFactory()
{
    var session = Substitute.For<ITraceSessionService>();
    session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
    session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
    var registry = Substitute.For<ITraceSessionRegistry>();
    registry.Sources.Returns(Array.Empty<TraceSource>());
    var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
    return () => new TraceViewerViewModel(
        session, registry, dbc, NullLogger<TraceViewerViewModel>.Instance,
        new TraceSessionLibrary(
            Path.Combine(Path.GetTempPath(), $"reg-tv-{Guid.NewGuid():N}.tmtrace"),
            NullLogger<TraceSessionLibrary>.Instance));
}

[Fact]
public void Catalog_Registers_TraceViewer_As_A_Floating_Offline_Single_View()
{
    var shell = AppShellViewModelTests.NewVm(traceViewerFactory: RealTraceViewerFactory());
    var catalog = WorkspaceViewCatalog.Build(shell);

    catalog.TryGet("traceviewer", out var d).Should().BeTrue(
        "窗口入口迁入工作区后目录必须有 traceviewer");
    d!.Category.Should().Be(WorkspaceDockLayoutBuilder.MainCategory);
    d.Capabilities.Should().Be(
        ViewCapability.Offline | ViewCapability.ReadOnly,
        "离线 ASC/BLF 分析、零总线写；能力位是 8b 写守卫的唯一依据");
    d.InstancePolicy.Should().Be(ViewInstancePolicy.Single);
    d.DefaultPlacement.Should().Be(DefaultPlacement.Floating,
        "首次菜单打开浮动，不进入启动骨架");
    d.MenuOrder.Should().Be(48);

    var instance = RunStaWithViewResources(() => d.Factory("traceviewer"));
    instance.View.Should().BeOfType<TraceViewerView>();
    instance.ViewModel.Should().BeSameAs(shell.TraceViewer,
        "工厂必须复用壳创建的当前 VM，不得 new 第二个");
}
```

`ViewDataSourceTests.NewController` 增加 traceviewer 注册：

```csharp
registry.Register(new ViewDescriptor(
    "traceviewer", "追踪查看器", "main",
    ViewCapability.Offline | ViewCapability.ReadOnly,
    ViewInstancePolicy.Single, DefaultPlacement.Floating,
    _ => new ViewInstance(new object(), new object())));
```

新增并改写：

```csharp
[Fact]
public void TraceViewer_Reports_OfflineReadOnly()
{
    var c = NewController();
    c.ResolveDataSource("traceviewer").Should().Be(ViewDataSource.OfflineReadOnly);
}

[Fact]
public void Only_TraceViewer_Returns_OfflineReadOnly()
{
    var c = NewController();
    c.ResolveDataSource("replay").Should().Be(ViewDataSource.Replay);
    c.ResolveDataSource("trace").Should().Be(ViewDataSource.Realtime);
    c.ResolveDataSource("traceviewer").Should().Be(ViewDataSource.OfflineReadOnly);
}
```

`ViewClosePolicyTests` 新增：

```csharp
[Fact]
public void TraceViewer_Closes_By_Removing_Without_Confirm_Or_DomainStop()
{
    var policy = AppShell.ResolveClosePolicyForTest("traceviewer", isLastLiveUds: false);

    policy.Destination.Should().Be(CloseDestination.Remove);
    policy.Modifiers.Should().Be(CloseModifier.None,
        "没有领域任务要停，也没有未保存文档要确认；Remove 释放大图表与 VM");
}
```

先在 `AppShellDockShellTests` 加入真实 VM helper（后续 Task 7/8/10 都复用它；默认 `Substitute.For<TraceViewerViewModel>()` 是 sealed，工厂一执行就抛）：

```csharp
internal static AppShell NewShellWithRealTraceViewer(
    LayoutStateStore store, IFileDialogService? shellDialogs = null,
    Func<TraceViewerViewModel>? traceViewerFactory = null)
{
    var session = Substitute.For<ITraceSessionService>();
    session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
    session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
    var registry = Substitute.For<ITraceSessionRegistry>();
    registry.Sources.Returns(Array.Empty<TraceSource>());
    var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
    var vm = AppShellViewModelTests.NewVm(
        shellDialogs: shellDialogs,
        traceViewerFactory: traceViewerFactory ?? (() =>
            new TraceViewerViewModel(
                session, registry, dbc, NullLogger<TraceViewerViewModel>.Instance,
                new TraceSessionLibrary(
                    Path.Combine(Path.GetTempPath(), $"tv-{Guid.NewGuid():N}.tmtrace"),
                    NullLogger<TraceSessionLibrary>.Instance))));
    return NewShell(store, vm);
}
```

`AppShellDockShellTests` 新增顶部来源用例（真实壳）：

```csharp
[Fact]
public void TraceViewer_Reports_OfflineReadOnly_At_The_Top()
{
    RunSta(() =>
    {
        var shell = NewShellWithRealTraceViewer(NewStore());
        try
        {
            ShowShell(shell);
            var vm = (AppShellViewModel)shell.DataContext;
            vm.ShowTraceViewerCommand.Execute(null);
            Pump();

            vm.ActiveDataSource.Should().Be(ViewDataSource.OfflineReadOnly);
            vm.MeasurementStatusText.Should().Contain("离线只读");
        }
        finally { shell.Close(); }
    });
}
```

- [ ] **Step 2: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceDockLayoutBuilderTests|FullyQualifiedName~ViewRegistryTests|FullyQualifiedName~ViewDataSourceTests|FullyQualifiedName~ViewClosePolicyTests"`
Expected: FAIL（目录无 traceviewer；ResolveDataSource 返回 Realtime；策略落到默认 Hide）。

- [ ] **Step 3: 注册目录项**

在 `WorkspaceViewCatalog.cs` 的 `ecu.editor` 注册之后加入：

```csharp
// 第 8 批：TraceViewer 从独立 Window 迁入工作区。默认浮动：
// 保留「独立分析窗口」的使用习惯，不改变启动骨架；用户可拖回停靠区。
registry.Register(new ViewDescriptor(
    "traceviewer", "追踪查看器", WorkspaceDockLayoutBuilder.MainCategory,
    ViewCapability.Offline | ViewCapability.ReadOnly,
    ViewInstancePolicy.Single, DefaultPlacement.Floating,
    _ =>
    {
        var vm = shell.CreateTraceViewerViewModel();
        try
        {
            return new ViewInstance(new TraceViewerView(vm), vm);
        }
        catch
        {
            // 视图构造失败时 VM 尚未被任何宿主持有，必须在这里释放，
            // 否则 transient VM 泄漏且下一次打开会撞「已有当前实例」。
            shell.DisposeCurrentTraceViewer();
            throw;
        }
    },
    MenuOrder: 48));
```

- [ ] **Step 4: 数据来源映射**

`WorkspaceViewController.ResolveDataSource` 改为：

```csharp
return typeId switch
{
    "replay" => ViewDataSource.Replay,
    // 离线 ASC/BLF 分析，零总线写；顶部必须显示「离线只读」，
    // 不能沿用「除 replay 外一律实时」的规则。
    "traceviewer" => ViewDataSource.OfflineReadOnly,
    _ => ViewDataSource.Realtime,
};
```

同时更新 `ViewDataSource.OfflineReadOnly` 的文档：

```csharp
/// <summary>只读查看离线文件，不写总线。traceviewer 是唯一返回者。</summary>
```

- [ ] **Step 5: 关闭策略**

`AppShell.ResolveClosePolicyCore` 的 switch 增加：

```csharp
// 8：离线分析视图没有跨关闭任务；关闭即释放 VM 与图表内存。
"traceviewer" => ViewClosePolicy.Remove(),
```

- [ ] **Step 6: 运行测试，确认通过**

Run 同 Step 2。Expected: PASS。

- [ ] **Step 7: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewCatalog.cs \
        src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs \
        src/PeakCan.Host.App/Workspace/Context/ViewDataSource.cs \
        src/PeakCan.Host.App/AppShell.xaml.cs \
        tests/PeakCan.Host.App.Tests/Workspace
git commit -m "feat(traceviewer): register workspace view with offline data source"
```

---

### Task 3: TraceViewerView 从 Window 改为 UserControl

**Files:**
- Modify: `src/PeakCan.Host.App/Views/TraceViewerView.xaml`
- Modify: `src/PeakCan.Host.App/Views/TraceViewerView.xaml.cs`
- Test: `tests/PeakCan.Host.App.Tests/Views/TraceViewerViewXamlTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Views/TraceViewerViewCompletionGuardTests.cs`（不改逻辑，登记回归）

**Interfaces:**
- Consumes: Task 1 的 `TraceViewerViewModel.Disposed`。
- Produces:
  - `TraceViewerView : UserControl`
  - `internal int TraceViewerView.SeriesChangedInvocationCountForTest { get; }`
  - `internal int TraceViewerView.CompletedHandlerCountForTest { get; }`
  - `internal Action? CompletionHandlerForTest(string key)`（供排队回调用例触发）
  - XAML 4 处绑定改 `AncestorType={x:Type local:TraceViewerView}`

- [ ] **Step 1: 写失败测试**

`TraceViewerViewXamlTests` 新增：

```csharp
[Fact]
public void TraceViewer_Is_A_UserControl_Without_Window_Only_Bindings()
{
    var repoRoot = FindRepoRoot()!;
    var path = Path.Combine(repoRoot, "src/PeakCan.Host.App/Views/TraceViewerView.xaml");
    var xaml = File.ReadAllText(path);

    var doc = System.Xml.Linq.XDocument.Load(path);
    doc.Root!.Name.LocalName.Should().Be("UserControl",
        "工作区宿主挂 UserControl；保留 Window 根元素会让停靠内容变成独立顶层窗口");
    doc.Root.Attribute("Title").Should().BeNull("窗口标题由目录 Title 提供");
    doc.Root.Attribute("Width").Should().BeNull("固定宽度会在停靠时撑破窗格");
    doc.Root.Attribute("Height").Should().BeNull("固定高度会在停靠时撑破窗格");

    xaml.Should().NotContain("AncestorType=Window",
        "UserControl 宿主里 AncestorType=Window 会静默失绑，4 处必须改为本视图类型");
    xaml.Should().Contain("AncestorType={x:Type local:TraceViewerView}");
    xaml.Should().Contain("xmlns:local=\"clr-namespace:PeakCan.Host.App.Views\"");
}
```

`TraceViewerViewXamlTests` 增加真实行为用例（依赖 Task 4 的壳接线，先只加结构断言即可；行为断言在 Task 10 补真实壳用例）。

- [ ] **Step 2: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceViewerViewXamlTests"`
Expected: FAIL（根元素仍是 Window，含 4 处 `AncestorType=Window`）。

- [ ] **Step 3: 修改 XAML**

根元素与 4 处绑定：

```xml
<UserControl x:Class="PeakCan.Host.App.Views.TraceViewerView"
        xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        xmlns:local="clr-namespace:PeakCan.Host.App.Views"
        ...>
```

- 第 160/168 行（SetMaster、比较源）：
  ```xml
  RelativeSource={RelativeSource AncestorType={x:Type local:TraceViewerView}}
  ```
- 第 183 行（RemoveTrace）与第 351 行（RemoveFromWatch）同样替换。

删除根元素上的 `Title="追踪查看器"`、`Width="1200" Height="800"`；保留内容主体 `DockPanel` 原样。

- [ ] **Step 4: 修改 code-behind**

类声明与生命周期替换：

```csharp
public partial class TraceViewerView : UserControl
{
    private readonly ChartCompletionRegistry _completedHandlers = new();
    private TraceViewerViewModel? _vm;
    private bool _disposed;

    /// <summary>测试接缝：CollectionChanged 处理器累计调用次数（不是订阅者数量）。</summary>
    internal int SeriesChangedInvocationCountForTest { get; private set; }

    /// <summary>测试接缝：当前完成回调登记数，Remove 后应归零。</summary>
    internal int CompletedHandlerCountForTest => _completedHandlers.Count;

    public TraceViewerView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;
    }

    public TraceViewerView(TraceViewerViewModel vm) : this()
    {
        DataContext = vm;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (ReferenceEquals(_vm, e.NewValue as TraceViewerViewModel)) return;
        DetachVm();
        _disposed = false;
        _vm = e.NewValue as TraceViewerViewModel;
        if (_vm is null) return;

        _vm.ChartViewModel.Series.CollectionChanged += OnChartSeriesCollectionChanged;
        _vm.Disposed += OnVmDisposed;
    }

    private void OnVmDisposed(object? sender, EventArgs e) => CleanupAfterDispose();

    private void CleanupAfterDispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnsubscribeAllCompletedHandlers();
        DetachVm();
    }

    private void DetachVm()
    {
        if (_vm is null) return;
        _vm.ChartViewModel.Series.CollectionChanged -= OnChartSeriesCollectionChanged;
        _vm.Disposed -= OnVmDisposed;
        _vm = null;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // 停靠壳移动视图会触发 Unloaded→Loaded；这里只清 hover 状态，
        // 不退订集合/完成回调——移动不是移除，VM 与图表状态必须保留。
        HideTrackerTooltip();
    }

    private void OnChartSeriesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SeriesChangedInvocationCountForTest++;
        ApplySeriesCollectionChange(_completedHandlers, e);
    }
```

`OnChartSeriesCollectionChanged` 原实现删掉，改为上面的计数版本。

`OnAddToWatchClick` 的 owner 改为：

```csharp
var dialog = new DbcTreePickerWindow(pickerVm) { Owner = Window.GetWindow(this) };
```

删除构造函数里的 `Closed += ...` 整段。`_disposed` 守卫加到填充/拟合回调：

```csharp
series.RefreshCallback = () =>
{
    if (!_disposed) plot.Refresh();
};

if (vm.TryGetActiveFillRequest(series.EffectiveKey, out var fillRequest))
{
    fillRequest.RefreshCallback = () =>
    {
        if (!_disposed) plot.Refresh();
    };
}
```

完成拟合回调的 Dispatcher 段改为统一守卫入口：

```csharp
private void DispatchGuarded(Action action)
{
    void Guarded()
    {
        if (_disposed) return;
        action();
    }

    if (UiDispatchForTest is { } dispatch)
        _ = dispatch(Guarded);
    else
        Application.Current?.Dispatcher.InvokeAsync(Guarded);
}

/// <summary>测试接缝：替换 UI 调度，让已排队的拟合回调时序可控。</summary>
internal Func<Action, Task>? UiDispatchForTest { get; set; }

/// <summary>测试接缝：按生产同一守卫路径入队一个动作。</summary>
internal void QueueGuardedActionForTest(Action action) => DispatchGuarded(action);
```

完成回调内：

```csharp
DispatchGuarded(() =>
{
    if (plot.Plot is null) return;
    ApplyCompletionFit(plot.Plot, yMin, yMax);
    plot.Refresh();
});
```

新增排队回调测试接缝（放在 `_completedHandlers` 附近）：

```csharp
/// <summary>测试接缝：触发指定曲线的完成回调，不依赖真实渐进填充完成。</summary>
internal void RaiseCompletionForTest(string signalKey, ProgressiveScatterSource source)
{
    if (_completedHandlers.TryGetHandler(signalKey, out var handler))
        handler(source);
}
```

在 `ChartCompletionRegistry` 增加：

```csharp
internal bool TryGetHandler(string signalKey, out Action<ProgressiveScatterSource> handler)
{
    if (_entries.TryGetValue(signalKey, out var entry))
    {
        handler = entry.Handler;
        return true;
    }

    handler = null!;
    return false;
}
```

（现有 `_entries` 是 `(ProgressiveScatterSource Source, Action<ProgressiveScatterSource> Handler)` 元组，直接取 `entry.Handler`。）

- [ ] **Step 5: 运行测试，确认通过**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceViewerViewXamlTests|FullyQualifiedName~TraceViewerViewCompletionGuardTests|FullyQualifiedName~TraceViewerViewSeriesChangeTests|FullyQualifiedName~TraceViewerMasterRadioSmokeTests"`
Expected: PASS（结构断言 + 纯逻辑测试）。

- [ ] **Step 6: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/Views/TraceViewerView.xaml \
        src/PeakCan.Host.App/Views/TraceViewerView.xaml.cs \
        src/PeakCan.Host.App/Views/ChartCompletionRegistry.cs \
        tests/PeakCan.Host.App.Tests/Views/TraceViewerViewXamlTests.cs
git commit -m "refactor(traceviewer): migrate view from window to user control"
```

---

### Task 4: VM Dispose 清理填充链路与 NM 排队回调

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewerViewModel.cs`（Dispose）
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/ChartFillEngine.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/NmPanelFlow.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/TraceViewerViewModelTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/TraceViewerNmDisposeGuardTests.cs`（新建；`[Collection(WpfAppTestCollection.Name)]`，测试前 `LeakedApplicationReset.CleanupLeakedApplication()` 确保 `Application.Current == null`）

**Interfaces:**
- Consumes: Task 1/3 的 `_disposed`、`ChartFillEngine`。
- Produces:
  - `internal ChartFillEngine TraceViewerViewModel.FillEngineForTest { get; }`
  - `internal void TraceViewerViewModel.StartFillForTest(string key, FillRequest request)`
  - `internal Func<Action, Task>? ChartFillEngine.DispatchForTest { get; set; }`
  - `internal Func<Task>? ChartFillEngine.BetweenBatchesForTest { get; set; }`
  - `internal Func<Action, Task>? TraceViewerViewModel.NmDispatchForTest { get; set; }`
  - `internal Action<IReadOnlyList<string>> TraceViewerViewModel.NmProfileFilesChangedForTest { get; }`
  - `internal int TraceViewerViewModel.NmAnalysisRunCountForTest { get; }`
  - `internal CancellationTokenSource? TraceViewerViewModel.NmCtsForTest { get; }`

- [ ] **Step 1: 写失败测试**

`TraceViewerViewModelTests` 新增：

```csharp
[Fact]
public async Task Dispose_Cancels_Fill_And_Drops_Queued_Callbacks()
{
    var vm = NewVm();
    var queue = new Queue<Action>();
    var refresh = 0;
    vm.FillEngineForTest.DispatchForTest = action =>
    {
        queue.Enqueue(action);
        return Task.CompletedTask;
    };
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    vm.FillEngineForTest.BetweenBatchesForTest = () => gate.Task;

    var frames = Enumerable.Range(0, 5000)
        .Select(i => new ReplayFrame(
            Timestamp: i, Id: 0x100, Dlc: 1, Data: new byte[] { 0x01 },
            Flags: FrameFlags.None))
        .ToList();
    var signal = new Signal(
        "S", 0, 8, ByteOrder.LittleEndian, ValueType.Unsigned,
        1.0, 0.0, 0, 255, "", Array.Empty<string>());
    var request = new FillRequest(
        "sig", frames, signal,
        new ProgressiveScatterSource(), 1.0)
    {
        RefreshCallback = () => refresh++,
    };
    vm.StartFillForTest("sig", request);

    // 先证明未 Dispose 时放行会执行一次 —— 否则后面的「零增长」是空转。
    await WaitUntilAsync(() => queue.Count > 0);
    queue.Dequeue().Invoke();
    refresh.Should().Be(1);

    queue.Enqueue(() => request.RefreshCallback());
    vm.Dispose();
    while (queue.Count > 0) queue.Dequeue().Invoke();
    refresh.Should().Be(1, "Dispose 后已排队的刷新回调不得再触碰视图");

    gate.SetResult();
    var settleDeadline = Environment.TickCount64 + 150;
    while (Environment.TickCount64 < settleDeadline)
        await Task.Delay(10);
    refresh.Should().Be(1);
}

private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 2000)
{
    var deadline = Environment.TickCount64 + timeoutMs;
    while (!condition() && Environment.TickCount64 < deadline)
        await Task.Delay(10);
    condition().Should().BeTrue("条件在超时内未成立");
}

[Fact]
public void Dispose_Drops_Queued_Nm_Dispatch()
{
    var vm = NewVm();
    var queue = new Queue<Action>();
    vm.NmDispatchForTest = action =>
    {
        queue.Enqueue(action);
        return Task.CompletedTask;
    };

    vm.NmProfileFilesChangedForTest(["profile.json"]);
    queue.Count.Should().Be(1);

    // 先证明未 Dispose 时放行会真的启动分析。
    var before = vm.NmAnalysisRunCountForTest;
    queue.Dequeue().Invoke();
    vm.NmAnalysisRunCountForTest.Should().Be(before + 1);

    vm.NmProfileFilesChangedForTest(["profile.json"]);
    vm.Dispose();
    while (queue.Count > 0) queue.Dequeue().Invoke();

    vm.NmAnalysisRunCountForTest.Should().Be(before + 1,
        "Dispose 后已排队的 dispatcher 分支不得重启 NM 分析");
    vm.NmCtsForTest.Should().BeNull();
}

`Dispose_Stops_Nm_Direct_Branch` 放在新建的 `TraceViewerNmDisposeGuardTests`（WPF 集合、测试前清理 Application）：

```csharp
[Collection(WpfAppTestCollection.Name)]
public sealed class TraceViewerNmDisposeGuardTests
{
    [Fact]
public void Dispose_Stops_Nm_Direct_Branch()
{
    LeakedApplicationReset.CleanupLeakedApplication();
    Application.Current.Should().BeNull("本用例必须在无 WPF Application 的线程运行");
    var vm = NewVm();
    var before = vm.NmAnalysisRunCountForTest;

    vm.NmProfileFilesChangedForTest(Array.Empty<string>());
    vm.NmAnalysisRunCountForTest.Should().Be(before + 1,
        "未 Dispose 时无 Dispatcher 分支必须重算；先证明分支真的会跑");

    vm.Dispose();
    vm.NmProfileFilesChangedForTest(Array.Empty<string>());
    vm.NmAnalysisRunCountForTest.Should().Be(before + 1,
        "Dispose 后不得重新启动 NM 分析");
    vm.NmCtsForTest.Should().BeNull();
}
}
```

`NewVm` 在 `TraceViewerViewModelTests` 中改为 `internal static`，新类直接复用（同一测试程序集）；不要复制一份装配。

- [ ] **Step 2: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Dispose_Cancels_Fill_And_Drops_Queued_Callbacks|FullyQualifiedName~Dispose_Drops_Queued_Nm_Dispatch|FullyQualifiedName~TraceViewerNmDisposeGuardTests"`
Expected: 编译失败（seam 不存在）。

- [ ] **Step 3: ChartFillEngine 增加 token 与 seam**

```csharp
private volatile bool _disposed;

/// <summary>测试接缝：替换 Dispatcher.InvokeAsync，让排队时序可控。</summary>
internal Func<Action, Task>? DispatchForTest { get; set; }

/// <summary>测试接缝：每批之间等待，让用例在填充循环中途 Remove。</summary>
internal Func<Task>? BetweenBatchesForTest { get; set; }

private Task DispatchAsync(Action action)
    => DispatchForTest is { } dispatch
        ? dispatch(action)
        : Application.Current.Dispatcher.InvokeAsync(action).Task;
```

`FillLoop` 中 Dispatcher 段替换为：

```csharp
await DispatchAsync(() =>
{
    if (ct.IsCancellationRequested || _disposed) return;
    request.Source.MaxRenderIndex = request.Source.Count;
    request.RefreshCallback();
});

if (BetweenBatchesForTest is { } between)
    await between();
```

`Dispose`：

```csharp
public void Dispose()
{
    _disposed = true;
    CancelAll();
}
```

- [ ] **Step 4: VM Dispose 清理**

在 `TraceViewerViewModel.Dispose()` 的 NM 取消之前加入：

```csharp
// 图表填充：取消后台任务，并封住已入队的回调。
// FillRequest.RefreshCallback 是可变属性，必须置空操作而不是 null——
// 取消竞态中的填充循环仍可能调用它。
_fillEngine.Dispose();
foreach (var request in _activeFillRequests.Values)
    request.RefreshCallback = () => { };
_activeFillRequests.Clear();
foreach (var series in ChartViewModel.Series)
    series.RefreshCallback = null;
_activePlots.Clear();
ChartViewModel.PlotResolver = null;
```

在 `TraceViewerViewModel.cs` 的 `MoreFill` 区域增加 seam：

```csharp
internal ChartFillEngine FillEngineForTest => _fillEngine;

internal void StartFillForTest(string signalKey, FillRequest request)
{
    _activeFillRequests[signalKey] = request;
    _fillEngine.Start(signalKey, request);
}
```

- [ ] **Step 5: NM 双分支守卫**

`RunNmAnalysisAsync` 入口：

```csharp
internal async Task RunNmAnalysisAsync((double Start, double End)? window)
{
    if (_disposed) return;
    NmAnalysisRunCountForTest++;
    // ...原有实现
}
```

增加 seam：

```csharp
internal int NmAnalysisRunCountForTest { get; private set; }
internal CancellationTokenSource? NmCtsForTest => _nmCts;
internal Func<Action, Task>? NmDispatchForTest { get; set; }
internal Action<IReadOnlyList<string>> NmProfileFilesChangedForTest => OnNmProfileFilesChanged;
```

`OnNmProfileFilesChanged` 两个分支都加 disposed/generation 守卫：

```csharp
private void OnNmProfileFilesChanged(IReadOnlyList<string> affectedIds)
{
    if (_disposed) return;

    InvalidateNmCache();
    Interlocked.Increment(ref _nmProfileGeneration);
    var generation = _nmProfileGeneration;

    var dispatcher = NmDispatchForTest ?? (Application.Current?.Dispatcher is { } d
        ? action => d.BeginInvoke(action).Task
        : null);
    if (dispatcher is null)
    {
        if (_disposed || generation != _nmProfileGeneration) return;
        _ = RunNmAnalysisAsync(null);
        return;
    }

    _ = dispatcher(() =>
    {
        if (_disposed || generation != _nmProfileGeneration) return;
        NmProfileWatcherStatus = affectedIds.Count == 0
            ? ""
            : $"profile 已更新：{string.Join("、", affectedIds)}（已重算）";
        _ = RunNmAnalysisAsync(null);
    });
}
```

- [ ] **Step 6: 运行测试，确认通过**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceViewerViewModelTests|FullyQualifiedName~TraceViewerViewModelChartWiringTests|FullyQualifiedName~TraceViewerViewModelDbcLoadedThreadingTests"`
Expected: PASS。

- [ ] **Step 7: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/ViewModels/TraceViewerViewModel.cs \
        src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/ChartFillEngine.cs \
        src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/NmPanelFlow.cs \
        tests/PeakCan.Host.App.Tests/ViewModels/TraceViewerViewModelTests.cs
git commit -m "fix(traceviewer): cancel fill and queued callbacks on dispose"
```

---

### Task 5: 宿主 Close 两态契约

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Wpf/WorkspaceDockCloseResult.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Wpf/IWorkspaceDockHost.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Wpf/AvalonDockWorkspaceHost.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Wpf/InMemoryWorkspaceDockHost.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/AvalonDockHostApplyModelTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceViewControllerTests.cs`（HostProxy 签名同步）

**Interfaces:**
- Produces:
  - `public enum WorkspaceDockCloseResult { Closed, ContentRetained }`
  - `WorkspaceDockCloseResult IWorkspaceDockHost.Close(string viewInstanceId)`
  - `internal Action<string>? AvalonDockWorkspaceHost.DetachContentFailureForTest { get; set; }`
  - `internal Action<string>? AvalonDockWorkspaceHost.PaneCleanupFailureForTest { get; set; }`
  - `internal Action<string>? AvalonDockWorkspaceHost.FloatFailureForTest { get; set; }`

- [ ] **Step 1: 写失败测试**

`AvalonDockHostApplyModelTests` 新增两条：

```csharp
[Fact]
public void Close_Detach_Failure_Keeps_Content_Attached()
{
    RunSta(() =>
    {
        var host = new AvalonDockWorkspaceHost(new DockingManager());
        var view = new Border();
        var vm = new object();
        host.Attach("trace", view, vm);
        host.DetachContentFailureForTest = _ => throw new InvalidOperationException("detach boom");

        var result = host.Close("trace");

        result.Should().Be(WorkspaceDockCloseResult.ContentRetained);
        host.IsAttached("trace").Should().BeTrue("失败时附件登记必须保留");
        host.GetView("trace").Should().BeSameAs(view);
        host.GetViewModel("trace").Should().BeSameAs(vm);
        view.Parent.Should().NotBeNull("内容必须仍在视觉树/布局树里可继续运行");
        host.HasAnchorFor("trace").Should().BeTrue();
    });
}

[Fact]
public void Close_PaneCleanup_Failure_Keeps_Content_Attached()
{
    RunSta(() =>
    {
        var host = new AvalonDockWorkspaceHost(new DockingManager());
        var view = new Border();
        var vm = new object();
        host.Attach("trace", view, vm);
        host.PaneCleanupFailureForTest = _ => throw new InvalidOperationException("pane boom");

        var result = host.Close("trace");

        result.Should().Be(WorkspaceDockCloseResult.ContentRetained);
        host.IsAttached("trace").Should().BeTrue();
        host.GetView("trace").Should().BeSameAs(view);
        host.HasAnchorFor("trace").Should().BeTrue();
    });
}
```

- [ ] **Step 2: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Close_Detach_Failure_Keeps_Content_Attached|FullyQualifiedName~Close_PaneCleanup_Failure_Keeps_Content_Attached"`
Expected: 编译失败（seam / 返回值不存在）。

- [ ] **Step 3: 新增结果类型与接口签名**

新文件：

```csharp
namespace PeakCan.Host.App.Workspace.Wpf;

/// <summary>
/// 宿主关闭的结构化结果。不存在「内容已脱离但布局未清」的成功态：
/// 只有内容、附件、布局锚点全部清理完成才是 <see cref="Closed"/>。
/// </summary>
public enum WorkspaceDockCloseResult
{
    Closed,
    ContentRetained,
}
```

`IWorkspaceDockHost.Close` 返回类型改为 `WorkspaceDockCloseResult`，文档补：

```csharp
/// <summary>
/// 关闭视图：从布局和宿主登记中移除。
/// <para>失败时实现必须先尝试把内容恢复到可继续运行的状态并返回
/// <see cref="WorkspaceDockCloseResult.ContentRetained"/>；无法恢复时可以抛异常，
/// 调用方一律按 ContentRetained 处理。</para>
/// </summary>
WorkspaceDockCloseResult Close(string viewInstanceId);
```

`InMemoryWorkspaceDockHost.Close`：

```csharp
public WorkspaceDockCloseResult Close(string viewInstanceId)
{
    if (!_attached.ContainsKey(viewInstanceId))
        return WorkspaceDockCloseResult.Closed;

    _attached.Remove(viewInstanceId);
    _detached.Remove(viewInstanceId);
    _hidden.Remove(viewInstanceId);
    if (string.Equals(_activeViewInstanceId, viewInstanceId, StringComparison.Ordinal))
    {
        _activeViewInstanceId = null;
        ActiveViewChanged?.Invoke(null);
    }

    return WorkspaceDockCloseResult.Closed;
}
```

- [ ] **Step 4: AvalonDock Close 重写**

```csharp
/// <summary>测试接缝：在 DetachContent 之前抛错，模拟内容脱离失败。</summary>
internal Action<string>? DetachContentFailureForTest { get; set; }

/// <summary>测试接缝：在清理空窗格之前抛错，模拟布局清理失败。</summary>
internal Action<string>? PaneCleanupFailureForTest { get; set; }

/// <summary>测试接缝：在浮动（Detach）时抛错，模拟首次物化失败。</summary>
internal Action<string>? FloatFailureForTest { get; set; }

public WorkspaceDockCloseResult Close(string viewInstanceId)
{
    if (!_attachments.TryGetValue(viewInstanceId, out var attachment))
    {
        // 未知实例：只有同时确认没有布局锚点才算已关闭；
        // 空骨架锚点也是内容宿主，不能报 Closed。
        return HasAnchorFor(viewInstanceId)
            ? WorkspaceDockCloseResult.ContentRetained
            : WorkspaceDockCloseResult.Closed;
    }

    try
    {
        CloseCore(attachment);
        // 完全关闭后才移除附件登记——不得放在 finally 里。
        _attachments.Remove(viewInstanceId);
        _detached.Remove(viewInstanceId);
        return WorkspaceDockCloseResult.Closed;
    }
    catch (Exception)
    {
        // 失败时尽量把内容/锚点恢复到可继续运行的状态；
        // 恢复不了就保持现状并返回 ContentRetained，由控制器保留实例。
        RestoreContent(attachment);
        return WorkspaceDockCloseResult.ContentRetained;
    }
}

private void CloseCore(Attachment attachment)
{
    var anchorable = attachment.Anchorable;
    if (anchorable.IsFloating)
    {
        var floatingWindows = CaptureFloatingWindows();
        _suppressFloatingClose = true;
        try
        {
            _manager.DockAllFloatingWindows();
        }
        finally
        {
            _suppressFloatingClose = false;
        }
        PruneFloatingWindows(floatingWindows);
        SyncDetachedState();

        if (anchorable.IsFloating)
            throw new InvalidOperationException(
                $"view instance '{anchorable.ContentId}' is still floating after DockAllFloatingWindows");
    }

    var id = anchorable.ContentId ?? "";
    DetachContentFailureForTest?.Invoke(id);
    DetachContent(anchorable);
    PaneCleanupFailureForTest?.Invoke(id);
    RemovePaneIfEmpty(attachment.Pane);

    // 宿主不再持有视图；调用方仍然拥有 View / ViewModel 实例。
    anchorable.Content = null;
}

private void RestoreContent(Attachment attachment)
{
    if (attachment.Anchorable.Content is null)
        attachment.Anchorable.Content = attachment.View;
    if (attachment.Anchorable.Parent is null)
        attachment.Pane.Children.Add(attachment.Anchorable);
    if (attachment.Pane.Parent is null)
        RootPanel.Children.Add(attachment.Pane);
}
```

删除原 `Close` 的 `finally { _attachments.Remove; _detached.Remove; }`。

`Detach` 方法开头加一行：

```csharp
FloatFailureForTest?.Invoke(viewInstanceId);
```

- [ ] **Step 5: 同步测试替身签名**

`WorkspaceViewControllerTests.HostProxy` 等所有 `Close` 实现改为返回 `WorkspaceDockCloseResult`：

```csharp
public abstract WorkspaceDockCloseResult Close(string viewInstanceId);
```

派生替身按语义返回：

- `PreplacedHost` → `WorkspaceDockCloseResult.Closed`
- `DetachThenThrowingHost` → `WorkspaceDockCloseResult.Closed`
- `DetachingThenThrowingHost`（先真的关闭再抛）改为返回 `Closed`，不再抛——新契约用返回值表达。
- `ThrowingWithoutDetachingHost` → 保留抛错，用于验证控制器按 ContentRetained 处理。

新增失败替身：

```csharp
private sealed class ContentRetainingHost : HostProxy
{
    public int CloseCalls { get; private set; }
    public override WorkspaceDockCloseResult Close(string viewInstanceId)
    {
        CloseCalls++;
        return WorkspaceDockCloseResult.ContentRetained;
    }
}
```

- [ ] **Step 6: 运行测试，确认通过**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AvalonDockHostApplyModelTests|FullyQualifiedName~WorkspaceViewControllerTests"`
Expected: PASS（若控制器仍按旧 `void Close` 逻辑，Task 6 会补；本步只要求 host 层测试通过和编译通过）。

- [ ] **Step 7: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/Workspace/Wpf/WorkspaceDockCloseResult.cs \
        src/PeakCan.Host.App/Workspace/Wpf/IWorkspaceDockHost.cs \
        src/PeakCan.Host.App/Workspace/Wpf/AvalonDockWorkspaceHost.cs \
        src/PeakCan.Host.App/Workspace/Wpf/InMemoryWorkspaceDockHost.cs \
        tests/PeakCan.Host.App.Tests/Workspace
git commit -m "refactor(workspace): make host close return structured result"
```

---

### Task 6: 控制器失败语义与逐实例缓存

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceViewControllerTests.cs`

**Interfaces:**
- Consumes: Task 5 的 `WorkspaceDockCloseResult`。
- Produces:
  - `public bool WorkspaceViewController.FailureLeavesContentAttached(string viewInstanceId)`
  - Materialize 的 `ContentRetained` 重试只做清理性关闭；`Closed` 回滚释放 VM/allocation。
  - `TryClose` 对 `ContentRetained` 返回 false、写失败原因、不 `CompleteRemoval`。

- [ ] **Step 1: 写失败测试**

`WorkspaceViewControllerTests` 新增：

```csharp
[Fact]
public void Close_ContentRetained_Does_Not_CompleteRemoval()
{
    var h = new Harness("trace");
    h.Host.CloseResultOverride = WorkspaceDockCloseResult.ContentRetained;
    var controller = h.CreateController();
    controller.Activate("trace");
    var removed = new List<string>();
    controller.ViewInstanceRemoved += removed.Add;

    controller.TryClose("trace", _ => true).Should().BeFalse();

    removed.Should().BeEmpty("关闭失败不是移除成功");
    controller.StateOf("trace").Should().Be(ViewInstanceState.Visible);
    controller.FailureReasonOf("trace").Should().NotBeNull();
    controller.FailureLeavesContentAttached("trace").Should().BeTrue();
    h.Host.IsAttached("trace").Should().BeTrue();
}

[Fact]
public void Materialize_Detach_Failure_With_ContentRetained_Keeps_The_Created_Vm()
{
    var h = new Harness("trace");
    h.Host.DetachThrows = true;
    h.Host.CloseResultOverride = WorkspaceDockCloseResult.ContentRetained;
    var controller = h.CreateController();

    var act = () => controller.Activate("trace");

    act.Should().Throw<InvalidOperationException>();
    controller.StateOf("trace").Should().Be(ViewInstanceState.Failed);
    controller.FailureLeavesContentAttached("trace").Should().BeTrue();
    h.FactoryCalls.Should().Be(1, "失败实例必须保留，重试不得再建第二个 VM");
    h.Host.CloseCalls.Should().Be(1);

    // 重试只做清理性关闭，不得调工厂、不得再次 Attach。
    var retry = () => controller.Activate("trace");
    retry.Should().Throw<InvalidOperationException>();
    h.FactoryCalls.Should().Be(1);
    h.Host.AttachCalls.Should().Be(1);
    h.Host.CloseCalls.Should().Be(2);
}

[Fact]
public void Materialize_Detach_Failure_With_Closed_Rollback_Releases_The_Vm()
{
    var h = new Harness("trace");
    h.Host.DetachThrows = true;
    h.Host.CloseResultOverride = WorkspaceDockCloseResult.Closed;
    var controller = h.CreateController();

    var act = () => controller.Activate("trace");

    act.Should().Throw<InvalidOperationException>();
    controller.StateOf("trace").Should().Be(ViewInstanceState.Failed);
    controller.FailureLeavesContentAttached("trace").Should().BeFalse();
    h.Host.IsAttached("trace").Should().BeFalse();
}

[Fact]
public void Materialization_Failure_Disposes_The_Created_Disposable_Vm()
{
    var disposed = 0;
    var h = new Harness("trace", viewModelFactory: () => new DisposableVm(() => disposed++));
    h.Host.CloseResultOverride = WorkspaceDockCloseResult.Closed;
    h.Host.AttachThrows = true;
    var controller = h.CreateController();

    controller.Invoking(c => c.Activate("trace")).Should().Throw<InvalidOperationException>();

    disposed.Should().Be(1, "Closed 回滚后内容已脱离，transient VM 必须释放，否则每次重试泄漏一个");
    controller.FailureLeavesContentAttached("trace").Should().BeFalse();
}

private sealed class DisposableVm(Action onDispose) : IDisposable
{
    public void Dispose() => onDispose();
}
```

再补工厂失败后可重试：

```csharp
[Fact]
public void Materialize_Factory_Failure_Allows_A_Fresh_Retry()
{
    var calls = 0;
    var h = new Harness("trace", viewModelFactory: () =>
    {
        calls++;
        if (calls == 1) throw new InvalidOperationException("factory boom");
        return new object();
    });
    var controller = h.CreateController();

    controller.Invoking(c => c.Activate("trace")).Should().Throw<InvalidOperationException>();
    controller.StateOf("trace").Should().Be(ViewInstanceState.Failed);
    controller.FailureLeavesContentAttached("trace").Should().BeFalse();

    controller.Activate("trace");

    calls.Should().Be(2, "首次工厂失败不得占住实例名额，重试必须得到新 VM");
    controller.StateOf("trace").Should().Be(ViewInstanceState.Visible);
}
```

`Harness` 增加 `viewModelFactory` 与 `Host.AttachThrows`（仅测试基础设施，不改生产语义）。

扩展现有抽象基类 `HostProxy`（保留其派生替身，不要改成 sealed 单类）：

```csharp
private abstract class HostProxy : IWorkspaceDockHost
{
    // ...既有事件/转发成员保持不变...

    public bool DetachThrows { get; set; }
    public WorkspaceDockCloseResult CloseResultOverride { get; set; } = WorkspaceDockCloseResult.Closed;
    public int AttachCalls { get; private set; }
    public int CloseCalls { get; protected set; }

    public void Attach(string id, object view, object vm)
    {
        AttachCalls++;
        Inner.Attach(id, view, vm);
    }

    public virtual void Detach(string id)
    {
        Inner.Detach(id);
        if (DetachThrows) throw new InvalidOperationException("detach failed");
    }

    public abstract WorkspaceDockCloseResult Close(string id);
}
```

失败用例复用 `ContentRetainingHost`（见 Task 5 Step 5）；需要「Close 一次后返回不同结果」时，在派生替身里按 `CloseCalls` 切换返回值，不改基类语义。

- [ ] **Step 2: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Close_ContentRetained_Does_Not_CompleteRemoval|FullyQualifiedName~Materialize_Detach_Failure"`
Expected: FAIL（控制器仍无条件 `CompleteRemoval`）。

- [ ] **Step 3: 实现失败缓存**

在控制器字段区加入：

```csharp
private readonly Dictionary<string, FailedClosure> _failedClosures = new(StringComparer.Ordinal);

private sealed record FailedClosure(
    object? ViewModel, WorkspaceDockCloseResult Result, string Reason);

/// <summary>
/// 该实例的失败是否仍保留真实内容。壳据决定是否允许 Dispose VM/替换占位；
/// 判断只能来自控制器，不由壳或 IsAttached 推断。
/// </summary>
public bool FailureLeavesContentAttached(string viewInstanceId)
    => _failedClosures.TryGetValue(viewInstanceId, out var failure)
       && failure.Result == WorkspaceDockCloseResult.ContentRetained;
```

`CompleteRemoval` 增加：

```csharp
_failedClosures.Remove(viewInstanceId);
```

- [ ] **Step 4: Materialize 失败重试路径**

`Materialize` 开头加入：

```csharp
if (_failedClosures.TryGetValue(viewInstanceId, out var failed)
    && failed.Result == WorkspaceDockCloseResult.ContentRetained)
{
    // 上次失败且内容仍存活：只复用该实例做清理性关闭。
    // 禁止工厂/Attach/激活/占位/直接 Dispose——内容不能在没有宿主的情况下被丢掉。
    WorkspaceDockCloseResult closeResult;
    try
    {
        closeResult = _host.Close(viewInstanceId);
    }
    catch (Exception ex)
    {
        _failures[viewInstanceId] = $"关闭上次失败的视图时再次失败：{ex.Message}";
        _failedClosures[viewInstanceId] = failed with { Reason = _failures[viewInstanceId] };
        SetState(viewInstanceId, ViewInstanceState.Failed);
        throw;
    }

    if (closeResult == WorkspaceDockCloseResult.Closed)
    {
        // 内容已清理：结束该实例，壳收到 Removed 后释放 VM；下次打开建新实例。
        CompleteRemoval(viewInstanceId);
        throw new InvalidOperationException("上次失败的视图实例已清理，请重新打开该视图");
    }

    _failures[viewInstanceId] = "宿主仍未能关闭上次失败的视图；请重启应用";
    _failedClosures[viewInstanceId] = failed with { Reason = _failures[viewInstanceId] };
    SetState(viewInstanceId, ViewInstanceState.Failed);
    throw new InvalidOperationException(_failures[viewInstanceId]);
}
```

`Materialize` 正常路径的 try/catch 改为：

```csharp
ViewInstance? created = null;
try
{
    created = descriptor.Factory(viewInstanceId);
    _host.Attach(viewInstanceId, created.View, created.ViewModel);

    if (descriptor.DefaultPlacement == DefaultPlacement.Floating && !alreadyPlaced)
        _host.Detach(viewInstanceId);

    SetState(viewInstanceId, ViewInstanceState.Visible);
    _failures.Remove(viewInstanceId);
    _failedClosures.Remove(viewInstanceId);
}
catch (Exception ex)
{
    var reason = ex.Message;
    var closeResult = WorkspaceDockCloseResult.Closed;
    if (_host.IsAttached(viewInstanceId))
    {
        try
        {
            closeResult = _host.Close(viewInstanceId);
        }
        catch (Exception rollback)
        {
            reason += $"；回滚失败：{rollback.Message}";
            closeResult = WorkspaceDockCloseResult.ContentRetained;
        }
    }

    if (closeResult == WorkspaceDockCloseResult.Closed)
    {
        // 内容已完全脱离：VM 可以释放，下次重试得到新实例。
        if (created?.ViewModel is IDisposable disposable) disposable.Dispose();
        _failedClosures.Remove(viewInstanceId);
    }
    else
    {
        _failedClosures[viewInstanceId] =
            new FailedClosure(created?.ViewModel, WorkspaceDockCloseResult.ContentRetained, reason);
    }

    _failures[viewInstanceId] = reason;
    // 先写失败记录再发状态事件：壳收到 ViewStateChanged 时
    // FailureLeavesContentAttached 必须已可读。
    SetState(viewInstanceId, ViewInstanceState.Failed);
    if (!alreadyAllocated && closeResult == WorkspaceDockCloseResult.Closed)
        _allocator.Release(viewInstanceId);
    throw;
}
```

- [ ] **Step 5: TryClose 两态处理**

`TryClose` 的 host 调用段替换：

```csharp
WorkspaceDockCloseResult result;
try
{
    result = _host.Close(viewInstanceId);
}
catch (Exception ex)
{
    RecordCloseFailure(viewInstanceId, ex.Message);
    // 契约：抛错一律按 ContentRetained 处理，状态保持原值。
    throw;
}

if (result == WorkspaceDockCloseResult.ContentRetained)
{
    RecordCloseFailure(viewInstanceId, "宿主未能完全关闭视图，内容仍保留");
    return false;
}

CompleteRemoval(viewInstanceId);
return true;
```

新增：

```csharp
private void RecordCloseFailure(string viewInstanceId, string reason)
{
    _failures[viewInstanceId] = reason;
    var vm = _host.IsAttached(viewInstanceId) ? _host.GetViewModel(viewInstanceId) : null;
    _failedClosures[viewInstanceId] =
        new FailedClosure(vm, WorkspaceDockCloseResult.ContentRetained, reason);
}
```

- [ ] **Step 6: 运行测试，确认通过**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceViewControllerTests"`
Expected: PASS。

- [ ] **Step 7: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceViewControllerTests.cs
git commit -m "fix(workspace): retain failed instances and report structured close failures"
```

---

### Task 7: 壳接线（命令、移除、状态、关闭入口、AppShell.Dispose）

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs`
- Modify: `src/PeakCan.Host.App/AppShell.xaml`
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewModelTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs`

**Interfaces:**
- Consumes: Task 1–6 的全部 API。
- Produces:
  - `ShowTraceViewerCommand` 只发 `ViewActivated("traceviewer")`
  - `OnViewInstanceRemoved` 的 `traceviewer` 分支
  - `OnViewStateChanged` 的 `traceviewer` 分支
  - `AppShell.Dispose` 调用 `DisposeCurrentTraceViewer`
  - `ReportActivationFailure` 尊重 `FailureLeavesContentAttached`
  - 三个关闭入口消费 `TryClose` 的布尔结果

- [ ] **Step 1: 写失败测试**

`AppShellViewModelTests` 替换旧的两个窗口用例为：

```csharp
[Fact]
public void ShowTraceViewerCommand_Activates_The_TraceViewer_View()
{
    var shell = NewVm();
    string? activated = null;
    shell.ViewActivatedForTest += id => activated = id;

    shell.ShowTraceViewerCommand.Execute(null);

    activated.Should().Be("traceviewer",
        "命令只发视图意图；不得再创建旧 Window");
    shell.WindowHost.OpenWindows.Should().BeEmpty(
        "旧窗口宿主路径必须退役，不能让两个宿主并存");
}
```

删除 `ShowTraceViewerCommand_Opens_The_TraceViewer_Window` 与 `ShowTraceViewerCommand_RoutesThrough_WindowHostService`。

（`AppShellDockShellTests.NewShellWithRealTraceViewer` helper 在 Task 2 已加入。）

`AppShellDockShellTests` 新增（真实壳）：

```csharp
[Fact]
public void TraceViewer_First_Open_Floats_With_The_Catalog_Title()
{
    RunSta(() =>
    {
        var shell = NewShellWithRealTraceViewer(NewStore());
        try
        {
            ShowShell(shell);
            var vm = shell.DataContext as AppShellViewModel;
            vm!.ShowTraceViewerCommand.Execute(null);
            Pump();

            shell.ViewController!.StateOf("traceviewer").Should().Be(ViewInstanceState.Visible);
            var anchorable = FindAnchorable(shell.MainDock, "traceviewer");
            anchorable.Title.Should().Be("追踪查看器");
            anchorable.IsFloating.Should().BeTrue("首次菜单打开默认浮动");
            shell.DockHost!.GetViewModel("traceviewer").Should().BeSameAs(vm.TraceViewer);
        }
        finally { shell.Close(); }
    });
}

[Fact]
public void TraceViewer_Remove_Disposes_The_Vm_And_Detaches_The_Ai_Host()
{
    RunSta(() =>
    {
        var ai = AppShellViewModelTests.NewAiConversationVm();
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(Array.Empty<TraceSource>());
        var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        var nm = new NmAnalysisService(registry, session, dbc);
        var toolContext = new TraceChatToolContext(session, registry, dbc, nm);
        TraceViewerViewModel? created = null;
        var shellVm = AppShellViewModelTests.NewVm(traceViewerFactory: () =>
        {
            created = new TraceViewerViewModel(
                session, registry, dbc, NullLogger<TraceViewerViewModel>.Instance,
                new TraceSessionLibrary(Path.Combine(Path.GetTempPath(), $"tv-{Guid.NewGuid():N}.tmtrace"),
                    NullLogger<TraceSessionLibrary>.Instance),
                aiConversation: ai, chatToolContext: toolContext);
            return created;
        });
        var shell = NewShell(NewStore(), shellVm);
        try
        {
            ShowShell(shell);
            shellVm.ShowTraceViewerCommand.Execute(null);
            Pump();
            created.Should().NotBeNull();
            toolContext.CurrentTraceViewHost.Should().BeSameAs(created);

            shell.ViewController!.TryClose("traceviewer", _ => true).Should().BeTrue();
            Pump();

            shell.ViewController.StateOf("traceviewer").Should().Be(ViewInstanceState.Removed);
            shellVm.TraceViewer.Should().BeNull();
            created!.IsDisposedForTest.Should().BeTrue();
            toolContext.CurrentTraceViewHost.Should().BeNull();
        }
        finally { shell.Close(); }
    });
}
```

同一测试类再加 AppShell.Dispose 用例：

```csharp
[Fact]
public void TraceViewer_AppShell_Dispose_Disposes_The_Vm()
{
    RunSta(() =>
    {
        var shell = NewShellWithRealTraceViewer(NewStore());
        try
        {
            ShowShell(shell);
            var vm = (AppShellViewModel)shell.DataContext;
            vm.ShowTraceViewerCommand.Execute(null);
            Pump();
            var traceViewer = vm.TraceViewer;
            traceViewer.Should().NotBeNull();

            shell.Dispose();

            traceViewer!.IsDisposedForTest.Should().BeTrue(
                "迁移后不再有窗口 Closed 兜底，应用退出必须释放 transient VM");
            vm.TraceViewer.Should().BeNull();
            shell.Invoking(s => s.Dispose()).Should().NotThrow("Dispose 必须幂等");
        }
        finally { shell.Close(); }
    });
}
```

- [ ] **Step 2: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ShowTraceViewerCommand_Activates_The_TraceViewer_View|FullyQualifiedName~TraceViewer_First_Open_Floats_With_The_Catalog_Title|FullyQualifiedName~TraceViewer_Remove_Disposes_The_Vm_And_Detaches_The_Ai_Host|FullyQualifiedName~TraceViewer_AppShell_Dispose_Disposes_The_Vm"`
Expected: FAIL（命令仍开窗口；壳未处理移除/状态）。

- [ ] **Step 3: 命令与菜单**

`ViewSwitchFlow.ShowTraceViewer` 全文替换：

```csharp
[RelayCommand]
private void ShowTraceViewer()
{
    // 第 8 批：TraceViewer 已迁为工作区视图（默认浮动）。
    // 命令只发意图；物化/关闭/保存都由目录与控制器承担。
    ViewActivated?.Invoke("traceviewer");
}
```

`AppShell.xaml:133` 菜单项去掉省略号：

```xml
<MenuItem Header="追踪查看器(_V)" Command="{Binding ShowTraceViewerCommand}" />
```

- [ ] **Step 4: 移除/状态分派**

`OnViewInstanceRemoved` 在 `ecu.editor` 分支之前加入：

```csharp
if (string.Equals(typeId, "traceviewer", StringComparison.Ordinal))
{
    // Remove 是唯一释放 VM 的位置：图表填充、NM watcher、session 订阅与 AI 宿主
    // 都在 TraceViewerViewModel.Dispose 里清理。
    if (DataContext is AppShellViewModel shellVm)
        shellVm.DisposeCurrentTraceViewer();
    return;
}
```

`OnViewStateChanged` 替换为：

```csharp
private void OnViewStateChanged(string viewInstanceId)
{
    var typeId = _viewController?.ResolveTypeId(viewInstanceId);

    if (string.Equals(typeId, "traceviewer", StringComparison.Ordinal))
    {
        if (DataContext is not AppShellViewModel shellVm || _viewController is null) return;

        var state = _viewController.StateOf(viewInstanceId);
        shellVm.UpdateTraceViewerState(state);

        // 内容已完全脱离（回滚 Close 成功 / 工厂失败）才释放当前 VM；
        // 内容仍存活时保留实例，等重试清理，不能用占位或 Dispose 丢掉真实视图。
        if (state == ViewInstanceState.Failed
            && !_viewController.FailureLeavesContentAttached(viewInstanceId))
        {
            shellVm.DisposeCurrentTraceViewer();
        }
        return;
    }

    if (string.Equals(typeId, "record", StringComparison.Ordinal))
        SyncRecordingPanelOpenFromController();
}
```

- [ ] **Step 5: AppShell.Dispose 与占位守卫**

`AppShell.Dispose`：

```csharp
public void Dispose()
{
    DisposeWorkspaceContext();
    // 迁移后不再有窗口 Closed 兜底：应用退出必须释放当前 transient VM，
    // 否则 NM 后台任务、FileSystemWatcher、session 订阅与 AI 宿主都会泄漏。
    (DataContext as AppShellViewModel)?.DisposeCurrentTraceViewer();
    GC.SuppressFinalize(this);
}
```

`ReportActivationFailure` 在计算 `failed` 之后加入：

```csharp
if (failed && _viewController?.FailureLeavesContentAttached(viewTypeId) == true)
{
    // 真实 View 仍在宿主里：占位会把它永久遮住，重试也无法恢复。
    return;
}
```

- [ ] **Step 6: 三个关闭入口**

`OnCloseActiveViewRequested`：

```csharp
bool closed;
try
{
    closed = _viewController.TryClose(instanceId, ConfirmClose, policyOverride: null);
}
catch (Exception ex)
{
    ReportActivationFailure(instanceId, ex);
    return;
}

if (!closed)
{
    if (_viewController.FailureReasonOf(instanceId) is { } reason)
        shell.StatusMessage = $"关闭视图失败：{reason}";
    return;
}

SyncRecordingPanelOpenFromController();
WireDockSkeleton(shell);
```

`OnFloatingCloseRequested`：

```csharp
var closed = _viewController.TryClose(viewInstanceId, ConfirmClose);
if (!closed)
{
    if (DataContext is AppShellViewModel shellVm
        && _viewController.FailureReasonOf(viewInstanceId) is { } reason)
    {
        shellVm.StatusMessage = $"关闭浮动视图失败：{reason}";
    }
    return;
}

SyncRecordingPanelOpenFromController();
```

（保留方法外层 try/catch 的上报日志行为。）

加测试接缝（浮动窗 X 的真实事件源在库内部，测试无法直接触发）：

```csharp
internal void RaiseFloatingCloseForTest(string viewInstanceId)
    => OnFloatingCloseRequested(viewInstanceId);
```

`RemoveActiveTraceInstance`：

```csharp
bool closed;
try
{
    closed = _viewController.TryClose(instanceId, _ => true, ViewClosePolicy.Remove());
}
catch (Exception ex)
{
    ReportActivationFailure(instanceId, ex);
    return;
}

if (!closed)
{
    if (_viewController.FailureReasonOf(instanceId) is { } reason)
        shell.StatusMessage = $"移除追踪实例失败：{reason}";
    return;
}

WireDockSkeleton(shell);
shell.SetActiveTraceInstance(null, null);
```

- [ ] **Step 7: 运行测试，确认通过**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ShowTraceViewerCommand|FullyQualifiedName~TraceViewer_First_Open_Floats|FullyQualifiedName~TraceViewer_Remove_Disposes"`
Expected: PASS。

- [ ] **Step 8: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs \
        src/PeakCan.Host.App/AppShell.xaml \
        src/PeakCan.Host.App/AppShell.xaml.cs \
        tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewModelTests.cs \
        tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs
git commit -m "feat(traceviewer): wire view lifecycle into shell"
```

---

### Task 8: 启动恢复单一候选循环

**Files:**
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`
- Test: `tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs`

**Interfaces:**
- Consumes: Task 2 的目录项、Task 7 的激活路径。
- Produces:
  - `private readonly HashSet<string> _rejectedMainViewsThisRestore`
  - `private IEnumerable<string> MainViewRestoreCandidates(AppShellViewModel shell)`
  - `private IEnumerable<string> VisibleMainViewCandidates(AppShellViewModel shell)`
  - `internal Action<AvalonDockWorkspaceHost>? AppShell.DockHostInitializedForTest { get; set; }`
  - `EnsureMainViewActivated` 改为候选循环；`RestoreLayout` 不再直接激活索引。

- [ ] **Step 1: 写失败测试**

`AppShellDockShellTests` 新增 helper 与三条用例：

```csharp
private static string TraceViewerActiveAnchorJson()
{
    var model = new DockModel();
    model.ReplaceRoot(new DockTabs(["traceviewer", "dbc"], ActiveIndex: 0));
    return model.Serialize();
}

[Fact]
public void TraceViewer_Restore_With_Active_Docked_View_Materializes_It()
{
    RunSta(() =>
    {
        var store = NewStore();
        store.Set(new LayoutStateDto(
            RightPanelWidth: 300,
            SelectedMainTabIndex: 1, // 指向 DBC：不得先物化它
            SelectedRightTabIndex: 0,
            DockLayoutJson: TraceViewerActiveAnchorJson()));
        var shell = NewShellWithRealTraceViewer(store);
        try
        {
            ShowShell(shell);

            var vm = (AppShellViewModel)shell.DataContext;
            shell.ViewController!.StateOf("traceviewer").Should().Be(ViewInstanceState.Visible,
                "活动 anchor 必须真正物化，不能只因为它 Visible/Hidden 就『保持』");
            vm.TraceViewer.Should().NotBeNull();
            shell.ViewController.StateOf("dbc").Should().Be(ViewInstanceState.NotCreated,
                "活动 anchor 成功后不得再物化 SelectedMainTabIndex 指向的视图");
        }
        finally { shell.Close(); }
    });
}

[Fact]
public void TraceViewer_Restore_With_Unrecoverable_Active_Skeleton_Falls_Back()
{
    RunSta(() =>
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "traceviewer", "追踪查看器", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Floating,
            _ => throw new InvalidOperationException("boom"), MenuOrder: 48));
        registry.Register(new ViewDescriptor(
            "dbc", "DBC", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new Border(), new object()), MenuOrder: 20));

        var store = NewStore();
        store.Set(new LayoutStateDto(
            RightPanelWidth: 300,
            SelectedMainTabIndex: 1,
            SelectedRightTabIndex: 0,
            DockLayoutJson: TraceViewerActiveAnchorJson()));
        var shell = NewShell(store);
        shell.TestViewRegistry = registry;
        try
        {
            ShowShell(shell);

            shell.ViewController!.FailureReasonOf("traceviewer").Should().NotBeNull(
                "失败原因必须可读，不能只停在一个空状态上");
            shell.ViewController.StateOf("dbc").Should().Be(ViewInstanceState.Visible,
                "活动骨架失败后必须落到下一个可物化主视图，主区域不得空白");
        }
        finally { shell.Close(); }
    });
}
```

`TraceViewer_Restore_When_Activate_Throws_Falls_Back` 需要真实 host + internal Activate 故障注入：在 `AvalonDockWorkspaceHost` 增加

```csharp
/// <summary>测试接缝：在真实 Activate 前抛错一次，用于验证恢复候选循环。</summary>
internal Action<string>? ActivateFailureForTest { get; set; }
```

`Activate` 开头：

```csharp
ActivateFailureForTest?.Invoke(viewInstanceId);
```

测试：

```csharp
[Fact]
public void TraceViewer_Restore_When_Activate_Throws_Falls_Back()
{
    RunSta(() =>
    {
        var store = NewStore();
        store.Set(new LayoutStateDto(
            RightPanelWidth: 300,
            SelectedMainTabIndex: 1, // 第二候选：DBC
            SelectedRightTabIndex: 0,
            DockLayoutJson: TraceViewerActiveAnchorJson()));
        var shell = NewShellWithRealTraceViewer(store);
        var calls = new List<string>();
        shell.DockHostInitializedForTest = host =>
        {
            host.ActivateFailureForTest = id =>
            {
                calls.Add(id);
                host.ActivateFailureForTest = null;
                throw new InvalidOperationException("activate boom");
            };
        };
        try
        {
            ShowShell(shell);

            calls.Should().StartWith(["traceviewer"],
                "第一候选必须真的 Materialize/Attach 并尝试 Activate 一次");
            shell.ViewController!.StateOf("traceviewer").Should().Be(ViewInstanceState.Visible,
                "Activate 抛错不改控制器状态；正因如此不能用 Visible 短路");
            shell.ViewController.StateOf("dbc").Should().Be(ViewInstanceState.Visible,
                "Activate 抛错后必须继续候选，不得因状态仍是 Visible 而提前返回");
        }
        finally { shell.Close(); }
    });
}
```

`DockHostInitializedForTest` 的实现：字段加在 `AppShell`，并在 `InitializeDockShell` 末尾调用：

```csharp
internal Action<AvalonDockWorkspaceHost>? DockHostInitializedForTest { get; set; }
// InitializeDockShell 末尾：
DockHostInitializedForTest?.Invoke(host);
```

再补「失败候选不得复活」用例：

```csharp
[Fact]
public void TraceViewer_Restore_With_Active_Skeleton_Does_Not_Reuse_Failed_Candidate()
{
    RunSta(() =>
    {
        var factoryCalls = 0;
        var store = NewStore();
        store.Set(new LayoutStateDto(
            RightPanelWidth: 300,
            SelectedMainTabIndex: 1,
            SelectedRightTabIndex: 0,
            DockLayoutJson: TraceViewerActiveAnchorJson()));
        var shell = NewShellWithRealTraceViewer(store, traceViewerFactory: () =>
        {
            factoryCalls++;
            throw new InvalidOperationException("factory boom");
        });
        try
        {
            ShowShell(shell);

            factoryCalls.Should().Be(1, "Failed 候选只允许尝试一次");
            shell.ViewController!.StateOf("traceviewer").Should().Be(ViewInstanceState.Failed);
            shell.ViewController.StateOf("dbc").Should().Be(ViewInstanceState.Visible,
                "FirstVisibleMainViewId/候选查询必须跳过 Failed，落到下一个可物化主视图");
        }
        finally { shell.Close(); }
    });
}
```

- [ ] **Step 2: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceViewer_Restore_"`
Expected: FAIL（活动 anchor 早退 / SelectedMainTabIndex 先激活）。

- [ ] **Step 3: 实现候选查询**

在 `AppShell.xaml.cs` 字段区加入：

```csharp
// 恢复期间被 TryActivateMainView 拒绝的候选：Failed 骨架、Activate 抛错、
// 工厂失败都进这里，避免同一轮恢复反复重试同一条死路。
private readonly HashSet<string> _rejectedMainViewsThisRestore = new(StringComparer.Ordinal);
```

`FirstVisibleMainViewId` 改为：

```csharp
private string? FirstVisibleMainViewId(AppShellViewModel shell)
    => VisibleMainViewCandidates(shell).FirstOrDefault();

private IEnumerable<string> VisibleMainViewCandidates(AppShellViewModel shell)
{
    if (MainDock.Layout is { } layout)
    {
        foreach (var anchorable in layout.Descendents().OfType<LayoutAnchorable>())
        {
            if (anchorable.ContentId is not { Length: > 0 } id) continue;
            if (_viewController?.ResolveTypeId(id) is not { } typeId) continue;
            if (_viewController.IsRightPanelView(id)) continue;
            if (!IsMainViewVisible(shell, typeId)) continue;
            if (_viewController.StateOf(id) == ViewInstanceState.Failed) continue;
            yield return id;
        }
    }

    for (var i = 0; i < shell.MainTabs.Count; i++)
    {
        var tab = shell.MainTabs[i];
        if (!tab.IsVisible) continue;
        if (_viewRegistry?.TryGet(tab.ViewTypeId, out _) != true) continue;
        if (!IsDockedByDefault(tab.ViewTypeId)) continue;
        if (_viewController?.StateOf(tab.ViewTypeId) == ViewInstanceState.Failed) continue;
        yield return tab.ViewTypeId;
    }
}
```

新增：

```csharp
private IEnumerable<string> MainViewRestoreCandidates(AppShellViewModel shell)
{
    // 1. 主区域活动 anchor：优先恢复用户上次停靠的活动视图。
    if (MainDock.Layout is { } layout)
    {
        foreach (var anchorable in layout.Descendents().OfType<LayoutAnchorable>())
        {
            if (anchorable.ContentId is not { Length: > 0 } id) continue;
            if (_viewController?.ResolveTypeId(id) is not { } typeId) continue;
            if (_viewController.IsRightPanelView(id)) continue;
            if (!IsMainViewVisible(shell, typeId)) continue;
            if (!IsActiveMainAnchor(anchorable)) continue;
            yield return id;
        }
    }

    // 2. 存档里的 SelectedMainTabIndex。
    var index = shell.SelectedMainTabIndex;
    if (index >= 0 && index < shell.MainTabs.Count)
    {
        var typeId = shell.MainTabs[index].ViewTypeId;
        if (IsViewInCurrentDockTree(typeId) || IsDockedByDefault(typeId))
            yield return typeId;
    }

    // 3. 其余可见 Docked 主视图。
    foreach (var id in VisibleMainViewCandidates(shell))
        yield return id;
}

private static bool IsActiveMainAnchor(LayoutAnchorable anchorable)
    => anchorable.IsActive
       || (anchorable.Parent is LayoutAnchorablePane pane
           && pane.SelectedContentIndex == pane.Children.IndexOf(anchorable));
```

- [ ] **Step 4: 改成单一循环**

`EnsureMainViewActivated` 全文替换：

```csharp
private void EnsureMainViewActivated()
{
    if (DataContext is not AppShellViewModel shell || MainDock.Layout is null) return;

    _rejectedMainViewsThisRestore.Clear();
    var seen = new HashSet<string>(StringComparer.Ordinal);

    foreach (var candidate in MainViewRestoreCandidates(shell))
    {
        if (string.IsNullOrEmpty(candidate)) continue;
        if (_rejectedMainViewsThisRestore.Contains(candidate)) continue;
        if (!seen.Add(candidate)) continue;

        // 只认真实激活结果。Materialize 成功但宿主 Activate 抛错时，
        // 控制器状态可能仍是 Visible；不能用 Visible/Hidden 短路。
        if (TryActivateMainView(candidate)) return;

        _rejectedMainViewsThisRestore.Add(candidate);
    }
}
```

`RestoreLayout` 删除末尾的激活块：

```csharp
// 删除原来的：
// var restoredIndex = shell.SelectedMainTabIndex;
// if (...) ActivateMainView(restoredTypeId);
//
// 恢复索引只写 VM 状态；真正的激活统一由 EnsureMainViewActivated 的候选循环完成，
// 避免「先按 SelectedMainTabIndex 激活」抢在活动 anchor 前面。
```

- [ ] **Step 5: 运行测试，确认通过**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellDockShellTests"`
Expected: PASS（含既有恢复用例）。

- [ ] **Step 6: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/AppShell.xaml.cs \
        src/PeakCan.Host.App/Workspace/Wpf/AvalonDockWorkspaceHost.cs \
        tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs
git commit -m "fix(workspace): restore active dock skeleton through candidate loop"
```

---

### Task 9: 旧窗口入口退役与入口基线

**Files:**
- Modify: `src/PeakCan.Host.App/Services/Ui/WindowStateStore.cs`
- Modify: `src/PeakCan.Host.App/Services/Ui/WindowHostService.cs`
- Modify: `docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Ui/WindowStateStoreTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Ui/WindowHostServiceTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/ShellEntryExtractorTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Composition/AppHostBuilderTests.cs`

**Interfaces:**
- Produces: `WindowKey` 不再含 `TraceViewer`；基线两条 pending → migrated，`window:TraceViewer` 标 `sourceRetired: true`；pending 归零。

- [ ] **Step 1: 写失败测试**

`EntryBaselineReconciliationTests`：

```csharp
[Fact]
public void Pending_Entries_Are_Empty()
{
    var baseline = EntryBaselineStore.Load(EntryMapJson);
    baseline.Should().NotBeEmpty();
    baseline.Where(e => e.MigrationStatus == "pending").Should().BeEmpty(
        "8a 完成后入口基线不得再有 pending；wontfix 仍合法");
}
```

删除 `Pending_Entries_Keep_Their_View_Target_And_Record_Current_Location` 中的 `pending.Should().NotBeEmpty(...)` 与循环断言，改为保留 `wontfix` 检查；`Every_Entry_Has_A_Migration_Status_And_Current_Location` 删除：

```csharp
baseline.Should().Contain(e => e.MigrationStatus == "pending",
    "必须至少有一条待迁入记录，否则 pending 相关断言全部空转");
```

`expectedViewIds` 增加 `"traceviewer"`（22 项），`openCommandByView` 增加 `["traceviewer"] = "ShowTraceViewerCommand"`，`migratedViewIds.Should().Contain(...)` 列表增加 `"traceviewer"`。

`WindowStateStoreTests` 把所有 `WindowKey.TraceViewer` 改成 `WindowKey.MultiFrame`，并新增：

```csharp
[Fact]
public async Task Load_WhenJsonContainsTraceViewerKey_TreatsItAsOrphan()
{
    var path = NewPath();
    File.WriteAllText(path, """
    {
      "version": "window-state/v1",
      "windows": {
        "TraceViewer": { "left": 1, "top": 2, "width": 1200, "height": 800, "state": "Normal" },
        "AppShell": { "left": 0, "top": 0, "width": 1280, "height": 720, "state": "Normal" }
      }
    }
    """);
    var store = NewStore(path);

    await store.LoadAsync(CancellationToken.None);

    store.Get(WindowKey.AppShell).Should().NotBeNull("旧键只是惰性数据，不得让整个文件解析失败");
    // TraceViewer 已不是合法枚举值；Get 只能通过现有 key 查询，故断言其它键可读即可。
}
```

`WindowHostServiceTests` 中 `WindowKey.TraceViewer` 改为 `WindowKey.MultiFrame`（所有缓存/菜单/SetActive 用例）。

`ShellEntryExtractorTests` 的 `ViewSwitch` 夹具改为：

```csharp
private const string ViewSwitch = """
private void ShowTraceViewer()
{
    ViewActivated?.Invoke("traceviewer");
}
private void ShowBench()
{
    var win = _windowHost.Show(WindowKey.MultiFrame, () => new MultiFrameSendWindow());
}
""";
```

断言同步改：

```csharp
entries.Should().Contain(e => e.OldEntryId == "window:MultiFrame" && e.EntryKind == "window");
entries.Should().NotContain(e => e.OldEntryId == "window:TraceViewer");
```

这样窗口提取器仍有真实覆盖（用仍存在的 `WindowKey.MultiFrame`），旧 TraceViewer 窗口入口则被证明已从源码消失。

- [ ] **Step 2: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EntryBaselineReconciliationTests|FullyQualifiedName~WindowStateStoreTests|FullyQualifiedName~WindowHostServiceTests|FullyQualifiedName~ShellEntryExtractorTests"`
Expected: FAIL（基线仍有 pending；`WindowKey.TraceViewer` 仍存在）。

- [ ] **Step 3: 删除枚举与显示名**

`WindowStateStore.cs`：

```csharp
public enum WindowKey
{
    AppShell,
    // 8：TraceViewer 已迁入工作区视图；旧 window-state.json 里的同名键
    // 读入后无人查询，自然失效。
    MultiFrame,
    BenchPanel,
}
```

`WindowHostService.DisplayNameOf` 删除 `TraceViewer` 分支。

- [ ] **Step 4: 更新基线 JSON**

`cmd:ShowTraceViewer`：

```json
{
  "oldEntryId": "cmd:ShowTraceViewer",
  "sourceEvidence": "AppShell.xaml:133",
  "entryKind": "menu",
  "newLocation": "view:traceviewer",
  "ownerSpec": "total",
  "verification": "AppShellViewModelTests.ShowTraceViewerCommand_Activates_The_TraceViewer_View",
  "currentLocation": "view:traceviewer",
  "migrationStatus": "migrated"
}
```

`window:TraceViewer`：

```json
{
  "oldEntryId": "window:TraceViewer",
  "sourceEvidence": "ViewSwitchFlow.cs:200",
  "entryKind": "window",
  "newLocation": "view:traceviewer",
  "ownerSpec": "total",
  "verification": "AppShellViewModelTests.ShowTraceViewerCommand_Activates_The_TraceViewer_View",
  "currentLocation": "view:traceviewer",
  "migrationStatus": "migrated",
  "sourceRetired": true
}
```

（`sourceEvidence` 以提取器实际回填为准；若行号变化，运行 `Source_Evidence_Matches_The_Extractor` 后按输出更新。）

- [ ] **Step 5: AppHostBuilder 断言**

`AppHostBuilderTests` 中 `TraceViewerView` 不由 DI 注册的断言保留，注释改为：

```csharp
// TraceViewerView 由目录工厂按需 new（UserControl），不注册进 DI；
// TraceViewerViewModel 仍是 transient，由壳的 CreateTraceViewerViewModel 解析。
```

- [ ] **Step 6: 运行测试，确认通过**

Run 同 Step 2。Expected: PASS。

- [ ] **Step 7: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/Services/Ui/WindowStateStore.cs \
        src/PeakCan.Host.App/Services/Ui/WindowHostService.cs \
        docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json \
        tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs \
        tests/PeakCan.Host.App.Tests/Services/Ui \
        tests/PeakCan.Host.App.Tests/Workspace/ShellEntryExtractorTests.cs \
        tests/PeakCan.Host.App.Tests/Composition/AppHostBuilderTests.cs
git commit -m "chore(workspace): retire traceviewer window entry and close baseline pending"
```

---

### Task 10: 真实壳集成、双失败与反向验证

**Files:**
- Test: `tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceViewControllerTests.cs`
- Create: `.superpowers/sdd/2026-12-03-workspace-traceviewer/10-implementation.md`（实施台账，含已知缺口与人工验收）

**Interfaces:**
- Consumes: Task 1–9 全部。
- Produces: §4.2.2 的真实壳用例、§4.3 反向验证记录、§4.4 人工验收清单。

- [ ] **Step 1: 补真实壳生命周期用例**

在 `AppShellDockShellTests` 增加：

```csharp
[Fact]
public void TraceViewer_Move_Keeps_The_Same_View_And_Chart_State()
{
    RunSta(() =>
    {
        var shell = NewShellWithRealTraceViewer(NewStore());
        try
        {
            ShowShell(shell);
            var vm = (AppShellViewModel)shell.DataContext;
            vm.ShowTraceViewerCommand.Execute(null);
            Pump();

            var view = shell.DockHost!.GetView("traceviewer");
            var series = vm.TraceViewer!.ChartViewModel.Series;
            var seriesRef = series;

            shell.DockHost.Detach("traceviewer");
            shell.DockHost.Reattach("traceviewer");
            Pump();

            shell.DockHost.GetView("traceviewer").Should().BeSameAs(view);
            shell.DockHost.GetViewModel("traceviewer").Should().BeSameAs(vm.TraceViewer);
            vm.TraceViewer!.ChartViewModel.Series.Should().BeSameAs(seriesRef,
                "移动不得重建 Series 集合");
        }
        finally { shell.Close(); }
    });
}

[Fact]
public void TraceViewer_Remove_Unsubscribes_Series_CollectionChanged()
{
    RunSta(() =>
    {
        var shell = NewShellWithRealTraceViewer(NewStore());
        try
        {
            ShowShell(shell);
            var vm = (AppShellViewModel)shell.DataContext;
            vm.ShowTraceViewerCommand.Execute(null);
            Pump();

            var view = (TraceViewerView)shell.DockHost!.GetView("traceviewer");
            var series = vm.TraceViewer!.ChartViewModel.Series;

            series.Add(MakeSeries("sig"));
            var baseline = view.SeriesChangedInvocationCountForTest;
            baseline.Should().BeGreaterThan(0, "先证明订阅真的在计数，否则后面的冻结是空转");

            shell.ViewController!.TryClose("traceviewer", _ => true).Should().BeTrue();
            Pump();

            series.Add(MakeSeries("sig2"));
            series.RemoveAt(0);
            series.Clear();

            view.SeriesChangedInvocationCountForTest.Should().Be(baseline,
                "Remove 后视图不得再收到 Series 变更");
            view.CompletedHandlerCountForTest.Should().Be(0);
        }
        finally { shell.Close(); }
    });
}
```

`MakeSeries` 在测试类里复制一份 `TraceViewerViewSeriesChangeTests` 的工厂方法。

再加「填充中 Remove」真实壳用例：

```csharp
[Fact]
public void TraceViewer_Remove_During_Chart_Fill_Stops_Callbacks()
{
    RunSta(() =>
    {
        var shell = NewShellWithRealTraceViewer(NewStore());
        try
        {
            ShowShell(shell);
            var vm = (AppShellViewModel)shell.DataContext;
            vm.ShowTraceViewerCommand.Execute(null);
            Pump();
            var traceViewer = vm.TraceViewer!;

            var queue = new Queue<Action>();
            traceViewer.FillEngineForTest.DispatchForTest = action =>
            {
                queue.Enqueue(action);
                return Task.CompletedTask;
            };
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            traceViewer.FillEngineForTest.BetweenBatchesForTest = () => gate.Task;
            var refresh = 0;
            var frames = Enumerable.Range(0, 2000)
                .Select(i => new ReplayFrame(
                    Timestamp: i, Id: 0x100, Dlc: 1, Data: new byte[] { 0x01 },
                    Flags: FrameFlags.None))
                .ToList();
            var signal = new Signal(
                "S", 0, 8, ByteOrder.LittleEndian, ValueType.Unsigned,
                1.0, 0.0, 0, 255, "", Array.Empty<string>());
            var request = new FillRequest(
                "sig", frames, signal, new ProgressiveScatterSource(), 1.0)
            {
                RefreshCallback = () => refresh++,
            };
            traceViewer.StartFillForTest("sig", request);

            // 先证明 Remove 前回调真的会执行一次。
            var deadline = Environment.TickCount64 + 2000;
            while (queue.Count == 0 && Environment.TickCount64 < deadline)
                Pump();
            queue.Count.Should().BeGreaterThan(0);
            queue.Dequeue().Invoke();
            refresh.Should().Be(1);

            shell.ViewController!.TryClose("traceviewer", _ => true).Should().BeTrue();
            while (queue.Count > 0) queue.Dequeue().Invoke();
            refresh.Should().Be(1, "Remove 后已排队的刷新不得再回调已移除视图");

            gate.SetResult();
            var settle = Environment.TickCount64 + 150;
            while (Environment.TickCount64 < settle) Pump();
            refresh.Should().Be(1);
        }
        finally { shell.Close(); }
    });
}
```

补重开与旧宿主用例：

```csharp
[Fact]
public void TraceViewer_Reopen_Creates_A_Fresh_Vm()
{
    RunSta(() =>
    {
        var shell = NewShellWithRealTraceViewer(NewStore());
        try
        {
            ShowShell(shell);
            var vm = (AppShellViewModel)shell.DataContext;
            vm.ShowTraceViewerCommand.Execute(null);
            Pump();
            var first = vm.TraceViewer;

            shell.ViewController!.TryClose("traceviewer", _ => true).Should().BeTrue();
            Pump();
            first!.IsDisposedForTest.Should().BeTrue();

            vm.ShowTraceViewerCommand.Execute(null);
            Pump();

            vm.TraceViewer.Should().NotBeSameAs(first, "重开必须得到新 transient VM");
            vm.TraceViewer!.IsDisposedForTest.Should().BeFalse();
        }
        finally { shell.Close(); }
    });
}
```

`AiDualHostTests` 补旧宿主晚到 Dispose：

```csharp
[Fact]
public void TraceViewer_Stale_Dispose_Does_Not_Clear_The_New_Host()
{
    var f = Build();
    var a = RunSta(() => NewTraceViewer(f));
    var b = RunSta(() => NewTraceViewer(f));
    f.ToolContext.CurrentTraceViewHost.Should().BeSameAs(b);

    RunSta(() => { a.Dispose(); return 0; });

    f.ToolContext.CurrentTraceViewHost.Should().BeSameAs(b,
        "DetachTraceViewHost 必须用 ReferenceEquals 判据，不能被旧实例抹掉新宿主");
}
```

拟合排队回调单独钉住守卫：

```csharp
[Fact]
public void TraceViewer_Remove_Drops_Queued_Fit_Callback()
{
    RunSta(() =>
    {
        var shell = NewShellWithRealTraceViewer(NewStore());
        try
        {
            ShowShell(shell);
            var vm = (AppShellViewModel)shell.DataContext;
            vm.ShowTraceViewerCommand.Execute(null);
            Pump();
            var view = (TraceViewerView)shell.DockHost!.GetView("traceviewer");

            var queue = new Queue<Action>();
            view.UiDispatchForTest = action =>
            {
                queue.Enqueue(action);
                return Task.CompletedTask;
            };
            var fitCalls = 0;
            view.QueueGuardedActionForTest(() => fitCalls++);
            queue.Count.Should().Be(1);

            shell.ViewController!.TryClose("traceviewer", _ => true).Should().BeTrue();
            while (queue.Count > 0) queue.Dequeue().Invoke();

            fitCalls.Should().Be(0, "Remove 后已排队的拟合回调必须被 _disposed 守卫拦下");
        }
        finally { shell.Close(); }
    });
}
```

- [ ] **Step 2: 双失败与占位守卫**

```csharp
[Fact]
public void TraceViewer_Double_Failure_Keeps_Real_Content()
{
    RunSta(() =>
    {
        var shell = NewShellWithRealTraceViewer(NewStore());
        try
        {
            ShowShell(shell);
            var vm = (AppShellViewModel)shell.DataContext;
            var host = (AvalonDockWorkspaceHost)shell.DockHost!;

            // 首次物化：Detach 失败；回滚 Close 也失败 → ContentRetained。
            host.FloatFailureForTest = _ => throw new InvalidOperationException("float boom");
            host.DetachContentFailureForTest = _ => throw new InvalidOperationException("close boom");

            vm.ShowTraceViewerCommand.Execute(null);
            Pump();

            shell.ViewController!.StateOf("traceviewer").Should().Be(ViewInstanceState.Failed);
            shell.ViewController.FailureLeavesContentAttached("traceviewer").Should().BeTrue();
            vm.StatusMessage.Should().Contain("加载失败");

            var anchorable = FindAnchorable(shell.MainDock, "traceviewer");
            anchorable.Should().NotBeNull();
            anchorable!.Content.Should().BeOfType<TraceViewerView>(
                "内容仍存活时不得替换成失败占位，否则重试也无法恢复真实视图");
            vm.TraceViewer.Should().NotBeNull("ContentRetained 时不得释放当前 VM");

            // 重试只做清理性关闭：不得再调工厂/Attach。
            var factoryVm = vm.TraceViewer;
            vm.ShowTraceViewerCommand.Execute(null);
            Pump();
            vm.TraceViewer.Should().BeSameAs(factoryVm);
        }
        finally { shell.Close(); }
    });
}
```

- [ ] **Step 3: 关闭失败上报用例**

```csharp
[Fact]
public void TraceViewer_Close_ContentRetained_Reports_Failure()
{
    RunSta(() =>
    {
        var shell = NewShellWithRealTraceViewer(NewStore());
        try
        {
            ShowShell(shell);
            var vm = (AppShellViewModel)shell.DataContext;
            vm.ShowTraceViewerCommand.Execute(null);
            Pump();

            var host = (AvalonDockWorkspaceHost)shell.DockHost!;
            host.DetachContentFailureForTest = _ => throw new InvalidOperationException("close boom");
            host.PaneCleanupFailureForTest = _ => throw new InvalidOperationException("close boom");

            shell.CloseActiveViewCommand.Execute(null);
            Pump();

            vm.StatusMessage.Should().Contain("关闭视图失败");
            var anchorable = FindAnchorable(shell.MainDock, "traceviewer");
            anchorable.Content.Should().BeOfType<TraceViewerView>();
            vm.TraceViewer.Should().NotBeNull("内容仍保留时 VM 不得被释放");
        }
        finally { shell.Close(); }
    });
}
```

（`CloseActiveViewCommand` 的可执行性依赖 `ActiveViewInstanceId`，`ShowTraceViewerCommand` 激活后已设置。）

三个关闭入口的 false 分支分别钉住：

```csharp
[Fact]
public void Close_False_Does_Not_Run_Success_Path()
{
    RunSta(() =>
    {
        var shell = NewShellWithRealTraceViewer(NewStore());
        try
        {
            ShowShell(shell);
            var vm = (AppShellViewModel)shell.DataContext;

            // 1) 关闭当前视图：失败时不得清骨架/写成功镜像，只写状态栏。
            vm.ShowTraceViewerCommand.Execute(null);
            Pump();
            var host = (AvalonDockWorkspaceHost)shell.DockHost!;
            host.DetachContentFailureForTest = _ => throw new InvalidOperationException("boom");
            shell.CloseActiveViewCommand.Execute(null);
            Pump();
            vm.StatusMessage.Should().Contain("关闭视图失败");
            vm.TraceViewer.Should().NotBeNull();

            // 2) 浮动窗 X：同一失败路径走 RaiseFloatingCloseForTest，仍不得释放 VM。
            shell.RaiseFloatingCloseForTest("traceviewer");
            Pump();
            vm.StatusMessage.Should().Contain("关闭浮动视图失败");
            vm.TraceViewer.Should().NotBeNull();

            // 3) 移除 Trace 实例：Close 失败时不得清 ActiveTraceInstanceId。
            var activeTraceId = "trace";
            var traceVm = (TraceViewModel)shell.DockHost!.GetViewModel(activeTraceId);
            shell.SetActiveTraceInstanceForTest(activeTraceId, traceVm);
            host.DetachContentFailureForTest = _ => throw new InvalidOperationException("boom");
            shell.RemoveActiveTraceInstance();
            Pump();
            vm.ActiveTraceInstanceId.Should().Be(activeTraceId,
                "关闭失败不是成功移除，不得清空活动实例");
            vm.StatusMessage.Should().Contain("移除追踪实例失败");
        }
        finally { shell.Close(); }
    });
}
```

- [ ] **Step 4: 保存会话真实壳用例**

```csharp
[Fact]
public void TraceViewer_SaveSession_Uses_The_Materialized_View_Vm()
{
    RunSta(() =>
    {
        var savePath = Path.Combine(Path.GetTempPath(), $"tv-save-{Guid.NewGuid():N}.tmtrace");
        var dialogs = Substitute.For<IFileDialogService>();
        dialogs.ShowSaveDialog(default!, default, default).ReturnsForAnyArgs(savePath);
        var shell = NewShellWithRealTraceViewer(NewStore(), dialogs);
        var shellVm = (AppShellViewModel)shell.DataContext;
        try
        {
            ShowShell(shell);
            shellVm.ShowTraceViewerCommand.Execute(null);
            Pump();

            var save = shellVm.SaveSessionCommand.ExecuteAsync(null);
            var frame = new DispatcherFrame();
            save.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            save.GetAwaiter().GetResult();

            File.Exists(savePath).Should().BeTrue("视图已物化时保存必须写出 .tmtrace");
        }
        finally
        {
            shell.Close();
            try { File.Delete(savePath); } catch { }
        }
    });
}
```

`TraceViewer_SaveSession_Without_Vm_Does_Not_Show_Dialog` 已在 Task 1 覆盖 VM 级提示；此处补真实壳的 `DidNotReceive` 版本可并入 Task 1。

- [ ] **Step 5: 运行定向测试**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellDockShellTests|FullyQualifiedName~WorkspaceViewControllerTests"`
Expected: PASS。若有失败，先修实现，不得删断言或降级为假宿主。

- [ ] **Step 6: 反向验证（人工变异，逐条执行并记录）**

按 spec §4.3 执行，每条：改坏 → 跑对应过滤 → 确认红 → 还原 → 确认绿。至少完成：

1. `ShowTraceViewer` 退回 `WindowHostService` → `ShowTraceViewerCommand_Activates...` 红。
2. `traceviewer` 注册为 `Docked` → `Build_Does_Not_Preopen_Floating_Views` 红。
3. 关闭策略改成 `Hide` → `TraceViewer_Closes_By_Removing...` 红。
4. Remove 只清字段不 Dispose → `TraceViewer_Remove_Disposes...` 红。
5. 视图移除不退订 Series → `TraceViewer_Remove_Unsubscribes...` 红。
6. 恢复先按 `SelectedMainTabIndex` 激活 → 活动 anchor 用例红。
7. `ResolveDataSource` 返回 Realtime → 顶部「离线只读」用例红。
8. XAML 保留 `AncestorType=Window` → 结构断言红。
9. `AppShell.Dispose` 不释放 VM → Dispose 用例红。
10. `Host.Close` 在 `finally` 删附件 → 两条 host 失败用例分别红。
11. 结构化 Close 失败但调用方静默 → 关闭上报用例红。
12. Failed 且内容存活仍替换占位 → 占位守卫用例红。
13. Remove 不清理 `_fillEngine` → 填充中 Remove 用例红。
14. 保存先弹框后校验 → `SaveSessionAsync_WithoutTraceViewer...` 红。

把每条的红/绿结果写入实施台账。

- [ ] **Step 7: 写实施台账**

创建 `.superpowers/sdd/2026-12-03-workspace-traceviewer/10-implementation.md`，包含：

- 落地项表（目录注册、视图迁移、壳状态、宿主两态、恢复循环、基线）。
- 测试统计与过滤命令。
- 已知缺口：浮动几何不持久化；上次仅浮动的 `traceviewer` 重启后不自动打开；§4.4 人工验收清单（7 项）。
- 反向验证结果表。

- [ ] **Step 8: 提交（需用户明确授权）**

```bash
git add tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceViewControllerTests.cs \
        .superpowers/sdd/2026-12-03-workspace-traceviewer/10-implementation.md
git commit -m "test(traceviewer): cover lifecycle, failure retention and save flow"
```

---

## Self-Review

**Spec coverage:**

- §2.1 注册项/工厂/标题：Task 2 + Task 3。
- §2.2 VM 生命周期（创建/移动/隐藏/移除/物化失败/重开/退出）：Task 1 + Task 3 + Task 6 + Task 7 + Task 10。
- §2.3 关闭策略：Task 2。
- §2.4 保存会话：Task 1 + Task 10。
- §2.5 启动恢复：Task 8。
- §2.6 旧窗口入口退役：Task 7 + Task 9。
- §2.7 入口基线：Task 9。
- §3.1–3.3 行为与窗口专属替换：Task 3 + Task 7。
- §3.4 错误/占位：Task 6 + Task 7。
- §4.2 测试表：Task 1–10 覆盖。逐项对应：
  - 目录/布局/基线：Task 2 + Task 9（含 `TraceViewer_Reports_OfflineReadOnly_At_The_Top`、`Pending_Entries_Are_Empty`）。
  - 生命周期/失败：Task 3 + Task 6 + Task 7 + Task 10（含 `TraceViewer_Remove_Disposes...`、`Materialization_Failure_Disposes...`、`Close_False_Does_Not_Run_Success_Path`、`TraceViewer_Double_Failure_Keeps_Real_Content`）。
  - 保存：Task 1（未物化、对话框期间移除、快照期间 Dispose）+ Task 10（真实壳保存）。
  - 恢复：Task 8（活动 anchor、Failed 候选、Activate 抛错、不可恢复骨架回退）。
  - 回调清理：Task 4（填充 refresh、NM 直接/排队分支）+ Task 10（真实壳填充中 Remove、拟合排队回调）。
  - AI 宿主：Task 7 + Task 10（stale Dispose、重开新 VM）。
- §4.3 反向验证：Task 10 Step 6。
- §4.4 人工验收：Task 10 Step 7 台账。
- §5 验收边界：Global Constraints + 台账已知缺口。

**Placeholder scan:** 无 TBD/TODO；所有代码步骤均给出具体片段或明确替换目标。

**Type consistency:** `WorkspaceDockCloseResult`、`FailureLeavesContentAttached`、`TraceViewerUsable`、`CreateTraceViewerViewModel`、`DisposeCurrentTraceViewer`、`UpdateTraceViewerState` 在各 Task 中使用一致；`Close` 返回类型在 Task 5 统一后，Task 6/7 沿用。
