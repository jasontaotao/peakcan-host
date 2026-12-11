# UDS 离线日志工作区资源捕获与恢复（9e）实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 让 UDS 离线日志成为工作区资源：保存时登记文件与绑定（指纹身份），恢复时按指纹定位、还原分析配置并自动重新分析出报告；失败可见，不误报、不静默。

**Architecture:** 复用 9b 的 live source 投影与恢复管线。新增一个窄接口把 VM 的已完成报告投影成 `WorkspaceLiveSource`；新增 `uds.logAnalysis` 视图状态编解码器保存文件与 `report.Address`；`WorkspaceRecoveryHost` 增加 UdsOffline 候选与 staging 分支；VM 新增 `RestoreFromWorkspace`，在状态应用（恢复提交之后）按需触发一次分析。

**Tech Stack:** .NET 10 / C# / WPF / CommunityToolkit.Mvvm / xUnit + FluentAssertions + NSubstitute。

**Spec:** `docs/superpowers/specs/2026-12-06-workspace-uds-offline-resource-design.md`（已批准 2026-12-06）。

## Global Constraints

- 只跑定向测试，不跑全量；统一命令：
  `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~<类名>" --nologo`
  测试不得弹真实对话框、不得打开可见窗口。
- **不 commit / 不 push 到 `main`。** 任务级 commit 只允许发生在隔离 worktree 的 feature 分支上；合并与推送必须等用户明确指示。
- 禁止静默降级：异常要么处理并给用户可见出口，要么结构化上报；不得 `catch { }` 后继续。
- 不持久化 `sharedEvidence`、不实现 `TransactionIndex` 重绑定（9f）；不改 `.tmtrace` 格式。
- 中文注释用于业务语义；英文注释用于技术 API / 协议字段。
- 提交信息用 `feat(workspace): ...` / `test(workspace): ...` / `fix(workspace): ...`。
- 反向验证一行只注入一个生产破坏，RED 必须来自行为断言；改完必须恢复原代码并复跑确认 GREEN。

## Review Focus

| # | 高风险输入/条件 | 合理预期 | 钉住它的测试 |
|---|---|---|---|
| 1 | 用户分析完修改了输入框但没有重新分析 | 保存的配置仍来自报告冻结地址，不来自输入框 | `ViewState_Captures_Report_Address_Not_Input_Boxes` |
| 2 | 日志文件被移动/改名，或内容变化 | 按指纹定位；内容变化必须走决策，不得静默按新内容分析 | `Inspect_Creates_UdsOffline_Candidates_By_Fingerprint` / `Changed_Resource_Requires_Decision_And_Does_Not_Auto_Analyze` |
| 3 | 恢复时日志很大（接近 200MB） | 启动不被分析阻塞；分析失败写进页面状态 | `RestoreFromWorkspace_Writes_File_And_Address_And_Analyzes_Once` / `RestoreFromWorkspace_Unexpected_Exception_Is_Written_To_Status` |
| 4 | 同一 VM 已有报告或正在分析 | 不重复分析、不取消进行中的分析 | `RestoreFromWorkspace_Does_Not_Reanalyze_When_Report_SourceId_Matches` / `..._While_Busy_Returns_Null` |
| 5 | 多个 `uds.logAnalysis` 视图实例共享同一 VM | 后应用者生效，同一状态不重复分析（已知边界） | `Apply_Twice_Does_Not_Start_Second_Analysis` |

## File Structure

**新增：**

- `src/PeakCan.Host.App/Workspace/Recovery/IUdsOfflineLiveSourceProvider.cs` — VM → live source 的窄接口。
- `src/PeakCan.Host.App/Workspace/Layout/UdsLogAnalysisWorkspaceCodec.cs` — `uds.logAnalysis` 视图状态编解码器。
- `tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsLogAnalysisRestoreTests.cs`
- `tests/PeakCan.Host.App.Tests/Workspace/UdsLogAnalysisWorkspaceCodecTests.cs`

**修改（生产）：**

- `src/PeakCan.Host.App/ViewModels/Uds/UdsLogAnalysisViewModel.cs` — 实现 provider；新增 `RestoreFromWorkspace` 与 `PendingRestoreAnalysis`。
- `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceRecoveryHost.cs` — 构造新增 provider；捕获追加；候选与 staging 增加 UdsOffline。
- `src/PeakCan.Host.App/Composition/AppHostBuilder/AppServicesFlow.cs` — 恢复宿主注入 provider。
- `src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs` — 注册 codec。

**修改（测试）：**

- `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStagingTests.cs` — 捕获与 staging 用例。
- `tests/PeakCan.Host.App.Tests/Composition/AppHostBuilderTests.cs` — 组合根断言。

---

### Task 1: VM 恢复入口（RestoreFromWorkspace）

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/UdsLogAnalysisViewModel.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsLogAnalysisRestoreTests.cs`

**Interfaces:**
- Consumes: 既有 `AnalyzeAsync(CancellationToken = default)`、`Report`、`IsBusy`、`FilePath`、五个地址输入。
- Produces:
  - `internal Task? RestoreFromWorkspace(string filePath, UdsOfflineAddress address, string sourceFingerprint)`
  - `internal Task? PendingRestoreAnalysis { get; }`（测试等待用；生产调用方丢弃返回值）

- [ ] **Step 1: 写失败测试**

新文件 `tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsLogAnalysisRestoreTests.cs`：

```csharp
using System.IO;
using FluentAssertions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Analysis.Uds;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Uds.Database;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

/// <summary>
/// 9e：恢复入口只负责「写输入 → 按需分析一次」，不阻塞调用方、不重复分析、
/// 不把异常抛回布局应用。
/// </summary>
public sealed class UdsLogAnalysisRestoreTests
{
    private static readonly ReplayFrame[] Frames =
    [
        new(0, 0x7E0, 0x02, [0x10, 0x01], FrameFlags.None, IsExtended: false, Channel: 1, IsTransmit: null),
        new(0, 0x7E8, 0x06, [0x50, 0x01, 0x00, 0x32, 0x01, 0xF4], FrameFlags.None,
            IsExtended: false, Channel: 1, IsTransmit: null),
    ];

    private static readonly UdsOfflineAddress Address = new(1, 0x7E0, 0x7E8, false);

    /// <summary>恢复分析要求文件存在；测试用真实临时文件，不用假路径。</summary>
    private static string ExistingFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"uds-restore-{Guid.NewGuid():N}.asc");
        File.WriteAllText(path, "header");
        return path;
    }

    private static UdsLogAnalysisViewModel NewVm(IUdsOfflineTraceLoader loader)
        => new(
            loader,
            new UdsOfflineAnalyzer(),
            AppShellViewModelTests.NewAiConversationVm(),
            Substitute.For<IFileDialogService>(),
            Substitute.For<IUdsExportPrompt>(),
            new DidDatabase(userJsonPath: null),
            new RoutineDatabase(userJsonPath: null),
            new OdxImportViewModel(Substitute.For<IOdxImportService>()));

    private sealed class CountingLoader(string fingerprint, Exception? failure = null)
        : IUdsOfflineTraceLoader
    {
        public int Calls { get; private set; }

        public Task<UdsOfflineTraceLoadResult> LoadAsync(string path, CancellationToken ct = default)
        {
            Calls++;
            return failure is null
                ? Task.FromResult(new UdsOfflineTraceLoadResult(Frames, "ASC", fingerprint))
                : Task.FromException<UdsOfflineTraceLoadResult>(failure);
        }
    }

    [Fact]
    public async Task RestoreFromWorkspace_Writes_File_And_Address_And_Analyzes_Once()
    {
        var loader = new CountingLoader(UdsOfflineFixtures.FingerprintA);
        var vm = NewVm(loader);
        var file = ExistingFile();

        var task = vm.RestoreFromWorkspace(file, Address, UdsOfflineFixtures.FingerprintA);
        task.Should().NotBeNull();
        vm.IsBusy.Should().BeTrue("方法同步返回，分析在后台进行——不得阻塞调用方");
        await task!;

        vm.FilePath.Should().Be(file);
        vm.ChannelText.Should().Be("1");
        vm.RequestIdText.Should().Be("7E0");
        vm.ResponseIdText.Should().Be("7E8");
        vm.FunctionalIdText.Should().BeEmpty();
        vm.IsExtended.Should().BeFalse();
        vm.Report.Should().NotBeNull();
        vm.Report!.SourceId.Should().Be(UdsOfflineFixtures.FingerprintA);
        loader.Calls.Should().Be(1);
    }

    [Fact]
    public void RestoreFromWorkspace_Does_Not_Reanalyze_When_Report_SourceId_Matches()
    {
        var loader = new CountingLoader(UdsOfflineFixtures.FingerprintA);
        var vm = NewVm(loader);
        var file = ExistingFile();
        vm.Report = UdsOfflineFixtures.Report() with
        {
            SourceId = UdsOfflineFixtures.FingerprintA,
            SourcePath = file,
        };

        var task = vm.RestoreFromWorkspace(file, Address, UdsOfflineFixtures.FingerprintA);

        task.Should().BeNull("同一份文件已经分析过，恢复不得重跑");
        loader.Calls.Should().Be(0);
        vm.Report.Should().NotBeNull("已有报告必须原样保留");
    }

    [Fact]
    public void RestoreFromWorkspace_While_Busy_Returns_Null_And_Does_Not_Start_Second_Analysis()
    {
        var loader = new CountingLoader(UdsOfflineFixtures.FingerprintA);
        var vm = NewVm(loader);
        vm.IsBusy = true;

        var task = vm.RestoreFromWorkspace(ExistingFile(), Address, UdsOfflineFixtures.FingerprintA);

        task.Should().BeNull("分析进行中不得排队/取消/并发再跑一次");
        loader.Calls.Should().Be(0);
    }

    [Fact]
    public void RestoreFromWorkspace_Missing_File_Does_Not_Analyze()
    {
        var loader = new CountingLoader(UdsOfflineFixtures.FingerprintA);
        var vm = NewVm(loader);
        var missing = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.asc");

        var task = vm.RestoreFromWorkspace(missing, Address, UdsOfflineFixtures.FingerprintA);

        task.Should().BeNull();
        loader.Calls.Should().Be(0, "文件缺失时不得发起分析");
        vm.Status.Should().StartWith("文件缺失：");
    }

    [Fact]
    public async Task RestoreFromWorkspace_Load_Failure_Is_Written_To_Status()
    {
        var loader = new CountingLoader(
            UdsOfflineFixtures.FingerprintA, new UdsOfflineLoadException("fixture: unreadable"));
        var vm = NewVm(loader);

        var task = vm.RestoreFromWorkspace(ExistingFile(), Address, UdsOfflineFixtures.FingerprintA);
        await task!;

        vm.Status.Should().StartWith("读取失败：");
        vm.Report.Should().BeNull();
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task RestoreFromWorkspace_Unexpected_Exception_Is_Written_To_Status()
    {
        var loader = new CountingLoader(
            UdsOfflineFixtures.FingerprintA, new InvalidOperationException("boom"));
        var vm = NewVm(loader);

        var task = vm.RestoreFromWorkspace(ExistingFile(), Address, UdsOfflineFixtures.FingerprintA);
        var act = async () => await task!;

        await act.Should().NotThrowAsync("恢复失败不得把异常抛回布局应用");
        vm.Status.Should().StartWith("恢复分析失败：");
        vm.Status.Should().Contain("boom");
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task RestoreFromWorkspace_Called_Twice_With_Same_Fingerprint_Analyzes_Once()
    {
        var loader = new CountingLoader(UdsOfflineFixtures.FingerprintA);
        var vm = NewVm(loader);
        var file = ExistingFile();

        await vm.RestoreFromWorkspace(file, Address, UdsOfflineFixtures.FingerprintA)!;
        var second = vm.RestoreFromWorkspace(file, Address, UdsOfflineFixtures.FingerprintA);

        second.Should().BeNull();
        loader.Calls.Should().Be(1, "第二次 Apply 时报告指纹已匹配，必须幂等");
    }
}
```

- [ ] **Step 2: 跑测试确认 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsLogAnalysisRestoreTests" --nologo`
Expected: 编译失败（`RestoreFromWorkspace` 不存在）。这是预期的 RED。

- [ ] **Step 3: 实现**

在 `UdsLogAnalysisViewModel` 中加入（放在 `AnalyzeAsync` 之前）：

```csharp
    /// <summary>
    /// 9e：从工作区视图状态恢复文件与分析配置，并按需重新分析一次。
    /// <para>
    /// <b>同步返回、不等待分析完成</b>：调用点是布局状态应用（恢复提交之后），
    /// 200MB 日志的分析不能阻塞启动。返回的 Task 仅供测试等待，生产调用方丢弃。
    /// </para>
    /// <para>
    /// <b>不重复分析：</b>报告指纹已匹配（同一份文件已分析）或正在分析时返回 null。
    /// </para>
    /// </summary>
    internal Task? RestoreFromWorkspace(
        string filePath, UdsOfflineAddress address, string sourceFingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(address);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFingerprint);

        FilePath = filePath;
        ChannelText = address.Channel.ToString(CultureInfo.InvariantCulture);
        RequestIdText = address.RequestId.ToString("X3", CultureInfo.InvariantCulture);
        ResponseIdText = address.ResponseId.ToString("X3", CultureInfo.InvariantCulture);
        FunctionalIdText = address.FunctionalId is { } functional
            ? functional.ToString("X3", CultureInfo.InvariantCulture)
            : "";
        IsExtended = address.IsExtended;

        if (!File.Exists(filePath))
        {
            // 协议：文件缺失只保留路径与可见状态，不发起分析。
            Status = "文件缺失：" + filePath + "，未重新分析";
            return null;
        }

        if (IsBusy) return null;
        if (string.Equals(Report?.SourceId, sourceFingerprint, StringComparison.Ordinal)) return null;

        PendingRestoreAnalysis = RunRestoreAnalysisAsync();
        return PendingRestoreAnalysis;
    }

    /// <summary>测试探针：最近一次恢复分析任务；未发起时为 null。</summary>
    internal Task? PendingRestoreAnalysis { get; private set; }

    /// <summary>
    /// AnalyzeAsync 只把「加载失败/格式错误/取消」写成 Status；分析器抛出的其它异常
    /// 会向外冒。恢复路径调用方在布局应用里，必须在这里兜住并落成用户可见文案。
    /// </summary>
    private async Task RunRestoreAnalysisAsync()
    {
        try
        {
            await AnalyzeAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Status = "恢复分析失败：" + ex.Message;
        }
    }
```

`UdsLogAnalysisViewModel` 文件顶部需要 `using System.Globalization;`（若尚无）与 `using PeakCan.Host.Core.Analysis.Uds;`（`UdsOfflineAddress` 所在命名空间；若已通过其它 using 可见则跳过）。

- [ ] **Step 4: 跑测试确认 GREEN**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsLogAnalysisRestoreTests" --nologo`
Expected: 7/7 PASS。

- [ ] **Step 5: 反向验证 R8**

把 `RunRestoreAnalysisAsync` 的 `catch` 内容改为 `catch (Exception) { }`（吞掉）。
Run 同一过滤器 → `RestoreFromWorkspace_Unexpected_Exception_Is_Written_To_Status` 变红。
恢复原代码并复跑 → 7/7 GREEN。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/ViewModels/Uds/UdsLogAnalysisViewModel.cs tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsLogAnalysisRestoreTests.cs
git commit -m "feat(workspace): restore uds offline analysis from workspace state"
```

---

### Task 2: `uds.logAnalysis` 视图状态编解码器

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Layout/UdsLogAnalysisWorkspaceCodec.cs`
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs:116-122`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/UdsLogAnalysisWorkspaceCodecTests.cs`

**Interfaces:**
- Consumes: Task 1 的 `RestoreFromWorkspace` / `PendingRestoreAnalysis`；`WorkspaceFingerprint.IsValid`。
- Produces: `UdsLogAnalysisWorkspaceCodec(Func<UdsLogAnalysisViewModel?> vmProvider, ILogger<UdsLogAnalysisWorkspaceCodec> logger)`，注册 typeId `"uds.logAnalysis"`。

- [ ] **Step 1: 写失败测试**

新文件 `tests/PeakCan.Host.App.Tests/Workspace/UdsLogAnalysisWorkspaceCodecTests.cs`：

```csharp
using System.IO;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.Core.Analysis.Uds;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Uds.Database;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class UdsLogAnalysisWorkspaceCodecTests
{
    private static readonly ReplayFrame[] Frames =
    [
        new(0, 0x7E0, 0x02, [0x10, 0x01], FrameFlags.None, IsExtended: false, Channel: 1, IsTransmit: null),
        new(0, 0x7E8, 0x06, [0x50, 0x01, 0x00, 0x32, 0x01, 0xF4], FrameFlags.None,
            IsExtended: false, Channel: 1, IsTransmit: null),
    ];

    private sealed class StubLoader : IUdsOfflineTraceLoader
    {
        public Task<UdsOfflineTraceLoadResult> LoadAsync(string path, CancellationToken ct = default)
            => Task.FromResult(new UdsOfflineTraceLoadResult(
                Frames, "ASC", UdsOfflineFixtures.FingerprintA));
    }

    private static UdsLogAnalysisViewModel NewVm()
        => new(
            new StubLoader(),
            new UdsOfflineAnalyzer(),
            AppShellViewModelTests.NewAiConversationVm(),
            Substitute.For<IFileDialogService>(),
            Substitute.For<IUdsExportPrompt>(),
            new DidDatabase(userJsonPath: null),
            new RoutineDatabase(userJsonPath: null),
            new OdxImportViewModel(Substitute.For<IOdxImportService>()));

    private static UdsLogAnalysisWorkspaceCodec NewCodec(UdsLogAnalysisViewModel vm)
        => new(() => vm, NullLogger<UdsLogAnalysisWorkspaceCodec>.Instance);

    /// <summary>Apply 会触发恢复分析，文件必须真实存在。</summary>
    private static string ExistingFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"uds-codec-{Guid.NewGuid():N}.asc");
        File.WriteAllText(path, "header");
        return path;
    }

    [Fact]
    public async Task ViewState_Captures_Report_Address_Not_Input_Boxes()
    {
        var vm = NewVm();
        vm.FilePath = "C:\\logs\\a.asc";
        vm.ChannelText = "1";
        await vm.AnalyzeAsync();
        vm.Report.Should().NotBeNull("前提：分析成功并提交报告");
        // 分析完成后用户改了输入框但没有重新分析：state 必须仍取报告地址。
        vm.ChannelText = "9";
        vm.RequestIdText = "123";
        vm.ResponseIdText = "456";

        var state = NewCodec(vm).Capture("uds.logAnalysis", new JsonObject(), WorkspaceViewStateContext.Empty);
        var config = state["udsOffline"]!.AsObject();

        config["channel"]!.GetValue<long>().Should().Be(1L);
        config["requestId"]!.GetValue<long>().Should().Be(0x7E0L);
        config["responseId"]!.GetValue<long>().Should().Be(0x7E8L);
        config["sourceFingerprint"]!.GetValue<string>().Should().Be(vm.Report!.SourceId);
        config["filePath"]!.GetValue<string>().Should().Be(vm.Report.SourcePath);
    }

    [Fact]
    public void ViewState_Capture_Removes_Config_When_Report_Is_Null()
    {
        var vm = NewVm();
        var original = new JsonObject
        {
            ["udsOffline"] = new JsonObject { ["filePath"] = "old.asc" },
            ["futureField"] = "keep",
        };

        var state = NewCodec(vm).Capture("uds.logAnalysis", original, WorkspaceViewStateContext.Empty);

        state.AsObject().ContainsKey("udsOffline").Should().BeFalse("没有报告就不写半份配置");
        state["futureField"]!.GetValue<string>().Should().Be("keep", "未知字段必须保留");
    }

    [Fact]
    public async Task ViewState_Apply_Restores_File_And_Address_And_Analyzes()
    {
        var vm = NewVm();
        var file = ExistingFile();
        var state = new JsonObject
        {
            ["udsOffline"] = new JsonObject
            {
                ["filePath"] = file,
                ["sourceFingerprint"] = UdsOfflineFixtures.FingerprintA,
                ["channel"] = 1L,
                ["requestId"] = 0x7E0L,
                ["responseId"] = 0x7E8L,
                ["isExtended"] = false,
                ["functionalId"] = null,
            },
        };

        NewCodec(vm).Apply("uds.logAnalysis", state, WorkspaceViewStateContext.Empty);
        await vm.PendingRestoreAnalysis!;

        vm.FilePath.Should().Be(file);
        vm.ChannelText.Should().Be("1");
        vm.RequestIdText.Should().Be("7E0");
        vm.ResponseIdText.Should().Be("7E8");
        vm.FunctionalIdText.Should().BeEmpty();
        vm.IsExtended.Should().BeFalse();
        vm.Report.Should().NotBeNull();
    }

    [Fact]
    public void ViewState_Apply_Rejects_Invalid_Config()
    {
        var vm = NewVm();
        var state = new JsonObject
        {
            ["udsOffline"] = new JsonObject
            {
                ["filePath"] = "",
                ["sourceFingerprint"] = "not-a-fingerprint",
            },
        };

        var act = () => NewCodec(vm).Apply(
            "uds.logAnalysis", state, WorkspaceViewStateContext.Empty);

        act.Should().Throw<Exception>("非法配置必须让协调器记为失败视图，不能静默忽略");
    }

    [Fact]
    public async Task Apply_Twice_Does_Not_Start_Second_Analysis()
    {
        var vm = NewVm();
        var file = ExistingFile();
        var codec = NewCodec(vm);
        var state = new JsonObject
        {
            ["udsOffline"] = new JsonObject
            {
                ["filePath"] = file,
                ["sourceFingerprint"] = UdsOfflineFixtures.FingerprintA,
                ["channel"] = 1L,
                ["requestId"] = 0x7E0L,
                ["responseId"] = 0x7E8L,
                ["isExtended"] = false,
            },
        };

        codec.Apply("uds.logAnalysis", state, WorkspaceViewStateContext.Empty);
        var first = vm.PendingRestoreAnalysis;
        await first!;

        codec.Apply("uds.logAnalysis", state.DeepClone(), WorkspaceViewStateContext.Empty);

        vm.PendingRestoreAnalysis.Should().BeSameAs(first,
            "同一状态重复应用时报告指纹已匹配，不得再起一次分析");
    }
}
```

- [ ] **Step 2: 跑测试确认 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsLogAnalysisWorkspaceCodecTests" --nologo`
Expected: 编译失败（codec 类型不存在）。

- [ ] **Step 3: 实现 codec**

新文件 `src/PeakCan.Host.App/Workspace/Layout/UdsLogAnalysisWorkspaceCodec.cs`：

```csharp
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.Core.Analysis.Uds;

namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>
/// 9e：uds.logAnalysis 的视图状态。只保存文件与分析配置；
/// 选中事务与共享证据属于 9f，不在这里。
/// </summary>
public sealed class UdsLogAnalysisWorkspaceCodec(
    Func<UdsLogAnalysisViewModel?> vmProvider,
    ILogger<UdsLogAnalysisWorkspaceCodec> logger) : IWorkspaceViewStateCodec
{
    private const string ConfigKey = "udsOffline";

    private readonly Func<UdsLogAnalysisViewModel?> _vmProvider =
        vmProvider ?? throw new ArgumentNullException(nameof(vmProvider));
    private readonly ILogger<UdsLogAnalysisWorkspaceCodec> _logger =
        logger ?? throw new ArgumentNullException(nameof(logger));

    public JsonNode Capture(
        string instanceId, JsonNode originalState, WorkspaceViewStateContext context)
    {
        var state = (JsonObject)originalState.DeepClone();
        var vm = _vmProvider();
        if (vm?.Report is not { } report || string.IsNullOrWhiteSpace(report.SourcePath))
        {
            // 没有报告就没有可恢复的配置：清掉旧配置，未知字段保留。
            state.Remove(ConfigKey);
            return state;
        }

        // **只信报告冻结的地址**：用户可能改了输入框但没重新分析。
        // 数值统一存 long：JSON 解析回来时 GetValue<long> 对整数节点稳定。
        var config = new JsonObject
        {
            ["filePath"] = report.SourcePath,
            ["sourceFingerprint"] = report.SourceId,
            ["channel"] = (long)report.Address.Channel,
            ["requestId"] = (long)report.Address.RequestId,
            ["responseId"] = (long)report.Address.ResponseId,
            ["isExtended"] = report.Address.IsExtended,
        };
        if (report.Address.FunctionalId is { } functional)
            config["functionalId"] = (long)functional;
        state[ConfigKey] = config;
        return state;
    }

    public void Apply(string instanceId, JsonNode state, WorkspaceViewStateContext context)
    {
        if (state is not JsonObject obj
            || !obj.TryGetPropertyValue(ConfigKey, out var node)
            || node is not JsonObject config)
        {
            return;
        }

        var vm = _vmProvider() ?? throw new InvalidOperationException(
            $"uds.logAnalysis codec apply: VM 未物化 ({instanceId})");

        var filePath = config["filePath"]?.GetValue<string>() ?? "";
        var fingerprint = config["sourceFingerprint"]?.GetValue<string>() ?? "";
        if (string.IsNullOrWhiteSpace(filePath))
            throw new InvalidDataException("uds.logAnalysis 状态缺少 filePath");
        if (!WorkspaceFingerprint.IsValid(fingerprint))
            throw new InvalidDataException(
                "uds.logAnalysis 状态的 sourceFingerprint 不是合法指纹");

        var address = new UdsOfflineAddress(
            (ushort)config["channel"]!.GetValue<long>(),
            (uint)config["requestId"]!.GetValue<long>(),
            (uint)config["responseId"]!.GetValue<long>(),
            config["isExtended"]!.GetValue<bool>(),
            config["functionalId"] is JsonValue f ? (uint)f.GetValue<long>() : null);

        _logger.LogInformation(
            "uds.logAnalysis restore ({InstanceId}): {Path}", instanceId, filePath);

        // 同步发起、不等待：调用点在布局状态应用里，200MB 日志不能阻塞启动。
        _ = vm.RestoreFromWorkspace(filePath, address, fingerprint);
    }

    public JsonNode RemapPersistedSourceIds(
        JsonNode state, IReadOnlyDictionary<string, string> persistedSourceIdRemap)
        => state.DeepClone();
}
```

在 `WindowAndHostedServicesFlow.cs` 的 `viewStateCodecs.Register("traceviewer", ...)` 之后追加：

```csharp
            viewStateCodecs.Register("uds.logAnalysis", new UdsLogAnalysisWorkspaceCodec(
                () => (shell.DataContext as AppShellViewModel)?.Uds?.LogAnalysis,
                sp.GetRequiredService<
                    Microsoft.Extensions.Logging.ILogger<UdsLogAnalysisWorkspaceCodec>>()));
```

> **执行中修正（评审 R2-1）**：上面的 `Apply` 参考代码直接用 `(ushort)` / `(uint)` 强转，会静默截断越界数值，违反 spec §3.2「数值越界时不应用并抛给调用方」。实现必须对 `channel`（`ushort`）、`requestId` / `responseId` / `functionalId`（`uint`）做范围校验，越界抛 `InvalidDataException`，并补对应测试。

- [ ] **Step 4: 跑测试确认 GREEN**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsLogAnalysisWorkspaceCodecTests" --nologo`
Expected: 5/5 PASS。

- [ ] **Step 5: 反向验证 R3 / R6**

R3：把 `Capture` 里的 `report.Address.Channel` 改成读取 `vm.ChannelText` 并解析 —— `ViewState_Captures_Report_Address_Not_Input_Boxes` 必须变红；恢复后复跑全绿。
R6：把 `Apply` 里对 `RestoreFromWorkspace` 的调用删掉 —— `ViewState_Apply_Restores_File_And_Address_And_Analyzes` 必须变红；恢复后复跑全绿。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/UdsLogAnalysisWorkspaceCodec.cs src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs tests/PeakCan.Host.App.Tests/Workspace/UdsLogAnalysisWorkspaceCodecTests.cs
git commit -m "feat(workspace): persist uds offline analysis config in view state"
```

---

### Task 3: 捕获 UDS 离线 live 源

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Recovery/IUdsOfflineLiveSourceProvider.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/UdsLogAnalysisViewModel.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceRecoveryHost.cs:41-82, 478-507`
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/AppServicesFlow.cs:214-223`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStagingTests.cs`

**Interfaces:**
- Consumes: `WorkspaceLiveSource(WorkspaceSourceDomain, string ViewInstance, string RuntimeSourceId, string? BundleSourceId, string? Fingerprint, int Index, string? DisplayName, string? SignalKey, string? Path, string? ResourceId = null)`。
- Produces: `IUdsOfflineLiveSourceProvider.CreateLiveSource() -> WorkspaceLiveSource?`；`WorkspaceRecoveryHost(..., IUdsOfflineLiveSourceProvider? udsOffline = null)`。

- [ ] **Step 1: 写失败测试**

在 `WorkspaceStagingTests.cs` 加（类内）：

```csharp
    private sealed class StubUdsProvider(WorkspaceLiveSource? source)
        : IUdsOfflineLiveSourceProvider
    {
        public WorkspaceLiveSource? CreateLiveSource() => source;
    }

    [Fact]
    public async Task Capture_Live_Sources_Includes_Uds_Offline_Source()
    {
        var (service, library, _) = MakeService();
        var source = new WorkspaceLiveSource(
            WorkspaceSourceDomain.UdsOffline, "uds.logAnalysis",
            UdsOfflineFixtures.FingerprintA, null, UdsOfflineFixtures.FingerprintA,
            0, "a.asc", null, "C:\\logs\\a.asc");
        var host = new WorkspaceRecoveryHost(
            service, MakeReplay(), library, new Sha256WorkspaceContentHasher(),
            new StubUdsProvider(source));

        var captured = await host.CaptureLiveSourcesAsync(CancellationToken.None);

        captured.Should().ContainSingle(s => s.Domain == WorkspaceSourceDomain.UdsOffline)
            .Which.RuntimeSourceId.Should().Be(UdsOfflineFixtures.FingerprintA);
    }
```

> **执行中修正（评审 R3-1）**：上面的 stub 测试只覆盖 host 追加接线，看不到 VM 的 `CreateLiveSource`。另在 `UdsLogAnalysisRestoreTests.cs` 加 `Capture_Uses_Fingerprint_As_SourceId_Not_FileName` 直接断言 `CreateLiveSource`：`RuntimeSourceId` / `Fingerprint` 是指纹、`DisplayName` 是文件名；R1/R2 以该测试为准。

- [ ] **Step 2: 跑测试确认 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Capture_Live_Sources_Includes_Uds_Offline_Source" --nologo`
Expected: 编译失败（构造参数/接口不存在）。

- [ ] **Step 3: 实现**

新文件 `IUdsOfflineLiveSourceProvider.cs`：

```csharp
namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>
/// 9e：把已完成的 UDS 离线分析投影成工作区 live 源。
/// 没有可捕获报告时返回 null——不得用空路径/文件名伪造身份。
/// </summary>
public interface IUdsOfflineLiveSourceProvider
{
    WorkspaceLiveSource? CreateLiveSource();
}
```

`UdsLogAnalysisViewModel` 实现接口：

```csharp
public sealed partial class UdsLogAnalysisViewModel : ..., IUdsOfflineLiveSourceProvider
```

（按现有类声明补上接口；类已是 `partial`。）

```csharp
    /// <summary>
    /// 9e：报告就是可捕获的 live 源。身份用指纹，路径用报告冻结的绝对路径；
    /// 没有报告或路径为空时返回 null。
    /// </summary>
    public WorkspaceLiveSource? CreateLiveSource()
    {
        // 被取消的分析只有 partial 报告：不得登记为工作区资源（spec §1.2）。
        if (Report is not { IsPartial: false } report
            || string.IsNullOrWhiteSpace(report.SourcePath))
            return null;

        return new WorkspaceLiveSource(
            WorkspaceSourceDomain.UdsOffline,
            UdsOfflineEvidence.ViewInstanceId,
            report.SourceId,
            BundleSourceId: null,
            Fingerprint: report.SourceId,
            Index: 0,
            DisplayName: Path.GetFileName(report.SourcePath),
            SignalKey: null,
            Path: report.SourcePath);
    }
```

需要 `using PeakCan.Host.App.Workspace.Context;`（`UdsOfflineEvidence`）与 `using PeakCan.Host.App.Workspace.Recovery;`。

`WorkspaceRecoveryHost`：

```csharp
    private readonly IUdsOfflineLiveSourceProvider? _udsOffline;

    public WorkspaceRecoveryHost(
        ITraceSessionService trace, ReplayViewModel replay,
        TraceSessionLibrary library, IWorkspaceContentHasher hasher,
        IUdsOfflineLiveSourceProvider? udsOffline = null)
    {
        ...
        _udsOffline = udsOffline;
    }
```

`CaptureLiveSourcesAsync` 在 Replay 块之后：

```csharp
        if (_udsOffline?.CreateLiveSource() is { } udsSource)
            result.Add(udsSource);
```

`AppServicesFlow.cs` 的恢复宿主注册追加第五个参数：

```csharp
                sp.GetRequiredService<PeakCan.Host.App.ViewModels.Uds.UdsLogAnalysisViewModel>());
```

- [ ] **Step 4: 跑测试确认 GREEN**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Capture_Live_Sources_Includes_Uds_Offline_Source" --nologo`
Expected: 1/1 PASS；同时跑 `WorkspaceStagingTests` 全类确认既有用例不受影响。

- [ ] **Step 5: 反向验证 R1 / R2**

R1：把 `CreateLiveSource` 的 `RuntimeSourceId` / `Fingerprint` 改成 `Path.GetFileName(report.SourcePath)` —— 新增的捕获用例必须变红（`RuntimeSourceId` 不是 `sha256:` 指纹）。
R2：把 `CreateLiveSource` 改为恒返回 null —— 同一用例必须变红。
R3-2（评审补充）：从守卫中移除 `IsPartial: false` —— `CreateLiveSource_Returns_Null_For_Partial_Report` 必须变红（partial 报告不得成为资源）。
每次单独注入、恢复原代码并复跑 GREEN。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Recovery/IUdsOfflineLiveSourceProvider.cs src/PeakCan.Host.App/ViewModels/Uds/UdsLogAnalysisViewModel.cs src/PeakCan.Host.App/Workspace/Recovery/WorkspaceRecoveryHost.cs src/PeakCan.Host.App/Composition/AppHostBuilder/AppServicesFlow.cs tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStagingTests.cs
git commit -m "feat(workspace): capture uds offline logs as live workspace sources"
```

---

### Task 4: 恢复候选与 UdsOffline staging

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceRecoveryHost.cs:124-147, 344-413`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStagingTests.cs`

**Interfaces:**
- Consumes: `WorkspaceRestorePlan`（`WorkspaceResourceState.Ok/Changed`）、`WorkspaceDecisionSet`、`WorkspaceStagedSession.BindingRuntimeSourceIds`。
- Produces: 恢复后 `UdsOffline` 绑定的运行时 id = **实际文件指纹**。

- [ ] **Step 1: 写失败测试**

在 `WorkspaceStagingTests.cs` 加（复用本文件既有 `MakeService` / `MakeReplay` 与 `_dir`）：

```csharp
    [Fact]
    public async Task Inspect_Creates_UdsOffline_Candidates_By_Fingerprint()
    {
        var path = Path.Combine(_dir, "uds-offline.asc");
        File.WriteAllText(path, "header");
        var fingerprint = await new Sha256WorkspaceContentHasher().ComputeAsync(path);

        var parsed = new WorkspaceResourceParseResult(
            [new WorkspaceResourceEntry(
                "r1", WorkspaceResourceKind.Asc, "asc", Path.GetFileName(path), "relative",
                fingerprint, null, ["uds.logAnalysis"], new JsonObject())],
            [new WorkspaceSessionBinding(
                "r1", "uds.logAnalysis", WorkspaceSourceDomain.UdsOffline, "UdsOffline",
                "src-1", null, fingerprint, 0, null, "a.asc", null, new JsonObject())],
            [], []);

        var (service, library, _) = MakeService();
        var hasher = new Sha256WorkspaceContentHasher();
        var host = new WorkspaceRecoveryHost(service, MakeReplay(), library, hasher);
        var workspacePath = Path.Combine(_dir, "ws.json");
        var inspection = await host.InspectAsync(parsed, workspacePath, CancellationToken.None);
        var plan = await WorkspaceRestorePlanner.PlanAsync(
            parsed, workspacePath, hasher, inspection.CandidatesByBindingKey);

        var status = plan.Bindings.Single();
        status.Outcome.Should().Be(WorkspaceLocatorOutcome.Matched);
        status.RuntimeSourceId.Should().Be(fingerprint,
            "UdsOffline 的运行时身份是文件指纹，不是资源 id");
    }
```

- [ ] **Step 2: 跑测试确认 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Inspect_Creates_UdsOffline_Candidates_By_Fingerprint" --nologo`
Expected: FAIL——候选为空，`Outcome` 为 `Unresolved`。

- [ ] **Step 3: 实现候选**

`WorkspaceRecoveryHost.InspectAsync` 的 Asc/Blf 分支（`:124-147`）把域名过滤拆开：

```csharp
                for (var i = 0; i < parsed.Bindings.Count; i++)
                {
                    var binding = parsed.Bindings[i];
                    if (binding.ResourceId != resource.Id) continue;

                    WorkspaceLocatorCandidate candidate;
                    if (binding.Domain == WorkspaceSourceDomain.UdsOffline)
                    {
                        // 9e：离线证据的运行时身份是文件指纹；指纹缺失时不得造假身份。
                        if (resource.Fingerprint is not { } fps) continue;
                        candidate = new WorkspaceLocatorCandidate(fps, null, fps, i);
                    }
                    else if (binding.Domain is WorkspaceSourceDomain.TraceViewer
                             or WorkspaceSourceDomain.Replay)
                    {
                        candidate = new WorkspaceLocatorCandidate(
                            resource.Id, null, resource.Fingerprint, i);
                    }
                    else
                    {
                        continue;
                    }

                    if (!candidates.TryGetValue(binding.Key, out var list))
                        candidates[binding.Key] = list = new List<WorkspaceLocatorCandidate>();
                    ((List<WorkspaceLocatorCandidate>)list).Add(candidate);
                }
```

- [ ] **Step 4: 跑测试确认 GREEN**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Inspect_Creates_UdsOffline_Candidates_By_Fingerprint" --nologo`
Expected: PASS。

- [ ] **Step 5: 写 staging 用例**

```csharp
    [Fact]
    public async Task Stage_Restores_UdsOffline_Binding_With_Fingerprint_RuntimeId()
    {
        var path = Path.Combine(_dir, "uds-stage.asc");
        await File.WriteAllTextAsync(path, "header");
        var fingerprint = await new Sha256WorkspaceContentHasher().ComputeAsync(path);
        var parsed = new WorkspaceResourceParseResult(
            [new WorkspaceResourceEntry(
                "r1", WorkspaceResourceKind.Asc, "asc", Path.GetFileName(path), "relative",
                fingerprint, null, ["uds.logAnalysis"], new JsonObject())],
            [new WorkspaceSessionBinding(
                "r1", "uds.logAnalysis", WorkspaceSourceDomain.UdsOffline, "UdsOffline",
                "src-1", null, fingerprint, 0, null, "a.asc", null, new JsonObject())],
            [], []);
        var (service, library, _) = MakeService();
        var hasher = new Sha256WorkspaceContentHasher();
        var host = new WorkspaceRecoveryHost(service, MakeReplay(), library, hasher);
        var workspacePath = Path.Combine(_dir, "ws.json");
        var inspection = await host.InspectAsync(parsed, workspacePath, CancellationToken.None);
        var plan = await WorkspaceRestorePlanner.PlanAsync(
            parsed, workspacePath, hasher, inspection.CandidatesByBindingKey);

        using var staged = await host.StageAsync(
            inspection, plan, new WorkspaceDecisionSet([], []), CancellationToken.None);

        staged.BindingRuntimeSourceIds.Should().ContainKey("binding:UdsOffline:src-1")
            .WhoseValue.Should().Be(fingerprint);
        staged.RestoredBindingKeys.Should().Contain("binding:UdsOffline:src-1");
    }

> **执行中修正（R-i）**：下面的原始用例「一开始就缺失」不能证明 staging 的 `File.Exists` 守卫（planner 已判 Missing、inspection 不给路径）。实现改为「计划时文件存在且 Ok → Stage 前删除 → 必须 unresolved」，使守卫成为负载路径。

    [Fact]
    public async Task Missing_File_Leaves_UdsOffline_Binding_Unresolved()
    {
        var parsed = new WorkspaceResourceParseResult(
            [new WorkspaceResourceEntry(
                "r1", WorkspaceResourceKind.Asc, "asc", "missing.asc", "relative",
                UdsOfflineFixtures.FingerprintA, null, ["uds.logAnalysis"], new JsonObject())],
            [new WorkspaceSessionBinding(
                "r1", "uds.logAnalysis", WorkspaceSourceDomain.UdsOffline, "UdsOffline",
                "src-1", null, UdsOfflineFixtures.FingerprintA, 0, null, "a.asc", null, new JsonObject())],
            [], []);
        var (service, library, _) = MakeService();
        var hasher = new Sha256WorkspaceContentHasher();
        var host = new WorkspaceRecoveryHost(service, MakeReplay(), library, hasher);
        var workspacePath = Path.Combine(_dir, "ws.json");
        var inspection = await host.InspectAsync(parsed, workspacePath, CancellationToken.None);
        var plan = await WorkspaceRestorePlanner.PlanAsync(
            parsed, workspacePath, hasher, inspection.CandidatesByBindingKey);

        using var staged = await host.StageAsync(
            inspection, plan, new WorkspaceDecisionSet([], []), CancellationToken.None);

        staged.BindingRuntimeSourceIds.Should().NotContainKey("binding:UdsOffline:src-1");
        staged.UnresolvedBindingKeys.Should().Contain("binding:UdsOffline:src-1");
    }

    [Fact]
    public async Task Changed_Resource_Requires_Decision_And_Does_Not_Restore()
    {
        var path = Path.Combine(_dir, "uds-changed.asc");
        await File.WriteAllTextAsync(path, "new content");
        var parsed = new WorkspaceResourceParseResult(
            [new WorkspaceResourceEntry(
                "r1", WorkspaceResourceKind.Asc, "asc", Path.GetFileName(path), "relative",
                UdsOfflineFixtures.FingerprintA, null, ["uds.logAnalysis"], new JsonObject())],
            [new WorkspaceSessionBinding(
                "r1", "uds.logAnalysis", WorkspaceSourceDomain.UdsOffline, "UdsOffline",
                "src-1", null, UdsOfflineFixtures.FingerprintA, 0, null, "a.asc", null, new JsonObject())],
            [], []);
        var (service, library, _) = MakeService();
        var hasher = new Sha256WorkspaceContentHasher();
        var host = new WorkspaceRecoveryHost(service, MakeReplay(), library, hasher);
        var workspacePath = Path.Combine(_dir, "ws.json");
        var inspection = await host.InspectAsync(parsed, workspacePath, CancellationToken.None);
        var plan = await WorkspaceRestorePlanner.PlanAsync(
            parsed, workspacePath, hasher, inspection.CandidatesByBindingKey);
        plan.Resources.Single().State.Should().Be(WorkspaceResourceState.Changed, "前提：实际内容已变");

        using var staged = await host.StageAsync(
            inspection, plan, new WorkspaceDecisionSet([], []), CancellationToken.None);

        staged.BindingRuntimeSourceIds.Should().NotContainKey("binding:UdsOffline:src-1",
            "内容变化必须先让用户决策，不得静默按新内容恢复");
    }
```

- [ ] **Step 6: 实现 staging 分支**

`StageAsync` 在 replay 处理之后、`fullyRestoredResourceIds` 之前插入：

```csharp
            // 9e：UdsOffline 不加载文件，只确认资源可定位并登记运行时身份。
            var udsGroups = plan.Bindings
                .Where(b => b.Binding.Domain == WorkspaceSourceDomain.UdsOffline
                         && b.Binding.ResourceId is not null
                         && !skippedResources.Contains(b.Binding.ResourceId))
                .GroupBy(b => b.Binding.ResourceId!, StringComparer.Ordinal)
                .ToList();
            foreach (var group in udsGroups)
            {
                var resourceId = group.Key;
                var status = plan.Resources.FirstOrDefault(
                    r => string.Equals(r.ResourceId, resourceId, StringComparison.Ordinal));
                var decided = decisions.Resources.Any(d =>
                    string.Equals(d.ResourceId, resourceId, StringComparison.Ordinal)
                    && d.Kind is WorkspaceDecisionKind.Relocate or WorkspaceDecisionKind.UseNew);

                // Ok：指纹未变；Changed + 用户决策：按用户指到的新文件重新取指纹。
                // Changed 且未决策一律 unresolved——不得静默采用新内容。
                var restorable = status?.State == WorkspaceResourceState.Ok
                    || (status?.State == WorkspaceResourceState.Changed && decided);
                if (restorable && effectivePaths.TryGetValue(resourceId, out var udsPath))
                {
                    string? actual = null;
                    var unreadable = false;
                    try
                    {
                        actual = await _hasher.ComputeAsync(udsPath, ct).ConfigureAwait(true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // 可选证据文件读不了不得让整个工作区打开失败：结构化告警 + unresolved。
                        unreadable = true;
                        warnings.Add($"UdsOfflineResourceUnreadable:{resourceId}:{ex.Message}");
                    }

                    if (actual is null)
                    {
                        if (!unreadable)
                            warnings.Add($"UdsOfflineResourceMissing:{resourceId}");
                        foreach (var item in group)
                            unresolved.Add(item.Binding.Key);
                        continue;
                    }

                    restoredResourceIds.Add(resourceId);
                    foreach (var item in group)
                    {
                        restoredBindingKeys.Add(item.Binding.Key);
                        bindingRuntime[item.Binding.Key] = actual;
                    }
                }
                else
                {
                    foreach (var item in group)
                        unresolved.Add(item.Binding.Key);
                }
            }
```

并把 `fullyRestoredResourceIds` 的遍历改成 `traceGroups.Concat(replayGroups).Concat(udsGroups)`。

- [ ] **Step 7: 跑测试确认 GREEN**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceStagingTests" --nologo`
Expected: 全类 PASS（含既有 Trace/Replay 用例）。

- [ ] **Step 8: 反向验证 R4 / R5 / R9 / R10**

R4：从候选分支移除 `UdsOffline` 判断 → `Inspect_Creates_UdsOffline_Candidates_By_Fingerprint` 红。
R5：候选 `RuntimeSourceId` 用 `resource.Id` → `Inspect_Creates_UdsOffline_Candidates_By_Fingerprint` 红（Stage 用例断言的是 staging 重算的指纹，不受 R5 影响）。
R9（执行中重锚定，Ruling R-m）：删除 `if (actual is null) { … continue; }` 分支（把 null 当成功）→ `Missing_File_Leaves_UdsOffline_Binding_Unresolved` 在 `NotContainKey` 上断言级变红。`ComputeAsync` 对缺失文件返回 null，不抛错。
R10：`restorable` 改为 `status?.State != WorkspaceResourceState.Unresolved` → `Changed_Resource_Requires_Decision_And_Does_Not_Restore` 红。
每行单独注入、单独恢复、复跑全绿。

- [ ] **Step 9: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Recovery/WorkspaceRecoveryHost.cs tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStagingTests.cs
git commit -m "feat(workspace): restore uds offline resource bindings by fingerprint"
```

---

### Task 5: 组合根断言与回归

**Files:**
- Modify: `tests/PeakCan.Host.App.Tests/Composition/AppHostBuilderTests.cs:958-984`
- Test: 同文件

**Interfaces:**
- Consumes: Task 2 的 codec 注册、Task 3 的 provider 接线。
- Produces: 组合根契约断言（缺注册/漏注入会变红）。

- [ ] **Step 1: 写断言**

在 `Offline_analysis_services_and_child_view_model_resolve` 末尾追加：

```csharp
        var codecs = host.Services.GetRequiredService<WorkspaceViewStateCodecRegistry>();
        codecs.TryGet("uds.logAnalysis", out var udsCodec).Should().BeTrue(
            "uds.logAnalysis 的视图状态必须注册；漏了重启后文件和配置都不会恢复");
        udsCodec.Should().BeOfType<UdsLogAnalysisWorkspaceCodec>();
```

新增用例（同文件）：

```csharp
    [Fact]
    public async Task Recovery_Host_Captures_The_Uds_Offline_Analysis_As_A_Live_Source()
    {
        using var host = new AppHostBuilder().Build();
        var vm = host.Services.GetRequiredService<UdsLogAnalysisViewModel>();
        vm.Report = UdsOfflineFixtures.Report() with
        {
            SourcePath = "C:\\logs\\a.asc",
            SourceId = UdsOfflineFixtures.FingerprintA,
        };

        var sources = await host.Services
            .GetRequiredService<IWorkspaceRecoveryHost>()
            .CaptureLiveSourcesAsync(CancellationToken.None);

        sources.Should().ContainSingle(s => s.Domain == WorkspaceSourceDomain.UdsOffline)
            .Which.RuntimeSourceId.Should().Be(UdsOfflineFixtures.FingerprintA);
    }
```

需要 `using PeakCan.Host.App.Workspace.Recovery;`、`PeakCan.Host.App.Workspace.Layout;`、`PeakCan.Host.App.Tests.Services;`（`UdsOfflineFixtures`）与 `PeakCan.Host.App.ViewModels.Uds;`（按本文件现有 using 补齐）。

- [ ] **Step 2: 跑测试确认 RED（先删注册/注入各一次）**

先临时注释 `WindowAndHostedServicesFlow` 的 codec 注册 → `codecs.TryGet` 用例红；恢复。
再临时把 `AppServicesFlow` 第五个参数改成 `null` → 捕获用例红；恢复。

- [ ] **Step 3: 跑测试确认 GREEN**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppHostBuilderTests" --nologo`
Expected: 全类 PASS。

- [ ] **Step 4: 回归**

Run（逐类）：
`UdsLogAnalysisWorkspaceCodecTests`、`UdsLogAnalysisRestoreTests`、`WorkspaceStagingTests`、`WorkspaceLiveProjectionTests`、`TraceViewerWorkspaceCodecTests`、`AppShellDockShellTests`。
Expected: 全绿；不得改变既有保存/恢复行为。

- [ ] **Step 5: Commit**

```bash
git add tests/PeakCan.Host.App.Tests/Composition/AppHostBuilderTests.cs
git commit -m "test(workspace): assert uds offline resource wiring in composition root"
```

---

## 验收

1. 定向回归：`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Workspace|FullyQualifiedName~Uds|FullyQualifiedName~AppHostBuilder"`（逐类跑，避免合跑宿主抖动）。
2. R1–R10 全部执行过，且每行都因**行为断言**变红（不得因编译失败或别的断言顺带变红）。
3. 对照 spec §7：本计划只证明「资源捕获 + 指纹定位 + 配置恢复 + 自动重新分析 + 失败可见」，**不**声称共享选中证据持久化或重启重绑定。
4. 不 commit 到 `main`、不 push、不合并；等用户明确指示。

## 已知边界

- 多个 `uds.logAnalysis` 视图实例共享同一 VM：后应用者生效，不承诺各自恢复。
- 文件在打开后变化不触发自动重载（非目标）。
- `sharedEvidence` / `TransactionIndex` 重绑定归 9f。
